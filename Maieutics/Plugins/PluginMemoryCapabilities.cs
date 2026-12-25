using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Memory;

namespace Maieutics.Plugins;

/// <summary>Scoped persistent memory access for approved plugins, split into read and write capabilities.</summary>
internal sealed class PluginMemoryCapabilities
{
    private readonly MemoryStore? _store;

    public PluginMemoryCapabilities(MemoryStore store) => _store = store;

    internal PluginMemoryCapabilities()
    {
    }
    internal JsonElement Execute(
        string pluginId,
        bool write,
        JsonElement payload,
        string? restrictedWorkspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        PluginMemoryRequest? request;
        try
        {
            request = payload.Deserialize(
                PluginMemoryCapabilityJsonContext.Default.PluginMemoryRequest);
        }
        catch (JsonException)
        {
            throw new PluginCapabilityException(
                "memory_invalid_arguments", "The memory capability payload is not a valid request.");
        }

        if (request is null)
            throw new PluginCapabilityException(
                "memory_invalid_arguments", "The memory capability payload must be an object.");
        var scope = ParseScope(request.Scope);
        AgentSessionId? sessionId = null;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            if (!AgentSessionId.TryParse(request.SessionId, out var parsedSession))
                throw new PluginCapabilityException(
                    "memory_invalid_arguments",
                    "sessionId must be a canonical 32-character session identifier.");
            sessionId = parsedSession;
        }
        string? targetWorkspaceRoot = null;
        if (restrictedWorkspaceRoot is not null && scope == MemoryScope.Project)
        {
            if (sessionId is { } addressed)
            {
                var sessionRoot = RequireStore().ResolveProjectWorkspaceRoot(addressed);
                if (sessionRoot is null || !WorkspaceRegistry.PathsEqual(sessionRoot, restrictedWorkspaceRoot))
                    throw new PluginCapabilityException(
                        "memory_forbidden",
                        "A workspace-scoped plugin can only access project memory for its own workspace.");
            }

            targetWorkspaceRoot = restrictedWorkspaceRoot;
        }

        if (write)
        {
            return request.Method switch
            {
                "write" => Write(scope, sessionId, targetWorkspaceRoot, request),
                "delete" => Delete(scope, sessionId, targetWorkspaceRoot, request),
                _ => throw new PluginCapabilityException(
                    "memory_invalid_arguments",
                    "The memory.write method must be write or delete.")
            };
        }

        return request.Method switch
        {
            "list" => List(scope, sessionId, targetWorkspaceRoot),
            "find" => Find(scope, sessionId, targetWorkspaceRoot, request),
            _ => throw new PluginCapabilityException(
                "memory_invalid_arguments",
                "The memory.read method must be list or find.")
        };
    }

    private MemoryStore RequireStore() =>
        _store ?? throw new PluginCapabilityException(
            "memory_unavailable", "The kernel memory store is not available.");

    private static MemoryScope ParseScope(string? scope)
    {
        return MemoryStore.ParseScope(scope) ??
               throw new PluginCapabilityException(
                   "memory_invalid_arguments", "The memory scope must be user or project.");
    }

    private JsonElement List(MemoryScope scope, AgentSessionId? sessionId, string? workspaceRoot)
    {
        try
        {
            var notes = RequireStore().List(scope, sessionId, workspaceRoot)
                .Select(note => MemoryFunctions.ToView(scope, note))
                .ToArray();
            return Serialize(new PluginMemoryList(notes, false),
                PluginMemoryCapabilityJsonContext.Default.PluginMemoryList);
        }
        catch (PluginCapabilityException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new PluginCapabilityException("memory_unavailable", "The memory store could not be read.");
        }
    }

    private JsonElement Find(MemoryScope scope, AgentSessionId? sessionId, string? workspaceRoot, PluginMemoryRequest request)
    {
        var id = RequireId(request);
        try
        {
            var note = RequireStore().Find(scope, id, sessionId, workspaceRoot) ??
                       throw new PluginCapabilityException(
                           "memory_not_found", $"No {MemoryStore.ScopeName(scope)} memory note matches '{id}'.");
            return Serialize(MemoryFunctions.ToView(scope, note),
                PluginMemoryCapabilityJsonContext.Default.MemoryNoteView);
        }
        catch (PluginCapabilityException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new PluginCapabilityException("memory_unavailable", "The memory store could not be read.");
        }
    }

    private JsonElement Write(MemoryScope scope, AgentSessionId? sessionId, string? workspaceRoot, PluginMemoryRequest request)
    {
        var text = request.Input?.Text ?? request.Text;
        if (string.IsNullOrWhiteSpace(text))
            throw new PluginCapabilityException(
                "memory_invalid_arguments", "The memory note text must not be blank.");
        var id = request.Input?.Id ?? request.Id;
        if (id is not null && string.IsNullOrWhiteSpace(id))
            throw new PluginCapabilityException(
                "memory_invalid_arguments", "A supplied memory note id must not be blank.");
        var memory = RequireStore();
        try
        {
            var outcome = memory.TryWrite(scope, id, text, sessionId, workspaceRoot);
            if (outcome.Status == MemoryWriteStatus.NotFound)
                throw new PluginCapabilityException(
                    "memory_not_found", $"No {MemoryStore.ScopeName(scope)} memory note matches '{id}'.");
            if (outcome.Status == MemoryWriteStatus.LimitReached)
                throw new PluginCapabilityException(
                    "memory_limit_reached",
                    $"The {MemoryStore.ScopeName(scope)} memory already holds {MemoryStore.MaximumNotesPerScope} notes.");
            var note = outcome.Note ??
                       throw new PluginCapabilityException(
                           "memory_unavailable", "The memory write completed without a stored note.");
            return Serialize(MemoryFunctions.ToView(scope, note),
                PluginMemoryCapabilityJsonContext.Default.MemoryNoteView);
        }
        catch (PluginCapabilityException)
        {
            throw;
        }
        catch (ArgumentException exception)
        {
            throw new PluginCapabilityException("memory_invalid_arguments", exception.Message);
        }
        catch (InvalidOperationException exception)
        {
            throw new PluginCapabilityException("memory_unavailable", exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginCapabilityException("memory_unavailable", "The memory store could not be persisted.");
        }
    }

    private JsonElement Delete(MemoryScope scope, AgentSessionId? sessionId, string? workspaceRoot, PluginMemoryRequest request)
    {
        var id = RequireId(request);
        try
        {
            var deleted = RequireStore().Delete(scope, id, sessionId, workspaceRoot);
            if (!deleted)
                throw new PluginCapabilityException(
                    "memory_not_found", $"No {MemoryStore.ScopeName(scope)} memory note matches '{id}'.");
            return Serialize(new PluginMemoryDeleteResult(true, id),
                PluginMemoryCapabilityJsonContext.Default.PluginMemoryDeleteResult);
        }
        catch (PluginCapabilityException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new PluginCapabilityException("memory_unavailable", "The memory store could not be persisted.");
        }
    }

    private static string RequireId(PluginMemoryRequest request)
    {
        var id = request.Input?.Id ?? request.Id;
        if (string.IsNullOrWhiteSpace(id))
            throw new PluginCapabilityException(
                "memory_invalid_arguments", "A memory note id is required.");
        return id;
    }

    private static JsonElement Serialize<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.SerializeToElement(value, typeInfo);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = Control.ReplControlLimits.MaximumJsonDepth)]
[JsonSerializable(typeof(PluginMemoryRequest))]
[JsonSerializable(typeof(PluginMemoryList))]
[JsonSerializable(typeof(PluginMemoryDeleteResult))]
[JsonSerializable(typeof(MemoryNoteView))]
internal sealed partial class PluginMemoryCapabilityJsonContext : JsonSerializerContext;

internal sealed record PluginMemoryRequest(
    string? Method = null,
    string? Scope = null,
    string? Id = null,
    string? Text = null,
    PluginMemoryWriteInput? Input = null,
    string? SessionId = null);

internal sealed record PluginMemoryWriteInput(string? Id = null, string? Text = null);

internal sealed record PluginMemoryList(MemoryNoteView[] Notes, bool Truncated);

internal sealed record PluginMemoryDeleteResult(bool Deleted, string Id);
