using Maieutics.Providers.Probing;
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
        store.Save("https://GATEWAY.example:443/", "model-a",
            new EndpointProbeReport(EndpointProbeCapabilities.None with { ApplyPatch = true }));
        Assert.False(store.IsNegative("https://gateway.example", "model-a", "ApplyPatch"));
    }

    [Fact]
    public void IndependentRejectionsAndExplicitProbesDoNotExtendEachOthersLifetime()
    {
        using var area = TemporaryWorkspace.Create();
        var path = Path.Combine(area.Path, "probes.json");
        var time = new FakeTimeProvider();
        var store = new EndpointProbeStore(path, time);
        const string endpoint = "https://gateway.example";
        const string model = "model-a";
        var report = new EndpointProbeReport(EndpointProbeCapabilities.None with { Responses = true });
        store.Save(endpoint, model, report);
        store.RecordNegative(endpoint, model, "Reasoning", "rejected");
        time.Advance(TimeSpan.FromHours(12));
        store.RecordNegative(endpoint, model, "ApplyPatch", "rejected");
        time.Advance(TimeSpan.FromHours(12));
        var reopened = new EndpointProbeStore(path, time);
        var entry = Assert.IsType<EndpointProbeEntry>(reopened.TryGet(endpoint, model));
        Assert.False(entry.Capabilities.Responses);
        Assert.False(entry.IsNegative("Reasoning"));
        Assert.True(entry.IsNegative("ApplyPatch"));
        Assert.False(reopened.IsNegative(endpoint, "model-b", "ApplyPatch"));
        reopened.Save(endpoint, model, report);
        time.Advance(TimeSpan.FromHours(12));
        Assert.False(reopened.IsNegative(endpoint, model, "ApplyPatch"));
        Assert.True(Assert.Single(reopened.Snapshot()).Capabilities.Responses);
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
