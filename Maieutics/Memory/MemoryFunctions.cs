using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Execution;
using Microsoft.Extensions.AI;

namespace Maieutics.Memory;

/// <summary>Provider-neutral tools over the persistent memory layer. Notes are product-owned
/// data, not workspace files, so these tools never traverse the workspace permission plane.</summary>
internal sealed class MemoryFunctions
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(MemoryJsonContext.Default.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

    private readonly MemoryStore _store;

    public MemoryFunctions(MemoryStore store)
    {
        _store = store;
        Functions =
        [
            CreateFunction(
                (Func<AIFunctionArguments, string?, CancellationToken, ValueTask<MemoryListView>>)ListAsync,
                "memory_list",
                "Lists durable memory notes. scope is 'user' (follows the user across workspaces) " +
                "or 'project' (belongs to the current workspace); omit it to list both."),
            CreateFunction(
                (Func<AIFunctionArguments, string, string, string?, CancellationToken, ValueTask<MemoryWriteResult>>)WriteAsync,
                "memory_write",
                "Creates a durable note, or replaces one when id is supplied. scope is 'user' or " +
                "'project'. Notes are injected into future turns; keep them short and factual."),
            CreateFunction(
                (Func<AIFunctionArguments, string, string, CancellationToken, ValueTask<MemoryDeleteResult>>)DeleteAsync,
                "memory_delete",
                "Deletes one durable note by scope and id.")
        ];
    }

    internal IReadOnlyList<AIFunction> Functions { get; }

    private static AIFunction CreateFunction(Delegate method, string name, string description)
    {
        return AIFunctionFactory.Create(
            method,
            BuiltInToolClassifications.Options(name, description, SerializerOptions));
    }

    private static AgentSessionId? ParseSession(AIFunctionArguments arguments) =>
        WorkspaceToolCalls.TryGetSessionId(arguments) is { } text &&
        AgentSessionId.TryParse(text, out var parsed)
            ? parsed
            : null;

    [Description("Lists durable memory notes.")]
    private ValueTask<MemoryListView> ListAsync(
        AIFunctionArguments arguments,
        [Description("'user', 'project', or omitted for both.")]
        string? scope = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionId = ParseSession(arguments);
        if (scope is null)
        {
            var all = _store.List(MemoryScope.User, sessionId)
                .Select(static note => ToView(MemoryScope.User, note))
                .Concat(_store.List(MemoryScope.Project, sessionId)
                    .Select(static note => ToView(MemoryScope.Project, note)))
                .ToArray();
            return ValueTask.FromResult(new MemoryListView(all, Truncated: false));
        }

        var parsed = MemoryStore.ParseScope(scope) ??
                     throw new AgentToolException("memory_scope_invalid", "scope must be 'user' or 'project'.");
        var notes = _store.List(parsed, sessionId).Select(note => ToView(parsed, note)).ToArray();
        return ValueTask.FromResult(new MemoryListView(notes, Truncated: false));
    }

    [Description("Creates or replaces one durable memory note.")]
    private ValueTask<MemoryWriteResult> WriteAsync(
        AIFunctionArguments arguments,
        [Description("'user' or 'project'.")]
        string scope,
        [Description("The note text; bounded to a few thousand characters.")]
        string text,
        [Description("An existing note id to replace; omit to create a new note.")]
        string? id = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionId = ParseSession(arguments);
        var parsed = MemoryStore.ParseScope(scope) ??
                     throw new AgentToolException("memory_scope_invalid", "scope must be 'user' or 'project'.");
        try
        {
            return ValueTask.FromResult(new MemoryWriteResult(ToView(parsed, _store.Write(parsed, id, text, sessionId))));
        }
        catch (ArgumentException exception)
        {
            throw new AgentToolException("memory_invalid_note", exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            throw new AgentToolException("memory_write_failed", exception.Message);
        }
    }

    [Description("Deletes one durable memory note.")]
    private ValueTask<MemoryDeleteResult> DeleteAsync(
        AIFunctionArguments arguments,
        [Description("'user' or 'project'.")]
        string scope,
        [Description("The note id to delete.")]
        string id,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sessionId = ParseSession(arguments);
        var parsed = MemoryStore.ParseScope(scope) ??
                     throw new AgentToolException("memory_scope_invalid", "scope must be 'user' or 'project'.");
        var deleted = _store.Delete(parsed, id, sessionId);
        return ValueTask.FromResult(new MemoryDeleteResult(deleted, deleted ? id : null));
    }

    internal static MemoryNoteView ToView(MemoryScope scope, MemoryNote note)
    {
        return new MemoryNoteView(
            note.Id,
            MemoryStore.ScopeName(scope),
            note.Text,
            note.CreatedAt,
            note.UpdatedAt);
    }
}

/// <summary>Exposes memory notes as a read-only <c>memory://</c> resource plane.</summary>
internal sealed class MemoryResourceProvider(MemoryStore store) : IResourceCatalogProvider
{
    internal const string Scheme = "memory";
    private static readonly UTF8Encoding Utf8 = new(false);

    public string Id => Scheme;

    public ResourceProviderClass Class => ResourceProviderClass.BuiltIn;

    public IReadOnlyList<ResourceClaim> Claims { get; } = [new ResourceClaim(Scheme)];

    public ValueTask<ResourceReadResult> ReadAsync(
        string uri,
        ResourceReadRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (scope, id) = Parse(uri);
        var note = store.Find(scope, id, request.SessionId) ??
                   throw new ResourceException("memory_not_found", $"No {MemoryStore.ScopeName(scope)} memory note matches '{id}'.");
        var bytes = Utf8.GetBytes(note.Text);
        if (bytes.LongLength > request.MaxBytes)
            throw new ResourceException("resource_too_large",
                $"The memory note is {bytes.LongLength} bytes, above the {request.MaxBytes} byte read limit.");
        return ValueTask.FromResult(new ResourceReadResult(
            new MemoryStream(bytes, writable: false),
            "text/plain; charset=utf-8"));
    }

    public ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(
        CancellationToken cancellationToken) => ListAsync(cancellationToken, sessionId: null);

    public ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(
        CancellationToken cancellationToken,
        AgentSessionId? sessionId)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = new List<ResourceCatalogEntry>();
        foreach (var scope in new[] { MemoryScope.User, MemoryScope.Project })
            foreach (var note in store.List(scope, sessionId))
            {
                var name = note.Text.Split('\n', 2)[0];
                entries.Add(new ResourceCatalogEntry(
                    Id,
                    $"{Scheme}://{MemoryStore.ScopeName(scope)}/{note.Id}",
                    name.Length <= 120 ? name : name[..119] + "…",
                    $"Durable {MemoryStore.ScopeName(scope)} memory note.",
                    "text/plain",
                    "memory",
                    null));
            }

        return ValueTask.FromResult(entries.ToImmutableArray());
    }

    private static (MemoryScope Scope, string Id) Parse(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ||
            !string.Equals(parsed.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
            throw new ResourceException("memory_invalid_uri", "Memory resources use memory://user/<id> or memory://project/<id>.");

        var scope = MemoryStore.ParseScope(parsed.Host) ??
                    throw new ResourceException("memory_invalid_uri", "The memory scope must be user or project.");
        var id = parsed.AbsolutePath.Trim('/');
        if (id.Length != 32 || !id.All(static character => char.IsAsciiHexDigitLower(character)))
            throw new ResourceException("memory_invalid_uri", "A memory note id is 32 lowercase hexadecimal characters.");
        return (scope, id);
    }
}
