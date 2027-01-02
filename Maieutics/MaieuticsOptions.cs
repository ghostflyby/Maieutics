using System.Text.Json;
using Maieutics.Permissions;
using Maieutics.Prompts;

namespace Maieutics;

public sealed class MaieuticsOptions
{
    public const string SectionName = "Maieutics";

    public string? SystemPrompt { get; set; }

    public string DefaultProfile { get; set; } = string.Empty;

    // Legacy single-provider configuration. Removed after the compatibility window.
    public MaieuticsModelOptions Model { get; set; } = new();

    public MaieuticsProviderOptions Providers { get; set; } = new();

    public MaieuticsAgentOptions Agent { get; set; } = new();

    // App-wide permission defaults (ADR 0018 Phase 5): the second layer of the four-layer
    // overlay, between the built-in baseline and the workspace permissions.json profile.
    public MaieuticsPermissionsOptions Permissions { get; set; } = new();

    /// <summary>Process-sandbox enforcement for terminal commands and REPL subprocesses
    /// (ADR 0045). Off uses the terminal run gate and environment allowlist or the REPL's
    /// native Deno permissions. Prefer uses the platform launcher and can ask for one-shot
    /// approval outside it. Require accepts only sandboxed launches. MCP servers use
    /// their own executable policy and environment allowlist.</summary>
    public MaieuticsProcessSandboxOptions ProcessSandbox { get; set; } = new();

    /// <summary>Per-contributor prompt orchestration overrides.</summary>
    public MaieuticsPromptsOptions Prompts { get; set; } = new();

    /// <summary>Declarative subagent role presets and their overrides.</summary>
    public MaieuticsSubagentsOptions Subagents { get; set; } = new();

    /// <summary>Plugin capability limits and companion capability configuration.</summary>
    public MaieuticsPluginsOptions Plugins { get; set; } = new();

    /// <summary>Compaction-prompt contributor overrides.</summary>
    public MaieuticsCompactionOptions Compaction { get; set; } = new();

    /// <summary>Session-title generation configuration.</summary>
    public MaieuticsSessionTitleOptions SessionTitle { get; set; } = new();

    /// <summary>Platform secret storage configuration.</summary>
    public MaieuticsSecretsOptions Secrets { get; set; } = new();

    /// <summary>Foreign coding-agent plugin and Markdown asset compatibility adapters.</summary>
    public MaieuticsCompatibilityOptions Compatibility { get; set; } = new();

    internal void ValidateCommon()
    {
        Agent.Validate();
        Permissions.Validate();
        ProcessSandbox.Validate();
        Prompts.Validate();
        Subagents.Validate();
        Plugins.Validate();
        Compaction.Validate();
        SessionTitle.Validate();
        Secrets.Validate();
        Compatibility.Validate();
    }
}

/// <summary>Compatibility adapter configuration (<c>Maieutics:Compatibility</c>).</summary>
public sealed class MaieuticsCompatibilityOptions
{
    /// <summary>Enables discovery of Claude Code plugin packages and standalone external
    /// plugin roots (compiled into standard Maieutics descriptors).</summary>
    public bool ExternalPluginAdapters { get; set; } = true;

    /// <summary>Enables zero-code Markdown assets (commands, agents, rules) inside plugins
    /// and workspace <c>.agents/</c> trees.</summary>
    public bool MarkdownAssets { get; set; } = true;

    /// <summary>Workspace-level Claude Code asset discovery and opt-in external hooks.</summary>
    public MaieuticsClaudeWorkspaceCompatibilityOptions ClaudeWorkspace { get; set; } = new();

    /// <summary>Additional explicitly configured external plugin root directories scanned
    /// for standalone Markdown asset folders or Claude plugin packages.</summary>
    public string[]? ExternalPluginRoots { get; set; }

    internal void Validate()
    {
        var roots = ExternalPluginRoots ?? [];
        if (roots.Length > 32)
            throw new ArgumentException("Compatibility.ExternalPluginRoots must contain at most 32 roots.");
        foreach (var root in roots)
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException("Compatibility.ExternalPluginRoots cannot contain blank paths.");
        ClaudeWorkspace.Validate();
    }

    internal IReadOnlyList<string> NormalizedExternalRoots()
    {
        var roots = ExternalPluginRoots ?? [];
        var result = new List<string>(roots.Length);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            result.Add(Path.GetFullPath(root));
        }

        return result;
    }
}

/// <summary>Workspace Claude Code compatibility discovery controls.</summary>
public sealed class MaieuticsClaudeWorkspaceCompatibilityOptions
{
    /// <summary>Discovers workspace <c>.claude/skills</c>, <c>.claude/commands</c>,
    /// <c>.claude/agents</c>, <c>.claude/rules</c>, and <c>CLAUDE.md</c> as read-only
    /// non-executable assets.</summary>
    public bool ReadOnlyAssets { get; set; }

    /// <summary>Enables workspace <c>.claude/settings.json</c> hook discovery. Every
    /// discovered hook still requires explicit per-fingerprint approval.</summary>
    public bool ExternalHooks { get; set; }

    internal void Validate()
    {
    }
}

/// <summary>Session-title provider selection (<c>Maieutics:SessionTitle</c>).</summary>
public sealed class MaieuticsSessionTitleOptions
{
    /// <summary>The plugin id supplying SessionTitle, or null when omitted for builtin:session-title.</summary>
    public string? Provider { get; set; }

    internal void Validate()
    {
        if (Provider is not null && string.IsNullOrWhiteSpace(Provider))
            throw new ArgumentException("SessionTitle.Provider must not be blank when supplied.");
    }
}

/// <summary>Platform secret-storage configuration (<c>Maieutics:Secrets</c>).</summary>
public sealed class MaieuticsSecretsOptions
{
    /// <summary>Selects the backend: <c>auto</c> (platform-native with Linux headless fallback),
    /// <c>native</c> (require OS keychain/DPAPI/Secret Service), or <c>file</c> (mode-0600 file).</summary>
    public string Backend { get; set; } = "auto";

    /// <summary>Allows falling back to mode-0600 files when no OS secret service is available
    /// (for example headless Linux containers or SSH sessions without D-Bus).</summary>
    public bool AllowFileFallback { get; set; } = true;

    internal string NormalizedBackend => string.IsNullOrWhiteSpace(Backend)
        ? "auto"
        : Backend.Trim().ToLowerInvariant();

    internal void Validate()
    {
        var normalized = NormalizedBackend;
        if (normalized is not ("auto" or "native" or "file"))
            throw new ArgumentException(
                "Secrets.Backend must be 'auto', 'native', or 'file'.",
                nameof(Backend));
    }
}

/// <summary>Compaction-prompt configuration (<c>Maieutics:Compaction</c>).</summary>
public sealed class MaieuticsCompactionOptions
{
    public Dictionary<string, MaieuticsCompactionContributorOptions> Contributors { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal void Validate()
    {
        foreach (var id in Contributors.Keys)
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
    }
}

/// <summary>One compaction-prompt contributor override.</summary>
public sealed class MaieuticsCompactionContributorOptions
{
    public bool? Enabled { get; set; }
}

/// <summary>Plugin capability configuration (<c>Maieutics:Plugins</c>).</summary>
public sealed class MaieuticsPluginsOptions
{
    /// <summary>Limits for <c>model.complete</c>.</summary>
    public MaieuticsModelCompleteOptions ModelComplete { get; set; } = new();

    /// <summary>Bounded inline tool presenters and assistant artifact rendering.</summary>
    public MaieuticsPluginRenderingOptions Rendering { get; set; } = new();

    /// <summary>Per-plugin declarative settings, keyed by plugin id.</summary>
    public Dictionary<string, JsonElement> Settings { get; internal set; } = new(StringComparer.Ordinal);

    internal Dictionary<string, Dictionary<string, string>> ConfigurationOverrides { get; set; } =
        new(StringComparer.Ordinal);

    internal void Validate()
    {
        foreach (var id in Settings.Keys) ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ModelComplete.Validate();
        Rendering.Validate();
    }
}

/// <summary>NativeAOT-safe inline presentation bounds (<c>Maieutics:Plugins:Rendering</c>).</summary>
public sealed class MaieuticsPluginRenderingOptions
{
    public bool Enabled { get; set; } = true;
    public bool InteractiveComponents { get; set; } = true;
    public int MaxPayloadBytes { get; set; } = 131_072;
    public int SsrTimeoutMs { get; set; } = 2_000;
    /// <summary>Explicit per-fence overrides selecting a plugin presenter over a built-in renderer.</summary>
    public Dictionary<string, string> FenceOverrides { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal void Validate()
    {
        if (MaxPayloadBytes is < 1_024 or > 1_048_576)
            throw new ArgumentException("Plugins.Rendering.MaxPayloadBytes must be between 1024 and 1048576.");
        if (SsrTimeoutMs is < 100 or > 30_000)
            throw new ArgumentException("Plugins.Rendering.SsrTimeoutMs must be between 100 and 30000.");
        if (FenceOverrides.Count > 64)
            throw new ArgumentException("Plugins.Rendering.FenceOverrides must contain at most 64 entries.");
        foreach (var (fence, target) in FenceOverrides)
        {
            if (string.IsNullOrWhiteSpace(fence) || fence.Length > 64 || string.IsNullOrWhiteSpace(target) ||
                target.Length > 256)
                throw new ArgumentException("Plugins.Rendering.FenceOverrides entries must be bounded non-blank strings.");
        }
    }
}

/// <summary>Kernel limits for plugin auxiliary model completions.</summary>
public sealed class MaieuticsModelCompleteOptions
{
    public int MaxConcurrentPerPlugin { get; set; } = 2;
    public int MaxOutputTokens { get; set; } = 2_048;
    public int TimeoutSeconds { get; set; } = 15;

    internal void Validate()
    {
        if (MaxConcurrentPerPlugin is < 1 or > 16)
            throw new ArgumentException("Plugins.ModelComplete.MaxConcurrentPerPlugin must be between 1 and 16.");
        if (MaxOutputTokens is < 1 or > 2_048)
            throw new ArgumentException("Plugins.ModelComplete.MaxOutputTokens must be between 1 and 2048.");
        if (TimeoutSeconds is < 1 or > 30)
            throw new ArgumentException("Plugins.ModelComplete.TimeoutSeconds must be between 1 and 30.");
    }
}

/// <summary>Subagent role preset overrides (<c>Maieutics:Subagents</c>).</summary>
public sealed class MaieuticsSubagentsOptions
{
    /// <summary>Profile names mapped to their overrides; a profile may also be defined entirely here.</summary>
    public Dictionary<string, MaieuticsSubagentProfileOptions> Profiles { get; set; } =
        new(StringComparer.Ordinal);

    internal void Validate()
    {
        foreach (var (name, profile) in Profiles)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (name.Length > 64 ||
                name.Any(static character => !char.IsAsciiLetterOrDigit(character) &&
                                           character is not ('_' or '-')))
                throw new ArgumentException(
                    $"Subagent profile '{name}' must name a role of 1-64 ASCII letters, digits, '_' or '-'.");
            profile.Validate(name);
        }
    }
}

/// <summary>One subagent profile override or definition.</summary>
public sealed class MaieuticsSubagentProfileOptions
{
    public bool? Enabled { get; set; }
    public string? Description { get; set; }
    public string? Instructions { get; set; }
    public string[]? Tools { get; set; }
    public string[]? ExcludeTools { get; set; }
    public int? MaxTurnDurationSeconds { get; set; }
    public int? MaxDepth { get; set; }

    internal void Validate(string name)
    {
        if (Description is { } description &&
            (string.IsNullOrWhiteSpace(description) || description.Length > 512))
            throw new ArgumentException(
                $"Subagent profile '{name}' description must be non-blank and at most 512 characters.");
        if (Instructions is { } instructions &&
            (string.IsNullOrWhiteSpace(instructions) || instructions.Length > 8_192))
            throw new ArgumentException(
                $"Subagent profile '{name}' instructions must be non-blank and at most 8192 characters.");
        ValidateToolNames(name, "tools", Tools);
        ValidateToolNames(name, "excludeTools", ExcludeTools);
        if (MaxTurnDurationSeconds is < 1 or > 3_600)
            throw new ArgumentException(
                $"Subagent profile '{name}' MaxTurnDurationSeconds must be between 1 and 3600.");
        if (MaxDepth is < 0 or > 8)
            throw new ArgumentException($"Subagent profile '{name}' MaxDepth must be between 0 and 8.");
    }

    private static void ValidateToolNames(string name, string field, string[]? values)
    {
        if (values is null) return;
        if (values.Length > 64)
            throw new ArgumentException($"Subagent profile '{name}' {field} must contain at most 64 tool names.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 64 ||
                !seen.Add(value) ||
                value.Any(static character => !char.IsAsciiLetterOrDigit(character) &&
                                             character is not ('_' or '-')))
                throw new ArgumentException(
                    $"Subagent profile '{name}' {field} must contain unique valid tool names.");
        }
    }
}

/// <summary>Prompt orchestration configuration (<c>Maieutics:Prompts</c>).</summary>
public sealed class MaieuticsPromptsOptions
{
    /// <summary>Contributor or plugin identifiers mapped to their overrides. A key may also
    /// address one plugin entry as <c>&lt;pluginId&gt;/&lt;entryName&gt;</c>.</summary>
    public Dictionary<string, MaieuticsPromptContributorOptions> Contributors { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    internal void Validate()
    {
        foreach (var (id, options) in Contributors)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            options.Validate(id);
        }
    }
}

/// <summary>One contributor's prompt orchestration overrides.</summary>
public sealed class MaieuticsPromptContributorOptions
{
    public bool? Enabled { get; set; }

    public string? Phase { get; set; }

    public int? Priority { get; set; }

    public int? MaxCharacters { get; set; }

    /// <summary>The raw <c>Options</c> object forwarded to contributors and plugin hooks.</summary>
    internal JsonElement? RawOptions { get; set; }

    internal JsonElement? RawSourceOptions { get; set; }

    /// <summary>Flattened environment/CLI leaves under the legacy <c>Options</c> section.</summary>
    internal Dictionary<string, string> OverrideOptions { get; set; } = new(StringComparer.Ordinal);

    internal void Validate(string id)
    {
        if (Phase is { } phase &&
            (!PromptPhases.TryParse(phase, out var parsed) || parsed == PromptPhase.Base))
            throw new ArgumentException(
                $"The prompt contributor '{id}' names the invalid phase '{phase}'; use capabilities, catalog, workspace, memory, session, or task.");
        if (Priority is < -1_000 or > 1_000)
            throw new ArgumentException($"The prompt contributor '{id}' priority must be between -1000 and 1000.");
        if (MaxCharacters is < 1)
            throw new ArgumentException($"The prompt contributor '{id}' character budget must be positive.");
    }
}

/// <summary>App-wide permission defaults (<c>Maieutics:Permissions</c>, ADR 0018 Phase 5).
/// Per-kind allow/deny patterns mirror the workspace permissions.json shape so both layers of
/// the overlay speak the same grammar; denials win regardless of layer order.</summary>
public sealed class MaieuticsPermissionsOptions
{
    /// <summary>The workspace access tier: case-insensitive <c>read-only</c>,
    /// <c>workspace-write</c>, or <c>full-access</c>. An absent value selects
    /// <c>workspace-write</c>. The runtime validates the spelling while building a configuration
    /// candidate, so an invalid value rejects the reload and keeps the last-known-good snapshot.</summary>
    public string? Preset { get; set; }

    public MaieuticsPermissionKindOptions? Read { get; set; }

    public MaieuticsPermissionKindOptions? Write { get; set; }

    public MaieuticsPermissionKindOptions? Net { get; set; }

    public MaieuticsPermissionKindOptions? Env { get; set; }

    public MaieuticsPermissionKindOptions? Run { get; set; }

    public MaieuticsPermissionKindOptions? Ffi { get; set; }

    public MaieuticsPermissionKindOptions? Sys { get; set; }

    public MaieuticsPermissionKindOptions? Import { get; set; }

    /// <summary>The kernel-internal instruction-surface domain (ADR 0032): a physical-path kind;
    /// patterns must be absolute or variable-anchored like the other path kinds.</summary>
    public MaieuticsPermissionKindOptions? Instructions { get; set; }

    public MaieuticsPermissionKindOptions? UnixSocket { get; set; }

    public MaieuticsPermissionKindOptions? MachLookup { get; set; }

    public string[]? Scopes { get; set; }

    public string[]? Platforms { get; set; }

    public Dictionary<string, string?>? Environment { get; set; }

    /// <summary>Global custom <c>${var.&lt;name&gt;}</c> variables shared across permission
    /// patterns and plugin manifest interpolation. Reserved internal names cannot be overridden.</summary>
    public Dictionary<string, string>? Variables { get; set; }

    internal void Validate()
    {
        _ = PermissionPresets.Parse(Preset);
        ValidateKind(Read);
        ValidateKind(Write);
        ValidateKind(Net);
        ValidateKind(Env);
        ValidateKind(Run);
        ValidateKind(Ffi);
        ValidateKind(Sys);
        ValidateKind(Import);
        ValidateKind(Instructions);
        ValidateKind(UnixSocket);
        ValidateKind(MachLookup);
        ValidatePathPatterns(UnixSocket, PermissionKind.UnixSocket);
        ValidatePathPatterns(Read, PermissionKind.Read);
        ValidatePathPatterns(Write, PermissionKind.Write);
        ValidatePathPatterns(Ffi, PermissionKind.Ffi);
        ValidatePathPatterns(Instructions, PermissionKind.Instructions);
        ValidateScopes(Scopes);
        ValidatePlatforms(Platforms);
        ValidateEnvironment(Environment);
        ValidateVariables(Variables);
    }

    private static void ValidateScopes(string[]? scopes)
    {
        if (scopes is null) return;
        if (scopes.Length == 0)
            throw new ArgumentException("Maieutics:Permissions:Scopes cannot be empty.");
        foreach (var scope in scopes)
            if (scope is not ("workspace" or "process" or "repl" or "web"))
                throw new ArgumentException($"Unknown permission scope '{scope}'.");
    }

    private static void ValidatePlatforms(string[]? platforms)
    {
        if (platforms is null) return;
        if (platforms.Length == 0)
            throw new ArgumentException("Maieutics:Permissions:Platforms cannot be empty.");
        foreach (var platform in platforms)
            if (platform is not ("macos" or "linux" or "windows"))
                throw new ArgumentException($"Unknown permission platform '{platform}'.");
    }

    private static void ValidateEnvironment(Dictionary<string, string?>? environment)
    {
        if (environment is null) return;
        foreach (var (name, value) in environment)
        {
            if (!PermissionEnvironment.IsAllowedName(name))
                throw new ArgumentException($"Permission environment default '{name}' is invalid or protected.");
            if (value is null || value.Length > 2048 || value.Any(char.IsControl))
                throw new ArgumentException($"Permission environment default '{name}' has an invalid value.");
            VariableTable.ValidateSyntax(value);
        }
    }

    private static void ValidateVariables(Dictionary<string, string>? variables)
    {
        if (variables is null) return;
        foreach (var (name, value) in variables)
        {
            if (!VariableTable.IsValidCustomVariableName(name))
                throw new ArgumentException(
                    $"The permission variable name '{name}' is invalid or reserved.");
            if (value is null || value.Any(char.IsControl))
                throw new ArgumentException(
                    $"The permission variable '{name}' value cannot be null or contain control characters.");
        }
    }

    private static void ValidateKind(MaieuticsPermissionKindOptions? kind)
    {
        if (kind is null) return;
        foreach (var pattern in kind.Allow) ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        foreach (var pattern in kind.Deny) ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
    }

    /// <summary>Path-kind patterns in app-wide defaults must be absolute or variable-anchored: the
    /// app config is anchored to no directory, so a relative path pattern has no defined base
    /// here (the workspace profile resolves relatives against its own file). <c>run</c> is not a
    /// path kind for this rule — its values are bare command names or absolute paths.</summary>
    private static void ValidatePathPatterns(MaieuticsPermissionKindOptions? kind, PermissionKind model)
    {
        if (kind is null || !PermissionKinds.IsFilePathKind(model)) return;
        foreach (var pattern in kind.Allow.Concat(kind.Deny))
        {
            if (pattern == "*" || Path.IsPathRooted(pattern) || pattern.StartsWith("${", StringComparison.Ordinal)) continue;
            throw new ArgumentException(
                $"The {PermissionKinds.GetName(model)} permission pattern '{pattern}' is relative; " +
                "app-wide default path patterns must be absolute or use a ${env.*}/${var.*} variable token.");
        }
    }
}

public sealed class MaieuticsPermissionKindOptions
{
    public List<string> Allow { get; set; } = [];

    public List<string> Deny { get; set; } = [];

    public bool AllowAll { get; set; }

    public bool DenyAll { get; set; }
}

/// <summary>Process-sandbox options (ADR 0045). The enum
/// spelling in configuration is case-insensitive (<c>Off</c>, <c>Prefer</c>,
/// <c>Require</c>).</summary>
public sealed class MaieuticsProcessSandboxOptions
{
    /// <summary>The enforcement mode. By default, <c>Prefer</c> confines terminal and REPL
    /// commands in a platform sandbox and requires single-use approval for an eligible
    /// launch outside it. <c>Require</c> disables the exception.</summary>
    public MaieuticsProcessSandboxMode Mode { get; set; } = MaieuticsProcessSandboxMode.Prefer;

    /// <summary>The baseline for filesystem reads by sandboxed commands. Defaults to host reads
    /// with protected paths and explicit denials.</summary>
    public MaieuticsProcessSandboxReadMode ReadMode { get; set; } = MaieuticsProcessSandboxReadMode.HostRead;

    /// <summary>An absolute path to a trusted Linux bubblewrap installation.</summary>
    public string? BubblewrapPath { get; set; }

    /// <summary>Optional absolute build-cache directories (NuGet, npm, Deno, Cargo, and the
    /// like) that sandboxed commands may read and write. Empty by default; each existing
    /// directory becomes a writable sandbox mount, while a missing directory is ignored.</summary>
    public string[] BuildCachePaths { get; set; } = [];

    internal void Validate()
    {
        if (BubblewrapPath is not null && !Path.IsPathFullyQualified(BubblewrapPath))
            throw new ArgumentException("The configured bubblewrap path must be absolute.");

        foreach (var path in BuildCachePaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new ArgumentException("Configured build cache paths must be absolute.");
        }

        if (!Enum.IsDefined(ReadMode))
            throw new ArgumentException("The process sandbox read mode must be Allowlist or HostRead.");

        if (!Enum.IsDefined(Mode))
            throw new ArgumentException(
                $"The process sandbox mode '{Mode}' is not one of Off, Prefer, Require.");
    }
}

public enum MaieuticsProcessSandboxMode
{
    Off,
    Prefer,
    Require
}

/// <summary>Controls which host filesystem paths are visible to sandboxed commands.</summary>
public enum MaieuticsProcessSandboxReadMode
{
    /// <summary>Admits the workspace, runtime paths, and configured read grants.</summary>
    Allowlist,

    /// <summary>Admits host-readable files subject to protected paths and explicit denials.</summary>
    HostRead
}

public sealed class MaieuticsModelOptions
{
    public string Provider { get; set; } = "OpenAI";

    public string Name { get; set; } = string.Empty;
}

public sealed class MaieuticsProviderOptions
{
    // Provider-specific legacy sections are read by their registered factories.
}

public sealed class MaieuticsAgentOptions
{
    public int MaxRetainedTurns { get; set; } = 50;

    public int MaxHistoryBytes { get; set; } = 400_000;

    // Legacy configuration input. Normalize before validation and remove after the compatibility window.
    public int? MaxHistoryCharacters { get; set; }

    public int MaxInputCharacters { get; set; } = 32_000;

    public int MaxResponseCharacters { get; set; } = 64_000;

    public int MaxModelIterationsPerTurn { get; set; } = 24;

    public int MaxTurnStopContinuations { get; set; } = 2;

    public TimeSpan MaxTurnDuration { get; set; } = TimeSpan.Zero;

    public int MaxToolCallsPerTurn { get; set; } = 48;

    public int MaxToolArgumentsBytes { get; set; } = 65_536;

    public int MaxInstructionCharacters { get; set; } = 65_536;
    public int MaxToolResultBytes { get; set; } = 262_144;

    public int MaxToolProgressEventsPerCall { get; set; } = 256;

    public int EventBufferCapacity { get; set; } = 128;

    /// <summary>Gets or sets the estimated context-window fraction at which a turn compacts
    /// older history before its first model request. Zero disables automatic compaction.</summary>
    public double AutoCompactionThreshold { get; set; } = 0.8;

    /// <summary>Gets or sets how many recent complete turns compaction keeps verbatim.</summary>
    public int CompactionRetainTurns { get; set; } = 4;

    /// <summary>Gets or sets the maximum character length of one generated summary.</summary>
    public int CompactionMaxSummaryCharacters { get; set; } = 8_000;

    /// <summary>Gets or sets the maximum character length of the turn transcript sent for
    /// summarization.</summary>
    public int CompactionInputCharacters { get; set; } = 48_000;

    /// <summary>Legacy naming switch; an explicit Title.Mode takes precedence.</summary>
    public bool? AutoTitle { get; set; }

    /// <summary>Gets or sets the startup default for session title policies.</summary>
    public MaieuticsTitleOptions Title { get; set; } = new();

    public MaieuticsAgentPersistenceOptions Persistence { get; set; } = new();

    internal void Validate()
    {
        if (Title.Mode is { } mode) MaieuticsTitleOptions.NormalizeMode(mode);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetainedTurns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxHistoryBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInputCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxResponseCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxModelIterationsPerTurn, 1);
        if (MaxTurnStopContinuations is < 0 or > 5)
            throw new ArgumentOutOfRangeException(nameof(MaxTurnStopContinuations), MaxTurnStopContinuations,
                "MaxTurnStopContinuations must be between 0 and 5.");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTurnDuration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolCallsPerTurn, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolArgumentsBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInstructionCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolResultBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxToolProgressEventsPerCall, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(EventBufferCapacity, 1);
        if (AutoCompactionThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(AutoCompactionThreshold), AutoCompactionThreshold,
                "The automatic compaction threshold must be between zero and one.");
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionRetainTurns, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionMaxSummaryCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(CompactionInputCharacters, 1);
    }
}

/// <summary>Configures the startup default; sessions can persist their own title mode.</summary>
public sealed class MaieuticsTitleOptions
{
    /// <summary>Gets or sets auto, initial, or manual; null preserves legacy switch precedence.</summary>
    public string? Mode { get; set; }

    internal static string NormalizeMode(string mode) => mode.ToLowerInvariant() switch
    {
        "auto" => "auto",
        "initial" => "initial",
        "manual" => "manual",
        _ => throw new ArgumentException("Title mode must be auto, initial, or manual.", nameof(mode))
    };
}

/// <summary>Selects whether the process has transcript, fork, and object storage. The value is
/// read at startup and is not hot reloaded.</summary>
public sealed class MaieuticsAgentPersistenceOptions
{
    /// <summary>Gets or sets whether stored sessions, forks, and the object store are
    /// available; enabled by default and set to <see langword="false" /> for an ephemeral
    /// process.</summary>
    public bool Enabled { get; set; } = true;
}
