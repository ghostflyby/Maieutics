using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.Providers.OpenAI;

namespace Maieutics.Product.Tests;

/// <summary>
///     Process smoke coverage for the published (NativeAOT or managed) executable: the tests
///     spawn the real process with `--frontend-discovery`, drive the web protocol end to end
///     (capabilities, a `%status` command turn over the events socket, a real agent turn against
///     a fake model provider), and verify the discovery file is retired on shutdown.
///     Selected by the CI NativeAOT job via the `Category=Smoke` trait.
/// </summary>
[Trait("Category", "Smoke")]
public sealed class FrontendProcessSmokeTests
{
    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableServesItsBrowserBundleWithoutRelaxingApiAuthentication()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("browser-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted);
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path, browser: true);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        using var client = new HttpClient();
        client.BaseAddress = new Uri(Assert.IsType<string>(discovery.GetProperty("url").GetString()));
        using var page = await client.GetAsync("/ui/", budget.Token);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("/ui/app.js", await page.Content.ReadAsStringAsync(budget.Token));
        using var bundle = await client.GetAsync("/ui/app.js", budget.Token);
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        Assert.NotEmpty(await bundle.Content.ReadAsByteArrayAsync(budget.Token));
        using var denied = await client.GetAsync("/v1/agent/session", budget.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            discovery.GetProperty("token").GetString());
        using var authorized = await client.GetAsync("/v1/agent/session", budget.Token);
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableProjectsFormsAndBinaryDisplaysFromItsRealRepl()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("vue-form-smoke");
        const string code = """
            if ('widgets' in maieutics || 'registerFamily' in maieutics.ui || 'model' in maieutics.ui)
              throw new Error('retired UI authoring must not be exposed');
            const identity = <T>(value: T) => value;
            const approval = await maieutics.ui.form({ title: 'Vue form smoke', fields: [{ name: 'note', type: 'text' }] });
            await Deno.jupyter.display(approval);
            await approval.update({ title: 'Updated Vue form' });
            await approval.close();
            await Deno.jupyter.display({ 'application/pdf': new TextEncoder().encode('%PDF-1.4\n%%EOF\n') }, { raw: true });
            identity('vue-form-published');
            """;
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            toolFlow: true, toolName: "repl_execute", toolArgumentsJson: JsonSerializer.Serialize(new { code }),
            expectedToolResultText: "vue-form-published");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path, persistence: true);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var url = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL");
        var token = discovery.GetProperty("token").GetString();
        using var client = new HttpClient();
        client.BaseAddress = new Uri(url);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", budget.Token);
        var id = session.GetProperty("id").GetString();
        using var warmedView = await client.GetAsync($"/v1/agent/sessions/{id}/view/entries?limit=80", budget.Token);
        warmedView.EnsureSuccessStatusCode();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await socket.ConnectAsync(new Uri($"ws://{new Uri(url).Authority}/v1/agent/sessions/{id}/events"), budget.Token);
        try
        {
            await ReceiveEventFrameAsync(socket, budget.Token);
            using var submitted = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/queue",
                new { items = new[] { new { text = "Show the Vue form" } } }, budget.Token);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            var displayed = false;
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(socket, budget.Token);
                var type = frame.GetProperty("type").GetString();
                if (type == "repl.display")
                {
                    var data = frame.GetProperty("data");
                    if (data.TryGetProperty("application/vnd.maieutics.form+json", out var form))
                    {
                        Assert.Equal(1, form.GetProperty("version").GetInt32());
                        Assert.Equal("Vue form smoke", form.GetProperty("state").GetProperty("title").GetString());
                        Assert.False(form.TryGetProperty("viewFamily", out _));
                        displayed = true;
                    }
                }
                if (type == "run.failed") Assert.Fail(frame.GetRawText());
                if (type == "run.completed") break;
            }
            await provider.Completion.WaitAsync(budget.Token);
            Assert.True(displayed, "The published kernel and real REPL must emit versioned form data.");
            var page = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{id}/view/entries?limit=80", budget.Token);
            var epoch = page.GetProperty("epoch").GetString();
            var projectedForm = false;
            var projectedPdf = false;
            foreach (var entry in page.GetProperty("entries").EnumerateArray())
            {
                if (entry.GetProperty("kind").GetString() != "display") continue;
                var blockId = Uri.EscapeDataString(entry.GetProperty("id").GetString() ?? throw new InvalidOperationException("Missing block id"));
                var content = await client.GetFromJsonAsync<JsonElement>(
                    $"/v1/agent/sessions/{id}/view/blocks/{blockId}?epoch={epoch}&revision={entry.GetProperty("contentRevision").GetString()}", budget.Token);
                if (!content.TryGetProperty("presentation", out var presentation) || presentation.GetProperty("kind").GetString() != "mime") continue;
                var bundle = presentation.GetProperty("value");
                if (bundle.TryGetProperty("application/vnd.maieutics.form+json", out var form))
                {
                    Assert.Equal(1, form.GetProperty("version").GetInt32());
                    Assert.Single(form.GetProperty("state").GetProperty("fields").EnumerateArray());
                    projectedForm = true;
                }
                if (bundle.TryGetProperty("application/pdf", out var pdf))
                {
                    var expected = "%PDF-1.4\n%%EOF\n"u8.ToArray();
                    var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(expected));
                    var path = pdf.GetProperty("$object").GetString();
                    Assert.Equal($"/v1/objects/{hash}", path);
                    Assert.Equal(expected.Length, pdf.GetProperty("byteLength").GetInt64());
                    Assert.Equal(expected, await client.GetByteArrayAsync(path, budget.Token));
                    projectedPdf = true;
                }
            }
            Assert.True(projectedForm, "The published conversation content route must retain the real REPL form descriptor.");
            Assert.True(projectedPdf, "The projected binary MIME must resolve to the bytes emitted by the real REPL.");
        }
        finally { socket.Abort(); }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(null, true)]
    [InlineData(MaieuticsProcessSandboxReadMode.Allowlist, false)]
    public async Task PublishedExecutableRunsSandboxedCommandsThroughItsRealRepl(
        MaieuticsProcessSandboxReadMode? readMode, bool hostRead)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Windows has no process sandbox launcher.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("process-smoke");
        await using var host = TempArea.Create("process-host-smoke");
        await using var ordinaryHost = TempArea.CreateUnder(
            Path.Combine(AppContext.BaseDirectory, ".process-smoke-fixtures"),
            "process-host-ordinary");
        var dataRoot = Path.Combine(host.Path, "data");
        var ordinary = Path.Combine(ordinaryHost.Path, "tool.conf");
        var discoveryFile = Path.Combine(host.Path, "discovery.json");
        var agentRoot = Directory.CreateDirectory(Path.Combine(dataRoot, "agent")).FullName;
        var protectedFile = Path.Combine(agentRoot, "protected.txt");
        await File.WriteAllTextAsync(ordinary, "sandboxed", budget.Token);
        await File.WriteAllTextAsync(protectedFile, "private", budget.Token);
        var code = $$"""
            const ordinary = {{JsonSerializer.Serialize(ordinary)}};
            const protectedFile = {{JsonSerializer.Serialize(protectedFile)}};
            const discoveryFile = {{JsonSerializer.Serialize(discoveryFile)}};
            const hostRead = {{JsonSerializer.Serialize(hostRead)}};
            const child = await new Deno.Command("/bin/cat", { args: [ordinary] }).output();
            if (child.success !== hostRead || (hostRead && new TextDecoder().decode(child.stdout) !== "sandboxed"))
              throw new Error("Captured command did not honor the configured read baseline");
            const secret = await new Deno.Command("/bin/cat", { args: [protectedFile] }).output();
            if (secret.success) throw new Error("Captured command read private kernel data");
            const discovery = await new Deno.Command("/bin/sh", {
              args: ["-c", '( : <"$1" ) 2>/dev/null', "smoke", discoveryFile],
            }).output();
            if (discovery.success) throw new Error("Captured command opened the relative discovery file");
            const terminal = await maieutics.connect().terminal.run({
              executable: "/bin/sh",
              args: ["-c", "if cat \"$2\" 2>/dev/null; then exit 4; fi; if test \"$3\" = host; then cat \"$1\"; else if cat \"$1\" 2>/dev/null; then exit 5; fi; printf sandboxed; fi > terminal-smoke.txt",
                     "smoke", ordinary, protectedFile, hostRead ? "host" : "allowlist"],
              timeoutSeconds: 10,
            });
            if (!terminal.settled || terminal.exitCode !== 0)
              throw new Error("Terminal command failed: " + JSON.stringify(terminal));
            "process-sandbox-published";
            """;
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            toolFlow: true, toolName: "repl_execute", toolArgumentsJson: JsonSerializer.Serialize(new { code }),
            expectedToolResultText: "process-sandbox-published");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path, dataRoot: dataRoot, readMode: readMode,
            relativeDiscoveryFile: Path.GetRelativePath(Path.GetTempPath(), discoveryFile));
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var token = Assert.IsType<string>(discovery.GetProperty("token").GetString());
        using var client = new HttpClient();
        client.BaseAddress = new Uri(Assert.IsType<string>(discovery.GetProperty("url").GetString()));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await CreateBoundSessionAsync(client, workspace.Path, budget.Token);
        var id = Assert.IsType<string>(session.GetProperty("id").GetString());
        using var submitted = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/queue",
            new { items = new[] { new { text = "Run the sandboxed commands" } } }, budget.Token);
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        var queued = await submitted.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        var item = Assert.Single(queued.GetProperty("items").EnumerateArray());
        var itemId = Assert.IsType<string>(item.GetProperty("id").GetString());
        var runId = await WaitForQueuedRunAsync(client, id, itemId, token, budget.Token);
        var transcript = await WaitForTranscriptTurnAsync(client, id, runId, token, budget.Token);
        await provider.Completion.WaitAsync(budget.Token);
        var output = Path.Combine(workspace.Path, "terminal-smoke.txt");
        Assert.True(File.Exists(output), transcript.GetRawText());
        Assert.Equal("sandboxed", await File.ReadAllTextAsync(output, budget.Token));
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedExecutableClassifiesProviderFailures(bool streaming)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("provider-error-smoke");
        const string secret = "provider-private-text";
        var body = streaming
            ? "data: {\"error\":{\"code\":\"insufficient_quota\",\"message\":\"" + secret + "\"}}\n\n"
            : "{\"error\":{\"code\":\"invalid_api_key\",\"message\":\"" + secret + "\"}}";
        await using var provider = new ProviderErrorTests.ErrorServer(streaming ? 200 : 401, body, streaming);
        await using var process = StartHostProcess(new Uri(provider.Endpoint, "v1/"), workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var url = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL");
        var token = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("Missing token");
        using var client = new HttpClient();
        client.BaseAddress = new Uri(url);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", budget.Token);
        var id = session.GetProperty("id").GetString();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await socket.ConnectAsync(new Uri($"ws://{new Uri(url).Authority}/v1/agent/sessions/{id}/events"), budget.Token);
        try
        {
            Assert.Equal("hello", (await ReceiveEventFrameAsync(socket, budget.Token)).GetProperty("type").GetString());
            using var submitted = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/queue",
                new { items = new[] { new { text = "hello" } } }, budget.Token);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(socket, budget.Token);
                var type = frame.GetProperty("type").GetString();
                Assert.NotEqual("run.completed", type);
                if (type != "run.failed") continue;
                Assert.Equal(streaming ? "agent_provider_quota_exceeded" : "agent_provider_authentication",
                    frame.GetProperty("code").GetString());
                var message = frame.GetProperty("message").GetString() ?? "";
                Assert.Contains(streaming ? "quota" : "HTTP 401", message);
                Assert.DoesNotContain(secret, message);
                break;
            }
        }
        finally { socket.Abort(); }
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableRendersThroughItsEmbeddedOfflineChild()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("rendering-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: "unused");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var url = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL");
        var token = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("Missing token");
        using var client = new HttpClient();
        client.BaseAddress = new Uri(url);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsJsonAsync("/v1/render/markdown",
            new { version = 1, documentId = "published", source = "# Demo\n\n[[toc]]\n\n## Contents {#contents}\n\n> [!NOTE]\n> Alert\n\n::: tip\nSSR from Deno\n:::\n\n::: code-group\n```ts:line-numbers=7 {2} [report.ts]\n// [!code highlight]\nconst total = 42;\n```\n\n```json [report.json]\n{}\n```\n:::" }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        Assert.Equal(1, result.GetProperty("version").GetInt32());
        Assert.Contains("published-demo", result.GetProperty("html").GetString());
        Assert.Contains("custom-block tip", result.GetProperty("html").GetString());
        Assert.Contains("href=\"#published-contents\">Contents</a>", result.GetProperty("html").GetString());
        Assert.Contains("custom-block note github-alert", result.GetProperty("html").GetString());
        Assert.Contains("shiki", result.GetProperty("html").GetString());
        Assert.Contains("vp-code-group", result.GetProperty("html").GetString());
        Assert.Contains("data-line=\"7\"", result.GetProperty("html").GetString());
        Assert.Contains("--vscode", result.GetProperty("css").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableEvaluatesExplicitTemplateSnapshots()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("template-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        using var client = new HttpClient();
        client.BaseAddress = new Uri(discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", discovery.GetProperty("token").GetString());
        using var response = await client.PostAsJsonAsync("/v1/render/template", new
        {
            version = 1, documentId = "published", source = "{{ report.total.toFixed(2) }} {{ empty }}\n\nLater prose",
            template = new
            {
                version = 1, bindings = new object[] {
                new { name = "report", state = "ready", value = new { total = 42 } },
                new { name = "empty", state = "ready", undefined = true }
            }
            }
        }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        Assert.Contains(">42.00</span>", result.GetProperty("html").GetString());
        Assert.Contains("Later prose", result.GetProperty("html").GetString());
        Assert.Equal("ready", result.GetProperty("expressions")[1].GetProperty("state").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableRendersLiveVueComponentThroughIsolatedWorker()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("vue-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        using var client = new HttpClient();
        client.BaseAddress = new Uri(discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", discovery.GetProperty("token").GetString());
        using var response = await client.PostAsJsonAsync("/v1/render/vue", new
        {
            version = 1, documentId = "published", vue = new { version = 1, format = "markdown" },
            source = "# Counter\n\n<script setup>import { ref } from 'vue'; const count = ref(0);</script>\n\n<button @click=\"count++\">Count</button><span>{{ count }}</span>\n\n<style scoped>button {color:red;}</style>"
        }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        Assert.Contains(">0</span>", result.GetProperty("html").GetString());
        Assert.Contains("[data-v-published]", result.GetProperty("css").GetString());
        Assert.Equal(1, result.GetProperty("vue").GetProperty("version").GetInt32());
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableRendersSealedLiveAssistantVue()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("assistant-vue-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        using var client = new HttpClient();
        client.BaseAddress = new Uri(discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", discovery.GetProperty("token").GetString());
        using var response = await client.PostAsJsonAsync("/v1/render/assistant", new
        {
            version = 1, documentId = "published",
            source = "---\ntitle: Counter\n---\n# Counter\n\n<script setup>import { ref } from 'vue'; const count = ref(0);</script>\n\n<button @click=\"count++\">+</button><span>{{ count }}</span>"
        }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        Assert.Contains(">0</span>", result.GetProperty("html").GetString());
        Assert.DoesNotContain("title: Counter", result.GetProperty("html").GetString());
        Assert.Equal(1, result.GetProperty("vue").GetProperty("version").GetInt32());
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedRendererRejectsKernelSignalsAndRecoversFromWorkerSelfSignals()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("renderer-process-control-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "unused");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        using var client = new HttpClient();
        client.BaseAddress = new Uri(discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", discovery.GetProperty("token").GetString());
        var kernelPid = discovery.GetProperty("pid").GetInt32();
        using var attempt = await client.PostAsJsonAsync("/v1/render/vue", new
        {
            version = 1, documentId = "control", vue = new { version = 1, format = "sfc" },
            source = $"<script setup>Deno.kill({kernelPid}, 'SIGKILL')</script><template/>"
        }, budget.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, attempt.StatusCode);
        using var selfSignal = await client.PostAsJsonAsync("/v1/render/vue", new
        {
            version = 1, documentId = "self", vue = new { version = 1, format = "sfc" },
            source = "<script setup>Deno.kill(Deno.pid, 'SIGKILL')</script><template/>"
        }, budget.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, selfSignal.StatusCode);
        using var recovered = await client.PostAsJsonAsync("/v1/render/markdown", new
        {
            version = 1, documentId = "after", source = "Kernel survived worker signal"
        }, budget.Token);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        var result = await recovered.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
        Assert.Contains("Kernel survived worker signal", result.GetProperty("html").GetString());
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableGeneratesAndPublishesASessionTitle()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("title-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            answer: "修复工作区诊断", requestCount: 2);
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path, autoTitle: true);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var url = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL");
        var token = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("Missing token");
        using var client = new HttpClient();
        client.BaseAddress = new Uri(url);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", budget.Token);
        var id = session.GetProperty("id").GetString();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await socket.ConnectAsync(new Uri($"ws://{new Uri(url).Authority}/v1/agent/sessions/{id}/events"), budget.Token);
        try
        {
            Assert.Equal("hello", (await ReceiveEventFrameAsync(socket, budget.Token)).GetProperty("type").GetString());
            using var submitted = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/queue",
                new { items = new[] { new { text = "修复工作区诊断" } } }, budget.Token);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            var titled = false;
            var completed = false;
            while (!titled || !completed)
            {
                var frame = await ReceiveEventFrameAsync(socket, budget.Token);
                var type = frame.GetProperty("type").GetString();
                if (type == "session.updated" && frame.GetProperty("session").GetProperty("titleSource").GetString() == "initial")
                {
                    Assert.Equal("修复工作区诊断", frame.GetProperty("session").GetProperty("title").GetString());
                    Assert.False(frame.TryGetProperty("runId", out _));
                    Assert.False(frame.TryGetProperty("sequence", out _));
                    Assert.True(frame.GetProperty("session").GetProperty("titleRevision").GetInt64() > 0);
                    titled = true;
                }
                if (type == "run.failed") Assert.Fail("The title smoke run failed.");
                if (type == "run.completed") completed = true;
            }
            Assert.True(titled, "Generated metadata must reach the session socket independently of run completion.");
            await provider.Completion.WaitAsync(budget.Token);
            var requests = provider.RequestBodies.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Contains("skill://maieutics-rendering", requests[0].GetRawText());
            Assert.DoesNotContain("skill://maieutics-rendering", requests[1].GetRawText());
            var metadata = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{id}", budget.Token);
            Assert.Equal("修复工作区诊断", metadata.GetProperty("title").GetString());
            var transcript = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{id}/transcript", budget.Token);
            var turn = Assert.Single(transcript.GetProperty("turns").EnumerateArray());
            Assert.Equal(["user", "runtime", "assistant"], turn.GetProperty("messages").EnumerateArray()
                .Select(message => message.GetProperty("role").GetString()));
        }
        finally { socket.Abort(); }
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableInvokesTaskTitleToolWithoutAnInitialRequest()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("title-tool-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            toolFlow: true, toolName: "set_task_title", toolArgumentsJson: """{"title":"Task renamed by Agent"}""",
            expectedToolResultText: "staged");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path, autoTitle: true);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var url = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL");
        var token = discovery.GetProperty("token").GetString();
        using var client = new HttpClient();
        client.BaseAddress = new Uri(url);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", budget.Token);
        var id = session.GetProperty("id").GetString();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await socket.ConnectAsync(new Uri($"ws://{new Uri(url).Authority}/v1/agent/sessions/{id}/events"), budget.Token);
        try
        {
            await ReceiveEventFrameAsync(socket, budget.Token);
            using var submitted = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/queue",
                new { items = new[] { new { text = "Change task scope" } } }, budget.Token);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(socket, budget.Token);
                if (frame.GetProperty("type").GetString() == "run.failed") Assert.Fail("The title tool run failed.");
                if (frame.GetProperty("type").GetString() == "run.completed") break;
            }
            await provider.Completion.WaitAsync(budget.Token);
            var metadata = await client.GetFromJsonAsync<JsonElement>($"/v1/agent/sessions/{id}", budget.Token);
            Assert.Equal("Task renamed by Agent", metadata.GetProperty("title").GetString());
            Assert.Equal("tool", metadata.GetProperty("titleSource").GetString());
        }
        finally { socket.Abort(); }
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableResumesAfterAScopedSchemaAnswer()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("schema-request-smoke");
        await using var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            toolFlow: true, toolName: "request_input",
            toolArgumentsJson: """{"prompt":"What name?","schema":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}}""",
            expectedToolResultText: "Ada");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var url = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("Missing URL");
        var token = discovery.GetProperty("token").GetString();
        using var client = new HttpClient();
        client.BaseAddress = new Uri(url);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await client.GetFromJsonAsync<JsonElement>("/v1/agent/session", budget.Token);
        var id = session.GetProperty("id").GetString();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await socket.ConnectAsync(
            new Uri($"ws://{new Uri(url).Authority}/v1/agent/sessions/{id}/events?inputRequests=1"), budget.Token);
        try
        {
            await ReceiveEventFrameAsync(socket, budget.Token);
            using var submitted = await client.PostAsJsonAsync($"/v1/agent/sessions/{id}/turns",
                new { text = "Ask for a name." }, budget.Token);
            Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
            var answered = false;
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(socket, budget.Token);
                switch (frame.GetProperty("type").GetString())
                {
                    case "input.request":
                        var requestId = frame.GetProperty("requestId").GetString();
                        Assert.Equal("request", frame.GetProperty("kind").GetString());
                        using (var response = await client.PostAsJsonAsync(
                                   $"/v1/agent/sessions/{id}/inputs/{requestId}",
                                   new { action = "accept", value = """{"name":"Ada"}""" }, budget.Token))
                            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        answered = true;
                        break;
                    case "run.failed":
                        Assert.Fail($"The schema-request turn failed: {frame}");
                        break;
                    case "run.completed":
                        Assert.True(answered, "The tool continuation must follow the scoped answer.");
                        await provider.Completion.WaitAsync(budget.Token);
                        Assert.Equal(2, provider.RequestBodies.Count);
                        Assert.All(provider.RequestBodies, request =>
                        {
                            var body = request.GetRawText();
                            Assert.Contains("Output target capabilities for this run:", body, StringComparison.Ordinal);
                            Assert.Contains("Target: human.", body, StringComparison.Ordinal);
                            Assert.Contains("Images: not supported.", body, StringComparison.Ordinal);
                        });
                        return;
                }
            }
        }
        finally { socket.Abort(); }
    }

    [Theory(Timeout = 120_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedExecutableRoutesDocumentEditingAndSaveAllThroughTheFrontend(bool saveAll)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        await using var workspace = TempArea.Create("document-smoke");
        var provider = new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            toolFlow: true, toolName: saveAll ? "ide_save_all" : "ide_apply_edit",
            toolArgumentsJson: saveAll ? "{}" : """{"edit":{"changes":{"workspace://local/smoke.txt":[{"range":{"start":{"line":1,"character":1},"end":{"line":1,"character":1}},"newText":"smoke body\n"}]}}}""",
            expectedToolResultText: "smoke.txt");
        await using var process = StartHostProcess(provider.Endpoint, workspace.Path);
        var discovery = await process.WaitForDiscoveryAsync(budget.Token);
        var baseUrl = discovery.GetProperty("url").GetString() ?? throw new InvalidOperationException("No URL");
        var token = discovery.GetProperty("token").GetString() ?? throw new InvalidOperationException("No token");
        using var client = new HttpClient();
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var session = await CreateBoundSessionAsync(client, workspace.Path, budget.Token);
        var sessionId = session.GetProperty("id").GetString();
        using var events = new ClientWebSocket();
        events.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await events.ConnectAsync(new Uri($"ws://{new Uri(baseUrl).Authority}/v1/agent/sessions/{sessionId}/events?ide=1"), budget.Token);
        try
        {
            Assert.Equal("hello", (await ReceiveEventFrameAsync(events, budget.Token)).GetProperty("type").GetString());
            using var turn = await client.PostAsJsonAsync($"/v1/agent/sessions/{sessionId}/queue",
                new { items = new[] { new { text = "edit the document buffer" } } }, budget.Token);
            Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
            var reads = 0;
            var applies = 0;
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(events, budget.Token);
                var type = frame.GetProperty("type").GetString();
                if (type is "run.completed" or "run.failed")
                {
                    Assert.Equal("run.completed", type);
                    break;
                }
                if (type != "ide.request") continue;
                var request = frame.GetProperty("data");
                var parameters = request.GetProperty("params");
                object value;
                if (request.GetProperty("method").GetString() == "maieutics/documents/dirty")
                {
                    reads++;
                    Assert.True(saveAll);
                    value = new { documents = new[] { new { uri = new Uri(Path.Combine(workspace.Path, "smoke.txt")).AbsoluteUri, version = 1, kind = "text" } } };
                }
                else if (request.GetProperty("method").GetString() == "maieutics/documents/save")
                {
                    applies++;
                    Assert.True(saveAll);
                    var document = Assert.Single(parameters.GetProperty("documents").EnumerateArray());
                    Assert.Equal(1, document.GetProperty("version").GetInt32());
                    value = new { status = "saved", saved = new[] { document.GetProperty("uri").GetString() } };
                }
                else if (request.GetProperty("method").GetString() == "maieutics/documents/read")
                {
                    reads++;
                    value = new { documents = new[] { new { uri = parameters.GetProperty("uris")[0].GetString(), content = "", version = 1 } } };
                }
                else
                {
                    Assert.Equal("maieutics/documents/apply", request.GetProperty("method").GetString());
                    applies++;
                    var document = Assert.Single(parameters.GetProperty("documents").EnumerateArray());
                    Assert.Equal("smoke body\n", document.GetProperty("content").GetString());
                    Assert.Equal(1, document.GetProperty("version").GetInt32());
                    Assert.Equal(64, document.GetProperty("expectedHash").GetString()?.Length);
                    value = new { applied = true };
                }
                using var answer = await client.PostAsJsonAsync($"/v1/agent/ide/{request.GetProperty("requestId").GetString()}", new { value }, budget.Token);
                Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            }
            Assert.Equal(1, reads);
            Assert.Equal(1, applies);
            Assert.False(File.Exists(Path.Combine(workspace.Path, "smoke.txt")));
        }
        finally { events.Abort(); }
    }

    [Fact(Timeout = 120_000)]
    public async Task PublishedExecutableServesTheFrontendProtocol()
    {
        // The scripted tool flow doubles as the published-process function
        // continuation check: the model calls write_text, the AOT process
        // marshals arguments through the source-generated tool contract,
        // writes the file, and returns the structured result to the model.
        var workspace = Path.Combine(
            Path.GetTempPath(),
            $"maieutics-smoke-workspace-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var skillDirectory = Path.Combine(workspace, ".agents", "skills", "smoke");
        Directory.CreateDirectory(skillDirectory);
        await File.WriteAllTextAsync(Path.Combine(skillDirectory, "SKILL.md"),
            "---\nname: smoke\ndescription: Smoke test context\n---\nExplicit smoke context body.\n",
            TestContext.Current.CancellationToken);
        var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            toolFlow: true,
            toolName: "write_text",
            toolArgumentsJson: """{"uri":"workspace://local/smoke.txt","content":"smoke body\n"}""",
            // The tool result rides inside the tool message's JSON-escaped
            // content, so match a substring without quotes or colons.
            expectedToolResultText: "smoke.txt");
        var process = StartHostProcess(provider.Endpoint, workspace);
        try
        {
            var discovery = await process.WaitForDiscoveryAsync(TestContext.Current.CancellationToken);

            var baseUrl = discovery.GetProperty("url").GetString()!;
            var token = discovery.GetProperty("token").GetString()!;
            var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
            try
            {
                var capabilities = await client.GetFromJsonAsync<JsonElement>(
                    "/v1/agent/capabilities", TestContext.Current.CancellationToken);
                Assert.Equal(1, capabilities.GetProperty("protocolVersion").GetInt32());
                Assert.Equal(1, capabilities.GetProperty("conversationView").GetProperty("version").GetInt32());
                Assert.Equal(1, capabilities.GetProperty("structuredInput").GetProperty("version").GetInt32());
                var session = await CreateBoundSessionAsync(client, workspace, TestContext.Current.CancellationToken);
                Assert.False(session.GetProperty("persistenceEnabled").GetBoolean());
                var sessionId = session.GetProperty("id").GetString()!;

                using var response = await client.PostAsJsonAsync(
                    $"/v1/agent/sessions/{sessionId}/turns",
                    new { text = "%status" },
                    TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
                Assert.Contains("### Maieutics status", body.GetProperty("markdown").GetString());

                var turn = await client.PostAsJsonAsync(
                    $"/v1/agent/sessions/{sessionId}/queue",
                    new
                    {
                        items = new[] { new { input = new { text = "write the smoke file [example](skill://absent)",
                        context = new[] { new { kind = "skill", name = "smoke" } } } } }
                    },
                    TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.Accepted, turn.StatusCode);
                var item = Assert.Single((await turn.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
                    .GetProperty("items").EnumerateArray());
                var itemId = item.GetProperty("id").GetString() ?? throw new InvalidOperationException("Missing queued item id.");
                var runId = await WaitForQueuedRunAsync(client, sessionId, itemId, token, TestContext.Current.CancellationToken);

                var transcript = await WaitForTranscriptTurnAsync(
                    client,
                    sessionId,
                    runId,
                    token,
                    TestContext.Current.CancellationToken);
                Assert.Equal(runId, transcript.GetProperty("runId").GetString());
                Assert.Contains("[example](skill://absent)", transcript.GetRawText());
                Assert.Contains("Explicit smoke context body.", transcript.GetRawText());
                // The tool flow commits the intermediate tool-call messages, so
                // the final assistant answer is the transcript's last message.
                var messages = transcript.GetProperty("messages");
                Assert.Equal("tool-backed answer", messages[messages.GetArrayLength() - 1].GetProperty("parts")[0]
                    .GetProperty("text").GetString());

                // The write_text tool result reached the model (the fake provider
                // asserts "smoke.txt" rode in the follow-up request) and the
                // canonical transcript records the structured result envelope.
                Assert.Contains("smoke.txt", transcript.GetRawText());
                var page = await client.GetFromJsonAsync<JsonElement>(
                    $"/v1/agent/sessions/{sessionId}/view/entries?offset=0&limit=1", TestContext.Current.CancellationToken);
                var entry = Assert.Single(page.GetProperty("entries").EnumerateArray());
                Assert.Equal("input", entry.GetProperty("kind").GetString());
                var blockId = Uri.EscapeDataString(entry.GetProperty("id").GetString() ?? throw new InvalidOperationException("Missing view block id"));
                var viewBody = await client.GetFromJsonAsync<JsonElement>(
                    $"/v1/agent/sessions/{sessionId}/view/blocks/{blockId}?epoch={page.GetProperty("epoch").GetString()}&revision={entry.GetProperty("contentRevision").GetString()}",
                    TestContext.Current.CancellationToken);
                Assert.Equal("write the smoke file [example](skill://absent)", viewBody.GetProperty("text").GetString());
                Assert.NotEmpty(provider.RequestBodies);
                Assert.All(provider.RequestBodies, request =>
                {
                    var requestText = request.GetRawText();
                    Assert.Contains("skill://maieutics-rendering", requestText);
                    // The ephemeral host must still compose the skill catalogue into the
                    // system prompt instead of silently dropping it.
                    Assert.Contains("## Skills", requestText);
                    Assert.Contains("smoke: Smoke test context (skill://smoke)", requestText);
                });
            }
            finally
            {
                client.Dispose();
            }
        }
        finally
        {
            // The child must never outlive the test, including on failures: a leaked
            // host keeps running for the rest of the job and holds the temp files.
            await process.DisposeAsync();
            try
            {
                await TempArea.DeleteAsync(workspace, CancellationToken.None);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup on the same grounds as the discovery file.
            }
        }
    }

    private static async Task<string> WaitForQueuedRunAsync(
        HttpClient client, string sessionId, string itemId, string token, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        var httpBase = client.BaseAddress ?? throw new InvalidOperationException("Missing smoke base URL.");
        await socket.ConnectAsync(new Uri($"ws://{httpBase.Authority}/v1/agent/sessions/{sessionId}/events"), budget.Token);
        try
        {
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(socket, budget.Token);
                if (frame.GetProperty("type").GetString() != "queue.updated") continue;
                foreach (var outcome in frame.GetProperty("queue").GetProperty("outcomes").EnumerateArray())
                {
                    if (outcome.GetProperty("itemId").GetString() != itemId) continue;
                    Assert.False(outcome.TryGetProperty("error", out _), "The published queue failed before starting its run.");
                    if (outcome.TryGetProperty("runId", out var run) && run.GetString() is { } runId) return runId;
                }
            }
        }
        finally { socket.Abort(); }
    }

    /// <summary>Awaits the run's terminal frame on the session's events socket — the
    /// protocol's completion signal — then reads the transcript once: the turn is
    /// committed before the terminal frame is published, so no retry backs the read.</summary>
    private static async Task<JsonElement> WaitForTranscriptTurnAsync(
        HttpClient client,
        string sessionId,
        string runId,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(TimeSpan.FromSeconds(45));

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");
        var httpBase = client.BaseAddress ?? throw new InvalidOperationException("The smoke client has no base address.");
        var socketUri = new Uri(
            new Uri($"ws://{httpBase.Authority}{httpBase.AbsolutePath}"),
            $"/v1/agent/sessions/{sessionId}/events?runId={runId}");
        await socket.ConnectAsync(socketUri, wait.Token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var frame = await ReceiveEventFrameAsync(socket, wait.Token).ConfigureAwait(false);
                if (frame.GetProperty("type").GetString() is not ("run.completed" or "run.failed")) continue;
                if (frame.GetProperty("runId").GetString() != runId) continue;
                break;
            }
        }
        finally
        {
            // The events handler serves live frames until its peer aborts — a graceful
            // close would wait for a close frame the server never sends for a settled
            // run. Abort the transport: the server observes RequestAborted and tears
            // down.
            socket.Abort();
        }

        var transcript = await client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript",
            wait.Token).ConfigureAwait(false);
        return transcript.GetProperty("turns")[0];
    }

    private static async Task<JsonElement> ReceiveEventFrameAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(
                new ArraySegment<byte>(buffer),
                cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException(
                    "The smoke events socket closed before the run's terminal frame arrived.");
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return JsonDocument.Parse(message.ToArray()).RootElement.Clone();
        }
    }

    private static async Task<JsonElement> CreateBoundSessionAsync(
        HttpClient client, string workspaceRoot, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(
            "/v1/agent/sessions",
            new { workspaceRoot },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    }

    private static SmokeHostProcess StartHostProcess(
        Uri endpoint,
        string workspaceRoot, bool autoTitle = false, string? dataRoot = null,
        MaieuticsProcessSandboxReadMode? readMode = null, string? relativeDiscoveryFile = null,
        bool browser = false, bool persistence = false)
    {
        _ = workspaceRoot;
        string? ownedDataRoot = null;
        var effectiveDataRoot = dataRoot ?? (ownedDataRoot = Path.Combine(
            Path.GetTempPath(), $"maieutics-smoke-data-{Guid.NewGuid():N}"));
        var nativeExecutable = Environment.GetEnvironmentVariable("MAIEUTICS_TEST_HOST_EXECUTABLE");
        var executablePath = string.IsNullOrWhiteSpace(nativeExecutable)
            ? null
            : Path.GetFullPath(nativeExecutable);
        if (executablePath is not null && !File.Exists(executablePath))
            throw new FileNotFoundException("The configured Maieutics test host executable does not exist.",
                executablePath);

        var assemblyPath = executablePath is null ? GetManagedHostAssemblyPath() : null;
        var configurationFile = Path.Combine(
            Path.GetTempPath(), $"maieutics-smoke-config-{Guid.NewGuid():N}.json");
        File.WriteAllText(configurationFile, "{}");
        var discoveryPath = relativeDiscoveryFile is null
            ? Path.Combine(Path.GetTempPath(), $"maieutics-smoke-discovery-{Guid.NewGuid():N}.json")
            : Path.GetFullPath(relativeDiscoveryFile, Path.GetTempPath());

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath ?? "dotnet",
            WorkingDirectory = Path.GetTempPath(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (assemblyPath is not null) startInfo.ArgumentList.Add(assemblyPath);
        if (browser) startInfo.ArgumentList.Add("--web");
        startInfo.ArgumentList.Add("--config");
        startInfo.ArgumentList.Add(configurationFile);
        startInfo.ArgumentList.Add("--frontend-discovery");
        startInfo.ArgumentList.Add(relativeDiscoveryFile ?? discoveryPath);
        startInfo.ArgumentList.Add("--Maieutics:DataRoot");
        startInfo.ArgumentList.Add(effectiveDataRoot);
        if (persistence)
        {
            startInfo.ArgumentList.Add("--Maieutics:Agent:Persistence:Enabled");
            startInfo.ArgumentList.Add("true");
        }
        else
        {
            // Persistence is on by default, so the explicit opt-out is what makes this a
            // genuinely ephemeral host rather than silently inheriting the persistent path.
            startInfo.ArgumentList.Add("--ephemeral");
        }
        if (readMode is { } selectedReadMode)
        {
            startInfo.ArgumentList.Add("--Maieutics:ProcessSandbox:ReadMode");
            startInfo.ArgumentList.Add(selectedReadMode.ToString());
        }
        startInfo.ArgumentList.Add("--Maieutics:Agent:AutoTitle");
        startInfo.ArgumentList.Add(autoTitle ? "true" : "false");
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add("test-model");
        startInfo.Environment["OPENAI_API_KEY"] = "test-key";
        startInfo.Environment["Logging__LogLevel__Microsoft.Extensions.Hosting.Internal.Host"] = "Debug";
        startInfo.Environment["Logging__LogLevel__Microsoft.AspNetCore.Server.Kestrel"] = "Debug";
        // Env config uses the double-underscore section separator.
        startInfo.Environment["Maieutics__Providers__OpenAI__Endpoint"] = endpoint.ToString();
        startInfo.Environment["Maieutics__Providers__OpenAI__ApiFlavor"] =
            nameof(OpenAiApiFlavor.ChatCompletions);
        startInfo.Environment.Remove("Maieutics__ProcessSandbox__Mode");
        startInfo.Environment.Remove("Maieutics__ProcessSandbox__ReadMode");
        startInfo.Environment.Remove("Maieutics__Model__Provider");
        startInfo.Environment.Remove("MAIEUTICS_CONFIG");
        startInfo.Environment.Remove("MAIEUTICS_PROVIDER");
        startInfo.Environment.Remove("MAIEUTICS_WORKSPACE");
        startInfo.Environment.Remove("MAIEUTICS_OPENAI_API");

        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("The Maieutics process could not be started.");
        Console.WriteLine($"[smoke] host pid {process.Id} discovery {discoveryPath}");
        var stderrTail = TailStream(process, redirectError: true);
        // Stdout must be drained even though the protocol lives on the discovery file:
        // an undrained pipe fills on Windows and blocks the child mid-write.
        var stdoutTail = TailStream(process, redirectError: false);

        return new SmokeHostProcess(
            process,
            discoveryPath,
            configurationFile,
            ownedDataRoot,
            () => $"{stdoutTail()}\n{stderrTail()}".Trim());
    }

    private static string GetManagedHostAssemblyPath()
    {
        // The managed fallback (runs without MAIEUTICS_TEST_HOST_EXECUTABLE) launches the
        // app dll through `dotnet`. The configuration folder matches the test assembly's own
        // (Debug/Release), and the assembly name is the csproj's lowercase `maieutics`.
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        return Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..",
            "Maieutics", "bin", configuration, "net10.0", "maieutics.dll");
    }

    private static Func<string> TailStream(Process process, bool redirectError)
    {
        var chunks = new List<string>();
        var gate = new Lock();
        if (redirectError)
        {
            process.ErrorDataReceived += static (_, _) => { };
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is null) return;
                lock (gate)
                {
                    chunks.Add(eventArgs.Data);
                    while (chunks.Count > 40) chunks.RemoveAt(0);
                }
            };
            process.BeginErrorReadLine();
        }
        else
        {
            process.OutputDataReceived += static (_, _) => { };
            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is null) return;
                lock (gate)
                {
                    chunks.Add(eventArgs.Data);
                    while (chunks.Count > 40) chunks.RemoveAt(0);
                }
            };
            process.BeginOutputReadLine();
        }

        return () =>
        {
            lock (gate) return string.Join("\n", chunks);
        };
    }

    private sealed class SmokeHostProcess(
        Process process,
        string discoveryPath,
        string configurationFile,
        string? ownedDataRoot,
        Func<string> outputTail) : IAsyncDisposable
    {
        // Teardown must run at most once: the explicit finally dispose would
        // otherwise double-kill.
        private int _disposeState;

        private string DiscoveryPath { get; } = discoveryPath;

        /// <summary>Waits for the discovery file's appearance within the remaining test
        /// budget. Each discovery notification rechecks child failure and retries the
        /// open/parse operation; no timer polls the file or external lock state.</summary>
        public async Task<JsonElement> WaitForDiscoveryAsync(CancellationToken cancellationToken)
        {
            using var diagnostics = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var capture = CaptureStartupHangAsync(process.Id, diagnostics.Token);
            try
            {
                return await FrontendDiscoveryFile.ReadAsync(
                    DiscoveryPath,
                    TimeSpan.FromSeconds(60),
                    cancellationToken,
                    fault: () => process.HasExited
                        ? $"The Maieutics process exited with code {process.ExitCode} before publishing discovery."
                          + (outputTail() is { Length: > 0 } tail ? $"\noutput:\n{tail}" : string.Empty)
                        : null).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException(
                    $"Host {process.Id} discovery failed; file exists: {File.Exists(DiscoveryPath)}.\n{outputTail()}",
                    exception);
            }
            finally
            {
                await diagnostics.CancelAsync().ConfigureAwait(false);
                await capture.ConfigureAwait(false);
            }
        }

        private static async Task CaptureStartupHangAsync(int processId, CancellationToken cancellationToken)
        {
            if (Environment.GetEnvironmentVariable("MAIEUTICS_HANG_DUMP") is not "1" ||
                Environment.GetEnvironmentVariable("MAIEUTICS_LOG_DIR") is not { Length: > 0 } directory)
                return;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(25), cancellationToken).ConfigureAwait(false);
                budget.CancelAfter(TimeSpan.FromSeconds(25));
                var dump = Path.Combine(directory, $"startup-{processId}.dmp");
                var tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".dotnet", "tools", OperatingSystem.IsWindows() ? "dotnet-dump.exe" : "dotnet-dump");
                var collect = new ProcessStartInfo(tool);
                foreach (var argument in new[] { "collect", "-p", processId.ToString(), "-o", dump })
                    collect.ArgumentList.Add(argument);
                await TestChildProcess.RunCapturedAsync(collect, budget.Token).ConfigureAwait(false);
                if (!File.Exists(dump))
                    throw new IOException("Startup dump collector produced no dump file.");
                var report = new ProcessStartInfo(tool);
                foreach (var argument in new[] { "analyze", dump, "-c", "clrstack -all", "-c", "dumpasync -stacks", "-c", "exit" })
                    report.ArgumentList.Add(argument);
                var stacks = await TestChildProcess.RunCapturedAsync(report, budget.Token).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(directory, $"startup-{processId}.stacks.txt"),
                    stacks, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                TestContext.Current.SendDiagnosticMessage("Startup diagnostics stopped: the 25-second budget elapsed.");
            }
            catch (Exception exception)
            {
                TestContext.Current.SendDiagnosticMessage($"Startup diagnostics failed: {exception.GetType().Name}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or Win32Exception)
            {
                // The process instance lost its association (already reaped by the OS)
                // or the OS refused the kill because the child just exited.
            }

            // Bounded: a kill that has not reaped within this budget must not consume
            // the test's remaining xUnit timeout — a canceled teardown was exactly the
            // smoke-test flake signature.
            using var reaped = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(reaped.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or InvalidOperationException)
            {
            }

            process.Dispose();
            foreach (var path in new[] { DiscoveryPath, configurationFile })
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup; a Windows lock can outlive the kill briefly.
                }
            if (ownedDataRoot is not null)
                try
                {
                    await TempArea.DeleteAsync(ownedDataRoot, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
        }
    }
}
