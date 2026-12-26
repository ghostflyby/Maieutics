using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness = Maieutics.Product.Tests.FrontendApiIntegrationTests.FrontendHarness;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class PluginSettingsManagementTests
{
    [Fact(Timeout = 90_000)]
    public async Task PluginSettingsUpdateValidatesPreservesWriteOnlyAndMasksResponses()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"maieutics-plugin-settings-it-{Guid.NewGuid():N}");
        var pluginsRoot = Path.Combine(root, "plugins");
        var pluginId = "settings-plugin";
        var pluginRoot = Path.Combine(pluginsRoot, pluginId);
        Directory.CreateDirectory(pluginRoot);
        var previousPluginsRoot = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT");
        var previousApprovals = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS");
        string? approvalsPath = null;
        Harness? harness = null;
        try
        {
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT", pluginsRoot);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """{"entrypoints":{}}""", token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """
                {"name":"@test/root","version":"0.1.0","imports":{
                  "@maieutics/plugin-sdk":"jsr:@maieutics/plugin-sdk@^0.3",
                  "settings-plugin":"./settings-plugin/mod.ts"
                }}
                """, token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "deno.json"),
                """{"name":"@test/settings-plugin","version":"0.1.0"}""", token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "maieutics.json"),
                """
                {
                  "settingsSchema":{
                    "type":"object",
                    "additionalProperties":false,
                    "properties":{
                      "base":{"type":"string","default":"main"},
                      "tags":{"type":"array","items":{"type":"string"},"default":[]},
                      "count":{"type":"integer","minimum":0,"maximum":5,"default":1},
                      "secret":{"type":"string","writeOnly":true}
                    }
                  }
                }
                """, token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "mod.ts"), "export {};", token);
            approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS", approvalsPath);
            var provider = new Maieutics.Testing.GatedModelProvider(
                Maieutics.Testing.ModelApiFlavor.ChatCompletions,
                Maieutics.Testing.ProviderGateMode.Scripted,
                answer: "settings-answer");
            harness = await Harness.StartAsync(token, provider, hanging: false, transformConfiguration: body =>
            {
                var rootNode = JsonNode.Parse(body)?.AsObject() ??
                               throw new InvalidOperationException("Missing test configuration.");
                var maieutics = rootNode["Maieutics"]?.AsObject() ??
                                throw new InvalidOperationException("Missing Maieutics section.");
                maieutics["Plugins"] = new JsonObject
                {
                    ["Settings"] = new JsonObject
                    {
                        [pluginId] = new JsonObject
                        {
                            ["base"] = "develop",
                            ["tags"] = new JsonArray("initial"),
                            ["count"] = 2,
                            ["secret"] = "hunter2"
                        }
                    }
                };
                return rootNode.ToJsonString();
            });
            var sessionId = await harness.GetSessionIdAsync(token);

            var updatePath = $"/v1/plugins/{pluginId}/settings?sessionId={sessionId}";
            using (var omittedSecret = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "feature", tags = new[] { "a", "b" }, count = 3 }
            }, token))
            {
                Assert.Equal(HttpStatusCode.OK, omittedSecret.StatusCode);
                var body = await omittedSecret.Content.ReadFromJsonAsync<JsonElement>(token);
                var settings = body.GetProperty("settings");
                Assert.Equal("feature", settings.GetProperty("base").GetString());
                Assert.Equal(3, settings.GetProperty("count").GetInt32());
                Assert.Equal(["a", "b"], settings.GetProperty("tags").EnumerateArray()
                    .Select(static item => item.GetString()).ToArray());
                Assert.False(settings.TryGetProperty("secret", out _));
                Assert.Equal(JsonValueKind.Object, body.GetProperty("schema").ValueKind);
            }

            var fileAfterOmitted = await ReadSettingsFromFileAsync(harness.ConfigurationFile, pluginId, token);
            Assert.Equal("feature", fileAfterOmitted.GetProperty("base").GetString());
            Assert.Equal("hunter2", fileAfterOmitted.GetProperty("secret").GetString());

            using (var replacedSecret = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "feature", count = 3, secret = "rotated-secret" }
            }, token))
            {
                Assert.Equal(HttpStatusCode.OK, replacedSecret.StatusCode);
                var body = await replacedSecret.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.False(body.GetProperty("settings").TryGetProperty("secret", out _));
            }

            var fileAfterReplacement = await ReadSettingsFromFileAsync(
                harness.ConfigurationFile, pluginId, token);
            Assert.Equal("rotated-secret", fileAfterReplacement.GetProperty("secret").GetString());

            using (var invalid = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "feature", count = 9 }
            }, token))
            {
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
                var error = await invalid.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal("invalid_request", error.GetProperty("code").GetString());
            }

            var fileAfterInvalid = await ReadSettingsFromFileAsync(
                harness.ConfigurationFile, pluginId, token);
            Assert.Equal(3, fileAfterInvalid.GetProperty("count").GetInt32());
            Assert.Equal("rotated-secret", fileAfterInvalid.GetProperty("secret").GetString());

            var management = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/management", token);
            var plugin = Assert.Single(management.GetProperty("plugins").EnumerateArray(),
                item => item.GetProperty("id").GetString() == pluginId);
            Assert.Equal("feature", plugin.GetProperty("settings").GetProperty("base").GetString());
            Assert.False(plugin.GetProperty("settings").TryGetProperty("secret", out _));
        }
        finally
        {
            if (harness is not null) await harness.DisposeAsync();
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT", previousPluginsRoot);
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS", previousApprovals);
            if (approvalsPath is not null && File.Exists(approvalsPath)) File.Delete(approvalsPath);
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    private static async Task<JsonElement> ReadSettingsFromFileAsync(
        string configurationFile,
        string pluginId,
        CancellationToken token)
    {
        var root = JsonNode.Parse(await File.ReadAllTextAsync(configurationFile, token))?.AsObject() ??
                   throw new InvalidOperationException("Missing configuration object.");
        return root["Maieutics"]?["Plugins"]?["Settings"]?[pluginId]?.AsObject()?.Deserialize<JsonElement>() ??
               throw new InvalidOperationException("Missing plugin settings.");
    }
}
