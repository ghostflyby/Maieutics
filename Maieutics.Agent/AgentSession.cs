using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent;

/// <summary>Runs a provider-neutral Agent conversation over Microsoft.Extensions.AI.</summary>
public sealed class AgentSession : IAgentSession
{
    private readonly ImmutableArray<AIFunction> _fixedTools;
    private readonly IAgentRunProfileProvider _profileProvider;
    private readonly IAgentTranscriptStore? _transcriptStore;
    private readonly IAgentObjectStore? _objectStore;
    private readonly AgentSubagentHost _subagentHost;
    private readonly Lock _transcriptGate = new();
    private readonly List<IAgentHistoryObserver> _historyObservers = [];
    private AgentTranscriptState _canonicalState;
    private string? _opening = "created";

    private static async Task NotifyAsync(
        AgentLifecycleHook hook, AgentLifecycleEvent notification, CancellationToken cancellationToken)
    {
        try
        {
            await hook(notification, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Agent lifecycle observer failed for {0}.", notification.Event);
        }
    }

    private const int MaximumPolicyReasonCharacters = 256;

    internal static async Task<AgentToolPreInvokeDecision> EvaluateToolPreInvokeAsync(
        AgentToolPreInvokeHook? hook,
        AgentLifecycleEvent notification,
        CancellationToken cancellationToken)
    {
        if (hook is null) return AgentToolPreInvokeDecision.Allow;
        try
        {
            var decision = await hook(notification, cancellationToken).ConfigureAwait(false);
            return decision.Action switch
            {
                AgentToolPreInvokeAction.Allow => AgentToolPreInvokeDecision.Allow,
                AgentToolPreInvokeAction.Deny => AgentToolPreInvokeDecision.Deny(
                    BoundPolicyReason(decision.Reason, "The tool call was denied by a policy hook.")),
                AgentToolPreInvokeAction.RequireApproval => AgentToolPreInvokeDecision.RequireApproval(
                    BoundPolicyReason(decision.Reason, "A tool policy hook requires approval.")),
                _ => AgentToolPreInvokeDecision.Deny("The tool policy hook returned an unknown decision.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return AgentToolPreInvokeDecision.Deny("The tool policy hook failed.");
        }
    }

    private static string BoundPolicyReason(string? reason, string fallback)
    {
        if (string.IsNullOrWhiteSpace(reason)) return fallback;
        var trimmed = reason.Trim();
        if (trimmed.Length <= MaximumPolicyReasonCharacters) return trimmed;
        var length = MaximumPolicyReasonCharacters - 1;
        if (char.IsHighSurrogate(trimmed[length - 1])) length--;
        return trimmed[..length] + "…";
    }

    private readonly Queue<(AgentRunId? Parent, AgentChildRunReport Report)> _childReports = new();
    private int _runInProgress;
    private AgentRun? _activeRun;

    /// <summary>Initializes an Agent session.</summary>
    public AgentSession(
        IChatClient chatClient,
        AgentSessionOptions? options = null,
        IEnumerable<AIFunction>? tools = null,
        IAgentTranscriptStore? transcriptStore = null,
        IAgentObjectStore? objectStore = null,
        AgentSessionId? sessionId = null)
        : this(
            new FixedAgentRunProfileProvider(
                new AgentRunProfile(
                    chatClient ?? throw new ArgumentNullException(nameof(chatClient)),
                    options ?? new AgentSessionOptions(),
                    tools: CreateToolRegistry(tools).Values)),
            transcriptStore: transcriptStore,
            objectStore: objectStore,
            sessionId: sessionId)
    {
    }

    /// <summary>Initializes an Agent session whose profile is captured independently for each run.</summary>
    /// <param name="profileProvider">The provider used to acquire each run's model client and options.</param>
    /// <param name="tools">The immutable set of tools available to the session.</param>
    /// <param name="transcriptStore">
    ///     The optional durable store that receives every committed turn. When omitted, the canonical
    ///     transcript stays in memory only and process exit loses the session.
    /// </param>
    /// <param name="objectStore">
    ///     The optional store that receives tool results exceeding the inline envelope limit. When
    ///     omitted, oversized results fail the tool.
    /// </param>
    /// <param name="sessionId">
    ///     The session identity to reuse when reopening a stored session; a new identity is created when omitted.
    /// </param>
    public AgentSession(
        IAgentRunProfileProvider profileProvider,
        IEnumerable<AIFunction>? tools = null,
        IAgentTranscriptStore? transcriptStore = null,
        IAgentObjectStore? objectStore = null,
        AgentSessionId? sessionId = null)
    {
        _profileProvider = profileProvider ?? throw new ArgumentNullException(nameof(profileProvider));
        _transcriptStore = transcriptStore;
        _objectStore = objectStore;
        _fixedTools = CreateToolRegistry(tools).Values.ToImmutableArray();

        Id = sessionId ?? AgentSessionId.Create();
        _canonicalState = AgentTranscriptCodec.CreateInitialState(Id);
        _subagentHost = new AgentSubagentHost(Id, profileProvider, objectStore, () => RootOwner ?? new AgentSubagentOwner(Id, null, RecordDetachedResult));
    }

    /// <summary>Creates a session whose canonical history is restored from a stored transcript.</summary>
    /// <param name="profileProvider">The provider used to acquire each run's model client and options.</param>
    /// <param name="transcriptStore">The store the session was persisted in; new turns are appended to it.</param>
    /// <param name="sessionId">The stored session identity to restore.</param>
    /// <param name="tools">The immutable set of tools available to the session.</param>
    /// <param name="objectStore">The optional object store the restored session binds for blob
    /// content and object views; null when object persistence is unavailable.</param>
    /// <returns>A session whose context starts at the latest summary, includes its retained turns and subsequent turns, and whose version counts all stored turns.</returns>
    /// <exception cref="AgentSessionNotFoundException">The store holds no session with this identity.</exception>
    /// <exception cref="AgentContentCompatibilityException">A stored turn cannot be represented canonically.</exception>
    public static AgentSession Resume(
        IAgentRunProfileProvider profileProvider,
        IAgentTranscriptStore transcriptStore,
        AgentSessionId sessionId,
        IEnumerable<AIFunction>? tools = null,
        IAgentObjectStore? objectStore = null)
    {
        ArgumentNullException.ThrowIfNull(profileProvider);
        ArgumentNullException.ThrowIfNull(transcriptStore);

        var transcript = transcriptStore.LoadResumableTranscript(sessionId) ??
                         throw new AgentSessionNotFoundException(sessionId);

        var restored = new AgentSession(
            profileProvider,
            tools: tools,
            transcriptStore: transcriptStore,
            objectStore: objectStore,
            sessionId);
        var turns = RestoreTurns(transcript.Turns);
        restored._opening = "resumed";
        restored.InitializeRestoredState(new AgentTranscriptState(sessionId, transcript.Version, turns));
        return restored;
    }

    /// <summary>Creates a fork head whose canonical history is the source session's first
    /// <paramref name="forkPointSeq" /> committed turns, followed by the fork's own future
    /// turns. The fork is a new session identity in the source's family (ADR 0009): existing
    /// turns are referenced, never copied, and the source session stays intact.</summary>
    /// <param name="profileProvider">The provider used to acquire each run's model client and options.</param>
    /// <param name="transcriptStore">The family store the source persisted in; new turns append to it.</param>
    /// <param name="sourceId">The stored session identity to fork from.</param>
    /// <param name="forkId">The fresh identity for the fork head; the caller creates its stored row.</param>
    /// <param name="forkPointSeq">How many of the source's committed turns the fork keeps as its
    /// history prefix; zero starts the fork from an empty history.</param>
    /// <param name="tools">The immutable set of tools available to the session.</param>
    /// <param name="objectStore">The optional store that receives tool results exceeding the inline envelope limit.</param>
    /// <returns>A session whose committed history ends exactly at the fork point.</returns>
    /// <exception cref="AgentSessionNotFoundException">The store holds no session with the source identity.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The fork point is negative or beyond the source's committed turns.</exception>
    /// <exception cref="AgentContentCompatibilityException">A stored turn cannot be represented canonically.</exception>
    public static AgentSession Fork(
        IAgentRunProfileProvider profileProvider,
        IAgentTranscriptStore transcriptStore,
        AgentSessionId sourceId,
        AgentSessionId forkId,
        int forkPointSeq,
        IEnumerable<AIFunction>? tools = null,
        IAgentObjectStore? objectStore = null)
    {
        ArgumentNullException.ThrowIfNull(profileProvider);
        ArgumentNullException.ThrowIfNull(transcriptStore);
        ArgumentOutOfRangeException.ThrowIfNegative(forkPointSeq);

        var transcript = transcriptStore.LoadTranscript(sourceId) ??
                         throw new AgentSessionNotFoundException(sourceId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(forkPointSeq, transcript.Turns.Length);

        var forked = new AgentSession(
            profileProvider,
            tools: tools,
            transcriptStore: transcriptStore,
            objectStore: objectStore,
            forkId);
        var turns = RestoreTurns(transcript.Turns.Take(forkPointSeq).ToArray());
        forked._opening = "forked";
        forked.InitializeRestoredState(new AgentTranscriptState(forkId, forkPointSeq, turns));
        return forked;
    }

    /// <summary>Installs a restored canonical state; called once by <see cref="Resume" /> before the session is visible.</summary>
    private void InitializeRestoredState(AgentTranscriptState restoredState)
    {
        lock (_transcriptGate)
        {
            _canonicalState = restoredState;
        }
    }

    /// <summary>Restores the latest summary followed by its retained turns and any turns
    /// committed after it. Superseded summaries and replaced raw turns remain in storage.</summary>
    private static ImmutableArray<AgentTranscriptStateTurn> RestoreTurns(
        IReadOnlyList<AgentTranscriptTurn> turns)
    {
        var summaryIndex = -1;
        for (var index = turns.Count - 1; index >= 0; index--)
            if (turns[index].IsSummary)
            {
                summaryIndex = index;
                break;
            }

        var builder = ImmutableArray.CreateBuilder<AgentTranscriptStateTurn>();
        var start = 0;
        if (summaryIndex >= 0)
        {
            var summary = turns[summaryIndex];
            builder.Add(RestoreTurn(summary));
            start = summaryIndex + 1;
            if (summary.SummaryCoverage is { } coverage)
            {
                var retained = coverage.RetainedRunIds.ToHashSet();
                for (var index = 0; index < summaryIndex; index++)
                    if (retained.Contains(turns[index].RunId.Value))
                        builder.Add(RestoreTurn(turns[index]));
            }
            else
            {
                var remaining = summary.SummaryRetainedTurns;
                for (var index = summaryIndex - 1; index >= 0 && remaining > 0; index--)
                {
                    if (turns[index].IsSummary) continue;
                    start = index;
                    remaining--;
                }
            }
        }

        for (var index = start; index < turns.Count; index++)
            if (!turns[index].IsSummary)
                builder.Add(RestoreTurn(turns[index]));

        return builder.ToImmutable();
    }

    private static AgentTranscriptStateTurn RestoreTurn(AgentTranscriptTurn turn) =>
        AgentTranscriptCodec.DetachPrivateTurn(
            turn.RunId,
            turn.ModelIdentity,
            turn.Messages,
            turn.Truncated,
            turn.AuthoredInput,
            turn.IsSummary,
            turn.Usage,
            turn.SummaryRetainedTurns,
            turn.SummaryCoverage,
            turn.ToolPresentations);

    /// <inheritdoc />
    public AgentSessionId Id { get; }

    /// <inheritdoc />
    public bool IsRunInProgress => Volatile.Read(ref _runInProgress) != 0;

    /// <summary>Gets the session's subagent owner. It holds no state between runs: children
    /// are tracked per parent run and terminated when the parent run terminates.</summary>
    internal AgentSubagentHost SubagentHost => _subagentHost;

    internal AgentParentRun? ParentRun { get; init; }

    /// <summary>Gets the outermost display owner of this session's spawn chain, or null when
    /// this session is a top-level session. A spawned session inherits its spawner's owner, so
    /// children of a child still route to the stream of the run that started the whole chain.</summary>
    internal AgentSubagentOwner? RootOwner { get; init; }

    internal bool IsDetachedChild { get; init; }

    private IEnumerable<AIFunction> InteractionTools(AgentSessionOptions options)
    {
        if (options.InteractionTools is not { } tools) yield break;
        if (ParentRun is not null || (!IsDetachedChild && tools.HumanRequests))
            yield return tools.RequestInput;
        if (options.Subagents is { MaxDepth: > 0 })
        {
            yield return tools.ListRequests;
            yield return tools.AnswerRequest;
        }
    }

    /// <inheritdoc />
    public async Task<IAgentRun> StartTurnAsync(
        AgentTurn turn,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(turn);
        cancellationToken.ThrowIfCancellationRequested();

        if (Interlocked.CompareExchange(ref _runInProgress, 1, 0) != 0) throw new AgentTurnInProgressException();

        IAgentRunProfileLease? profileLease = null;
        try
        {
            profileLease = await _profileProvider.AcquireAsync(cancellationToken).ConfigureAwait(false) ??
                           throw new InvalidOperationException("The Agent run profile provider returned a null lease.");
            cancellationToken.ThrowIfCancellationRequested();
            var profile = profileLease.Profile ??
                          throw new InvalidOperationException("The Agent run profile lease returned a null profile.");
            profile.Options.Validate();
            var tools = CreateToolRegistry(profile.Tools.Concat(_fixedTools).Concat(InteractionTools(profile.Options)));
            ValidateInput(turn, profile);

            var options = profile.Options;
            if (options.OutputTarget is { } configuredTarget)
            {
                // In-turn children retain the parent's exact model generation, so these are
                // the consuming parent model's input capabilities, not its human target's.
                var target = ParentRun is not null ? AgentOutputTarget.ParentModel(profile.Capabilities)
                    : IsDetachedChild ? AgentOutputTarget.Unattended : configuredTarget;
                options = options with { OutputTarget = target };
            }
            if (options.ComposeInstructions is { } compose)
            {
                // The host orchestrator owns every segmented section, including the task
                // instructions and the output-target capabilities; duplicating them here
                // would send each one twice.
                var request = new AgentPromptComposeRequest(
                    Id,
                    ParentRun is not null ? AgentRunKind.Child : IsDetachedChild ? AgentRunKind.Detached : AgentRunKind.Root,
                    tools.Values.ToArray(),
                    profile.Capabilities,
                    options.OutputTarget,
                    options.TaskInstructions)
                {
                    InputTexts = turn.Contents.OfType<TextContent>()
                        .Select(static content => content.Text)
                        .Where(static text => !string.IsNullOrEmpty(text))
                        .ToArray()
                };
                var sections = await compose(request, cancellationToken).ConfigureAwait(false);
                options = options with { SystemInstructions = options.SystemInstructions.AddRange(sections) };
            }
            else
            {
                // Standalone Agent hosts keep the historical composition: the child task
                // instruction first, then the output-target capabilities.
                if (!string.IsNullOrWhiteSpace(options.TaskInstructions))
                    options = options with { SystemInstructions = options.SystemInstructions.Add(options.TaskInstructions) };
                if (options.OutputTarget is { } outputTarget)
                    options = options with { SystemInstructions = options.SystemInstructions.Add(outputTarget.Instructions) };
            }
            cancellationToken.ThrowIfCancellationRequested();
            if ((options.SystemPrompt?.Length ?? 0L) +
                options.SystemInstructions.Sum(static section => (long)section.Length) > options.MaxInstructionCharacters)
                throw new InvalidOperationException("System instructions exceed the run's character budget.");
            profile = new AgentRunProfile(profile.ChatClient, options, profile.ModelIdentity,
                profile.Capabilities, profile.HostedCapabilities, tools.Values, profile.HostedTools,
                profile.ContextWindow);

            var userMessage = AgentTranscriptCodec.DetachPrivateMessage(
                new ChatMessage(ChatRole.User, turn.Contents.ToList()));
            var run = new AgentRun(
                this,
                AgentRunId.Create(),
                userMessage,
                turn.AuthoredInput,
                profileLease,
                profile,
                tools,
                profile.Options.EventBufferCapacity);
            Volatile.Write(ref _activeRun, run);
            run.Start();
            return run;
        }
        catch
        {
            Volatile.Write(ref _runInProgress, 0);
            if (profileLease is not null) await profileLease.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    /// <inheritdoc />
    public AgentTranscript GetTranscriptSnapshot()
    {
        AgentTranscriptState snapshot;
        lock (_transcriptGate)
        {
            snapshot = _canonicalState;
        }

        return AgentTranscriptCodec.CreatePublicTranscript(snapshot);
    }

    /// <inheritdoc />
    public AgentContextUsage GetContextUsage(long? capacityTokens)
    {
        if (capacityTokens is <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacityTokens), capacityTokens,
                "A context-window capacity must be positive when declared.");

        AgentTranscriptState snapshot;
        lock (_transcriptGate)
        {
            snapshot = _canonicalState;
        }

        return new AgentContextUsage(EstimateTokens(snapshot.RetainedBytes), capacityTokens, snapshot.Turns.Length);
    }

    /// <inheritdoc />
    public async Task<AgentCompactionResult> CompactHistoryAsync(
        string trigger,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _runInProgress, 1, 0) != 0) throw new AgentTurnInProgressException();

        IAgentRunProfileLease? lease = null;
        try
        {
            lease = await _profileProvider.AcquireAsync(cancellationToken).ConfigureAwait(false) ??
                    throw new InvalidOperationException("The Agent run profile provider returned a null lease.");
            var profile = lease.Profile ??
                          throw new InvalidOperationException("The Agent run profile lease returned a null profile.");
            profile.Options.Validate();
            return await CompactCoreAsync(profile, trigger, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _runInProgress, 0);
            }
        }
    }

    /// <inheritdoc />
    public IDisposable SubscribeHistory(IAgentHistoryObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        lock (_transcriptGate)
        {
            _historyObservers.Add(observer);
        }

        return new HistorySubscription(this, observer);
    }

    private void UnsubscribeHistory(IAgentHistoryObserver observer)
    {
        lock (_transcriptGate)
        {
            _historyObservers.Remove(observer);
        }
    }

    /// <summary>Delivers one typed notification to the current observers. Observers are a
    /// best-effort UI seam: a throwing observer must not roll back a committed turn or abort a
    /// running one, so its failure is ignored after the delivery attempt.</summary>
    private void PublishHistoryEvent(AgentHistoryEvent historyEvent)
    {
        IAgentHistoryObserver[] observers;
        lock (_transcriptGate)
        {
            observers = _historyObservers.ToArray();
        }

        foreach (var observer in observers)
            try
            {
                observer.OnHistoryEvent(historyEvent);
            }
            catch (Exception)
            {
                // The committed history is authoritative; a notification consumer's failure
                // cannot change it.
            }
    }

    private sealed class HistorySubscription(AgentSession owner, IAgentHistoryObserver observer) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.UnsubscribeHistory(observer);
        }
    }

    /// <summary>Rough token estimate for one canonical history: one token per four UTF-8
    /// bytes, rounded up. The estimate is deliberately provider-independent; exact tokenizers
    /// are model-specific and would require shipping one per provider.</summary>
    private static long EstimateTokens(long bytes)
    {
        return bytes <= 0 ? 0 : (bytes + 3) / 4;
    }

    /// <summary>Instructions for the maintenance summarization call. They are product-neutral:
    /// the model compresses the transcript, and the durable summary replaces the replayed older
    /// turns; the raw turns stay in the transcript store.</summary>
    private const string CompactionInstructions =
        "You compress an ongoing coding-assistant conversation so it can continue with less context. " +
        "Write a factual summary of the turns below. Preserve the user's goals, constraints, and " +
        "decisions; file paths and identifiers that matter; completed tool outcomes; unresolved " +
        "problems; and the immediate next steps. Do not invent facts, do not add commentary, and " +
        "output only the summary.";

    private const int MaximumCompactionInstructionsCharacters = 16_384;

    /// <summary>Compacts history before the first model request of a run once the estimated
    /// usage reaches the configured fraction of the profile's context window. A failed summary
    /// is not a turn failure: the retained history is still bounded by the byte limits, and the
    /// turn proceeds uncompacted.</summary>
    private async Task TryAutoCompactAsync(AgentRunProfile profile, AgentRunId runId, CancellationToken cancellationToken)
    {
        var options = profile.Options;
        if (options.AutoCompactionThreshold <= 0) return;

        AgentTranscriptState snapshot;
        lock (_transcriptGate)
        {
            snapshot = _canonicalState;
        }

        if (snapshot.Turns.Length <= options.CompactionRetainTurns) return;
        long bytes = 0;
        foreach (var turn in snapshot.Turns) bytes += turn.RetainedByteCount;
        // Without a declared context window the configured history byte budget is the bound;
        // the same threshold then compacts before the hard limit evicts older turns.
        var overThreshold = profile.ContextWindow is { } capacity
            ? EstimateTokens(bytes) >= capacity * options.AutoCompactionThreshold
            : bytes >= options.MaxHistoryBytes * options.AutoCompactionThreshold;
        if (!overThreshold) return;

        try
        {
            await CompactCoreAsync(profile, "auto", cancellationToken, runId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // History stays bounded by MaxRetainedTurns/MaxHistoryBytes, so an unavailable
            // summarizer degrades to the pre-compaction behavior instead of failing the turn.
        }
    }

    /// <summary>Replaces older complete turns with one durable summary turn under the session's
    /// run reservation. The summary call is a maintenance model request: it is not recorded in
    /// the canonical transcript and its private reasoning never enters the summary.</summary>
    private async Task<AgentCompactionResult> CompactCoreAsync(
        AgentRunProfile profile,
        string trigger,
        CancellationToken cancellationToken,
        AgentRunId? runId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(trigger);
        var options = profile.Options;
        AgentTranscriptState snapshot;
        lock (_transcriptGate)
        {
            snapshot = _canonicalState;
        }

        var cutoff = Math.Max(0, snapshot.Turns.Length - Math.Min(options.CompactionRetainTurns,
            snapshot.Turns.Length));
        if (cutoff <= 0) return new AgentCompactionResult(0, snapshot.Turns.Length, 0);

        var input = RenderSummaryInput(snapshot.Turns, cutoff, options.CompactionInputCharacters);
        if (input.Length == 0) return new AgentCompactionResult(0, snapshot.Turns.Length, 0);

        if (options.Lifecycle is { } observer)
            await NotifyAsync(observer, new AgentLifecycleEvent(
                "compaction.before",
                Id.Value,
                runId?.Value,
                Trigger: trigger,
                TurnCount: snapshot.Turns.Length,
                CutoffTurns: cutoff,
                RetainedTurns: snapshot.Turns.Length - cutoff), cancellationToken).ConfigureAwait(false);

        var instructions = CompactionInstructions;
        if (options.ComposeCompactionInstructions is { } compose)
        {
            try
            {
                var composed = await compose(
                    new AgentCompactionComposeRequest(
                        Id,
                        trigger,
                        snapshot.Turns.Length,
                        cutoff,
                        options.CompactionRetainTurns,
                        options.CompactionMaxSummaryCharacters,
                        options.CompactionInputCharacters),
                    cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(composed) &&
                    composed.Length <= MaximumCompactionInstructionsCharacters)
                    instructions = composed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // A missing or failing host composer degrades to the standalone default.
            }
        }

        var response = await profile.ChatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, "Conversation turns to summarize:\n\n" + input)],
            new ChatOptions { Instructions = instructions },
            cancellationToken).ConfigureAwait(false);
        var summary = string.Concat(response.Messages
                .SelectMany(static message => message.Contents)
                .OfType<TextContent>()
                .Select(static content => content.Text))
            .Trim();
        if (summary.Length == 0)
            throw new AgentUnsupportedResponseException("The model returned an empty history summary.");
        if (summary.Length > options.CompactionMaxSummaryCharacters)
            summary = string.Concat(
                summary.AsSpan(0, options.CompactionMaxSummaryCharacters - 1), "…");

        var summaryMessages = new ChatMessage[]
        {
            new(ChatRole.User, "[Conversation summary of earlier turns]\n\n" + summary),
            new(ChatRole.Assistant, "I will continue from the summary and the retained turns.")
        };
        var summaryUsage = AgentTurnUsage.FromDetails(response.Usage);
        var coverage = new AgentSummaryCoverage(
            snapshot.Turns.Take(cutoff).Select(static turn => turn.RunId.Value).ToImmutableArray(),
            snapshot.Turns.Skip(cutoff).Select(static turn => turn.RunId.Value).ToImmutableArray());
        var summaryTurn = AgentTranscriptCodec.DetachPrivateTurn(
            AgentRunId.Create(),
            profile.ModelIdentity,
            summaryMessages,
            summary: true,
            usage: summaryUsage,
            summaryRetainedTurns: coverage.RetainedRunIds.Length,
            summaryCoverage: coverage);
        AgentTranscriptState committed;
        if (_transcriptStore is not null)
            await _transcriptStore.AppendEncodedTurnAsync(
                Id,
                new AgentTranscriptTurn(
                    summaryTurn.RunId,
                    summaryMessages,
                    profile.ModelIdentity,
                    summary: true,
                    usage: summaryUsage)
                {
                    SummaryRetainedTurns = summaryTurn.SummaryRetainedTurns,
                    SummaryCoverage = coverage
                },
                AgentTranscriptCodec.CollectObjectReferences(summaryMessages), summaryTurn.CanonicalBytes).ConfigureAwait(false);

        lock (_transcriptGate)
        {
            // The run reservation excludes concurrent mutation; this guard protects an
            // implementation change that would break that invariant.
            if (_canonicalState.Version != snapshot.Version)
                throw new InvalidOperationException("The Agent history changed during compaction.");

            var builder = ImmutableArray.CreateBuilder<AgentTranscriptStateTurn>(
                snapshot.Turns.Length - cutoff + 1);
            builder.Add(summaryTurn);
            for (var index = cutoff; index < snapshot.Turns.Length; index++)
                builder.Add(snapshot.Turns[index]);

            committed = new AgentTranscriptState(
                Id,
                checked(snapshot.Version + 1),
                builder.ToImmutable());
            _canonicalState = committed;
            TrimChildReports();
        }

        PublishHistoryEvent(new AgentHistoryCompacted(
            Id,
            committed.Version,
            cutoff,
            committed.Turns.Length,
            trigger));
        if (options.Lifecycle is { } completedObserver)
            await NotifyAsync(completedObserver, new AgentLifecycleEvent(
                "compaction.after",
                Id.Value,
                runId?.Value,
                Trigger: trigger,
                SummarizedTurns: cutoff,
                RetainedTurns: committed.Turns.Length,
                SummaryCharacters: summary.Length), CancellationToken.None).ConfigureAwait(false);
        return new AgentCompactionResult(cutoff, committed.Turns.Length, summary.Length);
    }

    /// <summary>Renders the text of the older turns for the summarization request, bounded to
    /// the configured character budget. Only public conversation content is rendered: private
    /// reasoning never reaches the summary.</summary>
    private static string RenderSummaryInput(
        ImmutableArray<AgentTranscriptStateTurn> turns,
        int cutoff,
        int maximumCharacters)
    {
        var builder = new StringBuilder(Math.Min(maximumCharacters, 16_384));
        for (var index = 0; index < cutoff; index++)
        {
            foreach (var message in AgentTranscriptCodec.DeserializeMessages(turns[index].CanonicalBytes))
            {
                if (AgentRuntimeNotifications.SourceOf(message) is not null) continue;
                var role = message.Role == ChatRole.User
                    ? "User"
                    : message.Role == ChatRole.Assistant
                        ? "Assistant"
                        : message.Role.Value;
                foreach (var content in message.Contents)
                {
                    var text = content switch
                    {
                        TextContent { Text.Length: > 0 } textContent => textContent.Text,
                        FunctionCallContent call => $"[tool call] {call.Name}",
                        FunctionResultContent result => $"[tool result] {result.Result}",
                        _ => null
                    };
                    if (text is null) continue;
                    if (builder.Length > 0) builder.Append('\n');
                    builder.Append(role).Append(": ");
                    var remaining = maximumCharacters - builder.Length;
                    if (remaining <= 0)
                    {
                        builder.Append('…');
                        return builder.ToString();
                    }

                    if (text.Length > remaining)
                    {
                        builder.Append(text.AsSpan(0, Math.Max(0, remaining - 1))).Append('…');
                        return builder.ToString();
                    }

                    builder.Append(text);
                }
            }
        }

        return builder.ToString();
    }

    private async Task<PreparedRunResult> ExecuteRunAsync(AgentRun run, CancellationToken cancellationToken)
    {
        var profile = run.Profile;
        var options = profile.Options;
        ValidateModelCapabilities(profile, run.Tools.Count);
        var recordingClient = new RecordingChatClient(profile.ChatClient, _objectStore,
            profile.Capabilities.HasFlag(AgentModelCapabilities.ImageInput),
            profile.Capabilities.HasFlag(AgentModelCapabilities.DocumentInput), options.MaxBuiltinToolCalls);
        using var budget = options.MaxTurnDuration > TimeSpan.Zero
            ? new AgentTurnDurationBudget(options.MaxTurnDuration, cancellationToken, options.Clock)
            : null;
        var toolState = new RunToolState(this, run, recordingClient, options, _objectStore, budget);
        recordingClient.SetUpdateObserver(toolState.ObserveProviderUpdateAsync);
        using var functionClient = new FunctionInvokingChatClient(recordingClient)
        {
            AllowConcurrentInvocation = false,
            MaximumIterationsPerRequest = options.MaxModelIterationsPerTurn,
            MaximumConsecutiveErrorsPerRequest = 0,
            IncludeDetailedErrors = false,
            TerminateOnUnknownCalls = true,
            FunctionInvoker = toolState.InvokeAsync
        };

        var loopToken = budget?.Token ?? cancellationToken;
        try
        {
            await TryAutoCompactAsync(profile, run.Id, loopToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            budget?.IsExpired == true && !cancellationToken.IsCancellationRequested)
        {
            throw new AgentTurnDurationExceededException(options.MaxTurnDuration);
        }

        var history = GetCommittedChatMessages(options, out var skippedTurns);
        if (!options.RuntimeStateSources.IsDefaultOrEmpty ||
            history.Messages.Any(static message => AgentRuntimeNotifications.SourceOf(message) is not null))
        {
            recordingClient.Notifications = new AgentRuntimeNotifications(
                Id, options.RuntimeStateSources, history.Messages, toolState.AppendNotificationAsync);
        }
        if (skippedTurns > 0)
            PublishHistoryEvent(new AgentHistoryTrimmed(
                Id,
                history.Version,
                skippedTurns,
                history.RetainedTurns,
                "replay"));
        var prefixMessages = options.SystemInstructions
            .Select(static instruction => new ChatMessage(ChatRole.System, instruction)).ToList();
        prefixMessages.AddRange(history.Messages);
        var requestMessages = new List<ChatMessage>(prefixMessages.Count + 1);
        requestMessages.AddRange(prefixMessages);
        requestMessages.Add(run.UserMessage);
        // Hosted tools are declared alongside the local functions but executed by the provider;
        // they never enter the local registry and no call for them reaches the runtime.
        var requestTools = new List<AITool>(run.Tools.Count + profile.HostedTools.Count);
        requestTools.AddRange(run.Tools.Values);
        requestTools.AddRange(profile.HostedTools);
        var chatOptions = new ChatOptions
        {
            Instructions = options.SystemPrompt,
            Tools = requestTools,
            AllowMultipleToolCalls = true
        };
        if (options.MaxBuiltinToolCalls is { } maxBuiltinToolCalls)
        {
            chatOptions.AdditionalProperties ??= [];
            chatOptions.AdditionalProperties[AgentChatOptionKeys.MaxBuiltinToolCalls] = maxBuiltinToolCalls;
        }
        try
        {
            var continuationAttempt = 0;
            while (true)
            {
                toolState.BeginModelRequest();
                try
                {
                    await foreach (var _ in functionClient
                                       .GetStreamingResponseAsync(requestMessages, chatOptions, loopToken)
                                       .ConfigureAwait(false))
                    {
                    }
                }
                catch (AgentModelIterationLimitExceededException)
                {
                    // The model exhausted its per-turn iteration budget while requesting tools. The loop
                    // stopped at a clean boundary (all completed tool rounds are recorded), so the run
                    // commits partial progress below instead of failing the whole turn.
                }
                catch (OperationCanceledException) when (
                    budget?.IsExpired == true && !cancellationToken.IsCancellationRequested)
                {
                    if (run.InterruptOnDurationExpiry)
                    {
                        run.InterruptedTurnMessages = toolState.BuildInterruptedMessages();
                        run.InterruptedUsage = toolState.BuildUsage();
                        run.InterruptedToolPresentations = toolState.BuildToolPresentations();
                    }

                    throw new AgentTurnDurationExceededException(options.MaxTurnDuration);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    run.InterruptedTurnMessages = toolState.BuildInterruptedMessages();
                    run.InterruptedUsage = toolState.BuildUsage();
                    run.InterruptedToolPresentations = toolState.BuildToolPresentations();
                    throw;
                }
                catch (AgentException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw new AgentProviderException(exception);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var (turnMessages, truncated) = await toolState.BuildCompletedMessagesAsync(cancellationToken)
                    .ConfigureAwait(false);

                if (!truncated && options.TurnStop is { } turnStop &&
                    continuationAttempt < options.MaxTurnStopContinuations &&
                    recordingClient.IterationCount < options.MaxModelIterationsPerTurn &&
                    toolState.ToolCallCount < options.MaxToolCallsPerTurn &&
                    toolState.ResponseCharacters < options.MaxResponseCharacters &&
                    budget?.IsExpired != true)
                {
                    var assistantText = BoundText(
                        ExtractText(turnMessages[^1]), 16_384);
                    var request = new AgentTurnStopRequest(
                        Id,
                        run.Id,
                        ParentRun is not null ? AgentRunKind.Child :
                            IsDetachedChild ? AgentRunKind.Detached : AgentRunKind.Root,
                        continuationAttempt,
                        options.MaxTurnStopContinuations,
                        assistantText,
                        toolState.ToolsInvoked());
                    run.InterruptOnDurationExpiry = true;
                    AgentTurnStopDecision decision;
                    try
                    {
                        decision = await turnStop(request, loopToken).ConfigureAwait(false)
                            ?? AgentTurnStopDecision.Accept;
                        loopToken.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (
                        budget?.IsExpired == true && !cancellationToken.IsCancellationRequested)
                    {
                        run.InterruptedTurnMessages = toolState.BuildInterruptedMessages();
                        run.InterruptedUsage = toolState.BuildUsage();
                        run.InterruptedToolPresentations = toolState.BuildToolPresentations();
                        throw new AgentTurnDurationExceededException(options.MaxTurnDuration);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        run.InterruptedTurnMessages = toolState.BuildInterruptedMessages();
                        run.InterruptedUsage = toolState.BuildUsage();
                        run.InterruptedToolPresentations = toolState.BuildToolPresentations();
                        throw;
                    }
                    catch (Exception exception)
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            "TurnStop verification hook failed for session {0}: {1}",
                            Id.Value,
                            exception.Message);
                        decision = AgentTurnStopDecision.Accept;
                    }

                    var feedback = decision is { Action: AgentTurnStopAction.Continue, Feedback: { } rawFeedback }
                        ? BoundText(SanitizeFeedbackText(rawFeedback), 6_144)
                        : string.Empty;
                    if (decision.Action == AgentTurnStopAction.Continue &&
                        !string.IsNullOrWhiteSpace(feedback) &&
                        continuationAttempt < options.MaxTurnStopContinuations &&
                        recordingClient.IterationCount < options.MaxModelIterationsPerTurn)
                    {
                        var nextContinuationAttempt = continuationAttempt + 1;
                        var reason = decision.Reason is { } rawReason
                            ? BoundText(SanitizeInlineText(rawReason), 1_024)
                            : null;
                        if (string.IsNullOrEmpty(reason)) reason = null;
                        var feedbackProperties = new AdditionalPropertiesDictionary
                        {
                            [AgentTranscriptCodec.ContinuationFeedbackPropertyName] = true,
                            [AgentTranscriptCodec.ContinuationAttemptPropertyName] = nextContinuationAttempt,
                            [AgentTranscriptCodec.ContinuationMaxPropertyName] = options.MaxTurnStopContinuations
                        };
                        if (reason is not null)
                            feedbackProperties[AgentTranscriptCodec.ContinuationReasonPropertyName] = reason;
                        var feedbackMessage = new ChatMessage(ChatRole.User, feedback)
                        {
                            AdditionalProperties = feedbackProperties
                        };
                        toolState.AppendContinuationFeedback(feedbackMessage);
                        await run.WriteEventAsync(
                            sequence => new AgentTurnContinuationRequested(
                                run.Id,
                                sequence,
                                nextContinuationAttempt,
                                options.MaxTurnStopContinuations,
                                feedback,
                                reason),
                            cancellationToken).ConfigureAwait(false);
                        continuationAttempt = nextContinuationAttempt;
                        requestMessages = new List<ChatMessage>(
                            prefixMessages.Count + turnMessages.Count + 1);
                        requestMessages.AddRange(prefixMessages);
                        requestMessages.AddRange(turnMessages);
                        requestMessages.Add(feedbackMessage);
                        // The rebuilt request already contains all earlier notifications.
                        recordingClient.Notifications?.ResetInsertions();
                        continue;
                    }
                }
                else if (!truncated && options.TurnStop is not null &&
                         options.MaxTurnStopContinuations > 0 &&
                         continuationAttempt >= options.MaxTurnStopContinuations)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "TurnStop continuation limit reached for session {0}; forcing completion.",
                        Id.Value);
                }

                if (truncated)
                    await run.WriteEventAsync(
                        sequence => new AgentTurnTruncated(run.Id, sequence),
                        cancellationToken).ConfigureAwait(false);

                return new PreparedRunResult(turnMessages, turnMessages[^1], truncated, toolState.BuildUsage(),
                    toolState.BuildToolPresentations());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            run.InterruptedTurnMessages = toolState.BuildInterruptedMessages();
            run.InterruptedUsage = toolState.BuildUsage();
            run.InterruptedToolPresentations = toolState.BuildToolPresentations();
            throw;
        }
    }

    private static string ExtractText(ChatMessage message)
    {
        return string.Concat(message.Contents.OfType<TextContent>().Select(static content => content.Text));
    }

    private static string BoundText(string text, int maximumCharacters)
    {
        if (text.Length <= maximumCharacters) return text;
        var length = maximumCharacters - 1;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }

    private static string SanitizeFeedbackText(string text) => SanitizeText(text, preserveLineBreaks: true);

    private static string SanitizeInlineText(string text) => SanitizeText(text, preserveLineBreaks: false);

    private static string SanitizeText(string text, bool preserveLineBreaks)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (preserveLineBreaks && rune.Value is '\n' or '\r' or '\t')
            {
                builder.Append(rune.ToString());
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            builder.Append(category is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                ? " "
                : rune.ToString());
        }

        return builder.ToString().Trim();
    }

    private async ValueTask<CommitOutcome> CommitTurnAsync(
        AgentRunId runId,
        IReadOnlyList<ChatMessage> turnMessages,
        AgentSessionOptions options,
        AgentModelIdentity? modelIdentity,
        bool truncated,
        AgentAuthoredInput? authoredInput,
        AgentTurnUsage? usage = null,
        ImmutableArray<AgentChildRunReport> childReports = default,
        ImmutableArray<AgentToolPresentation> toolPresentations = default)
    {
        var detachedTurn = AgentTranscriptCodec.DetachPrivateTurn(runId, modelIdentity, turnMessages, truncated,
            authoredInput, usage: usage, toolPresentations: toolPresentations);
        AgentTranscriptState committed;
        int evictedTurns;
        // The durable store commits before the in-memory state changes, so a store failure
        // rolls the turn back instead of leaving memory ahead of persisted history.
        if (_transcriptStore is not null)
            await _transcriptStore.AppendEncodedTurnAsync(
                Id,
                new AgentTranscriptTurn(runId, turnMessages, modelIdentity, truncated, usage: usage)
                {
                    AuthoredInput = authoredInput,
                    ChildReports = childReports.IsDefault ? [] : childReports,
                    ToolPresentations = toolPresentations.IsDefault ? [] : toolPresentations
                },
                AgentTranscriptCodec.CollectObjectReferences(turnMessages), detachedTurn.CanonicalBytes).ConfigureAwait(false);

        lock (_transcriptGate)
        {
            if (!childReports.IsDefaultOrEmpty)
                foreach (var report in childReports)
                {
                    _childReports.Enqueue((runId, report));
                    if (_childReports.Count > AgentChildRunReport.MaximumSessionReports) _childReports.Dequeue();
                }

            var builder = _canonicalState.Turns.ToBuilder();
            builder.Add(detachedTurn);
            long historyBytes = 0;
            foreach (var turn in builder) historyBytes += turn.RetainedByteCount;
            evictedTurns = 0;
            while (builder.Count - evictedTurns > options.MaxRetainedTurns ||
                   historyBytes > options.MaxHistoryBytes)
            {
                historyBytes -= builder[evictedTurns].RetainedByteCount;
                evictedTurns++;
            }
            if (evictedTurns > 0) builder.RemoveRange(0, evictedTurns);

            committed = new AgentTranscriptState(
                Id,
                checked(_canonicalState.Version + 1),
                builder.ToImmutable());
            _canonicalState = committed;
            if (evictedTurns > 0) TrimChildReports();
        }

        return new CommitOutcome(
            committed,
            evictedTurns,
            committed.Turns.Length);
    }

    private void RecordDetachedResult(AgentSubagentResult result)
    {
        var report = AgentChildRunReport.FromResult(result);
        if (_transcriptStore is IDetachedReportStore store) store.SaveDetachedReport(Id, report);
        lock (_transcriptGate)
        {
            _childReports.Enqueue((null, report));
            if (_childReports.Count > AgentChildRunReport.MaximumSessionReports) _childReports.Dequeue();
        }
    }

    private void TrimChildReports()
    {
        if (_childReports.Count == 0) return;
        var visible = _canonicalState.Turns.Select(static turn => turn.RunId).ToHashSet();
        for (var count = _childReports.Count; count > 0; count--)
        {
            var item = _childReports.Dequeue();
            if (item.Parent is not { } parent || visible.Contains(parent)) _childReports.Enqueue(item);
        }
    }

    internal AgentChildRunReport[] GetRecentChildReports()
    {
        lock (_transcriptGate) return [.. _childReports.Reverse().Select(static item => item.Report)];
    }

    private sealed record CommitOutcome(AgentTranscriptState State, int EvictedTurns, int RetainedTurns);

    private void PublishTrimEvent(CommitOutcome commit)
    {
        if (commit.EvictedTurns == 0) return;
        PublishHistoryEvent(new AgentHistoryTrimmed(
            Id,
            commit.State.Version,
            commit.EvictedTurns,
            commit.RetainedTurns,
            "evicted"));
    }


    private async ValueTask<AgentRunResult> CommitRunAsync(AgentRun run, PreparedRunResult prepared)
    {
        var modelIdentity = run.Profile.ModelIdentity;
        var userMessage = AgentTranscriptCodec.CreatePublicMessage(run.UserMessage);
        var assistantMessage = AgentTranscriptCodec.CreatePublicMessage(prepared.AssistantMessage);
        var commit = await CommitTurnAsync(
            run.Id,
            prepared.TurnMessages,
            run.Profile.Options,
            modelIdentity,
            prepared.Truncated,
            run.AuthoredInput,
            AgentTurnUsage.FromDetails(prepared.Usage),
            run.GetChildReports(),
            prepared.ToolPresentations).ConfigureAwait(false);
        PublishTrimEvent(commit);
        return new AgentRunResult(
            run.Id,
            userMessage,
            assistantMessage,
            AgentTranscriptCodec.CreatePublicTranscript(commit.State),
            modelIdentity,
            prepared.Truncated,
            prepared.Usage)
        {
            Images = prepared.TurnMessages.SelectMany(AgentMedia.References)
                .DistinctBy(static item => item.Sha256).Take(AgentMedia.MaximumImages).ToArray()
        };
    }

    private ReplayedHistory GetCommittedChatMessages(AgentSessionOptions options, out int skippedTurns)
    {
        AgentTranscriptState snapshot;
        lock (_transcriptGate)
        {
            snapshot = _canonicalState;
        }

        // Committed turns are immutable and cache their detached serialization, so replay
        // deserializes each turn into fresh instances (the provider may mutate what it receives)
        // instead of re-serializing the whole history per request. The cached bytes were
        // validated at commit time and deserialize products cannot reintroduce inline binary
        // content, so re-validation is unnecessary.
        // Restored histories and profile changes can exceed this run's current limits.
        // Select a complete-turn suffix without mutating the authoritative snapshot.
        var start = snapshot.Turns.Length;
        long historyBytes = 0;
        while (start > 0 && snapshot.Turns.Length - start < options.MaxRetainedTurns)
        {
            var nextBytes = snapshot.Turns[start - 1].MessageByteCount;
            if (historyBytes + nextBytes > options.MaxHistoryBytes) break;
            historyBytes += nextBytes;
            start--;
        }

        var messages = new List<ChatMessage>();
        for (var index = start; index < snapshot.Turns.Length; index++)
        {
            var turn = snapshot.Turns[index];
            IReadOnlyList<ChatMessage> turnMessages = AgentTranscriptCodec.DeserializeMessages(turn.CanonicalBytes);
            if (turn.Truncated) turnMessages = TrimTruncatedTurn(turnMessages);

            messages.AddRange(turnMessages);
        }

        skippedTurns = start;
        return new ReplayedHistory(messages, snapshot.Turns.Length - start, snapshot.Version);
    }

    private sealed record ReplayedHistory(
        IReadOnlyList<ChatMessage> Messages,
        int RetainedTurns,
        long Version);


    // A truncated turn ends with assistant tool calls that were never answered. Replaying them
    // would push stale requests into the next provider turn, so replay trims the unanswered tail.
    private static IReadOnlyList<ChatMessage> TrimTruncatedTurn(IReadOnlyList<ChatMessage> messages)
    {
        var trimmed = messages.ToList();
        while (trimmed.Count > 0)
        {
            if (trimmed[^1].Role == ChatRole.Assistant &&
                trimmed[^1].Contents.Count > 0 &&
                trimmed[^1].Contents.All(static content => content is FunctionCallContent))
            {
                trimmed.RemoveAt(trimmed.Count - 1);
                continue;
            }

            if (trimmed[^1].Role == ChatRole.User && (AgentTranscriptCodec.IsContinuationFeedback(trimmed[^1]) ||
                AgentRuntimeNotifications.SourceOf(trimmed[^1]) is not null))
            {
                trimmed.RemoveAt(trimmed.Count - 1);
                continue;
            }

            break;
        }

        if (trimmed.Count > 0 &&
            trimmed[^1].Role == ChatRole.Assistant &&
            trimmed[^1].Contents.OfType<FunctionCallContent>().Any())
        {
            var last = trimmed[^1];
            trimmed[^1] = new ChatMessage(
                last.Role,
                last.Contents.Where(static content => content is not FunctionCallContent).ToArray())
            {
                AuthorName = last.AuthorName,
                CreatedAt = last.CreatedAt,
                MessageId = last.MessageId
            };
        }

        return trimmed;
    }

    private static void ValidateInput(AgentTurn turn, AgentRunProfile profile)
    {
        var options = profile.Options;
        var characters = 0;
        var documents = 0;
        foreach (var content in turn.Contents)
        {
            if (content is null)
                throw new ArgumentException("Agent input contents cannot contain null items.", nameof(turn));

            switch (content)
            {
                case TextContent text:
                    characters = checked(characters + text.Text.Length);
                    break;
                case DataContent data when
                    string.Equals(data.MediaType, AgentBlobContent.MediaType, StringComparison.OrdinalIgnoreCase):
                    // A reference payload is small structured JSON; the represented bytes were
                    // already bounded when they were ingested into the object store.
                    AgentBlobContent.Validate(data);
                    characters = checked(characters + data.Data.Length);
                    if (AgentBlobContent.TryParse(data, out var descriptor) &&
                        string.Equals(descriptor.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
                        ValidateDocument(descriptor, profile, ref documents);
                    break;
                default:
                    throw new AgentUnsupportedResponseException(
                        $"Agent input content of type '{content.GetType().Name}' is not supported.");
            }
        }

        if (characters > options.MaxInputCharacters)
            throw new AgentInputLimitExceededException(characters, options.MaxInputCharacters);
    }

    private static void ValidateDocument(
        AgentObjectDescriptor descriptor,
        AgentRunProfile profile,
        ref int documents)
    {
        if (!profile.Capabilities.HasFlag(AgentModelCapabilities.DocumentInput))
            throw new AgentModelCapabilityException(
                AgentModelCapabilities.DocumentInput,
                profile.ModelIdentity);
        if (descriptor.Size is <= 0 or > AgentMedia.MaximumDocumentBytes)
            throw new AgentAttachmentLimitExceededException(
                "application/pdf",
                nameof(AgentMedia.MaximumDocumentBytes),
                descriptor.Size,
                AgentMedia.MaximumDocumentBytes);
        documents++;
        if (documents > AgentMedia.MaximumDocuments)
            throw new AgentAttachmentLimitExceededException(
                "application/pdf",
                nameof(AgentMedia.MaximumDocuments),
                documents,
                AgentMedia.MaximumDocuments);
    }

    private static void ValidateModelCapabilities(AgentRunProfile profile, int toolCount)
    {
        if ((profile.Capabilities & AgentModelCapabilities.StreamingText) == 0)
            throw new AgentModelCapabilityException(
                AgentModelCapabilities.StreamingText,
                profile.ModelIdentity);

        if (toolCount > 0 && (profile.Capabilities & AgentModelCapabilities.FunctionCalling) == 0)
            throw new AgentModelCapabilityException(
                AgentModelCapabilities.FunctionCalling,
                profile.ModelIdentity);
    }

    private static ImmutableDictionary<string, AIFunction> CreateToolRegistry(IEnumerable<AIFunction>? source)
    {
        var builder = ImmutableDictionary.CreateBuilder<string, AIFunction>(StringComparer.Ordinal);
        foreach (var function in source ?? [])
        {
            ArgumentNullException.ThrowIfNull(function);
            if (!IsValidToolName(function.Name))
                throw new ArgumentException(
                    "Tool names must contain 1 to 64 ASCII letters, digits, underscores, or hyphens.",
                    nameof(source));

            if (function.JsonSchema.ValueKind != JsonValueKind.Object ||
                !function.JsonSchema.TryGetProperty("type", out var schemaType) ||
                schemaType.ValueKind != JsonValueKind.String ||
                !string.Equals(schemaType.GetString(), "object", StringComparison.Ordinal))
                throw new ArgumentException("A tool input schema must describe a JSON object.", nameof(source));

            if (!builder.TryAdd(function.Name, function))
                throw new ArgumentException($"An Agent tool named '{function.Name}' is already registered.",
                    nameof(source));
        }

        return builder.ToImmutable();
    }

    private static bool IsValidToolName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64) return false;

        foreach (var character in name)
            if (character is not (>= 'A' and <= 'Z') and not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and
                not '_' and not '-')
                return false;

        return true;
    }

    internal IDisposable ReserveMutation()
    {
        if (Interlocked.CompareExchange(ref _runInProgress, 1, 0) != 0)
            throw new AgentTurnInProgressException();
        return new MutationReservation(this);
    }

    private sealed class MutationReservation(AgentSession session) : IDisposable
    {
        private AgentSession? _session = session;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _session, null) is { } active)
                Volatile.Write(ref active._runInProgress, 0);
        }
    }

    private void ReleaseRun()
    {
        Volatile.Write(ref _activeRun, null);
        Volatile.Write(ref _runInProgress, 0);
    }

    /// <summary>Exposes a spawner bound to the session's in-flight run, or null when no run
    /// is active. An orchestration surface outside the agent (the control channel's model
    /// endpoints) resolves its spawn to this spawner first, so a child spawned while a turn
    /// executes is a run-owned child with the full ADR 0030 semantics — join-before-complete,
    /// per-turn budget — instead of a detached one.</summary>
    internal IAgentSubagentSpawner? TryCreateActiveRunSpawner()
    {
        if (Volatile.Read(ref _activeRun) is not { } run) return null;
        return run.IsClosing ? null : run.CreateSpawner();
    }

    private sealed class FixedAgentRunProfileProvider(AgentRunProfile profile) : IAgentRunProfileProvider
    {
        public Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IAgentRunProfileLease>(new FixedAgentRunProfileLease(profile));
        }
    }

    private sealed class FixedAgentRunProfileLease(AgentRunProfile profile) : IAgentRunProfileLease
    {
        public AgentRunProfile Profile { get; } = profile;

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RunToolState(
        AgentSession owner,
        AgentRun run,
        RecordingChatClient recordingClient,
        AgentSessionOptions options,
        IAgentObjectStore? objectStore,
        AgentTurnDurationBudget? budget)
    {
        private readonly Dictionary<string, ToolInvocationRecord> _calls = new(StringComparer.Ordinal);
        private readonly List<ChatMessage> _intermediateMessages = [];
        private readonly Dictionary<string, JsonElement> _toolPresentations = new(StringComparer.Ordinal);
        private readonly Dictionary<(int Iteration, string MessageId), AgentMessageId> _messageIds = [];
        private readonly HashSet<int> _publishedIterations = [];
        private int _responseCharacters;

        internal int ResponseCharacters => _responseCharacters;
        private int _toolCallCount;
        private int _deferredIteration = -1;
        private int _modelRequestIterationOffset;
        private readonly List<string> _toolsInvoked = [];
        private UsageDetails? _usage;

        internal int ToolCallCount => _toolCallCount;

        internal void BeginModelRequest()
        {
            _modelRequestIterationOffset = recordingClient.IterationCount;
        }

        internal IReadOnlyList<string> ToolsInvoked() => _toolsInvoked.ToArray();

        internal ImmutableArray<AgentToolPresentation> BuildToolPresentations() =>
            [.. _toolPresentations.Select(pair => new AgentToolPresentation(pair.Key, pair.Value))];

        internal void AppendContinuationFeedback(ChatMessage feedback)
        {
            _intermediateMessages.Add(feedback);
        }

        internal async ValueTask AppendNotificationAsync(ChatMessage message, CancellationToken cancellationToken)
        {
            _intermediateMessages.Add(message);
            var index = _intermediateMessages.Count;
            await run.WriteEventAsync(sequence => new AgentRuntimeNotification(
                run.Id, sequence, message.Text, index), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Accumulates the provider-reported token usage. Usage chunks carry no
        /// text, so this must run before the text fast-path in the update observer.</summary>
        private void AccumulateUsage(ChatResponseUpdate update)
        {
            foreach (var usage in update.Contents.OfType<UsageContent>())
                _usage = Accumulate(_usage, usage.Details);
        }

        /// <summary>Sums two usage reports; a counter neither report observed stays unknown
        /// instead of becoming an authoritative zero.</summary>
        private static UsageDetails Accumulate(UsageDetails? total, UsageDetails reported)
        {
            AdditionalPropertiesDictionary<long>? counts = null;
            if (total?.AdditionalCounts is { Count: > 0 } previous)
            {
                counts = [];
                foreach (var (name, count) in previous) counts[name] = count;
            }

            if (reported.AdditionalCounts is { Count: > 0 } additional)
            {
                counts ??= [];
                foreach (var (name, count) in additional)
                    counts[name] = (counts.TryGetValue(name, out var existing) ? existing : 0) + count;
            }

            return new UsageDetails
            {
                InputTokenCount = Sum(total?.InputTokenCount, reported.InputTokenCount),
                OutputTokenCount = Sum(total?.OutputTokenCount, reported.OutputTokenCount),
                TotalTokenCount = Sum(total?.TotalTokenCount, reported.TotalTokenCount),
                CachedInputTokenCount = Sum(total?.CachedInputTokenCount, reported.CachedInputTokenCount),
                ReasoningTokenCount = Sum(total?.ReasoningTokenCount, reported.ReasoningTokenCount),
                AdditionalCounts = counts
            };
        }

        private static long? Sum(long? total, long? reported) =>
            total is null && reported is null ? null : (total ?? 0) + (reported ?? 0);

        /// <summary>The run's summed token usage, or <see langword="null" /> when the
        /// provider reported none.</summary>
        internal UsageDetails? BuildUsage()
        {
            var usage = _usage;
            return usage is null || usage.InputTokenCount is null && usage.OutputTokenCount is null &&
                usage.TotalTokenCount is null && usage.CachedInputTokenCount is null &&
                usage.ReasoningTokenCount is null && usage.AdditionalCounts is not { Count: > 0 }
                    ? null
                    : usage;
        }

        internal async ValueTask<object?> InvokeAsync(
            FunctionInvocationContext invocation,
            CancellationToken cancellationToken)
        {
            if (!run.Tools.TryGetValue(invocation.Function.Name, out var function) ||
                !ReferenceEquals(function, invocation.Function))
                throw new AgentToolArgumentsException("The model requested an unregistered Agent tool.");

            var recordedIteration = checked(_modelRequestIterationOffset + invocation.Iteration + 1);
            if (recordedIteration >= options.MaxModelIterationsPerTurn)
                throw new AgentModelIterationLimitExceededException(
                    options.MaxModelIterationsPerTurn);
            EnsureIterationCalls(recordedIteration);
            await PublishIterationMessagesAsync(recordedIteration, cancellationToken).ConfigureAwait(false);
            var callContent = invocation.CallContent;
            if (callContent.Exception is not null)
                throw new AgentToolArgumentsException(
                    $"The model supplied malformed arguments for tool '{function.Name}'.",
                    callContent.Exception);

            if (!_calls.TryGetValue(callContent.CallId, out var record) ||
                !ReferenceEquals(record.Function, function))
                throw new AgentToolArgumentsException(
                    "The function invoker could not correlate the requested Agent tool.");

            await run.WriteEventAsync(
                sequence => new AgentToolStarted(
                    run.Id,
                    sequence,
                    record.CallId,
                    function.Name,
                    record.Arguments)
                { TranscriptCallId = record.ProviderCallId },
                cancellationToken).ConfigureAwait(false);

            if (_deferredIteration == recordedIteration)
            {
                var deferred = ToolJson.CreateFailureEnvelope(
                    "tool_deferred_for_request", "A request is pending. Check list_requests before retrying this tool.");
                return await PublishResultAsync(record, deferred, cancellationToken).ConfigureAwait(false);
            }

            AgentLifecycleEvent ToolEvent(string name, string? status = null, JsonElement? result = null) =>
                new(name, owner.Id.Value, run.Id.Value, status, record.CallId.Value, function.Name, record.Arguments, result);

            var policyDecision = options.ToolPreInvoke is { } preInvoke
                ? await EvaluateToolPreInvokeAsync(preInvoke, ToolEvent("tool.before"), cancellationToken)
                    .ConfigureAwait(false)
                : AgentToolPreInvokeDecision.Allow;
            if (policyDecision.Action == AgentToolPreInvokeAction.Deny)
                return await FinishDeniedAsync(
                    record, policyDecision.Reason ?? "The tool call was denied by a policy hook.", cancellationToken)
                    .ConfigureAwait(false);
            var escalationReason = policyDecision.Action == AgentToolPreInvokeAction.RequireApproval
                ? policyDecision.Reason ?? "A tool policy hook requires approval."
                : null;

            // Approval gate (IAgentToolApprovalGate): the model has asked for the tool and
            // nothing has happened yet, so this is the only safe suspension point. A denial is
            // a recoverable tool failure — the model sees tool_denied and the turn continues.
            // The gate runs outside any lock and owns its own bounded wait.
            if (options.ToolApproval is { } approval)
            {
                var decision = await ApproveAsync(approval, function, record, escalationReason, cancellationToken)
                    .ConfigureAwait(false);
                if (!decision.Approved)
                    return await FinishDeniedAsync(record, decision.Reason, cancellationToken)
                        .ConfigureAwait(false);
            }
            else if (escalationReason is not null)
            {
                return await FinishDeniedAsync(
                    record,
                    "A tool policy hook requires approval, but no approval gate is available.",
                    cancellationToken).ConfigureAwait(false);
            }

            var progressCount = 0;
            var context = new AgentToolContext(
                owner.Id,
                run.Id,
                record.CallId,
                async (content, token) =>
                {
                    if (Interlocked.Increment(ref progressCount) > options.MaxToolProgressEventsPerCall)
                        throw new AgentToolLimitExceededException(
                            nameof(AgentSessionOptions.MaxToolProgressEventsPerCall),
                            options.MaxToolProgressEventsPerCall);

                    await run.WriteEventAsync(
                        sequence => new AgentToolProgress(
                            run.Id,
                            sequence,
                            record.CallId,
                            AgentTranscriptCodec.CreatePublicContent(content)),
                        token).ConfigureAwait(false);
                })
            {
                ParentRun = owner.ParentRun,
                SchemaRequestsEnabled = owner.ParentRun is not null ||
                    (!owner.IsDetachedChild && options.InteractionTools?.HumanRequests != false),
                HumanApprovalAllowed = run.HumanApprovalAllowed,
                PauseForApproval = () => budget?.Pause(),
                MaxToolResultBytes = options.MaxToolResultBytes,
                // Human waits are budget-exempt, so an interaction tool must not clamp its own
                // timeout to a budget that is paused for the whole wait.
                RemainingRunTime = options.InteractionTools?.Contains(function) == true
                    ? null
                    : budget?.Remaining,
                ReturnControl = () => _deferredIteration = recordedIteration
            };

            invocation.Arguments.Context ??= new Dictionary<object, object?>();
            invocation.Arguments.Context[typeof(AgentToolContext)] = context;
            if (options.Subagents is { MaxDepth: > 0 })
            {
                invocation.Arguments.Context[typeof(IAgentSubagentSpawner)] =
                    run.CreateSpawner();
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!_toolsInvoked.Contains(function.Name)) _toolsInvoked.Add(function.Name);
            JsonElement envelope;
            var successResult = true;
            // request_input and its task-plane siblings are human waits: the turn's work
            // budget is suspended while one of them blocks, matching the approval gate.
            using (options.InteractionTools?.Contains(function) == true ? budget?.Pause() : null)
            {
                try
                {
                    var result = await function.InvokeAsync(invocation.Arguments, cancellationToken).ConfigureAwait(false);
                    envelope = result switch
                    {
                        null => ToolJson.CreateSuccessEnvelope(null),
                        JsonElement element => ToolJson.CreateSuccessEnvelope(element),
                        _ => throw new InvalidOperationException(
                            $"AI function results must be JsonElement or null, but '{result.GetType().Name}' was returned.")
                    };
                }
                catch (AgentToolException exception)
                {
                    successResult = false;
                    envelope = ToolJson.CreateFailureEnvelope(exception.Code, exception.Message);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (options.Lifecycle is { } cancelledObserver)
                        await NotifyAsync(cancelledObserver, ToolEvent("tool.after", "cancelled"),
                            CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (AgentException)
                {
                    await PublishTerminalFailureAsync(record.CallId, cancellationToken).ConfigureAwait(false);
                    if (options.Lifecycle is { } failedObserver)
                        await NotifyAsync(failedObserver, ToolEvent("tool.after", "failed"),
                            CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (Exception exception)
                {
                    await PublishTerminalFailureAsync(record.CallId, cancellationToken).ConfigureAwait(false);
                    if (options.Lifecycle is { } failedObserver)
                        await NotifyAsync(failedObserver, ToolEvent("tool.after", "failed"),
                            CancellationToken.None).ConfigureAwait(false);
                    throw new AgentToolInvocationException(function.Name, exception);
                }
            }

            var images = successResult ? context.Images : [];
            if (images.Count > 0) envelope = AgentMedia.AddReferences(envelope, images);

            string? transformNote = null;
            if (options.ToolPostInvokeTransform is { } transform)
            {
                var appliedReplacement = false;
                AgentToolPostInvokeTransformDecision transformDecision;
                try
                {
                    transformDecision = await transform(
                        new AgentToolPostInvokeTransformRequest(
                            owner.Id,
                            run.Id,
                            record.CallId,
                            record.ProviderCallId,
                            function.Name,
                            record.Arguments.Clone(),
                            successResult ? "succeeded" : "failed",
                            envelope.Clone()),
                        cancellationToken).ConfigureAwait(false) ?? AgentToolPostInvokeTransformDecision.Keep;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (options.Lifecycle is { } cancelledObserver)
                        await NotifyAsync(cancelledObserver,
                            ToolEvent("tool.after", "cancelled"),
                            CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (Exception)
                {
                    transformDecision = AgentToolPostInvokeTransformDecision.Keep;
                }

                if (transformDecision is { Action: AgentToolPostInvokeTransformAction.Replace, Result: { } replacement })
                {
                    if (AgentToolPostInvokeValidation.IsValidReplacement(envelope, replacement, out var rejection))
                    {
                        envelope = replacement.Clone();
                        appliedReplacement = true;
                    }
                    else
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            "Agent tool post-invoke replacement rejected: {0}", rejection);
                    }
                }

                if ((transformDecision.Action != AgentToolPostInvokeTransformAction.Replace ||
                     appliedReplacement) &&
                    !string.IsNullOrWhiteSpace(transformDecision.Note))
                {
                    var boundedNote = BoundText(SanitizeInlineText(transformDecision.Note), 1_024);
                    if (boundedNote.Length > 0)
                    {
                        transformNote = boundedNote;
                        System.Diagnostics.Trace.TraceInformation(
                            "Agent tool post-invoke transform note: {0}", boundedNote);
                    }
                }
            }

            var envelopeStatus = AgentToolPostInvokeValidation.StatusOf(envelope);
            successResult = string.Equals(envelopeStatus, "ok", StringComparison.Ordinal);
            var envelopeStatusLabel = envelopeStatus switch
            {
                "ok" => "succeeded",
                "cancelled" => "cancelled",
                _ => "failed"
            };
            var retainedImages = AgentMedia.References(new ChatMessage(
                ChatRole.Tool,
                [new FunctionResultContent(record.ProviderCallId, envelope)])).ToArray();

            if (Encoding.UTF8.GetByteCount(envelope.GetRawText()) > options.MaxToolResultBytes)
            {
                // An oversized success result is preserved whole in the object store and replaced
                // by a truncated preview envelope; failures and stores-less configurations keep
                // the original typed limit failure.
                if (objectStore is null || !successResult)
                {
                    await PublishTerminalFailureAsync(record.CallId, cancellationToken).ConfigureAwait(false);
                    if (options.Lifecycle is { } failedObserver)
                        await NotifyAsync(failedObserver,
                            ToolEvent("tool.after", successResult ? "failed" : envelopeStatusLabel),
                            CancellationToken.None).ConfigureAwait(false);
                    throw new AgentToolLimitExceededException(
                        nameof(AgentSessionOptions.MaxToolResultBytes),
                        options.MaxToolResultBytes);
                }

                AgentObjectDescriptor descriptor;
                try
                {
                    descriptor = objectStore.Ingest(
                        new MemoryStream(Encoding.UTF8.GetBytes(envelope.GetRawText()), writable: false));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (options.Lifecycle is { } cancelledObserver)
                        await NotifyAsync(cancelledObserver,
                            ToolEvent("tool.after", "cancelled"),
                            CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                catch (Exception)
                {
                    if (options.Lifecycle is { } failedObserver)
                        await NotifyAsync(failedObserver,
                            ToolEvent("tool.after", successResult ? "failed" : envelopeStatusLabel),
                            CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                envelope = AgentMedia.AddReferences(ToolJson.CreateTruncatedSuccessEnvelope(
                    descriptor.Sha256, descriptor.Size, "application/json"), retainedImages);
            }

            if (options.Lifecycle is { } after)
                await NotifyAsync(after,
                    ToolEvent("tool.after", envelopeStatusLabel, envelope),
                    CancellationToken.None).ConfigureAwait(false);

            var presentation = await ResolvePresentationAsync(context, record, envelope, cancellationToken)
                .ConfigureAwait(false);
            if (presentation is { } snapshot) _toolPresentations[record.ProviderCallId] = snapshot;

            return await PublishResultAsync(record, envelope, cancellationToken, transformNote, presentation)
                .ConfigureAwait(false);
        }

        private async ValueTask<JsonElement?> ResolvePresentationAsync(
            AgentToolContext context,
            ToolInvocationRecord record,
            JsonElement envelope,
            CancellationToken cancellationToken)
        {
            if (!options.ToolPresentationsEnabled ||
                options.OutputTarget is { Kind: AgentOutputTargetKind.ParentAgent or AgentOutputTargetKind.Unattended })
                return null;
            JsonElement? presentation = context.ToolPresentation;
            if (presentation is null && options.ToolPresentation is { } hook)
            {
                try
                {
                    presentation = await hook(new AgentToolPresentationRequest(
                        owner.Id, record.CallId, record.Function.Name,
                        record.Arguments.Clone(), envelope.Clone()), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    presentation = null;
                }
            }
            if (presentation is not { ValueKind: JsonValueKind.Object } value) return null;
            if (Encoding.UTF8.GetByteCount(value.GetRawText()) > options.MaxToolPresentationBytes) return null;
            return value.Clone();
        }

        private async ValueTask<JsonElement> PublishResultAsync(
            ToolInvocationRecord record,
            JsonElement envelope,
            CancellationToken cancellationToken,
            string? note = null,
            JsonElement? presentation = null)
        {
            var toolMessage = new ChatMessage(
                ChatRole.Tool,
                [new FunctionResultContent(record.ProviderCallId, envelope)]);
            if (!string.IsNullOrWhiteSpace(note))
                toolMessage.AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [AgentTranscriptCodec.ToolTransformNotePropertyName] = note
                };
            _intermediateMessages.Add(toolMessage);
            await run.WriteEventAsync(
                sequence => new AgentToolFinished(run.Id, sequence, record.CallId, envelope)
                {
                    SupportsImageDelivery = run.OutputMedia.HasFlag(AgentOutputMedia.Image),
                    Note = note,
                    Presentation = presentation,
                    TranscriptCallId = record.ProviderCallId
                },
                cancellationToken).ConfigureAwait(false);

            return envelope;
        }

        /// <summary>Runs the approval gate for one call. The gate's own failures never escape as
        /// turn failures: an unexpected gate exception is a denial with a typed reason, because
        /// a broken approver must not be able to turn into silent execution.</summary>
        private async ValueTask<AgentToolApprovalDecision> ApproveAsync(
            AgentToolApprovalOptions approval,
            AIFunction function,
            ToolInvocationRecord record,
            string? escalationReason,
            CancellationToken cancellationToken)
        {
            var classification = AgentToolClassification.Resolve(function, record.Arguments);
            var requiresApproval = approval.Policy.RequiresApproval(
                function.Name,
                classification,
                out var requiredReason);

            if (!requiresApproval && escalationReason is null)
                return AgentToolApprovalDecision.Allow("The policy does not require approval.");

            var scope = approval.Memory is null ? null : AgentToolApprovalScope.Resolve(function, record.Arguments, owner.Id);
            if (escalationReason is null && scope is not null &&
                approval.Memory?.IsAllowed(owner.Id, function.Name, classification, scope) == true)
                return AgentToolApprovalDecision.Allow("The session already approved this target.");

            var approvalReason = escalationReason ?? requiredReason;

            await run.WriteEventAsync(
                sequence => new AgentToolApprovalRequested(
                    run.Id,
                    sequence,
                    record.CallId,
                    function.Name,
                    approvalReason,
                    record.Arguments),
                cancellationToken).ConfigureAwait(false);

            AgentToolApprovalDecision decision;
            using (budget?.Pause())
            {
                try
                {
                    decision = await approval.Gate.RequestApprovalAsync(
                        new AgentToolApprovalRequest(
                            owner.Id,
                            run.Id,
                            record.CallId,
                            function.Name,
                            record.Arguments.Clone(),
                            classification,
                            approvalReason)
                        {
                            HumanApprovalAllowed = run.HumanApprovalAllowed,
                            Scope = scope,
                            Escalated = escalationReason is not null
                        },
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The run ended while waiting; the caller's cancellation owns the outcome.
                    throw;
                }
                catch (Exception exception)
                {
                    decision = AgentToolApprovalDecision.Deny(
                        $"The approval gate failed: {exception.Message}");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (decision.Approved && scope is not null && AgentToolApprovalScope.Resolve(function, record.Arguments, owner.Id) != scope)
                decision = AgentToolApprovalDecision.Deny("The approval target changed while waiting for a decision.");

            // Report "remembered" only when something actually remembers it: a host that
            // configured no memory must not tell the UI the tool is allowed for the session.
            var remembered = decision is { Approved: true, AlwaysAllow: true } &&
                             escalationReason is null && scope is not null && approval.Memory is not null;
            if (remembered)
                approval.Memory?.AllowAlways(owner.Id, function.Name, classification, scope);

            await run.WriteEventAsync(
                sequence => new AgentToolApprovalResolved(
                    run.Id,
                    sequence,
                    record.CallId,
                    decision.Approved,
                    decision.Reason,
                    remembered),
                cancellationToken).ConfigureAwait(false);

            return decision;
        }

        /// <summary>Completes a denied call the same way a recoverable tool failure completes:
        /// one tool result for the model, one tool-finished event for the frontend, and the
        /// turn continues.</summary>
        /// <remarks>The reason is bounded here rather than at the gate, because it can carry
        /// text the gate did not author — a user's typed refusal, for instance. Unbounded, it
        /// would bypass the result-size limit every other result path obeys, then be committed
        /// to the transcript, counted against the history budget, retained for replay, and sent
        /// back to the provider on the next iteration.</remarks>
        private async ValueTask<JsonElement> FinishDeniedAsync(
            ToolInvocationRecord record,
            string reason,
            CancellationToken cancellationToken)
        {
            var envelope = ToolJson.CreateFailureEnvelope(
                "tool_denied",
                BoundDenialReason(reason));
            _intermediateMessages.Add(new ChatMessage(
                ChatRole.Tool,
                [new FunctionResultContent(record.ProviderCallId, envelope)]));
            await run.WriteEventAsync(
                sequence => new AgentToolFinished(run.Id, sequence, record.CallId, envelope)
                {
                    TranscriptCallId = record.ProviderCallId
                },
                cancellationToken).ConfigureAwait(false);
            return envelope;
        }

        /// <summary>The longest denial reason committed to the transcript. Generous for a
        /// sentence or two of explanation, far below any result-size limit.</summary>
        private const int MaximumDenialReasonCharacters = 4 * 1024;

        private static string BoundDenialReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) return "The tool call was denied.";
            return reason.Length <= MaximumDenialReasonCharacters
                ? reason
                : reason[..MaximumDenialReasonCharacters] + "…";
        }

        private async ValueTask PublishTerminalFailureAsync(
            AgentToolCallId callId,
            CancellationToken cancellationToken)
        {
            try
            {
                await run.WriteEventAsync(
                    sequence => new AgentToolFinished(
                        run.Id,
                        sequence,
                        callId,
                        ToolJson.CreateFailureEnvelope(
                            "tool_execution_failed",
                            "The tool failed unexpectedly.")),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (AgentRunCompletedException)
            {
                // The run already terminated, so no failure envelope can be delivered; the
                // terminal cause in flight must not be replaced by a delivery failure.
            }
        }

        internal async ValueTask ObserveProviderUpdateAsync(
            int iteration,
            ChatResponseUpdate update,
            CancellationToken cancellationToken)
        {
            AccumulateUsage(update);
            if (update.AdditionalProperties?.TryGetValue(
                    AgentProviderNotice.UpdatePropertyName, out var notice) == true &&
                notice is string { Length: > 0 } noticeText)
                await run.WriteEventAsync(
                    sequence => new AgentProviderNotice(run.Id, sequence, noticeText),
                    cancellationToken).ConfigureAwait(false);

            if (update.AdditionalProperties?.TryGetValue(
                    AgentReasoningSummaryDelta.UpdatePropertyName, out var value) == true &&
                value is string { Length: > 0 } summary)
            {
                _responseCharacters = checked(_responseCharacters + summary.Length);
                if (_responseCharacters > options.MaxResponseCharacters)
                    throw new AgentResponseLimitExceededException(options.MaxResponseCharacters);

                await run.WriteEventAsync(
                    sequence => new AgentReasoningSummaryDelta(
                        run.Id, sequence, GetMessageId(iteration, update.MessageId), summary),
                    cancellationToken).ConfigureAwait(false);
            }

            var text = update.Text;
            if (string.IsNullOrEmpty(text)) return;

            _responseCharacters = checked(_responseCharacters + text.Length);
            if (_responseCharacters > options.MaxResponseCharacters)
                throw new AgentResponseLimitExceededException(options.MaxResponseCharacters);

            await run.WriteEventAsync(
                sequence => new AgentTextDelta(
                    run.Id,
                    sequence,
                    GetMessageId(iteration, update.MessageId),
                    text),
                cancellationToken).ConfigureAwait(false);
        }

        internal async Task<(IReadOnlyList<ChatMessage> Messages, bool Truncated)> BuildCompletedMessagesAsync(
            CancellationToken cancellationToken)
        {
            var iterations = recordingClient.GetIterations();
            if (iterations.Count == 0)
                throw new AgentUnsupportedResponseException("The model provider returned no response.");

            for (var index = 1; index < iterations.Count; index++)
                await PublishIterationMessagesAsync(index, cancellationToken).ConfigureAwait(false);

            await PublishIterationMessagesAsync(iterations.Count, cancellationToken).ConfigureAwait(false);
            List<ChatMessage> messages =
            [
                run.UserMessage,
                .. _intermediateMessages
            ];
            if (messages[^1].Role != ChatRole.Assistant)
                throw new AgentUnsupportedResponseException("The model provider returned no final assistant text.");

            var atIterationLimit = iterations.Count >= options.MaxModelIterationsPerTurn;
            var lastRequestsTools = messages[^1].Contents.OfType<FunctionCallContent>().Any();
            if (atIterationLimit && lastRequestsTools) return (messages, true);

            if (messages[^1].Contents.OfType<TextContent>().Any(static content => content.Text.Length > 0))
                return (messages, false);

            if (lastRequestsTools)
                throw new AgentModelIterationLimitExceededException(options.MaxModelIterationsPerTurn);

            throw new AgentUnsupportedResponseException("The model provider returned no final assistant text.");
        }

        internal IReadOnlyList<ChatMessage> BuildInterruptedMessages()
        {
            List<ChatMessage> messages = [run.UserMessage, .. _intermediateMessages];
            var iterations = recordingClient.GetIterations();
            for (var index = 0; index < iterations.Count; index++)
            {
                if (_publishedIterations.Contains(index + 1)) continue;

                foreach (var responseMessage in iterations[index].ResponseMessages)
                {
                    ValidateAssistantResponse(responseMessage);
                    var assistant = responseMessage.Clone();
                    // A stream may stop before a call's identity arrives. That fragment
                    // cannot be correlated with a result or replayed on the next turn.
                    assistant.Contents = assistant.Contents.Where(static content =>
                        content is not FunctionCallContent call || !string.IsNullOrEmpty(call.CallId)).ToArray();
                    if (assistant.Contents.Count > 0) messages.Add(assistant);
                }
            }

            // The provider loop is serial: unanswered calls belong to its last tool round.
            // Close those calls explicitly so replay preserves completed results without
            // asking the next provider to execute stale work.
            var answered = messages.SelectMany(static message => message.Contents)
                .OfType<FunctionResultContent>()
                .Select(static result => result.CallId)
                .ToHashSet(StringComparer.Ordinal);
            var pending = messages.SelectMany(static message => message.Contents)
                .OfType<FunctionCallContent>()
                .Where(call => !answered.Contains(call.CallId))
                .ToArray();
            if (pending.Length > 0)
                messages.Add(new ChatMessage(ChatRole.Tool, pending.Select(static call =>
                    (AIContent)new FunctionResultContent(call.CallId, ToolJson.CreateCancelledEnvelope())).ToArray()));

            while (messages.Count > 0 && messages[^1].Role == ChatRole.User &&
                   (AgentTranscriptCodec.IsContinuationFeedback(messages[^1]) ||
                    AgentRuntimeNotifications.SourceOf(messages[^1]) is not null))
                messages.RemoveAt(messages.Count - 1);
            return messages;
        }

        private async Task PublishIterationMessagesAsync(int iteration, CancellationToken cancellationToken)
        {
            if (!_publishedIterations.Add(iteration)) return;

            var recorded = recordingClient.GetIteration(iteration);
            if (recorded.ResponseMessages
                .SelectMany(static message => message.Contents)
                .OfType<FunctionCallContent>()
                .Any())
                EnsureIterationCalls(iteration);

            foreach (var responseMessage in recorded.ResponseMessages) ValidateAssistantResponse(responseMessage);

            // Stage the whole iteration before any cancellable event write.
            var transcriptIndex = _intermediateMessages.Count + 1;
            _intermediateMessages.AddRange(recorded.ResponseMessages.Select(static message => message.Clone()));
            foreach (var responseMessage in recorded.ResponseMessages)
            {
                var messageId = GetMessageId(iteration, responseMessage.MessageId);
                var index = transcriptIndex++;
                await run.WriteEventAsync(
                    sequence => new AgentMessageCompleted(
                        run.Id,
                        sequence,
                        messageId,
                        AgentTranscriptCodec.CreatePublicMessage(responseMessage))
                    { TranscriptIndex = index },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        private static void ValidateAssistantResponse(ChatMessage message)
        {
            if (message.Role != ChatRole.Assistant)
                throw new AgentUnsupportedResponseException(
                    $"The model provider returned an unsupported '{message.Role}' response message.");
        }

        private AgentMessageId GetMessageId(int iteration, string? providerMessageId)
        {
            var key = (iteration, providerMessageId ?? string.Empty);
            if (_messageIds.TryGetValue(key, out var existing)) return existing;

            var created = AgentMessageId.Create();
            _messageIds.Add(key, created);
            return created;
        }

        private void EnsureIterationCalls(int iteration)
        {
            var recorded = recordingClient.GetIteration(iteration);
            foreach (var call in recorded.ResponseMessages
                         .SelectMany(static message => message.Contents)
                         .OfType<FunctionCallContent>())
            {
                if (_calls.ContainsKey(call.CallId)) continue;

                if (!run.Tools.TryGetValue(call.Name, out var function))
                    throw new AgentToolArgumentsException(
                        $"The model requested unregistered tool '{call.Name}'.");

                if (call.Exception is not null)
                    throw new AgentToolArgumentsException(
                        $"The model supplied malformed arguments for tool '{call.Name}'.",
                        call.Exception);

                if (Interlocked.Increment(ref _toolCallCount) > options.MaxToolCallsPerTurn)
                    throw new AgentToolLimitExceededException(
                        nameof(AgentSessionOptions.MaxToolCallsPerTurn),
                        options.MaxToolCallsPerTurn);

                var arguments = ToolJson.CreateArguments(call.Arguments ?? new Dictionary<string, object?>());
                if (Encoding.UTF8.GetByteCount(arguments.GetRawText()) > options.MaxToolArgumentsBytes)
                    throw new AgentToolLimitExceededException(
                        nameof(AgentSessionOptions.MaxToolArgumentsBytes),
                        options.MaxToolArgumentsBytes);

                _calls.Add(call.CallId, new ToolInvocationRecord(
                    AgentToolCallId.Create(),
                    call.CallId,
                    function,
                    arguments));
            }
        }

        private sealed class ToolInvocationRecord(
            AgentToolCallId callId,
            string providerCallId,
            AIFunction function,
            JsonElement arguments)
        {
            internal AgentToolCallId CallId { get; } = callId;

            internal string ProviderCallId { get; } = providerCallId;

            internal AIFunction Function { get; } = function;

            internal JsonElement Arguments { get; } = arguments;
        }
    }

    private sealed class RecordingChatClient(
        IChatClient innerClient,
        IAgentObjectStore? objectStore,
        bool supportsImages,
        bool supportsDocuments,
        int? maxBuiltinToolCalls) : IChatClient
    {
        private readonly AgentBuiltinToolBudget _hostedBudget = new(maxBuiltinToolCalls);
        private readonly Lock _gate = new();
        private readonly List<RecordedIteration> _iterations = [];
        private readonly AgentMedia.MediaCache _media = new();
        private int _iterationCount;
        private Func<int, ChatResponseUpdate, CancellationToken, ValueTask>? _updateObserver;

        internal AgentRuntimeNotifications? Notifications { get; set; }

        private async ValueTask<IReadOnlyList<ChatMessage>> ProjectRequestAsync(
            IReadOnlyList<ChatMessage> request, CancellationToken cancellationToken)
        {
            if (Notifications is { } notifications)
                request = await notifications.PrepareAsync(request, cancellationToken).ConfigureAwait(false);
            return await AgentMedia.ProjectAsync(request, objectStore, supportsImages, supportsDocuments,
                cancellationToken, _media).ConfigureAwait(false);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var iteration = Interlocked.Increment(ref _iterationCount);
            var request = messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
            var response = await innerClient
                .GetResponseAsync(await ProjectRequestAsync(request, cancellationToken).ConfigureAwait(false),
                    options, cancellationToken)
                .ConfigureAwait(false);
            ValidateConversationId(response.ConversationId);
            _hostedBudget.Observe(response.Messages.SelectMany(static message => message.Contents), iteration);
            AddIteration(iteration, response.Messages);
            return response;
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return RecordStreamingAsync(
                Interlocked.Increment(ref _iterationCount),
                messages as IReadOnlyList<ChatMessage> ?? messages.ToArray(),
                options,
                cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
        {
            return innerClient.GetService(serviceType, serviceKey);
        }

        public void Dispose()
        {
        }

        internal void SetUpdateObserver(
            Func<int, ChatResponseUpdate, CancellationToken, ValueTask> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            if (Interlocked.CompareExchange(ref _updateObserver, observer, null) is not null)
                throw new InvalidOperationException("A recording update observer is already configured.");
        }

        internal IReadOnlyList<RecordedIteration> GetIterations()
        {
            lock (_gate)
            {
                return _iterations.ToArray();
            }
        }

        internal int IterationCount
        {
            get
            {
                lock (_gate) return _iterations.Count;
            }
        }

        internal RecordedIteration GetIteration(int iteration)
        {
            lock (_gate)
            {
                if (iteration < 1 || iteration > _iterations.Count)
                    throw new AgentUnsupportedResponseException(
                        $"Agent tool invocation referenced unavailable model iteration {iteration}.");

                return _iterations[iteration - 1];
            }
        }

        private async IAsyncEnumerable<ChatResponseUpdate> RecordStreamingAsync(
            int iteration,
            IReadOnlyList<ChatMessage> request,
            ChatOptions? options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var updates = new List<ChatResponseUpdate>();
            var recorded = false;
            try
            {
                var projected = await ProjectRequestAsync(request, cancellationToken).ConfigureAwait(false);
                await foreach (var update in innerClient
                                   .GetStreamingResponseAsync(projected, options, cancellationToken)
                                   .ConfigureAwait(false))
                {
                    ValidateConversationId(update.ConversationId);
                    _hostedBudget.Observe(update.Contents, iteration);
                    updates.Add(update.Clone());
                    var observer = _updateObserver;
                    if (observer is not null) await observer(iteration, update, cancellationToken).ConfigureAwait(false);

                    yield return update;
                }
            }
            finally
            {
                // Cancellation disposes the stream before its normal recording boundary.
                // Keep received deltas for the interrupted turn without publishing more events.
                if (cancellationToken.IsCancellationRequested && updates.Count > 0)
                {
                    AddIteration(iteration, updates.ToChatResponse().Messages);
                    recorded = true;
                }
            }

            if (!recorded)
                AddIteration(iteration, updates.ToChatResponse().Messages);
        }

        private static void ValidateConversationId(string? conversationId)
        {
            if (!string.IsNullOrEmpty(conversationId))
                throw new AgentUnsupportedResponseException(
                    "The model provider returned conversation state that conflicts with the canonical Agent transcript.");
        }

        private void AddIteration(
            int iteration,
            IEnumerable<ChatMessage> responseMessages)
        {
            var iterationRecord = new RecordedIteration(
                responseMessages.Select(static message => message.Clone()).ToArray());
            lock (_gate)
            {
                // The recorded iteration number is the index the function loop uses for tool
                // correlation (iterations[iteration - 1]), so recording must stay dense and in
                // call order. A stream that was started but never enumerated to completion would
                // otherwise shift every later index silently; fail loudly instead.
                if (iteration != _iterations.Count + 1)
                    throw new AgentUnsupportedResponseException(
                        $"The model provider recorded model iteration {iteration} out of order " +
                        $"after {_iterations.Count} completed iterations.");

                _iterations.Add(iterationRecord);
            }
        }

        internal sealed record RecordedIteration(
            IReadOnlyList<ChatMessage> ResponseMessages);
    }

    private sealed record PreparedRunResult(
        IReadOnlyList<ChatMessage> TurnMessages,
        ChatMessage AssistantMessage,
        bool Truncated,
        UsageDetails? Usage,
        ImmutableArray<AgentToolPresentation> ToolPresentations = default);

    private sealed class AgentRun(
        AgentSession owner,
        AgentRunId id,
        ChatMessage userMessage,
        AgentAuthoredInput? authoredInput,
        IAgentRunProfileLease profileLease,
        AgentRunProfile profile,
        ImmutableDictionary<string, AIFunction> tools,
        int eventBufferCapacity) : IAgentRun
    {
        private readonly CancellationTokenSource _cancellation = new();

        private readonly TaskCompletionSource<AgentRunResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly Channel<AgentEvent> _events = Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(
            eventBufferCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        private Task _backgroundTask = Task.CompletedTask;
        private int _disposed;
        private int _enumerationStarted;
        private long _sequence;
        private int _started;
        private int _closing;
        private readonly AgentCapturedProfile _profileOwnership = new(profileLease);
        private readonly Lock _childReportsGate = new();
        private readonly Queue<AgentChildRunReport> _childReports = new();

        internal bool IsClosing => Volatile.Read(ref _closing) != 0 || _cancellation.IsCancellationRequested;
        internal AgentOutputMedia OutputMedia => Profile.Options.OutputTarget?.Media ??
            (AgentOutputMedia.Text | AgentOutputMedia.Structured);

        internal bool HumanApprovalAllowed => owner.ParentRun?.HumanApprovalAllowed ??
            (!owner.IsDetachedChild && Profile.Options.InteractionTools?.HumanRequests != false);

        internal AgentSubagentHost.Spawner CreateSpawner() => owner.SubagentHost.CreateSpawner(
            Id,
            owner.RootOwner ?? new AgentSubagentOwner(owner.Id, Id, RecordChildResult),
            Tools, Profile.Options, () => _profileOwnership.Retain(Profile), () => IsClosing, HumanApprovalAllowed);

        private void RecordChildResult(AgentSubagentResult result)
        {
            var report = AgentChildRunReport.FromResult(result);
            lock (_childReportsGate)
            {
                _childReports.Enqueue(report);
                if (_childReports.Count > AgentChildRunReport.MaximumReportsPerTurn) _childReports.Dequeue();
            }
        }

        internal ImmutableArray<AgentChildRunReport> GetChildReports()
        {
            lock (_childReportsGate) return [.. _childReports];
        }

        // Serializes every event write: sequence allocation and enqueue happen as one atomic
        // step, so concurrent producers (a tool reporting progress from several threads) cannot
        // emit sequence numbers out of wire order. The gate is held while waiting for bounded
        // channel capacity — writers queue instead of racing, and cancellation releases them.
        // It is deliberately not disposed: it never exposes a wait handle, and a stray tool
        // reporter that races disposal must observe the typed run-completed failure rather than
        // ObjectDisposedException.
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        internal ChatMessage UserMessage { get; } = userMessage;
        internal AgentAuthoredInput? AuthoredInput { get; } = authoredInput;

        internal IReadOnlyList<ChatMessage> InterruptedTurnMessages { get; set; } = [userMessage];

        internal UsageDetails? InterruptedUsage { get; set; }

        internal ImmutableArray<AgentToolPresentation> InterruptedToolPresentations { get; set; } = [];

        internal bool InterruptOnDurationExpiry { get; set; }

        internal AgentRunProfile Profile { get; } = profile;

        internal ImmutableDictionary<string, AIFunction> Tools { get; } = tools;

        public AgentRunId Id { get; } = id;

        public AgentSessionId SessionId => owner.Id;

        public IAsyncEnumerable<AgentEvent> Events => ReadEventsAsync();

        public Task<AgentRunResult> Completion => _completion.Task;

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                await _cancellation.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
            }

            await _backgroundTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                await _backgroundTask.ConfigureAwait(false);
                return;
            }

            await _cancellation.CancelAsync();
            await _backgroundTask.ConfigureAwait(false);
            _cancellation.Dispose();
        }

        internal void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                throw new InvalidOperationException("The Agent run has already started.");

            _backgroundTask = Task.Run(ExecuteAsync);
        }

        // Sequence numbers are allocated inside the write gate; keeping this private keeps
        // allocation and enqueue atomic by construction.
        private long NextSequence()
        {
            return Interlocked.Increment(ref _sequence);
        }

        /// <summary>Allocates the event's run-local sequence number and enqueues it as one
        /// atomic step. All writers share one async gate, so wire order always matches sequence
        /// order even when producers run concurrently. Events attempted after the run completed
        /// surface as <see cref="AgentRunCompletedException" /> rather than ChannelClosedException.</summary>
        internal async ValueTask WriteEventAsync(Func<long, AgentEvent> createEvent, CancellationToken cancellationToken)
        {
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var agentEvent = createEvent(NextSequence());
                try
                {
                    await _events.Writer.WriteAsync(agentEvent, cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException exception)
                {
                    throw new AgentRunCompletedException(exception);
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }

        private async Task ExecuteAsync()
        {
            PreparedRunResult? prepared = null;
            AgentRunResult? result = null;
            Exception? failure = null;
            AgentTurnDurationExceededException? interruptedDurationFailure = null;
            var canceled = false;
            try
            {
                var opening = Interlocked.Exchange(ref owner._opening, null);
                if (Profile.Options.Lifecycle is { } observer)
                {
                    if (opening is not null)
                        await NotifyAsync(observer, new(opening, owner.Id.Value, Id.Value), _cancellation.Token).ConfigureAwait(false);
                    await NotifyAsync(observer, new("turn.beforeSubmit", owner.Id.Value, Id.Value), _cancellation.Token).ConfigureAwait(false);
                }
                prepared = await owner.ExecuteRunAsync(this, _cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                canceled = true;
            }
            catch (AgentTurnDurationExceededException exception) when (InterruptOnDurationExpiry)
            {
                canceled = true;
                interruptedDurationFailure = exception;
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                Volatile.Write(ref _closing, 1);
                try
                {
                    await owner.SubagentHost.TerminateChildrenAsync(Id).ConfigureAwait(false);
                }
                catch (Exception) when (failure is not null || canceled)
                {
                    // Preserve the run's primary terminal cause after child termination.
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                _events.Writer.TryComplete();
                try
                {
                    await _profileOwnership.ReleaseAsync().ConfigureAwait(false);
                }
                catch (Exception) when (failure is not null || canceled)
                {
                    // Preserve the run's primary terminal cause after ownership has been released.
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                if (failure is null && !canceled)
                    try
                    {
                        result = await owner.CommitRunAsync(
                            this,
                            prepared ?? throw new InvalidOperationException(
                                "The Agent run completed without a prepared result.")).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }

                if (failure is null && canceled)
                    try
                    {
                        var commit = await owner.CommitTurnAsync(Id, InterruptedTurnMessages, Profile.Options,
                            Profile.ModelIdentity, truncated: true, AuthoredInput,
                            AgentTurnUsage.FromDetails(InterruptedUsage), GetChildReports(),
                            InterruptedToolPresentations).ConfigureAwait(false);
                        owner.PublishTrimEvent(commit);
                    }
                    catch (Exception exception)
                    {
                        failure = exception;
                    }

                if (failure is null && interruptedDurationFailure is not null)
                    failure = interruptedDurationFailure;

                try
                {
                    if (Profile.Options.Lifecycle is { } observer)
                    {
                        var status = failure is not null ? "failed" : canceled ? "cancelled" : "succeeded";
                        await NotifyAsync(observer, new("turn.completed", owner.Id.Value, Id.Value, status),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                finally
                {
                    owner.ReleaseRun();
                }
            }

            if (failure is not null)
                _completion.TrySetException(failure);
            else if (canceled)
                _completion.TrySetCanceled(_cancellation.Token);
            else
                _completion.TrySetResult(result ?? throw new InvalidOperationException(
                    "The Agent run completed without a result."));
        }

        private async IAsyncEnumerable<AgentEvent> ReadEventsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _enumerationStarted, 1) != 0)
                throw new InvalidOperationException("Agent run events support only one consumer.");

            await foreach (var agentEvent in _events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return agentEvent;
        }
    }
}

internal static class ToolJson
{
    internal static JsonElement CreateArguments(IDictionary<string, object?> arguments)
    {
        var root = new JsonObject();
        foreach (var (name, value) in arguments) root.Add(name, ToJsonNode(value));

        return ParseElement(root);
    }

    internal static JsonElement CreateSuccessEnvelope(JsonElement? value)
    {
        return JsonSerializer.SerializeToElement(
            new ToolSuccessEnvelope("ok", value?.Clone()),
            AgentToolJsonSerializerContext.Default.ToolSuccessEnvelope);
    }

    internal static JsonElement CreateTruncatedSuccessEnvelope(string sha256, long size, string mediaType)
    {
        var node = new JsonObject
        {
            ["status"] = "ok",
            ["value"] = $"<result truncated: the full {size} byte JSON result is available as object {sha256}>",
            ["truncated"] = true,
            ["object"] = new JsonObject
            {
                ["sha256"] = sha256,
                ["size"] = size,
                ["mediaType"] = mediaType,
            },
        };
        return ParseElement(node);
    }

    internal static JsonElement CreateFailureEnvelope(string code, string message)
    {
        return JsonSerializer.SerializeToElement(
            new ToolFailureEnvelope("error", code, message),
            AgentToolJsonSerializerContext.Default.ToolFailureEnvelope);
    }

    internal static JsonElement CreateCancelledEnvelope()
    {
        return JsonSerializer.SerializeToElement(
            new ToolCancelledEnvelope("cancelled"),
            AgentToolJsonSerializerContext.Default.ToolCancelledEnvelope);
    }

    private static JsonElement ParseElement(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static JsonNode? ToJsonNode(object? value)
    {
        return value switch
        {
            null => null,
            JsonElement element => JsonNode.Parse(element.GetRawText()),
            JsonNode node => node.DeepClone(),
            string text => JsonValue.Create(text),
            bool boolean => JsonValue.Create(boolean),
            byte number => JsonValue.Create(number),
            sbyte number => JsonValue.Create(number),
            short number => JsonValue.Create(number),
            ushort number => JsonValue.Create(number),
            int number => JsonValue.Create(number),
            uint number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            ulong number => JsonValue.Create(number),
            float number => JsonValue.Create(number),
            double number => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            IDictionary<string, object?> dictionary => ToJsonObject(dictionary),
            IReadOnlyDictionary<string, object?> dictionary => ToJsonObject(dictionary),
            IEnumerable sequence => ToJsonArray(sequence),
            _ => throw new AgentToolArgumentsException(
                $"Tool argument value of type '{value.GetType().Name}' is not supported.")
        };
    }

    private static JsonObject ToJsonObject(IEnumerable<KeyValuePair<string, object?>> values)
    {
        var result = new JsonObject();
        foreach (var (name, value) in values) result.Add(name, ToJsonNode(value));

        return result;
    }

    private static JsonArray ToJsonArray(IEnumerable values)
    {
        var result = new JsonArray();
        foreach (var value in values) result.Add(ToJsonNode(value));

        return result;
    }
}
