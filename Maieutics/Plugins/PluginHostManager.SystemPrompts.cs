using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Compatibility;
using Maieutics.Control;
using Maieutics.Plugins.Contributions;
using Maieutics.Prompts;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed partial class PluginHostManager
{
    private static readonly JsonElement EmptyOptions = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>Collects approved declarations and live hooks once for a run. No cached last-good
    /// prompt survives revocation, removal or hook failure; running profiles retain their own text.</summary>
    public async Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(CancellationToken cancellationToken)
    {
        return await CollectWithGuardsAsync(null, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(
        PromptComposeContext context,
        JsonElement? options,
        CancellationToken cancellationToken)
    {
        return await CollectWithGuardsAsync(context, _ => options, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SystemPromptContribution>> GetSystemPromptsAsync(
        PromptComposeContext context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        return await CollectWithGuardsAsync(context, optionsAccessor, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SystemPromptContribution>> CollectWithGuardsAsync(
        PromptComposeContext? context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        var target = await EnsureWorkspaceHostReadyAsync(context?.WorkspaceRoot, cancellationToken)
            .ConfigureAwait(false);
        if (!ReferenceEquals(target, this))
        {
            return await target.CollectWithGuardsAsync(context, optionsAccessor, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!IsContributionsEnabledCore(context?.WorkspaceRoot)) return [];
        try
        {
            return await CollectSystemPromptsAsync(context, optionsAccessor, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Stop can cancel and dispose the captured generation between admission and
            // linking its token. Presentation instructions must fail as unavailable here.
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogWarning("Plugin host wait resources were disposed while collecting SystemPrompt instructions.");
            return [];
        }
    }

    public IReadOnlyCollection<string> ActiveExtensionPoints() =>
        ForWorkspace(null).ActiveExtensionPoints();

    private IReadOnlyCollection<string> ActiveExtensionPointsCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        lock (_gate)
            return _contributions.Registrations
                .Where(registration => IsPluginVisibleToWorkspaceLock(registration.PluginId, workspaceRoot))
                .Select(static registration => registration.ExtensionPoint).Distinct(StringComparer.Ordinal).ToArray();
    }

    public IReadOnlyList<SystemPromptProviderDescriptor> DescribeProviders() =>
        ForWorkspace(null).DescribeProviders();

    private IReadOnlyList<SystemPromptProviderDescriptor> DescribeProvidersCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        lock (_gate)
        {
            var result = new List<SystemPromptProviderDescriptor>();
            foreach (var descriptor in PublishedDescriptorsLock())
            {
                if (!IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot)) continue;
                var declarations = descriptor.Extensions
                    .Where(static entry => entry.Kind == ReplExtensionPointName.SystemPrompt)
                    .ToArray();
                if (declarations.Length == 0) continue;
                var provider = declarations
                    .Select(TryReadProviderDeclaration)
                    .OfType<SystemPromptProviderDeclaration>()
                    .FirstOrDefault();
                var (phase, priority) = provider is null
                    ? DescribeSystemPromptDefault(declarations[0])
                    : (provider.Phase, provider.Priority);
                result.Add(new SystemPromptProviderDescriptor(
                    descriptor.Id, phase, priority, descriptor.IsBuiltIn));
            }

            return result;
        }
    }

    private static (PromptPhase Phase, int Priority) DescribeSystemPromptDefault(PluginExtensionEntry declaration)
    {
        if (TryReadProviderDeclaration(declaration) is { } provider) return (provider.Phase, provider.Priority);
        if (SystemPromptContributionKind.TryRead(declaration.Data, "catalog", out var parsed, out _,
                PromptPhase.Capabilities, declaration: true) && parsed.Count > 0)
            return (parsed[0].Phase ?? PromptPhase.Capabilities, parsed[0].Priority ?? 0);

        return (PromptPhase.Capabilities, 0);
    }

    /// <summary>The instruction-surface patterns of every active, approved plugin.
    /// Revocation, disablement, and reload withdraw their patterns immediately because
    /// the snapshot is read per classification.</summary>
    internal IReadOnlyList<string> GetInstructionSurfacePatterns() =>
        ForWorkspace(null).GetInstructionSurfacePatterns();

    private IReadOnlyList<string> GetInstructionSurfacePatternsCore(string? workspaceRoot)
    {
        if (!IsContributionsEnabledCore(workspaceRoot)) return [];
        lock (_gate)
        {
            return PublishedDescriptorsLock()
                .Where(descriptor => IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot))
                .SelectMany(static descriptor => descriptor.InstructionSurfacePatterns)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>Whether the named embedded built-in plugin is active,
    /// and its host is ready (or starting) with contributions enabled. Used by the host
    /// fallback for semantics that survive a missing or failed plugin host (for example the
    /// output-target instruction).</summary>
    internal bool IsBuiltInPluginAvailable(string pluginId) =>
        ForWorkspace(null).IsBuiltInPluginAvailable(pluginId);

    private bool IsBuiltInPluginAvailableCore(string pluginId, string? workspaceRoot)
    {
        bool present;
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot)) return false;
            present = PublishedDescriptorsLock().Any(descriptor =>
                descriptor.Id == pluginId &&
                descriptor.IsBuiltIn &&
                IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot));
        }

        if (!present) return false;
        var status = GetStatus();
        return status.State switch
        {
            PluginHostState.Ready => status.ControlConnected,
            PluginHostState.Starting => true,
            _ => false
        };
    }

    private async Task<IReadOnlyList<SystemPromptContribution>> CollectSystemPromptsAsync(
        PromptComposeContext? context,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (PluginDescriptor Descriptor, SystemPromptProviderDeclaration[] Providers)[] sources;
        CancellationToken generation;
        lock (_lifecycleGate)
        {
            if (_externallyStopped || _stopping is not null) return [];
            generation = _lifetime.Token;
        }
        lock (_gate)
        {
            sources = PublishedDescriptorsLock()
                .Where(descriptor => IsPluginVisibleToWorkspaceLock(descriptor.Id, context?.WorkspaceRoot))
                .Select(descriptor => (descriptor, descriptor.Extensions
                    .Where(static entry => entry.Kind == ReplExtensionPointName.SystemPrompt)
                    .Select(TryReadProviderDeclaration)
                    .OfType<SystemPromptProviderDeclaration>()
                    .DistinctBy(static declaration => declaration.Export)
                    .OrderBy(static declaration => declaration.Export, StringComparer.Ordinal)
                    .ToArray()))
                .ToArray();
        }
        using var deadline = new CancellationTokenSource(SystemPromptContributionKind.CollectionWaitBudget, _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generation, deadline.Token);
        var budgetToken = budget.Token;

        async Task<(PluginDescriptor Descriptor, IReadOnlyList<SystemPromptContribution> Entries)?> CollectPluginAsync(
            PluginDescriptor descriptor,
            SystemPromptProviderDeclaration[] providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation.IsCancellationRequested) return null;
            var entries = new List<SystemPromptContribution>();
            var declarations = descriptor.Extensions.Where(entry => entry.Kind == ReplExtensionPointName.SystemPrompt).ToArray();
            if (declarations.Length > SystemPromptContributionKind.MaximumEntries)
            {
                _logger.LogWarning("Plugin '{PluginId}' declares too many SystemPrompt entries.", descriptor.Id);
                return null;
            }
            foreach (var declaration in declarations)
            {
                if (declaration.Data.TryGetProperty("provider", out _))
                {
                    if (TryReadProviderDeclaration(declaration) is { } providerDeclaration &&
                        descriptor.Workers.Any(worker => worker.ExportName == providerDeclaration.Export))
                        continue;
                    _logger.LogWarning("Plugin '{PluginId}' declares an invalid SystemPrompt provider export.", descriptor.Id);
                    return null;
                }
                if (!SystemPromptContributionKind.TryRead(declaration.Data, descriptor.Id, out var parsed,
                        out var error, PromptPhase.Capabilities, declaration: true))
                {
                    _logger.LogWarning("Plugin '{PluginId}' SystemPrompt declaration rejected: {Reason}", descriptor.Id, error);
                    return null;
                }
                entries.AddRange(parsed);
            }
            if (providers.Length > 0)
            {
                var request = JsonSerializer.SerializeToElement(
                    CreateSystemPromptPayload(context, ResolveOptions(descriptor.Id, optionsAccessor)),
                    ReplControlJsonContext.Default.SystemPromptInvokePayload);
                var outcomes = await Task.WhenAll(providers.Select(provider =>
                    InvokeSystemPromptAsync(descriptor,
                        new PluginRegistration(descriptor.Id, provider.Export, ReplExtensionPointName.SystemPrompt),
                        request, budgetToken, cancellationToken))).ConfigureAwait(false);
                for (var index = 0; index < providers.Length; index++)
                {
                    var providerDeclaration = providers[index];
                    var outcome = outcomes[index];
                    if (outcome?.Value is not { } value) continue;
                    if (SystemPromptContributionKind.TryRead(value, descriptor.Id, out var parsed, out var error,
                            providerDeclaration.Phase, providerDeclaration.Priority, providerDeclaration.AppliesTo))
                        entries.AddRange(parsed);
                    else
                        _logger.LogWarning("Plugin '{PluginId}' SystemPrompt hook rejected: {Reason}", descriptor.Id, error);
                }
            }
            if (entries.Count > SystemPromptContributionKind.MaximumEntries ||
                entries.Sum(entry => (long)entry.Content.Length) > SystemPromptContributionKind.MaximumSourceCharacters ||
                entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != entries.Count)
            {
                _logger.LogWarning("Plugin '{PluginId}' SystemPrompt entries exceed the source budget or repeat a name.", descriptor.Id);
                return null;
            }
            return (descriptor, entries.ToArray());
        }

        var collected = await Task.WhenAll(
            sources.Select(source => CollectPluginAsync(source.Descriptor, source.Providers))).ConfigureAwait(false);
        var result = new List<(PluginDescriptor Descriptor, IReadOnlyList<SystemPromptContribution> Entries)>(collected.Length);
        foreach (var item in collected)
            if (item is { } value) result.Add(value);
        cancellationToken.ThrowIfCancellationRequested();
        var workspaceEntries = CollectWorkspaceSystemPrompts(context);
        // Linearize acquisition against approval, descriptor reload/removal and host stop.
        // No lock is held while invoking workers. A replaced descriptor cannot publish stale text.
        lock (_lifecycleGate)
        {
            if (generation.IsCancellationRequested || _externallyStopped || _stopping is not null) return [];
            lock (_gate)
                return
                [
                    .. result.Where(source => _invocations.IsCurrent(source.Descriptor))
                        .SelectMany(source => source.Entries),
                    .. workspaceEntries
                ];
        }
    }

    private List<SystemPromptContribution> CollectWorkspaceSystemPrompts(PromptComposeContext? context)
    {
        var result = new List<SystemPromptContribution>();
        if (context?.WorkspaceRoot is not { Length: > 0 } workspaceRoot) return result;
        var assets = WorkspaceCompatibilityAssets.Load(
            workspaceRoot,
            _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions());
        foreach (var descriptor in assets.Descriptors)
        {
            foreach (var diagnostic in descriptor.CompatibilityDiagnostics)
                _logger.LogWarning("Workspace compatibility asset: {Diagnostic}", diagnostic);
            var declarations = descriptor.Extensions
                .Where(static entry => entry.Kind == ReplExtensionPointName.SystemPrompt)
                .ToArray();
            if (declarations.Length > SystemPromptContributionKind.MaximumEntries) continue;
            var entries = new List<SystemPromptContribution>();
            var valid = true;
            foreach (var declaration in declarations)
            {
                if (!SystemPromptContributionKind.TryRead(
                        declaration.Data,
                        descriptor.Id,
                        out var parsed,
                        out var error,
                        PromptPhase.Workspace, declaration: true))
                {
                    _logger.LogWarning(
                        "Workspace SystemPrompt declaration rejected: {Reason}", error);
                    valid = false;
                    break;
                }

                entries.AddRange(parsed);
            }

            if (!valid || entries.Count == 0 ||
                entries.Sum(static entry => (long)entry.Content.Length) > SystemPromptContributionKind.MaximumSourceCharacters ||
                entries.Select(static entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != entries.Count)
                continue;
            result.AddRange(entries);
        }

        return result;
    }

    private SystemPromptInvokePayload CreateSystemPromptPayload(PromptComposeContext? context, JsonElement? options)
    {
        if (context is null)
            return new SystemPromptInvokePayload(
                null,
                "root",
                null,
                [],
                [],
                [],
                options ?? EmptyOptions);
        return new SystemPromptInvokePayload(
            context.WorkspaceRoot,
            PromptRunKindNames.ToWireName(context.RunKind),
            context.OutputTarget is { } target
                ? new SystemPromptOutputTargetPayload(
                    PromptOutputTargetNames.ToWireName(target.Kind),
                    new SystemPromptOutputMediaPayload(
                        HasMedia(target, AgentOutputMedia.Text),
                        HasMedia(target, AgentOutputMedia.Structured),
                        HasMedia(target, AgentOutputMedia.Image),
                        HasMedia(target, AgentOutputMedia.Document)))
                : null,
            [.. context.ToolNames.Order(StringComparer.Ordinal)],
            [.. context.McpServers.Order(StringComparer.Ordinal)],
            [.. context.CapabilityNames.Order(StringComparer.Ordinal)],
            options ?? EmptyOptions);
    }

    private static bool HasMedia(AgentOutputTarget target, AgentOutputMedia media) =>
        target.Media.HasFlag(media);

    private static SystemPromptProviderDeclaration? TryReadProviderDeclaration(PluginExtensionEntry entry)
    {
        if (entry.Kind != ReplExtensionPointName.SystemPrompt ||
            !entry.Data.TryGetProperty("provider", out var provider) ||
            provider.ValueKind != JsonValueKind.String ||
            provider.GetString() is not { Length: > 0 and <= 256 } export)
            return null;

        var phase = PromptPhase.Session;
        var priority = 0;
        PromptApplicability? appliesTo = null;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.Data.EnumerateObject())
        {
            if (!fields.Add(property.Name)) return null;
            switch (property.Name)
            {
                case "provider":
                    break;
                case "phase":
                    if (property.Value.ValueKind != JsonValueKind.String ||
                        !PromptPhases.TryParse(property.Value.GetString(), out phase) ||
                        phase == PromptPhase.Base) return null;
                    break;
                case "priority":
                    if (property.Value.ValueKind != JsonValueKind.Number ||
                        !property.Value.TryGetInt32(out priority) ||
                        priority is < -1000 or > 1000) return null;
                    break;
                case "appliesTo":
                    if (!SystemPromptContributionKind.TryReadApplicability(property.Value, out appliesTo)) return null;
                    break;
                default:
                    return null;
            }
        }

        return new SystemPromptProviderDeclaration(export, phase, priority, appliesTo);
    }

    private sealed record SystemPromptProviderDeclaration(
        string Export, PromptPhase Phase, int Priority, PromptApplicability? AppliesTo);

    private async Task<ExtensionCallOutcome?> InvokeSystemPromptAsync(PluginDescriptor descriptor, PluginRegistration registration,
        JsonElement request, CancellationToken budget, CancellationToken caller)
    {
        try
        {
            if (await _invocations.InvokeDeclaredAsync(descriptor, registration, request, budget,
                    SystemPromptContributionKind.CollectionWaitBudget).ConfigureAwait(false) is not { } outcome)
                return null;

            if (outcome is { IsError: false, Value: not null }) return outcome;
            if (!outcome.IsError)
            {
                _logger.LogWarning("Plugin '{PluginId}' SystemPrompt hook returned no instruction array.", registration.PluginId);
                return null;
            }
            _logger.LogWarning("Plugin '{PluginId}' SystemPrompt hook unavailable ({Code}).", registration.PluginId, outcome.Code);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            _logger.LogWarning("Plugin '{PluginId}' SystemPrompt collection stopped or exceeded its total budget.", registration.PluginId);
        }
        catch (InvalidOperationException)
        {
            _logger.LogWarning("Plugin '{PluginId}' SystemPrompt hook has no connected host.", registration.PluginId);
        }
        return null;
    }
}
