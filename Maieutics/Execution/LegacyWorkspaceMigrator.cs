namespace Maieutics.Execution;

/// <summary>Migrates a legacy single-workspace <c>&lt;DataRoot&gt;/workspaces</c> layout
/// (which placed <c>projects/</c>, <c>scratch/</c>, and <c>.maieutics/</c> directly in the
/// container root) into <c>&lt;DataRoot&gt;/workspaces/legacy/</c> via a resumable staging
/// directory and atomic rename so interrupted migrations resume cleanly without splitting data.</summary>
internal static class LegacyWorkspaceMigrator
{
    internal const string StagingDirectoryName = ".legacy-migrating";

    internal static void MigrateIfNeeded(
        string managedRoot,
        Func<string, string, WorkspaceMetadata> readMetadata,
        Action<string, WorkspaceMetadata> writeMetadata)
    {
        var legacyTarget = Path.Combine(managedRoot, WorkspaceRegistry.LegacyWorkspaceDirectoryName);
        var staging = Path.Combine(managedRoot, StagingDirectoryName);
        var hasLegacyEntries = WorkspaceRegistry.LooksLikeWorkspaceHome(managedRoot);
        var hasStaging = Directory.Exists(staging);
        if (!hasLegacyEntries && !hasStaging) return;

        Directory.CreateDirectory(staging);
        foreach (var entry in Directory.EnumerateFileSystemEntries(managedRoot))
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, WorkspaceRegistry.LegacyWorkspaceDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, StagingDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, WorkspaceRegistry.LocationsFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, WorkspaceRegistry.ExternalStateDirectoryName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (Directory.Exists(entry) &&
                !WorkspaceRegistry.IsReparsePoint(entry) &&
                !string.Equals(name, WorkspaceHome.StateDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, WorkspaceHome.ProjectsDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, WorkspaceHome.ScratchDirectoryName, StringComparison.OrdinalIgnoreCase) &&
                WorkspaceRegistry.LooksLikeWorkspaceHome(entry))
                continue;

            MoveEntryResumable(entry, Path.Combine(staging, name));
        }

        var stagingMetadataPath = Path.Combine(staging, WorkspaceHome.StateDirectoryName, WorkspaceRegistry.MetadataFileName);
        var metadata = readMetadata(stagingMetadataPath, staging) with { Label = "Legacy Workspace" };
        writeMetadata(stagingMetadataPath, metadata);

        if (!Directory.Exists(legacyTarget) && !File.Exists(legacyTarget))
        {
            Directory.Move(staging, legacyTarget);
        }
        else if (Directory.Exists(legacyTarget) && !WorkspaceRegistry.IsReparsePoint(legacyTarget))
        {
            MergeDirectoryResumable(staging, legacyTarget);
            Directory.Delete(staging, recursive: false);
        }
    }

    private static void MoveEntryResumable(string source, string destination)
    {
        if (Directory.Exists(source))
        {
            if (WorkspaceRegistry.IsReparsePoint(source))
            {
                if (!Directory.Exists(destination) && !File.Exists(destination))
                    Directory.Move(source, destination);
                return;
            }

            if (!Directory.Exists(destination) && !File.Exists(destination))
            {
                Directory.Move(source, destination);
                return;
            }

            if (Directory.Exists(destination) && !WorkspaceRegistry.IsReparsePoint(destination))
            {
                MergeDirectoryResumable(source, destination);
                Directory.Delete(source, recursive: false);
            }

            return;
        }

        if (!File.Exists(destination) && !Directory.Exists(destination))
            File.Move(source, destination);
    }

    private static void MergeDirectoryResumable(string sourceDir, string destinationDir)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDir))
            MoveEntryResumable(entry, Path.Combine(destinationDir, Path.GetFileName(entry)));
    }
}
