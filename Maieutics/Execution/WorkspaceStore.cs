using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Execution;

/// <summary>Self-describing metadata stored in <c>workspace.json</c>.</summary>
internal sealed record WorkspaceMetadata(
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc);

/// <summary>Bookmark list of manually located workspace roots outside the default managed prefix.</summary>
internal sealed record WorkspaceLocationsDocument(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("externalRoots")] string[] ExternalRoots);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkspaceMetadata))]
[JsonSerializable(typeof(WorkspaceLocationsDocument))]
internal sealed partial class WorkspaceRegistryJsonContext : JsonSerializerContext;

/// <summary>
///     Handles disk persistence and side-effect-free discovery of workspace metadata,
///     external workspace bookmarks, and read-only link snapshots.
/// </summary>
internal sealed class WorkspaceStore(WorkspaceLayout layout)
{
    private const int CurrentLocationsVersion = 1;

    internal IReadOnlyList<string> DiscoverManagedRoots()
    {
        if (!Directory.Exists(layout.ManagedRoot) || WorkspacePaths.IsReparsePoint(layout.ManagedRoot))
            return [];

        var roots = new List<string>();
        foreach (var entry in new DirectoryInfo(layout.ManagedRoot).EnumerateDirectories(
                     "*",
                     new EnumerationOptions
                     {
                         IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint
                     }))
        {
            if (entry.Name.StartsWith('.')) continue;
            var full = WorkspacePaths.Normalize(entry.FullName);
            if (WorkspaceLayout.LooksLikeWorkspaceHome(full))
                roots.Add(full);
        }

        return roots;
    }

    internal IReadOnlyList<string> LoadExternalLocations()
    {
        if (!File.Exists(layout.LocationsPath)) return [];
        try
        {
            var document = JsonSerializer.Deserialize(
                File.ReadAllBytes(layout.LocationsPath),
                WorkspaceRegistryJsonContext.Default.WorkspaceLocationsDocument);
            if (document?.ExternalRoots is null) return [];

            var roots = new List<string>(document.ExternalRoots.Length);
            foreach (var raw in document.ExternalRoots)
            {
                if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw)) continue;
                var normalized = WorkspacePaths.Normalize(raw);
                if (WorkspacePaths.PathComparer.Equals(normalized, layout.ManagedRoot) ||
                    layout.IsManagedPath(normalized))
                    continue;
                roots.Add(normalized);
            }

            return roots;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal void SaveExternalLocations(IEnumerable<string> externalRoots)
    {
        Directory.CreateDirectory(layout.ManagedRoot);
        var document = new WorkspaceLocationsDocument(
            CurrentLocationsVersion,
            [.. externalRoots.OrderBy(static root => root, WorkspacePaths.PathComparer)]);
        var json = JsonSerializer.SerializeToUtf8Bytes(
            document,
            WorkspaceRegistryJsonContext.Default.WorkspaceLocationsDocument);
        AtomicWrite(layout.LocationsPath, json);
    }

    internal WorkspaceMetadata ReadMetadataOrDefault(string workspaceRoot) =>
        ReadMetadataFromFileOrDefault(layout.GetMetadataPath(workspaceRoot), workspaceRoot);

    internal static WorkspaceMetadata ReadMetadataFromFileOrDefault(string path, string workspaceRoot)
    {
        if (File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize(
                        File.ReadAllBytes(path),
                        WorkspaceRegistryJsonContext.Default.WorkspaceMetadata) is { } parsed)
                    return parsed;
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }

        var leaf = Path.GetFileName(workspaceRoot);
        var created = Directory.Exists(workspaceRoot)
            ? new DateTimeOffset(Directory.GetCreationTimeUtc(workspaceRoot), TimeSpan.Zero)
            : DateTimeOffset.UtcNow;
        return new WorkspaceMetadata(string.IsNullOrWhiteSpace(leaf) ? "Workspace" : leaf, created);
    }

    internal void WriteMetadata(string workspaceRoot, WorkspaceMetadata metadata) =>
        WriteMetadataToFile(layout.GetMetadataPath(workspaceRoot), metadata);

    internal static void WriteMetadataToFile(string path, WorkspaceMetadata metadata)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
            if (WorkspacePaths.IsReparsePoint(directory))
                throw new ArgumentException(
                    $"The workspace metadata directory '{directory}' cannot be a symbolic link.");
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(
            metadata,
            WorkspaceRegistryJsonContext.Default.WorkspaceMetadata);
        AtomicWrite(path, json);
    }

    internal WorkspaceLinks ReadLinksReadOnly(string workspaceRoot)
    {
        var records = WorkspaceLinkRegistry.ReadEntriesReadOnly(layout.GetLinkRegistryPath(workspaceRoot));
        if (records.Count == 0)
            return WorkspaceLinks.FromRecords([]);

        var health = new Dictionary<string, WorkspaceLinkHealth>(records.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            health[record.Name] = Directory.Exists(record.Target)
                ? WorkspaceLinkHealth.Verified
                : new WorkspaceLinkHealth(WorkspaceLinkState.TargetMissing);
        }

        return WorkspaceLinks.FromRecords(records, health);
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path) ?? ".";
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}
