using System.Text;
using Maieutics.Processes;
using Maieutics.Secrets;

namespace Maieutics.Product.Tests;

public sealed class SecretStoreTests
{
    [Fact(Timeout = 15_000)]
    public async Task RestrictedFileSecretStoreRoundTripsAndAppliesMode0600()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"maieutics-secret-test-{Guid.NewGuid():N}");
        try
        {
            var store = new RestrictedFileSecretStore(tempRoot);
            var key = new SecretKey("chatgpt", "default");
            var payload = Encoding.UTF8.GetBytes("{\"accessToken\":\"tok-1\"}");

            Assert.Null(await store.TryGetAsync(key, TestContext.Current.CancellationToken));
            await store.SetAsync(key, payload, TestContext.Current.CancellationToken);

            var read = await store.TryGetAsync(key, TestContext.Current.CancellationToken);
            Assert.NotNull(read);
            Assert.Equal(payload, read);

            if (!OperatingSystem.IsWindows())
            {
                var files = Directory.GetFiles(tempRoot, "*.secret");
                Assert.Single(files);
                var mode = File.GetUnixFileMode(files[0]);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                var dirMode = File.GetUnixFileMode(tempRoot);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, dirMode);
            }

            Assert.True(await store.DeleteAsync(key, TestContext.Current.CancellationToken));
            Assert.False(await store.DeleteAsync(key, TestContext.Current.CancellationToken));
            Assert.Null(await store.TryGetAsync(key, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void SecretScopeIsolatesCustomDataRootsFromDefault()
    {
        var defaultScope = SecretStoreScope.ForDataRoot("/tmp/default", isCustomDataRoot: false);
        var customA = SecretStoreScope.ForDataRoot("/tmp/maieutics-a", isCustomDataRoot: true);
        var customB = SecretStoreScope.ForDataRoot("/tmp/maieutics-b", isCustomDataRoot: true);

        Assert.Equal(SecretStoreScope.DefaultPrefix, defaultScope);
        Assert.NotEqual(defaultScope, customA);
        Assert.NotEqual(customA, customB);
        Assert.Equal(customA, SecretStoreScope.ForDataRoot("/tmp/maieutics-a", isCustomDataRoot: true));
    }

    [Fact]
    public void SecretKeyRejectsTraversalAndBlankSegments()
    {
        Assert.Throws<ArgumentException>(() => new SecretKey("../escape", "default"));
        Assert.Throws<ArgumentException>(() => new SecretKey("chatgpt", "../other"));
        Assert.Throws<ArgumentException>(() => new SecretKey("chatgpt", "a/b"));
        Assert.Throws<ArgumentException>(() => new SecretKey("", "default"));
    }

    [Fact]
    public void ProcessReadProtectionCoversCodexCredentialsDirectory()
    {
        var home = Path.Combine(Path.GetTempPath(), "maieutics-fake-home");
        var protectedPaths = ProcessReadProtection.CaptureOptional([], home, null, null);
        Assert.Contains(Path.Combine(home, ".codex"), protectedPaths);
    }

    [Fact(Timeout = 15_000)]
    public async Task NativePlatformSecretStoreRoundTripsInIsolatedScope()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"maieutics-native-secret-{Guid.NewGuid():N}");
        var scope = $"ai.maieutics.test.{Guid.NewGuid():N}"[..32];
        var key = new SecretKey("chatgpt", "roundtrip");
        var payload = Encoding.UTF8.GetBytes("{\"accessToken\":\"large-" + new string('x', 3200) + "\"}");

        try
        {
            ISecretStore? store = null;
            if (OperatingSystem.IsMacOS())
                store = new MacOsKeychainSecretStore(scope);
            else if (OperatingSystem.IsWindows())
                store = new WindowsDpapiSecretStore(tempRoot, scope);

            if (store is null)
                Assert.Skip("No macOS or Windows native secret store on this platform.");

            try
            {
                await store.SetAsync(key, payload, TestContext.Current.CancellationToken);
                var read = await store.TryGetAsync(key, TestContext.Current.CancellationToken);
                Assert.NotNull(read);
                Assert.Equal(payload, read);

                var updated = Encoding.UTF8.GetBytes("{\"accessToken\":\"updated\"}");
                await store.SetAsync(key, updated, TestContext.Current.CancellationToken);
                Assert.Equal(updated, await store.TryGetAsync(key, TestContext.Current.CancellationToken));

                Assert.True(await store.DeleteAsync(key, TestContext.Current.CancellationToken));
                Assert.Null(await store.TryGetAsync(key, TestContext.Current.CancellationToken));
            }
            catch (SecretStoreException exception) when (OperatingSystem.IsMacOS() &&
                                                         exception.Kind is SecretStoreFailureKind.AccessDenied or SecretStoreFailureKind.Unavailable)
            {
                Assert.Skip($"macOS Keychain is unavailable in this test environment: {exception.Message}");
            }
            finally
            {
                try
                {
                    await store.DeleteAsync(key, TestContext.Current.CancellationToken);
                }
                catch (SecretStoreException)
                {
                    // Best-effort cleanup.
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
