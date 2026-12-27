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
    internal VariableTable Table { get; } = CreateTable(options, paths, variables);

    internal static VariableTable CreateTable(
        string pluginsRoot,
        ApplicationPaths paths,
        IPermissionVariableSource? variables = null) =>
        CreateTable(
            new PluginHostOptions(pluginsRoot, string.Empty, string.Empty),
            paths,
            variables ?? EmptyVariableSource.Instance);

    private static VariableTable CreateTable(
        PluginHostOptions options,
        ApplicationPaths paths,
        IPermissionVariableSource variables)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(variables);
        return new VariableTable(
            variables,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["dataDir"] = paths.DataRoot,
                ["pluginsDir"] = options.PluginsRoot
            });
    }

    private sealed class EmptyVariableSource : IPermissionVariableSource
    {
        internal static EmptyVariableSource Instance { get; } = new();

        public string? GetVariable(string name) => null;
    }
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
