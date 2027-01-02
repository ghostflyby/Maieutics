using Maieutics.Agent;
using Maieutics.Permissions;

namespace Maieutics.Execution;

/// <summary>
///     The model-tool surface's permission baseline and the shared judge for the kernel's
///     workspace read/write gates. The baseline always grants read of the workspace root and of
///     every healthy registered managed project link's canonical target; write follows the active
///     <see cref="PermissionPreset"/> (absent under <see cref="PermissionPreset.ReadOnly"/>, and
///     granted under <see cref="PermissionPreset.WorkspaceWrite"/> and
///     <see cref="PermissionPreset.FullAccess"/>). Under the default preset that is exactly the
///     containment the tools had before a policy existed — so an unconfigured host keeps its
///     behavior while configuration denials subtract uniformly from local and bridged calls
///     (AGENTS.md invariant 20): attaching an IDE frontend can never change what a session may
///     read or write. A withheld or missing link target never receives a grant. Instruction
///     surfaces keep their own stricter gate and are not loosened by this baseline.
/// </summary>
internal static class WorkspacePermissionSurface
{
    /// <summary>The calling-surface baseline for model-initiated workspace tools: read of the
    /// workspace root and of the targets the snapshot's healthy managed links resolve to — the
    /// containment the tools enforced before permissions existed, widened to the projects the
    /// workspace home mounts under <c>projects/&lt;name&gt;</c>. The mounts are logical; the
    /// verdicts are physical, so the grant must name the link target, not the root-relative
    /// link path. Writes follow <paramref name="preset"/>: <see cref="PermissionPreset.ReadOnly"/>
    /// adds no workspace write grant, while the two writable presets grant the same workspace
    /// plane (full-access differs only in the approval and network halves of the documented
    /// table).</summary>
    internal static PermissionLayer ModelToolBaseline(WorkspaceSnapshot workspace, PermissionPreset preset) =>
        BuildBaseline(workspace, preset, forProcess: false);

    /// <summary>Terminal, captured commands, and REPL execution also receive read and write
    /// access to the platform's system temporary directories under writable presets.</summary>
    internal static PermissionLayer ProcessBaseline(WorkspaceSnapshot workspace, PermissionPreset preset) =>
        BuildBaseline(workspace, preset, forProcess: true);

    /// <summary>Platform system temporary directories granted to process and REPL execution
    /// under writable presets: <c>/tmp</c> (plus <c>/private/tmp</c> on macOS) and
    /// <see cref="Path.GetTempPath"/> (plus its physical target when symlinked), excluding
    /// entries whose spelling cannot travel in a Deno permission pattern.</summary>
    internal static IReadOnlyList<string> SystemTempPaths()
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var results = new List<string>(4);

        if (!OperatingSystem.IsWindows()) Add("/tmp");
        if (OperatingSystem.IsMacOS()) Add("/private/tmp");

        AddTempCandidate(Path.GetTempPath());
        if (OperatingSystem.IsWindows())
        {
            AddTempCandidate(Environment.GetEnvironmentVariable("TEMP"));
            AddTempCandidate(Environment.GetEnvironmentVariable("TMP"));
        }

        return results;

        void AddTempCandidate(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var fullTemp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            Add(fullTemp);
            if (OperatingSystem.IsWindows())
            {
                if (TryResolveWindowsCanonicalPath(fullTemp) is { Length: > 0 } canonicalTemp)
                    Add(canonicalTemp);
            }
            else if (Processes.PolicyProcessSandboxPolicy.ResolveRealPath(fullTemp) is { Length: > 0 } resolvedTemp)
            {
                Add(Path.TrimEndingDirectorySeparator(resolvedTemp));
            }
        }

        void Add(string path)
        {
            if (path.Length == 0 ||
                path.Contains(',') ||
                path.Contains("${", StringComparison.Ordinal))
                return;
            foreach (var existing in results)
                if (string.Equals(existing, path, comparison))
                    return;
            results.Add(path);
        }
    }

    /// <summary>Resolves a Windows directory's canonical long path (expanding 8.3 short names
    /// such as <c>RUNNER~1</c>) via <c>GetFinalPathNameByHandleW</c>, stripping the Win32
    /// extended-length prefix so it matches Deno's permission request spellings.</summary>
    internal static string? TryResolveWindowsCanonicalPath(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            using var handle = WorkspaceFileIdentityReader.OpenDirectoryHandle(path, followReparse: true);
            if (handle.IsInvalid) return null;
            var finalPath = WorkspaceFileIdentityReader.TryGetFinalPath(handle);
            if (string.IsNullOrEmpty(finalPath)) return null;
            if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + finalPath[@"\\?\UNC\".Length..];
            if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                return finalPath[@"\\?\".Length..];
            return finalPath;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static PermissionLayer BuildBaseline(WorkspaceSnapshot workspace, PermissionPreset preset, bool forProcess)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var roots = MountedProjectRoots(workspace);
        var tempPaths = forProcess && preset != PermissionPreset.ReadOnly
            ? SystemTempPaths()
            : [];
        var read = new List<string>(roots.Count + tempPaths.Count + 1) { workspace.RootPath };
        read.AddRange(roots);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        foreach (var tempPath in tempPaths)
        {
            if (!read.Contains(tempPath, StringComparer.FromComparison(comparison)))
                read.Add(tempPath);
        }

        var kinds = new Dictionary<PermissionKind, PermissionKindRules>
        {
            [PermissionKind.Read] = new() { Allow = read }
        };
        if (preset != PermissionPreset.ReadOnly)
            kinds[PermissionKind.Write] = new() { Allow = [.. read] };
        if (forProcess && OperatingSystem.IsMacOS())
        {
            kinds[PermissionKind.MachLookup] = DefaultMachLookup;
            if (preset != PermissionPreset.ReadOnly)
                kinds[PermissionKind.UnixSocket] = new() { Allow = ["${var.tempDir}"] };
        }
        if (PermissionPresets.NetGrant(preset) is { } net)
            kinds[PermissionKind.Net] = net;

        return new PermissionLayer { Kinds = kinds };
    }

    internal static PermissionKindRules DefaultMachLookup { get; } = new()
    {
        Allow =
        [
            "com.apple.system.opendirectoryd.libinfo",
            "com.apple.FSEvents",
            "com.apple.bsd.dirhelper",
            "com.apple.SystemConfiguration.configd"
        ]
    };

    /// <summary>The registered mounts whose last health state is
    /// <see cref="WorkspaceLinkState.Verified" /> or <see cref="WorkspaceLinkState.Relocated" />.
    /// A withheld or missing target is never exposed to a caller: it carries no grant, and the
    /// derived instruction-deny overlay must not walk it either.</summary>
    internal static IReadOnlyList<(string Name, string Target)> MountedProjectLinks(WorkspaceSnapshot workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.Links is not { } links) return [];

        var mounts = new List<(string Name, string Target)>(links.TargetsByName.Count);
        foreach (var (name, target) in links.TargetsByName)
        {
            if (!links.HealthByName.TryGetValue(name, out var health) ||
                health.State is not (WorkspaceLinkState.Verified or WorkspaceLinkState.Relocated))
                continue;

            mounts.Add((name, target));
        }

        return mounts;
    }

    /// <summary>The physical link targets the surface may grant: the healthy mounts whose path a
    /// permission pattern can carry literally. A target carrying the Deno list separator or a
    /// variable token is skipped for that project instead of failing the whole policy or
    /// expanding the directory name — the surface fails closed there.</summary>
    internal static IReadOnlyList<string> MountedProjectRoots(WorkspaceSnapshot workspace)
    {
        var mounts = MountedProjectLinks(workspace);
        var roots = new List<string>(mounts.Count);
        foreach (var (_, target) in mounts)
        {
            if (target.Contains(',') || target.Contains("${", StringComparison.Ordinal)) continue;

            roots.Add(target);
        }

        return roots;
    }

    /// <summary>Acquires the surface policy for the calling session and enforces one physical
    /// path against it. Denials win over the baseline grant (invariant 20); a host without the
    /// acquirer keeps the legacy containment-only posture. The error codes match the bridged
    /// script surface so a denial reads the same whichever path served the call.</summary>
    internal static void Enforce(
        PermissionPolicyAcquirer? acquirer,
        Workspace workspace,
        PermissionKind kind,
        string physicalPath,
        string displayPath,
        AgentSessionId? sessionId)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (acquirer is null) return;

        var policy = Acquire(acquirer, workspace, sessionId);
        if (!IsAllowed(policy, kind, physicalPath))
            throw Forbidden(kind, displayPath);
    }

    /// <summary>Acquires the surface policy once for a batch of judgements (a search scanning
    /// many files), so per-file checks share one composed snapshot.</summary>
    internal static EffectivePolicy Acquire(
        PermissionPolicyAcquirer acquirer,
        Workspace workspace,
        AgentSessionId? sessionId)
    {
        ArgumentNullException.ThrowIfNull(acquirer);
        var snapshot = workspace.Capture();
        var preset = acquirer.Preset;
        return acquirer.Capture(sessionId, snapshot, preset).Build(ModelToolBaseline(snapshot, preset), PermissionScope.Workspace);
    }

    /// <summary>Whether one physical path is permitted under an already-acquired policy:
    /// deny-wins over the grants, matching the broker resolver's precedence.</summary>
    internal static bool IsAllowed(EffectivePolicy policy, PermissionKind kind, string physicalPath)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var rules = policy.For(kind);
        if (rules.DenyAll || rules.Deny.Any(pattern => PermissionMatching.MatchesPath(pattern, physicalPath)))
            return false;
        return rules.AllowAll ||
               rules.Allow.Any(pattern => PermissionMatching.MatchesPath(pattern, physicalPath));
    }

    internal static AgentToolException Forbidden(PermissionKind kind, string displayPath)
    {
        return new AgentToolException(
            kind == PermissionKind.Write ? "workspace_write_forbidden" : "workspace_read_forbidden",
            $"The session's permission policy denies this {PermissionKinds.GetName(kind)} of '{displayPath}'.");
    }

    /// <summary>Judges one instruction-surface write against the kernel-internal
    /// <c>instructions</c> domain (ADR 0032 decision 1): the workspace-root write baseline never
    /// loosens this gate — only the session's explicit allows (physical workspace paths) admit,
    /// and a matching deny refuses even then. The gate stays dormant in hosts without the
    /// acquirer (the legacy containment-only posture) and denies fail-closed without a session.
    /// The relative path is judged at its physical address, so profile layers (whose path
    /// patterns the loader resolves to absolute) and session overrides (whose
    /// <c>${var.workspace}</c> tokens expand at acquisition) speak one address space.</summary>
    internal static void EnforceInstructions(
        PermissionPolicyAcquirer? acquirer,
        Workspace workspace,
        string relativePath,
        AgentSessionId? sessionId,
        InstructionSurfaceRegistry? surfaces = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (acquirer is null) return;
        // The workspace URI carries percent-encoded segments; every other gate judges the
        // decoded physical address, so the instruction gate decodes before classifying and
        // physicalizing — an allow written with the real path must match a URI that encoded it.
        var decoded = Uri.UnescapeDataString(relativePath);
        if ((surfaces ?? InstructionSurfaceRegistry.Core).IsInstructionSurface(decoded, workspace.RootPath) is false)
            return;
        if (sessionId is null)
            throw InstructionForbidden(decoded);

        var rules = acquirer.Acquire(PermissionLayer.Empty, sessionId).For(PermissionKind.Instructions);
        var physical = PhysicalInstructionPath(workspace, decoded);
        if (rules.DenyAll ||
            rules.Deny.Any(pattern => PermissionMatching.MatchesPath(pattern, physical)))
            throw InstructionForbidden(decoded);
        if (rules.AllowAll ||
            rules.Allow.Any(pattern => PermissionMatching.MatchesPath(pattern, physical)))
            return;

        throw InstructionForbidden(decoded);
    }

    /// <summary>The physical address of one instruction surface. A path through the managed
    /// <c>projects/&lt;name&gt;</c> hop resolves to the registered target, so an explicit allow
    /// written with the real project path admits the logical spelling as well. Traversal
    /// segments keep the lexical collapse the write path itself would apply.</summary>
    internal static string PhysicalInstructionPath(Workspace workspace, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var snapshot = workspace.Capture();
        var normalized = relativePath.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return snapshot.RootPath;
        if (segments.Any(static segment => segment is "." or ".."))
            return Path.GetFullPath(Path.Combine(
                snapshot.RootPath,
                normalized.Replace('/', Path.DirectorySeparatorChar)));

        return snapshot.ToPhysicalPath(segments);
    }

    private static AgentToolException InstructionForbidden(string relativePath)
    {
        return new AgentToolException(
            "instructions_write_forbidden",
            $"'{relativePath}' is an instruction surface: model-initiated writes require an explicit allow " +
            "in the calling session's permission policy.");
    }
}
