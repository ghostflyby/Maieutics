using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Plugins;

/// <summary>Kernel-side implementation of the read-only <c>workspace.read</c> capability.
/// Every call resolves through a live workspace snapshot and enforces the calling session's
/// effective read policy (including per-workspace <c>permissions.json</c> and session overrides)
/// without granting any Deno filesystem permission.</summary>
internal sealed class PluginWorkspaceCapabilities(
    SessionWorkspaceRouter workspaces,
    PermissionPolicyAcquirer? acquirer)
{
    private readonly SessionWorkspaceRouter _workspaces = workspaces;
    private readonly PermissionPolicyAcquirer? _acquirer = acquirer;
    internal const int DefaultListDepth = 1;
    internal const int MaximumListDepth = 4;
    internal const int DefaultListEntries = 128;
    internal const int MaximumListEntries = 512;
    internal const int DefaultReadBytes = 64 * 1024;
    internal const int MaximumReadBytes = 256 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    internal async Task<JsonElement> ExecuteAsync(
        string pluginId,
        JsonElement payload,
        CancellationToken cancellationToken,
        string? restrictedWorkspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        var request = payload.Deserialize(PluginWorkspaceJsonContext.Default.PluginWorkspaceRequest)
                      ?? throw new PluginCapabilityException(
                          "invalid_capability_invoke",
                          "The workspace.read payload must be an object.");
        var (workspace, sessionId) = ResolveTarget(request, restrictedWorkspaceRoot);
        return request.Method switch
        {
            "getRoots" => GetRoots(workspace),
            "stat" => Stat(workspace, sessionId, request.Uri),
            "listEntries" => ListEntries(workspace, sessionId, request.Uri, request.MaxDepth, request.MaxEntries, cancellationToken),
            "readText" => await ReadTextAsync(workspace, sessionId, request.Uri, request.MaxBytes, cancellationToken)
                .ConfigureAwait(false),
            _ => throw new PluginCapabilityException(
                "invalid_capability_invoke",
                "The workspace.read method must be one of getRoots, stat, listEntries, or readText.")
        };
    }

    private (Workspace Workspace, AgentSessionId? SessionId) ResolveTarget(
        PluginWorkspaceRequest request,
        string? restrictedWorkspaceRoot)
    {
        AgentSessionId? sessionId = null;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            if (!AgentSessionId.TryParse(request.SessionId, out var parsed))
                throw new PluginCapabilityException(
                    "workspace_invalid_arguments",
                    "sessionId must be a canonical 32-character session identifier.");
            sessionId = parsed;
        }

        if (restrictedWorkspaceRoot is not null)
        {
            var owning = _workspaces.Registry.TryGetByPath(restrictedWorkspaceRoot)
                         ?? throw new PluginCapabilityException(
                             "workspace_not_found",
                             $"The workspace '{restrictedWorkspaceRoot}' is not registered.");
            if (!string.IsNullOrWhiteSpace(request.WorkspaceRoot))
            {
                var requested = _workspaces.Registry.TryGetByPath(request.WorkspaceRoot);
                if (requested is null || !WorkspaceRegistry.PathsEqual(requested.RootPath, owning.RootPath))
                    throw new PluginCapabilityException(
                        "workspace_forbidden",
                        "A workspace-scoped plugin can only access its own workspace.");
            }

            if (sessionId is { } addressed)
            {
                var sessionWorkspace = _workspaces.TryResolve(addressed);
                if (sessionWorkspace is null || !WorkspaceRegistry.PathsEqual(sessionWorkspace.RootPath, owning.RootPath))
                    throw new PluginCapabilityException(
                        "workspace_forbidden",
                        "A workspace-scoped plugin can only access sessions bound to its own workspace.");
            }

            return (owning, sessionId);
        }

        if (!string.IsNullOrWhiteSpace(request.WorkspaceRoot))
        {
            var resolved = _workspaces.Registry.TryGetByPath(request.WorkspaceRoot)
                           ?? throw new PluginCapabilityException(
                               "workspace_not_found",
                               $"The workspace '{request.WorkspaceRoot}' is not registered.");
            if (sessionId is { } addressed &&
                _workspaces.TryResolve(addressed) is { } boundSessionWorkspace &&
                !WorkspaceRegistry.PathsEqual(boundSessionWorkspace.RootPath, resolved.RootPath))
                throw new PluginCapabilityException(
                    "workspace_forbidden",
                    "sessionId does not belong to the requested workspaceRoot.");
            return (resolved, sessionId);
        }

        if (_workspaces.TryResolve(sessionId) is { } bound)
            return (bound, sessionId);

        throw new PluginCapabilityException(
            "workspace_required",
            "workspace.read requires a sessionId or a registered workspaceRoot.");
    }

    private static JsonElement GetRoots(Workspace workspace)
    {
        var snapshot = workspace.Capture();
        var roots = ImmutableArray.CreateBuilder<PluginWorkspaceRoot>();
        roots.Add(new PluginWorkspaceRoot("workspace://local", "workspace",
            Path.GetFileName(Path.TrimEndingDirectorySeparator(snapshot.RootPath)) is { Length: > 0 } workspaceName
                ? workspaceName
                : "workspace"));
        foreach (var (projectName, _) in WorkspacePermissionSurface.MountedProjectLinks(snapshot))
            roots.Add(new PluginWorkspaceRoot(
                $"workspace://local/projects/{Uri.EscapeDataString(projectName)}", "project", projectName));
        return Serialize(new PluginWorkspaceRoots(roots.ToImmutable()),
            PluginWorkspaceJsonContext.Default.PluginWorkspaceRoots);
    }

    private JsonElement Stat(Workspace workspace, AgentSessionId? sessionId, string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new PluginCapabilityException("workspace_invalid_arguments", "stat requires a uri.");
        var snapshot = workspace.Capture();
        WorkspacePath path;
        try
        {
            path = snapshot.Resolve(uri, allowRoot: true);
        }
        catch (WorkspaceException exception) when (exception.Code is "workspace_path_not_found" or "workspace_not_directory")
        {
            return Serialize(new PluginWorkspaceStat(false),
                PluginWorkspaceJsonContext.Default.PluginWorkspaceStat);
        }
        catch (WorkspaceException exception)
        {
            throw new PluginCapabilityException(exception.Code, exception.Message);
        }

        EnforceRead(workspace, sessionId, path);
        var kind = path.IsDirectory ? "directory" : path.IsRegularFile ? "file" : "other";
        long? bytes = null;
        if (kind == "file")
        {
            try
            {
                bytes = new FileInfo(path.FullPath).Length;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Serialize(new PluginWorkspaceStat(false),
                    PluginWorkspaceJsonContext.Default.PluginWorkspaceStat);
            }
        }

        return Serialize(new PluginWorkspaceStat(true, path.Uri, kind, bytes),
            PluginWorkspaceJsonContext.Default.PluginWorkspaceStat);
    }

    private JsonElement ListEntries(
        Workspace workspace,
        AgentSessionId? sessionId,
        string? uri,
        int? requestedDepth,
        int? requestedEntries,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new PluginCapabilityException("workspace_invalid_arguments", "listEntries requires a uri.");
        var maxDepth = requestedDepth ?? DefaultListDepth;
        var maxEntries = requestedEntries ?? DefaultListEntries;
        if (maxDepth is < 1 or > MaximumListDepth)
            throw new PluginCapabilityException(
                "workspace_invalid_arguments",
                $"maxDepth must be between 1 and {MaximumListDepth}.");
        if (maxEntries is < 1 or > MaximumListEntries)
            throw new PluginCapabilityException(
                "workspace_invalid_arguments",
                $"maxEntries must be between 1 and {MaximumListEntries}.");

        var snapshot = workspace.Capture();
        WorkspacePath directory;
        try
        {
            directory = snapshot.Resolve(uri, allowRoot: true);
        }
        catch (WorkspaceException exception)
        {
            throw new PluginCapabilityException(exception.Code, exception.Message);
        }

        if (!directory.IsDirectory)
            throw new PluginCapabilityException("workspace_not_directory",
                "The workspace URI does not identify a directory.");
        EnforceRead(workspace, sessionId, directory);

        var entries = ImmutableArray.CreateBuilder<PluginWorkspaceListEntry>();
        var pending = new Queue<(WorkspacePath Path, int Depth)>();
        pending.Enqueue((directory, 0));
        var truncated = false;
        while (pending.Count > 0 && !truncated)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (current, depth) = pending.Dequeue();
            FileSystemInfo[] children;
            try
            {
                children = new DirectoryInfo(current.FullPath).GetFileSystemInfos()
                    .OrderBy(static child => child.Name, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= maxEntries)
                {
                    truncated = true;
                    break;
                }

                var segments = new List<string>(current.Segments.Count + 1);
                segments.AddRange(current.Segments);
                segments.Add(child.Name);
                WorkspacePath resolved;
                try
                {
                    resolved = snapshot.Resolve(snapshot.ToWorkspaceUri(segments), allowRoot: false);
                }
                catch (WorkspaceException)
                {
                    continue;
                }

                if (!resolved.IsDirectory && !resolved.IsRegularFile) continue;
                try
                {
                    EnforceRead(workspace, sessionId, resolved);
                }
                catch (PluginCapabilityException exception) when (exception.Code == "workspace_read_forbidden")
                {
                    continue;
                }

                entries.Add(new PluginWorkspaceListEntry(
                    resolved.Uri,
                    child.Name,
                    resolved.IsDirectory ? "directory" : "file"));
                if (resolved.IsDirectory && depth + 1 < maxDepth)
                    pending.Enqueue((resolved, depth + 1));
            }
        }

        return Serialize(new PluginWorkspaceListing(directory.Uri, entries.ToImmutable(), truncated),
            PluginWorkspaceJsonContext.Default.PluginWorkspaceListing);
    }

    private async Task<JsonElement> ReadTextAsync(
        Workspace workspace,
        AgentSessionId? sessionId,
        string? uri,
        int? requestedBytes,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(uri))
            throw new PluginCapabilityException("workspace_invalid_arguments", "readText requires a uri.");
        var maximumBytes = requestedBytes ?? DefaultReadBytes;
        if (maximumBytes is < 1 or > MaximumReadBytes)
            throw new PluginCapabilityException(
                "workspace_invalid_arguments",
                $"maxBytes must be between 1 and {MaximumReadBytes}.");

        var snapshot = workspace.Capture();
        WorkspacePath path;
        try
        {
            path = snapshot.Resolve(uri, allowRoot: false);
        }
        catch (WorkspaceException exception)
        {
            throw new PluginCapabilityException(exception.Code, exception.Message);
        }

        if (path.IsDirectory)
            throw new PluginCapabilityException("workspace_not_file",
                "The workspace URI does not identify a regular file.");
        if (!path.IsRegularFile)
            throw new PluginCapabilityException("workspace_not_regular_file",
                "workspace.read can read only regular files.");
        EnforceRead(workspace, sessionId, path);

        BoundedFileContent content;
        try
        {
            content = await snapshot.ReadAsync(path.FullPath, path.Segments, maximumBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WorkspaceException exception)
        {
            throw new PluginCapabilityException(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PluginCapabilityException("workspace_read_failed",
                "The workspace file could not be read.");
        }

        if (content.ExceededLimit)
            throw new PluginCapabilityException("workspace_file_too_large",
                $"The workspace file exceeds the {maximumBytes}-byte read limit.");
        try
        {
            var text = StrictUtf8.GetString(content.Bytes);
            return Serialize(new PluginWorkspaceText(path.Uri, text, content.Bytes.Length),
                PluginWorkspaceJsonContext.Default.PluginWorkspaceText);
        }
        catch (DecoderFallbackException)
        {
            throw new PluginCapabilityException("workspace_invalid_utf8",
                "The workspace file is not valid UTF-8 text.");
        }
    }

    private void EnforceRead(Workspace workspace, AgentSessionId? sessionId, WorkspacePath path)
    {
        try
        {
            WorkspacePermissionSurface.Enforce(
                _acquirer,
                workspace,
                PermissionKind.Read,
                path.FullPath,
                WorkspaceSnapshot.ToDisplayPath(path.Segments),
                sessionId);
        }
        catch (AgentToolException exception)
        {
            throw new PluginCapabilityException(exception.Code, exception.Message);
        }
    }

    private static JsonElement Serialize<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        return JsonSerializer.SerializeToElement(value, typeInfo);
    }
}

internal sealed class PluginCapabilityException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

internal sealed record PluginWorkspaceRequest(
    string? Method = null,
    string? Uri = null,
    int? MaxDepth = null,
    int? MaxEntries = null,
    int? MaxBytes = null,
    string? SessionId = null,
    string? WorkspaceRoot = null);

internal sealed record PluginWorkspaceRoots(ImmutableArray<PluginWorkspaceRoot> Roots);

internal sealed record PluginWorkspaceRoot(string Uri, string Kind, string Name);

internal sealed record PluginWorkspaceStat(bool Exists, string? Uri = null, string? Kind = null, long? Bytes = null);

internal sealed record PluginWorkspaceListing(
    string Uri,
    ImmutableArray<PluginWorkspaceListEntry> Entries,
    bool Truncated);

internal sealed record PluginWorkspaceListEntry(string Uri, string Name, string Kind);

internal sealed record PluginWorkspaceText(string Uri, string Text, int Bytes);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PluginWorkspaceRequest))]
[JsonSerializable(typeof(PluginWorkspaceRoots))]
[JsonSerializable(typeof(PluginWorkspaceRoot))]
[JsonSerializable(typeof(PluginWorkspaceStat))]
[JsonSerializable(typeof(PluginWorkspaceListing))]
[JsonSerializable(typeof(PluginWorkspaceListEntry))]
[JsonSerializable(typeof(PluginWorkspaceText))]
internal sealed partial class PluginWorkspaceJsonContext : JsonSerializerContext;
