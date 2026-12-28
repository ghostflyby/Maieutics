using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging;

namespace Maieutics.Frontend;

/// <summary>Source-generated payloads for kernel-side artifact presenter invocations.</summary>
[System.Text.Json.Serialization.JsonSourceGenerationOptions(
    PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
[System.Text.Json.Serialization.JsonSerializable(typeof(FrontendArtifactPresenterRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(FrontendArtifactPresenterResponse))]
internal sealed partial class FrontendArtifactJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

internal sealed record FrontendArtifactPresenterRequest(
    string? MimeType,
    string? FenceLanguage,
    string Source,
    string Theme,
    int MaxBytes,
    string? SessionId = null,
    string? InteractionId = null,
    string? MessageId = null);

internal sealed record FrontendArtifactPresenterResponse(
    string? Html = null,
    string? Svg = null,
    string? Markdown = null,
    JsonElement? Blocks = null,
    string? PlainTextFallback = null);

/// <summary>Kernel-owned bounded artifact renderer with caching, quotas, and sanitization.</summary>
internal sealed partial class FrontendArtifactRenderer(
    PluginHostManager? pluginHosts = null,
    IMaieuticsRuntimeConfiguration? configuration = null,
    ILogger<FrontendArtifactRenderer>? logger = null,
    TimeProvider? clock = null,
    MaieuticsPluginRenderingOptions? renderingOptions = null)
{
    private const int MaximumInputBytes = 65_536;
    private const int MaximumOutputBytes = 262_144;
    private const int MaximumCacheEntries = 256;
    private const int MaximumInvocationsPerMinute = 120;
    private const int MaximumConcurrentPerSession = 4;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    [GeneratedRegex(@"^(?<indent> {0,3})(?<fence>`{3,}|~{3,})[ \t]*(?<info>[^\r\n]*)", RegexOptions.CultureInvariant)]
    private static partial Regex FenceOpening();

    private sealed record CacheEntry(string Html, long Sequence);
    private sealed record SessionState(Queue<DateTimeOffset> Invocations, int InFlight = 0);
    private long _sequence;

    internal async ValueTask<FrontendRenderMarkdown> PrepareAsync(
        FrontendRenderMarkdown request,
        CancellationToken cancellationToken)
    {
        if (request.Source is not { Length: > 0 } source || pluginHosts is null) return request;
        var options = renderingOptions ?? configuration?.CurrentOptions.Plugins.Rendering ?? new MaieuticsPluginRenderingOptions();
        if (!options.Enabled) return request;
        string? workspaceRoot = null;
        if (request.SessionId is { } sessionText &&
            AgentSessionId.TryParse(sessionText, out var sessionId))
            workspaceRoot = pluginHosts.TryResolveSessionWorkspaceRoot(sessionId);
        var presenters = ResolvePresenters(pluginHosts.SnapshotArtifactPresenters(workspaceRoot));
        if (presenters.Count == 0) return request;
        var replacements = new List<(string Key, string Html)>();
        var output = new StringBuilder(source.Length);
        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var index = 0;
        var placeholder = 0;
        while (index < lines.Length)
        {
            var opening = FenceOpening().Match(lines[index]);
            if (!opening.Success)
            {
                output.Append(lines[index]);
                if (index < lines.Length - 1) output.Append('\n');
                index++;
                continue;
            }
            var fence = opening.Groups["fence"].Value;
            var info = opening.Groups["info"].Value.Trim();
            var language = info.Split([' ', '\t', '{', '['], 2)[0].ToLowerInvariant();
            var end = index + 1;
            var closingPattern = new Regex($"^ {{0,3}}{Regex.Escape(fence[..1])}{{{fence.Length},}}[ \\t]*$", RegexOptions.CultureInvariant);
            while (end < lines.Length && !closingPattern.IsMatch(lines[end])) end++;
            if (end >= lines.Length)
            {
                for (var line = index; line < lines.Length; line++)
                {
                    output.Append(lines[line]);
                    if (line < lines.Length - 1) output.Append('\n');
                }
                break;
            }
            if (!presenters.TryGetValue(language, out var presenter))
            {
                for (var line = index; line <= end; line++)
                {
                    output.Append(lines[line]);
                    if (line < lines.Length - 1) output.Append('\n');
                }
                index = end + 1;
                continue;
            }
            var content = string.Join('\n', lines[(index + 1)..end]);
            var maxBytes = Math.Min(MaximumInputBytes, Math.Max(1, options.MaxPayloadBytes));
            var html = Encoding.UTF8.GetByteCount(content) > maxBytes
                ? null
                : await RenderAsync(presenter, "fence", language, content, request, options,
                    workspaceRoot, cancellationToken).ConfigureAwait(false);
            if (html is null)
            {
                for (var line = index; line <= end; line++)
                {
                    output.Append(lines[line]);
                    if (line < lines.Length - 1) output.Append('\n');
                }
                index = end + 1;
                continue;
            }
            var key = $"a{placeholder++}";
            replacements.Add((key, html));
            var indent = opening.Groups["indent"].Value;
            output.Append(indent).Append("```maieutics-artifact-").Append(key).Append('\n')
                .Append(indent).Append("```");
            if (end < lines.Length - 1) output.Append('\n');
            index = end + 1;
        }
        if (replacements.Count == 0) return request;
        return request with
        {
            Source = output.ToString(),
            Artifacts = [.. replacements.Select(item => new FrontendArtifactPlaceholder(item.Key, item.Html))]
        };
    }

    private Dictionary<string, ActiveArtifactPresenter> ResolvePresenters(
        IReadOnlyList<ActiveArtifactPresenter> presenters)
    {
        var result = new Dictionary<string, ActiveArtifactPresenter>(StringComparer.OrdinalIgnoreCase);
        foreach (var presenter in presenters.OrderBy(item => item.PluginId, StringComparer.Ordinal)
                     .ThenBy(item => item.Presenter.Name, StringComparer.Ordinal))
        {
            foreach (var fence in presenter.Presenter.Fences)
            {
                if (fence is "mermaid" or "math" or "katex")
                {
                    logger?.LogWarning(
                        "ArtifactPresenter {PluginId}/{Presenter} cannot override built-in fence '{Fence}'.",
                        presenter.PluginId, presenter.Presenter.Name, fence);
                    continue;
                }
                if (result.TryGetValue(fence, out var existing))
                {
                    logger?.LogWarning(
                        "ArtifactPresenter fence '{Fence}' conflict: keeping {PluginId}/{Presenter} over {OtherPluginId}/{OtherPresenter}.",
                        fence, existing.PluginId, existing.Presenter.Name,
                        presenter.PluginId, presenter.Presenter.Name);
                    continue;
                }
                result[fence] = presenter;
            }
        }
        return result;
    }

    private async Task<string?> RenderAsync(
        ActiveArtifactPresenter presenter,
        string kind,
        string language,
        string source,
        FrontendRenderMarkdown request,
        MaieuticsPluginRenderingOptions options,
        string? workspaceRoot,
        CancellationToken cancellationToken)
    {
        var theme = request.Theme ?? "light";
        var epoch = pluginHosts!.GenerationEpoch;
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        var cacheKey = $"{presenter.PluginId}|{presenter.Presenter.Name}|{epoch}|{theme}|{sourceHash}";
        lock (_gate)
        {
            if (_cache.TryGetValue(cacheKey, out var cached))
            {
                _cache[cacheKey] = cached with { Sequence = ++_sequence };
                return cached.Html;
            }
        }
        var sessionKey = request.SessionId ?? "anonymous";
        if (!TryAcquireQuota(sessionKey)) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Math.Max(100, options.SsrTimeoutMs));
            var payload = JsonSerializer.SerializeToElement(
                new FrontendArtifactPresenterRequest(
                    kind == "mime" ? language : null,
                    kind == "fence" ? language : null,
                    source, theme, Math.Min(MaximumInputBytes, Math.Max(1, options.MaxPayloadBytes)),
                    request.SessionId, request.InteractionId, request.MessageId),
                FrontendArtifactJsonContext.Default.FrontendArtifactPresenterRequest);
            var outcome = await pluginHosts.InvokeArtifactPresenterAsync(
                presenter, payload, workspaceRoot, timeout.Token).ConfigureAwait(false);
            if (outcome.IsError || outcome.Value is not { ValueKind: JsonValueKind.Object } value) return null;
            FrontendArtifactPresenterResponse? response;
            try
            {
                response = JsonSerializer.Deserialize(
                    value.GetRawText(), FrontendArtifactJsonContext.Default.FrontendArtifactPresenterResponse);
            }
            catch (JsonException)
            {
                return null;
            }
            if (response is null) return null;
            var html = Materialize(response, options.MaxPayloadBytes);
            if (html is null || Encoding.UTF8.GetByteCount(html) > MaximumOutputBytes) return null;
            lock (_gate)
            {
                _cache[cacheKey] = new CacheEntry(html, ++_sequence);
                while (_cache.Count > MaximumCacheEntries)
                {
                    var oldest = _cache.MinBy(static pair => pair.Value.Sequence);
                    _cache.Remove(oldest.Key);
                }
            }
            return html;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger?.LogDebug("Artifact presenter {PluginId}/{Presenter} degraded to the code block.",
                presenter.PluginId, presenter.Presenter.Name);
            return null;
        }
        finally
        {
            ReleaseQuota(sessionKey);
        }
    }

    private bool TryAcquireQuota(string sessionKey)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (!_sessions.TryGetValue(sessionKey, out var state))
            {
                if (_sessions.Count >= 256) return false;
                state = new SessionState(new Queue<DateTimeOffset>());
                _sessions[sessionKey] = state;
            }
            while (state.Invocations.Count > 0 && now - state.Invocations.Peek() > TimeSpan.FromMinutes(1))
                state.Invocations.Dequeue();
            if (state.Invocations.Count >= MaximumInvocationsPerMinute ||
                state.InFlight >= MaximumConcurrentPerSession)
                return false;
            state.Invocations.Enqueue(now);
            _sessions[sessionKey] = state with { InFlight = state.InFlight + 1 };
            return true;
        }
    }

    private void ReleaseQuota(string sessionKey)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionKey, out var state))
                _sessions[sessionKey] = state with { InFlight = Math.Max(0, state.InFlight - 1) };
        }
    }

    private static string? Materialize(FrontendArtifactPresenterResponse response, int maxPayloadBytes)
    {
        if (!string.IsNullOrEmpty(response.Html))
            return Wrap(FrontendHtmlSanitizer.Sanitize(response.Html));
        if (!string.IsNullOrEmpty(response.Svg))
            return Wrap(FrontendHtmlSanitizer.Sanitize(response.Svg));
        if (!string.IsNullOrEmpty(response.Markdown))
        {
            var escaped = System.Net.WebUtility.HtmlEncode(response.Markdown);
            return Wrap($"<pre>{escaped}</pre>");
        }
        if (response.Blocks is { ValueKind: JsonValueKind.Array } blocks)
            return Wrap(RenderBlocks(blocks));
        if (!string.IsNullOrEmpty(response.PlainTextFallback))
            return Wrap($"<pre>{System.Net.WebUtility.HtmlEncode(response.PlainTextFallback)}</pre>");
        return null;
    }

    private static string Wrap(string inner) =>
        $"<div class=\"maieutics-artifact\" data-maieutics-artifact=\"true\">{inner}</div>";

    private static string RenderBlocks(JsonElement blocks)
    {
        var builder = new StringBuilder();
        foreach (var block in blocks.EnumerateArray().Take(32))
        {
            if (block.ValueKind != JsonValueKind.Object ||
                !block.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String)
                continue;
            switch (kind.GetString())
            {
                case "markdown":
                    if (block.TryGetProperty("text", out var markdown) && markdown.ValueKind == JsonValueKind.String)
                        builder.Append("<pre>").Append(System.Net.WebUtility.HtmlEncode(markdown.GetString())).Append("</pre>");
                    break;
                case "code":
                    if (block.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                    {
                        builder.Append("<pre><code>")
                            .Append(System.Net.WebUtility.HtmlEncode(code.GetString()))
                            .Append("</code></pre>");
                    }
                    break;
                case "diff":
                    if (block.TryGetProperty("unified", out var unified) && unified.ValueKind == JsonValueKind.String)
                        builder.Append("<pre>").Append(System.Net.WebUtility.HtmlEncode(unified.GetString())).Append("</pre>");
                    break;
                case "keyValue":
                    if (block.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                    {
                        builder.Append("<dl>");
                        foreach (var item in items.EnumerateArray().Take(256))
                        {
                            if (item.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String &&
                                item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
                            {
                                builder.Append("<dt>").Append(System.Net.WebUtility.HtmlEncode(key.GetString()))
                                    .Append("</dt><dd>").Append(System.Net.WebUtility.HtmlEncode(value.GetString()))
                                    .Append("</dd>");
                            }
                        }
                        builder.Append("</dl>");
                    }
                    break;
                case "table":
                    if (block.TryGetProperty("columns", out var columns) && columns.ValueKind == JsonValueKind.Array &&
                        block.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
                    {
                        builder.Append("<table><thead><tr>");
                        foreach (var column in columns.EnumerateArray().Take(64))
                            builder.Append("<th>").Append(System.Net.WebUtility.HtmlEncode(column.GetString())).Append("</th>");
                        builder.Append("</tr></thead><tbody>");
                        foreach (var row in rows.EnumerateArray().Take(1000))
                        {
                            builder.Append("<tr>");
                            foreach (var cell in row.EnumerateArray().Take(64))
                                builder.Append("<td>").Append(System.Net.WebUtility.HtmlEncode(cell.GetString())).Append("</td>");
                            builder.Append("</tr>");
                        }
                        builder.Append("</tbody></table>");
                    }
                    break;
            }
        }
        return builder.ToString();
    }
}
