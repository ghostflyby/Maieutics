using System.Text.Json;

namespace Maieutics.Plugins.Contributions;

/// <summary>Declarative instruction-surface patterns. Patterns are additive to the core
/// AGENTS.md and <c>.agents/</c> protection and can never remove it.</summary>
internal sealed class InstructionSurfaceContributionKind : ContributionKindContract
{
    public const string ExtensionKind = "InstructionSurface";
    internal const int MaximumPatterns = 16;
    internal const int MaximumPatternCharacters = 256;

    public static readonly InstructionSurfaceContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => null;
    public override bool HasComputeForm => false;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumPatterns, null, false, false, null, false);

    internal static IReadOnlyList<string> ReadPatterns(PluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ReadPatterns(descriptor.Extensions);
    }

    internal static IReadOnlyList<string> ReadPatterns(IReadOnlyList<PluginExtensionEntry> extensions)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        return extensions
            .Where(static entry => entry.Kind == ExtensionKind)
            .Select(static entry => ParsePattern(entry.Data))
            .ToArray();
    }

    internal static string ParsePattern(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object) return Reject("must be an object");
        string? pattern = null;
        foreach (var property in entry.EnumerateObject())
        {
            if (pattern is not null || property.Name != "pattern" ||
                property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString() is not { } value)
                return Reject("requires exactly one string 'pattern' property");
            pattern = value;
        }

        if (pattern is null) return Reject("requires a 'pattern' property");
        var normalized = pattern.Replace('\\', '/').Trim();
        if (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        if (normalized.Length is 0 or > MaximumPatternCharacters ||
            normalized.Any(char.IsControl) ||
            normalized.StartsWith('/') ||
            normalized.StartsWith("//", StringComparison.Ordinal) ||
            (normalized.Length >= 2 && normalized[1] == ':'))
            return Reject("must be a workspace-relative normalized glob");

        var segments = normalized.Split('/', StringSplitOptions.None);
        if (segments.Any(static segment => segment.Length == 0 || segment is "." or ".."))
            return Reject("must not contain empty, '.' or '..' segments");
        if (!segments.Any(static segment =>
                segment is not ("*" or "**") &&
                !segment.Contains('*') && !segment.Contains('?')))
            return Reject("must name a specific file or directory segment");

        return normalized;
    }

    private static string Reject(string reason)
    {
        throw new JsonException($"Invalid InstructionSurface pattern: {reason}.");
    }
}
