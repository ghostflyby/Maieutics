using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>
///     Estimates the cost of one turn from the provider-reported token counts and the model
///     identity that produced the turn. Rates are a built-in snapshot of public list prices in
///     United States dollars per million tokens; an unknown model yields no estimate, and the
///     value is display-only — never a billing source.
/// </summary>
internal static class ModelPricing
{
    /// <summary>Per-million-token list prices for one model family.</summary>
    internal sealed record Rates(double Input, double CachedInput, double CacheWrite, double Output);

    // Matched by the longest model-id fragment, so a dated snapshot such as
    // "claude-sonnet-4-5-20250929" prices as its family.
    private static readonly (string Model, Rates Rates)[] KnownModels =
    [
        ("gpt-4o-mini", new Rates(0.15, 0.075, 0.15, 0.60)),
        ("gpt-4o", new Rates(2.50, 1.25, 2.50, 10.00)),
        ("gpt-4.1-mini", new Rates(0.40, 0.10, 0.40, 1.60)),
        ("gpt-4.1-nano", new Rates(0.10, 0.025, 0.10, 0.40)),
        ("gpt-4.1", new Rates(2.00, 0.50, 2.00, 8.00)),
        ("gpt-5-mini", new Rates(0.25, 0.025, 0.25, 2.00)),
        ("gpt-5-nano", new Rates(0.05, 0.005, 0.05, 0.40)),
        ("gpt-5", new Rates(1.25, 0.125, 1.25, 10.00)),
        ("o3-mini", new Rates(1.10, 0.55, 1.10, 4.40)),
        ("o3", new Rates(2.00, 0.50, 2.00, 8.00)),
        ("o4-mini", new Rates(1.10, 0.275, 1.10, 4.40)),
        ("claude-opus-4", new Rates(15.00, 1.50, 18.75, 75.00)),
        ("claude-sonnet-4", new Rates(3.00, 0.30, 3.75, 15.00)),
        ("claude-3-7-sonnet", new Rates(3.00, 0.30, 3.75, 15.00)),
        ("claude-3-5-sonnet", new Rates(3.00, 0.30, 3.75, 15.00)),
        ("claude-haiku-4", new Rates(1.00, 0.10, 1.25, 5.00)),
        ("claude-3-5-haiku", new Rates(0.80, 0.08, 1.00, 4.00)),
        ("gemini-2.5-pro", new Rates(1.25, 0.31, 1.25, 10.00)),
        ("gemini-2.5-flash", new Rates(0.30, 0.075, 0.30, 2.50)),
        ("deepseek-reasoner", new Rates(0.55, 0.14, 0.55, 2.19)),
        ("deepseek-chat", new Rates(0.27, 0.07, 0.27, 1.10))
    ];

    /// <summary>Estimates the turn cost in United States dollars, or null for an unknown model
    /// or a subscription-billed provider.</summary>
    internal static double? Estimate(string? model, AgentTurnUsage usage, string? provider = null)
    {
        if (string.Equals(provider, Providers.ChatGpt.ChatGptProtocol.ProviderName, StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(model) || usage.IsEmpty) return null;
        if (RatesFor(model) is not { } rates) return null;

        var cached = usage.CachedInputTokens ?? 0;
        var cacheCreation = usage.CacheCreationInputTokens ?? 0;
        var input = usage.InputTokens ?? 0;
        var uncachedInput = Math.Max(0, input - cached - cacheCreation);
        var output = usage.OutputTokens ?? 0;
        var cost = (uncachedInput * rates.Input + cached * rates.CachedInput +
                    cacheCreation * rates.CacheWrite + output * rates.Output) / 1_000_000d;
        return Math.Round(cost, 6, MidpointRounding.AwayFromZero);
    }

    private static Rates? RatesFor(string model)
    {
        Rates? matched = null;
        var length = 0;
        foreach (var (name, rates) in KnownModels)
        {
            if (name.Length <= length || !model.Contains(name, StringComparison.OrdinalIgnoreCase)) continue;
            matched = rates;
            length = name.Length;
        }

        return matched;
    }
}
