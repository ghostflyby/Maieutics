using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Control;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    public async Task<SessionTitleCallResult> GetSessionTitleAsync(
        SessionTitleContext context,
        string providerId,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        try
        {
            return await CollectSessionTitleAsync(context, providerId, optionsAccessor, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(
                "Plugin host wait resources were disposed while requesting a SessionTitle.");
            return new SessionTitleCallResult(false, null);
        }
    }

    private async Task<SessionTitleCallResult> CollectSessionTitleAsync(
        SessionTitleContext context,
        string providerId,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_contributionsEnabled) return new SessionTitleCallResult(false, null);
        CancellationToken generation;
        PluginDescriptor? descriptor;
        lock (_lifecycleGate)
        {
            if (_externallyStopped || _stopping is not null) return new SessionTitleCallResult(false, null);
            generation = _lifetime.Token;
        }
        lock (_gate)
        {
            descriptor = _descriptors.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, providerId, StringComparison.Ordinal) &&
                IsPluginActiveLock(candidate.Id) &&
                candidate.Extensions.Any(static entry => entry.Kind == ReplExtensionPointName.SessionTitle));
        }

        if (descriptor is null) return new SessionTitleCallResult(false, null);
        // Re-read the authoritative declaration values so an invalid export never reaches the host.
        PluginRegistration? registration = null;
        foreach (var entry in descriptor.Extensions)
        {
            if (entry.Kind != ReplExtensionPointName.SessionTitle) continue;
            try
            {
                var (export, _) = SessionTitleContributionKind.ParseProvider(entry.Data);
                if (!descriptor.Workers.Any(worker => worker.ExportName == export))
                    continue;
                registration = new PluginRegistration(
                    descriptor.Id, export, ReplExtensionPointName.SessionTitle);
                break;
            }
            catch (JsonException)
            {
                break;
            }
        }

        if (registration is null) return new SessionTitleCallResult(false, null);
        using var deadline = new CancellationTokenSource(
            SessionTitleContributionKind.CollectionWaitBudget, _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, generation, deadline.Token);
        var timedOut = false;
        try
        {
            Task connected;
            lock (_gate)
                connected = Socket is { State: System.Net.WebSockets.WebSocketState.Open }
                    ? Task.CompletedTask : _hostConnectionAttached.Task;
            await connected.WaitAsync(budget.Token).ConfigureAwait(false);
            lock (_gate)
                if (!IsPluginActiveLock(descriptor.Id) ||
                    !_descriptors.Any(current => ReferenceEquals(current, descriptor)))
                    return new SessionTitleCallResult(false, null);
            var request = JsonSerializer.SerializeToElement(
                new SessionTitleInvokePayload(
                    context.InitialRequest,
                    context.LatestAnswer,
                    context.CurrentTitle,
                    context.Profile,
                    optionsAccessor?.Invoke(descriptor.Id) ?? EmptyOptions),
                SessionTitleJsonContext.Default.SessionTitleInvokePayload);
            var outcome = await InvokeExtensionPointAsync(
                registration.PluginId,
                registration.ExportName,
                ReplExtensionPointName.SessionTitle,
                request,
                budget.Token,
                SessionTitleContributionKind.CollectionWaitBudget).ConfigureAwait(false);
            if (outcome.IsError)
            {
                timedOut = outcome.Code is "model_timeout" or "capability_timeout";
                _logger.LogWarning(
                    "Plugin '{PluginId}' SessionTitle hook unavailable ({Code}).",
                    descriptor.Id, outcome.Code);
                return new SessionTitleCallResult(false, null, timedOut);
            }

            if (!SessionTitleContributionKind.TryReadResult(outcome.Value ?? default, out var title))
            {
                _logger.LogWarning(
                    "Plugin '{PluginId}' SessionTitle hook returned an invalid result.", descriptor.Id);
                return new SessionTitleCallResult(false, null);
            }

            return new SessionTitleCallResult(true, title);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = deadline.IsCancellationRequested;
            _logger.LogWarning(
                "Plugin '{PluginId}' SessionTitle hook did not settle within its budget.", descriptor.Id);
        }
        catch (InvalidOperationException)
        {
            _logger.LogWarning(
                "Plugin '{PluginId}' SessionTitle hook has no connected host.", descriptor.Id);
        }

        return new SessionTitleCallResult(false, null, timedOut);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionTitleInvokePayload))]
internal sealed partial class SessionTitleJsonContext : JsonSerializerContext;

internal sealed record SessionTitleInvokePayload(
    string InitialRequest,
    string? LatestAnswer,
    string? CurrentTitle,
    string? Profile,
    JsonElement Options);
