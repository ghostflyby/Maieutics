using System.Text.Json;

namespace Maieutics.Plugins.Contributions;

internal sealed record SandboxRoots(string Name, string[] ReadOnlyRoots, string[] CacheRoots);

internal sealed class SandboxProfileContributionKind : ContributionKindContract
{
    internal static readonly SandboxProfileContributionKind Instance = new();
    public override string KindName => "SandboxProfile";
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => null;
    public override bool HasComputeForm => false;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(16, null, false, false, null, false);

    internal static SandboxRoots Parse(JsonElement entry)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in entry.EnumerateObject())
            if (!seen.Add(field.Name) || field.Name is not ("name" or "readOnlyRoots" or "cacheRoots"))
                throw new JsonException("SandboxProfile contains an unknown or repeated field.");
        if (!entry.TryGetProperty("name", out var label) || label.ValueKind != JsonValueKind.String ||
            label.GetString() is not { Length: > 0 and <= 64 } name ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')))
            throw new JsonException("SandboxProfile requires a short toolchain name.");
        var read = Roots("readOnlyRoots");
        var cache = Roots("cacheRoots");
        if (read.Length + cache.Length == 0)
            throw new JsonException("SandboxProfile requires at least one root.");
        return new SandboxRoots(name, read, cache);

        string[] Roots(string key)
        {
            if (!entry.TryGetProperty(key, out var array)) return [];
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 16)
                throw new JsonException("SandboxProfile accepts up to 16 roots per access mode.");
            var roots = new List<string>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String ||
                    item.GetString() is not { Length: > 0 and <= 2048 } path || path.Any(char.IsControl) ||
                    !Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
                    path.StartsWith(@"\\", StringComparison.Ordinal) ||
                    Path.GetFullPath(path) != path || Path.GetPathRoot(path) == path ||
                    !Directory.Exists(path) || new DirectoryInfo(path).LinkTarget is not null)
                    throw new JsonException("SandboxProfile requires existing, normalized absolute local directories below the volume root.");
                roots.Add(Path.TrimEndingDirectorySeparator(path));
            }
            return roots.Distinct(StringComparer.Ordinal).ToArray();
        }
    }
}
