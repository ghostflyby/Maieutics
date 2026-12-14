using System.Text.Json;
using Maieutics.Control;
using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

internal static class PluginProviderFixture
{
    internal static CancellationTokenSource Budget(CancellationToken token)
    {
        var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        return budget;
    }

    internal static string SeedApprovals(string root, string area)
    {
        var path = Path.Combine(area, "approvals.json");
        File.Move(PluginApprovalSeeds.SeedLocalPlugins(root), path);
        return path;
    }

    internal static void RequireSimulatedHost()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The simulated host uses the Unix fake-Deno harness.");
    }

    internal static async Task WritePluginAsync(string root, string manifest, CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "deno.json"), """{"name":"@test/prompts","version":"0.1.0"}""", token);
        await File.WriteAllTextAsync(Path.Combine(root, "maieutics.json"), manifest, token);
        await File.WriteAllTextAsync(Path.Combine(root, "mod.ts"), "export const value = 1;", token);
    }

    internal static async Task<ReplEnvelope> ReadInvokeAsync(PluginHostInvokeTests.HostHarness harness, string point, CancellationToken token)
    {
        var json = await harness.Host.ReadSentAsync(token);
        var envelope = JsonSerializer.Deserialize(json, ReplControlJsonContext.Default.ReplEnvelope) ??
            throw new InvalidOperationException("Missing host invoke envelope.");
        Assert.Equal(ReplMessageType.HostInvoke, envelope.Type);
        Assert.Equal(point, envelope.Payload?.GetProperty("extensionPoint").GetString());
        return envelope;
    }

    internal static void Reply(PluginHostManager manager, ReplEnvelope invoke, string json, bool error = false)
    {
        using var payload = JsonDocument.Parse(json);
        manager.HandleHostMessage(JsonSerializer.Serialize(new ReplEnvelope(1,
            error ? ReplMessageType.HostInvokeError : ReplMessageType.HostInvokeResult, invoke.CorrelationId, payload.RootElement),
            ReplControlJsonContext.Default.ReplEnvelope));
    }
}
