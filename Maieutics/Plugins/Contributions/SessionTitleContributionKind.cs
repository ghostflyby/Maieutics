using System.Text.Json;
using Maieutics.Control;

namespace Maieutics.Plugins.Contributions;

/// <summary>Sanitized context passed to one session-title provider.</summary>
internal sealed record SessionTitleContext(
    string InitialRequest,
    string? LatestAnswer,
    string? CurrentTitle,
    string? Profile = null);

/// <summary>The provider result; a null title explicitly declines to name the session.</summary>
internal sealed record SessionTitleResult(string? Title);

/// <summary>Whether a provider ran and, when it did, its title result.</summary>
internal sealed record SessionTitleCallResult(bool Executed, string? Title, bool TimedOut = false);

/// <summary>Bridge source for the active session-title worker provider.</summary>
internal interface ISessionTitleSource
{
    Task<SessionTitleCallResult> GetSessionTitleAsync(
        SessionTitleContext context,
        string providerId,
        Func<string, JsonElement?>? optionsAccessor,
        CancellationToken cancellationToken);
}

/// <summary>Declarative provider declaration and result grammar for SessionTitle.</summary>
internal sealed class SessionTitleContributionKind : ContributionKindContract
{
    public const string ExtensionKind = ReplExtensionPointName.SessionTitle;
    internal const int MaximumProviders = 4;
    // Covers the outer model.complete capability budget (35 s) with margin.
    internal static readonly TimeSpan CollectionWaitBudget = TimeSpan.FromSeconds(40);

    public static readonly SessionTitleContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string ExtensionPointName => ReplExtensionPointName.SessionTitle;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(MaximumProviders, MaximumProviders, false, false, null, false);

    internal static (string Export, int Priority) ParseProvider(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("SessionTitle entries must be objects.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        string? export = null;
        foreach (var property in entry.EnumerateObject())
        {
            if (!fields.Add(property.Name))
                throw new JsonException("SessionTitle contains a repeated field.");
            if (property.Name != "provider" ||
                property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString() is not { Length: > 0 and <= 256 } value)
                throw new JsonException("SessionTitle requires exactly one string 'provider' property.");
            export = value;
        }

        if (export is null)
            throw new JsonException("SessionTitle requires a 'provider' property.");
        return (export, 0);
    }

    internal static bool TryReadResult(JsonElement value, out SessionTitleResult result)
    {
        result = new SessionTitleResult(null);
        if (value.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!seen.Add(property.Name) || property.Name != "title") return false;
        if (!value.TryGetProperty("title", out var titleValue)) return false;
        if (titleValue.ValueKind == JsonValueKind.Null)
            return true;

        if (titleValue.ValueKind != JsonValueKind.String) return false;
        result = new SessionTitleResult(titleValue.GetString());
        return true;
    }
}
