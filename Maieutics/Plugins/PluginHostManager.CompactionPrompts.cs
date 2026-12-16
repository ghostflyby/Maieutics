using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Control;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    public async Task<IReadOnlyList<CompactionPromptContribution>> GetCompactionPromptsAsync(
        CompactionPromptContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CollectCompactionPromptsAsync(context, optionsAccessor, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning(
                "Plugin host wait resources were disposed while collecting CompactionPrompt instructions.");
            return [];
        }
    }

    private async Task<IReadOnlyList<CompactionPromptContribution>> CollectCompactionPromptsAsync(
        CompactionPromptContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_contributionsEnabled) return [];
        PluginDescriptor[] descriptors;
        CancellationToken generation;
        lock (_lifecycleGate)
        {
            if (_externallyStopped || _stopping is not null) return [];
            generation = _lifetime.Token;
        }
        lock (_gate)
        {
            descriptors = (_contributions?.ActiveDescriptors ?? [])
                .Where(descriptor => IsPluginActiveLock(descriptor.Id))
                .OrderBy(static descriptor => descriptor.Id, StringComparer.Ordinal)
                .ToArray();
        }

        using var deadline = new CancellationTokenSource(
            CompactionPromptContributionKind.CollectionWaitBudget, _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, generation, deadline.Token);
        var results = new List<(PluginDescriptor Descriptor, IReadOnlyList<CompactionPromptContribution> Entries)>();
        foreach (var descriptor in descriptors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation.IsCancellationRequested) break;
            var pluginStarted = Stopwatch.GetTimestamp();
            var declarations = descriptor.Extensions
                .Where(static entry => entry.Kind == ReplExtensionPointName.CompactionPrompt)
                .ToArray();
            if (declarations.Length > CompactionPromptContributionKind.MaximumEntries)
            {
                _logger.LogWarning(
                    "Plugin '{PluginId}' declared {Count} CompactionPrompt entries; the maximum is {Maximum}.",
                    descriptor.Id, declarations.Length, CompactionPromptContributionKind.MaximumEntries);
                _logger.LogDebug(
                    "CompactionPrompt plugin '{PluginId}' finished status=rejected directives=0 characters=0 durationMs={DurationMs}.",
                    descriptor.Id, ElapsedMilliseconds(pluginStarted));
                continue;
            }
            var entries = new List<CompactionPromptContribution>();
            var valid = true;
            var providers = new List<CompactionPromptProviderDeclaration>();
            foreach (var declaration in declarations)
            {
                if (declaration.Data.TryGetProperty("provider", out _))
                {
                    CompactionPromptProviderDeclaration? provider;
                    try
                    {
                        provider = CompactionPromptContributionKind.ParseProvider(declaration.Data);
                    }
                    catch (JsonException)
                    {
                        _logger.LogWarning(
                            "Plugin '{PluginId}' has a malformed CompactionPrompt provider declaration.",
                            descriptor.Id);
                        valid = false;
                        break;
                    }

                    if (provider is { } declarationValue &&
                        descriptor.Workers.Any(worker => worker.ExportName == declarationValue.Export))
                    {
                        providers.Add(declarationValue);
                        continue;
                    }

                    _logger.LogWarning(
                        "Plugin '{PluginId}' CompactionPrompt provider does not name a declared worker export.",
                        descriptor.Id);
                    valid = false;
                    break;
                }

                try
                {
                    entries.Add(CompactionPromptContributionKind.ParseStatic(
                        declaration.Data, descriptor.Id));
                }
                catch (JsonException)
                {
                    _logger.LogWarning(
                        "Plugin '{PluginId}' has a malformed static CompactionPrompt declaration.",
                        descriptor.Id);
                    valid = false;
                    break;
                }
            }

            if (!valid)
            {
                _logger.LogDebug(
                    "CompactionPrompt plugin '{PluginId}' finished status=rejected directives=0 characters=0 durationMs={DurationMs}.",
                    descriptor.Id, ElapsedMilliseconds(pluginStarted));
                continue;
            }
            var request = JsonSerializer.SerializeToElement(
                new CompactionPromptInvokePayload(
                    context.WorkspaceRoot,
                    context.Trigger,
                    context.TurnCount,
                    context.CutoffTurns,
                    context.RetainedTurns,
                    context.MaxSummaryCharacters,
                    optionsAccessor?.Invoke(descriptor.Id) ?? EmptyOptions),
                CompactionPromptJsonContext.Default.CompactionPromptInvokePayload);
            foreach (var provider in providers.DistinctBy(static declaration => declaration.Export))
            {
                if (budget.IsCancellationRequested) break;
                var providerStarted = Stopwatch.GetTimestamp();
                var outcome = await InvokeCompactionPromptAsync(
                    descriptor,
                    new PluginRegistration(descriptor.Id, provider.Export, ReplExtensionPointName.CompactionPrompt),
                    request, budget.Token, cancellationToken).ConfigureAwait(false);
                var providerDuration = ElapsedMilliseconds(providerStarted);
                if (outcome?.Value is not { } value)
                {
                    _logger.LogDebug(
                        "CompactionPrompt plugin '{PluginId}' provider '{Export}' finished status={Status} directives=0 characters=0 durationMs={DurationMs}.",
                        descriptor.Id, provider.Export,
                        outcome is { IsError: true } failed ? failed.Code : "unavailable",
                        providerDuration);
                    continue;
                }
                if (CompactionPromptContributionKind.TryRead(value, descriptor.Id, provider.Priority,
                        out var parsed, out var error))
                {
                    entries.AddRange(parsed);
                    _logger.LogDebug(
                        "CompactionPrompt plugin '{PluginId}' provider '{Export}' finished status=ok directives={Count} characters={Characters} durationMs={DurationMs}.",
                        descriptor.Id, provider.Export, parsed.Count,
                        parsed.Sum(static entry => entry.Content.Length), providerDuration);
                }
                else
                {
                    _logger.LogWarning(
                        "Plugin '{PluginId}' CompactionPrompt hook rejected: {Reason}",
                        descriptor.Id, error);
                    _logger.LogDebug(
                        "CompactionPrompt plugin '{PluginId}' provider '{Export}' finished status=invalid_result directives=0 characters=0 durationMs={DurationMs}.",
                        descriptor.Id, provider.Export, providerDuration);
                }
            }

            if (entries.Count > CompactionPromptContributionKind.MaximumEntries ||
                entries.Sum(entry => (long)entry.Content.Length) >
                CompactionPromptContributionKind.MaximumSourceCharacters ||
                entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != entries.Count)
            {
                _logger.LogWarning(
                    "Plugin '{PluginId}' CompactionPrompt declarations were rejected for exceeding bounds or duplicating names.",
                    descriptor.Id);
                _logger.LogDebug(
                    "CompactionPrompt plugin '{PluginId}' finished status=rejected directives={Count} characters={Characters} durationMs={DurationMs}.",
                    descriptor.Id, entries.Count, entries.Sum(static entry => entry.Content.Length),
                    ElapsedMilliseconds(pluginStarted));
                continue;
            }
            _logger.LogDebug(
                "CompactionPrompt plugin '{PluginId}' finished status={Status} directives={Count} characters={Characters} durationMs={DurationMs}.",
                descriptor.Id, budget.IsCancellationRequested ? "budget_exhausted" : "ok",
                entries.Count, entries.Sum(static entry => entry.Content.Length),
                ElapsedMilliseconds(pluginStarted));
            results.Add((descriptor, entries.ToArray()));
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifecycleGate)
        {
            if (generation.IsCancellationRequested || _externallyStopped || _stopping is not null) return [];
            lock (_gate)
                return results.Where(source =>
                        IsPluginActiveLock(source.Descriptor.Id) &&
                        _descriptors.Any(current => ReferenceEquals(current, source.Descriptor)))
                    .SelectMany(source => source.Entries).ToArray();
        }
    }

    private static long ElapsedMilliseconds(long started) =>
        (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private async Task<ExtensionCallOutcome?> InvokeCompactionPromptAsync(
        PluginDescriptor descriptor,
        PluginRegistration registration,
        JsonElement request,
        CancellationToken budget,
        CancellationToken caller)
    {
        try
        {
            Task connected;
            lock (_gate)
                connected = Socket is { State: System.Net.WebSockets.WebSocketState.Open }
                    ? Task.CompletedTask : _hostConnectionAttached.Task;
            await connected.WaitAsync(budget).ConfigureAwait(false);
            lock (_gate)
                if (!IsPluginActiveLock(descriptor.Id) ||
                    !_descriptors.Any(current => ReferenceEquals(current, descriptor)))
                    return null;
            var outcome = await InvokeExtensionPointAsync(
                registration.PluginId,
                registration.ExportName,
                ReplExtensionPointName.CompactionPrompt,
                request,
                budget,
                CompactionPromptContributionKind.CollectionWaitBudget).ConfigureAwait(false);
            if (!outcome.IsError && outcome.Value is not null) return outcome;
            if (!outcome.IsError)
            {
                _logger.LogWarning(
                    "Plugin '{PluginId}' CompactionPrompt hook returned no instruction array.",
                    registration.PluginId);
                return null;
            }

            _logger.LogWarning(
                "Plugin '{PluginId}' CompactionPrompt hook unavailable ({Code}).",
                registration.PluginId, outcome.Code);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Plugin '{PluginId}' CompactionPrompt collection stopped or exceeded its total budget.",
                registration.PluginId);
        }
        catch (InvalidOperationException)
        {
            _logger.LogWarning(
                "Plugin '{PluginId}' CompactionPrompt hook has no connected host.",
                registration.PluginId);
        }

        return null;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CompactionPromptInvokePayload))]
internal sealed partial class CompactionPromptJsonContext : JsonSerializerContext;

internal sealed record CompactionPromptInvokePayload(
    string? WorkspaceRoot,
    string Trigger,
    int TurnCount,
    int CutoffTurns,
    int RetainedTurns,
    int MaxSummaryCharacters,
    JsonElement Options);
