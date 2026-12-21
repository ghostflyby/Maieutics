using Maieutics.Secrets;

namespace Maieutics.Providers.Gemini;

/// <summary>The per-profile request settings a Gemini client captures when it is created.
/// Profile configuration overrides the source defaults where it is present.</summary>
internal sealed record GeminiChatSettings(
    int MaxOutputTokens,
    int? ThinkingBudgetTokens,
    string? ThinkingLevel,
    bool IncludeThoughts,
    bool GoogleSearch,
    string? CachedContent)
{
    internal bool ThinkingEnabled => ThinkingBudgetTokens is not null || ThinkingLevel is not null;
}

internal sealed class GeminiSourceOptions
{
    /// <summary>The default output ceiling. Gemini's per-model ceiling is discoverable but the
    /// generateContent default is small, so a source starts above it.</summary>
    internal const int DefaultMaxOutputTokens = 8192;

    public GeminiSourceOptions()
    {
    }

    public GeminiSourceOptions(string apiKey, Uri? endpoint = null)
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

    /// <summary>Gets or sets the thinking budget in tokens. Mutually exclusive with
    /// <see cref="ThinkingLevel" />.</summary>
    public int? ThinkingBudgetTokens { get; set; }

    /// <summary>Gets or sets the thinking level (<c>low</c> or <c>high</c>) for models that
    /// select reasoning depth instead of a token budget.</summary>
    public string? ThinkingLevel { get; set; }

    /// <summary>Gets or sets whether thinking summaries are requested. Enabled by default so a
    /// configured thinking mode reports its reasoning; providers that do not support summaries
    /// ignore the flag.</summary>
    public bool IncludeThoughts { get; set; } = true;

    /// <summary>Gets or sets whether the server-executed Google Search grounding tool may be
    /// declared. The resolved capability set still has to include <c>WebSearch</c>.</summary>
    public bool GoogleSearch { get; set; } = true;

    /// <summary>Gets or sets the cached-content resource name to reference, for example
    /// <c>cachedContents/abc123</c>. Gemini then bills the cached prefix at the cached rate.</summary>
    public string? CachedContent { get; set; }

    internal GeminiChatSettings ResolveSettings(int? profileMaxOutputTokens, string? profileReasoningEffort)
    {
        // A profile's reasoning effort is the complete thinking selector: it replaces the
        // source's budget or level rather than combining with it, because Gemini accepts one
        // form at a time.
        if (profileReasoningEffort is not null)
        {
            var level = NormalizeLevel(profileReasoningEffort);
            return new GeminiChatSettings(
                profileMaxOutputTokens ?? MaxOutputTokens ?? DefaultMaxOutputTokens,
                ThinkingBudgetTokens: null,
                level,
                IncludeThoughts,
                GoogleSearch,
                CachedContent);
        }

        return new GeminiChatSettings(
            profileMaxOutputTokens ?? MaxOutputTokens ?? DefaultMaxOutputTokens,
            ThinkingBudgetTokens,
            NormalizeLevel(ThinkingLevel),
            IncludeThoughts,
            GoogleSearch,
            CachedContent);
    }

    internal void Validate()
    {
        if (Provider is not null && !string.Equals(Provider, "Google", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The Gemini source Provider must be 'Google'.", nameof(Provider));

        if (ApiKeySecret is not null)
            SecretKey.ValidateSegment(ApiKeySecret.Trim(), nameof(ApiKeySecret));

        ArgumentException.ThrowIfNullOrWhiteSpace(ApiKey);
        if (Endpoint is not null &&
            (!Endpoint.IsAbsoluteUri || Endpoint.Scheme is not ("http" or "https")))
            throw new ArgumentException(
                "The Gemini endpoint must be an absolute HTTP or HTTPS URI.",
                nameof(Endpoint));

        if (Vendor is not null && string.IsNullOrWhiteSpace(Vendor))
            throw new ArgumentException("The Gemini source Vendor must not be empty.", nameof(Vendor));

        if (MaxOutputTokens is { } maxOutputTokens and < 1)
            throw new ArgumentOutOfRangeException(
                nameof(MaxOutputTokens),
                maxOutputTokens,
                "The Gemini MaxOutputTokens must be at least 1.");

        if (ThinkingBudgetTokens is { } budgetTokens and < 0)
            throw new ArgumentOutOfRangeException(
                nameof(ThinkingBudgetTokens),
                budgetTokens,
                "The Gemini ThinkingBudgetTokens must not be negative.");

        if (ThinkingBudgetTokens is not null && ThinkingLevel is not null)
            throw new ArgumentException(
                "The Gemini thinking budget and thinking level cannot both be configured.",
                nameof(ThinkingLevel));

        _ = NormalizeLevel(ThinkingLevel);

        if (CachedContent is { } cached && string.IsNullOrWhiteSpace(cached))
            throw new ArgumentException("The Gemini cached content name must not be empty.", nameof(CachedContent));
    }

    private static string? NormalizeLevel(string? level)
    {
        if (level is null) return null;
        var normalized = level.Trim().ToLowerInvariant();
        return normalized switch
        {
            "none" or "off" => null,
            "minimal" or "low" => "low",
            "medium" => "medium",
            "high" or "xhigh" or "max" => "high",
            _ => throw new ArgumentException(
                "The Gemini thinking level must be 'minimal', 'low', 'medium', 'high', 'xhigh', 'max', or 'none'.",
                nameof(level))
        };
    }
}
