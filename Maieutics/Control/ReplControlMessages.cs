using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Control;

/// <summary>Versioned model-orchestration spawn request carried by the control channel
/// (ADR 0031): one subagent child run, scoped to the calling Deno process's owning Agent
/// session.</summary>
internal sealed record SubagentSpawnRequest(
    int Version,
    string Input,
    string? Instructions = null,
    string[]? Tools = null,
    string? SessionId = null,
    string? Profile = null);

/// <summary>The handle of one spawned subagent child run.</summary>
internal sealed record SubagentSpawnedPayload(
    string ChildSessionId,
    string RunId,
    string TaskUri,
    string Status);

/// <summary>The terminal snapshot of one subagent child run; statuses follow the task
/// plane's vocabulary (complete, fail, cancel).</summary>
internal sealed record SubagentResultPayload(
    string ChildSessionId,
    string RunId,
    string Status,
    string? Report,
    bool Truncated,
    SubagentUsagePayload? Usage);

/// <summary>Versioned task-plane cancellation request: the task URI plus the presenting
/// REPL session whose owning Agent session must own the task.</summary>
internal sealed record TaskCancelRequest(
    string Uri,
    string? SessionId = null);

/// <summary>Provider-reported token usage of one subagent child run.</summary>
internal sealed record SubagentUsagePayload(int? Input, int? Output, int? Total);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    MaxDepth = ReplControlLimits.MaximumJsonDepth)]
[JsonSerializable(typeof(SubagentSpawnRequest))]
[JsonSerializable(typeof(SubagentSpawnedPayload))]
[JsonSerializable(typeof(SubagentResultPayload))]
[JsonSerializable(typeof(SubagentUsagePayload))]
[JsonSerializable(typeof(TaskCancelRequest))]
[JsonSerializable(typeof(ToolInvokeRequest))]
[JsonSerializable(typeof(ToolInvokePayload))]
[JsonSerializable(typeof(ScriptToolSchemaPayload))]
[JsonSerializable(typeof(ScriptToolListPayload))]
[JsonSerializable(typeof(PluginUiFramePayload))]
[JsonSerializable(typeof(PluginHttpGatewayPayload))]
[JsonSerializable(typeof(PluginHttpMountPayload))]
[JsonSerializable(typeof(CapabilityInvokePayload))]
[JsonSerializable(typeof(CapabilityResultPayload))]
[JsonSerializable(typeof(ReplEnvelope))]
[JsonSerializable(typeof(PluginEnvelope<HostInvokePayload>), TypeInfoPropertyName = "HostInvokeEnvelope")]
[JsonSerializable(typeof(PluginEnvelope<HostInvokeCancelPayload>), TypeInfoPropertyName = "HostInvokeCancelEnvelope")]
[JsonSerializable(typeof(PluginEnvelope<HostReplDerivePayload>), TypeInfoPropertyName = "HostReplDeriveEnvelope")]
[JsonSerializable(typeof(BusCancelPayload))]
[JsonSerializable(typeof(BusCommPayload))]
[JsonSerializable(typeof(BusErrorPayload))]
[JsonSerializable(typeof(BusAckPayload))]
[JsonSerializable(typeof(ToolProgressPayload))]
[JsonSerializable(typeof(PluginHelloPayload))]
[JsonSerializable(typeof(HostInvokePayload))]
[JsonSerializable(typeof(HostInvokeResultPayload))]
[JsonSerializable(typeof(HostInvokeErrorPayload))]
[JsonSerializable(typeof(HostInvokeCancelPayload))]
[JsonSerializable(typeof(ExtensionRegistryPayload))]
[JsonSerializable(typeof(PluginTriggerPayload))]
[JsonSerializable(typeof(ExtensionRegistryPlugin))]
[JsonSerializable(typeof(PluginStatePayload))]
[JsonSerializable(typeof(ToolHookContextPayload))]
[JsonSerializable(typeof(ToolPostHookContextPayload))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(DiscoverContextPayload))]
[JsonSerializable(typeof(HostReplSpawnedPayload))]
[JsonSerializable(typeof(HostReplExitedPayload))]
[JsonSerializable(typeof(HostReplDerivePayload))]
[JsonSerializable(typeof(HostReplDeriveFailedPayload))]
[JsonSerializable(typeof(HostReplPermissions))]
[JsonSerializable(typeof(SkillsInvokePayload))]
[JsonSerializable(typeof(SystemPromptInvokePayload))]
[JsonSerializable(typeof(SystemPromptOutputTargetPayload))]
[JsonSerializable(typeof(SystemPromptOutputMediaPayload))]
internal sealed partial class ReplControlJsonContext : JsonSerializerContext;

/// <summary>The request the kernel sends a worker's <c>Skills</c> generator export
/// (ADR 0039 stage 2b): the live workspace root, never arbitrary environment.</summary>
internal sealed record SkillsInvokePayload(string? WorkspaceRoot);

/// <summary>Bounded per-run system-instruction context; no transcript, credentials or base prompt.</summary>
internal sealed record SystemPromptInvokePayload(
    string? WorkspaceRoot,
    string? RunKind = null,
    SystemPromptOutputTargetPayload? OutputTarget = null,
    string[]? Tools = null,
    string[]? McpServers = null,
    string[]? Capabilities = null,
    JsonElement? Options = null);

/// <summary>The output consumer exposed to a system-prompt hook.</summary>
internal sealed record SystemPromptOutputTargetPayload(
    string Kind,
    SystemPromptOutputMediaPayload Media);

/// <summary>Media the run's output consumer can read.</summary>
internal sealed record SystemPromptOutputMediaPayload(
    bool Text,
    bool Structured,
    bool Image,
    bool Document);

internal static class ReplControlJson
{
    internal static byte[] Serialize(ReplEnvelope envelope)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ReplControlJsonContext.Default.ReplEnvelope);
        if (bytes.Length > ReplControlLimits.MaximumInboundMessageBytes)
            throw new InvalidOperationException("The control message exceeds the maximum message size.");
        return bytes;
    }
}

/// <summary>Versioned script tool invocation request carried by the control channel.</summary>
internal sealed record ToolInvokeRequest(
    int Version,
    string Tool,
    JsonElement Arguments,
    string? CorrelationId = null,
    string? SessionId = null);

/// <summary>Script tool invocation carried inside a control WebSocket envelope.</summary>
internal sealed record ToolInvokePayload(string Tool, JsonElement Arguments);

/// <summary>Schema descriptor for one script-callable tool exposed to the REPL control channel.</summary>
internal sealed record ScriptToolSchemaPayload(
    string Name,
    string Description,
    JsonElement InputSchema);

/// <summary>Catalog of script-callable tools returned by <c>GET /v1/tools</c>.</summary>
internal sealed record ScriptToolListPayload(
    IReadOnlyList<ScriptToolSchemaPayload> Tools);

/// <summary>
///     One declarative form comm frame pushed by a plugin worker through the
///     <c>ui.models</c> capability (ADR 0038 stage 3): the worker-originated mirror of the
///     comm plane's open/message/close shapes. <c>Kind</c> is <c>open</c> (requires
///     <c>TargetName</c> equal to <c>maieutics.form</c>), <c>message</c>, or <c>close</c>.
/// </summary>
internal sealed record PluginUiFramePayload(
    string Kind,
    string CommId,
    string? TargetName = null,
    JsonElement? Data = null);

/// <summary>
///     Versioned message envelope shared by every control channel bus message. Payloads are
///     domain-shaped JSON; binary data never rides this envelope (native binary frames carry it).
/// </summary>
internal sealed record ReplEnvelope(
    int Version,
    string Type,
    string? CorrelationId = null,
    JsonElement? Payload = null);

internal sealed record PluginEnvelope<T>(int Version, string Type, string CorrelationId, T Payload);

internal static class ReplMessageType
{
    public const string ControlHello = "control.hello";
    public const string ControlReady = "control.ready";
    public const string ControlPing = "control.ping";
    public const string ControlPong = "control.pong";
    public const string ControlCancel = "control.cancel";
    public const string ControlCancelled = "control.cancelled";
    public const string CommOpen = "comm.open";
    public const string CommMsg = "comm.msg";
    public const string CommClose = "comm.close";
    public const string CommAck = "comm.ack";
    public const string ToolInvoke = "tool.invoke";
    public const string ToolProgress = "tool.progress";
    public const string ToolResult = "tool.result";
    public const string HostInvoke = "host.invoke";
    public const string HostInvokeResult = "host.invokeResult";
    public const string HostInvokeError = "host.invokeError";
    public const string HostInvokeCancel = "host.invokeCancel";
    public const string ExtensionRegistry = "extension.registry";
    public const string PluginReload = "plugin.reload";
    public const string PluginTrigger = "plugin.trigger";
    public const string HostReplSpawned = "host.repl.spawned";
    public const string HostReplExited = "host.repl.exited";
    public const string HostReplDerive = "host.repl.derive";
    public const string HostReplDeriveFailed = "host.repl.deriveFailed";
    public const string CapabilityInvoke = "capability.invoke";
    public const string CapabilityResult = "capability.result";
    public const string CapabilityError = "capability.error";
    public const string Error = "error";
}

/// <summary>The core-predefined capability catalog (ADR 0020 §7.2): the closed set of
/// internal kernel capabilities a plugin may request through the host. A capability the
/// catalog does not list is refused before any per-plugin grant check, so new capabilities
/// are always a deliberate kernel-side addition.</summary>
internal static class ReplCapabilityName
{
    public const string ToolsInvoke = "tools.invoke";

    /// <summary>Plugin-owned UI models (ADR 0038 stage 3): a granted worker pushes native
    /// view-family comm frames through the kernel into the session's comm plane.</summary>
    public const string UiModels = "ui.models";

    /// <summary>Plugin skill publication (ADR 0039 stage 3): a granted worker replaces its
    /// published skill set at runtime; the entries merge into the plugin's contribution
    /// slot below the declarative roots and the generated part.</summary>
    public const string SkillsPublish = "skills.publish";
    public const string PermissionsPublish = "permissions.publish";

    /// <summary>IDE read-side queries (ADR 0042 stage D): a granted worker invokes the
    /// kernel's read-only IDE tools (diagnostics, hover, navigation, symbols) — the
    /// whitelist is enforced kernel-side; write tools are unreachable through this
    /// capability.</summary>
    public const string IdeQuery = "ide.query";

    /// <summary>Read-only workspace discovery and bounded text reads (roots, stat,
    /// listing, and UTF-8 text). The kernel resolves every path through the live
    /// workspace snapshot; no Deno filesystem grant is involved.</summary>
    public const string WorkspaceRead = "workspace.read";

    /// <summary>Bounded, tool-free auxiliary model completion.</summary>
    public const string ModelComplete = "model.complete";

    /// <summary>Bounded read-only session metadata and recent turn excerpts.</summary>
    public const string SessionRead = "session.read";

    /// <summary>Scoped persistent memory reads.</summary>
    public const string MemoryRead = "memory.read";

    /// <summary>Scoped persistent memory writes and deletes.</summary>
    public const string MemoryWrite = "memory.write";
}

internal static class PluginCapabilityCatalog
{
    public static readonly IReadOnlyList<string> All =
    [
        ReplCapabilityName.ToolsInvoke, ReplCapabilityName.UiModels, ReplCapabilityName.SkillsPublish,
        ReplCapabilityName.PermissionsPublish,
        ReplCapabilityName.IdeQuery, ReplCapabilityName.WorkspaceRead, ReplCapabilityName.ModelComplete,
        ReplCapabilityName.SessionRead, ReplCapabilityName.MemoryRead, ReplCapabilityName.MemoryWrite
    ];

    public static bool Contains(string capability)
    {
        return All.Any(entry => entry == capability);
    }
}

internal static class ReplExtensionPointName
{
    /// <summary>Collects approved plugin system instructions when a conversation run acquires its profile.</summary>
    public const string SystemPrompt = "SystemPrompt";
    public const string CompactionPrompt = "CompactionPrompt";
    public const string SessionTitle = "SessionTitle";
    public const string McpDiscover = "McpDiscover";
    public const string McpAdjust = "McpAdjust";
    public const string AgentToolPreInvoke = "AgentToolPreInvoke";
    public const string AgentToolPostInvoke = "AgentToolPostInvoke";
    public const string UserPromptSubmit = "UserPromptSubmit";
    public const string TurnStop = "TurnStop";
    public const string PromptTemplate = "PromptTemplate";
    public const string Command = "Command";
    public const string ContextProvider = "ContextProvider";
    public const string ResourceProvider = "ResourceProvider";
    public const string SessionLifecycle = "SessionLifecycle";
    public const string ToolPreInvoke = "ToolPreInvoke";
    public const string ToolPostInvoke = "ToolPostInvoke";

    /// <summary>Model-callable plugin tools (the describe/call phases): the kernel invokes
    /// the worker export with a phase-tagged request at registry reconciliation and per
    /// model tool call. One export is one tool.</summary>
    public const string Tool = "Tool";

    /// <summary>Plugin UI uplink events (ADR 0038 stage 3): the kernel invokes the
    /// worker's registered UiEvent export with {commId, name, payload} when the
    /// frontend sends a frame for one of the plugin's models.</summary>
    public const string UiEvent = "UiEvent";

    /// <summary>Plugin skill-catalog generator (ADR 0039 stage 2): the kernel invokes the
    /// worker's registered Skills export at load/reload and reconciles the returned
    /// descriptor array into the plugin's skill contribution slot. Workers report the
    /// canonical spelling; matching is case-insensitive and the lowercase form is the
    /// recommended authoring spelling.</summary>
    public const string Skills = "Skills";

    /// <summary>Dynamic authentication hook for a declarative plugin model provider: the
    /// kernel invokes the export when a request needs a token and the provider declared
    /// <c>resolve-auth</c>. The worker returns one bounded token descriptor.</summary>
    public const string ModelProviderAuth = "ModelProviderAuth";

    /// <summary>Opt-in scriptable streaming provider (Tier 2): the kernel pulls canonical
    /// chat chunks from the export. The plugin must hold a network grant, which is the
    /// explicit approval that lets its worker talk to the endpoint.</summary>
    public const string ChatProvider = "ChatProvider";

    /// <summary>External declarative/tier-2 tool presentation transform exports.</summary>
    public const string ToolPresenter = "ToolPresenter";

    /// <summary>Assistant artifact renderer exports for custom fence languages and MIME types.</summary>
    public const string ArtifactPresenter = "ArtifactPresenter";

    public static bool IsKnown(string name) => Canonicalize(name) is not null;

    /// <summary>The canonical constant for a known name (any spelling), or null.
    /// Registrations record the canonical spelling so downstream exact comparisons stay
    /// correct regardless of what the reporting side spelled.</summary>
    public static string? Canonicalize(string name)
    {
        foreach (var candidate in (string[])[McpDiscover, McpAdjust, ToolPreInvoke, ToolPostInvoke, Tool, UiEvent,
                     Skills, SystemPrompt, CompactionPrompt, SessionTitle, ModelProviderAuth, ChatProvider, AgentToolPreInvoke, AgentToolPostInvoke, UserPromptSubmit, TurnStop, PromptTemplate, SessionLifecycle,
                     Command, ContextProvider, ResourceProvider, ToolPresenter, ArtifactPresenter])
            if (name.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return candidate;
        return null;
    }
}

internal sealed record BusCancelPayload(string CorrelationId);

/// <summary>Plugin host hello handshake payload, used in place of a session id.</summary>
internal sealed record PluginHelloPayload(string HostId);

internal sealed record BusCommPayload(
    string CommId,
    string? TargetName = null,
    JsonElement? Data = null);

internal sealed record BusErrorPayload(string Code, string Message);

internal sealed record BusAckPayload(string CommId, bool Ok, string? Error = null);

/// <summary>Tool progress pushed over the bus, keyed by the originating tool call.</summary>
internal sealed record ToolProgressPayload(
    int? Progress = null,
    int? Total = null,
    string? Stage = null,
    string? Message = null,
    string? Status = null,
    JsonElement? Data = null);

/// <summary>Progress reporter a tool can pull from its invocation context.</summary>
internal sealed class ReplToolProgress(Func<ToolProgressPayload, CancellationToken, ValueTask> report)
{
    private readonly Func<ToolProgressPayload, CancellationToken, ValueTask> _report =
        report ?? throw new ArgumentNullException(nameof(report));

    public ValueTask ReportAsync(ToolProgressPayload progress, CancellationToken cancellationToken)
    {
        return _report(progress, cancellationToken);
    }
}

/// <summary>
///     Kernel-to-host request to invoke one extension point on one plugin worker (replaces the
///     retired <c>extension.invoke</c> protocol, ADR 0020 §7.2). The host calls the plugin
///     worker's <c>Remote&lt;T&gt;</c> surface directly in-process and answers with
///     <c>host.invokeResult</c> / <c>host.invokeError</c>, echoing the envelope correlationId.
/// </summary>
/// <summary>A plugin worker's request for one core-predefined kernel capability, relayed
/// by the trusted plugin host (ADR 0018 decision 8) with the worker's plugin identity
/// derived from the worker→plugin mapping, never from the frame.</summary>
internal sealed record CapabilityInvokePayload(
    string PluginId,
    string Capability,
    JsonElement? Payload = null);

/// <summary>The kernel's answer to a <see cref="CapabilityInvokePayload" />; the payload is
/// the capability's own result document (for <c>tools.invoke</c>, the tool result
/// envelope).</summary>
internal sealed record CapabilityResultPayload(JsonElement Result);

internal sealed record HostInvokePayload(
    string PluginId,
    string ExportName,
    string ExtensionPoint,
    JsonElement? Request = null);

/// <summary>Host-to-kernel response carrying the extension point result.</summary>
internal sealed record HostInvokeResultPayload(JsonElement? Value = null);

/// <summary>Host-to-kernel typed failure for an extension point call.</summary>
internal sealed record HostInvokeErrorPayload(string Code, string Message);

/// <summary>Kernel → host cancel for one in-flight extension call: the host posts a
/// <c>tool.cancel</c> frame to the owning worker, whose SDK aborts the handler's signal.</summary>
internal sealed record HostInvokeCancelPayload(string PluginId, string ExportName, string CallId);

/// <summary>Host-to-kernel registry snapshot of scanned extension points per worker. The
/// optional <c>ReloadEpochs</c> map counts each plugin's completed lifecycle mutations
/// (reloads and stops) in the reporting host process, letting the kernel attribute a frame
/// to a reload it requested; a host that predates the field omits it.</summary>
/// <summary>A trigger fired on the host (ADR 0036): the kernel republishes the named
/// plugin's MCP registration subset — discovery re-runs and the coordinator recomposes.
/// No worker wake: the rediscover action is pure runtime.</summary>
internal sealed record PluginTriggerPayload(string PluginId, string Trigger);

// States is part of the host's extension-registry wire payload: the kernel no longer
// mirrors per-plugin lifecycle state, but the field keeps the payload shape versioned.
// ReSharper disable once NotAccessedPositionalProperty.Global
internal sealed record ExtensionRegistryPayload(
    IReadOnlyList<ExtensionRegistryPlugin> Plugins,
    IReadOnlyList<PluginStatePayload>? States = null,
    PluginHttpGatewayPayload? HttpGateway = null,
    IReadOnlyDictionary<string, int>? ReloadEpochs = null);

/// <summary>The plugin HTTP gateway's entrance (ADR 0021/0038 stage 4): the host
/// reserves the loopback address and entrance token; the token is a capability
/// carrier — it reaches only bearer-authed frontend surfaces, never logs.</summary>
internal sealed record PluginHttpGatewayPayload(
    string Hostname,
    int Port,
    string Token,
    IReadOnlyList<PluginHttpMountPayload> Mounts);

/// <summary>One live plugin page mount on the gateway.</summary>
internal sealed record PluginHttpMountPayload(
    string PluginId,
    string Specifier,
    bool Live,
    string? AccessToken = null);

internal sealed record ExtensionRegistryPlugin(
    string PluginId,
    string ExportName,
    IReadOnlyList<string> ExtensionPoints,
    string? Specifier = null);

/// <summary>Per-worker lifecycle state published with every registry snapshot.</summary>
internal sealed record PluginStatePayload(
    string PluginId,
    string ExportName,
    string Specifier,
    string State,
    string? Failure = null);

/// <summary>Context passed to a plugin's pre-invoke hook.</summary>
internal sealed record ToolHookContextPayload(
    string Tool,
    JsonElement Arguments,
    string CallId);

/// <summary>Context passed to a plugin's post-invoke hook; observation only.</summary>
internal sealed record ToolPostHookContextPayload(
    string Tool,
    JsonElement Arguments,
    string CallId,
    string Status,
    JsonElement? Result = null,
    string? Origin = null,
    string? SessionId = null);

/// <summary>Context passed to a plugin's MCP discovery extension point.</summary>
internal sealed record DiscoverContextPayload(string Reason);

/// <summary>
///     Host-to-kernel report that the plugin host derived a Deno REPL process for a session
///     (ADR 0020). Carries the REPL child's self-reported <c>Deno.pid</c> so the kernel can
///     register the permission-broker policy and the control-channel identity by pid, exactly as
///     it does for a kernel-derived REPL. Aligns with <c>host.repl.spawned</c> in
///     <c>deno/maieutics-plugin-host/host_repl_protocol.ts</c>.
/// </summary>
internal sealed record HostReplSpawnedPayload(string SessionId, int Generation, int Pid);

/// <summary>
///     Host-to-kernel report that a host-derived Deno REPL process exited (ADR 0020). Releases
///     the pid-scoped permission-broker policy and control-channel session identity. Aligns with
///     <c>host.repl.exited</c> in <c>deno/maieutics-plugin-host/host_repl_protocol.ts</c>; the
///     optional <see cref="Failure"/> mirrors the draft's optional <c>failure</c> reason.
/// </summary>
internal sealed record HostReplExitedPayload(
    string SessionId,
    int Generation,
    int Pid,
    string? Failure = null);

/// <summary>
///     Kernel-to-host instruction to derive a Deno REPL process (ADR 0020, B5). The host is the
///     spawner; the kernel decides the entry module, the complete child environment, and the static
///     permission shell. The host answers with <c>host.repl.spawned</c> / <c>host.repl.exited</c> /
///     <c>host.repl.deriveFailed</c>. Aligns with <c>HostReplDerivePayload</c> in
///     <c>deno/maieutics-plugin-host/host_repl_protocol.ts</c>; field names are CamelCase and
///     <see cref="HostReplPermissions"/> mirrors the draft's <c>boolean | string[]</c> kinds.
/// </summary>
internal sealed record HostReplDerivePayload(
    string SessionId,
    int Generation,
    string EntryUrl,
    Dictionary<string, string> Env,
    HostReplPermissions? Permissions = null,
    bool Report = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? WorkingDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ConfigFile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LockFile = null);

/// <summary>
///     Host-to-kernel report that a <c>host.repl.derive</c> instruction could not be executed
///     BEFORE any pid existed (validation or spawn failure). A failure after the spawn report is
///     reported as <c>host.repl.exited</c> instead, so the kernel never sees both. Aligns with
///     <c>host.repl.deriveFailed</c> in <c>deno/maieutics-plugin-host/host_repl_protocol.ts</c>.
/// </summary>
internal sealed record HostReplDeriveFailedPayload(
    string SessionId,
    int Generation,
    string Message);

/// <summary>
///     Static permission shell the kernel ships with a <c>host.repl.derive</c> instruction, in the
///     <c>Deno.PermissionOptionsObject</c> shape worker-actor <c>spawnProcess</c> accepts:
///     <c>true</c> = allow all, <c>string[]</c> = allowlist, absent = deny. Each kind is a
///     <see cref="JsonElement"/> so both shapes survive source-generated serialization (the same
///     approach <c>PluginHostConfigPermissions</c> uses). Denied kinds are <see langword="null"/>
///     and omitted from the wire (the host's parser accepts only booleans and string arrays).
///     This is the broker's fallback baseline, NOT a security boundary (ADR 0020 decision 1).
///     Aligns with <c>HostReplPermissions</c> in <c>deno/maieutics-plugin-host/host_repl_protocol.ts</c>.
/// </summary>
internal sealed record HostReplPermissions(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Read = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Write = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Net = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Env = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Run = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Ffi = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Sys = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    JsonElement? Import = null);
