using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness = Maieutics.Product.Tests.FrontendApiIntegrationTests.FrontendHarness;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class PromptTemplateFrontendIntegrationTests
{
    [Fact(Timeout = 90_000)]
    public async Task StaticTemplateExpandsIntoUserTurnAndManagementMasksWriteOnlySettings()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"maieutics-prompt-template-it-{Guid.NewGuid():N}");
        var pluginsRoot = Path.Combine(root, "plugins");
        var pluginRoot = Path.Combine(pluginsRoot, "review-plugin");
        Directory.CreateDirectory(pluginRoot);
        var previousPluginsRoot = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT");
        var previousApprovals = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS");
        string? approvalsPath = null;
        Harness? harness = null;
        try
        {
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT", pluginsRoot);
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "maieutics.json"), """{"entrypoints":{}}""", token);
            await File.WriteAllTextAsync(
                Path.Combine(pluginsRoot, "deno.json"),
                """
            {"name":"@test/root","version":"0.1.0","imports":{
              "@maieutics/plugin-sdk":"jsr:@maieutics/plugin-sdk@^0.3",
              "review-plugin":"./review-plugin/mod.ts"
            }}
            """,
                token);
            await File.WriteAllTextAsync(
                Path.Combine(pluginRoot, "deno.json"), """{"name":"@test/review-plugin","version":"0.1.0"}""", token);
            await File.WriteAllTextAsync(
                Path.Combine(pluginRoot, "maieutics.json"),
                """
            {
              "extensions":{
                "PromptTemplate":[{
                  "name":"review-pr",
                  "description":"Review a branch.",
                  "arguments":[
                    {"name":"base","description":"Target branch.","required":false,"default":"main"}
                  ],
                  "template":"Review changes against {{base}}."
                }]
              },
              "settingsSchema":{
                "type":"object",
                "required":["base","secret"],
                "additionalProperties":false,
                "properties":{
                  "base":{"type":"string","default":"main"},
                  "count":{"type":"integer","default":1},
                  "secret":{"type":"string","writeOnly":true}
                }
              }
            }
            """,
                token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "mod.ts"), "export {};", token);
            approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS", approvalsPath);
            var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "reviewed");
            harness = await Harness.StartAsync(
                token,
                provider,
                hanging: false,
                transformConfiguration: body =>
                {
                    var rootNode = JsonNode.Parse(body)?.AsObject() ??
                                   throw new InvalidOperationException("Missing test configuration.");
                    var product = rootNode["Maieutics"]?.AsObject() ??
                                  throw new InvalidOperationException("Missing Maieutics section.");
                    product["Plugins"] = new JsonObject
                    {
                        ["Settings"] = new JsonObject
                        {
                            ["review-plugin"] = new JsonObject
                            {
                                ["base"] = "develop"
                            }
                        }
                    };
                    product["Prompts"] = new JsonObject
                    {
                        ["Contributors"] = new JsonObject
                        {
                            ["review-plugin"] = new JsonObject
                            {
                                ["Options"] = new JsonObject
                                {
                                    ["base"] = "legacy",
                                    ["count"] = 1,
                                    ["secret"] = "legacy-secret"
                                }
                            }
                        }
                    };
                    return rootNode.ToJsonString();
                });
            var sessionId = await harness.GetSessionIdAsync(token);
            var prompts = await harness.Client.GetFromJsonAsync<JsonElement>("/v1/prompts", token);
            var templates = prompts.GetProperty("templates");
            var template = Assert.Single(templates.EnumerateArray());
            Assert.Equal("review-pr", template.GetProperty("name").GetString());
            Assert.Equal("base", Assert.Single(template.GetProperty("arguments").EnumerateArray())
                .GetProperty("name").GetString());
            using (var completionResponse = await harness.Client.PostAsJsonAsync(
                       "/v1/agent/complete",
                       new { text = "/review-pr", cursor = "/review-pr".Length, sessionId },
                       token))
            {
                completionResponse.EnsureSuccessStatusCode();
                var completion = await completionResponse.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.DoesNotContain(completion.GetProperty("matches").EnumerateArray()
                    .Select(static item => item.GetString()), static value => value == "/review-pr");
            }

            var management = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/management", token);
            var plugin = Assert.Single(management.GetProperty("plugins").EnumerateArray(),
                item => item.GetProperty("id").GetString() == "review-plugin");
            Assert.Equal("legacy", plugin.GetProperty("settings").GetProperty("base").GetString());
            Assert.False(plugin.GetProperty("settings").TryGetProperty("secret", out _));
            Assert.Equal(JsonValueKind.Object, plugin.GetProperty("settingsSchema").ValueKind);

            var updatePath = $"/v1/plugins/review-plugin/settings?sessionId={sessionId}";
            using (var overridden = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "feature" }
            }, token))
            {
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, overridden.StatusCode);
                var error = await overridden.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Contains("overridden", error.GetProperty("message").GetString());
            }

            using (var rotated = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "legacy", secret = "rotated-secret" }
            }, token))
            {
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, rotated.StatusCode);
                var error = await rotated.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Contains("overridden", error.GetProperty("message").GetString());
            }

            using (var maskedInvalid = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "legacy", count = "not-an-integer" }
            }, token))
            {
                Assert.Equal(System.Net.HttpStatusCode.BadRequest, maskedInvalid.StatusCode);
            }

            using (var saved = await harness.Client.PutAsJsonAsync(updatePath, new
            {
                settings = new { @base = "legacy" }
            }, token))
            {
                Assert.Equal(System.Net.HttpStatusCode.OK, saved.StatusCode);
                var body = await saved.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal("legacy", body.GetProperty("settings").GetProperty("base").GetString());
                Assert.False(body.GetProperty("settings").TryGetProperty("secret", out _));
            }

            await harness.SubmitTurnAsync(sessionId, "/review-pr", token);
            await harness.WaitForTurnCommittedAsync(sessionId, token);
            Assert.Contains("Review changes against main.", provider.RequestBodies.Last().GetRawText());
            var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
                $"/v1/agent/sessions/{sessionId}/transcript", token);
            var turn = Assert.Single(transcript.GetProperty("turns").EnumerateArray());
            Assert.Equal("/review-pr", turn.GetProperty("authoredInput").GetProperty("text").GetString());
            Assert.Equal("Review changes against main.",
                turn.GetProperty("messages")[0].GetProperty("parts")[0].GetProperty("text").GetString());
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
}
