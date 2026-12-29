using System.Text;

namespace Maieutics.Product.Tests;

public sealed class BundledAssetsTests
{
    [Fact]
    public void ResolveExternalRoot_PrefersEnvOverride_ThenUnixFhsAndPortableLayouts()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"mc-assets-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var envShare = Path.Combine(tempRoot, "env-share");
            Directory.CreateDirectory(Path.Combine(envShare, "Skills"));

            var prefix = Path.Combine(tempRoot, "prefix");
            var binDir = Path.Combine(prefix, "bin");
            var fhsShare = Path.Combine(prefix, "share", "maieutics");
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(Path.Combine(fhsShare, "Browser"));
            var exePath = Path.Combine(binDir, "maieutics");
            File.WriteAllText(exePath, string.Empty);

            // 1. Explicit MAIEUTICS_SHARE_DIR wins over executable-relative share.
            Assert.Equal(
                Path.GetFullPath(envShare),
                BundledAssets.ResolveExternalRoot(envShare, exePath, binDir));

            // 2. Unix / Homebrew FHS layout: <prefix>/bin/maieutics -> <prefix>/share/maieutics.
            Assert.Equal(
                Path.GetFullPath(fhsShare),
                BundledAssets.ResolveExternalRoot(null, exePath, binDir));

            // 3. Symlinked bin entry resolves Cellar-style <realExeDir>/../share/maieutics.
            if (!OperatingSystem.IsWindows())
            {
                var linkedBinDir = Path.Combine(tempRoot, "linked-bin");
                Directory.CreateDirectory(linkedBinDir);
                var linkPath = Path.Combine(linkedBinDir, "maieutics");
                File.CreateSymbolicLink(linkPath, exePath);
                Assert.Equal(
                    Path.GetFullPath(fhsShare),
                    BundledAssets.ResolveExternalRoot(null, linkPath, linkedBinDir));
            }

            // 4. Side-by-side portable layout: <dir>/share/maieutics.
            var portableDir = Path.Combine(tempRoot, "portable");
            var portableShare = Path.Combine(portableDir, "share", "maieutics");
            Directory.CreateDirectory(Path.Combine(portableShare, "Deno"));
            var portableExe = Path.Combine(portableDir, "maieutics");
            File.WriteAllText(portableExe, string.Empty);
            Assert.Equal(
                Path.GetFullPath(portableShare),
                BundledAssets.ResolveExternalRoot(null, portableExe, portableDir));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OpenReadAndList_MergeExternalAndEmbeddedFixturesAndRejectPathTraversal()
    {
        var testAssembly = typeof(BundledAssetsTests).Assembly;
        var tempRoot = Path.Combine(Path.GetTempPath(), $"mc-assets-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var externalOnlyFile = Path.Combine(tempRoot, "BundledTest", "external-only.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(externalOnlyFile) ?? tempRoot);
            File.WriteAllText(externalOnlyFile, "external-only-content", Encoding.UTF8);

            var listed = BundledAssets.List("BundledTest/", tempRoot, testAssembly);
            Assert.Equal(
                ["BundledTest/embedded-only.txt", "BundledTest/external-only.txt", "BundledTest/shared.txt"],
                listed);

            // External file resolves from disk, while unoverridden siblings fall back per-file to embedded fixtures.
            Assert.Equal("external-only-content", ReadText(BundledAssets.OpenRead("BundledTest/external-only.txt", tempRoot, testAssembly)));
            Assert.Equal("embedded-only-content", ReadText(BundledAssets.OpenRead("BundledTest/embedded-only.txt", tempRoot, testAssembly)).TrimEnd());
            Assert.Equal("embedded-default-content", ReadText(BundledAssets.OpenRead("BundledTest/shared.txt", tempRoot, testAssembly)).TrimEnd());

            // Overriding an embedded name deduplicates in List and prefers the external file in OpenRead.
            var sharedOverride = Path.Combine(tempRoot, "BundledTest", "shared.txt");
            File.WriteAllText(sharedOverride, "external-override-content", Encoding.UTF8);
            var merged = BundledAssets.List("BundledTest/", tempRoot, testAssembly);
            Assert.Equal(
                ["BundledTest/embedded-only.txt", "BundledTest/external-only.txt", "BundledTest/shared.txt"],
                merged);
            Assert.Equal("external-override-content", ReadText(BundledAssets.OpenRead("BundledTest/shared.txt", tempRoot, testAssembly)));

            Assert.Throws<InvalidDataException>(() =>
                BundledAssets.OpenRead("../escape.txt", tempRoot, testAssembly));
            Assert.Throws<InvalidDataException>(() =>
                BundledAssets.OpenRead(@"BundledTest\shared.txt", tempRoot, testAssembly));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ProductAssets_AreResolvedConsistentlyForActivePackagingMode()
    {
        var embeddedNames = typeof(BundledAssets).Assembly.GetManifestResourceNames()
            .Where(static name =>
                name.StartsWith("Browser/", StringComparison.Ordinal) ||
                name.StartsWith("Deno/", StringComparison.Ordinal) ||
                name.StartsWith("Skills/", StringComparison.Ordinal))
            .ToArray();
        var externalShareRoot = BundledAssets.ResolveExternalRoot(
            configuredShareDir: null,
            processPath: Environment.ProcessPath,
            baseDirectory: AppContext.BaseDirectory);

        if (embeddedNames.Length == 0)
        {
            // External packaging mode: product assets live under share/maieutics/ with no embedded copies.
            Assert.NotNull(externalShareRoot);
            Assert.True(File.Exists(Path.Combine(externalShareRoot, "Skills", "index.tsv")));
            Assert.True(File.Exists(Path.Combine(externalShareRoot, "Deno", "maieutics-deno-repl", "deno.json")));
        }
        else
        {
            // Embedded packaging mode: product assets are embedded in the host assembly.
            Assert.Contains("Skills/index.tsv", embeddedNames);
            Assert.Contains("Deno/maieutics-deno-repl/deno.json", embeddedNames);
        }

        var assets = TestApplicationPaths.BundledAssets;
        Assert.Contains("Skills/index.tsv", assets.List("Skills/"));
        Assert.Contains("Deno/maieutics-deno-repl/deno.json", assets.List("Deno/"));
        using var skillsIndex = assets.OpenRead("Skills/index.tsv");
        Assert.NotNull(skillsIndex);
    }

    private static string ReadText(Stream? stream)
    {
        Assert.NotNull(stream);
        using (stream)
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            return reader.ReadToEnd();
    }
}
