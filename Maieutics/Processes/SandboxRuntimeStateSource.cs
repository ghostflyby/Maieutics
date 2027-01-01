using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Processes;

/// <summary>Only validated profile names and host-generated terminal IDs enter the notice.
/// Paths and environment values are compared locally.</summary>
internal sealed class SandboxRuntimeStateSource(
    SessionWorkspaceRouter workspaces,
    PermissionPolicyAcquirer acquirer,
    IProcessSandboxPolicy sandbox,
    TerminalRegistry terminals) : IAgentRuntimeStateSource
{
    public string Name => "sandbox";

    public AgentRuntimeState? Capture(AgentSessionId sessionId, string? previousRevision)
    {
        SandboxSnapshot? snapshot;
        try
        {
            var workspace = workspaces.TryResolve(sessionId)?.Capture();
            if (workspace is null)
            {
                if (previousRevision is null) return null;
                snapshot = SandboxSnapshot.WorkspaceUnavailable;
            }
            else
            {
                var baseline = WorkspacePermissionSurface.ProcessBaseline(workspace, acquirer.Preset);
                snapshot = sandbox.CaptureSnapshot(acquirer.Acquire(baseline, sessionId), sessionId);
            }
        }
        catch (Exception exception) when (exception is PermissionException or IOException or UnauthorizedAccessException)
        {
            snapshot = SandboxSnapshot.Blocked;
        }

        if (snapshot is null) return null;
        if (!snapshot.CanCompareTerminals)
            return previousRevision == snapshot.Revision ? null : new AgentRuntimeState(snapshot.Revision, snapshot.Description);
        var stale = terminals.TerminalsWithDifferentSandbox(sessionId, snapshot.Revision);
        var names = snapshot.Profiles.Take(8).ToArray();
        var revision = $"{snapshot.Revision}|{string.Join(',', names)}|{string.Join(',', stale.Take(8))}|{stale.Length}";
        if (revision == previousRevision) return null;

        var text = new StringBuilder(snapshot.Description);
        if (snapshot.Profiles.Length > 0)
        {
            text.Append(" Active profiles: ").AppendJoin(", ", names);
            if (names.Length < snapshot.Profiles.Length) text.Append($" (+{snapshot.Profiles.Length - names.Length} more)");
            text.Append('.');
        }
        var previous = previousRevision?.Split('|');
        if (previous is [var prior, var priorNames, _, _])
        {
            if (prior != snapshot.Revision)
                text.Append(" Sandbox rules changed for new processes.");
            var removed = priorNames.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Except(snapshot.Profiles, StringComparer.Ordinal).ToArray();
            if (removed.Length > 0) text.Append(" Inactive since last update: ").AppendJoin(", ", removed).Append('.');
        }
        if (stale.Length > 0)
        {
            text.Append(" Terminals retaining different launch permissions: ").AppendJoin(", ", stale.Take(8));
            if (stale.Length > 8) text.Append($" (+{stale.Length - 8} more)");
            text.Append(". Use a new terminal for the current rules.");
        }
        else if (previous is [_, _, _, not "0"])
            text.Append(" No running terminals retain different permissions.");

        return new AgentRuntimeState(revision, text.ToString());
    }
}

internal sealed record SandboxSnapshot(string Revision, string Description, string[] Profiles, bool CanCompareTerminals = true)
{
    internal static SandboxSnapshot Disabled { get; } = new("off", "Process sandbox disabled.", []);
    internal static SandboxSnapshot Blocked { get; } = new("blocked",
        "Sandbox rules unavailable or invalid. Sandboxed launches are blocked.", [], CanCompareTerminals: false);
    internal static SandboxSnapshot WorkspaceUnavailable { get; } = new("workspace-unavailable",
        "Workspace unavailable. New workspace processes cannot start.", [], CanCompareTerminals: false);

    internal static SandboxSnapshot Capture(
        PolicyProcessSandboxPolicy.Settings settings, EffectivePolicy policy, IReadOnlyList<SandboxRoots> profiles)
    {
        var write = policy.For(PermissionKind.Write);
        var writable = !write.DenyAll && (write.AllowAll || write.Allow.Count > 0);
        var network = policy.For(PermissionKind.Net) is { AllowAll: true, DenyAll: false, Deny.Count: 0 };
        var description = $"Process sandbox {settings.Mode}, {settings.ReadMode}, " +
                          (writable ? "write grants enabled" : "read-only") +
                          (network ? ", network allowed." : ", network restricted.");
        var names = profiles.Select(static profile => profile.Name).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(description);
        foreach (var kind in new[] { PermissionKind.Read, PermissionKind.Write, PermissionKind.Net, PermissionKind.Env, PermissionKind.Run })
        {
            var rules = policy.For(kind);
            Add($"{kind}/{rules.AllowAll}/{rules.DenyAll}");
            AddSet(rules.Allow);
            AddSet(rules.Deny);
        }
        AddSet(names);
        AddSet(profiles.SelectMany(static item => item.ReadPaths));
        if (writable)
        {
            AddSet(settings.BuildCachePaths.Where(Directory.Exists));
            AddSet(profiles.SelectMany(static item => item.WritePaths));
        }
        AddDenials(profiles.SelectMany(static item => item.ReadDeniedPaths ?? []), includeAliases: true);
        AddDenials(profiles.SelectMany(static item => item.WriteDeniedPaths ?? []), includeAliases: false);
        if (profiles.Any(static item => item.EnvironmentTemplates is { Count: > 0 }))
        {
            // Normalize launch-private temporary directories across samples.
            var environment = ProcessEnvironment.CaptureSandbox(policy, Path.GetTempPath(), hasTerminal: true, profiles);
            foreach (var key in profiles.SelectMany(static item => item.EnvironmentTemplates?.Keys ?? [])
                         .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                if (!environment.TryGetValue(key, out var value)) continue;
                Add(key);
                Add(value ?? string.Empty);
            }
        }
        return new SandboxSnapshot(Convert.ToHexString(hash.GetHashAndReset()), description, names);

        void Add(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }

        void AddDenials(IEnumerable<string> values, bool includeAliases)
        {
            var paths = values.ToArray();
            AddSet(paths);
            // Bubblewrap only mounts masks for targets present at launch.
            if (OperatingSystem.IsLinux())
                AddSet(PolicyProcessSandboxPolicy.ResolveLinuxDenials(paths, includeAliases)
                    .Select(static path => (Directory.Exists(path) ? "directory:" : File.Exists(path) ? "file:" : "missing:") + path));
        }

        void AddSet(IEnumerable<string> values)
        {
            foreach (var value in values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Add(value);
            hash.AppendData(BitConverter.GetBytes(-1));
        }
    }
}
