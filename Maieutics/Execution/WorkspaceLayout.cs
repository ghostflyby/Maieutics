using System.Security.Cryptography;
using System.Text;

namespace Maieutics.Execution;

/// <summary>
///     Defines the directory layout and state placement rules for managed and external
///     workspaces. Managed workspaces keep their trusted state under
///     <c>&lt;workspaceRoot&gt;/.maieutics/</c>; external manual workspaces isolate all
///     kernel-trusted state (metadata, link registry, permissions, and plugins) under
///     <c>&lt;DataRoot&gt;/workspaces/.external-state/&lt;sha256&gt;/</c>.
/// </summary>
internal sealed class WorkspaceLayout(ApplicationPaths paths)
{
    internal const string MetadataFileName = "workspace.json";
    internal const string LocationsFileName = "locations.json";
    internal const string PermissionsFileName = "permissions.json";
    internal const string LinkRegistryFileName = "registry.json";
    internal const string PluginsDirectoryName = "plugins";
    internal const string PluginApprovalsFileName = "plugin-approvals.json";
    internal const string PluginDataDirectoryName = "plugin-data";
    internal const string LegacyWorkspaceDirectoryName = "legacy";
    internal const string ExternalStateDirectoryName = ".external-state";

    private const int MaximumSlugLength = 32;
    private const int MaximumLabelLength = 200;

    internal string ManagedRoot { get; } = WorkspacePaths.Normalize(Path.Combine(paths.DataRoot, "workspaces"));

    internal string LocationsPath => Path.Combine(ManagedRoot, LocationsFileName);

    internal string ExternalStateRoot => Path.Combine(ManagedRoot, ExternalStateDirectoryName);

    internal string LegacyWorkspaceRoot => Path.Combine(ManagedRoot, LegacyWorkspaceDirectoryName);

    internal bool IsManagedPath(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        var normalized = WorkspacePaths.Normalize(rootPath);
        var parent = Path.GetDirectoryName(normalized);
        return parent is not null &&
               WorkspacePaths.PathComparer.Equals(WorkspacePaths.Normalize(parent), ManagedRoot);
    }

    internal bool IsInternalStateDirectory(string normalizedPath)
    {
        var stagingRoot = Path.Combine(ManagedRoot, LegacyWorkspaceMigrator.StagingDirectoryName);
        return WorkspacePaths.PathComparer.Equals(normalizedPath, ExternalStateRoot) ||
               WorkspacePaths.IsStrictlyInside(normalizedPath, ExternalStateRoot) ||
               WorkspacePaths.PathComparer.Equals(normalizedPath, stagingRoot) ||
               WorkspacePaths.IsStrictlyInside(normalizedPath, stagingRoot);
    }

    internal string GetStateDirectory(string workspaceRoot)
    {
        var normalized = WorkspacePaths.Normalize(workspaceRoot);
        return IsManagedPath(normalized)
            ? Path.Combine(normalized, WorkspaceHome.StateDirectoryName)
            : Path.Combine(ExternalStateRoot, WorkspacePaths.HashKey(normalized));
    }

    internal string GetMetadataPath(string workspaceRoot) =>
        Path.Combine(GetStateDirectory(workspaceRoot), MetadataFileName);

    internal string GetLinkRegistryPath(string workspaceRoot) =>
        Path.Combine(GetStateDirectory(workspaceRoot), LinkRegistryFileName);

    internal string? GetExternalLinkRegistryPath(string workspaceRoot) =>
        IsManagedPath(workspaceRoot) ? null : GetLinkRegistryPath(workspaceRoot);

    internal string GetPermissionsProfilePath(string workspaceRoot) =>
        Path.Combine(GetStateDirectory(workspaceRoot), PermissionsFileName);

    internal string GetPluginsRootPath(string workspaceRoot) =>
        Path.Combine(GetStateDirectory(workspaceRoot), PluginsDirectoryName);

    internal string GetPluginApprovalsPath(string workspaceRoot) =>
        Path.Combine(GetStateDirectory(workspaceRoot), PluginApprovalsFileName);

    internal string GetPluginDataRoot(string workspaceRoot) =>
        Path.Combine(GetStateDirectory(workspaceRoot), PluginDataDirectoryName);

    internal string AllocateUniqueManagedName(string baseSlug)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            var candidate = $"{baseSlug}-{suffix}";
            var full = Path.Combine(ManagedRoot, candidate);
            if (!Directory.Exists(full) && !File.Exists(full)) return candidate;
        }

        return $"{baseSlug}-{Guid.NewGuid():N}";
    }

    internal static bool LooksLikeWorkspaceHome(string directory) =>
        Directory.Exists(Path.Combine(directory, WorkspaceHome.StateDirectoryName)) ||
        Directory.Exists(Path.Combine(directory, WorkspaceHome.ProjectsDirectoryName)) ||
        Directory.Exists(Path.Combine(directory, WorkspaceHome.ScratchDirectoryName));

    internal static bool IsEmptyManagedWorkspace(string root)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, WorkspaceHome.ProjectsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, WorkspaceHome.ScratchDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(entry) || WorkspacePaths.IsReparsePoint(entry)) return false;
                if (Directory.EnumerateFileSystemEntries(entry).Any()) return false;
                continue;
            }

            if (string.Equals(name, WorkspaceHome.StateDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(entry) || WorkspacePaths.IsReparsePoint(entry)) return false;
                foreach (var stateEntry in Directory.EnumerateFileSystemEntries(entry))
                {
                    var stateName = Path.GetFileName(stateEntry);
                    if (!string.Equals(stateName, MetadataFileName, StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                continue;
            }

            return false;
        }

        return true;
    }

    internal static string BuildSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "workspace";
        var builder = new StringBuilder(Math.Min(value.Length, MaximumSlugLength));
        var lastDash = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                builder.Append(char.ToLowerInvariant(ch));
                lastDash = false;
            }
            else if (!lastDash && builder.Length > 0)
            {
                builder.Append('-');
                lastDash = true;
            }

            if (builder.Length >= MaximumSlugLength) break;
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length > 0 ? slug : "workspace";
    }

    internal static string ValidateManagedDirectoryName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64 ||
            trimmed.StartsWith('.') ||
            string.Equals(trimmed, LocationsFileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, WorkspaceHome.ProjectsDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, WorkspaceHome.ScratchDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains('/') || trimmed.Contains('\\') ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"Invalid workspace name '{name}'.", nameof(name));
        return trimmed;
    }

    internal static string NormalizeLabel(string? label, string fallback)
    {
        if (string.IsNullOrWhiteSpace(label)) return fallback;
        var trimmed = label.Trim();
        return trimmed.Length <= MaximumLabelLength ? trimmed : trimmed[..MaximumLabelLength];
    }
}
