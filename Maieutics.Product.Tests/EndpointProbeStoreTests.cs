using Maieutics.Providers.Probing;
using Maieutics.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

/// <summary>The endpoint probe cache persists atomically, expires by TTL, preserves learned
/// negative capabilities, and never fails on a corrupt file.</summary>
public sealed class EndpointProbeStoreTests
{
    [Fact]
    public void SavePersistsAcrossStoreInstances()
    {
        using var area = TemporaryWorkspace.Create();
        var path = Path.Combine(area.Path, "endpoint-probes.json");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var store = new EndpointProbeStore(path, time);
        var report = new EndpointProbeReport(
            new EndpointProbeCapabilities(true, false, true, true, false, true, true, false));

        var saved = store.Save("https://gateway.example/v1", "model-a", report);

        Assert.Equal("model-a", saved.Model);
        Assert.True(File.Exists(path));
        var reloaded = new EndpointProbeStore(path, time);
        var entry = reloaded.TryGet("https://gateway.example/v1", "model-a");
        Assert.NotNull(entry);
        Assert.True(entry.Capabilities.Responses);
        Assert.True(entry.Capabilities.FunctionCalling);
        Assert.False(entry.Capabilities.ChatCompletions);
    }

    [Fact]
    public void EntriesExpireAfterTheTtl()
    {
        using var area = TemporaryWorkspace.Create();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"), time);
        store.Save("https://gateway.example", "model-a",
            new EndpointProbeReport(new EndpointProbeCapabilities(true, false, false, false, false, false, false, false)));

        time.Advance(EndpointProbeStore.Ttl + TimeSpan.FromMinutes(1));

        Assert.Null(store.TryGet("https://gateway.example", "model-a"));
        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public void NegativeCapabilitiesSurviveALaterProbeReport()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        store.Save("https://gateway.example", "model-a",
            new EndpointProbeReport(new EndpointProbeCapabilities(true, false, false, false, false, false, false, false)));
        store.RecordNegative("https://gateway.example", "model-a", "ApplyPatch", "rejected");

        Assert.True(store.IsNegative("https://gateway.example", "model-a", "ApplyPatch"));

        // A fresh probe replaces the positive flags but keeps what the runtime learned.
        var replacement = store.Save("https://gateway.example", "model-a",
            new EndpointProbeReport(new EndpointProbeCapabilities(true, true, true, false, false, false, false, false)));
        Assert.Contains("ApplyPatch", replacement.Negative);
        Assert.True(replacement.Capabilities.ChatCompletions);
    }

    [Fact]
    public void ClearRemovesEntriesFromDisk()
    {
        using var area = TemporaryWorkspace.Create();
        var path = Path.Combine(area.Path, "probes.json");
        var store = new EndpointProbeStore(path);
        store.Save("https://gateway.example", "model-a",
            new EndpointProbeReport(new EndpointProbeCapabilities(true, false, false, false, false, false, false, false)));

        store.Clear();

        Assert.Empty(store.Snapshot());
        Assert.Empty(new EndpointProbeStore(path).Snapshot());
    }

    [Fact]
    public void ACorruptFileIsAnEmptyCache()
    {
        using var area = TemporaryWorkspace.Create();
        var path = Path.Combine(area.Path, "probes.json");
        File.WriteAllText(path, "{ not json");
        var store = new EndpointProbeStore(path);

        Assert.Empty(store.Snapshot());
        Assert.Null(store.TryGet("https://gateway.example", "model-a"));
    }

    [Fact]
    public void NegativeRecordForAnUnprobedPairCreatesAnEntry()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));

        store.RecordNegative("https://gateway.example", "model-a", "Reasoning", "rejected");

        var entry = store.TryGet("https://gateway.example", "model-a");
        Assert.NotNull(entry);
        Assert.True(entry.IsNegative("Reasoning"));
        Assert.Equal("rejected", entry.Detail);
    }
}
