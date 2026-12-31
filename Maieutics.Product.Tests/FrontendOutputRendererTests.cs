using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.DenoRepl;
using Maieutics.Frontend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using static Maieutics.Product.Tests.FrontendApiIntegrationTests;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendOutputRendererTests
{
    [Fact(Timeout = 60_000)]
    public async Task RealOfflineRendererServesSnapshotsAndStopsWithItsHost()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        Process child;
        var directory = harness.OutputRenderer.ModuleDirectory;
        try
        {
            Assert.Null(harness.OutputRenderer.ProcessId);
            using var capabilities = await harness.Client.GetAsync("/v1/agent/capabilities", budget.Token);
            using var advertised = JsonDocument.Parse(await capabilities.Content.ReadAsStringAsync(budget.Token));
            Assert.Equal(1, advertised.RootElement.GetProperty("rendering").GetProperty("version").GetInt32());
            var pending = await RenderAsync(harness, "[Result][r]\n\nLater prose", budget.Token);
            Assert.DoesNotContain("<a ", pending.Html);
            var source = "# Demo\n\n[[toc]]\n\n## Contents {#contents}\n\n> [!NOTE] <img src=x>\n> Alert\n\n::: tip **Advice** [jump](#contents)\n**SSR**\n:::\n\n```ts\nconst answer = 42;\n```\n\n" +
                         "::: code-group\n```ts:line-numbers=7 {2} [report.ts]\n// [!code highlight]\nconst total = 42;\n```\n\n```json [report.json]\n{}\n```\n:::\n\n" +
                         "[Result][r]\n\nLater prose\n\n[r]: https://example.test/result\n\n<script>run()</script>\n\n{{ report.total }}";
            var output = await RenderAsync(harness, source, budget.Token);
            Assert.Contains("id=\"demo-demo\"", output.Html);
            Assert.Contains("custom-block tip", output.Html);
            Assert.Contains("href=\"#demo-contents\">Contents</a>", output.Html);
            Assert.Contains("href=\"#demo-contents\">jump</a>", output.Html);
            Assert.Contains("<strong>Advice</strong>", output.Html);
            Assert.Contains("custom-block note github-alert", output.Html);
            Assert.Contains("&lt;img src=x&gt;", output.Html);
            Assert.DoesNotContain("<img", output.Html);
            Assert.Contains("shiki", output.Html);
            Assert.Contains("vp-code-group", output.Html);
            Assert.Contains("report.ts", output.Html);
            Assert.Contains("data-line=\"7\"", output.Html);
            Assert.Contains("highlighted", output.Html);
            Assert.Contains("href=\"https://example.test/result\"", output.Html);
            Assert.Contains("Later prose", output.Html);
            Assert.Contains("&lt;script&gt;", output.Html);
            Assert.Contains("{{ report.total }}", output.Html);
            Assert.Contains("--vscode", output.Css);
            Assert.Equal("demo", output.DocumentId);
            using var compact = await harness.Client.PostAsJsonAsync("/v1/render/markdown",
                new FrontendRenderMarkdown(1, "demo", "compact", ExternalStyles: true),
                FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
            var snapshot = await compact.Content.ReadFromJsonAsync(
                FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
            Assert.NotNull(snapshot);
            Assert.Equal(string.Empty, snapshot.Css);
            Assert.NotNull(snapshot.StyleVersion);
            var path = $"/v1/render/styles/{snapshot.StyleVersion}";
            var styles = await harness.Client.GetFromJsonAsync(path,
                FrontendViewJsonContext.Default.FrontendRenderStyles, budget.Token);
            Assert.Equal(output.Css, styles?.Css);
            using var missing = await harness.Client.GetAsync(path + "unknown", budget.Token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            var math = await RenderAsync(harness, "$x^2$\n\n~~~py\nprint(42)\n~~~\n\n~~~md\nunclosed", budget.Token);
            Assert.Contains("<math ", math.Html);
            Assert.Contains("code-copy", math.Html);
            Assert.Contains("--shiki-light", math.Html);
            var diagnostic = Assert.Single(Assert.IsType<FrontendRenderDiagnostic[]>(math.Diagnostics));
            Assert.Equal("unclosed_code_fence", diagnostic.Code);
            Assert.Equal(7, diagnostic.Line);
            using var invalid = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
                new FrontendRenderMarkdown(1, "demo", "# Heading\n\n<script setup>const broken = ;</script>\n\n<p>Template</p>"),
                FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var failure = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync(budget.Token));
            Assert.Equal(3, failure.RootElement.GetProperty("diagnostics")[0].GetProperty("line").GetInt32());
            Assert.Equal(0, harness.SessionService.DescribeSession().Turns);
            var pid = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
            child = Process.GetProcessById(pid);
            Assert.False(child.HasExited);
        }
        finally
        {
            await harness.DisposeAsync();
        }
        try
        {
            Assert.True(child.HasExited, "Host disposal must stop its renderer child before returning.");
            Assert.False(Directory.Exists(directory), "Host disposal must remove its materialized rendering bundle.");
        }
        finally
        {
            child.Dispose();
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task RenderingRejectsUnauthenticatedInvalidAndForgedReadinessRequests()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        using var anonymous = new HttpClient();
        anonymous.BaseAddress = new Uri(harness.Url);
        using var denied = await anonymous.PostAsJsonAsync("/v1/render/markdown", new { }, budget.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var invalid = await harness.Client.PostAsJsonAsync("/v1/render/markdown",
            new FrontendRenderMarkdown(1, "invalid/id", "text"), FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var forged = await harness.Client.PostAsJsonAsync("/v1/render/ready",
            new FrontendRendererReady(1, 1234, "not-the-child"), FrontendViewJsonContext.Default.FrontendRendererReady, budget.Token);
        Assert.Equal(HttpStatusCode.Conflict, forged.StatusCode);
        using var forgedActor = await harness.Client.PostAsJsonAsync("/v1/render/vue",
            new FrontendRenderMarkdown(
                1, "forged-actor", "<template><p>forged</p></template>",
                Vue: new FrontendVueRequest(1, "sfc"),
                ActorPluginId: "other",
                ActorGrant: "test-grant"),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, forgedActor.StatusCode);
        Assert.Null(harness.OutputRenderer.ProcessId);
    }

    [Fact(Timeout = 60_000)]
    public async Task TemplateSnapshotsResolveBindingsWithoutExecutingMarkdownOrChangingHistory()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        const string source = "Total {{ report.total.toFixed(2) }}\n\nLater prose\n\n{{ empty }}";
        var template = new FrontendTemplateContext(1,
            [new("report", "pending"), new("empty", "ready", Undefined: true)]);
        var request = new FrontendRenderMarkdown(1, "template", source, template);
        using var pendingResponse = await harness.Client.PostAsJsonAsync("/v1/render/template", request,
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, pendingResponse.StatusCode);
        var pending = await pendingResponse.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
        Assert.NotNull(pending);
        Assert.Contains("data-template-state=\"pending\"", pending.Html);
        Assert.Contains("Later prose", pending.Html);
        Assert.NotNull(pending.Expressions);
        Assert.Equal(["pending", "ready"], pending.Expressions.Select(static item => item.State));
        using var total = JsonDocument.Parse("{\"total\":42}");
        var readyRequest = request with
        {
            Template = template with
            {
                Bindings =
            [new("report", "ready", total.RootElement.Clone()), new("empty", "ready", Undefined: true)]
            }
        };
        using var readyResponse = await harness.Client.PostAsJsonAsync("/v1/render/template", readyRequest,
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        var ready = await readyResponse.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
        Assert.NotNull(ready);
        Assert.Contains(">42.00</span>", ready.Html);
        Assert.DoesNotContain("data-template-state=\"pending\"", ready.Html);
        using var passiveResponse = await harness.Client.PostAsJsonAsync("/v1/render/markdown", readyRequest,
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        var passive = await passiveResponse.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
        Assert.NotNull(passive);
        Assert.Contains("{{ report.total.toFixed(2) }}", passive.Html);
        Assert.Null(passive.Expressions);
        using var invalidResponse = await harness.Client.PostAsJsonAsync("/v1/render/template",
            request with { Template = new FrontendTemplateContext(1, [new("report", "ready")]) },
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        Assert.Equal(0, harness.SessionService.DescribeSession().Turns);
    }

    [Fact(Timeout = 60_000)]
    public async Task LiveVueComponentUsesIsolatedSsrAndReturnsMatchingScopedClientCode()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        const string source = "<script setup lang=\"ts\">import { ref } from 'vue'; const count = ref<number>(0);</script>\n<template><button class=\"counter\" @click=\"count++\">Count</button><span>{{ count }}</span></template>\n<style scoped>.counter { color:red; }</style>";
        var request = new FrontendRenderMarkdown(1, "counter", source, Vue: new FrontendVueRequest(1, "sfc"));
        using var response = await harness.Client.PostAsJsonAsync("/v1/render/vue", request,
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync(FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
        Assert.NotNull(result);
        Assert.Contains(">0</span>", result.Html);
        Assert.Contains("[data-v-counter]", result.Css);
        Assert.NotNull(result.Vue);
        Assert.Equal("data-v-counter", result.Vue.ScopeId);
        Assert.Contains("component.render", result.Vue.Code);
        using var invalid = await harness.Client.PostAsJsonAsync("/v1/render/vue",
            request with { Source = "<script setup>import x from 'node:fs'</script><template/>" },
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0, harness.SessionService.DescribeSession().Turns);
    }

    [Fact(Timeout = 60_000)]
    public async Task SealedAssistantSelectsVueWithoutChangingPassiveMarkdownOrHistory()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        using var capabilities = await harness.Client.GetAsync("/v1/agent/capabilities", budget.Token);
        using var advertised = JsonDocument.Parse(await capabilities.Content.ReadAsStringAsync(budget.Token));
        Assert.Equal(1, advertised.RootElement.GetProperty("rendering").GetProperty("assistantVersion").GetInt32());
        const string source = "---\ntitle: Counter\n---\n# Counter\n\n<script setup>import { ref, computed } from 'vue'; const count = ref(0); const isZero = computed(() => count.value === 0);</script>\n\n<button @click=\"count++\">+</button><button :disabled=\"isZero\">−</button><span>{{ count }}</span>\n\n<style scoped>button { color:red; }</style>";
        var request = new FrontendRenderMarkdown(1, "assistant", source);
        using var response = await harness.Client.PostAsJsonAsync("/v1/render/assistant", request,
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync(FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
        Assert.NotNull(result);
        Assert.Contains(">0</span>", result.Html);
        Assert.Contains("disabled", result.Html);
        Assert.DoesNotContain("title: Counter", result.Html);
        Assert.NotNull(result.Vue);
        Assert.Contains("--vp-c-brand-1", result.Css);
        using var passive = await harness.Client.PostAsJsonAsync("/v1/render/markdown", request,
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        var plain = await passive.Content.ReadFromJsonAsync(FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token);
        Assert.NotNull(plain);
        Assert.Null(plain.Vue);
        Assert.Contains("&lt;script setup&gt;", plain.Html);
        Assert.Equal(0, harness.SessionService.DescribeSession().Turns);
    }

    [Fact(Timeout = 60_000)]
    public async Task MissingExecutableCanBeRetriedWithoutRestartingTheHost()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var options = new DenoReplOptions { Executable = "maieutics-missing-renderer-executable" };
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false,
            configureBuilder: builder => builder.Services.AddSingleton(services =>
                ActivatorUtilities.CreateInstance<FrontendOutputRenderer>(services, options)));
        using var first = await harness.Client.PostAsJsonAsync("/v1/render/markdown", new FrontendRenderMarkdown(1, "demo", "Before retry"),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Null(harness.OutputRenderer.ProcessId);
        options.Executable = "deno";
        var recovered = await RenderAsync(harness, "After transient startup failure", budget.Token);
        Assert.Contains("After transient startup failure", recovered.Html);
        Assert.NotNull(harness.OutputRenderer.ProcessId);
    }

    [Fact(Timeout = 60_000)]
    public async Task IdleRendererRetiresOnlyAfterFiveMinutesSinceTheLastRequest()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        await using var harness = await FrontendHarness.StartAsync(token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false,
            configureBuilder: builder => builder.Services.AddSingleton<TimeProvider>(clock));
        await RenderAsync(harness, "First", token);
        var process = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
        var stopped = Assert.IsAssignableFrom<Task>(harness.OutputRenderer.ProcessCompletion);
        clock.Advance(TimeSpan.FromMinutes(4));
        await RenderAsync(harness, "Second", token);
        Assert.Equal(process, harness.OutputRenderer.ProcessId);
        clock.Advance(TimeSpan.FromMinutes(5));
        await stopped.WaitAsync(token);
        Assert.Null(harness.OutputRenderer.ProcessId);
        var recovered = await RenderAsync(harness, "After idle", token);
        Assert.Contains("After idle", recovered.Html);
    }

    [Fact(Timeout = 60_000)]
    public async Task UnexpectedExitInvalidatesThePortAndRestartsWithFreshReadiness()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var logger = new RendererLogger();
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false,
            configureBuilder: builder => builder.Services.AddSingleton<ILogger<FrontendOutputRenderer>>(logger));
        await RenderAsync(harness, "Before exit", budget.Token);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var pid = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
            var observation = Assert.IsAssignableFrom<Task>(harness.OutputRenderer.ProcessCompletion);
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            await observation.WaitAsync(budget.Token);
            Assert.Null(harness.OutputRenderer.ProcessId);
            Assert.Contains(logger.Records, entry => entry.Level == LogLevel.Warning && entry.Text.Contains("exited unexpectedly", StringComparison.Ordinal));
            var recovered = await RenderAsync(harness, $"Recovered generation {attempt}", budget.Token);
            Assert.Contains($"Recovered generation {attempt}", recovered.Html);
            Assert.NotNull(harness.OutputRenderer.ProcessId);
            Assert.NotSame(observation, harness.OutputRenderer.ProcessCompletion);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ExitDuringAnActiveRequestFailsThatRequestAndAllowsTheNextOne()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        await RenderAsync(harness, "Ready", budget.Token);
        var pid = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
        var observation = Assert.IsAssignableFrom<Task>(harness.OutputRenderer.ProcessCompletion);
        var pending = harness.OutputRenderer.RenderAsync(new FrontendRenderMarkdown(1, "active",
                "<script setup>while(true){}</script><template/>", Vue: new FrontendVueRequest(1, "sfc")),
            budget.Token, FrontendRenderKind.Vue);
        using var process = Process.GetProcessById(pid);
        process.Kill(entireProcessTree: true);
        await observation.WaitAsync(budget.Token);
        var failure = await Assert.ThrowsAsync<FrontendFailureException>(() => pending.WaitAsync(budget.Token));
        Assert.Equal("render_unavailable", failure.Code);
        Assert.Contains("After active exit", (await RenderAsync(harness, "After active exit", budget.Token)).Html);
    }

    [Fact(Timeout = 60_000)]
    public async Task CallerCancellationDoesNotRetireAHealthyGeneration()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        await RenderAsync(harness, "Ready", budget.Token);
        var pid = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
        var pending = harness.OutputRenderer.RenderAsync(new FrontendRenderMarkdown(1, "cancel",
            "<script setup>while(true){}</script><template/>", Vue: new FrontendVueRequest(1, "sfc")), caller.Token, FrontendRenderKind.Vue);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(budget.Token));
        Assert.Contains("After caller cancellation", (await RenderAsync(harness, "After caller cancellation", budget.Token)).Html);
        Assert.Equal(pid, harness.OutputRenderer.ProcessId);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConcurrentDisposalDrainsActiveAndQueuedRequestsAndNeverRestarts()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        await RenderAsync(harness, "Ready", budget.Token);
        var pid = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
        using var process = Process.GetProcessById(pid);
        var request = new FrontendRenderMarkdown(1, "shutdown", "<script setup>while(true){}</script><template/>", Vue: new FrontendVueRequest(1, "sfc"));
        var pending = Enumerable.Range(0, 3).Select(_ => harness.OutputRenderer.RenderAsync(request, budget.Token, FrontendRenderKind.Vue)).ToArray();
        var first = harness.OutputRenderer.DisposeAsync().AsTask();
        var second = harness.OutputRenderer.DisposeAsync().AsTask();
        foreach (var operation in pending)
        {
            var failure = await Assert.ThrowsAsync<FrontendFailureException>(() => operation.WaitAsync(budget.Token));
            Assert.Equal("render_unavailable", failure.Code);
        }
        await Task.WhenAll(first, second).WaitAsync(budget.Token);
        harness.OutputRenderer.BeginShutdown();
        Assert.True(process.HasExited, "Renderer disposal must join the child before returning.");
        Assert.False(Directory.Exists(harness.OutputRenderer.ModuleDirectory));
        var late = await Assert.ThrowsAsync<FrontendFailureException>(() => harness.OutputRenderer.RenderAsync(request, budget.Token, FrontendRenderKind.Vue));
        Assert.Equal("render_unavailable", late.Code);
        Assert.Null(harness.OutputRenderer.ProcessId);
    }

    [Theory(Timeout = 60_000)]
    [InlineData("Deno.exit(73)")]
    [InlineData("self.close()")]
    [InlineData("await Function(\"return import('node:process')\")().then(p => p.exit(73))")]
    [InlineData("Deno.exitCode = 73; throw new Error('worker exit code probe')")]
    public async Task WorkerExitStaysWithinItsIsolateAndKeepsTheRendererUsable(string control)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        await RenderAsync(harness, "Before worker control", budget.Token);
        var pid = Assert.IsType<int>(harness.OutputRenderer.ProcessId);
        var completion = Assert.IsAssignableFrom<Task>(harness.OutputRenderer.ProcessCompletion);
        using var result = await harness.Client.PostAsJsonAsync("/v1/render/vue",
            new FrontendRenderMarkdown(1, "control", $"<script setup>{control}</script><template><p>unreachable</p></template>",
                Vue: new FrontendVueRequest(1, "sfc")), FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.False(completion.IsCompleted, "Worker process-control attempts must not terminate the renderer generation.");
        Assert.Equal(pid, harness.OutputRenderer.ProcessId);
        Assert.Contains("After worker control", (await RenderAsync(harness, "After worker control", budget.Token)).Html);
        Assert.Equal(pid, harness.OutputRenderer.ProcessId);
    }

    [Fact(Timeout = 60_000)]
    public async Task WorkerSelfSignalCanKillItsRendererButTheNextRequestRestartsIt()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        await RenderAsync(harness, "Before worker self signal", budget.Token);
        Assert.IsType<int>(harness.OutputRenderer.ProcessId);
        var completion = Assert.IsAssignableFrom<Task>(harness.OutputRenderer.ProcessCompletion);
        using var result = await harness.Client.PostAsJsonAsync("/v1/render/vue",
            new FrontendRenderMarkdown(1, "control", "<script setup>Deno.kill(Deno.pid, 'SIGKILL')</script><template/>",
                Vue: new FrontendVueRequest(1, "sfc")), FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        await completion.WaitAsync(budget.Token);
        Assert.Null(harness.OutputRenderer.ProcessId);
        Assert.Contains("After worker self signal", (await RenderAsync(harness, "After worker self signal", budget.Token)).Html);
        Assert.NotNull(harness.OutputRenderer.ProcessId);
        Assert.NotSame(completion, harness.OutputRenderer.ProcessCompletion);
    }

    [Fact(Timeout = 60_000)]
    public async Task ProgressiveAssistantUpdatesCompileWithoutRepeatingServerSetup()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        using var capabilities = await harness.Client.GetAsync("/v1/agent/capabilities", budget.Token);
        using var advertised = JsonDocument.Parse(await capabilities.Content.ReadAsStringAsync(budget.Token));
        Assert.Equal(1, advertised.RootElement.GetProperty("rendering").GetProperty("progressiveVersion").GetInt32());
        const string source = "<script setup lang=\"ts\">\nimport {ref,computed} from 'vue';\nconst count=ref(0);const doubled=computed(()=>count.value*2);\n</script>\n\n<button @click=\"count++\">{{ count }}</button>";
        using var initialResponse = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "progressive", source, Progressive: true),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        var initial = await initialResponse.Content.ReadFromJsonAsync(FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token)
            ?? throw new InvalidOperationException("Missing progressive initial snapshot.");
        var firstComponent = Assert.IsType<FrontendVueComponent>(initial.Vue);
        Assert.Equal(64, firstComponent.SetupKey?.Length);
        Assert.Contains(">0</button>", initial.Html);
        Assert.NotEmpty(firstComponent.Code ?? "");
        const string gatedSource = "<script setup>const stage=import.meta.env.SSR?'server':'client';const browser=()=>window.location.protocol;</script>\n\n<p>{{stage}}</p>\n\n<ClientOnly><span>{{browser()}}</span></ClientOnly>";
        using var gatedResponse = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "clientonly", gatedSource, Progressive: true),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, gatedResponse.StatusCode);
        using var gated = JsonDocument.Parse(await gatedResponse.Content.ReadAsStringAsync(budget.Token));
        Assert.Contains(">server</p>", gated.RootElement.GetProperty("html").GetString());
        Assert.DoesNotContain("<span", gated.RootElement.GetProperty("html").GetString());
        Assert.False(gated.RootElement.GetProperty("vue").TryGetProperty("ssrCode", out _));
        var updatedSource = source + "\n\n<p>{{ doubled }}</p>";
        using var updateResponse = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "progressive", updatedSource, Progressive: true, CompileOnly: true),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var update = await updateResponse.Content.ReadFromJsonAsync(FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token)
            ?? throw new InvalidOperationException("Missing progressive update.");
        var nextComponent = Assert.IsType<FrontendVueComponent>(update.Vue);
        Assert.Equal(firstComponent.SetupKey, nextComponent.SetupKey);
        Assert.Equal("", update.Html);
        Assert.Equal("", nextComponent.Code);
        Assert.Contains("doubled", nextComponent.RenderCode);
        Assert.Equal(updatedSource, update.RenderedSource);
        using var invalid = await harness.Client.PostAsJsonAsync("/v1/render/markdown",
            new FrontendRenderMarkdown(1, "progressive", source, Progressive: true),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0, harness.SessionService.DescribeSession().Turns);
    }

    [Fact(Timeout = 120_000)]
    public async Task ReplyServerOnceHooksUseTheHostLedgerAndIgnoreClientSuppliedKeys()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        const string source = "<script setup>\nimport { ref } from 'vue';\nimport { onReplyServerOnce } from '@maieutics/output-client';\nconst count = ref(0);\nonReplyServerOnce('task-intent', async () => { await Promise.resolve(); count.value++; });\n</script>\n\n<p>Reply {{ count }}</p>";
        using var firstResponse = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "replyonce", source, ReplyId: "reply1"),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token)
            ?? throw new InvalidOperationException("Missing first reply snapshot.");
        Assert.Equal(new[] { "task-intent" }, first.ReplyOnce);
        Assert.Contains("Reply 1", first.Html);
        using var repeatedResponse = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "replyonce", source, ReplyId: "reply1",
                ReplyOnce: new[] { "task-intent" }),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, repeatedResponse.StatusCode);
        var repeated = await repeatedResponse.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token)
            ?? throw new InvalidOperationException("Missing repeated reply snapshot.");
        Assert.Null(repeated.ReplyOnce);
        Assert.Contains("Reply 0", repeated.Html);
        using var forgedResponse = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "replyonce", source, ReplyId: "reply2",
                ReplyOnce: new[] { "task-intent" }),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, forgedResponse.StatusCode);
        var forged = await forgedResponse.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token)
            ?? throw new InvalidOperationException("Missing forged reply snapshot.");
        Assert.Equal(new[] { "task-intent" }, forged.ReplyOnce);
        Assert.Contains("Reply 1", forged.Html);
        for (var index = 0; index < 512; index++)
        {
            using var filler = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
                new FrontendRenderMarkdown(1, "filler", "plain filler", ReplyId: $"filler-{index}"),
                FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
            Assert.Equal(HttpStatusCode.OK, filler.StatusCode);
        }
        using var afterFillers = await harness.Client.PostAsJsonAsync("/v1/render/assistant",
            new FrontendRenderMarkdown(1, "replyonce", source, ReplyId: "reply1"),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.OK, afterFillers.StatusCode);
        var unchanged = await afterFillers.Content.ReadFromJsonAsync(
            FrontendViewJsonContext.Default.FrontendRenderedMarkdown, budget.Token)
            ?? throw new InvalidOperationException("Missing post-retention reply snapshot.");
        Assert.Null(unchanged.ReplyOnce);
        Assert.Contains("Reply 0", unchanged.Html);
        using var invalid = await harness.Client.PostAsJsonAsync("/v1/render/markdown",
            new FrontendRenderMarkdown(1, "replyonce", source, ReplyId: "reply1"),
            FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task FailedRenderStillRecordsCompletedReplyHooksInTheHostLedger()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        const string failingSource = """
            <script setup>
            import { ref } from 'vue';
            import { onReplyServerOnce } from '@maieutics/output-client';
            const count = ref(0);
            const boom = () => { throw new Error('boom'); };
            onReplyServerOnce('load', async () => { await Promise.resolve(); count.value++; });
            </script>
            <template><p>{{ boom() }}</p></template>
            """;
        var failure = await Assert.ThrowsAsync<FrontendFailureException>(() =>
            RenderFragmentAsync(
                harness.OutputRenderer,
                "scope-provider",
                failingSource,
                "reply-failure",
                budget.Token));
        Assert.Equal("render_unavailable", failure.Code);

        const string fixedSource = """
            <script setup>
            import { ref } from 'vue';
            import { onReplyServerOnce } from '@maieutics/output-client';
            const count = ref(0);
            onReplyServerOnce('load', async () => { await Promise.resolve(); count.value++; });
            </script>
            <template><p>{{ count }}</p></template>
            """;
        var repeated = await RenderFragmentAsync(
            harness.OutputRenderer,
            "scope-provider",
            fixedSource,
            "reply-failure",
            budget.Token);
        Assert.Null(repeated.ReplyOnce);
        Assert.Contains(">0</p>", repeated.Html);
    }

    [Fact(Timeout = 60_000)]
    public async Task ReplyOnceLedgerSeparatesPluginScopesFromAssistantReplies()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        const string source = """
            <script setup>
            import { ref } from 'vue';
            import { onReplyServerOnce } from '@maieutics/output-client';
            const count = ref(0);
            onReplyServerOnce('load', async () => { await Promise.resolve(); count.value++; });
            </script>
            <template><p>Reply {{ count }}</p></template>
            """;
        const string replyId = "shared-reply-scope";
        var firstPlugin = await RenderFragmentAsync(
            harness.OutputRenderer,
            "plugin-first",
            source,
            replyId,
            budget.Token);
        Assert.Equal(new[] { "load" }, firstPlugin.ReplyOnce);
        Assert.Contains("Reply 1", firstPlugin.Html);

        var secondPlugin = await RenderFragmentAsync(
            harness.OutputRenderer,
            "plugin-second",
            source,
            replyId,
            budget.Token);
        Assert.Equal(new[] { "load" }, secondPlugin.ReplyOnce);
        Assert.Contains("Reply 1", secondPlugin.Html);

        var assistant = await harness.OutputRenderer.RenderAsync(
            new FrontendRenderMarkdown(1, "scope-assistant", source, ReplyId: replyId),
            budget.Token, FrontendRenderKind.Assistant);
        Assert.Equal(new[] { "load" }, assistant.ReplyOnce);
        Assert.Contains("Reply 1", assistant.Html);

        var repeatedFirst = await RenderFragmentAsync(
            harness.OutputRenderer,
            "plugin-first",
            source,
            replyId,
            budget.Token);
        Assert.Null(repeatedFirst.ReplyOnce);
        Assert.Contains("Reply 0", repeatedFirst.Html);
    }

    [Fact(Timeout = 120_000)]
    public async Task ReplyOnceLedgerDropsReplyStatesWithoutCompletedKeys()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(110));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        for (var index = 0; index < 512; index++)
        {
            await harness.OutputRenderer.RenderAsync(
                new FrontendRenderMarkdown(1, "empty-reply", "plain", ReplyId: $"empty-{index}"),
                budget.Token, FrontendRenderKind.Assistant);
        }
        var field = typeof(FrontendOutputRenderer).GetField(
            "_replyOnceLedger", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var ledger = Assert.IsType<ReplyOnceLedger>(field.GetValue(harness.OutputRenderer));
        Assert.Equal(0, ledger.EntryCount);
    }

    [Fact(Timeout = 120_000)]
    public async Task ReplyOnceCapacityIsRejectedBeforeItCanCorruptTheLedger()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(110));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        static string GroupSource(string prefix, int count)
        {
            var hooks = string.Join("\n", Enumerable.Range(0, count).Select(index =>
                $"onReplyServerOnce('{prefix}{index}', async () => {{ count.value++; }});"));
            return $$"""
                <script setup>
                import { ref } from 'vue';
                import { onReplyServerOnce } from '@maieutics/output-client';
                const count = ref(0);
                {{hooks}}
                </script>
                <template><p>{{count}}</p></template>
                """;
        }
        const string replyId = "capacity-reply";
        for (var group = 0; group < 8; group++)
        {
            var result = await RenderFragmentAsync(
                harness.OutputRenderer,
                "capacity-plugin",
                GroupSource($"g{group}-", 64),
                replyId,
                budget.Token);
            Assert.Equal(64, result.ReplyOnce?.Length);
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var failure = await Assert.ThrowsAsync<FrontendFailureException>(() =>
                RenderFragmentAsync(
                    harness.OutputRenderer,
                    "capacity-plugin",
                    GroupSource("overflow-", 1),
                    replyId,
                    budget.Token));
            Assert.Equal("render_unavailable", failure.Code);
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task SameReplyWaitersCountAgainstAdmissionAndReleaseCleanly()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(deadline.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        const string source = """
            <script setup>
            import { onServerPrefetch } from 'vue';
            onServerPrefetch(() => new Promise(() => {}));
            </script><template><p>waiting</p></template>
            """;
        using var callers = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var admitted = Enumerable.Range(0, 8)
            .Select(_ => RenderFragmentAsync(
                harness.OutputRenderer, "admission-plugin", source, "admission-reply", callers.Token))
            .ToArray();
        var busy = await Assert.ThrowsAsync<FrontendFailureException>(() =>
            RenderFragmentAsync(
                harness.OutputRenderer, "admission-plugin", source, "admission-reply", deadline.Token));
        Assert.Equal("render_busy", busy.Code);

        await callers.CancelAsync();
        foreach (var task in admitted)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        var ledgerField = typeof(FrontendOutputRenderer).GetField(
            "_replyOnceLedger", BindingFlags.Instance | BindingFlags.NonPublic);
        var ledger = Assert.IsType<ReplyOnceLedger>(ledgerField?.GetValue(harness.OutputRenderer));
        Assert.Equal(0, ledger.EntryCount);
        var requestsField = typeof(FrontendOutputRenderer).GetField(
            "_requests", BindingFlags.Instance | BindingFlags.NonPublic);
        var requests = Assert.IsType<SemaphoreSlim>(requestsField?.GetValue(harness.OutputRenderer));
        Assert.Equal(4, requests.CurrentCount);
    }

    [Fact(Timeout = 60_000)]
    public async Task SearchTextProjectionBatchesBySerializedBytesAndIsolatesFallback()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        var source = new string('中', 50_000) + " needle";
        var sources = Enumerable.Repeat(source, 8).ToArray();
        var projected = await harness.OutputRenderer.ProjectSearchTextAsync(sources, budget.Token);
        Assert.Equal(sources.Length, projected.Length);
        foreach (var item in projected)
        {
            Assert.Equal(SearchTextProjectionQuality.Exact, item.Quality);
            Assert.Equal(source, item.Text);
        }
        var pid = harness.OutputRenderer.ProcessId;
        Assert.NotNull(pid);
        var nearLimit = "---\nvalue: " + new string('中', 2000) + "\n---\n\n" +
            string.Concat(Enumerable.Repeat("{{ $frontmatter.value }}", 256));
        var split = await harness.OutputRenderer.ProjectSearchTextAsync(
            Enumerable.Repeat(nearLimit, 6).ToArray(), budget.Token);
        Assert.Equal(6, split.Length);
        foreach (var item in split)
        {
            Assert.Equal(SearchTextProjectionQuality.Exact, item.Quality);
            Assert.Equal(512_000, item.Text.Length);
        }
        Assert.Equal(pid, harness.OutputRenderer.ProcessId);
        const string invalid = "---\nfoo: [\n---\nbody";
        var oversized = new string('x', 200_001);
        var mixed = await harness.OutputRenderer.ProjectSearchTextAsync(
            ["Hello **world**", invalid, oversized], budget.Token);
        Assert.Equal(new SearchTextProjection("Hello world", SearchTextProjectionQuality.Exact), mixed[0]);
        Assert.Equal(new SearchTextProjection(invalid, SearchTextProjectionQuality.SourceFallback), mixed[1]);
        Assert.Equal(new SearchTextProjection(oversized, SearchTextProjectionQuality.SourceFallback),
            mixed[2]);
    }

    [Fact(Timeout = 60_000)]
    public async Task FragmentRenderRevokesItsGrantAfterSuccess()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "maieutics-plugin-context");
        var surface = new FragmentSurface("<template><p>ok</p></template>");
        var rendered = await new PluginFragmentRenderer(surface, harness.OutputRenderer)
            .RenderAsync("scope-provider", "card", null, budget.Token, workspaceRoot);

        Assert.Contains("ok", rendered.Html);
        var acquired = Assert.Single(surface.AcquiredGrants);
        Assert.Equal(("scope-provider", "card", workspaceRoot), acquired);
        Assert.Equal(["test-grant"], surface.RevokedGrants);
    }

    [Fact(Timeout = 60_000)]
    public async Task FragmentRenderRevokesItsGrantAfterFailure()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        await using var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false);
        var workspaceRoot = Path.Combine(Path.GetTempPath(), "maieutics-plugin-context");
        var surface = new FragmentSurface(
            "<template><p>unused</p></template>",
            renderId: new string('a', 129));

        var failure = await Assert.ThrowsAsync<FrontendFailureException>(() =>
            new PluginFragmentRenderer(surface, harness.OutputRenderer)
                .RenderAsync("scope-provider", "card", null, budget.Token, workspaceRoot));

        Assert.Equal("invalid_request", failure.Code);
        var acquired = Assert.Single(surface.AcquiredGrants);
        Assert.Equal(("scope-provider", "card", workspaceRoot), acquired);
        Assert.Equal(["test-grant"], surface.RevokedGrants);
    }

    private sealed class RendererLogger : ILogger<FrontendOutputRenderer>
    {
        internal ConcurrentQueue<(LogLevel Level, string Text)> Records { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Records.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class FragmentSurface(string source, string renderId = "test-render") : IFrontendPluginSurface
    {
        internal List<(string PluginId, string FragmentName, string? WorkspaceRoot)> AcquiredGrants { get; } = [];
        internal List<string> RevokedGrants { get; } = [];

        public FrontendPluginGateway? GetHttpGateway() => null;

        public IReadOnlyList<FrontendPluginSurfaceEntry> GetPluginSurfaces(string? workspaceRoot) => [];

        public Task<FrontendPluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
            string pluginId,
            string fragmentName,
            string? workspaceRoot,
            CancellationToken cancellationToken)
        {
            AcquiredGrants.Add((pluginId, fragmentName, workspaceRoot));
            return Task.FromResult<FrontendPluginSsrFragmentGrant?>(
                new FrontendPluginSsrFragmentGrant("test-grant", source, renderId));
        }

        public ValueTask RevokeSsrFragmentGrantAsync(string token)
        {
            RevokedGrants.Add(token);
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishUiFormAsync(
            string pluginId,
            string? workspaceRoot,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static Task<FrontendRenderedMarkdown> RenderFragmentAsync(
        FrontendOutputRenderer renderer,
        string pluginId,
        string source,
        string? replyId,
        CancellationToken cancellationToken) =>
        new PluginFragmentRenderer(new FragmentSurface(source), renderer)
            .RenderAsync(pluginId, "card", replyId, cancellationToken);

    private static async Task<FrontendRenderedMarkdown> RenderAsync(
        FrontendHarness harness, string source, CancellationToken cancellationToken)
    {
        using var response = await harness.Client.PostAsJsonAsync("/v1/render/markdown",
            new FrontendRenderMarkdown(1, "demo", source), FrontendViewJsonContext.Default.FrontendRenderMarkdown, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync(
                   FrontendViewJsonContext.Default.FrontendRenderedMarkdown, cancellationToken)
               ?? throw new InvalidOperationException("The renderer returned no snapshot.");
    }

    [Theory(Timeout = 60_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupDenialsAndMissingExecutablesKeepTheFrontendUsableAndLeaveNoChild(bool denyEnvironment)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(50));
        var harness = await FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused"), false,
            configureBuilder: builder =>
            {
                if (!denyEnvironment)
                {
                    // Keep the plugin host's real Deno; fail only the presentation child's launch.
                    builder.Services.AddSingleton(services => ActivatorUtilities.CreateInstance<FrontendOutputRenderer>(
                        services, new DenoReplOptions { Executable = "maieutics-missing-renderer-executable" }));
                }
            },
            transformConfiguration: json =>
            {
                var configuration = JsonNode.Parse(json) ?? throw new InvalidOperationException("Missing test configuration.");
                var product = configuration["Maieutics"] ?? throw new InvalidOperationException("Missing product configuration.");
                if (denyEnvironment)
                    product["Permissions"] = JsonNode.Parse("""{"Env":{"deny":["MAIEUTICS_RENDERER_NONCE"]}}""");
                return configuration.ToJsonString();
            });
        var directory = harness.OutputRenderer.ModuleDirectory;
        try
        {
            using var result = await harness.Client.PostAsJsonAsync("/v1/render/markdown",
                new FrontendRenderMarkdown(1, "demo", "# Expected fallback"), FrontendViewJsonContext.Default.FrontendRenderMarkdown, budget.Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
            using var error = JsonDocument.Parse(await result.Content.ReadAsStringAsync(budget.Token));
            Assert.Equal("render_unavailable", error.RootElement.GetProperty("code").GetString());
            Assert.Null(harness.OutputRenderer.ProcessId);
            using var alive = await harness.Client.GetAsync("/v1/agent/capabilities", budget.Token);
            Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
        }
        finally
        {
            await harness.DisposeAsync();
        }
        Assert.False(Directory.Exists(directory), "Failed startup must not retain its materialized bundle.");
    }
}
