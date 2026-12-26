using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Plugins;

/// <summary>Startup-fixed paths and mode for the plugin host runtime.</summary>
internal sealed record PluginHostOptions(
    string PluginsRoot,
    string PluginApprovalsPath,
    string ControlSocketPath,
    bool IncludeBuiltInPlugins = true);

/// <summary>Composes the manifest variable table (ADR 0018 §4) once from startup roots and
/// the live workspace variable source.</summary>
internal sealed class PluginManifestVariables(
    IPermissionVariableSource variables,
    ApplicationPaths paths,
    PluginHostOptions options)
{
    internal VariableTable Table { get; } = new(
        variables ?? throw new ArgumentNullException(nameof(variables)),
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["var.dataDir"] = (paths ?? throw new ArgumentNullException(nameof(paths))).DataRoot,
            ["var.pluginsDir"] = (options ?? throw new ArgumentNullException(nameof(options))).PluginsRoot
        });
}

/// <summary>One incoming <c>capability.invoke</c> envelope queued by <see cref="PluginHostManager" />
/// for asynchronous dispatch by <see cref="PluginCapabilityService" />.</summary>
internal readonly record struct PluginCapabilityInvocation(
    WebSocket Socket,
    ReplEnvelope Envelope,
    CancellationToken Generation,
    PluginHostManager Owner);

/// <summary>Executes script and form tools on behalf of plugin capability and view calls.</summary>
internal interface IPluginToolExecutor
{
    Task<JsonElement> InvokeCapabilityToolAsync(
        string tool,
        JsonElement arguments,
        CancellationToken cancellationToken);

    Task<JsonElement> InvokeFormToolAsync(
        string tool,
        JsonElement arguments,
        string sessionId,
        CancellationToken cancellationToken);
}

/// <summary>Publishes plugin UI frames into the foreground session comm plane.</summary>
internal interface IPluginUiFramePublisher
{
    ValueTask PublishAsync(
        string pluginId,
        PluginUiFramePayload frame,
        string? workspaceRoot,
        CancellationToken cancellationToken);
}
