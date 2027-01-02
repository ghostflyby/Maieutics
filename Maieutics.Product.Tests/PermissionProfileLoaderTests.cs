using System.Text.Json;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

public sealed class PermissionProfileLoaderTests
{
    [Fact]
    public void InlineAndReferencedSetsShareScopeFilteringAndOrderedComposition()
    {
        using var area = TempArea.Create("permission-composition");
        var directory = Directory.CreateDirectory(Path.Combine(area.Path, "sets")).FullName;
        File.WriteAllText(Path.Combine(directory, "base.json"), """
            {"read":{"allow":["src"]},"environment":{"CACHE":"first"}}
            """);
        File.WriteAllText(Path.Combine(directory, "process.json"), """
            {"scopes":["process"],"read":{"deny":["src/private"]},
             "net":{"deny":["*"]},"environment":{"CACHE":"second"}}
            """);
        File.WriteAllText(Path.Combine(directory, "names.json"), """
            {"single":"./base.json","multi":["./base.json","./process.json",{"env":{"deny":["TOKEN"]}}]}
            """);
        var path = Path.Combine(area.Path, "permissions.json");
        File.WriteAllText(path, """
            {"default":"multi","sets":[{"inline":{"env":{"allow":["HOME"]}}},"./sets/names.json"]}
            """);
        var layer = PermissionProfileLoader.Load(path);
        Assert.Equal(3, layer.Dependencies.Count);
        var workspace = PermissionLayerStore.Build([layer], VariableTable.Expanded);
        var process = PermissionLayerStore.Build([layer], VariableTable.Expanded, PermissionScope.Process);
        Assert.Equal([Path.Combine(area.Path, "src")], workspace.For(PermissionKind.Read).Allow);
        Assert.Empty(workspace.For(PermissionKind.Read).Deny);
        Assert.Empty(workspace.EnvironmentDefaults);
        Assert.Equal([Path.Combine(area.Path, "src", "private")], process.For(PermissionKind.Read).Deny);
        Assert.Equal("second", process.EnvironmentDefaults["CACHE"]);
        Assert.True(process.For(PermissionKind.Net).DenyAll);
        Assert.Equal(["TOKEN"], process.For(PermissionKind.Env).Deny);
        Assert.Equal(["HOME"], PermissionProfileLoader.Load(path, "inline").Kinds[PermissionKind.Env].Allow);
        Assert.Equal(workspace.For(PermissionKind.Read).Allow, PermissionProfileLoader.Load(path, "single").Kinds[PermissionKind.Read].Allow);
    }

    [Theory]
    [InlineData("\"../outside.json\"")]
    [InlineData("\"/absolute.json\"")]
    [InlineData("\"a.json\"")]
    [InlineData("[]")]
    [InlineData("{\"unknown\":{}}")]
    [InlineData("{\"dynamic\":true,\"net\":{\"allow\":[\"*\"]}}")]
    [InlineData("{\"write\":[\"/tmp\"]}")]
    [InlineData("{\"environment\":{\"LD_PRELOAD\":\"x\"}}")]
    [InlineData("{\"scopes\":[\"unknown\"]}")]
    [InlineData("{\"read\":{},\"read\":{}}")]
    public void InvalidDeclarationsRejectTheWholeSet(string invalid)
    {
        using var area = TempArea.Create("permission-invalid");
        File.WriteAllText(Path.Combine(area.Path, "a.json"), "\"b.json\"");
        File.WriteAllText(Path.Combine(area.Path, "b.json"), "\"a.json\"");
        var path = Path.Combine(area.Path, "permissions.json");
        File.WriteAllText(path, """{"default":"dev","sets":{"dev":[{"net":{"allow":["*"]}},""" + invalid + "]}}");
        Assert.Throws<PermissionException>(() => PermissionProfileLoader.Load(path));
    }

    [Fact]
    public void ReferencedFilesCannotTraverseLinksOrBypassTheFragmentLimit()
    {
        using var area = TempArea.Create("permission-limits");
        var file = Path.Combine(area.Path, "fragment.json");
        File.WriteAllText(file, """{"read":{"allow":["."]}}""");
        var path = Path.Combine(area.Path, "permissions.json");
        var allowedRefs = Enumerable.Repeat("./fragment.json", 20).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new { @default = "dev", sets = new { dev = allowedRefs } }));
        Assert.Equal(20, PermissionProfileLoader.Load(path).Fragments.Count);

        var overLimitRefs = Enumerable.Repeat("./fragment.json", 257).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new { @default = "dev", sets = new { dev = overLimitRefs } }));
        Assert.Throws<PermissionException>(() => PermissionProfileLoader.Load(path));
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(Path.Combine(area.Path, "alias.json"), file);
        File.WriteAllText(path, """{"default":"dev","sets":{"dev":"alias.json"}}""");
        Assert.Throws<PermissionException>(() => PermissionProfileLoader.Load(path));
    }

    [Fact]
    public void EmptyKindObjectsAreDroppedAndAncestorSymlinksAreRejected()
    {
        using var area = TempArea.Create("permission-hardening");
        var pluginRoot = Directory.CreateDirectory(Path.Combine(area.Path, "plugin")).FullName;
        var outsideRoot = Directory.CreateDirectory(Path.Combine(area.Path, "outside")).FullName;
        var outsideFile = Path.Combine(outsideRoot, "secret.txt");
        File.WriteAllText(outsideFile, "secret");

        var emptyProfile = Path.Combine(area.Path, "empty-kind.json");
        File.WriteAllText(emptyProfile, """{"default":"dev","sets":{"dev":{"read":{}}}}""");
        Assert.Empty(PermissionProfileLoader.Load(emptyProfile).Kinds);

        if (OperatingSystem.IsWindows()) return;
        Directory.CreateSymbolicLink(Path.Combine(pluginRoot, "link"), outsideRoot);
        File.WriteAllText(Path.Combine(pluginRoot, "deno.json"), """{"name":"@test/symlink","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(pluginRoot, "maieutics.json"),
            """{"extensions":{"PermissionProfile":{"escape":{"read":{"allow":["./link/secret.txt"]}}}}}""");
        Assert.False(PluginManifest.TryLoad(pluginRoot, out _, out _));
    }

    [Fact]
    public void WorkspacePermissionProfileStoreCachesDependenciesAndInvalidatesOnChange()
    {
        using var area = TempArea.Create("workspace-profile-cache");
        var dataRoot = Directory.CreateDirectory(Path.Combine(area.Path, "data")).FullName;
        var workspaceRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "workspaces", "demo")).FullName;
        var paths = new ApplicationPaths(dataRoot, Path.Combine(area.Path, "cache"),
            Path.Combine(area.Path, "runtime"), Path.Combine(area.Path, "temp"));
        var registry = new WorkspaceRegistry(paths);
        var store = new WorkspacePermissionProfileStore(registry, NullLogger<WorkspacePermissionProfileStore>.Instance);
        var profilePath = registry.GetPermissionsProfilePath(workspaceRoot);
        var profileDir = Path.GetDirectoryName(profilePath) ?? throw new InvalidOperationException();
        Directory.CreateDirectory(profileDir);
        var childPath = Path.Combine(profileDir, "child.json");
        File.WriteAllText(childPath, """{"env":{"allow":["FIRST_VAR"]}}""");
        File.WriteAllText(profilePath, """{"default":"dev","sets":{"dev":"./child.json"}}""");

        var first = store.GetProfile(workspaceRoot);
        var second = store.GetProfile(workspaceRoot);
        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal(["FIRST_VAR"], first.Kinds[PermissionKind.Env].Allow);

        File.WriteAllText(childPath, """{"env":{"allow":["SECOND_VAR_LONGER"]}}""");
        var updated = store.GetProfile(workspaceRoot);
        Assert.NotNull(updated);
        Assert.NotSame(first, updated);
        Assert.Equal(["SECOND_VAR_LONGER"], updated.Kinds[PermissionKind.Env].Allow);
    }

    [Fact]
    public void PermissionPublicationRequiresApprovalOfTheCapabilityAndActivationMode()
    {
        using var area = TempArea.Create("permission-publication");
        File.WriteAllText(Path.Combine(area.Path, "deno.json"), """{"name":"@test/permission","version":"1.0.0"}""");
        var manifest = Path.Combine(area.Path, "maieutics.json");
        const string dynamicSet = """{"dynamic":true,"environment":{"CACHE":"one"}}""";
        const string staticSet = """{"environment":{"CACHE":"one"}}""";
        void Declare(string sets, bool grant = true) => File.WriteAllText(manifest, $$$"""
            {"capabilities":{{{(grant ? "[\"permissions.publish\"]" : "[]")}}},
             "extensions":{"PermissionProfile":{"cache":{{{sets}}} }} }
            """);
        Declare(dynamicSet, false);
        Assert.False(PluginManifest.TryLoad(area.Path, out _, out _));
        Declare($"[{dynamicSet},{staticSet}]");
        Assert.False(PluginManifest.TryLoad(area.Path, out _, out _));
        Declare(staticSet);
        Assert.True(PluginManifest.TryLoad(area.Path, out var original, out var error), error);
        Assert.NotNull(original);
        Declare(dynamicSet);
        Assert.True(PluginManifest.TryLoad(area.Path, out var changed, out error), error);
        Assert.NotNull(changed);
        Assert.NotEqual(PluginDeclarationFingerprint.Compute(original), PluginDeclarationFingerprint.Compute(changed));
        Assert.Contains(PluginDeclarationFingerprint.Describe(changed), item => item.Kind == "permissions.dynamic");
    }

    [Fact]
    public void PluginApprovalCoversNamesScopesExternalContentsAndMergeOrder()
    {
        using var area = TempArea.Create("permission-approval");
        File.WriteAllText(Path.Combine(area.Path, "deno.json"), """{"name":"@test/example","version":"1.0.0"}""");
        var file = Path.Combine(area.Path, "access.json");
        File.WriteAllText(file, """{"net":{"allow":["*"]}}""");
        var manifest = Path.Combine(area.Path, "maieutics.json");
        File.WriteAllText(manifest, """
            {"extensions":{"PermissionProfile":{"tools":["access.json",{"machLookup":{"allow":["service"]}}]}}}
            """);
        string Fingerprint()
        {
            Assert.True(PluginManifest.TryLoad(area.Path, out var descriptor, out var error), error);
            Assert.NotNull(descriptor);
            Assert.Equal(2, descriptor.Extensions.Count);
            Assert.Contains(PluginDeclarationFingerprint.Describe(descriptor), item =>
                item.Kind == "permissions.machLookup" && item.Value == "service");
            return PluginDeclarationFingerprint.Compute(descriptor);
        }
        var initial = Fingerprint();
        File.WriteAllText(file, """{"scopes":["web"],"net":{"allow":["*"]}}""");
        var changed = Fingerprint();
        Assert.NotEqual(initial, changed);
        File.WriteAllText(manifest, """
            {"extensions":{"PermissionProfile":{"tools":[{"machLookup":{"allow":["service"]}},"access.json"]}}}
            """);
        Assert.NotEqual(changed, Fingerprint());
        File.WriteAllText(file, """{"read":{"allow":["*"]}}""");
        Assert.False(PluginManifest.TryLoad(area.Path, out _, out _));
    }

    [Fact]
    public void MissingFileYieldsAnEmptyLayer()
    {
        var layer = PermissionProfileLoader.Load("/nonexistent/permissions.json");

        Assert.Empty(layer.Kinds);
    }

    [Fact]
    public void LoadsTheDefaultSetAndResolvesRelativePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-perm-profile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // A platform root path (e.g. / on Unix, C:\ on Windows): rooted, so the loader must
            // not resolve it against the profile directory.
            var absolutePath = Path.GetFullPath(Path.GetPathRoot(Path.GetTempPath())!);
            var path = Path.Combine(root, "permissions.json");
            File.WriteAllText(
                path,
                $$"""
                {
                  "sets": {
                    "default": { "read": { "allow": ["./src", "{{absolutePath.Replace("\\", "\\\\")}}"], "deny": ["./src/secret"] } }
                  },
                  "default": "default"
                }
                """);

            var layer = PermissionProfileLoader.Load(path);

            var read = layer.Kinds[PermissionKind.Read];
            Assert.Equal([Path.Combine(root, "src"), absolutePath], read.Allow);
            Assert.Equal([Path.Combine(root, "src", "secret")], read.Deny);
        }
        finally
        {
            TempArea.DeleteTree(root);
        }
    }

    [Fact]
    public void SelectedSetOverridesTheDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-perm-profile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "permissions.json");
            File.WriteAllText(
                path,
                """
                {
                  "sets": {
                    "default": { "env": { "allow": ["HOME"] } },
                    "strict": { "env": { "allow": ["PATH"] } }
                  },
                  "default": "default"
                }
                """);

            var layer = PermissionProfileLoader.Load(path, "strict");

            Assert.Equal(["PATH"], layer.Kinds[PermissionKind.Env].Allow);
        }
        finally
        {
            TempArea.DeleteTree(root);
        }
    }

    [Fact]
    public void InvalidJsonThrowsATypedError()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-perm-profile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "permissions.json");
            File.WriteAllText(path, "{ not json");

            var load = () => PermissionProfileLoader.Load(path);

            Assert.Equal("permission_profile_invalid", Assert.ThrowsAny<PermissionException>(load.Invoke).Code);
        }
        finally
        {
            TempArea.DeleteTree(root);
        }
    }

    [Fact]
    public void MissingDefaultSetThrowsATypedError()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-perm-profile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "permissions.json");
            File.WriteAllText(path, """{ "sets": { "default": {} } }""");

            var load = () => PermissionProfileLoader.Load(path);

            Assert.Equal("permission_profile_invalid", Assert.ThrowsAny<PermissionException>(load.Invoke).Code);
        }
        finally
        {
            TempArea.DeleteTree(root);
        }
    }

    [Fact]
    public void SoleStarBecomesAllowAllWithoutListEntries()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-perm-profile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "permissions.json");
            File.WriteAllText(path, """{ "sets": { "default": { "write": { "allow": ["*"] } } }, "default": "default" }""");

            var write = PermissionProfileLoader.Load(path).Kinds[PermissionKind.Write];

            // The sole '*' is consumed by the flag; the list carries no entries so the store
            // never sees '*' where a pattern belongs.
            Assert.True(write.AllowAll);
            Assert.Empty(write.Allow);
        }
        finally
        {
            TempArea.DeleteTree(root);
        }
    }

    [Fact]
    public void StarAmongOtherEntriesFailsTheLoad()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-perm-profile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "permissions.json");
            File.WriteAllText(
                path,
                """{ "sets": { "default": { "read": { "allow": ["*", "/etc"] } } }, "default": "default" }""");

            // '*' among other entries has no list-entry meaning, and the path kinds would mangle
            // it into a silent junk pattern during resolution — so the loader rejects it loudly.
            var load = () => PermissionProfileLoader.Load(path);

            Assert.Equal("permission_profile_invalid", Assert.ThrowsAny<PermissionException>(load.Invoke).Code);
        }
        finally
        {
            TempArea.DeleteTree(root);
        }
    }
}
