using Maieutics.Agent;
using Maieutics.Permissions;

namespace Maieutics.Processes;

/// <summary>Off uses the legacy launch paths. Prefer allows a user to authorize a one-shot
/// launch outside the sandbox. Require accepts only sandboxed launches.</summary>
internal enum ProcessSandboxMode
{
    Off,
    Prefer,
    Require
}

/// <summary>A refusal, a command that needs approval, or the argv and environment ready to
/// launch. The process owner must release any temporary directory attached to its plan.</summary>
internal abstract record ProcessLaunchPlan
{
    internal static ProcessLaunchPlan Denied(string reason)
    {
        return new DeniedPlan(reason);
    }

    internal static ProcessLaunchPlan Launch(
        IReadOnlyList<string> argv,
        IReadOnlyDictionary<string, string?> environment,
        bool sandboxed,
        string? temporaryDirectory)
    {
        return new LaunchPlan(argv, environment, sandboxed, temporaryDirectory);
    }

    internal sealed record DeniedPlan(string Reason) : ProcessLaunchPlan;

    internal sealed record ApprovalRequiredPlan(string Reason, LaunchPlan Candidate) : ProcessLaunchPlan;

    internal sealed record LaunchPlan(
        IReadOnlyList<string> Argv,
        IReadOnlyDictionary<string, string?> Environment,
        bool Sandboxed,
        string? TemporaryDirectory) : ProcessLaunchPlan
    {
        internal PolicyProcessSandboxPolicy.SandboxProfile? Profile { get; init; }

        internal string? SandboxRevision { get; init; }

        internal bool AllowsTerminalInput { get; init; } = true;

        internal bool RequiresLiveLauncherThread => OperatingSystem.IsLinux() && Sandboxed;

        internal void ReleaseTemporaryDirectory() => DeleteTemporaryDirectory(TemporaryDirectory);
    }

    internal static void DeleteTemporaryDirectory(string? path)
    {
        if (path is null) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A retained file must not fail an otherwise settled launch.
        }
    }
}

/// <summary>The live sandbox posture reported by management and status surfaces: the
/// configured mode, whether this platform and installation have a native launcher, and a
/// human-readable reason when they do not.</summary>
/// <param name="Mode">The active enforcement mode.</param>
/// <param name="LauncherAvailable">Whether a native OS sandbox launcher was found.</param>
/// <param name="Launcher">The launcher path when one was found.</param>
/// <param name="Detail">Why a launcher is missing, or the launcher that will be used.</param>
internal sealed record ProcessSandboxStatus(
    string Mode,
    bool LauncherAvailable,
    string? Launcher,
    string Detail)
{
    /// <summary>The baseline filesystem read mode (allowlist or host-read).</summary>
    internal string ReadMode { get; init; } = string.Empty;

    /// <summary>The writable roots include the workspace, mounted projects, macOS
    /// <c>/tmp</c> and opt-in build caches. These roots are eligible under writable presets. The
    /// effective policy still decides each launch (a Read-Only preset grants none of them).
    /// The per-spawn temporary directory is deliberately omitted: it is an ephemeral launch
    /// detail, not a configured root.</summary>
    internal IReadOnlyList<string> WritableRoots { get; init; } = [];

    /// <summary>The protected paths sandboxed processes may not read.</summary>
    internal IReadOnlyList<string> ProtectedReadPaths { get; init; } = [];
}

/// <summary>Plans an Agent-controlled launch from the owning session's effective policy.</summary>
internal interface IProcessSandboxPolicy
{
    /// <summary>Captures current launch rules for comparison with running terminals.</summary>
    SandboxSnapshot? CaptureSnapshot(EffectivePolicy policy, AgentSessionId sessionId) => null;

    ProcessLaunchPlan Plan(
        EffectivePolicy policy,
        string executable,
        IReadOnlyList<string> arguments,
        bool outsideSandbox = false,
        string? workingDirectory = null,
        bool hasTerminal = false,
        AgentSessionId? sessionId = null);

    /// <summary>The launcher availability and mode this policy enforces; a management surface
    /// reports it instead of leaving a launch failure opaque.</summary>
    ProcessSandboxStatus GetStatus(AgentSessionId? sessionId = null, string? workspaceRoot = null);
}
