using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

public sealed class PluginWorkspaceCapabilityTests : IDisposable
{
    private readonly TemporaryWorkspace _workspace = TemporaryWorkspace.Create();

    public void Dispose()
    {
        _workspace.Dispose();
    }

    [Fact(Timeout = 30_000)]
    public async Task RootsStatListingAndTextReadsStayInsideTheWorkspace()
    {
        var root = _workspace.Path;
        Directory.CreateDirectory(Path.Combine(root, "src", "nested"));
        await File.WriteAllTextAsync(Path.Combine(root, "AGENTS.md"), "root rules\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "src", "a.txt"), "alpha\n",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "src", "nested", "b.txt"), "beta\n",
            TestContext.Current.CancellationToken);
        var capabilities = new PluginWorkspaceCapabilities(CreateWorkspace());

        var roots = await ExecuteAsync(capabilities, new { method = "getRoots" });
        var rootEntry = Assert.Single(roots.GetProperty("roots").EnumerateArray());
        Assert.Equal("workspace://local", rootEntry.GetProperty("uri").GetString());
        Assert.Equal("workspace", rootEntry.GetProperty("kind").GetString());

        var file = await ExecuteAsync(capabilities, new { method = "stat", uri = "workspace://local/AGENTS.md" });
        Assert.True(file.GetProperty("exists").GetBoolean());
        Assert.Equal("file", file.GetProperty("kind").GetString());
        Assert.Equal(11, file.GetProperty("bytes").GetInt64());

        var missing = await ExecuteAsync(capabilities,
            new { method = "stat", uri = "workspace://local/missing.md" });
        Assert.False(missing.GetProperty("exists").GetBoolean());

        var listing = await ExecuteAsync(capabilities, new
        {
            method = "listEntries", uri = "workspace://local", maxDepth = 3, maxEntries = 32
        });
        Assert.False(listing.GetProperty("truncated").GetBoolean());
        var uris = listing.GetProperty("entries").EnumerateArray()
            .Select(static entry => entry.GetProperty("uri").GetString())
            .ToArray();
        Assert.Contains("workspace://local/src/nested/b.txt", uris);
        Assert.Contains("workspace://local/AGENTS.md", uris);

        var text = await ExecuteAsync(capabilities,
            new { method = "readText", uri = "workspace://local/AGENTS.md" });
        Assert.Equal("root rules\n", text.GetProperty("text").GetString());
        Assert.Equal(11, text.GetProperty("bytes").GetInt32());

        var escape = await Assert.ThrowsAnyAsync<PluginCapabilityException>(() =>
            ExecuteAsync(capabilities, new { method = "readText", uri = "workspace://local/../outside" }));
        Assert.IsType<string>(escape.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task OversizedAndInvalidUtf8FilesFailTyped()
    {
        var root = _workspace.Path;
        await File.WriteAllTextAsync(Path.Combine(root, "large.txt"), new string('x', 128),
            TestContext.Current.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(root, "binary.bin"), [0xff, 0xfe, 0xfd],
            TestContext.Current.CancellationToken);
        var capabilities = new PluginWorkspaceCapabilities(CreateWorkspace());

        var large = await Assert.ThrowsAnyAsync<PluginCapabilityException>(() =>
            ExecuteAsync(capabilities,
                new { method = "readText", uri = "workspace://local/large.txt", maxBytes = 16 }));
        Assert.Equal("workspace_file_too_large", large.Code);

        var binary = await Assert.ThrowsAnyAsync<PluginCapabilityException>(() =>
            ExecuteAsync(capabilities,
                new { method = "readText", uri = "workspace://local/binary.bin" }));
        Assert.Equal("workspace_invalid_utf8", binary.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task AScopedSessionReadDenialWinsOverTheWorkspaceBaseline()
    {
        var root = _workspace.Path;
        var secret = Path.Combine(root, "secret.txt");
        await File.WriteAllTextAsync(secret, "classified\n", TestContext.Current.CancellationToken);
        var session = AgentSessionId.Create();
        var registry = new PermissionOverrideRegistry();
        registry.Set(session, new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Read] = new() { Deny = [secret] }
            }
        });
        var acquirer = new PermissionPolicyAcquirer(
            () => new RegistryLayerSource(registry),
            new NullVariableSource());
        var capabilities = new PluginWorkspaceCapabilities(CreateWorkspace(), acquirer);

        var denied = await Assert.ThrowsAnyAsync<PluginCapabilityException>(() =>
            ExecuteAsync(capabilities, new
            {
                method = "readText", uri = "workspace://local/secret.txt", sessionId = session.ToString()
            }));
        Assert.Equal("workspace_read_forbidden", denied.Code);

        var unscoped = await ExecuteAsync(capabilities,
            new { method = "readText", uri = "workspace://local/secret.txt" });
        Assert.Equal("classified\n", unscoped.GetProperty("text").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task WorkspaceReadIsACataloguedApprovalRelevantCapability()
    {
        await using var root = TempArea.Create("workspace-read-capability");
        var manifest = Path.Combine(root.Path, "maieutics.json");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/workspace-read","version":"0.1.0"}""",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(manifest,
            """{"capabilities":["workspace.read"]}""",
            TestContext.Current.CancellationToken);

        Assert.True(PluginManifest.TryLoad(root.Path, out var descriptor, out var error), error);
        Assert.Equal(["workspace.read"], descriptor.Capabilities);
        Assert.Contains(ReplCapabilityName.WorkspaceRead, PluginCapabilityCatalog.All);
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(descriptor));
        var withCapability = PluginDeclarationFingerprint.Compute(descriptor);

        await File.WriteAllTextAsync(manifest, """{"capabilities":[]}""",
            TestContext.Current.CancellationToken);
        Assert.True(PluginManifest.TryLoad(root.Path, out var withoutCapability, out error), error);
        Assert.NotEqual(withCapability, PluginDeclarationFingerprint.Compute(withoutCapability));
    }

    private Workspace CreateWorkspace() => Workspace.Create(_workspace.Path, _workspace.Path);

    private static async Task<JsonElement> ExecuteAsync(
        PluginWorkspaceCapabilities capabilities,
        object payload)
    {
        return await capabilities.ExecuteAsync(
            "plugin-1",
            JsonSerializer.SerializeToElement(payload),
            TestContext.Current.CancellationToken);
    }

    private sealed class RegistryLayerSource(PermissionOverrideRegistry registry) : IPermissionLayerSource
    {
        public PermissionLayer? AppDefaults => null;

        public PermissionLayer? WorkspaceProfile => null;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => registry.TryGet(sessionId);
    }

    private sealed class NullVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }
}
