using System.Collections.Immutable;
using System.Text;
using Maieutics.Agent;
using Maieutics.Execution;

namespace Maieutics.Skills;

/// <summary>Serves the skill catalog as the read-only <c>skill://</c> resource plane
/// (ADR 0026, ADR 0039): <c>skill://{name}</c> streams the named skill's current body, and
/// <c>skill://{name}/{path}</c> streams a companion file confined inside that skill's directory
/// (or a bundled companion guide for built-in skills).
/// The whitelist is the catalog itself — the plane reads only files inside directories discovery
/// accepted, which is what lets user-root skills (outside the workspace) be readable without
/// opening any broader filesystem grant. Bodies are read fresh from disk on every request, and
/// containment is re-checked so a post-discovery swap (rename, relink) cannot serve a path
/// outside the skill directory or declared root. Inert skills never reach this plane.</summary>
internal sealed class SkillResourceProvider(Func<AgentSessionId?, SkillCatalog> catalogs)
    : IResourceCatalogProvider
{
    private const string Scheme = "skill";

    private const long MaximumSkillBytes = 4 * 1024 * 1024;

    private const string MimeType = "text/markdown";

    private readonly Func<AgentSessionId?, SkillCatalog> _catalogs = catalogs;

    public SkillResourceProvider(SessionWorkspaceRouter workspaces)
        : this(workspaces.ResolveSkillCatalog)
    {
    }

    internal SkillResourceProvider(SkillCatalog catalog)
        : this(_ => catalog)
    {
    }

    public string Id => "skills";

    public ResourceProviderClass Class => ResourceProviderClass.BuiltIn;

    public IReadOnlyList<ResourceClaim> Claims => [new ResourceClaim(Scheme)];

    public async ValueTask<ResourceReadResult> ReadAsync(
        string uri,
        ResourceReadRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        cancellationToken.ThrowIfCancellationRequested();

        var (skillName, segments) = ParseSkillUri(uri);

        var descriptor = FindCurrent(skillName, request.SessionId);
        if (descriptor is null || descriptor.Diagnostic is not null)
        {
            throw new ResourceException(
                "resource_not_found",
                $"No usable skill named '{skillName}' is in the current catalog.");
        }

        if (segments.Count > 0)
            return await ReadSubDocumentAsync(descriptor, skillName, segments, request, cancellationToken)
                .ConfigureAwait(false);

        if (descriptor.BuiltIn is { } guide)
        {
            var stream = guide.OpenBody();
            if (stream.Length <= Math.Min(request.MaxBytes, MaximumSkillBytes))
                return new ResourceReadResult(stream, MimeType);
            await stream.DisposeAsync().ConfigureAwait(false);
            throw new ResourceException("resource_too_large", $"The skill '{skillName}' exceeds the read limit.");
        }

        // Computed sources (plugin generators) carry their body inline; filesystem
        // sources stream fresh from disk.
        if (descriptor.BodyText is { } inline)
        {
            var inlineContent = new MemoryStream(Encoding.UTF8.GetBytes(inline), writable: false);
            return new ResourceReadResult(inlineContent, MimeType);
        }

        if (descriptor.BodyPath is not { } bodyPath)
        {
            throw new ResourceException(
                "resource_not_found",
                $"No skill named '{skillName}' is in the current catalog.");
        }

        var (bodySegments, _) = ResolveRootRelativeSegments(
            descriptor,
            [Path.GetFileName(bodyPath)],
            skillName);
        return await ReadConfinedFileBoundedAsync(
            descriptor.AuthorizedRootDirectory ?? descriptor.RootDirectory,
            descriptor.RootDirectory,
            bodySegments,
            descriptor.RootIdentity,
            boundaryDepth: 0,
            skillName,
            MimeType,
            request.MaxBytes,
            cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<ResourceReadResult> ReadSubDocumentAsync(
        SkillDescriptor descriptor,
        string skillName,
        IReadOnlyList<string> segments,
        ResourceReadRequest request,
        CancellationToken cancellationToken)
    {
        if (descriptor.BuiltIn is { } guide)
        {
            var companion = guide.TryOpenCompanion(segments);
            if (companion is null)
            {
                throw new ResourceException(
                    "resource_not_found",
                    $"The built-in skill '{skillName}' does not contain '{string.Join('/', segments)}'.");
            }

            if (companion.Length <= Math.Min(request.MaxBytes, MaximumSkillBytes))
                return new ResourceReadResult(companion, ResolveMimeType(segments[^1]));
            await companion.DisposeAsync().ConfigureAwait(false);
            throw new ResourceException(
                "resource_too_large",
                $"The skill resource '{skillName}/{string.Join('/', segments)}' exceeds the read limit.");
        }

        var (fullSegments, skillDirectoryDepth) = ResolveRootRelativeSegments(descriptor, segments, skillName);
        return await ReadConfinedFileBoundedAsync(
            descriptor.AuthorizedRootDirectory ?? descriptor.RootDirectory,
            descriptor.RootDirectory,
            fullSegments,
            descriptor.RootIdentity,
            boundaryDepth: skillDirectoryDepth,
            $"{skillName}/{string.Join('/', segments)}",
            ResolveMimeType(segments[^1]),
            request.MaxBytes,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Builds the segment chain from <see cref="SkillDescriptor.RootDirectory"/>
    /// through the skill directory down to the requested file so every directory component —
    /// including ancestors of the skill directory and the skill directory itself — is pinned
    /// by <see cref="WorkspaceSnapshot.OpenConfinedRegularFile"/>.</summary>
    private static (IReadOnlyList<string> Segments, int SkillDirectoryDepth) ResolveRootRelativeSegments(
        SkillDescriptor descriptor,
        IReadOnlyList<string> relativeToSkillDirectory,
        string skillName)
    {
        if (descriptor.BodyPath is not { } bodyPath ||
            Path.GetDirectoryName(bodyPath) is not { Length: > 0 } skillDirectory)
        {
            throw new ResourceException(
                "resource_not_found",
                $"The skill '{skillName}' does not provide filesystem resources.");
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(descriptor.RootDirectory));
        var fullSkillDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(skillDirectory));
        var segments = new List<string>(relativeToSkillDirectory.Count + 4);
        if (!string.Equals(fullSkillDirectory, fullRoot, StringComparison.Ordinal))
        {
            if (!SkillDirectoryDiscovery.IsWithinRoot(fullRoot, fullSkillDirectory))
            {
                throw new ResourceException(
                    "resource_not_found",
                    $"The skill '{skillName}' no longer resolves inside its root.");
            }

            var relative = Path.GetRelativePath(fullRoot, fullSkillDirectory);
            foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (part is "." or "..")
                {
                    throw new ResourceException(
                        "resource_not_found",
                        $"The skill '{skillName}' no longer resolves inside its root.");
                }

                segments.Add(part);
            }
        }

        var skillDirectoryDepth = segments.Count;
        foreach (var part in relativeToSkillDirectory)
        {
            if (string.IsNullOrEmpty(part) || part is "." or ".." ||
                part.IndexOf('\0') >= 0 ||
                part.IndexOf('/') >= 0 ||
                part.IndexOf('\\') >= 0)
            {
                throw InvalidUri();
            }

            segments.Add(part);
        }

        return (segments, skillDirectoryDepth);
    }

    private static async ValueTask<ResourceReadResult> ReadConfinedFileBoundedAsync(
        string rootDirectory,
        string declaredRootDirectory,
        IReadOnlyList<string> segments,
        WorkspaceFileIdentity? expectedRootIdentity,
        int boundaryDepth,
        string displayName,
        string mimeType,
        long requestMaxBytes,
        CancellationToken cancellationToken)
    {
        Stream content;
        try
        {
            content = WorkspaceSnapshot.OpenConfinedRegularFile(
                rootDirectory,
                segments,
                expectedRootIdentity,
                boundaryDepth,
                allowInBoundaryFinalSymlink: true,
                declaredRootAlias: declaredRootDirectory);
        }
        catch (Exception exception) when (
            exception is WorkspaceException or IOException or UnauthorizedAccessException)
        {
            throw new ResourceException(
                "resource_not_found",
                $"The skill resource '{displayName}' cannot be opened: {exception.Message}",
                exception);
        }

        var bounded = new MemoryStream();
        await using (content)
        {
            var limit = Math.Min(requestMaxBytes, MaximumSkillBytes);
            if (content.CanSeek && content.Length > limit)
                throw new ResourceException(
                    "resource_too_large",
                    $"The skill '{displayName}' exceeds the read limit.");

            var buffer = new byte[64 * 1024];
            long copied = 0;
            int read;
            while ((read = await content.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                copied += read;
                if (copied > limit)
                    throw new ResourceException(
                        "resource_too_large",
                        $"The skill '{displayName}' exceeds the read limit.");
                await bounded.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        bounded.Position = 0;
        return new ResourceReadResult(bounded, mimeType);
    }

    /// <summary>Parses a verbatim <c>skill://{name}</c> or <c>skill://{name}/{relative/path}</c>
    /// URI. Rejects uppercase hosts (which <see cref="Uri"/> would otherwise silently fold),
    /// queries, fragments, userinfo, ports, empty segments, invalid percent-encoding, and
    /// traversal segments.</summary>
    private static (string Name, IReadOnlyList<string> Segments) ParseSkillUri(string uri)
    {
        if (uri.IndexOf('\0') >= 0 ||
            uri.IndexOfAny(['?', '#']) >= 0 ||
            !ResourceRegistry.TryParseUri(uri, out var parsed) ||
            parsed.Scheme != Scheme ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !parsed.IsDefaultPort ||
            !SkillDescriptor.IsValidName(parsed.Host))
        {
            throw InvalidUri();
        }

        var prefix = $"{Scheme}://{parsed.Host}";
        if (!uri.StartsWith(prefix, StringComparison.Ordinal))
            throw InvalidUri();

        var suffix = uri[prefix.Length..];
        if (suffix.Length == 0)
            return (parsed.Host, []);

        if (suffix.Length == 1 || suffix[0] != '/')
            throw InvalidUri();

        var rawSegments = suffix[1..].Split('/');
        var segments = new List<string>(rawSegments.Length);
        foreach (var rawSegment in rawSegments)
        {
            if (rawSegment.Length == 0 || !HasValidPercentEscaping(rawSegment))
                throw InvalidUri();

            string segment;
            try
            {
                segment = Uri.UnescapeDataString(rawSegment);
            }
            catch (UriFormatException exception)
            {
                throw InvalidUri(exception);
            }

            if (segment.Length == 0 || segment is "." or ".." ||
                segment.IndexOf('\0') >= 0 ||
                segment.IndexOf('/') >= 0 ||
                segment.IndexOf('\\') >= 0)
            {
                throw InvalidUri();
            }

            segments.Add(segment);
        }

        return (parsed.Host, segments);
    }

    private static bool HasValidPercentEscaping(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%') continue;
            if (index + 2 >= value.Length ||
                !Uri.IsHexDigit(value[index + 1]) ||
                !Uri.IsHexDigit(value[index + 2]))
                return false;
            index += 2;
        }

        return true;
    }

    private static string ResolveMimeType(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".md" or ".markdown" => MimeType,
            ".json" => "application/json",
            ".yaml" or ".yml" => "application/yaml",
            _ => "text/plain"
        };

    private static ResourceException InvalidUri(Exception? inner = null) =>
        new(
            "resource_invalid_uri",
            "The value must be a skill:// URI of the form skill://{name} or skill://{name}/{path}.",
            inner);

    public ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(CancellationToken cancellationToken) =>
        ListAsync(cancellationToken, sessionId: null);

    public ValueTask<ImmutableArray<ResourceCatalogEntry>> ListAsync(
        CancellationToken cancellationToken,
        AgentSessionId? sessionId)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = _catalogs(sessionId).Current;
        var entries = snapshot.Skills
            .Select(skill => new ResourceCatalogEntry(
                Id,
                $"{Scheme}://{skill.Name}",
                skill.Name,
                skill.Description,
                MimeType,
                "resource",
                null))
            .ToImmutableArray();
        return ValueTask.FromResult(entries);
    }

    private SkillDescriptor? FindCurrent(string name, AgentSessionId? sessionId)
    {
        foreach (var skill in _catalogs(sessionId).Current.Skills)
            if (string.Equals(skill.Name, name, StringComparison.Ordinal))
                return skill;
        return null;
    }
}
