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
    public void OpenReadAndList_ReadExternalShareAndRejectPathTraversal()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"mc-assets-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var denoFile = Path.Combine(tempRoot, "Deno", "shared", "sample.ts");
            var skillFile = Path.Combine(tempRoot, "Skills", "index.tsv");
            Directory.CreateDirectory(Path.GetDirectoryName(denoFile) ?? tempRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(skillFile) ?? tempRoot);
            File.WriteAllText(denoFile, "export const value = 42;", Encoding.UTF8);
            File.WriteAllText(skillFile, "demo\tdesc\t\t\t\n", Encoding.UTF8);

            var listed = BundledAssets.List("Deno/", tempRoot, typeof(BundledAssets).Assembly);
            Assert.Contains("Deno/shared/sample.ts", listed);
            Assert.Contains("Deno/maieutics-deno-repl/deno.json", listed);
            Assert.Equal(listed.Count, listed.Distinct(StringComparer.Ordinal).Count());

            using var stream = BundledAssets.OpenRead("Skills/index.tsv", tempRoot, typeof(BundledAssets).Assembly);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            Assert.Equal("demo\tdesc\t\t\t\n", reader.ReadToEnd());

            // Partial external override still falls back per-file to embedded siblings.
            using var embeddedSibling = BundledAssets.OpenRead(
                "Deno/maieutics-deno-repl/deno.json",
                tempRoot,
                typeof(BundledAssets).Assembly);
            Assert.NotNull(embeddedSibling);

            // Duplicate external override of an existing embedded name appears once in List
            // and OpenRead returns the external copy.
            var replOverride = Path.Combine(tempRoot, "Deno", "maieutics-deno-repl", "deno.json");
            Directory.CreateDirectory(Path.GetDirectoryName(replOverride) ?? tempRoot);
            File.WriteAllText(replOverride, "{\"override\":true}", Encoding.UTF8);
            var merged = BundledAssets.List("Deno/", tempRoot, typeof(BundledAssets).Assembly);
            Assert.Single(merged, name => name == "Deno/maieutics-deno-repl/deno.json");
            using var overrideStream = BundledAssets.OpenRead(
                "Deno/maieutics-deno-repl/deno.json",
                tempRoot,
                typeof(BundledAssets).Assembly);
            Assert.NotNull(overrideStream);
            using var overrideReader = new StreamReader(overrideStream, Encoding.UTF8);
            Assert.Equal("{\"override\":true}", overrideReader.ReadToEnd());

            Assert.Throws<InvalidDataException>(() =>
                BundledAssets.OpenRead("../escape.txt", tempRoot, typeof(BundledAssets).Assembly));
            Assert.Throws<InvalidDataException>(() =>
                BundledAssets.OpenRead(@"Deno\shared\sample.ts", tempRoot, typeof(BundledAssets).Assembly));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
