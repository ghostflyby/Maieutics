using System.Text.Json;
using Maieutics.Configuration;
using Maieutics.Plugins;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

public sealed class PluginSettingsResolutionTests
{
    [Fact]
    public async Task ResolvePluginSettingsPreservesUntypedJsonArraysAndLegacySourceTypes()
    {
        await using var area = TempArea.Create("plugin-settings-untyped");
        var file = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(file,
            """
            {
              "Maieutics": {
                "Plugins": {
                  "Settings": {
                    "untyped-plugin": {
                      "items": [1, 2, "three"],
                      "flags": [true, false],
                      "nested": { "enabled": true }
                    }
                  }
                },
                "Prompts": {
                  "Contributors": {
                    "legacy-plugin": {
                      "Options": { "items": ["x", 2], "nested": { "flag": false } }
                    }
                  }
                }
              }
            }
            """, TestContext.Current.CancellationToken);
        var runtime = CreateRuntime(file, new Dictionary<string, string?>());

        var untyped = runtime.ResolvePluginSettings("untyped-plugin");
        Assert.NotNull(untyped);
        Assert.Equal(JsonValueKind.Number, untyped.Value.GetProperty("items")[0].ValueKind);
        Assert.Equal(2, untyped.Value.GetProperty("items")[1].GetInt32());
        Assert.Equal("three", untyped.Value.GetProperty("items")[2].GetString());
        Assert.True(untyped.Value.GetProperty("flags")[0].GetBoolean());
        Assert.False(untyped.Value.GetProperty("flags")[1].GetBoolean());
        Assert.True(untyped.Value.GetProperty("nested").GetProperty("enabled").GetBoolean());

        var legacy = runtime.ResolvePluginSettings("legacy-plugin");
        Assert.NotNull(legacy);
        Assert.Equal("x", legacy.Value.GetProperty("items")[0].GetString());
        Assert.Equal(2, legacy.Value.GetProperty("items")[1].GetInt32());
        Assert.False(legacy.Value.GetProperty("nested").GetProperty("flag").GetBoolean());
    }

    [Fact]
    public async Task ResolvePluginSettingsAppliesTypedEnvironmentOverridesForRequiredAndEmptyContainers()
    {
        await using var area = TempArea.Create("plugin-settings-typed");
        var file = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(file,
            """
            {
              "Maieutics": {
                "Plugins": {
                  "Settings": {
                    "typed-plugin": {
                      "tags": ["seed"],
                      "filter": { "name": "old" },
                      "retries": 1,
                      "enabled": false
                    }
                  }
                }
              }
            }
            """, TestContext.Current.CancellationToken);
        using var schemaDocument = JsonDocument.Parse(
            """
            {
              "type": "object",
              "required": ["required", "tags", "filter"],
              "properties": {
                "required": { "type": "string" },
                "tags": { "type": "array", "items": { "type": "string" }, "default": [] },
                "filter": {
                  "type": "object",
                  "properties": { "name": { "type": "string" } },
                  "additionalProperties": false,
                  "default": {}
                },
                "emptyTags": { "type": "array", "items": { "type": "string" }, "default": ["x"] },
                "emptyFilter": {
                  "type": "object",
                  "properties": { "name": { "type": "string" } },
                  "default": { "name": "kept" }
                },
                "retries": { "type": "integer", "minimum": 0, "maximum": 5, "default": 1 },
                "enabled": { "type": "boolean", "default": false }
              }
            }
            """);
        var schema = PluginSettingsSchema.Parse(schemaDocument.RootElement);
        var overrides = new Dictionary<string, string?>
        {
            ["Maieutics:Plugins:Settings:typed-plugin:required"] = "from-env",
            ["Maieutics:Plugins:Settings:typed-plugin:tags"] = """["a","b"]""",
            ["Maieutics:Plugins:Settings:typed-plugin:filter"] = """{"name":"new"}""",
            ["Maieutics:Plugins:Settings:typed-plugin:emptyTags"] = "[]",
            ["Maieutics:Plugins:Settings:typed-plugin:emptyFilter"] = "{}",
            ["Maieutics:Plugins:Settings:typed-plugin:retries"] = "4",
            ["Maieutics:Plugins:Settings:typed-plugin:enabled"] = "true"
        };
        var runtime = CreateRuntime(file, overrides);

        var resolved = runtime.ResolvePluginSettings("typed-plugin", schema);
        Assert.NotNull(resolved);
        Assert.Equal("from-env", resolved.Value.GetProperty("required").GetString());
        Assert.Equal(["a", "b"], resolved.Value.GetProperty("tags").EnumerateArray()
            .Select(static value => value.GetString()).ToArray());
        Assert.Equal("new", resolved.Value.GetProperty("filter").GetProperty("name").GetString());
        Assert.Empty(resolved.Value.GetProperty("emptyTags").EnumerateArray());
        Assert.Empty(resolved.Value.GetProperty("emptyFilter").EnumerateObject());
        Assert.Equal(4, resolved.Value.GetProperty("retries").GetInt32());
        Assert.True(resolved.Value.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task ResolvePluginSettingsAcceptsBuiltinEnvOnlyKeysWithAndWithoutSchema()
    {
        await using var area = TempArea.Create("plugin-settings-builtin");
        var file = Path.Combine(area.Path, "maieutics.json");
        await File.WriteAllTextAsync(file, """{"Maieutics":{}}""", TestContext.Current.CancellationToken);
        using var schemaDocument = JsonDocument.Parse(
            """
            {
              "type": "object",
              "properties": {
                "mode": { "type": "string", "enum": ["fast", "full"], "default": "full" },
                "limit": { "type": "integer", "default": 1 }
              }
            }
            """);
        var schema = PluginSettingsSchema.Parse(schemaDocument.RootElement);
        var overrides = new Dictionary<string, string?>
        {
            ["Maieutics:Plugins:Settings:builtin:alpha:mode"] = "fast",
            ["Maieutics:Plugins:Settings:builtin:alpha:limit"] = "3"
        };
        var runtime = CreateRuntime(file, overrides);

        var typed = runtime.ResolvePluginSettings("builtin:alpha", schema);
        Assert.NotNull(typed);
        Assert.Equal("fast", typed.Value.GetProperty("mode").GetString());
        Assert.Equal(3, typed.Value.GetProperty("limit").GetInt32());

        var untyped = runtime.ResolvePluginSettings("builtin:alpha");
        Assert.NotNull(untyped);
        Assert.Equal("fast", untyped.Value.GetProperty("mode").GetString());
        Assert.Equal(3, untyped.Value.GetProperty("limit").GetInt32());
    }

    [Fact]
    public async Task LegacyPromptOptionTypedOverridesAndFingerprintCoverSourceAndOverrides()
    {
        await using var area = TempArea.Create("plugin-settings-legacy-overrides");
        var file = Path.Combine(area.Path, "maieutics.json");
        const string baseConfiguration =
            """
            {
              "Maieutics": {
                "Plugins": {
                  "Settings": {
                    "legacy-typed": { "count": 2 }
                  }
                },
                "Prompts": {
                  "Contributors": {
                    "legacy-typed": {
                      "Options": { "mode": "old", "count": 1 }
                    }
                  }
                }
              }
            }
            """;
        await File.WriteAllTextAsync(file, baseConfiguration, TestContext.Current.CancellationToken);
        using var schemaDocument = JsonDocument.Parse(
            """
            {
              "type":"object",
              "required":["mode","count"],
              "properties":{
                "mode":{"type":"string","enum":["fast","full","old"],"default":"full"},
                "count":{"type":"integer","minimum":0,"maximum":5,"default":1}
              }
            }
            """);
        var schema = PluginSettingsSchema.Parse(schemaDocument.RootElement);
        var baseRuntime = CreateRuntime(file, new Dictionary<string, string?>());
        var baseFingerprint = baseRuntime.Snapshot.Key.PromptsFingerprint;

        var overrideRuntime = CreateRuntime(file, new Dictionary<string, string?>
        {
            ["Maieutics:Prompts:Contributors:legacy-typed:Options:mode"] = "fast",
            ["Maieutics:Prompts:Contributors:legacy-typed:Options:count"] = "4"
        });
        Assert.NotEqual(baseFingerprint, overrideRuntime.Snapshot.Key.PromptsFingerprint);
        var resolved = overrideRuntime.ResolvePluginSettings("legacy-typed", schema);
        Assert.NotNull(resolved);
        Assert.Equal("fast", resolved.Value.GetProperty("mode").GetString());
        Assert.Equal(4, resolved.Value.GetProperty("count").GetInt32());

        var changedFile = baseConfiguration.Replace("\"mode\": \"old\"", "\"mode\": \"full\"",
            StringComparison.Ordinal);
        Assert.NotEqual(baseConfiguration, changedFile);
        await File.WriteAllTextAsync(file, changedFile, TestContext.Current.CancellationToken);
        var changedRuntime = CreateRuntime(file, new Dictionary<string, string?>());
        Assert.NotEqual(baseFingerprint, changedRuntime.Snapshot.Key.PromptsFingerprint);
    }

    private static MaieuticsRuntimeConfiguration CreateRuntime(
        string configurationFile,
        IReadOnlyDictionary<string, string?> overrides)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Path.GetDirectoryName(configurationFile) ??
                         throw new InvalidOperationException("Missing configuration directory."))
            .AddJsonFile(Path.GetFileName(configurationFile), optional: false, reloadOnChange: false)
            .AddInMemoryCollection(overrides)
            .Build();
        return new MaieuticsRuntimeConfiguration(
            configuration,
            new MaieuticsConfigurationFile(configurationFile, true, "test"),
            NullLogger<MaieuticsRuntimeConfiguration>.Instance);
    }
}
