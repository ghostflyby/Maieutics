using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Agent;
using Maieutics.Control;
using Maieutics.Plugins;
using Harness = Maieutics.Product.Tests.FrontendApiIntegrationTests.FrontendHarness;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class PluginExtensionRealHostTests
{
    [Fact(Timeout = 150_000)]
    public async Task RealDenoHostServesSubmissionStopTemplateAndLiveSettingsAcrossPlatforms()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), $"maieutics-real-plugin-{Guid.NewGuid():N}");
        var pluginsRoot = Path.Combine(root, "plugins");
        var pluginId = "extension-plugin";
        var pluginRoot = Path.Combine(pluginsRoot, pluginId);
        Directory.CreateDirectory(pluginRoot);
        var previousPluginsRoot = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT");
        var previousApprovals = Environment.GetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS");
        string? approvalsPath = null;
        Harness? harness = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(130));
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGINS_ROOT", pluginsRoot);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"),
                """{"entrypoints":{}}""", token);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"),
                """
                {"name":"@test/root","version":"0.1.0","imports":{
                  "@maieutics/plugin-sdk":"jsr:@maieutics/plugin-sdk@^0.3",
                  "PLUGIN_ID":"./PLUGIN_ID/mod.ts"
                }}
                """.Replace("PLUGIN_ID", pluginId, StringComparison.Ordinal), token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "deno.json"),
                """
                {"name":"@test/PLUGIN_ID","version":"0.1.0",
                 "permissions":{"default":{"read":["./"]}}}
                """.Replace("PLUGIN_ID", pluginId, StringComparison.Ordinal), token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "maieutics.json"),
                """
                {
                  "entrypoints":{"worker":{"main":["./mod.ts"]}},
                  "extensions":{
                    "PromptTemplate":[{
                      "name":"dynamic-real",
                      "description":"Dynamic real-host template.",
                      "arguments":[{"name":"topic","default":"all"}],
                      "provider":"main"
                    }]
                  },
                  "inspections":{
                    "agentHooks":{"main":["UserPromptSubmit","TurnStop"]},
                    "userInputRead":true,
                    "assistantOutputRead":true
                  },
                  "settingsSchema":{
                    "type":"object",
                    "additionalProperties":false,
                    "properties":{
                      "prefix":{"type":"string","default":"P"},
                      "loop":{"type":"boolean","default":false},
                      "mode":{"type":"string","enum":["fast","full"],"default":"full"},
                      "secret":{"type":"string","writeOnly":true}
                    }
                  }
                }
                """, token);
            await File.WriteAllTextAsync(Path.Combine(pluginRoot, "mod.ts"),
                """
                import { defineExtensionPoint } from "@maieutics/plugin-sdk";

                const prefix = (options: Readonly<Record<string, unknown>>) =>
                  typeof options.prefix === "string" ? options.prefix : "?";

                export const submit = defineExtensionPoint("UserPromptSubmit", (context) => ({
                  decision: "allow",
                  additionalUserContext: `[${prefix(context.options)}] ${context.text ?? ""}`,
                }));

                export const stop = defineExtensionPoint("TurnStop", (context) => {
                  if (context.options.loop === true && context.continuationAttempt === 0) {
                    return {
                      decision: "continue",
                      feedback: `verify ${prefix(context.options)}`,
                      reason: "real-host",
                    };
                  }
                  return { decision: "accept" };
                });

                export const template = defineExtensionPoint("PromptTemplate", (context) => ({
                  text: `${prefix(context.options)}:${context.name}:${
                    context.arguments.topic ?? "none"
                  }:${context.options.loop === true}:${context.options.mode ?? "none"}:${
                    context.options.secret === "hunter2" ? "secret-ok" : "secret-missing"
                  }`,
                }));
                """, token);
            approvalsPath = PluginApprovalSeeds.SeedLocalPlugins(pluginsRoot);
            Environment.SetEnvironmentVariable("MAIEUTICS_PLUGIN_APPROVALS", approvalsPath);
            var provider = new Maieutics.Testing.GatedModelProvider(
                Maieutics.Testing.ModelApiFlavor.ChatCompletions,
                Maieutics.Testing.ProviderGateMode.Scripted,
                answer: "real-host-answer");
            harness = await Harness.StartAsync(
                token,
                provider,
                hanging: false,
                transformConfiguration: body =>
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
                                ["prefix"] = "P",
                                ["mode"] = "fast",
                                ["secret"] = "hunter2"
                            }
                        }
                    };
                    return rootNode.ToJsonString();
                });
            var manager = harness.PluginHosts;
            await manager.WaitUntilReadyAsync(deadline.Token);
            await WaitForRegistrationAsync(manager, ReplExtensionPointName.UserPromptSubmit, pluginId, deadline.Token);
            await WaitForRegistrationAsync(manager, ReplExtensionPointName.TurnStop, pluginId, deadline.Token);
            await WaitForRegistrationAsync(manager, ReplExtensionPointName.PromptTemplate, pluginId, deadline.Token);

            var templates = manager.SnapshotPromptTemplates();
            Assert.Contains(templates, template => template.Name == "dynamic-real" && template.PluginId == pluginId);
            var sessionId = Guid.NewGuid().ToString("N");
            var initialEvaluation = await manager.EvaluateUserPromptSubmitAsync(
                new UserPromptSubmitEvaluateRequest("sub-1", sessionId, "hello", null, 0, null),
                deadline.Token);
            Assert.True(initialEvaluation.Allowed);
            Assert.Equal(["[P] hello"], initialEvaluation.AdditionalContext);
            var initialExpansion = await manager.ExpandPromptTemplateInvocationAsync(
                "/dynamic-real topic=cli", sessionId, null, deadline.Token);
            Assert.True(initialExpansion.Found);
            Assert.True(initialExpansion.Success, initialExpansion.Error);
            Assert.Equal("P:dynamic-real:cli:false:fast:secret-ok", initialExpansion.Text);
            var (settingsSchema, effectiveSettings) = manager.ForWorkspace(null).DescribePluginSettings(pluginId);
            Assert.NotNull(settingsSchema);
            Assert.NotNull(effectiveSettings);
            Assert.Equal("P", effectiveSettings.Value.GetProperty("prefix").GetString());
            Assert.False(effectiveSettings.Value.GetProperty("loop").GetBoolean());
            Assert.Equal("fast", effectiveSettings.Value.GetProperty("mode").GetString());
            Assert.False(effectiveSettings.Value.TryGetProperty("secret", out _));
            var turnStop = manager.CaptureTurnStopHook();
            Assert.NotNull(turnStop);
            var initialStop = await turnStop(
                new AgentTurnStopRequest(
                    AgentSessionId.Create(), AgentRunId.Create(), AgentRunKind.Root,
                    0, 2, "answer", []),
                deadline.Token);
            Assert.NotNull(initialStop);
            Assert.Equal(AgentTurnStopAction.Accept, initialStop.Action);

            var configuration = JsonNode.Parse(
                await File.ReadAllTextAsync(harness.ConfigurationFile, deadline.Token))?.AsObject() ??
                throw new InvalidOperationException("Missing configuration file.");
            var pluginSettings = configuration["Maieutics"]?["Plugins"]?["Settings"]?[pluginId]?.AsObject() ??
                                 throw new InvalidOperationException("Missing plugin settings.");
            pluginSettings["prefix"] = "Q";
            pluginSettings["loop"] = true;
            pluginSettings["mode"] = "invalid-mode";
            var beforeVersion = harness.RuntimeConfiguration.Version;
            await File.WriteAllTextAsync(
                harness.ConfigurationFile,
                configuration.ToJsonString(),
                deadline.Token);
            await harness.ConfigurationReloader.WaitForVersionAsync(beforeVersion + 1, deadline.Token);
            Assert.True(harness.RuntimeConfiguration.Version > beforeVersion);

            var liveEvaluation = await manager.EvaluateUserPromptSubmitAsync(
                new UserPromptSubmitEvaluateRequest("sub-2", sessionId, "hello", null, 0, null),
                deadline.Token);
            Assert.True(liveEvaluation.Allowed);
            Assert.Equal(["[Q] hello"], liveEvaluation.AdditionalContext);
            var liveExpansion = await manager.ExpandPromptTemplateInvocationAsync(
                "/dynamic-real topic=cli", sessionId, null, deadline.Token);
            Assert.True(liveExpansion.Found);
            Assert.True(liveExpansion.Success, liveExpansion.Error);
            Assert.Equal("Q:dynamic-real:cli:true:full:secret-ok", liveExpansion.Text);
            var liveStop = await turnStop(
                new AgentTurnStopRequest(
                    AgentSessionId.Create(), AgentRunId.Create(), AgentRunKind.Root,
                    0, 2, "answer", []),
                deadline.Token);
            Assert.NotNull(liveStop);
            Assert.Equal(AgentTurnStopAction.Continue, liveStop.Action);
            Assert.Equal("verify Q", liveStop.Feedback);
            Assert.Equal("real-host", liveStop.Reason);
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

    private static async Task WaitForRegistrationAsync(
        PluginHostManager manager,
        string extensionPoint,
        string pluginId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            if (manager.GetRegistrations(extensionPoint).Any(registration =>
                    registration.PluginId == pluginId))
                return;
            var channel = manager.RegistryChanges;
            if (!await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("The plugin registry channel closed.");
            while (channel.Reader.TryRead(out _)) { }
        }
    }
}
