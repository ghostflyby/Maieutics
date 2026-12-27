using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Execution;

/// <summary>One open managed project link. <paramref name="Target"/> is the
/// canonical final target path; the link name is bound to it for the lifetime of the
/// registry. <paramref name="Identity"/> is the rename-surviving file fingerprint captured
/// at open; null on capture failure or a pre-amendment registry, which keeps path-only
/// semantics.</summary>
internal sealed record WorkspaceLinkRecord(
    string Name,
    string Target,
    string? Alias,
    DateTimeOffset OpenedUtc,
    WorkspaceFileIdentity? Identity = null);

/// <summary>A closed link. The name is never reused for a different target, so persisted
/// <c>workspace://local/projects/&lt;name&gt;/...</c> URIs keep pointing at the same project
/// or fail loudly — they never silently read a different project. When both sides carry a
/// fingerprint, "same target" means the same file-system object, wherever it now lives.</summary>
internal sealed record WorkspaceRetiredLink(string Name, string Target, WorkspaceFileIdentity? Identity = null);

internal sealed record WorkspaceLinkRegistryState(
    int Version,
    List<WorkspaceLinkRecord>? Links,
    List<WorkspaceRetiredLink>? Retired);

/// <summary>The authoritative record of managed workspace links. Physical links
/// are derived state repaired against this registry at startup; resolution validates every
/// managed traversal against it.</summary>
internal sealed class WorkspaceLinkRegistry
{
    internal const int FormatVersion = 1;
    private const int HashCharacters = 6;
    private const int MaximumNameCharacters = 200;

    private static readonly HashSet<string> WindowsReservedNames = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly List<WorkspaceLinkRecord> _links;
    private readonly List<WorkspaceRetiredLink> _retired;

    private WorkspaceLinkRegistry(
        string path,
        List<WorkspaceLinkRecord> links,
        List<WorkspaceRetiredLink> retired)
    {
        _path = path;
        _links = links;
        _retired = retired;
    }

    /// <summary>Loads the registry from the workspace home's <c>.maieutics/registry.json</c>
    /// or starts a fresh one.</summary>
    internal static WorkspaceLinkRegistry Load(string homePath) =>
        LoadFromFile(Path.Combine(homePath, WorkspaceHome.StateDirectoryName, "registry.json"));

    /// <summary>Loads the registry from an explicit file path or starts a fresh one. Invalid
    /// or malformed link entries are dropped on load rather than trusted.</summary>
    internal static WorkspaceLinkRegistry LoadFromFile(string path)
    {
        if (!File.Exists(path)) return new WorkspaceLinkRegistry(path, [], []);

        WorkspaceLinkRegistryState? state;
        try
        {
            state = JsonSerializer.Deserialize(
                File.ReadAllText(path),
                WorkspaceLinkJsonContext.Default.WorkspaceLinkRegistryState);
        }
        catch (JsonException)
        {
            // Corrupt but readable: keep the bytes for diagnosis and start empty. Retired names
            // are intentionally NOT recovered from a damaged file, so an operator can inspect it
            // before the registry is rebuilt.
            TryMoveAside(path);
            return new WorkspaceLinkRegistry(path, [], []);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A transient read failure (a locked or unreadable file) must not take the process
            // down during composition; the link plane simply starts empty for this boot.
            return new WorkspaceLinkRegistry(path, [], []);
        }

        var links = (state?.Links ?? [])
            .Where(static record => IsValidRecord(record.Name, record.Target))
            .ToList();
        var retired = (state?.Retired ?? [])
            .Where(static record => IsValidRecord(record.Name, record.Target))
            .ToList();
        return new WorkspaceLinkRegistry(path, links, retired);
    }

    /// <summary>Reads valid link records from <paramref name="path" /> without modifying or
    /// moving files on disk.</summary>
    internal static IReadOnlyList<WorkspaceLinkRecord> ReadEntriesReadOnly(string path)
    {
        if (!File.Exists(path)) return [];

        try
        {
            var state = JsonSerializer.Deserialize(
                File.ReadAllText(path),
                WorkspaceLinkJsonContext.Default.WorkspaceLinkRegistryState);
            if (state?.Links is null) return [];
            return state.Links
                .Where(static record => IsValidRecord(record.Name, record.Target))
                .ToArray();
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static bool IsValidLinkName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.Length > MaximumNameCharacters) return false;
        if (name != name.Trim()) return false;
        if (name is "." or "..") return false;
        if (name.EndsWith('.') || name.EndsWith(' ')) return false;
        foreach (var character in name)
        {
            if (char.IsControl(character) || IsWindowsReservedCharacter(character))
                return false;
        }

        var stem = name.Split('.')[0];
        return !WindowsReservedNames.Contains(stem);
    }

    private static bool IsValidRecord(string? name, string? target)
    {
        if (!IsValidLinkName(name) || string.IsNullOrWhiteSpace(target)) return false;
        try
        {
            if (!Path.IsPathFullyQualified(target)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
            var root = Path.GetPathRoot(full);
            return root is null || !PathsEqual(full, Path.TrimEndingDirectorySeparator(root));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static void TryMoveAside(string path)
    {
        try
        {
            File.Move(path, $"{path}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: an unmovable corrupt file still leaves the registry usable.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal IReadOnlyList<WorkspaceLinkRecord> Entries()
    {
        lock (_gate)
        {
            return [.. _links];
        }
    }

    internal WorkspaceLinkRecord? FindByTarget(string canonicalTarget)
    {
        lock (_gate)
        {
            return _links.FirstOrDefault(link => PathsEqual(link.Target, canonicalTarget));
        }
    }

    /// <summary>The open link bound to this file-system object, wherever it currently
    /// lives; null when no open record carries a matching fingerprint.</summary>
    internal WorkspaceLinkRecord? FindByFingerprint(WorkspaceFileIdentity identity)
    {
        lock (_gate)
        {
            return _links.FirstOrDefault(link => link.Identity?.Matches(identity) == true);
        }
    }

    internal WorkspaceLinkRecord? FindByName(string name)
    {
        lock (_gate)
        {
            return _links.FirstOrDefault(link =>
                string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Re-points an open record to the current location of the same object,
    /// keeping the name, alias, opening time, and fingerprint (ADR 0027 amendment). The
    /// fingerprint is what makes this a move and not a re-binding.</summary>
    internal WorkspaceLinkRecord UpdateTarget(string name, string target)
    {
        lock (_gate)
        {
            var index = _links.FindIndex(link =>
                string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new ArgumentException($"No open workspace link is named '{name}'.");

            _links[index] = _links[index] with { Target = target };
            Persist();
            return _links[index];
        }
    }

    /// <summary>Chooses the link name for a new target: an explicit alias, else the target
    /// basename; a name already bound to a different target gets a path-hash suffix. A name
    /// retired while bound to this same object is reused, keeping identities stable across
    /// close/reopen cycles — including a close, a rename, and a reopen at the new path —
    /// where "same object" is the fingerprint when both sides carry one, and the path alone
    /// for legacy fingerprint-less tombstones.</summary>
    internal string AllocateName(
        string canonicalTarget,
        string? alias,
        WorkspaceFileIdentity? identity = null)
    {
        lock (_gate)
        {
            var boundName = _retired.FirstOrDefault(retiredLink =>
                    RetiredNameMatches(retiredLink, canonicalTarget, identity) &&
                    !IsOccupied(retiredLink.Name, excludeTarget: canonicalTarget, identity))
                ?.Name;
            if (boundName is not null) return boundName;

            var baseName = SanitizeName(alias ?? Basename(canonicalTarget));
            if (baseName.Length == 0)
                throw new ArgumentException(
                    "The workspace link name derived from the target path is empty or " +
                    "reserved; open the project with an explicit alias.");

            if (!IsOccupied(baseName, excludeTarget: null, identity)) return baseName;

            for (var length = HashCharacters; length <= HashCharacters * 3; length++)
            {
                var candidate = $"{baseName}-{TargetHash(canonicalTarget, length)}";
                if (!IsOccupied(candidate, excludeTarget: null, identity)) return candidate;
            }

            throw new InvalidOperationException(
                "The workspace link name space for this target is exhausted; " +
                "open the project with an explicit alias.");
        }
    }

    private static bool RetiredNameMatches(
        WorkspaceRetiredLink retiredLink,
        string canonicalTarget,
        WorkspaceFileIdentity? identity)
    {
        if (identity is not null && retiredLink.Identity is not null)
            return identity.Matches(retiredLink.Identity);

        return PathsEqual(retiredLink.Target, canonicalTarget);
    }

    internal void CommitNew(WorkspaceLinkRecord record)
    {
        lock (_gate)
        {
            _links.Add(record);
            Persist();
        }
    }

    internal WorkspaceLinkRecord Remove(string name)
    {
        lock (_gate)
        {
            var index = _links.FindIndex(link =>
                string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new ArgumentException($"No open workspace link is named '{name}'.");

            var record = _links[index];
            _links.RemoveAt(index);
            _retired.Add(new WorkspaceRetiredLink(record.Name, record.Target, record.Identity));
            Persist();
            return record;
        }
    }

    /// <summary>Undoes a just-committed open whose physical link could not be created.
    /// The name never entered circulation — no tombstone is recorded, so the next open is
    /// free to allocate it as if this attempt never happened. Best effort: if the persist
    /// itself fails, the committed entry survives without a link and the next startup's
    /// remount repairs it.</summary>
    internal void Rollback(string name)
    {
        lock (_gate)
        {
            var index = _links.FindIndex(link =>
                string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;

            _links.RemoveAt(index);
            try
            {
                Persist();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Windows-invalid characters become underscores, trailing dots and spaces are
    /// stripped, and reserved device names are rejected — with the character set fixed here
    /// (ADR 0027 §5) rather than the host's <c>Path.GetInvalidFileNameChars</c>, so the same
    /// target sanitizes to the same name on every platform. The result must stay unique
    /// case-insensitively, which <see cref="IsOccupied"/> enforces at allocation.</summary>
    internal static string SanitizeName(string candidate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate);
        var builder = new StringBuilder(candidate.Length);
        foreach (var character in candidate.Trim())
            builder.Append(IsWindowsReservedCharacter(character) || char.IsControl(character)
                ? '_'
                : character);

        var name = builder.ToString().TrimEnd('.', ' ');
        if (name.Length is 0 or > MaximumNameCharacters ||
            WindowsReservedNames.Contains(name))
            return string.Empty;

        return name;
    }

    private static bool IsWindowsReservedCharacter(char character)
    {
        return character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';
    }

    private static string Basename(string canonicalTarget)
    {
        var name = Path.GetFileName(canonicalTarget.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar));
        return name;
    }

    private static string TargetHash(string canonicalTarget, int characters)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalTarget)));
        return hex[..characters].ToLowerInvariant();
    }

    private bool IsOccupied(
        string name,
        string? excludeTarget,
        WorkspaceFileIdentity? excludeIdentity = null)
    {
        return _links.Any(link =>
                   string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase) &&
                   (excludeTarget is null || !PathsEqual(link.Target, excludeTarget))) ||
               _retired.Any(link =>
                   string.Equals(link.Name, name, StringComparison.OrdinalIgnoreCase) &&
                   (excludeTarget is null || !PathsEqual(link.Target, excludeTarget)) &&
                   !IsOwnFormerBinding(link, excludeIdentity));
    }

    /// <summary>Whether this tombstone is the same object reclaiming its old name at a new
    /// path: an identity match means the name is not occupied, it is waiting.</summary>
    private static bool IsOwnFormerBinding(WorkspaceRetiredLink link, WorkspaceFileIdentity? identity)
    {
        return identity is not null && link.Identity is not null && identity.Matches(link.Identity);
    }

    private void Persist()
    {
        var directory = Path.GetDirectoryName(_path);
        if (directory is null)
            throw new InvalidOperationException(
                "The workspace link registry path has no directory component.");

        Directory.CreateDirectory(directory);
        // A per-write unique temporary keeps two hosts sharing one DataRoot from interleaving
        // into the same scratch file, and the flush before the rename keeps a crash from
        // publishing a truncated registry (which would drop the retired-name tombstones and
        // let a retired name be reallocated to a different target).
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            {
                JsonSerializer.Serialize(
                    stream,
                    new WorkspaceLinkRegistryState(FormatVersion, _links, _retired),
                    WorkspaceLinkJsonContext.Default.WorkspaceLinkRegistryState);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        var leftPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        var rightPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        return string.Equals(
            leftPath,
            rightPath,
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(WorkspaceLinkRegistryState))]
internal sealed partial class WorkspaceLinkJsonContext : JsonSerializerContext;
