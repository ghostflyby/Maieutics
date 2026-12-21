using Maieutics.Secrets;

namespace Maieutics.Providers.Anthropic;

/// <summary>The per-profile request settings an Anthropic client captures when it is created.
/// Profile configuration overrides the source defaults where it is present.</summary>
internal sealed record AnthropicChatSettings(
    int MaxOutputTokens,
    int? ThinkingBudgetTokens,
    string? ThinkingEffort,
    bool PromptCaching);

internal sealed class AnthropicSourceOptions
{
    /// <summary>The output ceiling modern Claude models accept. Older models whose maximum is
    /// lower reject the request, so a source targeting one must configure the value.</summary>
    internal const int DefaultMaxOutputTokens = 8192;

    public AnthropicSourceOptions()
    {
    }

    public AnthropicSourceOptions(string apiKey, Uri? endpoint = null)
    {
        ApiKey = apiKey;
        Endpoint = endpoint;
    }

    public string? Provider { get; set; }

    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Optional secret name resolved from the platform secret store when <see cref="ApiKey" /> is absent.</summary>
    public string? ApiKeySecret { get; set; }

    public Uri? Endpoint { get; set; }

    public string? Vendor { get; set; }

    /// <summary>Gets or sets the source-wide output ceiling, or null to use the default.</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Gets or sets the extended-thinking budget in tokens. Mutually exclusive with
    /// <see cref="ThinkingEffort" />.</summary>
    public int? ThinkingBudgetTokens { get; set; }

    /// <summary>Gets or sets the adaptive-thinking effort (<c>low</c>, <c>medium</c>, or
    /// <c>high</c>). Mutually exclusive with <see cref="ThinkingBudgetTokens" />.</summary>
    public string? ThinkingEffort { get; set; }

    /// <summary>Gets or sets whether prompt-cache breakpoints are written. Enabled by default:
    /// the breakpoints are additive and providers that ignore them charge nothing extra.</summary>
    public bool PromptCaching { get; set; } = true;

    internal AnthropicChatSettings ResolveSettings(int? profileMaxOutputTokens, string? profileReasoningEffort)
    {
        var maxOutputTokens = profileMaxOutputTokens ?? MaxOutputTokens ?? DefaultMaxOutputTokens;
        // A profile reasoning selector replaces the source thinking selector entirely. Carrying
        // the source budget alongside a profile effort would make the adapter prefer the budget
        // and silently ignore the profile override.
        var useSourceThinking = profileReasoningEffort is null;
        var effort = NormalizeEffort(useSourceThinking ? ThinkingEffort : profileReasoningEffort);
        var budgetTokens = useSourceThinking ? ThinkingBudgetTokens : null;
        if (budgetTokens is { } budget && maxOutputTokens <= budget)
            throw new ArgumentException(
                "The Anthropic output ceiling must exceed the configured thinking budget.",
                nameof(profileMaxOutputTokens));
        return new AnthropicChatSettings(
            maxOutputTokens,
            budgetTokens,
            effort,
            PromptCaching);
    }

    private static string? NormalizeEffort(string? effort)
    {
        if (effort is null) return null;
        var normalized = effort.Trim().ToLowerInvariant();
        return normalized switch
        {
            "none" or "off" => null,
            "low" or "medium" or "high" => normalized,
            _ => throw new ArgumentException(
                "The Anthropic thinking effort must be 'low', 'medium', 'high', or 'none'.",
                nameof(effort))
        };
    }

    internal void Validate()
    {
        if (Provider is not null && !string.Equals(Provider, "Anthropic", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The Anthropic source Provider must be 'Anthropic'.", nameof(Provider));

        if (ApiKeySecret is not null)
            SecretKey.ValidateSegment(ApiKeySecret.Trim(), nameof(ApiKeySecret));

        ArgumentException.ThrowIfNullOrWhiteSpace(ApiKey);
        if (Endpoint is not null &&
            (!Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException(
                "The Anthropic endpoint must be an absolute HTTP or HTTPS URI.",
                nameof(Endpoint));

        if (Vendor is not null && string.IsNullOrWhiteSpace(Vendor))
            throw new ArgumentException("The Anthropic source Vendor must not be empty.", nameof(Vendor));

        if (MaxOutputTokens is { } maxOutputTokens and < 1)
            throw new ArgumentOutOfRangeException(
                nameof(MaxOutputTokens),
                maxOutputTokens,
                "The Anthropic MaxOutputTokens must be at least 1.");

        if (ThinkingBudgetTokens is { } budgetTokens and < 1024)
            throw new ArgumentOutOfRangeException(
                nameof(ThinkingBudgetTokens),
                budgetTokens,
                "The Anthropic ThinkingBudgetTokens must be at least 1024.");

        if (ThinkingBudgetTokens is not null && ThinkingEffort is not null)
            throw new ArgumentException(
                "The Anthropic thinking budget and adaptive effort cannot both be configured.",
                nameof(ThinkingEffort));

        _ = NormalizeEffort(ThinkingEffort);

        var maxTokens = MaxOutputTokens ?? DefaultMaxOutputTokens;
        if (ThinkingBudgetTokens is { } configuredBudget && maxTokens <= configuredBudget)
            throw new ArgumentException(
                "The Anthropic MaxOutputTokens must exceed ThinkingBudgetTokens.",
                nameof(MaxOutputTokens));
    }
}
