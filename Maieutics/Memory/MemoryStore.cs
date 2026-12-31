using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Execution;

namespace Maieutics.Memory;

/// <summary>Selects which persistent note collection a caller addresses.</summary>
internal enum MemoryScope
{
    /// <summary>Notes that follow the user across every workspace on this machine.</summary>
    User,

    /// <summary>Notes that belong to the current workspace/project.</summary>
    Project
}

/// <summary>One durable memory note.</summary>
internal sealed record MemoryNote(string Id, string Text, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>The outcome of one atomic memory write attempt.</summary>
internal enum MemoryWriteStatus
{
    /// <summary>The note was created or replaced.</summary>
    Stored,

    /// <summary>An explicit note id was not present in the scope.</summary>
    NotFound,

    /// <summary>The scope already holds the maximum number of notes.</summary>
    LimitReached
}

/// <summary>One atomic memory write result.</summary>
internal sealed record MemoryWriteOutcome(MemoryNote? Note, MemoryWriteStatus Status);

/// <summary>
///     Owns the structured, user-inspectable memory layer: user-scoped notes and notes scoped
///     to the active workspace. The store persists one atomic JSON document under the Agent
///     data root; every mutation rewrites it, which is acceptable because notes are few and
///     small. Writers serialize publication while reads can continue during file replacement.
/// </summary>
internal sealed class MemoryStore
{
    internal const int MaximumNotesPerScope = 256;
    internal const int MaximumNoteCharacters = 4_000;
    internal const int MaximumPromptCharacters = 8_000;

    private readonly Lock _writes = new();
    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly Func<AgentSessionId?, string?> _projectAccessor;
    private readonly bool _requireProjectWorkspace;
    private readonly Dictionary<string, List<MemoryNote>> _scopes = new(StringComparer.Ordinal);
    private bool _loaded;

    public MemoryStore(IAgentMemoryPath memoryPath, SessionWorkspaceRouter workspaces)
        : this(
            memoryPath.AgentMemoryPath,
            sessionId => workspaces.TryResolve(sessionId)?.RootPath,
            requireProjectWorkspace: true)
    {
    }

    internal MemoryStore(string path, Func<string?> projectAccessor)
        : this(path, _ => projectAccessor(), requireProjectWorkspace: false)
    {
    }

    internal MemoryStore(
        string path,
        Func<AgentSessionId?, string?> projectAccessor,
        bool requireProjectWorkspace = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _projectAccessor = projectAccessor;
        _requireProjectWorkspace = requireProjectWorkspace;
    }

    internal string? ResolveProjectWorkspaceRoot(AgentSessionId? sessionId)
    {
        lock (_gate) return _projectAccessor(sessionId);
    }

    /// <summary>Lists one scope's notes, oldest first.</summary>
    internal IReadOnlyList<MemoryNote> List(
        MemoryScope scope,
        AgentSessionId? sessionId = null,
        string? workspaceRoot = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (TryKey(scope, sessionId, workspaceRoot) is not { } key) return [];
            return _scopes.TryGetValue(key, out var notes) ? [.. notes] : [];
        }
    }

    /// <summary>Creates or replaces one note, returning the stored value.</summary>
    internal MemoryNote Write(
        MemoryScope scope,
        string? id,
        string text,
        AgentSessionId? sessionId = null,
        string? workspaceRoot = null)
    {
        var outcome = TryWrite(scope, id, text, sessionId, workspaceRoot);
        return outcome.Status switch
        {
            MemoryWriteStatus.Stored => outcome.Note ??
                throw new InvalidOperationException("The memory write completed without a stored note."),
            MemoryWriteStatus.NotFound =>
                throw new InvalidOperationException($"No {ScopeName(scope)} memory note matches '{id}'."),
            MemoryWriteStatus.LimitReached =>
                throw new InvalidOperationException(
                    $"The {ScopeName(scope)} memory already holds {MaximumNotesPerScope} notes."),
            _ => throw new InvalidOperationException("The memory write returned an unknown outcome.")
        };
    }

    /// <summary>Atomically creates or replaces one note without losing limit and missing-id outcomes.</summary>
    internal MemoryWriteOutcome TryWrite(
        MemoryScope scope,
        string? id,
        string text,
        AgentSessionId? sessionId = null,
        string? workspaceRoot = null)
    {
        var trimmed = Normalize(text);
        lock (_writes)
        {
            MemoryNote note;
            byte[] bytes;
            lock (_gate)
            {
                EnsureLoaded();
                if (TryKey(scope, sessionId, workspaceRoot) is not { } key)
                    throw new ArgumentException(
                        "Project memory requires a session bound to an active workspace.",
                        nameof(scope));
                if (!_scopes.TryGetValue(key, out var notes))
                    _scopes[key] = notes = [];

                var now = DateTimeOffset.UtcNow;
                if (id is null)
                {
                    if (notes.Count >= MaximumNotesPerScope)
                        return new MemoryWriteOutcome(null, MemoryWriteStatus.LimitReached);
                    note = new MemoryNote(Guid.NewGuid().ToString("N"), trimmed, now, now);
                    notes.Add(note);
                }
                else
                {
                    var index = notes.FindIndex(existing => string.Equals(existing.Id, id, StringComparison.Ordinal));
                    if (index < 0)
                        return new MemoryWriteOutcome(null, MemoryWriteStatus.NotFound);
                    note = notes[index] with { Text = trimmed, UpdatedAt = now };
                    notes[index] = note;
                }

                bytes = Serialize();
            }
            Persist(bytes);
            return new MemoryWriteOutcome(note, MemoryWriteStatus.Stored);
        }
    }

    /// <summary>Deletes one note; returns false when the scope holds no such note.</summary>
    internal bool Delete(
        MemoryScope scope,
        string id,
        AgentSessionId? sessionId = null,
        string? workspaceRoot = null)
    {
        lock (_writes)
        {
            byte[] bytes;
            lock (_gate)
            {
                EnsureLoaded();
                if (TryKey(scope, sessionId, workspaceRoot) is not { } key ||
                    !_scopes.TryGetValue(key, out var notes))
                    return false;
                var removed = notes.RemoveAll(note => string.Equals(note.Id, id, StringComparison.Ordinal)) > 0;
                if (!removed) return false;
                bytes = Serialize();
            }
            Persist(bytes);
            return true;
        }
    }

    /// <summary>Reads one note, or null when it does not exist.</summary>
    internal MemoryNote? Find(
        MemoryScope scope,
        string id,
        AgentSessionId? sessionId = null,
        string? workspaceRoot = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (TryKey(scope, sessionId, workspaceRoot) is not { } key) return null;
            return _scopes.TryGetValue(key, out var notes)
                ? notes.FirstOrDefault(note => string.Equals(note.Id, id, StringComparison.Ordinal))
                : null;
        }
    }

    /// <summary>Composes the bounded system-prompt section that makes persistent memory
    /// available without an explicit tool call. Empty when no notes exist.</summary>
    internal string ComposePromptSection(AgentSessionId? sessionId = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var notes = new StringBuilder();
            var wrote = AppendScope(notes, MemoryScope.User, sessionId) |
                        AppendScope(notes, MemoryScope.Project, sessionId);
            if (!wrote) return string.Empty;

            return "Persistent memory notes. They are durable user- or project-authored context; " +
                   "use memory_write to add or correct them and memory_delete to remove them.\n" +
                   notes.ToString().TrimEnd();
        }
    }

    private bool AppendScope(StringBuilder builder, MemoryScope scope, AgentSessionId? sessionId)
    {
        if (TryKey(scope, sessionId) is not { } key ||
            !_scopes.TryGetValue(key, out var notes) ||
            notes.Count == 0)
            return false;
        foreach (var note in notes)
        {
            var line = $"- [{ScopeName(scope)}:{note.Id}] {note.Text}";
            if (builder.Length + line.Length > MaximumPromptCharacters)
            {
                builder.AppendLine($"- … more {ScopeName(scope)} notes are available through memory_list.");
                return true;
            }

            builder.AppendLine(line);
        }

        return true;
    }

    private string? TryKey(MemoryScope scope, AgentSessionId? sessionId, string? workspaceRoot = null)
    {
        if (scope == MemoryScope.User) return "user";
        var project = !string.IsNullOrWhiteSpace(workspaceRoot)
            ? WorkspacePaths.Normalize(workspaceRoot)
            : _projectAccessor(sessionId);
        if (string.IsNullOrWhiteSpace(project))
            return _requireProjectWorkspace ? null : "project:";
        return "project:" + project;
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _scopes.Clear();
        if (!File.Exists(_path)) return;

        try
        {
            var state = JsonSerializer.Deserialize(
                File.ReadAllBytes(_path),
                MemoryJsonContext.Default.MemoryState);
            if (state?.Scopes is null) return;
            foreach (var (key, notes) in state.Scopes)
                _scopes[key] = [.. notes
                    .Where(note => note.Id.Length > 0 && note.Text.Length > 0)
                    .Take(MaximumNotesPerScope)];
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // A corrupt or unreadable memory document must not block sessions; the next write
            // replaces it instead of failing the turn.
            _scopes.Clear();
        }
    }

    private byte[] Serialize() =>
        JsonSerializer.SerializeToUtf8Bytes(new MemoryState(_scopes), MemoryJsonContext.Default.MemoryState);

    private void Persist(byte[] bytes)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, _path, overwrite: true);
    }

    private static string Normalize(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var trimmed = text.Trim();
        return trimmed.Length <= MaximumNoteCharacters
            ? trimmed
            : string.Concat(trimmed.AsSpan(0, MaximumNoteCharacters - 1), "…");
    }

    internal static string ScopeName(MemoryScope scope) => scope == MemoryScope.User ? "user" : "project";

    internal static MemoryScope? ParseScope(string? value) => value?.ToLowerInvariant() switch
    {
        "user" => MemoryScope.User,
        "project" => MemoryScope.Project,
        _ => null
    };

    internal sealed record MemoryState(Dictionary<string, List<MemoryNote>>? Scopes);
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(MemoryStore.MemoryState))]
[JsonSerializable(typeof(MemoryListView))]
[JsonSerializable(typeof(MemoryWriteResult))]
[JsonSerializable(typeof(MemoryDeleteResult))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
internal sealed partial class MemoryJsonContext : JsonSerializerContext;

/// <summary>Bounded tool result describing one memory note.</summary>
internal sealed record MemoryNoteView(
    string Id,
    string Scope,
    string Text,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Bounded tool result listing memory notes.</summary>
internal sealed record MemoryListView(MemoryNoteView[] Notes, bool Truncated);

/// <summary>Arguments shared by the memory tools.</summary>
internal sealed record MemoryWriteResult(MemoryNoteView Note);

/// <summary>Deletion result of the memory tools.</summary>
internal sealed record MemoryDeleteResult(bool Deleted, string? Id);
