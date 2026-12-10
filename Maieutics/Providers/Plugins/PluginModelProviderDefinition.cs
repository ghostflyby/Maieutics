using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Providers.Plugins;

internal enum PluginModelProviderProtocol
{
    OpenAiChat,
    OpenAiResponses,
    AnthropicMessages,
    Gemini,
    Worker
}

internal enum PluginModelProviderAuthKind
{
    None,
    Bearer,
    Header,
    ApiKey,
    ResolveAuth
}

/// <summary>One declared authentication strategy. Static strategies read one environment
/// variable; the dynamic strategy asks the plugin's <c>ModelProviderAuth</c> export for a token
/// per request.</summary>
internal sealed record PluginModelProviderAuth(
    PluginModelProviderAuthKind Kind,
    string? Env,
    string? Header,
    string? Scheme,
    string? Export)
{
    internal static readonly PluginModelProviderAuth None = new(
        PluginModelProviderAuthKind.None, null, null, null, null);
}

/// <summary>Optional custom mapping for a provider's model-listing response.</summary>
internal sealed record PluginModelProviderDiscovery(
    string Path,
    string ItemsPath,
    string IdPath,
    string? ContextWindowPath,
    string? MaxOutputTokensPath,
    string? InputModalitiesPath,
    string? OutputModalitiesPath,
    string? GenerationMethodsPath,
    string? IdPrefix)
{
    internal static PluginModelProviderDiscovery Default(PluginModelProviderProtocol protocol)
    {
        return protocol switch
        {
            PluginModelProviderProtocol.Gemini => new(
                "v1beta/models", "models", "name", "inputTokenLimit", "outputTokenLimit",
                "inputModalities", "outputModalities", "supportedGenerationMethods", "models/"),
            PluginModelProviderProtocol.AnthropicMessages => new(
                "v1/models", "data", "id", "context_window", "max_output_tokens",
                "input_modalities", "output_modalities", "supported_generation_methods", null),
            _ => new(
                "models", "data", "id", "context_length", "max_output_tokens",
                "input_modalities", "output_modalities", "supported_generation_methods", null)
        };
    }
}

/// <summary>One validated declarative provider manifest contributed by a plugin.</summary>
internal sealed record PluginModelProviderDefinition(
    string PluginId,
    string Id,
    string DisplayName,
    PluginModelProviderProtocol Protocol,
    Uri? Endpoint,
    PluginModelProviderAuth Auth,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Models,
    PluginModelProviderDiscovery? Discovery,
    string GenerationKey)
{
    /// <summary>The provider identity a model profile records.</summary>
    internal string ProviderName => $"Plugin:{PluginId}/{Id}";

    /// <summary>The deterministic source id used when no configured source names the provider.
    /// Profile identifiers allow only ASCII letters, digits, underscores, and hyphens.</summary>
    internal string SyntheticSourceId
    {
        get
        {
            var raw = $"plugin_{PluginId}_{Id}";
            var sanitized = new string(raw.Select(character =>
                char.IsAsciiLetterOrDigit(character) || character is '_' or '-' ? character : '_').ToArray());
            // A sanitized mismatch can make two distinct declarations share one id; the hash
            // keeps the generated source id deterministic and unique per declaration.
            if (string.Equals(sanitized, raw, StringComparison.Ordinal) && sanitized.Length <= 64)
                return sanitized;

            var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)))[..8];
            return sanitized.Length <= 55 ? sanitized + "_" + hash : sanitized[..55] + "_" + hash;
        }
    }

    internal bool RequiresWorker => Protocol == PluginModelProviderProtocol.Worker;
}

/// <summary>Reads and validates <c>extensions.ModelProvider</c> entries. A malformed entry is
/// skipped with a diagnostic; it never fails the plugin or the whole contribution set.</summary>
internal static class PluginModelProviderDeclaration
{
    internal const int MaximumProvidersPerPlugin = 16;

    private const int MaximumCapabilities = 16;

    internal static PluginModelProviderCatalogResult Read(IEnumerable<PluginDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        var providers = new List<PluginModelProviderDefinition>();
        var diagnostics = new List<string>();
        foreach (var descriptor in descriptors)
        {
            var count = 0;
            foreach (var entry in descriptor.Extensions)
            {
                if (!string.Equals(entry.Kind, ModelProviderContributionKind.Instance.KindName,
                        StringComparison.Ordinal))
                    continue;

                if (++count > MaximumProvidersPerPlugin)
                {
                    diagnostics.Add(
                        $"Plugin '{descriptor.Id}' declares more than {MaximumProvidersPerPlugin} model providers; the extra entries are ignored.");
                    break;
                }

                if (!TryRead(descriptor.Id, entry.Data, out var provider, out var error))
                {
                    diagnostics.Add($"Plugin '{descriptor.Id}' model provider entry: {error}");
                    continue;
                }

                providers.Add(provider);
            }
        }

        return new PluginModelProviderCatalogResult(providers, diagnostics);
    }

    internal static bool TryRead(
        string pluginId,
        JsonElement data,
        [NotNullWhen(true)] out PluginModelProviderDefinition? provider,
        out string error)
    {
        provider = null;
        if (data.ValueKind != JsonValueKind.Object)
        {
            error = "The declaration must be a JSON object.";
            return false;
        }

        if (!TryReadString(data, "id", required: true, out var id, out error) ||
            id is not { Length: > 0 and <= 64 } ||
            !char.IsAsciiLetterOrDigit(id[0]) ||
            id.AsSpan(1).ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-"))
        {
            error = "The provider id must match [A-Za-z0-9][A-Za-z0-9._-]{0,63}.";
            return false;
        }

        if (!TryReadString(data, "protocol", required: true, out var protocolName, out error) ||
            !TryReadProtocol(protocolName, out var protocol))
        {
            error =
                "The protocol must be 'openai-chat', 'openai-responses', 'anthropic-messages', 'gemini', or 'worker'.";
            return false;
        }

        if (!TryReadString(data, "name", required: false, out var displayName, out error)) return false;

        Uri? endpoint = null;
        if (data.TryGetProperty("endpoint", out var endpointElement) &&
            endpointElement.ValueKind != JsonValueKind.Null)
        {
            if (endpointElement.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(endpointElement.GetString(), UriKind.Absolute, out var parsed) ||
                parsed.Scheme is not ("http" or "https"))
            {
                error = "The endpoint must be an absolute HTTP or HTTPS URI.";
                return false;
            }

            endpoint = parsed;
        }

        if (!TryReadAuth(data, out var auth, out error)) return false;
        if (!TryReadCapabilities(data, out var capabilities, out error)) return false;
        if (!TryReadModels(data, out var models, out error)) return false;
        if (!TryReadDiscovery(data, out var discovery, out error)) return false;

        if (protocol == PluginModelProviderProtocol.Worker)
        {
            if (auth.Kind != PluginModelProviderAuthKind.None)
            {
                error = "A worker provider resolves its own credentials; declare auth as 'none'.";
                return false;
            }
        }
        else if (auth.Kind == PluginModelProviderAuthKind.ResolveAuth &&
                 string.IsNullOrWhiteSpace(auth.Export))
        {
            error = "Resolve-auth authentication requires an export name.";
            return false;
        }

        provider = new PluginModelProviderDefinition(
            pluginId,
            id,
            string.IsNullOrWhiteSpace(displayName) ? id : displayName,
            protocol,
            endpoint,
            auth,
            capabilities,
            models,
            discovery,
            data.GetRawText());
        error = string.Empty;
        return true;
    }

    private static bool TryReadProtocol(string? name, out PluginModelProviderProtocol protocol)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "openai-chat":
                protocol = PluginModelProviderProtocol.OpenAiChat;
                return true;
            case "openai-responses":
                protocol = PluginModelProviderProtocol.OpenAiResponses;
                return true;
            case "anthropic-messages":
                protocol = PluginModelProviderProtocol.AnthropicMessages;
                return true;
            case "gemini":
                protocol = PluginModelProviderProtocol.Gemini;
                return true;
            case "worker":
                protocol = PluginModelProviderProtocol.Worker;
                return true;
            default:
                protocol = default;
                return false;
        }
    }

    private static bool TryReadAuth(
        JsonElement data,
        out PluginModelProviderAuth auth,
        out string error)
    {
        auth = PluginModelProviderAuth.None;
        error = string.Empty;
        if (!data.TryGetProperty("auth", out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Object)
        {
            error = "The auth declaration must be an object.";
            return false;
        }

        if (!TryReadString(element, "type", required: true, out var type, out error)) return false;
        var kind = type?.Trim().ToLowerInvariant() switch
        {
            "none" => PluginModelProviderAuthKind.None,
            "bearer" => PluginModelProviderAuthKind.Bearer,
            "header" => PluginModelProviderAuthKind.Header,
            "api-key" => PluginModelProviderAuthKind.ApiKey,
            "resolve-auth" => PluginModelProviderAuthKind.ResolveAuth,
            _ => (PluginModelProviderAuthKind?)null
        };
        if (kind is null)
        {
            error = "The auth type must be 'none', 'bearer', 'header', 'api-key', or 'resolve-auth'.";
            return false;
        }

        if (!TryReadString(element, "env", required: false, out var env, out error) ||
            !TryReadString(element, "header", required: false, out var header, out error) ||
            !TryReadString(element, "scheme", required: false, out var scheme, out error) ||
            !TryReadString(element, "export", required: false, out var export, out error))
            return false;

        if (kind is not (PluginModelProviderAuthKind.None or PluginModelProviderAuthKind.ResolveAuth) &&
            string.IsNullOrWhiteSpace(env))
        {
            error = "A static auth declaration requires an environment variable name.";
            return false;
        }

        if (kind == PluginModelProviderAuthKind.Header && string.IsNullOrWhiteSpace(header))
        {
            error = "Header authentication requires a header name.";
            return false;
        }

        auth = new PluginModelProviderAuth(kind.Value, env, header, scheme, export);
        return true;
    }

    private static bool TryReadCapabilities(
        JsonElement data,
        out IReadOnlyList<string> capabilities,
        out string error)
    {
        capabilities = [];
        error = string.Empty;
        if (!data.TryGetProperty("capabilities", out var element) ||
            element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Array ||
            element.GetArrayLength() > MaximumCapabilities)
        {
            error = $"The capabilities must be an array of at most {MaximumCapabilities} names.";
            return false;
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: > 0 } name)
            {
                error = "Every capability hint must be a non-empty string.";
                return false;
            }

            try
            {
                names.Add(CapabilityRegistry.ParseCapabilityName(name));
            }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                return false;
            }
        }

        capabilities = [.. names];
        return true;
    }

    private static bool TryReadModels(
        JsonElement data,
        out IReadOnlyList<string> models,
        out string error)
    {
        models = [];
        error = string.Empty;
        if (!data.TryGetProperty("models", out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > 256)
        {
            error = "The models declaration must be an array of at most 256 identifiers.";
            return false;
        }

        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String ||
                item.GetString() is not { Length: > 0 and <= 256 } id)
            {
                error = "Every declared model must be a non-empty identifier.";
                return false;
            }

            ids.Add(id);
        }

        models = [.. ids];
        return true;
    }

    private static bool TryReadDiscovery(
        JsonElement data,
        out PluginModelProviderDiscovery? discovery,
        out string error)
    {
        discovery = null;
        error = string.Empty;
        if (!data.TryGetProperty("discovery", out var element) || element.ValueKind == JsonValueKind.Null)
            return true;
        if (element.ValueKind != JsonValueKind.Object)
        {
            error = "The discovery declaration must be an object.";
            return false;
        }

        if (!TryReadString(element, "path", required: false, out var path, out error) ||
            !TryReadString(element, "items", required: false, out var items, out error) ||
            !TryReadString(element, "id", required: false, out var id, out error) ||
            !TryReadString(element, "contextWindow", required: false, out var contextWindow, out error) ||
            !TryReadString(element, "maxOutputTokens", required: false, out var maxOutputTokens, out error) ||
            !TryReadString(element, "inputModalities", required: false, out var inputModalities, out error) ||
            !TryReadString(element, "outputModalities", required: false, out var outputModalities, out error) ||
            !TryReadString(element, "generationMethods", required: false, out var generationMethods, out error) ||
            !TryReadString(element, "idPrefix", required: false, out var idPrefix, out error))
            return false;

        discovery = new PluginModelProviderDiscovery(
            path ?? "models",
            items ?? "data",
            id ?? "id",
            contextWindow,
            maxOutputTokens,
            inputModalities,
            outputModalities,
            generationMethods,
            idPrefix);
        return true;
    }

    private static bool TryReadString(
        JsonElement data,
        string name,
        bool required,
        out string? value,
        out string error)
    {
        value = null;
        error = string.Empty;
        if (!data.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            if (!required) return true;

            error = $"The '{name}' field is required.";
            return false;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            error = $"The '{name}' field must be a string.";
            return false;
        }

        value = element.GetString();
        if (required && string.IsNullOrWhiteSpace(value))
        {
            error = $"The '{name}' field must not be empty.";
            return false;
        }

        return true;
    }
}

internal sealed record PluginModelProviderCatalogResult(
    IReadOnlyList<PluginModelProviderDefinition> Providers,
    IReadOnlyList<string> Diagnostics);
