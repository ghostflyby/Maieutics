using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Compatibility;
using Maieutics.Control;
using Maieutics.Plugins.Contributions;
using Microsoft.Extensions.Logging;

namespace Maieutics.Plugins;

internal sealed record PluginPromptTemplateInfo(
    string PluginId,
    string Source,
    string Name,
    string Description,
    IReadOnlyList<PromptTemplateArgument> Arguments,
    bool IsBuiltIn);

internal sealed record PromptTemplateExpansionResult(
    bool Found,
    bool Success,
    string? TemplateName = null,
    string? Text = null,
    string? Error = null);

internal sealed record PromptTemplateCandidate(
    PluginDescriptor Descriptor,
    string Name,
    string Description,
    IReadOnlyList<PromptTemplateArgument> Arguments,
    PromptTemplateDeclaration? Declaration,
    PromptTemplateProviderDeclaration? Provider);

internal sealed partial class PluginHostManager
{
    internal IReadOnlyList<PluginPromptTemplateInfo> SnapshotPromptTemplates() =>
        ForWorkspace(null).SnapshotPromptTemplates();

    private IReadOnlyList<PluginPromptTemplateInfo> SnapshotPromptTemplatesCore(string? workspaceRoot)
    {
        return SelectPromptTemplateCandidates(workspaceRoot)
            .Select(static candidate => new PluginPromptTemplateInfo(
                candidate.Descriptor.Id,
                candidate.Descriptor.CompatibilityFormat is not null ? "workspace" : candidate.Descriptor.IsBuiltIn ? "builtin" : "plugin",
                candidate.Name,
                candidate.Description,
                candidate.Arguments,
                candidate.Descriptor.IsBuiltIn))
            .OrderBy(static template => template.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private IReadOnlyList<PromptTemplateCandidate> SelectPromptTemplateCandidates(string? workspaceRoot)
    {
        var candidates = new List<PromptTemplateCandidate>();
        var descriptors = ActiveTemplateDescriptors(workspaceRoot).ToList();
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var assets = WorkspaceCompatibilityAssets.Load(
                workspaceRoot,
                _runtimeConfiguration?.CompatibilityOptions ?? new MaieuticsCompatibilityOptions());
            descriptors.InsertRange(0, assets.Descriptors);
            foreach (var diagnostic in assets.Descriptors.SelectMany(static descriptor => descriptor.CompatibilityDiagnostics))
                _logger.LogWarning("Workspace compatibility asset: {Diagnostic}", diagnostic);
        }

        foreach (var descriptor in descriptors)
        {
            foreach (var entry in descriptor.Extensions)
            {
                if (entry.Kind != ReplExtensionPointName.PromptTemplate) continue;
                try
                {
                    if (entry.Data.TryGetProperty("provider", out _))
                    {
                        var provider = PromptTemplateContributionKind.ParseProvider(entry.Data);
                        if (descriptor.Workers.All(worker =>
                                !string.Equals(worker.ExportName, provider.Export, StringComparison.Ordinal)))
                        {
                            _logger.LogWarning(
                                "Plugin '{PluginId}' PromptTemplate provider '{Export}' does not name a declared worker export.",
                                descriptor.Id, provider.Export);
                            continue;
                        }

                        candidates.Add(new PromptTemplateCandidate(
                            descriptor,
                            provider.Name,
                            provider.Description,
                            provider.Arguments,
                            null,
                            provider));
                    }
                    else
                    {
                        var declaration = PromptTemplateContributionKind.ParseStatic(entry.Data, descriptor.Id);
                        candidates.Add(new PromptTemplateCandidate(
                            descriptor,
                            declaration.Name,
                            declaration.Description,
                            declaration.Arguments,
                            declaration,
                            null));
                    }
                }
                catch (JsonException exception)
                {
                    _logger.LogWarning(
                        "Plugin '{PluginId}' PromptTemplate declaration rejected: {Reason}",
                        descriptor.Id, exception.Message);
                }
            }
        }

        var selected = new Dictionary<string, PromptTemplateCandidate>(StringComparer.Ordinal);
        foreach (var candidate in candidates
                     .OrderBy(static candidate => candidate.Name, StringComparer.Ordinal)
                     .ThenBy(static candidate => candidate.Descriptor.CompatibilityFormat is not null ? 0 :
                         candidate.Descriptor.IsBuiltIn ? 2 : 1)
                     .ThenBy(static candidate => candidate.Descriptor.Id, StringComparer.Ordinal))
        {
            if (selected.TryGetValue(candidate.Name, out var existing))
            {
                _logger.LogWarning(
                    "Prompt template '{Name}' from plugin '{PluginId}' is shadowed by '{SelectedPluginId}'.",
                    candidate.Name,
                    candidate.Descriptor.Id,
                    existing.Descriptor.Id);
                continue;
            }

            selected.Add(candidate.Name, candidate);
        }

        var commandNames = ProvidersCore(ReplExtensionPointName.Command, workspaceRoot)
            .Select(static provider => provider.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visible = new List<PromptTemplateCandidate>(selected.Count);
        foreach (var candidate in selected.Values)
        {
            if (commandNames.Contains(candidate.Name))
            {
                _logger.LogWarning(
                    "Prompt template '{Name}' from plugin '{PluginId}' is shadowed by a plugin command with the same name.",
                    candidate.Name, candidate.Descriptor.Id);
                continue;
            }

            visible.Add(candidate);
        }

        return visible.OrderBy(static candidate => candidate.Name, StringComparer.Ordinal).ToArray();
    }

    private PluginDescriptor[] ActiveTemplateDescriptors(string? workspaceRoot)
    {
        lock (_gate)
        {
            if (!IsContributionsEnabledLock(workspaceRoot)) return [];
            return _contributions.ActiveDescriptors
                .Where(descriptor => IsPluginVisibleToWorkspaceLock(descriptor.Id, workspaceRoot))
                .OrderBy(static descriptor => descriptor.Id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    internal async Task<PromptTemplateExpansionResult> ExpandPromptTemplateInvocationAsync(
        string text,
        string sessionId,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        if (!TryReadInvocation(text, out var name, out var argumentText) ||
            !PromptTemplateContributionKind.IsValidName(name))
            return new PromptTemplateExpansionResult(false, false);

        var selected = SelectPromptTemplateCandidates(workspaceRoot)
            .FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
        if (selected is null) return new PromptTemplateExpansionResult(false, false);

        if (!TrySplitArguments(argumentText, out var tokens, out var tokenError))
            return new PromptTemplateExpansionResult(true, false, name, Error: tokenError);

        if (!TryParseArguments(selected.Arguments, tokens, name, out var values, out var argumentError))
            return new PromptTemplateExpansionResult(true, false, name, Error: argumentError);
        if (!PromptTemplateContributionKind.TryResolveArguments(
                name, selected.Arguments, values, out var resolved, out var resolveError))
            return new PromptTemplateExpansionResult(true, false, name, Error: resolveError);

        if (selected.Declaration is { } declaration)
        {
            return PromptTemplateContributionKind.TryInterpolate(
                declaration, resolved, out var expanded, out var error)
                ? new PromptTemplateExpansionResult(true, true, name, expanded)
                : new PromptTemplateExpansionResult(true, false, name, Error: error);
        }

        if (selected.Provider is not { } provider) return new PromptTemplateExpansionResult(false, false);
        var providerDescriptor = selected.Descriptor;
        var registration = new PluginRegistration(
            providerDescriptor.Id, provider.Export, ReplExtensionPointName.PromptTemplate);
        var payload = new PromptTemplateInvokePayload(
            name,
            resolved,
            FormatSessionId(sessionId),
            workspaceRoot,
            ResolveOptions(providerDescriptor.Id));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), _timeProvider);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, deadline.Token, _lifetime.Token);
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            var serialized = JsonSerializer.SerializeToElement(
                payload, PromptTemplateJsonContext.Default.PromptTemplateInvokePayload);
            var outcome = await _invocations.InvokeDeclaredAsync(
                providerDescriptor, registration, serialized, budget.Token, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            if (outcome is { } result && !result.IsError &&
                TryReadProviderText(result.Value, out var expanded))
                return new PromptTemplateExpansionResult(true, true, name, expanded);
            _logger.LogWarning(
                "PromptTemplate provider failed for plugin {PluginId} export {ExportName}.",
                providerDescriptor.Id, provider.Export);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(
                "PromptTemplate provider unavailable for plugin {PluginId} export {ExportName}.",
                providerDescriptor.Id, provider.Export);
        }

        return new PromptTemplateExpansionResult(true, false, name,
            Error: $"The prompt template '{name}' could not be expanded.");
    }

    private static bool TryParseArguments(
        IReadOnlyList<PromptTemplateArgument> declarations,
        IReadOnlyList<string> tokens,
        string name,
        out Dictionary<string, string> arguments,
        out string error)
    {
        arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        error = string.Empty;
        var positional = 0;
        foreach (var token in tokens)
        {
            var equals = token.IndexOf('=');
            if (equals > 0 && IsArgumentName(token[..equals]))
            {
                var key = token[..equals];
                if (!arguments.TryAdd(key, token[(equals + 1)..]))
                {
                    error = $"Argument '{key}' was supplied more than once.";
                    return false;
                }

                continue;
            }

            while (positional < declarations.Count && arguments.ContainsKey(declarations[positional].Name))
                positional++;
            if (positional >= declarations.Count)
            {
                error = $"The prompt template '{name}' received too many positional arguments.";
                return false;
            }

            arguments.Add(declarations[positional].Name, token);
            positional++;
        }

        return true;
    }

    private static bool TryReadProviderText(JsonElement? value, out string text)
    {
        text = string.Empty;
        if (value is not { } payload) return false;
        if (payload.ValueKind == JsonValueKind.String && payload.GetString() is { } direct)
        {
            if (string.IsNullOrWhiteSpace(direct)) return false;
            text = direct;
            return true;
        }

        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("text", out var textElement) &&
            textElement.ValueKind == JsonValueKind.String &&
            textElement.GetString() is { } objectText)
        {
            if (string.IsNullOrWhiteSpace(objectText)) return false;
            text = objectText;
            return true;
        }

        return false;
    }

    private static bool IsArgumentName(string value)
    {
        if (value.Length is 0 or > 32) return false;
        foreach (var character in value)
            if (!(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'))
                return false;
        return true;
    }

    private static bool TryReadInvocation(string text, out string name, out string argumentText)
    {
        name = string.Empty;
        argumentText = string.Empty;
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length < 2 || trimmed[0] != '/') return false;
        var end = 1;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end])) end++;
        name = trimmed[1..end].ToString();
        argumentText = end < trimmed.Length ? trimmed[end..].Trim().ToString() : string.Empty;
        return true;
    }

    private static bool TrySplitArguments(string text, out IReadOnlyList<string> tokens, out string error)
    {
        var result = new List<string>();
        var builder = new StringBuilder();
        char? quote = null;
        var escaped = false;
        foreach (var character in text)
        {
            if (escaped)
            {
                builder.Append(character);
                escaped = false;
                continue;
            }

            if (character == '\\' && quote is not null)
            {
                escaped = true;
                continue;
            }

            if (quote is not null)
            {
                if (character == quote.Value) quote = null;
                else builder.Append(character);
                continue;
            }

            if (character is '"' or '\'' && builder.Length == 0)
            {
                quote = character;
                continue;
            }

            if (char.IsWhiteSpace(character))
            {
                if (builder.Length > 0)
                {
                    result.Add(builder.ToString());
                    builder.Clear();
                }

                continue;
            }

            if (character is '"' or '\'' && builder.Length > 0 && builder[^1] == '=')
            {
                quote = character;
                continue;
            }

            builder.Append(character);
        }

        if (quote is not null)
        {
            tokens = [];
            error = "The prompt template argument has an unterminated quote.";
            return false;
        }

        if (builder.Length > 0) result.Add(builder.ToString());
        tokens = result;
        error = string.Empty;
        return true;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PromptTemplateInvokePayload))]
internal sealed partial class PromptTemplateJsonContext : JsonSerializerContext;

internal sealed record PromptTemplateInvokePayload(
    string Name,
    Dictionary<string, string> Arguments,
    string SessionId,
    string? WorkspaceRoot,
    JsonElement Options);
