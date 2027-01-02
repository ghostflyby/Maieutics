using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class VariableInterpolationTests
{
    [Fact]
    public void PatternsWithoutTokensPassThroughUnchanged()
    {
        var table = CreateTable();

        Assert.Equal("/etc/ssl/certs", table.Expand("/etc/ssl/certs"));
        Assert.Equal("localhost:8080", table.Expand("localhost:8080"));
        Assert.Equal("", table.Expand(""));
    }

    [Fact]
    public void EnvVariablesResolveFromTheKernelEnvironment()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_CACHE"] = "/tmp/maieutics-test-cache"
        });
        var table = CreateTable();

        Assert.Equal("/tmp/maieutics-test-cache/esbuild", table.Expand("${env.MAIEUTICS_TEST_CACHE}/esbuild"));
    }

    [Fact]
    public void FixedVarVariablesResolveFromTheTable()
    {
        var table = CreateTable(fixedVariables: new Dictionary<string, string>
        {
            ["dataDir"] = "/Library/Application Support/Maieutics"
        });

        Assert.Equal("/Library/Application Support/Maieutics/maieutics.json", table.Expand("${var.dataDir}/maieutics.json"));
    }

    [Fact]
    public void WorkspaceVariableResolvesThroughTheSourceSeam()
    {
        var table = CreateTable(workspace: "/ws");

        Assert.Equal("/ws/cache", table.Expand("${var.workspace}/cache"));
    }

    [Fact]
    public void MultipleTokensInOnePatternExpandLeftToRight()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_TMP"] = "/tmp"
        });
        var table = CreateTable(workspace: "/ws");

        Assert.Equal("/ws/tmp/x", table.Expand("${var.workspace}${env.MAIEUTICS_TEST_TMP}/x"));
    }

    [Fact]
    public void UnknownEnvVariableFailsWithTypedError()
    {
        var table = CreateTable();

        var expand = () => table.Expand("${env.MAIEUTICS_VARIABLE_THAT_DOES_NOT_EXIST}");

        Assert.Equal("permission_variable_unknown", Assert.ThrowsAny<PermissionException>(expand.Invoke).Code);
    }

    [Fact]
    public void UnknownVarVariableFailsWithTypedError()
    {
        var table = CreateTable();

        var expand = () => table.Expand("${var.missing}");

        Assert.Equal("permission_variable_unknown", Assert.ThrowsAny<PermissionException>(expand.Invoke).Code);
    }

    [Fact]
    public void UnclosedTokenFailsWithTypedError()
    {
        var table = CreateTable();

        var expand = () => table.Expand("${env.HOME");

        Assert.Equal("permission_variable_malformed", Assert.ThrowsAny<PermissionException>(expand.Invoke).Code);
    }

    [Theory]
    [InlineData("${other.x}")]
    [InlineData("${x}")]
    [InlineData("${}")]
    [InlineData("${env.}")]
    [InlineData("${other.x:-fallback}")]
    [InlineData("${var.:-fallback}")]
    public void NonNamespaceTokensFailWithTypedError(string pattern)
    {
        var table = CreateTable();

        var expand = () => table.Expand(pattern);

        Assert.Equal("permission_variable_malformed", Assert.ThrowsAny<PermissionException>(expand.Invoke).Code);
    }

    [Fact]
    public void FallbackSyntaxUsesDefaultWhenUnsetOrEmptyAndSupportsNesting()
    {
        var home = Path.Combine(Path.GetTempPath(), "alice");
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["EMPTY_VAR"] = "",
            ["SET_VAR"] = "/custom/cargo"
        };
        var table = CreateTable(getEnvironmentVariable: name => env.GetValueOrDefault(name));

        Assert.Equal("/custom/cargo", table.Expand("${env.SET_VAR:-${var.home}/.cargo}"));
        Assert.Equal($"{home}/.cargo", table.Expand("${env.MISSING_VAR:-${var.home}/.cargo}"));
        Assert.Equal($"{home}/.cargo", table.Expand("${env.EMPTY_VAR:-${var.home}/.cargo}"));
        Assert.Equal($"{home}/go/pkg/mod", table.Expand("${env.GOMODCACHE:-${env.GOPATH:-${var.home}/go}/pkg/mod}"));
        Assert.Equal("", table.Expand("${env.OPTIONAL_VAR:-}"));
    }

    [Fact]
    public void BuiltInPlatformVariablesAndGlobalCustomVariablesResolve()
    {
        var home = Path.Combine(Path.GetTempPath(), "alice");
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local"),
            ["XDG_CACHE_HOME"] = "/tmp/xdg-cache",
            ["XDG_CONFIG_HOME"] = "/tmp/xdg-config"
        };
        var source = new CustomVariableSource(new Dictionary<string, string>
        {
            ["toolchainCache"] = "${var.home}/.toolchains"
        });
        var table = new VariableTable(source, getEnvironmentVariable: name => env.GetValueOrDefault(name));

        Assert.Equal(home, table.Expand("${var.home}"));
        Assert.Equal($"{home}/.toolchains/swift", table.Expand("${var.toolchainCache}/swift"));
        var launch = Path.Combine(home, "launch-123");
        var withTemp = table.ForLaunch(launch, new Dictionary<string, string?>());
        Assert.Equal($"{launch}/clang", withTemp.Expand("${var.tempDir}/clang"));
        if (OperatingSystem.IsMacOS())
            Assert.Equal(Path.Combine(home, "Library", "Caches"), table.Expand("${var.cacheDir}"));
        else if (OperatingSystem.IsWindows())
            Assert.Equal(env["LOCALAPPDATA"], table.Expand("${var.cacheDir}"));
        else if (OperatingSystem.IsLinux())
            Assert.Equal("/tmp/xdg-cache", table.Expand("${var.cacheDir}"));
    }

    [Fact]
    public void PermissionsOptionsRejectReservedCustomVariableNames()
    {
        var options = new MaieuticsPermissionsOptions
        {
            Variables = new Dictionary<string, string> { ["home"] = "/override" }
        };
        Assert.Throws<ArgumentException>(options.Validate);

        var projectOverride = new MaieuticsPermissionsOptions
        {
            Variables = new Dictionary<string, string> { ["project.app"] = "/override" }
        };
        Assert.Throws<ArgumentException>(projectOverride.Validate);

        var valid = new MaieuticsPermissionsOptions
        {
            Variables = new Dictionary<string, string> { ["swiftCache"] = "${var.cacheDir}/org.swift.swiftpm" }
        };
        valid.Validate();
    }

    private sealed class CustomVariableSource(IReadOnlyDictionary<string, string> values) : IPermissionVariableSource
    {
        public string? GetVariable(string name) => values.GetValueOrDefault(name);
    }

    private static VariableTable CreateTable(
        string? workspace = null,
        IReadOnlyDictionary<string, string>? fixedVariables = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        return new VariableTable(
            new FakeVariableSource(workspace),
            fixedVariables,
            getEnvironmentVariable);
    }

    private sealed class FakeVariableSource(string? workspace) : IPermissionVariableSource
    {
        public string? GetVariable(string name)
        {
            return name == "workspace" ? workspace : null;
        }
    }

    private sealed class EnvironmentVariableScope : IDisposable
    {
        private readonly Dictionary<string, string?> _original = new(StringComparer.Ordinal);

        internal EnvironmentVariableScope(IReadOnlyDictionary<string, string?> values)
        {
            foreach (var (name, value) in values)
            {
                _original.Add(name, Environment.GetEnvironmentVariable(name));
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        public void Dispose()
        {
            foreach (var (name, value) in _original) Environment.SetEnvironmentVariable(name, value);
        }
    }
}
