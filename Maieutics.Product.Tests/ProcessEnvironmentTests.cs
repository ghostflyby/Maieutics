using Maieutics.Execution;
using Maieutics.Permissions;
using Maieutics.Processes;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class ProcessEnvironmentTests
{
    [Fact]
    public void SandboxTemporaryVariablesComeFromTheSameEnvironmentPolicy()
    {
        var policy = Build((PermissionKind.Env, new PermissionKindRules
        {
            Allow = ["TMPDIR", "TMP"], Deny = ["TMP"]
        }));
        var temporary = Path.Combine(Path.GetTempPath(), "launch-owned");
        var environment = ProcessEnvironment.CaptureSandbox(policy, temporary);
        Assert.Equal(temporary, Assert.Contains("TMPDIR", environment));
        Assert.DoesNotContain("TMP", environment.Keys);
        Assert.DoesNotContain("TEMP", environment.Keys);
    }

    [Fact]
    public void SandboxedTerminalStateIsPrivateAndRespectsEnvironmentDenials()
    {
        var temporary = Path.Combine(Path.GetTempPath(), "terminal");
        var defaults = ProcessEnvironment.CaptureSandbox(EffectivePolicy.Default, temporary, hasTerminal: true);
        Assert.Equal(Path.Combine(temporary, "state"), Assert.Contains("XDG_STATE_HOME", defaults));
        var policy = Build((PermissionKind.Env, new PermissionKindRules { Deny = ["XDG_STATE_HOME"] }));
        var restricted = ProcessEnvironment.CaptureSandbox(policy, temporary, hasTerminal: true);
        Assert.DoesNotContain("XDG_STATE_HOME", restricted.Keys);
    }

    [Fact]
    public void DefaultPolicyYieldsTheDefaultAllowlistWithTermPinned()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_ONLY"] = "should-not-appear"
        });
        Environment.SetEnvironmentVariable("MAIEUTICS_TEST_ALSO_ABSENT", null);
        var policy = EffectivePolicy.Default;

        var environment = ProcessEnvironment.Capture(policy);

        Assert.Equal(ProcessEnvironment.TermName, Assert.Contains("TERM", environment));
        Assert.False(environment.ContainsKey("MAIEUTICS_TEST_ONLY"));
        Assert.False(environment.ContainsKey("MAIEUTICS_TEST_ALSO_ABSENT"));
    }

    [Fact]
    public void PolicyEnvGrantsRestrictTheChildEnvironment()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_KEEP"] = "kept",
            ["MAIEUTICS_TEST_DROP"] = "dropped"
        });
        var policy = Build(
            (PermissionKind.Env, new PermissionKindRules { Allow = ["MAIEUTICS_TEST_KEEP"] }));

        var environment = ProcessEnvironment.Capture(policy);

        Assert.Equal("kept", Assert.Contains("MAIEUTICS_TEST_KEEP", environment));
        Assert.False(environment.ContainsKey("MAIEUTICS_TEST_DROP"));
        Assert.True(environment.ContainsKey("TERM"));
    }

    [Fact]
    public void EmptyEnvGrantsFallBackToTheDefaultAllowlist()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["MAIEUTICS_TEST_DROP"] = "dropped"
        });
        var policy = Build(
            (PermissionKind.Env, new PermissionKindRules { Allow = [] }));

        var environment = ProcessEnvironment.Capture(policy);

        Assert.Equal("/usr/bin", Assert.Contains("PATH", environment));
        Assert.False(environment.ContainsKey("MAIEUTICS_TEST_DROP"));
    }

    [Fact]
    public void ProfileDenyRemovesBaselineAllowedNames()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_KEEP"] = "kept",
            ["MAIEUTICS_TEST_DROP"] = "dropped"
        });
        // Baseline grants both names; the workspace profile denies one of them. Denials win
        // (AGENTS.md invariant 20), so the child must not see the denied variable.
        var policy = PermissionLayerStore.Build(
        [
            new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [PermissionKind.Env] = new()
                    {
                        Allow = ["MAIEUTICS_TEST_KEEP", "MAIEUTICS_TEST_DROP"]
                    }
                }
            },
            new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [PermissionKind.Env] = new() { Deny = ["MAIEUTICS_TEST_DROP"] }
                }
            }
        ], new VariableTable(new FakeVariableSource()));

        var environment = ProcessEnvironment.Capture(policy);

        Assert.Equal("kept", Assert.Contains("MAIEUTICS_TEST_KEEP", environment));
        Assert.False(environment.ContainsKey("MAIEUTICS_TEST_DROP"));
    }

    [Fact]
    public void EnvDenyRemovesExactlyTheDeniedName()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_KEEP"] = "kept",
            ["MAIEUTICS_TEST_KEEP_TOO"] = "kept-too"
        });
        // env names match exactly (the kind's match mode): one deny removes the named variable
        // only, never a longer name that merely shares its prefix.
        var policy = Build(
            (PermissionKind.Env, new PermissionKindRules
            {
                Allow = ["MAIEUTICS_TEST_KEEP", "MAIEUTICS_TEST_KEEP_TOO"],
                Deny = ["MAIEUTICS_TEST_KEEP"]
            }));

        var environment = ProcessEnvironment.Capture(policy);

        Assert.False(environment.ContainsKey("MAIEUTICS_TEST_KEEP"));
        Assert.Equal("kept-too", Assert.Contains("MAIEUTICS_TEST_KEEP_TOO", environment));
        Assert.True(environment.ContainsKey("TERM"));
    }

    [Fact]
    public void DenyAllEmptiesTheCapturedEnvironment()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["HOME"] = "/home/test"
        });
        var policy = Build(
            (PermissionKind.Env, new PermissionKindRules { Allow = ["PATH"], DenyAll = true }));

        var environment = ProcessEnvironment.Capture(policy);

        Assert.False(environment.ContainsKey("PATH"));
        Assert.False(environment.ContainsKey("HOME"));
        // TERM stays pinned so the VT renderer keeps working regardless of the policy.
        Assert.Equal(ProcessEnvironment.TermName, Assert.Contains("TERM", environment));
    }

    [Fact]
    public void CaptureSandboxLeavesGitConfigurationAloneAndAppliesProfileDefaults()
    {
        var temporary = Path.Combine(Path.GetTempPath(), "sandbox-env");
        var defaults = new Dictionary<string, string>
        {
            ["CLANG_MODULE_CACHE_PATH"] = "${var.tempDir}/clang-cache",
            ["DYLD_INSERT_LIBRARIES"] = "/evil.dylib",
            ["PATH"] = "/hijack"
        };
        var environment = ProcessEnvironment.CaptureSandbox(
            EffectivePolicy.Default with { EnvironmentDefaults = defaults }, temporary);

        Assert.DoesNotContain("GIT_CONFIG_COUNT", environment.Keys);
        Assert.DoesNotContain("GIT_CONFIG_KEY_0", environment.Keys);
        Assert.DoesNotContain("GIT_CONFIG_VALUE_0", environment.Keys);
        Assert.Equal(Path.Combine(temporary, "clang-cache"), Assert.Contains("CLANG_MODULE_CACHE_PATH", environment));
        Assert.DoesNotContain("DYLD_INSERT_LIBRARIES", environment.Keys);
        Assert.NotEqual("/hijack", environment.GetValueOrDefault("PATH"));

        var deniedPolicy = Build((PermissionKind.Env, new PermissionKindRules
        {
            Deny = ["GIT_CONFIG_COUNT", "CLANG_MODULE_CACHE_PATH"]
        }));
        var restricted = ProcessEnvironment.CaptureSandbox(deniedPolicy with { EnvironmentDefaults = defaults }, temporary);
        Assert.DoesNotContain("GIT_CONFIG_COUNT", restricted.Keys);
        Assert.DoesNotContain("CLANG_MODULE_CACHE_PATH", restricted.Keys);
    }

    [Fact]
    public void ProfileTemplatesCanOnlyReadTheCapturedChildEnvironment()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["MAIEUTICS_TEST_PRIVATE"] = "private",
            ["MAIEUTICS_TEST_PUBLIC"] = "public"
        });
        var profile = new Dictionary<string, string>
        {
            ["DIRECT"] = "${env.MAIEUTICS_TEST_PRIVATE}",
            ["INDIRECT"] = "${var.alias}",
            ["NESTED"] = "${env.MISSING:-${env.MAIEUTICS_TEST_PRIVATE:-safe}}",
            ["MAIEUTICS_TEST_PROFILE_COPY"] = "${env.MAIEUTICS_TEST_PUBLIC}"
        };
        var policy = Build((PermissionKind.Env, new PermissionKindRules
        {
            Allow = ["DIRECT", "INDIRECT", "NESTED", "MAIEUTICS_TEST_PROFILE_COPY", "MAIEUTICS_TEST_PRIVATE", "MAIEUTICS_TEST_PUBLIC"],
            Deny = ["MAIEUTICS_TEST_PRIVATE"]
        }));
        var result = ProcessEnvironment.CaptureSandbox(policy with { EnvironmentDefaults = profile }, Path.GetTempPath());
        Assert.DoesNotContain("DIRECT", result.Keys);
        Assert.DoesNotContain("INDIRECT", result.Keys);
        Assert.Equal("safe", result["NESTED"]);
        Assert.Equal("public", result["MAIEUTICS_TEST_PROFILE_COPY"]);

        var allowed = Build((PermissionKind.Env, new PermissionKindRules
        {
            Allow = ["INDIRECT", "MAIEUTICS_TEST_PRIVATE"]
        }));
        var admitted = ProcessEnvironment.CaptureSandbox(allowed with { EnvironmentDefaults = profile }, Path.GetTempPath());
        Assert.Equal("private", admitted["INDIRECT"]);

        var defaults = ProcessEnvironment.CaptureSandbox(EffectivePolicy.Default with { EnvironmentDefaults = profile }, Path.GetTempPath());
        Assert.DoesNotContain("DIRECT", defaults.Keys);
        Assert.DoesNotContain("MAIEUTICS_TEST_PROFILE_COPY", defaults.Keys);
        Assert.Equal("safe", defaults["NESTED"]);
    }

    [Fact]
    public void PluginEnvAllowIsAdditiveOverTheDefaultAllowlist()
    {
        using var scope = new EnvironmentVariableScope(new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["MAIEUTICS_TEST_PLUGIN"] = "from-plugin",
            ["MAIEUTICS_TEST_OTHER"] = "ignored"
        });
        var pluginLayer = new PermissionLayer
        {
            PluginProfile = "toolchain",
            Scopes = PermissionScope.Process,
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Env] = new() { Allow = ["MAIEUTICS_TEST_PLUGIN"] }
            }
        };
        var policy = PermissionLayerStore.Build([PermissionLayer.Empty, pluginLayer],
            new VariableTable(new FakeVariableSource()), PermissionScope.Process);

        var environment = ProcessEnvironment.Capture(policy);

        Assert.Equal("/usr/bin", Assert.Contains("PATH", environment));
        Assert.Equal("from-plugin", Assert.Contains("MAIEUTICS_TEST_PLUGIN", environment));
        Assert.DoesNotContain("MAIEUTICS_TEST_OTHER", environment.Keys);
    }

    [Theory]
    [InlineData("NODE_TLS_REJECT_UNAUTHORIZED")]
    [InlineData("PYTHONSTARTUP")]
    [InlineData("JAVA_TOOL_OPTIONS")]
    [InlineData("_JAVA_OPTIONS")]
    [InlineData("JDK_JAVA_OPTIONS")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("RUSTC_WRAPPER")]
    [InlineData("RUSTC_WORKSPACE_WRAPPER")]
    [InlineData("DENO_TLS_CA_STORE")]
    [InlineData("DENO_CERT")]
    [InlineData("GIT_CONFIG")]
    [InlineData("GIT_CONFIG_COUNT")]
    [InlineData("GIT_EXTERNAL_DIFF")]
    [InlineData("GIT_PROXY_COMMAND")]
    [InlineData("SSH_AUTH_SOCK")]
    [InlineData("CORECLR_PROFILER")]
    [InlineData("DENO_PERMISSION_READ")]
    [InlineData("XDG_CONFIG_HOME")]
    [InlineData("XDG_STATE_HOME")]
    public void ProtectedEnvironmentVariablesRejectToolchainInjectionVectors(string name)
    {
        Assert.False(PermissionEnvironment.IsAllowedName(name));
    }

    private static EffectivePolicy Build(params (PermissionKind Kind, PermissionKindRules Rules)[] kinds)
    {
        return PermissionLayerStore.Build(
            [new PermissionLayer { Kinds = kinds.ToDictionary(static entry => entry.Kind, static entry => entry.Rules) }],
            new VariableTable(new FakeVariableSource()));
    }

    private sealed class FakeVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name)
        {
            return name == "alias" ? "${env.MAIEUTICS_TEST_PRIVATE}" : null;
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
