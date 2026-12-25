using System.Text.Json;
using Maieutics.Frontend;
using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class PluginViewTests
{
    [Theory(Timeout = 60_000)]
    [InlineData("workspace", true)]
    [InlineData("session", true)]
    [InlineData("session", false)]
    public async Task IndependentViewsBindTheApprovedToolAndScope(string scope, bool allowTool)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The simulated host uses a Unix socket.");
        var token = TestContext.Current.CancellationToken;
        await using var root = TempArea.Create("plugin-view");
        await File.WriteAllTextAsync(Path.Combine(root.Path, "deno.json"),
            """{"name":"@test/view","version":"1.0.0"}""", token);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "maieutics.json"), allowTool
            ? """{"entrypoints":{"ui":"form.json"},"capabilities":["tools.invoke"]}"""
            : """{"entrypoints":{"ui":"form.json"}}""", token);
        await File.WriteAllTextAsync(Path.Combine(root.Path, "form.json"), $$"""
            {"scope":"{{scope}}","slots":["sidebarView","inspectorTab","composerAction","toolbarAction"],
             "fields":[{"name":"note","required":true}],"submitTool":"inspect"}
            """, token);
        var approvals = PluginApprovalSeeds.SeedLocalPlugins(root.Path);
        try
        {
            await using var harness = await PluginHostInvokeTests.CreateHarnessAsync(root.Path, token, approvals);
            var manager = harness.Manager;
            var session = Guid.NewGuid().ToString("N");
            var other = Guid.NewGuid().ToString("N");
            var calls = 0;
            var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextBegan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var nextRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var views = new PluginViewService(
                manager,
                formToolExecutor: async (tool, arguments, caller, cancel) =>
                {
                    var call = Interlocked.Increment(ref calls);
                    Assert.Equal("inspect", tool);
                    Assert.Equal("hello", arguments.GetProperty("note").GetString());
                    Assert.Equal(session, caller);
                    var entered = call == 1 ? began : nextBegan;
                    var released = call == 1 ? release : nextRelease;
                    entered.TrySetResult();
                    await released.Task.WaitAsync(cancel);
                    return JsonSerializer.SerializeToElement(new { ok = true });
                });
            var adapter = new FrontendPluginSurface(manager, views);
            var plugin = Assert.Single(adapter.GetPluginSurfaces(workspaceRoot: null));
            Assert.Equal(0, Assert.Single(manager.ListPluginApprovals()).WorkerCount);
            Assert.Equal(scope, plugin.Scope);
            Assert.Equal(4, plugin.Slots?.Count);
            Task<FrontendPluginViewResponse> Change(string action, string? id = null, JsonElement? values = null,
                string? address = null, string workspace = "project") =>
                adapter.ChangeViewAsync(plugin.Id, address ?? session, workspace, new(action, id, values), token);
            var first = (await Change("mount")).ViewId;
            var second = (await Change("mount")).ViewId;
            Assert.NotEqual(first, second);
            var values = JsonSerializer.SerializeToElement(new { note = "hello" });
            await Assert.ThrowsAsync<FrontendFailureException>(() =>
                Change("update", first, values, other, scope == "session" ? "project" : "elsewhere"));
            await Assert.ThrowsAsync<FrontendFailureException>(() =>
                Change("submit", first, JsonSerializer.SerializeToElement(new { tool = "unexpected" })));
            await Change("update", first, values);
            await Change("cancel", second);
            await Assert.ThrowsAsync<FrontendFailureException>(() => Change("submit", second, values));
            if (!allowTool)
            {
                await Assert.ThrowsAsync<FrontendFailureException>(() => Change("submit", first));
                Assert.Equal(0, calls);
                return;
            }
            var pending = Change("submit", first);
            await began.Task.WaitAsync(token);
            await Assert.ThrowsAsync<FrontendFailureException>(() => Change("submit", first));
            release.SetResult();
            Assert.Equal("submitted", (await pending).State);
            await Assert.ThrowsAsync<FrontendFailureException>(() => Change("submit", first, values));
            Assert.Equal(1, calls);
            var third = (await Change("mount")).ViewId;
            pending = Change("submit", third, values);
            await nextBegan.Task.WaitAsync(token);
            await Change("unmount", third);
            await Assert.ThrowsAsync<FrontendFailureException>(() => pending);
            var fourth = (await Change("mount")).ViewId;
            Assert.NotNull(manager.ForWorkspace(null).GetUiFormTemplate(plugin.Id));
            await manager.RevokeAsync(plugin.Id, token);
            Assert.Null(manager.ForWorkspace(null).GetUiFormTemplate(plugin.Id));
            await Assert.ThrowsAnyAsync<FrontendFailureException>(() => Change("mount"));
            await Assert.ThrowsAsync<FrontendFailureException>(() => Change("submit", fourth, values));
            Assert.Equal(2, calls);
            await manager.ApproveAsync(plugin.Id, token);
            Assert.NotNull(manager.ForWorkspace(null).GetUiFormTemplate(plugin.Id));
            await Change("mount");
        }
        finally
        {
            File.Delete(approvals);
        }
    }
}
