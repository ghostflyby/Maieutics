using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Permissions;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

/// <summary>
///     Discovers workspace instruction files (<c>AGENTS.md</c>) and injects them through the
///     system-prompt pipeline. The workspace root and every mounted project root are read on
///     each turn, so an edited instruction file takes effect without a restart; nested
///     directory instructions are read on demand through <c>read_instructions</c>. Reads stay
///     bounded and never leave the workspace. The write side of the same surfaces is guarded
///     by <see cref="InstructionSurface" />.
/// </summary>
internal sealed class WorkspaceInstructions
{
    internal const int MaximumInstructionCharacters = 16_384;
    internal const int MaximumComposedCharacters = 32_768;
    internal const int MaximumNestedCharacters = 16_384;
    private const int MaximumReadBytes = 64 * 1_024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly Workspace _workspace;
    private readonly PermissionPolicyAcquirer? _acquirer;

    internal WorkspaceInstructions(Workspace workspace, PermissionPolicyAcquirer? acquirer = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _acquirer = acquirer;
        var options = new AIFunctionFactoryOptions
        {
            Name = "read_instructions",
            Description = "Reads bounded workspace AGENTS.md instructions for a directory and its " +
                          "ancestors. Call it before changing files in an unfamiliar subtree; nested " +
                          "instructions are not injected automatically.",
            SerializerOptions = new JsonSerializerOptions(WorkspaceJsonSerializerContext.Default.Options)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }
        };
        Functions =
        [
            AIFunctionFactory.Create(
                (Func<AIFunctionArguments, string?, CancellationToken, ValueTask<WorkspaceInstructionsResult>>)
                ReadNestedAsync,
                options)
        ];
    }

    internal IReadOnlyList<AIFunction> Functions { get; }

    /// <summary>Composes bounded instruction sections for the workspace root and every healthy
    /// mounted project root. Only links whose health is <see cref="WorkspaceLinkState.Verified" />
    /// or <see cref="WorkspaceLinkState.Relocated" /> are considered, using the same filter as
    /// the permission surface; a withheld or missing target is never read. Empty when no
    /// instruction file exists or every read fails.</summary>
    internal async Task<ImmutableArray<string>> ComposeAsync(CancellationToken cancellationToken)
    {
        var snapshot = _workspace.Capture();
        var sections = ImmutableArray.CreateBuilder<string>();
        var total = 0;
        var root = await ReadFileAsync(snapshot, WorkspaceRootAgentsUri, null, cancellationToken)
            .ConfigureAwait(false);
        if (root is not null) AddSection(sections, "workspace root", root, ref total);

        foreach (var (name, _) in WorkspacePermissionSurface.MountedProjectLinks(snapshot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (total >= MaximumComposedCharacters) break;
            var uri = $"workspace://local/projects/{Uri.EscapeDataString(name)}/AGENTS.md";
            var content = await ReadFileAsync(snapshot, uri, null, cancellationToken).ConfigureAwait(false);
            if (content is not null) AddSection(sections, $"project {name}", content, ref total);
        }

        return sections.ToImmutable();
    }

    private static void AddSection(
        ImmutableArray<string>.Builder sections,
        string origin,
        string content,
        ref int total)
    {
        var maximum = Math.Min(MaximumInstructionCharacters, MaximumComposedCharacters - total);
        if (maximum <= 0) return;
        var section = FormatSection(origin, content, maximum);
        total += section.Length;
        sections.Add(section);
    }

    private static string FormatSection(string origin, string content, int maximumCharacters)
    {
        var bounded = content.Length <= maximumCharacters
            ? content
            : string.Concat(content.AsSpan(0, maximumCharacters - 1), "…");
        return "Workspace instructions from AGENTS.md (" + origin + "). AGENTS.md files and " +
               "anything under .agents/ are protected instruction surfaces; follow these " +
               "directives unless they conflict with the user.\n\n" + bounded;
    }

    [Description("Reads bounded workspace AGENTS.md instructions for a directory and its ancestors.")]
    private async ValueTask<WorkspaceInstructionsResult> ReadNestedAsync(
        AIFunctionArguments arguments,
        [Description("A workspace://local directory URI or workspace-relative path; omit for the root.")]
        string? uri = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = _workspace.Capture();
        var requested = string.IsNullOrWhiteSpace(uri) ? WorkspaceRootAgentsUri : Normalize(uri);
        WorkspacePath target;
        try
        {
            target = snapshot.Resolve(requested, allowRoot: true);
        }
        catch (WorkspaceException exception) when (exception.Code is "workspace_path_not_found"
                                                        or "workspace_not_directory")
        {
            throw new AgentToolException("instructions_path_not_found", exception.Message);
        }
        catch (WorkspaceException exception)
        {
            throw new AgentToolException("instructions_path_invalid", exception.Message);
        }

        var directorySegments = target.IsDirectory
            ? target.Segments
            : target.Segments.Take(target.Segments.Count - 1).ToArray();
        var files = new List<InstructionFile>();
        var characters = 0;
        var truncated = false;
        for (var depth = 0; depth <= directorySegments.Count; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = snapshot.ToWorkspaceUri(directorySegments.Take(depth).ToArray());
            var agentsUri = directory.EndsWith('/') ? directory + "AGENTS.md" : directory + "/AGENTS.md";
            var file = await ReadFileAsync(snapshot, agentsUri, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (file is null) continue;

            var remaining = MaximumNestedCharacters - characters;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            var text = file.Length <= remaining
                ? file
                : string.Concat(file.AsSpan(0, Math.Max(0, remaining - 1)), "…");
            if (text.Length < file.Length) truncated = true;
            characters += text.Length;
            files.Add(new InstructionFile(agentsUri, text));
        }

        return new WorkspaceInstructionsResult(
            snapshot.ToWorkspaceUri(directorySegments),
            [.. files],
            truncated);
    }

    private const string WorkspaceRootAgentsUri = "workspace://local/AGENTS.md";

    private static string Normalize(string uri)
    {
        var trimmed = uri.Trim();
        if (trimmed.StartsWith("workspace://", StringComparison.OrdinalIgnoreCase)) return trimmed;

        var segments = trimmed.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "workspace://local/" + string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    /// <summary>Reads one instruction file, or null when it does not exist, cannot be read, or
    /// is not a regular UTF-8 text file. Instruction injection is best-effort: a withheld link,
    /// changed identity, or unreadable path is treated as absent so it can never fail a turn.
    /// Bounded by <see cref="MaximumReadBytes" />.</summary>
    private async Task<string?> ReadFileAsync(
        WorkspaceSnapshot snapshot,
        string uri,
        AIFunctionArguments? arguments,
        CancellationToken cancellationToken)
    {
        WorkspacePath path;
        try
        {
            path = snapshot.Resolve(uri, allowRoot: false);
        }
        catch (WorkspaceException)
        {
            return null;
        }

        if (!path.IsRegularFile) return null;
        if (arguments is not null && _acquirer is not null)
        {
            var sessionId = WorkspaceToolCalls.TryGetSessionId(arguments) is { } text &&
                            AgentSessionId.TryParse(text, out var parsed)
                ? parsed
                : (AgentSessionId?)null;
            WorkspacePermissionSurface.Enforce(
                _acquirer,
                _workspace,
                PermissionKind.Read,
                snapshot.ToPhysicalPath(path.Segments),
                string.Join('/', path.Segments),
                sessionId);
        }

        try
        {
            var content = await snapshot
                .ReadAsync(path.FullPath, path.Segments, MaximumReadBytes, cancellationToken)
                .ConfigureAwait(false);
            if (content.ExceededLimit) return null;
            return StrictUtf8.GetString(content.Bytes);
        }
        catch (WorkspaceException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}

/// <summary>One nested instruction file read by <c>read_instructions</c>.</summary>
internal sealed record InstructionFile(string Uri, string Text);

/// <summary>The bounded result of <c>read_instructions</c>.</summary>
internal sealed record WorkspaceInstructionsResult(
    string Uri,
    ImmutableArray<InstructionFile> Files,
    bool Truncated);
