using System.Runtime.InteropServices;
using System.Text;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Processes;

/// <summary>Startup-fixed protection paths for <see cref="PolicyProcessSandboxPolicy" />.</summary>
internal sealed record ProcessSandboxHostOptions(
    IReadOnlyList<string> ProtectedPaths,
    IReadOnlyList<string> OptionalProtectedPaths);

/// <summary>Applies run rules and derives the platform sandbox from the same effective policy.
/// A launch that needs sandbox bypass is returned as a pending approval, never a launch plan.</summary>
internal sealed partial class PolicyProcessSandboxPolicy : IProcessSandboxPolicy
{
    internal sealed record Settings(ProcessSandboxMode Mode, MaieuticsProcessSandboxReadMode ReadMode,
        Func<string?> ResolveBubblewrap, IReadOnlyList<string> BuildCachePaths);

    private readonly IMaieuticsRuntimeConfiguration? _configuration;
    private readonly Settings? _fixedSettings;

    private Settings CurrentSettings()
    {
        if (_configuration is not { } configuration)
            return _fixedSettings ?? throw new InvalidOperationException("Sandbox settings are not initialized.");

        var options = configuration.ProcessSandboxOptions;
        var launcher = options.BubblewrapPath;
        var mode = options.Mode switch
        {
            MaieuticsProcessSandboxMode.Prefer => ProcessSandboxMode.Prefer,
            MaieuticsProcessSandboxMode.Require => ProcessSandboxMode.Require,
            _ => ProcessSandboxMode.Off
        };
        return new Settings(
            mode,
            options.ReadMode,
            () => LocateBubblewrap(launcher),
            options.BuildCachePaths
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .Select(Path.GetFullPath)
                .ToArray());
    }

    private readonly Func<string?> _locateSeatbelt;
    private readonly Func<string> _createTemporaryDirectory;
    private readonly IReadOnlyList<string> _protectedPaths;
    private readonly IReadOnlyList<string> _optionalProtectedPaths;
    private readonly Func<AgentSessionId?, string?, IReadOnlyList<string>>? _trustedProjectRoots;
    private readonly Func<AgentSessionId?, string?, string?>? _workspaceRoot;
    private readonly Func<AgentSessionId?, string?, EffectivePolicy?>? _statusPolicy;

    public PolicyProcessSandboxPolicy(
        ProcessSandboxHostOptions hostOptions,
        IMaieuticsRuntimeConfiguration configuration,
        SessionWorkspaceRouter workspaces,
        PermissionPolicyAcquirer permissions,
        ITempRootPath tempRoot)
    {
        ArgumentNullException.ThrowIfNull(tempRoot);
        _configuration = configuration;
        _protectedPaths = hostOptions.ProtectedPaths.Select(Path.GetFullPath).ToArray();
        _optionalProtectedPaths = hostOptions.OptionalProtectedPaths;
        _locateSeatbelt = LocateSeatbelt;
        _createTemporaryDirectory = () => ApplicationPaths.CreateTempSubdirectory(tempRoot, "maieutics-spawn-");

        Workspace? ResolveWorkspace(AgentSessionId? sessionId, string? explicitRoot)
        {
            if (!string.IsNullOrWhiteSpace(explicitRoot))
                return workspaces.Registry.TryGetByPath(explicitRoot);
            if (sessionId is { } addressed)
                _ = workspaces.TryResolveValidatedWorkspaceRoot(addressed);
            return workspaces.TryResolve(sessionId);
        }

        _trustedProjectRoots = (sessionId, explicitRoot) => ResolveWorkspace(sessionId, explicitRoot) is { } workspace
            ? WorkspacePermissionSurface.MountedProjectRoots(workspace.Capture())
            : [];
        _workspaceRoot = (sessionId, explicitRoot) => ResolveWorkspace(sessionId, explicitRoot)?.Capture().RootPath;
        _statusPolicy = (sessionId, explicitRoot) =>
        {
            var workspace = ResolveWorkspace(sessionId, explicitRoot)?.Capture();
            var effectiveSession = string.IsNullOrWhiteSpace(explicitRoot) ? sessionId : null;
            return workspace is null ? null : permissions.AcquireProcess(workspace, effectiveSession);
        };
    }

    internal PolicyProcessSandboxPolicy(
        ProcessSandboxMode mode,
        Func<string?>? locateSeatbelt = null,
        Func<string?>? locateBubblewrap = null,
        Func<string>? createTemporaryDirectory = null,
        string? bubblewrapPath = null,
        MaieuticsProcessSandboxReadMode readMode = MaieuticsProcessSandboxReadMode.Allowlist,
        IReadOnlyList<string>? protectedPaths = null,
        IReadOnlyList<string>? optionalProtectedPaths = null,
        Func<IReadOnlyList<string>>? trustedProjectRoots = null,
        IReadOnlyList<string>? buildCachePaths = null,
        Func<string?>? workspaceRoot = null,
        ITempRootPath? tempRoot = null)
    {
        _protectedPaths = protectedPaths?.Select(Path.GetFullPath).ToArray() ?? [];
        _optionalProtectedPaths = optionalProtectedPaths ?? [];
        _locateSeatbelt = locateSeatbelt ?? LocateSeatbelt;
        _createTemporaryDirectory = createTemporaryDirectory ?? (tempRoot is not null
            ? () => ApplicationPaths.CreateTempSubdirectory(tempRoot, "maieutics-spawn-")
            : () => throw new InvalidOperationException(
                "PolicyProcessSandboxPolicy requires either createTemporaryDirectory or ITempRootPath."));
        _trustedProjectRoots = trustedProjectRoots is null ? null : (_, _) => trustedProjectRoots();
        _workspaceRoot = workspaceRoot is null ? null : (_, _) => workspaceRoot();
        _fixedSettings = new Settings(mode, readMode, locateBubblewrap ?? (() => LocateBubblewrap(bubblewrapPath)), buildCachePaths?
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToArray() ?? []);
    }

    private string? ResolveLauncher(Settings settings) => OperatingSystem.IsMacOS() ? _locateSeatbelt() :
        OperatingSystem.IsLinux() ? settings.ResolveBubblewrap() : null;

    public SandboxSnapshot CaptureSnapshot(EffectivePolicy policy, AgentSessionId sessionId)
    {
        var settings = CurrentSettings();
        if (settings.Mode == ProcessSandboxMode.Off) return SandboxSnapshot.Disabled;
        if (ResolveLauncher(settings) is null)
            return new SandboxSnapshot($"unavailable-{settings.Mode}",
                DescribeLauncher(settings.Mode, null, OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(),
                    OperatingSystem.IsWindows(), ReadKernelSetting), [], CanCompareTerminals: false);
        if (policy.For(PermissionKind.Read).DenyAll) return SandboxSnapshot.Blocked;
        return SandboxSnapshot.Capture(settings, policy);
    }

    public ProcessSandboxStatus GetStatus(AgentSessionId? sessionId = null, string? workspaceRoot = null)
    {
        var settings = CurrentSettings();
        var launcher = ResolveLauncher(settings);
        var detail = DescribeLauncher(settings.Mode, launcher, OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(),
            OperatingSystem.IsWindows(), ReadKernelSetting);
        var writableRoots = new List<string>();
        if (_workspaceRoot?.Invoke(sessionId, workspaceRoot) is { Length: > 0 } resolvedWorkspaceRoot)
            writableRoots.Add(resolvedWorkspaceRoot);
        writableRoots.AddRange(WorkspacePermissionSurface.SystemTempPaths());
        if (_trustedProjectRoots?.Invoke(sessionId, workspaceRoot) is { } projects) writableRoots.AddRange(projects);
        writableRoots.AddRange(settings.BuildCachePaths.Where(Directory.Exists));
        EffectivePolicy? effective = null;
        try { effective = _statusPolicy?.Invoke(sessionId, workspaceRoot); }
        catch (Exception exception) when (exception is PermissionException or IOException or UnauthorizedAccessException)
        {
            writableRoots.Clear();
            detail = $"{detail} {exception.Message}";
        }
        if (effective is not null)
        {
            writableRoots.Clear();
            var write = effective.For(PermissionKind.Write);
            if (!write.DenyAll && (write.AllowAll || write.Allow.Count > 0))
                writableRoots.AddRange(write.Allow.Concat(settings.BuildCachePaths.Where(Directory.Exists))
                    .Where(path => !write.Deny.Any(denied => PermissionMatching.MatchesPath(denied, path))));
        }
        var protectedPaths = _protectedPaths
            .Concat(_optionalProtectedPaths)
            .Concat(effective?.For(PermissionKind.Read).Deny ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new ProcessSandboxStatus(settings.Mode.ToString(), launcher is not null, launcher, detail)
        {
            ReadMode = settings.ReadMode.ToString(),
            WritableRoots = writableRoots.Distinct(StringComparer.Ordinal).ToArray(),
            ProtectedReadPaths = protectedPaths
        };
    }

    private static string? ReadKernelSetting(string name)
    {
        try { return File.ReadAllText("/proc/sys/" + name).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static string DescribeLauncher(ProcessSandboxMode mode, string? launcher, bool macOs, bool linux,
        bool windows, Func<string, string?> read)
    {
        if (mode == ProcessSandboxMode.Off) return "OS process sandboxing is disabled by configuration.";
        if (launcher is null)
        {
            var cause = windows ? "No native OS sandbox launcher exists on Windows."
                : linux ? "The Bubblewrap sandbox launcher is unavailable."
                : macOs ? "The Seatbelt sandbox launcher (sandbox-exec) is unavailable."
                : "This platform has no supported OS sandbox launcher.";
            return cause + (mode == ProcessSandboxMode.Require
                ? " Require blocks process launches."
                : " Prefer requires approval for eligible launches outside the sandbox. Explicit denials still apply.");
        }

        var detail = $"Configured sandbox launcher: {launcher}.";
        if (!linux) return detail;
        if (read("user/max_user_namespaces") == "0" || read("kernel/unprivileged_userns_clone") == "0")
            detail += " Kernel user namespace restrictions may prevent Bubblewrap from starting.";
        if (read("kernel/apparmor_restrict_unprivileged_userns") == "1")
            detail += " AppArmor restricts unprivileged user namespaces. Bubblewrap needs a permitted profile.";
        return detail;
    }

    public ProcessLaunchPlan Plan(
        EffectivePolicy policy,
        string executable,
        IReadOnlyList<string> arguments,
        bool outsideSandbox = false,
        string? workingDirectory = null,
        bool hasTerminal = false,
        AgentSessionId? sessionId = null)
    {
        var settings = CurrentSettings();
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(arguments);

        if (!RunGrant.Allows(policy, executable))
            return ProcessLaunchPlan.Denied(
                $"The executable '{executable}' is not permitted by the session's run policy.");

        if (outsideSandbox && settings.Mode == ProcessSandboxMode.Require)
            return ProcessLaunchPlan.Denied("The process sandbox is required by configuration.");

        var runDenials = policy.For(PermissionKind.Run).Deny;
        if (runDenials.Count != 0)
        {
            // A launcher can otherwise search PATH differently from the spelling checked
            // above. Launch the checked absolute path whenever an explicit denial applies.
            var environment = ProcessEnvironment.Capture(policy);
            var resolved = ProcessExecutable.Resolve(executable, workingDirectory, environment);
            if (resolved is null)
                return ProcessLaunchPlan.Denied(
                    $"The executable '{executable}' could not be verified against the session's run policy.");
            if (IsDeniedExecutable(runDenials, resolved, workingDirectory, environment))
                return ProcessLaunchPlan.Denied(
                    $"The executable '{executable}' is not permitted by the session's run policy.");
            executable = resolved;
        }

        if (settings.Mode == ProcessSandboxMode.Off)
            return Unwrapped(policy, executable, arguments);

        if (outsideSandbox)
            return RequestBypass(policy, executable, arguments, workingDirectory,
                "The caller requested execution outside the process sandbox.");

        var launcher = ResolveLauncher(settings);
        if (launcher is null)
        {
            var reason = DescribeLauncher(settings.Mode, null, OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(),
                OperatingSystem.IsWindows(), ReadKernelSetting);
            return settings.Mode == ProcessSandboxMode.Require
                ? ProcessLaunchPlan.Denied(reason)
                : RequestBypass(policy, executable, arguments, workingDirectory, reason);
        }

        if (policy.For(PermissionKind.Read).DenyAll)
            return ProcessLaunchPlan.Denied(
                "The process sandbox cannot launch a process when the policy denies all filesystem reads.");

        string? temporaryDirectory = null;
        try
        {
            temporaryDirectory = _createTemporaryDirectory();
            var profile = Classify(policy, executable, arguments, temporaryDirectory, workingDirectory,
                settings.ReadMode == MaieuticsProcessSandboxReadMode.HostRead, _protectedPaths, _optionalProtectedPaths,
                _trustedProjectRoots?.Invoke(sessionId, null), settings.BuildCachePaths);
            var argv = OperatingSystem.IsMacOS()
                ? RenderSeatbelt(launcher, profile, executable, arguments, hasTerminal)
                : RenderLinuxLaunch(launcher, profile, executable, arguments, temporaryDirectory);
            return new ProcessLaunchPlan.LaunchPlan(
                argv, ProcessEnvironment.CaptureSandbox(policy, temporaryDirectory, hasTerminal),
                true, temporaryDirectory)
            {
                Profile = profile,
                SandboxRevision = hasTerminal ? SandboxSnapshot.Capture(settings, policy).Revision : null
            };
        }
        catch (Exception exception) when (exception is NotSupportedException or IOException or UnauthorizedAccessException or PermissionException)
        {
            ProcessLaunchPlan.DeleteTemporaryDirectory(temporaryDirectory);
            return ProcessLaunchPlan.Denied(exception.Message);
        }
    }

    private static ProcessLaunchPlan RequestBypass(
        EffectivePolicy policy, string executable, IReadOnlyList<string> arguments,
        string? workingDirectory, string reason)
    {
        if (HasExplicitDenials(policy, PermissionKind.Read) ||
            HasExplicitDenials(policy, PermissionKind.Write) ||
            HasExplicitDenials(policy, PermissionKind.Net) ||
            HasExplicitDenials(policy, PermissionKind.UnixSocket) ||
            HasExplicitDenials(policy, PermissionKind.MachLookup))
            return ProcessLaunchPlan.Denied(
                "The process cannot run outside the sandbox because it would drop explicit access denials.");

        var environment = ProcessEnvironment.Capture(policy);
        var resolved = ProcessExecutable.Resolve(executable, workingDirectory, environment);
        if (resolved is null)
            return ProcessLaunchPlan.Denied($"The executable '{executable}' could not be resolved for approval.");

        if (IsDeniedExecutable(policy.For(PermissionKind.Run).Deny, resolved, workingDirectory, environment))
            return ProcessLaunchPlan.Denied(
                $"The executable '{resolved}' is not permitted by the session's run policy.");

        var launch = new ProcessLaunchPlan.LaunchPlan([resolved, .. arguments], environment, false, null);
        return new ProcessLaunchPlan.ApprovalRequiredPlan(reason, launch);
    }

    private static bool HasDenials(PermissionKindRules rules) => rules.DenyAll || rules.Deny.Count > 0;

    internal static bool HasExplicitDenials(EffectivePolicy policy, PermissionKind kind)
    {
        if (policy.Contributions.Count == 0)
            return HasDenials(policy.For(kind));

        foreach (var layer in policy.Contributions)
        {
            if (layer.PluginProfile is not null) continue;
            if (layer.Kinds.TryGetValue(kind, out var rules) && HasDenials(rules))
                return true;
        }
        return false;
    }

    private static bool IsDeniedExecutable(
        IReadOnlyList<string> denials,
        string executable,
        string? workingDirectory,
        IReadOnlyDictionary<string, string?> environment)
    {
        if (denials.Count == 0) return false;
        if (PermissionMatching.MatchesAny(PermissionKind.Run, denials, executable)) return true;
        if (ProcessExecutable.ResolvePhysicalPath(executable) is not { } physical) return true;
        if (PermissionMatching.MatchesAny(PermissionKind.Run, denials, physical)) return true;

        foreach (var denial in denials)
        {
            var path = ProcessExecutable.IsBareName(denial)
                ? ProcessExecutable.Resolve(denial, workingDirectory, environment)
                : Path.IsPathFullyQualified(denial) ? denial : null;
            if (path is not null &&
                (PermissionMatching.MatchesPath(path, executable) ||
                 ProcessExecutable.ResolvePhysicalPath(path) is { } target && PermissionMatching.MatchesPath(target, physical)))
                return true;
        }

        return false;
    }

    private static ProcessLaunchPlan.LaunchPlan Unwrapped(
        EffectivePolicy policy, string executable, IReadOnlyList<string> arguments) =>
        new([executable, .. arguments], ProcessEnvironment.Capture(policy), false, null);

    /// <summary>Derives the launch scope from the session policy and the private temporary
    /// directory. Explicit read and write denials override grants. Networking requires an
    /// unrestricted grant.</summary>
    internal static SandboxProfile Classify(
        EffectivePolicy policy,
        string executable,
        IReadOnlyList<string> arguments,
        string? sandboxedTemporaryDirectory = null,
        string? trustedWorkspaceRoot = null,
        bool hostRead = false,
        IReadOnlyList<string>? protectedPaths = null,
        IReadOnlyList<string>? optionalProtectedPaths = null,
        IReadOnlyList<string>? trustedProjectRoots = null,
        IReadOnlyList<string>? buildCachePaths = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var read = policy.For(PermissionKind.Read);
        var write = policy.For(PermissionKind.Write);
        var net = policy.For(PermissionKind.Net);

        var writable = new List<string>(write.Allow.Count + 1);
        var system = new List<string>(SystemReadOnlyPaths());
        if (!write.DenyAll) writable.AddRange(write.Allow);
        if (!write.DenyAll && sandboxedTemporaryDirectory is not null)
        {
            writable.Add(sandboxedTemporaryDirectory);
            system.Add(sandboxedTemporaryDirectory);
        }

        var trusted = new List<string>(system);

        // Opt-in build caches are kernel configuration, not cell output: an existing directory
        // joins the writable set so a sandboxed build can populate NuGet/npm/Deno/Cargo caches.
        // The active preset must already grant some write (Workspace-Write/Full-Access); a
        // Read-Only baseline carries no write grant, so caches stay out of that sandbox.
        if (!write.DenyAll && (write.AllowAll || write.Allow.Count > 0) && buildCachePaths is not null)
        {
            foreach (var cache in buildCachePaths)
            {
                if (!Directory.Exists(cache)) continue;
                writable.Add(cache);
                system.Add(cache);
                trusted.Add(cache);
            }
        }

        // A plugin may protect an optional cache file. An explicit user denial of
        // the same file still requires a mask, even when the file is missing.
        string[] OptionalDenials(PermissionKind kind) => policy.Contributions
            .Where(layer => layer.PluginProfile is not null)
            .SelectMany(layer => layer.Kinds.GetValueOrDefault(kind)?.Deny ?? [])
            .Except(policy.Contributions.Where(layer => layer.PluginProfile is null)
                .SelectMany(layer => layer.Kinds.GetValueOrDefault(kind)?.Deny ?? []), StringComparer.Ordinal)
            .ToArray();
        var profileReadDenials = OptionalDenials(PermissionKind.Read);
        var profileWriteDenials = OptionalDenials(PermissionKind.Write);

        // The kernel-fixed workspace root is trusted: its spelling is chosen by the kernel
        // (not by anything a cell can plant), so it resolves without the steering guard —
        // which exists for policy-derived paths whose trees the cell can populate.
        if (trustedWorkspaceRoot is not null)
        {
            system.Add(trustedWorkspaceRoot);
            trusted.Add(trustedWorkspaceRoot);
        }

        // Registered project roots and system temp roots are kernel-owned targets like the
        // workspace root: trusting their spelling keeps a symlinked ancestor (macOS
        // /var -> /private/var) from silently dropping the baseline grant.
        if (trustedProjectRoots is not null) trusted.AddRange(trustedProjectRoots);
        trusted.AddRange(WorkspacePermissionSurface.SystemTempPaths());

        // Fail-closed network switch: only an unqualified grant turns the network on; any
        // denial at all (host allowlists are not expressible in a launch profile) keeps it off.
        var networkAllowed = net is { AllowAll: true, DenyAll: false, Deny.Count: 0 };

        hostRead |= read.AllowAll;
        return new SandboxProfile(
            ReadOnlyPaths: [.. read.Allow, .. system],
            WritablePaths: writable,
            ReadDeniedPaths: [.. read.Deny.Except(profileReadDenials), .. protectedPaths ?? []],
            TrustedPaths: trusted,
            NetworkAllowed: networkAllowed,
            WriteDeniedPaths: write.Deny.Except(profileWriteDenials).ToArray(),
            HostRead: hostRead,
            OptionalProtectedPaths: [.. optionalProtectedPaths ?? [], .. profileReadDenials],
            PrivateTempDirectory: sandboxedTemporaryDirectory,
            OptionalWriteDeniedPaths: profileWriteDenials,
            UnixSocket: policy.Kinds.GetValueOrDefault(PermissionKind.UnixSocket),
            MachLookup: policy.Kinds.GetValueOrDefault(PermissionKind.MachLookup));
    }

    /// <summary>The read-only basics every spawned tool needs on its platform: the system
    /// binaries, libraries, and the common toolchain install prefixes (Homebrew, /usr/local)
    /// — a sandbox that cannot exec the machine's git is not a usable default — plus the Deno
    /// cache so interpreters spawned from a cell resolve their module graph.</summary>
    private static IEnumerable<string> SystemReadOnlyPaths()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/bin";
            yield return "/usr/bin";
            yield return "/usr/lib";
            yield return "/System/Library";
            yield return "/System/Cryptexes";
            yield return "/etc";
            yield return "/private/etc";
            yield return "/private/var/db/timezone";
            yield return "/usr/share/locale";
            yield return "/usr/share/firmlinks";
            yield return "/Library/Ruby";
            // Apple's tool launchers check the installed license and load developer frameworks
            // even when looking up a tool without building a project.
            yield return "/Library/Preferences/com.apple.dt.Xcode.plist";
            yield return "/Library/Apple/System/Library/PrivateFrameworks";
            yield return "/Library/Developer/PrivateFrameworks";
            yield return "/Library/Developer/CommandLineTools";
            yield return "/Library/Developer/Toolchains";
            yield return "/Applications/Xcode.app/Contents";
            yield return "/var/select";
            // readlink can be checked against the link itself under /var's physical parent.
            yield return "/var/db/xcode_select_link";
            const string developerLink = "/private/var/db/xcode_select_link";
            yield return developerLink;
            // xcrun needs Info.plist and frameworks beside Contents/Developer.
            if (ResolveRealPath(developerLink) is { } developer &&
                developer.EndsWith(".app/Contents/Developer", StringComparison.Ordinal))
                yield return Path.GetDirectoryName(developer) ?? developer;
            yield return "/opt/homebrew";
            yield return "/usr/local";
        }
        else if (OperatingSystem.IsLinux())
        {
            // Merged-/usr systems expose /bin and /lib* through symlinks. Keep the
            // loader, libraries, binaries, and their data together in the read-only base.
            yield return "/usr";
            yield return "/bin";
            yield return "/sbin";
            yield return "/lib";
            yield return "/lib64";
            yield return "/etc";
        }

        var denoDir = Environment.GetEnvironmentVariable("DENO_DIR");
        if (denoDir is { Length: > 0 } && Path.IsPathRooted(denoDir)) yield return denoDir;
    }

    /// <summary>seatbelt invocation: the profile is a single <c>-p</c> argument, so the
    /// requested argv rides positionally after <c>--</c> with no quoting ambiguity.</summary>
    internal static IReadOnlyList<string> RenderSeatbelt(
        string launcher,
        SandboxProfile profile,
        string executable,
        IReadOnlyList<string> arguments,
        bool hasTerminal = false)
    {
        return [launcher, "-p", BuildSeatbeltProfile(profile, hasTerminal), "--", executable, .. arguments];
    }

    /// <summary>The seatbelt profile for one spawn scope: every path walk stats the root, so
    /// the root directory is always readable; the granted paths and the system basics are
    /// read-only; the writable set carries both read and write (a tool that writes a file must
    /// be able to read it back); the policy's read/write denials render as explicit deny rules
    /// (SBPL deny takes precedence over allow); and the network is fully denied unless the
    /// policy grants it. TTY job-control operations are available to PTY launches.</summary>
    internal static string BuildSeatbeltProfile(SandboxProfile profile, bool hasTerminal = false)
    {
        var trusted = new HashSet<string>(profile.TrustedPaths, StringComparer.Ordinal);
        var builder = new StringBuilder("(version 1)");
        // Git treats EPERM on optional configuration probes as fatal. Report EACCES for
        // ungranted reads, before rendering grants and explicit policy denials.
        if (!profile.HostRead) builder.Append("(deny file-read* (with errno 13))");
        builder.Append(
            "(allow file-read* (literal \"/\"))" +
            "(allow file-read* (subpath \"/dev\") (literal \"/dev\"))" +
            "(allow file-write-data (literal \"/dev/null\"))");
        builder.Append("(allow sysctl-read)");
        if (profile.HostRead) builder.Append("(allow file-read*)");
        var mach = profile.MachLookup ?? WorkspacePermissionSurface.DefaultMachLookup;
        if (mach.DenyAll) builder.Append("(deny mach-lookup)");
        else
        {
            if (mach.AllowAll) builder.Append("(allow mach-lookup)");
            foreach (var name in mach.Allow.Except(mach.Deny, StringComparer.Ordinal))
                builder.Append("(allow mach-lookup (global-name \"").Append(EscapeProfileLiteral(name)).Append("\"))");
            foreach (var name in mach.Deny.Distinct(StringComparer.Ordinal))
                builder.Append("(deny mach-lookup (global-name \"").Append(EscapeProfileLiteral(name)).Append("\"))");
        }
        if (hasTerminal)
            builder.Append("(allow file-ioctl (literal \"/dev/tty\") (regex #\"^/dev/ttys[0-9]+$\"))");
        foreach (var path in profile.ReadOnlyPaths.Distinct(StringComparer.Ordinal))
            AppendPathGrant(builder, path, writable: false, trusted.Contains(path));
        foreach (var path in profile.WritablePaths.Distinct(StringComparer.Ordinal))
            AppendPathGrant(builder, path, writable: true, trusted.Contains(path));
        builder.Append(profile.NetworkAllowed
            ? "(allow network*)"
            : "(deny network*)");
        var sockets = profile.UnixSocket ?? PermissionKindRules.Empty;
        if (profile.NetworkAllowed || sockets.DenyAll)
            builder.Append("(deny network* (local unix-socket))(deny network-outbound (remote unix-socket))");
        if (!sockets.DenyAll)
        {
            if (sockets.AllowAll)
                builder.Append("(allow network* (local unix-socket))(allow network-outbound (remote unix-socket))");
            if (profile.UnixSocket is null && profile.PrivateTempDirectory is { } temp && profile.WritablePaths.Contains(temp))
                AppendUnixSocketRule(builder, temp, true, true);
            foreach (var path in sockets.Allow.Distinct(StringComparer.Ordinal)) Socket(path, true);
            foreach (var path in sockets.Deny.Distinct(StringComparer.Ordinal)) Socket(path, false);
        }
        builder.Append("(allow process-exec*)(allow process-fork)");
        foreach (var path in profile.ReadDeniedPaths.Concat(profile.OptionalProtectedPaths ?? []).Distinct(StringComparer.Ordinal))
            AppendDenial(path, "file-read*", "file-write*");
        foreach (var path in (profile.WriteDeniedPaths ?? [])
                     .Concat(profile.OptionalWriteDeniedPaths ?? [])
                     .Distinct(StringComparer.Ordinal))
            AppendDenial(path, "file-write*");

        return builder.ToString();

        void Socket(string path, bool allow)
        {
            if (path == "${var.tempDir}")
            {
                if (profile.PrivateTempDirectory is not { Length: > 0 } privateTemp) return;
                if (allow && !profile.WritablePaths.Contains(privateTemp)) return;
                AppendUnixSocketRule(builder, privateTemp, allow, true);
                return;
            }
            AppendUnixSocketRule(builder, path, allow, false);
        }

        void AppendDenial(string path, params string[] operations)
        {
            var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // Keep both spellings, including when an existing ancestor is a symlink but
            // the leaf does not exist yet.
            var physical = ResolveRealPath(lexical) ?? ResolveMissingSandboxPath(lexical);
            var spellings = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in new[] { lexical, physical })
            {
                spellings.Add(name);
                if (MacTempAlias(name) is { } alias) spellings.Add(alias);
                if (OperatingSystem.IsMacOS() && name == "/private") spellings.Add("/tmp");
            }
            foreach (var spelling in spellings)
            {
                var literal = EscapeProfileLiteral(spelling);
                foreach (var operation in operations)
                    builder.Append("(deny ").Append(operation).Append(" (subpath \"").Append(literal)
                        .Append("\") (literal \"").Append(literal).Append("\"))");
            }
        }
    }

    private static void AppendUnixSocketRule(StringBuilder builder, string path, bool allow, bool isPrivate)
    {
        var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var physical = ResolveRealPath(lexical) ?? ResolveMissingSandboxPath(lexical);
        if (allow && !isPrivate && lexical != physical && MacSystemAlias(lexical) != physical)
            throw new NotSupportedException("A Unix socket grant cannot follow a symbolic link.");
        var action = allow ? "(allow " : "(deny ";
        var spellings = new HashSet<string>(StringComparer.Ordinal) { lexical, physical };
        if (MacSystemAlias(lexical) is { } lexicalAlias) spellings.Add(lexicalAlias);
        if (MacSystemAlias(physical) is { } physicalAlias) spellings.Add(physicalAlias);
        foreach (var spelling in spellings)
        {
            var literal = EscapeProfileLiteral(spelling);
            builder.Append(action).Append("network-bind (local unix-socket (subpath \"").Append(literal).Append("\")))")
                .Append(action).Append("network-inbound (local unix-socket (subpath \"").Append(literal).Append("\")))")
                .Append(action).Append("network-outbound (remote unix-socket (subpath \"").Append(literal).Append("\")))")
                .Append(action).Append("network-outbound (remote unix-socket (literal \"").Append(literal).Append("\")))");
        }
    }

    private static string? MacSystemAlias(string path)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        if (MacTempAlias(path) is { } tempAlias) return tempAlias;
        if (SandboxContains("/var", path)) return "/private" + path;
        if (SandboxContains("/private/var", path)) return path["/private".Length..];
        return null;
    }

    private static string? MacTempAlias(string path)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        if (SandboxContains("/tmp", path)) return "/private" + path;
        if (SandboxContains("/private/tmp", path)) return path["/private".Length..];
        return null;
    }

    /// <summary>One granted path, in both of its spellings: the lexical path as the process
    /// writes it and the realpath the OS walk resolves to (seatbelt's write matching follows
    /// the process's own spelling — a write phrased through a symlink is denied by a grant
    /// phrased resolved-only, and vice versa). Each spelling carries metadata on every
    /// ancestor, the read grant, and — for writable paths — the write grant beside it. A
    /// policy-derived grant whose realpath escapes the spelling it was granted by is dropped:
    /// a symlink planted on the granted path cannot steer the grant to its target.
    /// Kernel-owned paths (<paramref name="trusted" />) resolve without the guard.</summary>
    private static void AppendPathGrant(StringBuilder builder, string path, bool writable, bool trusted)
    {
        var lexical = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var alias = MacTempAlias(lexical);
        if (alias is not null)
        {
            // Only the system prefix may change. Resolve the existing parent even for a future leaf.
            var expected = SandboxContains("/tmp", lexical) ? alias : lexical;
            var physical = ResolveRealPath(lexical) ?? ResolveMissingSandboxPath(lexical);
            if (string.Equals(physical, expected, StringComparison.Ordinal))
            {
                AppendSpellingGrant(builder, lexical, writable);
                AppendSpellingGrant(builder, alias, writable);
                return;
            }

            if (!trusted) return;
        }

        var resolved = ResolveRealPath(path) ?? lexical;
        if (!trusted &&
            !string.Equals(resolved, lexical, StringComparison.Ordinal) &&
            !resolved.StartsWith(lexical + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return;

        foreach (var spelling in new[] { lexical, resolved }.Distinct(StringComparer.Ordinal))
            AppendSpellingGrant(builder, spelling, writable);
    }

    private static void AppendSpellingGrant(StringBuilder builder, string path, bool writable)
    {
        foreach (var ancestor in Ancestors(path))
            builder.Append("(allow file-read-metadata (literal \"").Append(EscapeProfileLiteral(ancestor)).Append("\"))");
        var literal = EscapeProfileLiteral(path);
        builder.Append("(allow file-read* (subpath \"").Append(literal).Append("\") (literal \"").Append(literal).Append("\"))");
        if (writable)
            builder.Append("(allow file-write* (subpath \"").Append(literal).Append("\") (literal \"").Append(literal).Append("\"))");
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        var current = path;
        while (current.Length > 1)
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent == current) yield break;
            yield return parent;
            current = parent;
        }
    }

    /// <summary>Escapes a path for use inside an SBPL string literal.</summary>
    private static string EscapeProfileLiteral(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    internal static string? ResolveRealPath(string path)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return null;
        try
        {
            // The caller-owned buffer keeps realpath from allocating: the marshaled byte[] is
            // pinned for the call and the answer is copied out of it.
            var buffer = new byte[4096];
            var resolved = RealPath(path, buffer);
            if (resolved == IntPtr.Zero) return null;
            var terminator = Array.IndexOf(buffer, (byte)0);
            return Encoding.UTF8.GetString(buffer, 0, terminator < 0 ? buffer.Length : terminator);
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "realpath")]
    private static extern IntPtr RealPath(string path, byte[] resolved);

    // The wrapper enforces the boundary, so a writable workspace or a relative PATH
    // entry must never supply it. Use the platform's system installation paths.
    private static string? LocateSeatbelt() =>
        new[] { "/usr/bin/sandbox-exec", "/usr/sbin/sandbox-exec" }.FirstOrDefault(File.Exists);

    internal static string? LocateBubblewrap(string? configuredPath) =>
        configuredPath is not null
            ? File.Exists(configuredPath) ? configuredPath : null
            : new[]
            {
                "/usr/bin/bwrap", "/usr/local/bin/bwrap", "/bin/bwrap",
                "/run/current-system/sw/bin/bwrap", "/nix/var/nix/profiles/default/bin/bwrap"
            }.FirstOrDefault(File.Exists);

    /// <summary>The filesystem and network scope one sandbox enforces; the platform renderers
    /// are the only consumers. <see cref="TrustedPaths" /> names the kernel-owned entries (the
    /// system basics, the per-spawn temporary directory, and the registered project roots): they
    /// resolve without the steering guard, which exists for policy-derived paths whose trees the
    /// cell can populate.</summary>
    internal sealed record SandboxProfile(
        IReadOnlyList<string> ReadOnlyPaths,
        IReadOnlyList<string> WritablePaths,
        IReadOnlyList<string> ReadDeniedPaths,
        IReadOnlyList<string> TrustedPaths,
        bool NetworkAllowed,
        IReadOnlyList<string>? WriteDeniedPaths = null,
        bool HostRead = false,
        IReadOnlyList<string>? OptionalProtectedPaths = null,
        string? PrivateTempDirectory = null,
        IReadOnlyList<string>? OptionalWriteDeniedPaths = null,
        PermissionKindRules? UnixSocket = null,
        PermissionKindRules? MachLookup = null);
}
