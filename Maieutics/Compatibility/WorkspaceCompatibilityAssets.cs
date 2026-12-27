using System.Collections.Concurrent;
using System.Text;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Plugins;

internal sealed record WorkspaceCompatibilityAssetSet(
    IReadOnlyList<PluginDescriptor> Descriptors,
    IReadOnlyList<PluginRecommendation> Recommendations)
{
    internal static WorkspaceCompatibilityAssetSet Empty { get; } = new([], []);
}

internal sealed record PluginRecommendation(
    string Name,
    string Source,
    string? Ref,
    string? Rationale,
    string? PluginId,
    bool Installed,
    bool Approved = false);

/// <summary>Scans one workspace's zero-code foreign asset trees (<c>.agents</c>, opt-in
/// <c>.claude</c>, and <c>.cursor/rules</c>) into synthetic descriptors without introducing
/// any executable code or approval bypass.</summary>
internal static class WorkspaceCompatibilityAssets
{
    private sealed record CacheEntry(string Stamp, string OptionsStamp, WorkspaceCompatibilityAssetSet Value);
    private static readonly Lock CacheGate = new();
    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);

    internal static WorkspaceCompatibilityAssetSet Load(
        string? workspaceRoot,
        MaieuticsCompatibilityOptions options)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return WorkspaceCompatibilityAssetSet.Empty;
        string normalizedRoot;
        try
        {
            normalizedRoot = Maieutics.Execution.WorkspacePaths.Normalize(workspaceRoot);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            normalizedRoot = Path.GetFullPath(workspaceRoot);
        }

        var optionsStamp = string.Join('|',
            options.ExternalPluginAdapters,
            options.MarkdownAssets,
            options.ClaudeWorkspace.ReadOnlyAssets,
            options.ClaudeWorkspace.ExternalHooks);
        var stamp = ComputeStamp(normalizedRoot, options);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(normalizedRoot, out var existing) &&
                existing.OptionsStamp == optionsStamp &&
                existing.Stamp == stamp)
                return existing.Value;
        }

        var value = LoadCore(normalizedRoot, options);
        lock (CacheGate)
        {
            if (Cache.Count >= 64) Cache.Clear();
            Cache[normalizedRoot] = new CacheEntry(stamp, optionsStamp, value);
        }

        return value;
    }

    private static string ComputeStamp(string workspaceRoot, MaieuticsCompatibilityOptions options)
    {
        var builder = new StringBuilder();
        void AppendFile(string relative)
        {
            var path = Path.Combine(workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                var info = new FileInfo(path);
                builder.Append(relative).Append('|').Append(info.Length).Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                builder.Append(relative).Append("|unreadable\n");
            }
        }

        void AppendDirectory(string relative, string extension)
        {
            var path = Path.Combine(workspaceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!Directory.Exists(path) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                var files = Directory.EnumerateFiles(path, "*" + extension, SearchOption.TopDirectoryOnly)
                    .Where(file => string.Equals(Path.GetExtension(file), extension, StringComparison.Ordinal))
                    .OrderBy(static item => item, StringComparer.Ordinal);
                foreach (var file in files.Take(129))
                {
                    var info = new FileInfo(file);
                    builder.Append(Path.GetRelativePath(workspaceRoot, file).Replace('\\', '/'))
                        .Append('|').Append(info.Length).Append('|')
                        .Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                builder.Append(relative).Append("|unreadable\n");
            }
        }

        if (options.MarkdownAssets)
        {
            AppendDirectory(".agents/commands", ".md");
            AppendDirectory(".agents/agents", ".md");
            AppendDirectory(".agents/rules", ".md");
            AppendDirectory(".cursor/rules", ".mdc");
        }

        AppendFile(".agents/plugins.json");

        if (options.ClaudeWorkspace.ReadOnlyAssets)
        {
            AppendDirectory(".claude/commands", ".md");
            AppendDirectory(".claude/agents", ".md");
            AppendDirectory(".claude/rules", ".md");
            AppendFile("CLAUDE.md");
        }

        if (options.ClaudeWorkspace.ExternalHooks)
            AppendFile(".claude/settings.json");
        return builder.ToString();
    }

    private static WorkspaceCompatibilityAssetSet LoadCore(
        string workspaceRoot,
        MaieuticsCompatibilityOptions options)
    {
        var descriptors = new List<PluginDescriptor>();
        if (options.MarkdownAssets)
        {
            AddDescriptorIfAny(
                descriptors,
                workspaceRoot,
                "workspace:.agents",
                "workspace-assets",
                MarkdownAssetCompiler.Compile(
                    workspaceRoot,
                    "workspace-assets",
                    ".agents/commands",
                    ".agents/agents",
                    [(".agents/rules", "*.md")]));

            AddDescriptorIfAny(
                descriptors,
                workspaceRoot,
                "workspace:.cursor",
                "cursor-workspace",
                MarkdownAssetCompiler.Compile(
                    workspaceRoot,
                    "cursor-workspace",
                    commandsRelative: null,
                    agentsRelative: null,
                    rulesDirectories: [(".cursor/rules", "*.mdc")]));
        }

        if (options.ClaudeWorkspace.ReadOnlyAssets)
        {
            AddDescriptorIfAny(
                descriptors,
                workspaceRoot,
                "workspace:.claude",
                "claude-workspace",
                MarkdownAssetCompiler.Compile(
                    workspaceRoot,
                    "claude-workspace",
                    ".claude/commands",
                    ".claude/agents",
                    [(".claude/rules", "*.md")],
                    "CLAUDE.md"));
        }

        if (options.ClaudeWorkspace.ExternalHooks &&
            File.Exists(Path.Combine(workspaceRoot, ".claude", "settings.json")))
        {
            var hooks = new List<ExternalHookDeclaration>();
            var diagnostics = new List<string>();
            var capabilities = new List<string>();
            CompatibilityPluginAdapters.CompileHooks(
                workspaceRoot,
                Path.Combine(workspaceRoot, ".claude", "settings.json"),
                ".claude/settings.json",
                "claude-workspace-hooks",
                diagnostics.Add,
                hooks,
                capabilities);
            if (hooks.Count > 0)
            {
                var extensions = hooks.Select(hook =>
                {
                    var dto = new CompatibilityExternalHook(
                        hook.Name, hook.Event, hook.Type, hook.Matcher, hook.Command, hook.Prompt, hook.TimeoutMs);
                    return new PluginExtensionEntry(
                        ExternalHookCommandContributionKind.Instance.KindName,
                        CompatibilityJson.Serialize(dto, CompatibilityJsonContext.Default.CompatibilityExternalHook));
                }).ToArray();
                var contentReadAll = hooks.Any(static hook => hook.Event is "PreToolUse" or "PostToolUse");
                if (hooks.Any(static hook => hook.Type == "prompt") &&
                    !capabilities.Contains(Control.ReplCapabilityName.ModelComplete, StringComparer.Ordinal))
                    capabilities.Add(Control.ReplCapabilityName.ModelComplete);
                descriptors.Add(new PluginDescriptor(
                    ClaudeWorkspaceHooksPluginId,
                    "Claude workspace hooks",
                    workspaceRoot,
                    [],
                    EmptyPermissions,
                    Isolation: null,
                    Dependencies: [],
                    Imports: [],
                    Capabilities: capabilities,
                    Extensions: extensions,
                    DataEntries: [],
                    McpServers: [],
                    Triggers: [],
                    ExtensionDiagnostics: diagnostics,
                    InspectionsContentReadAll: contentReadAll)
                {
                    CompatibilityFormat = "claude-workspace-hooks",
                    CompatibilityDiagnostics = diagnostics,
                    WorkspaceRoot = workspaceRoot,
                    InspectionsUserInputRead = hooks.Any(static hook => hook.Event == "UserPromptSubmit") && !contentReadAll,
                    InspectionsAssistantOutputRead = hooks.Any(static hook => hook.Event == "Stop") && !contentReadAll
                });
            }
        }

        var recommendations = ReadRecommendations(workspaceRoot);
        return new WorkspaceCompatibilityAssetSet(descriptors, recommendations);
    }

    private static void AddDescriptorIfAny(
        List<PluginDescriptor> descriptors,
        string workspaceRoot,
        string id,
        string format,
        CompatibilityMarkdownCompilation compilation)
    {
        if (compilation.Extensions.Count == 0 && compilation.Diagnostics.Count == 0) return;
        descriptors.Add(new PluginDescriptor(
            id,
            id,
            workspaceRoot,
            [],
            EmptyPermissions,
            Isolation: null,
            Dependencies: [],
            Imports: [],
            Capabilities: [],
            Extensions: compilation.Extensions,
            DataEntries: [],
            McpServers: [],
            Triggers: [],
            ExtensionDiagnostics: compilation.Diagnostics,
            InspectionsContentReadAll: false)
        {
            CompatibilityFormat = format,
            CompatibilityDiagnostics = compilation.Diagnostics
        });
    }

    internal const string ClaudeWorkspaceHooksPluginId = "workspace:.claude-hooks";

    internal static string WorkspaceHooksApprovalIdentity(string workspaceRoot) =>
        "workspace-claude-hooks:" + Maieutics.Execution.WorkspacePaths.HashKey(
            Maieutics.Execution.WorkspacePaths.Normalize(workspaceRoot));

    internal static IReadOnlyList<PluginRecommendation> ReadRecommendations(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot)) return [];
        var path = Path.Combine(workspaceRoot, ".agents", "plugins.json");
        if (!File.Exists(path)) return [];
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 128 * 1024) return [];
            var file = CompatibilityJson.Deserialize(
                File.ReadAllText(path),
                CompatibilityJsonContext.Default.CompatibilityPluginRecommendationFile);
            var entries = file?.Plugins is { Count: > 0 } plugins
                ? plugins
                : file?.Recommendations ?? [];
            if (entries.Count == 0) return [];
            var result = new List<PluginRecommendation>();
            foreach (var entry in entries.Take(64))
            {
                if (string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Source))
                    continue;
                var name = entry.Name.Trim();
                var source = entry.Source.Trim();
                var pluginId = string.IsNullOrWhiteSpace(entry.PluginId) ? name : entry.PluginId.Trim();
                var reference = entry.Ref ?? entry.PinnedRef ?? entry.Commit;
                result.Add(new PluginRecommendation(
                    name,
                    source,
                    string.IsNullOrWhiteSpace(reference) ? null : reference.Trim(),
                    string.IsNullOrWhiteSpace(entry.Rationale) ? null : entry.Rationale.Trim(),
                    pluginId,
                    Installed: false));
            }

            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    internal static readonly PluginPermissionGrants EmptyPermissions = new(
        PluginPermissionGrant.None,
        PluginPermissionGrant.None,
        PluginPermissionGrant.None,
        PluginPermissionGrant.None,
        PluginPermissionGrant.None,
        PluginPermissionGrant.None,
        PluginPermissionGrant.None,
        PluginPermissionGrant.None);
}
