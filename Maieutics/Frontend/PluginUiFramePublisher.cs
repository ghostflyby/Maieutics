using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Plugins;

namespace Maieutics.Frontend;

/// <summary>
///     Publishes plugin UI frames (ADR 0038 stage 3) into the foreground session's comm plane
///     and announces open form models as display-mime presentations on the session's run stream.
/// </summary>
internal sealed class PluginUiFramePublisher(
    PluginHostManager pluginHosts,
    FrontendCommRouter commRouter,
    FrontendSessionService sessions,
    IFrontendSessionFramePublisher framePublisher) : IPluginUiFramePublisher
{
    public ValueTask PublishAsync(
        string pluginId,
        PluginUiFramePayload frame,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var sessionId = sessions.DescribeSession().Id;
        var effectiveWorkspace = workspaceRoot ?? sessions.GetSessionWorkspaceRoot(sessionId);
        return PublishAsync(
            pluginHosts,
            commRouter,
            sessionId,
            framePublisher,
            pluginId,
            frame,
            effectiveWorkspace,
            cancellationToken);
    }

    internal static ValueTask PublishAsync(
        PluginHostManager manager,
        FrontendCommRouter commRouter,
        string sessionIdText,
        IFrontendSessionFramePublisher framePublisher,
        string pluginId,
        PluginUiFramePayload frame,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(commRouter);
        ArgumentNullException.ThrowIfNull(frame);
        if (string.IsNullOrWhiteSpace(sessionIdText))
            throw new InvalidOperationException("No active session to publish plugin UI into.");

        var sessionId = new AgentSessionId(Guid.ParseExact(sessionIdText, "N"));
        var kind = frame.Kind switch
        {
            "open" => ReplCommKind.Open,
            "close" => ReplCommKind.Close,
            _ => ReplCommKind.Message
        };
        var owner = kind == ReplCommKind.Open
            ? new PluginUiOwner(manager, pluginId, workspaceRoot)
            : null;
        return kind == ReplCommKind.Open
            ? PublishPluginOpenAsync(commRouter, framePublisher, sessionId, frame, owner, cancellationToken)
            : commRouter.PublishFromKernelAsync(
                sessionId.ToString(),
                new ReplCommMessage(kind, frame.CommId, frame.TargetName, frame.Data, null, []),
                owner: null,
                cancellationToken);
    }

    private static async ValueTask PublishPluginOpenAsync(
        FrontendCommRouter commRouter,
        IFrontendSessionFramePublisher framePublisher,
        AgentSessionId sessionId,
        PluginUiFramePayload frame,
        PluginUiOwner? owner,
        CancellationToken cancellationToken)
    {
        await commRouter.PublishFromKernelAsync(
            sessionId.ToString(),
            new ReplCommMessage(ReplCommKind.Open, frame.CommId, frame.TargetName, frame.Data, null, []),
            owner,
            cancellationToken).ConfigureAwait(false);

        JsonElement state = frame.Data is { ValueKind: JsonValueKind.Object } data &&
                            data.TryGetProperty("state", out var stateElement) &&
                            stateElement.ValueKind == JsonValueKind.Object
            ? stateElement.Clone()
            : JsonDocument.Parse("{}").RootElement.Clone();
        var announcement = new Dictionary<string, object?>
        {
            ["application/vnd.maieutics.form+json"] = new Dictionary<string, object?>
            {
                ["modelId"] = frame.CommId,
                ["version"] = 1,
                ["state"] = state
            },
            ["text/plain"] = "Plugin form"
        };
        if (!framePublisher.TryPublishPresentation(
                sessionId,
                "repl.display",
                JsonSerializer.SerializeToElement(
                    announcement,
                    FrontendPluginJsonContext.Default.DictionaryStringObject)))
        {
            await commRouter.PublishFromKernelAsync(
                sessionId.ToString(),
                new ReplCommMessage(ReplCommKind.Close, frame.CommId, null, null, null, []),
                owner: null,
                cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException(
                "The session has no live run stream to announce plugin UI on.");
        }
    }

    private sealed class PluginUiOwner(PluginHostManager manager, string pluginId, string? workspaceRoot)
        : IFrontendKernelCommOwner
    {
        public async ValueTask OnUplinkAsync(ReplCommMessage message, CancellationToken cancellationToken)
        {
            var request = new Dictionary<string, JsonElement>
            {
                ["commId"] = JsonDocument.Parse($"\"{message.CommId}\"").RootElement.Clone()
            };
            if (message.Kind == ReplCommKind.Close)
                request["closed"] = JsonDocument.Parse("true").RootElement.Clone();
            else if (message.Data is { } data)
                request["data"] = data.Clone();

            try
            {
                await manager.ForWorkspace(workspaceRoot).InvokeUiEventAsync(
                    pluginId,
                    JsonSerializer.SerializeToElement(
                        request,
                        ReplControlJsonContext.Default.DictionaryStringJsonElement),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // A stopped or failing worker must not break the comm plane; the invoke
                // already answered typed errors on its own channel.
            }
        }
    }
}
