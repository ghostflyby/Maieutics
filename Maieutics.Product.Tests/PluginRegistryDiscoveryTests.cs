using Maieutics.Plugins;

namespace Maieutics.Product.Tests;

public sealed class PluginRegistryDiscoveryTests
{
    private const string DenoJson = """
        {
          "name": "@acme/widget",
          "version": "1.0.0",
          "exports": { "./main": "./mod.ts" },
          "permissions": { "default": { "read": ["./"] } },
          "imports": { "@std/bytes": "jsr:@std/bytes@1" }
        }
        """;

    private const string MaieuticsJson = """
        {
          "isolation": "auto",
          "dependencies": ["base"],
          "entrypoints": { "main": ["./mod.ts"] },
          "actorRequester": "main"
        }
        """;

    [Fact(Timeout = 60_000)]
    public async Task BuildsDescriptorFromPublishedSiblingManifests()
    {
        var denoJson = Path.Combine(Path.GetTempPath(), $"mc-reg-{Guid.NewGuid():N}");
        var maieutics = $"{denoJson}-m";
        await File.WriteAllTextAsync(denoJson, DenoJson, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(maieutics, MaieuticsJson, TestContext.Current.CancellationToken);

        var descriptor = await PluginRegistryDiscovery.TryLoadJsrAsync(
            "@acme/widget",
            "jsr:@acme/widget@1.0.0",
            "deno",
            (url, _) => Task.FromResult<string?>(url.EndsWith("deno.json") ? denoJson : maieutics),
            [],
            TestContext.Current.CancellationToken);

        Assert.NotNull(descriptor);
        Assert.Equal("@acme/widget", descriptor.Id);
        Assert.Equal("@acme/widget", descriptor.Name);
        var item = Assert.Single(descriptor.Workers);
        Assert.Equal("https://jsr.io/@acme/widget/1.0.0/mod.ts", item.EntryUrl);
        Assert.Equal("jsr:@std/bytes@1", Assert.Single(descriptor.Imports).Value);
        Assert.Equal(["./"], descriptor.Permissions.Read.Values);
        Assert.Equal("main", descriptor.ActorRequester);
    }

    [Fact]
    public void BuildsDescriptorFromExtractedNpmPackageDirectory()
    {
        var packageDir = Path.Combine(Path.GetTempPath(), $"mc-npm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(packageDir, "deno.json"), DenoJson);
        File.WriteAllText(Path.Combine(packageDir, "maieutics.json"), MaieuticsJson);
        File.WriteAllText(Path.Combine(packageDir, "mod.ts"), "export const x = 1;\n");

        var descriptor = PluginRegistryDiscovery.TryLoadFromPackageDir(
            "@acme/widget", "npm:@acme/widget@1.0.0", packageDir, []);

        Assert.NotNull(descriptor);
        Assert.Equal("@acme/widget", descriptor.Id);
        Assert.Equal(packageDir, descriptor.RootDirectory);
        Assert.StartsWith("file://", descriptor.Workers[0].EntryUrl);
        Assert.EndsWith("/mod.ts", descriptor.Workers[0].EntryUrl);
        Assert.Equal("main", descriptor.ActorRequester);
    }

    [Fact]
    public void RejectsAnUnknownRegistryActorRequester()
    {
        var packageDir = Path.Combine(Path.GetTempPath(), $"mc-npm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(packageDir, "deno.json"), DenoJson);
        File.WriteAllText(
            Path.Combine(packageDir, "maieutics.json"),
            """{ "entrypoints": { "main": ["./mod.ts"] }, "actorRequester": "other" }""");
        var diagnostics = new List<string>();

        var descriptor = PluginRegistryDiscovery.TryLoadFromPackageDir(
            "@acme/widget", "npm:@acme/widget@1.0.0", packageDir, diagnostics);

        Assert.Null(descriptor);
        Assert.Contains("actorRequester", Assert.Single(diagnostics));
    }

    [Fact]
    public void RejectsRegistryPackagesThatClaimTheBuiltInNamespace()
    {
        var packageDir = Path.Combine(Path.GetTempPath(), $"mc-npm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(Path.Combine(packageDir, "maieutics.json"), "{}");
        var diagnostics = new List<string>();

        var descriptor = PluginRegistryDiscovery.TryLoadFromPackageDir(
            "builtin:spoof", "npm:builtin:spoof@1.0.0", packageDir, diagnostics);

        Assert.Null(descriptor);
        Assert.Contains(diagnostics, static diagnostic =>
            diagnostic.Contains("reserved builtin:*", StringComparison.Ordinal));
    }

    // A cold `deno info npm:chalk@5` performs a real registry fetch, so the budget
    // headroom matches the probe's own 120s subprocess budget under the 180s xUnit
    // Timeout; the CI registry pre-warm step keeps the steady-state pass fast.
    [Fact(Timeout = 180_000)]
    public async Task TryLoadNpmResolvesTheExtractedPackageAndReportsMissingManifests()
    {
        var diagnostics = new List<string>();
        // chalk is a real npm package without a maieutics.json: the toolchain
        // mediation must resolve and extract it, then the loader reports the
        // missing plugin declaration rather than a resolution failure.
        var descriptor = await PluginRegistryDiscovery.TryLoadNpmAsync(
            "chalk", "npm:chalk@5", "deno", diagnostics, TestContext.Current.CancellationToken);

        Assert.Null(descriptor);
        Assert.Contains("maieutics.json", Assert.Single(diagnostics));
    }

    [Fact(Timeout = 60_000)]
    public async Task RejectsVersionRangesWithADiagnostic()
    {
        var diagnostics = new List<string>();
        var descriptor = await PluginRegistryDiscovery.TryLoadJsrAsync(
            "@acme/widget",
            "jsr:@acme/widget@^1",
            "deno",
            (_, _) => Task.FromResult<string?>(null),
            diagnostics,
            TestContext.Current.CancellationToken);

        Assert.Null(descriptor);
        Assert.Contains("exact version", Assert.Single(diagnostics));
    }

    [Fact(Timeout = 60_000)]
    public async Task ReturnsNullWhenThePackagePublishesNoMaieuticsJson()
    {
        var denoJson = Path.Combine(Path.GetTempPath(), $"mc-reg-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(denoJson, DenoJson, TestContext.Current.CancellationToken);

        var diagnostics = new List<string>();
        var descriptor = await PluginRegistryDiscovery.TryLoadJsrAsync(
            "@acme/widget",
            "jsr:@acme/widget@1.0.0",
            "deno",
            (url, _) => Task.FromResult(url.EndsWith("deno.json") ? denoJson : null),
            diagnostics,
            TestContext.Current.CancellationToken);

        Assert.Null(descriptor);
        Assert.Contains("maieutics.json", Assert.Single(diagnostics));
    }

    [Fact(Timeout = 60_000)]
    public async Task ReturnsNullForNonJsrKinds()
    {
        var diagnostics = new List<string>();
        var descriptor = await PluginRegistryDiscovery.TryLoadJsrAsync(
            "chalk", "npm:chalk@5", "deno", (_, _) => Task.FromResult<string?>(null), diagnostics,
            TestContext.Current.CancellationToken);

        Assert.Null(descriptor);
        Assert.Contains("only jsr:", Assert.Single(diagnostics));
    }
}
