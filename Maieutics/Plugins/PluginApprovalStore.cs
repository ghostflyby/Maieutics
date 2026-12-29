using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Maieutics.Plugins;

/// <summary>One persisted user approval (ADR 0037): the declaration fingerprint the user
/// accepted, plus the grant summary captured at approval time for display and diffing.</summary>
internal sealed record PluginApprovalRecord(
    string Fingerprint,
    string? Name,
    DateTimeOffset ApprovedAt,
    PluginPermissionGrants Grants,
    PluginDeclarationReviewItem[]? Declaration = null);

internal enum PluginApprovalLoadStatus
{
    Loaded,
    LegacyReset,
    ScrubWarning,
    Unavailable
}

/// <summary>
///     The persisted plugin approval registry (ADR 0037): <c>&lt;DataRoot&gt;/plugin-approvals.json</c>.
///     One record per canonical ES-module identity (<c>jsr:&lt;pkg&gt;@&lt;version&gt;</c>,
///     <c>npm:&lt;pkg&gt;@&lt;version&gt;</c>, or canonical <c>file://</c> URL for local plugins),
///     replaced wholesale by each approval. The file is versioned and
///     tolerates unknown fields; loading is fail-closed (a missing file is an empty store, an
///     unusable file approves nothing and reports its error); saves are atomic and a failed
///     save fails the approval action. The store is a consent gate at the same trust level as
///     the workspace permission profile, not a boundary against the local user.
/// </summary>
internal sealed class PluginApprovalStore
{
    internal const int CurrentVersion = 2;
    private const int LegacyBareIdVersion = 1;

    private readonly string? _path;
    private readonly Lock _gate = new();
    private Dictionary<string, PluginApprovalRecord> _approvals = new(PluginModuleIdentity.KeyComparer);
    private bool _writable;
    internal bool IsUsable => _writable;
    internal PluginApprovalLoadStatus LoadStatus { get; private set; } = PluginApprovalLoadStatus.Loaded;

    private PluginApprovalStore(string? path)
    {
        _path = path;
        _writable = path is not null;
    }

    /// <summary>An empty, persisted-nowhere store: the fail-closed stand-in before the first
    /// load and after an unusable file.</summary>
    internal static PluginApprovalStore Empty() => new(path: null);

    /// <summary>Loads the store from disk. A missing file yields an empty store; a file that
    /// exists but cannot be used (invalid JSON, unknown schema version) yields an empty store
    /// plus a visible error — nothing stays approved on a corrupt file, and a
    /// version-rejected file stays read-only so a later approval cannot destroy records
    /// this version cannot parse. The in-memory snapshot then persists for the process
    /// lifetime; the file is not watched. Legacy credential-bearing summaries are scrubbed
    /// on load. A failed scrub leaves the file intact and reports a warning with the store's
    /// redacted in-memory state still usable.</summary>
    public static PluginApprovalStore Load(string path, out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var store = new PluginApprovalStore(path);
        error = null;
        if (!File.Exists(path)) return store;

        try
        {
            var original = File.ReadAllText(path);
            var document = JsonNode.Parse(original);
            var file = document.Deserialize(PluginApprovalsJsonContext.Default.PluginApprovalsFile);
            if (file is null)
            {
                store._writable = false;
                store.LoadStatus = PluginApprovalLoadStatus.Unavailable;
                error = "The plugin approvals file is null.";
                return store;
            }

            if (file.Version == LegacyBareIdVersion)
            {
                // Legacy v1 files keyed approvals by bare plugin id. Fail closed without blindly
                // migrating bare ids to local paths or registry versions, while keeping the store
                // writable so the next approval rewrites a clean v2 file without orphaned v1 keys.
                store.LoadStatus = PluginApprovalLoadStatus.LegacyReset;
                error = "The plugin approvals file uses legacy version 1 (bare plugin ids); " +
                        "approvals were reset and plugins must be re-approved under ES-module identities (version 2).";
                return store;
            }

            if (file.Version != CurrentVersion)
            {
                store._writable = false;
                store.LoadStatus = PluginApprovalLoadStatus.Unavailable;
                error = $"The plugin approvals file version {file.Version} is not supported (expected {CurrentVersion}).";
                return store;
            }

            var loaded = new Dictionary<string, PluginApprovalRecord>(PluginModuleIdentity.KeyComparer);
            if (file.Approvals is not null)
            {
                foreach (var (key, recordFile) in file.Approvals)
                {
                    loaded[key] = new PluginApprovalRecord(
                        recordFile.Fingerprint,
                        recordFile.Name,
                        recordFile.ApprovedAt,
                        PluginDeclarationFingerprint.RedactAddressGrants(FromFileGrants(recordFile.Grants)),
                        recordFile.Declaration?.OfType<PluginDeclarationReviewItem>()
                            .Select(PluginDeclarationFingerprint.RedactReviewItem).ToArray());
                }
            }
            store._approvals = loaded;
            if (document is JsonObject root && RedactDocument(root))
            {
                error = store.TryRewriteRedacted(root, original);
                if (error is not null)
                    store.LoadStatus = PluginApprovalLoadStatus.ScrubWarning;
            }
            return store;
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException or
                NotSupportedException or InvalidOperationException)
        {
            store._writable = false;
            store.LoadStatus = PluginApprovalLoadStatus.Unavailable;
            error = $"The plugin approvals file '{path}' could not be read: {exception.Message}";
            return store;
        }
    }

    private static bool RedactDocument(JsonObject root)
    {
        if (root["approvals"] is not JsonObject approvals) return false;
        var changed = false;
        foreach (var approval in approvals.Select(static entry => entry.Value).OfType<JsonObject>())
        {
            if (approval["grants"] is JsonObject grants)
            {
                foreach (var kind in new[] { "net", "import" })
                {
                    if (grants[kind] is not JsonArray values) continue;
                    for (var index = 0; index < values.Count; index++)
                    {
                        if (RedactedAddress(values[index]) is not { } replacement) continue;
                        values[index] = replacement;
                        changed = true;
                    }
                }
            }
            if (approval["declaration"] is not JsonArray items) continue;
            foreach (var item in items.OfType<JsonObject>())
            {
                var kind = item["kind"] is JsonValue kindValue && kindValue.TryGetValue<string>(out var kindText)
                    ? kindText
                    : null;
                var name = item["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var nameText)
                    ? nameText
                    : null;
                if (!PluginDeclarationFingerprint.IsAddressReviewItem(kind, name) ||
                    RedactedAddress(item["value"]) is not { } replacement) continue;
                item["value"] = replacement;
                changed = true;
            }
        }
        return changed;
    }

    private static string? RedactedAddress(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var address)) return null;
        var safe = PluginDeclarationFingerprint.SafeAddress(address);
        return string.Equals(address, safe, StringComparison.Ordinal) ? null : safe;
    }

    private string? TryRewriteRedacted(JsonObject document, string original)
    {
        if (_path is null) return null;
        try
        {
            if ((File.GetAttributes(_path) & FileAttributes.ReadOnly) != 0)
                return $"The plugin approvals file '{_path}' is read-only; credential-bearing summaries could not be scrubbed.";
            PersistJson(document.ToJsonString(PluginApprovalsJsonContext.Default.Options), original);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return $"Credential-bearing summaries in the plugin approvals file '{_path}' could not be scrubbed ({exception.GetType().Name}).";
        }
    }

    public bool TryGet(string pluginId, out PluginApprovalRecord? record)
    {
        ArgumentNullException.ThrowIfNull(pluginId);
        lock (_gate)
        {
            if (_approvals.TryGetValue(pluginId, out var found))
            {
                record = found;
                return true;
            }

            record = null;
            return false;
        }
    }

    /// <summary>Replaces (or creates) one plugin's approval and persists it. A failed persist
    /// leaves both the file and the in-memory store unchanged — an approval that was not
    /// written never counts.</summary>
    /// <exception cref="InvalidOperationException">The loaded file was rejected (unreadable
    /// or an unknown version) and must not be overwritten.</exception>
    public void Set(string pluginId, PluginApprovalRecord record)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(record);
        lock (_gate)
        {
            if (!_writable)
                throw new InvalidOperationException(
                    "The plugin approvals file was rejected at load time (invalid or unsupported version); " +
                    "it is read-only until inspected or removed.");
            var next = new Dictionary<string, PluginApprovalRecord>(_approvals, PluginModuleIdentity.KeyComparer)
            {
                [pluginId] = record with
                {
                    Grants = PluginDeclarationFingerprint.RedactAddressGrants(record.Grants),
                    Declaration = record.Declaration?.Select(PluginDeclarationFingerprint.RedactReviewItem).ToArray()
                }
            };
            Persist(next);
            _approvals = next;
        }
    }

    /// <summary>Removes one plugin's approval (a revoke) and persists it.</summary>
    /// <exception cref="InvalidOperationException">The loaded file was rejected (unreadable
    /// or an unknown version) and must not be overwritten.</exception>
    public bool Remove(string pluginId)
    {
        ArgumentNullException.ThrowIfNull(pluginId);
        lock (_gate)
        {
            if (!_writable)
                throw new InvalidOperationException(
                    "The plugin approvals file was rejected at load time (invalid or unsupported version); " +
                    "it is read-only until inspected or removed.");
            if (!_approvals.ContainsKey(pluginId)) return false;
            var next = new Dictionary<string, PluginApprovalRecord>(_approvals, PluginModuleIdentity.KeyComparer);
            next.Remove(pluginId);
            Persist(next);
            _approvals = next;
            return true;
        }
    }

    public IReadOnlyDictionary<string, PluginApprovalRecord> Snapshot()
    {
        lock (_gate)
        {
            return new Dictionary<string, PluginApprovalRecord>(_approvals, PluginModuleIdentity.KeyComparer);
        }
    }

    private void Persist(Dictionary<string, PluginApprovalRecord> next)
    {
        var persisted = new Dictionary<string, PluginApprovalRecordFile>(StringComparer.Ordinal);
        foreach (var (key, value) in next)
        {
            persisted[key] = new PluginApprovalRecordFile(
                value.Fingerprint,
                value.Name,
                value.ApprovedAt,
                ToFileGrants(value.Grants),
                value.Declaration);
        }
        var file = new PluginApprovalsFile(CurrentVersion, persisted);
        PersistJson(JsonSerializer.Serialize(file, PluginApprovalsJsonContext.Default.PluginApprovalsFile));
    }

    private void PersistJson(string json, string? original = null)
    {
        if (_path is null)
            throw new InvalidOperationException("Cannot persist an unbacked empty plugin approval store.");
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, json);
            if (original is not null && !string.Equals(original, File.ReadAllText(_path), StringComparison.Ordinal))
                throw new IOException("The approval file changed during redaction.");
            File.Move(temporary, _path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>Grant summaries persist in the manifest wire shape (a kind appears only
    /// when it carries a grant), so the file reads like the plugin's own declaration.</summary>
    private static PluginManifestPermissionSet ToFileGrants(PluginPermissionGrants grants)
    {
        return new PluginManifestPermissionSet(
            GrantOrNone(grants.Env),
            GrantOrNone(grants.Net),
            GrantOrNone(grants.Read),
            GrantOrNone(grants.Write),
            GrantOrNone(grants.Run),
            GrantOrNone(grants.Ffi),
            GrantOrNone(grants.Sys),
            GrantOrNone(grants.Import));

        static PluginPermissionGrant? GrantOrNone(PluginPermissionGrant grant)
        {
            return grant.AllowAll || grant.Values.Count > 0 ? grant : null;
        }
    }

    private static PluginPermissionGrants FromFileGrants(PluginManifestPermissionSet? grants)
    {
        return new PluginPermissionGrants(
            grants?.Env ?? PluginPermissionGrant.None,
            grants?.Net ?? PluginPermissionGrant.None,
            grants?.Read ?? PluginPermissionGrant.None,
            grants?.Write ?? PluginPermissionGrant.None,
            grants?.Run ?? PluginPermissionGrant.None,
            grants?.Ffi ?? PluginPermissionGrant.None,
            grants?.Sys ?? PluginPermissionGrant.None,
            grants?.Import ?? PluginPermissionGrant.None);
    }
}

internal sealed record PluginApprovalsFile(
    int Version,
    Dictionary<string, PluginApprovalRecordFile>? Approvals);

internal sealed record PluginApprovalRecordFile(
    string Fingerprint,
    string? Name,
    DateTimeOffset ApprovedAt,
    PluginManifestPermissionSet? Grants,
    PluginDeclarationReviewItem[]? Declaration = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    WriteIndented = true)]
[JsonSerializable(typeof(PluginApprovalsFile))]
[JsonSerializable(typeof(PluginApprovalRecordFile))]
[JsonSerializable(typeof(PluginManifestPermissionSet))]
internal sealed partial class PluginApprovalsJsonContext : JsonSerializerContext;
