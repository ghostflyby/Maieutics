using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>
///     The classification hints an approval gate consults for one tool. Producers attach it
///     to <see cref="AIFunction.AdditionalProperties" /> under
///     <see cref="AgentToolClassification.PropertiesKey" />; the Agent runtime never
///     interprets the hints itself, it forwards them to the gate, which owns the policy. A
///     producer whose tool's risk depends on the invocation can also attach an
///     <see cref="AgentToolClassificationResolver" />, so the gate sees the effective
///     classification for the call it is about to authorize.
/// </summary>
/// <param name="ReadOnly">The tool changes no state.</param>
/// <param name="Destructive">The tool may destroy data or resources.</param>
public sealed record AgentToolClassification(bool ReadOnly, bool Destructive)
{
    /// <summary>The additional-properties key a producer uses to publish its classification.
    /// Provider adapters never read additional properties, so forwarding hints here cannot
    /// widen the provider wire.</summary>
    public const string PropertiesKey = "maieutics.toolClassification";

    /// <summary>The additional-properties key a producer uses to publish a per-invocation
    /// classification resolver. The resolver runs only inside the approval decision.</summary>
    public const string ResolverPropertiesKey = "maieutics.toolClassificationResolver";

    /// <summary>Reads the classification a function's producer attached, or null when it
    /// declared none.</summary>
    public static AgentToolClassification? From(AIFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        return function.AdditionalProperties is { } properties &&
               properties.TryGetValue(PropertiesKey, out var value) &&
               value is AgentToolClassification classification
            ? classification
            : null;
    }

    /// <summary>Resolves the classification for one invocation: the producer's per-call
    /// resolver when it attached one, otherwise the tool-level declaration. A resolver that
    /// cannot describe the call returns null to keep the declaration; a resolver that throws
    /// is a broken producer and fails closed as destructive.</summary>
    public static AgentToolClassification? Resolve(AIFunction function, JsonElement arguments)
    {
        ArgumentNullException.ThrowIfNull(function);
        var declared = From(function);
        if (function.AdditionalProperties is not { } properties ||
            !properties.TryGetValue(ResolverPropertiesKey, out var value) ||
            value is not AgentToolClassificationResolver resolver)
            return declared;

        try
        {
            return resolver(arguments) ?? declared;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new AgentToolClassification(ReadOnly: false, Destructive: true);
        }
    }
}

/// <summary>Derives the classification of one invocation from its detached model arguments.
/// Returning null keeps the tool-level declaration.</summary>
public delegate AgentToolClassification? AgentToolClassificationResolver(JsonElement arguments);

/// <summary>
///     Tracks which owning session presents a spawned child run's approval requests. A child
///     session never announces a frontend stream of its own (only a frontend-submitted turn
///     does), so a gate that presents on the child id finds nothing and denies. The kernel's
///     spawn paths register the pair here, and the gate resolves the parent before presenting.
/// </summary>
public interface IAgentChildScopeRegistry
{
    /// <summary>Registers a spawned child's session under its owning session.</summary>
    void RegisterChildScope(AgentSessionId childSessionId, AgentSessionId parentSessionId);

    /// <summary>Releases one child registration when its run settles.</summary>
    void ReleaseChildScope(AgentSessionId childSessionId);
}

/// <summary>One tool call suspended for approval.</summary>
/// <param name="SessionId">The owning session.</param>
/// <param name="RunId">The owning run.</param>
/// <param name="CallId">The Maieutics tool-call identity the decision binds to.</param>
/// <param name="ToolName">The provider-visible function name.</param>
/// <param name="Arguments">Detached untrusted model arguments.</param>
/// <param name="Classification">The tool's declared hints, or null when it declares none.</param>
/// <param name="Reason">Why this call needs approval. This is policy text, never model output.</param>
// RunId and CallId are part of the public approval-request contract: gate implementations
// correlate and log with them even though the built-in gates key on SessionId.
// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record AgentToolApprovalRequest(
    AgentSessionId SessionId,
    AgentRunId RunId,
    AgentToolCallId CallId,
    string ToolName,
    JsonElement Arguments,
    AgentToolClassification? Classification,
    string Reason)
{
    internal AgentToolApprovalScope? Scope { get; init; }
    internal bool HumanApprovalAllowed { get; init; } = true;
    internal bool Escalated { get; init; }
}

/// <summary>The terminal decision for one approval request.</summary>
/// <param name="Approved">Whether the call may proceed.</param>
/// <param name="Reason">A short explanation; always populated so the model and the UI can see why.</param>
/// <param name="AlwaysAllow">Whether the gate should skip approval for this tool for the rest
/// of the session, or — when the gate remembered a scoped allowance — for the scope the
/// approval source derived. Ignored when <paramref name="Approved" /> is false.</param>
public sealed record AgentToolApprovalDecision(bool Approved, string Reason, bool AlwaysAllow)
{
    /// <summary>A denial with the given explanation.</summary>
    public static AgentToolApprovalDecision Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new AgentToolApprovalDecision(false, reason, false);
    }

    /// <summary>An approval for this call only.</summary>
    public static AgentToolApprovalDecision Allow(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new AgentToolApprovalDecision(true, reason, false);
    }
}

/// <summary>
///     Decides whether one tool call may execute. The Agent runtime calls this immediately
///     before invoking a function, after <see cref="AgentToolStarted" /> and before any side
///     effect. Implementations own their waiting budget and must return a terminal decision:
///     they never throw for user absence, and a cancelled wait means the run ended, not
///     that the user declined.
/// </summary>
/// <remarks>
///     A denial is a recoverable tool failure — the model receives a typed
///     <c>tool_denied</c> result and the turn continues. Implementations must not implement
///     this by throwing.
/// </remarks>
public interface IAgentToolApprovalGate
{
    /// <summary>Decides one call. Must return a decision; must not throw for a missing user.</summary>
    ValueTask<AgentToolApprovalDecision> RequestApprovalAsync(
        AgentToolApprovalRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
///     Identifies the exact target or invocation approved by the user. Only a trusted tool
///     resolver can supply this identity. Calls without a resolved scope require a new decision
///     whenever the approval policy applies.
/// </summary>
/// <param name="Kind">The scope family.</param>
/// <param name="Value">The resolver's canonical identity within that family.</param>
public sealed record AgentToolApprovalScope(string Kind, string Value)
{
    internal const string ResolverKey = "maieutics.approvalScope";

    internal static AgentToolApprovalScope? Resolve(
        AIFunction function,
        JsonElement arguments,
        AgentSessionId? sessionId = null)
    {
        if (!function.AdditionalProperties.TryGetValue(ResolverKey, out var value)) return null;
        try
        {
            return value switch
            {
                Func<JsonElement, AgentSessionId?, AgentToolApprovalScope?> sessionResolver =>
                    sessionResolver(arguments, sessionId),
                Func<JsonElement, AgentToolApprovalScope?> resolver => resolver(arguments),
                _ => null
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>A command prefix, for example the executable and its first argument.</summary>
    public const string CommandPrefixKind = "command";

    /// <summary>A target path prefix, for example a workspace or project directory.</summary>
    public const string PathPrefixKind = "path";

    /// <summary>The scope kind.</summary>
    public string Kind { get; } = !string.IsNullOrWhiteSpace(Kind)
        ? Kind
        : throw new ArgumentException("An approval scope kind is required.", nameof(Kind));

    /// <summary>The normalized value inside the scope kind.</summary>
    public string Value { get; } = !string.IsNullOrWhiteSpace(Value)
        ? Value
        : throw new ArgumentException("An approval scope value is required.", nameof(Value));

    /// <summary>Builds a command-prefix scope.</summary>
    public static AgentToolApprovalScope CommandPrefix(string prefix) => new(CommandPrefixKind, prefix);

    /// <summary>Builds a path-prefix scope.</summary>
    public static AgentToolApprovalScope PathPrefix(string prefix) => new(PathPrefixKind, prefix);
}

/// <summary>
///     Keeps the session-scoped "always allow" set an approval gate consults. Registered as a
///     singleton over the process's Agent session, the set outlives individual runs. It is
///     deliberately separate from the layered permission store: allowing a tool is tool-call
///     authorization, not a change to the process or Deno grants of any child.
/// </summary>
/// <remarks>
///     There is no session-close signal in this process, so the set is bounded by a FIFO
///     rather than released: the oldest allowance is evicted once the cap is reached, exactly
///     as <c>PermissionOverrideRegistry</c> bounds its child-scope registrations. A live
///     session that re-prompts after an eviction is a safe failure (the user decides again);
///     an unbounded map would not be.
/// </remarks>
public sealed class AgentToolApprovalMemory
{
    /// <summary>The retained allowance cap. Each entry is a session, tool name, and
    /// classification, so the bound is far above any realistic session count while still
    /// being finite.</summary>
    private const int Capacity = 1024;

    private readonly Lock _gate = new();
    private readonly Dictionary<AllowanceKey, bool> _perSession = new(AllowanceKeyComparer.Instance);
    private readonly Queue<AllowanceKey> _order = new();

    /// <summary>Records that the session's user allowed the tool for the rest of the session.
    /// The classification is part of the key: a plugin reload can change what the same tool
    /// name declares (a read-only tool that becomes destructive), and the user approved the
    /// declaration they were shown, not the name. A changed declaration therefore re-asks. A
    /// <paramref name="scope" /> narrows the allowance to calls the approval source described
    /// with exactly the same scope. Omitting it records an unscoped entry that matches only
    /// unscoped memory queries. Agent sessions consult and remember only resolved scopes.</summary>
    public void AllowAlways(
        AgentSessionId sessionId,
        string toolName,
        AgentToolClassification? classification = null,
        AgentToolApprovalScope? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        var key = new AllowanceKey(sessionId, toolName, classification, scope);
        lock (_gate)
        {
            if (!_perSession.TryAdd(key, true)) return;
            _order.Enqueue(key);
            while (_order.Count > Capacity) _perSession.Remove(_order.Dequeue());
        }
    }

    /// <summary>Matches only the exact session, tool, classification and scope reviewed by the user.</summary>
    public bool IsAllowed(
        AgentSessionId sessionId,
        string toolName,
        AgentToolClassification? classification = null,
        AgentToolApprovalScope? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        lock (_gate)
            return _perSession.ContainsKey(new AllowanceKey(sessionId, toolName, classification, scope));
    }

    /// <summary>Drops every remembered allowance for one session. No production surface calls
    /// this today (there is no session-close signal); it exists for the owner that gains one.
    /// The FIFO keeps the removed keys, so a later AllowAlways for the same key can evict a
    /// live entry early — harmless (the user is asked again) and bounded.</summary>
    public void Clear(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            foreach (var key in _perSession.Keys.Where(key => key.SessionId == sessionId).ToArray())
                _perSession.Remove(key);
        }
    }

    /// <summary>Removes one remembered allowance, including one scoped allowance. Returns
    /// whether the exact allowance was present.</summary>
    public bool Revoke(
        AgentSessionId sessionId,
        string toolName,
        AgentToolClassification? classification = null,
        AgentToolApprovalScope? scope = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        lock (_gate)
        {
            return _perSession.Remove(new AllowanceKey(sessionId, toolName, classification, scope));
        }
    }

    /// <summary>Returns the allowances remembered for one session, for inspection surfaces.
    /// The FIFO is not compacted here: an evicted or revoked key may still sit in the order
    /// queue until it reaches the head, which only wastes one capacity slot.</summary>
    public IReadOnlyList<AgentToolApprovalAllowance> Snapshot(AgentSessionId sessionId)
    {
        lock (_gate)
        {
            return _perSession.Keys
                .Where(key => key.SessionId == sessionId)
                .Select(static key => new AgentToolApprovalAllowance(
                    key.SessionId,
                    key.Tool,
                    key.Classification,
                    key.Scope))
                .ToArray();
        }
    }

    /// <summary>Drops every remembered allowance.</summary>
    public void ClearAll()
    {
        lock (_gate)
        {
            _perSession.Clear();
            _order.Clear();
        }
    }

    /// <summary>One remembered allowance: the session, the tool name, the declaration the
    /// user actually approved, and the optional scope that narrows it.</summary>
    private readonly record struct AllowanceKey(
        AgentSessionId SessionId,
        string Tool,
        AgentToolClassification? Classification,
        AgentToolApprovalScope? Scope);

    private sealed class AllowanceKeyComparer : IEqualityComparer<AllowanceKey>
    {
        internal static readonly AllowanceKeyComparer Instance = new();

        public bool Equals(AllowanceKey left, AllowanceKey right) =>
            left.SessionId == right.SessionId &&
            string.Equals(left.Tool, right.Tool, StringComparison.Ordinal) &&
            left.Classification == right.Classification &&
            Equals(left.Scope, right.Scope);

        public int GetHashCode(AllowanceKey key) =>
            HashCode.Combine(
                key.SessionId,
                key.Tool.GetHashCode(StringComparison.Ordinal),
                key.Classification,
                key.Scope);
    }
}

/// <summary>One remembered allowance as inspection surfaces see it.</summary>
/// <param name="SessionId">The session the allowance belongs to.</param>
/// <param name="Tool">The provider-visible tool name.</param>
/// <param name="Classification">The declaration the user approved, or null when none was declared.</param>
/// <param name="Scope">The narrow scope the allowance covers, or null for the whole tool.</param>
public sealed record AgentToolApprovalAllowance(
    AgentSessionId SessionId,
    string Tool,
    AgentToolClassification? Classification,
    AgentToolApprovalScope? Scope);

/// <summary>The approval policy: which tools need a decision, and from what evidence.</summary>
public sealed record AgentToolApprovalPolicy
{
    /// <summary>Gets the tool-name patterns that always require approval (glob, case-insensitive).</summary>
    public IReadOnlyList<string> Require { get; init; } = [];

    /// <summary>Gets whether a tool the producer declared destructive requires approval.
    /// Defaults to true: a destructive tool is exactly what the gate exists for.</summary>
    public bool RequireForDestructive { get; init; } = true;

    /// <summary>Gets whether a tool the producer declared mutating (and not read-only)
    /// requires approval. Defaults to false so the documented workspace-write posture asks
    /// only for destructive or name-matched calls; a read-only preset or a stricter policy can
    /// enable it.</summary>
    public bool RequireForMutating { get; init; }

    /// <summary>Gets whether a tool the producer declared read-only is always exempt from
    /// approval, even when its name matches <see cref="Require" />. Defaults to true, so an
    /// explicit requirement glob never overrides a read-only declaration; setting it to false
    /// is the opt-in that lets <see cref="Require" /> apply to read-only tools.</summary>
    public bool ExemptReadOnly { get; init; } = true;

    /// <summary>Whether the given tool needs a decision, and why.</summary>
    public bool RequiresApproval(
        string toolName,
        AgentToolClassification? classification,
        out string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);

        // A producer's read-only declaration wins over a name pattern: the hint only ever
        // widens, so a misdeclared read-only tool cannot bypass the gate for a mutating one
        // that never claimed to be read-only.
        if (ExemptReadOnly && classification is { ReadOnly: true, Destructive: false })
        {
            reason = string.Empty;
            return false;
        }

        if (classification is { Destructive: true } && RequireForDestructive)
        {
            reason = $"The tool '{toolName}' declares that it may destroy data or resources.";
            return true;
        }

        if (classification is { ReadOnly: false, Destructive: false } && RequireForMutating)
        {
            reason = $"The tool '{toolName}' declares that it changes state.";
            return true;
        }

        foreach (var pattern in Require)
        {
            if (!Matches(toolName, pattern)) continue;
            reason = $"The tool '{toolName}' matches the configured approval rule '{pattern}'.";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private static bool Matches(string toolName, string pattern)
    {
        if (pattern.Length == 0) return false;
        if (pattern is "*" or "**") return true;

        // '*' matches any run of characters and '?' matches exactly one; nothing else is
        // special. Tool names are restricted to ASCII letters, digits, '_' and '-', so a
        // character-by-character matcher is enough and avoids a regex dependency.
        var name = toolName.AsSpan();
        var mask = pattern.AsSpan();
        var nameIndex = 0;
        var maskIndex = 0;
        var starIndex = -1;
        var starNameIndex = 0;
        while (nameIndex < name.Length)
        {
            if (maskIndex < mask.Length &&
                (char.ToLowerInvariant(mask[maskIndex]) == char.ToLowerInvariant(name[nameIndex]) ||
                 mask[maskIndex] == '?'))
            {
                nameIndex++;
                maskIndex++;
            }
            else if (maskIndex < mask.Length && mask[maskIndex] == '*')
            {
                starIndex = maskIndex++;
                starNameIndex = nameIndex;
            }
            else if (starIndex >= 0)
            {
                maskIndex = starIndex + 1;
                nameIndex = ++starNameIndex;
            }
            else
            {
                return false;
            }
        }

        while (maskIndex < mask.Length && mask[maskIndex] == '*') maskIndex++;
        return maskIndex == mask.Length;
    }
}
