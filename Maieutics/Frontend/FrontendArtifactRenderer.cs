using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maieutics.Agent;
using Maieutics.Commands;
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
[System.Text.Json.Serialization.JsonSerializable(typeof(FrontendArtifactComponentProps))]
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

internal sealed record FrontendArtifactComponentProps(
    string? MimeType,
    string? FenceLanguage,
    string Source,
    JsonElement? Payload,
    string Theme,
    string? SessionId,
    string? InteractionId,
    string? MessageId);

/// <summary>Kernel-owned bounded artifact renderer with caching, quotas, and sanitization.</summary>
internal sealed partial class FrontendArtifactRenderer(
    PluginHostManager? pluginHosts = null,
    IMaieuticsRuntimeConfiguration? configuration = null,
    ILogger<FrontendArtifactRenderer>? logger = null,
    TimeProvider? clock = null,
    MaieuticsPluginRenderingOptions? renderingOptions = null,
    MaieuticsAgentSessionManager? sessions = null)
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
    private sealed record PresenterRegistry(
        Dictionary<string, ActiveArtifactPresenter> Fences,
        Dictionary<string, ActiveArtifactPresenter> MimeTypes);
    private sealed class SessionState
    {
        internal Queue<DateTimeOffset> Invocations { get; } = new();
        internal int InFlight { get; set; }
        internal DateTimeOffset LastSeen { get; set; }
    }
    private long _sequence;

    internal async ValueTask<FrontendRenderMarkdown> PrepareAsync(
        FrontendRenderMarkdown request,
        CancellationToken cancellationToken)
    {
        if (request.Source is not { Length: > 0 } source || pluginHosts is not { } hosts) return request;
        var options = renderingOptions ?? configuration?.CurrentOptions.Plugins.Rendering ?? new MaieuticsPluginRenderingOptions();
        if (!options.Enabled) return request;
        string? workspaceRoot = null;
        string? attributedSession = null;
        if (request.SessionId is { } sessionText &&
            AgentSessionId.TryParse(sessionText, out var sessionId) &&
            (sessions is null || sessions.IsKnownSession(sessionId)))
        {
            workspaceRoot = hosts.TryResolveSessionWorkspaceRoot(sessionId);
            attributedSession = sessionId.ToString();
        }
        var presenters = ResolvePresenters(
            hosts.SnapshotArtifactPresenters(workspaceRoot), options);
        if (presenters.Fences.Count == 0 && presenters.MimeTypes.Count == 0) return request;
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
            ActiveArtifactPresenter? presenter = null;
            var kind = "fence";
            if (!presenters.Fences.TryGetValue(language, out presenter) &&
                language.Contains('/') &&
                presenters.MimeTypes.TryGetValue(language, out var mimePresenter))
            {
                presenter = mimePresenter;
                kind = "mime";
            }
            if (presenter is null)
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
                : await RenderAsync(hosts, presenter, kind, language, content, request, options,
                    workspaceRoot, attributedSession, cancellationToken).ConfigureAwait(false);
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
            var originalLineCount = end - index + 1;
            output.Append(indent).Append("```maieutics-artifact-").Append(key).Append('\n')
                .Append(indent).Append("```");
            if (originalLineCount > 2) output.Append('\n', originalLineCount - 2);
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

    private PresenterRegistry ResolvePresenters(
        IReadOnlyList<ActiveArtifactPresenter> presenters,
        MaieuticsPluginRenderingOptions options)
    {
        var ordered = presenters.OrderBy(item => item.PluginId, StringComparer.Ordinal)
            .ThenBy(item => item.Presenter.Name, StringComparer.Ordinal).ToArray();
        return new PresenterRegistry(
            ResolveTargets(ordered, options, static item => item.Presenter.Fences, mime: false),
            ResolveTargets(ordered, options, static item => item.Presenter.MimeTypes, mime: true));
    }

    private Dictionary<string, ActiveArtifactPresenter> ResolveTargets(
        ActiveArtifactPresenter[] ordered,
        MaieuticsPluginRenderingOptions options,
        Func<ActiveArtifactPresenter, IReadOnlyList<string>> selector,
        bool mime)
    {
        var result = new Dictionary<string, ActiveArtifactPresenter>(StringComparer.OrdinalIgnoreCase);
        var targets = ordered.SelectMany(selector)
            .Select(static target => target.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var target in targets)
        {
            var builtIn = mime
                ? target is "application/vnd.maieutics.form+json" or
                    "application/vnd.maieutics.vue+json" or
                    "application/vnd.maieutics.template+json"
                : target is "mermaid" or "math" or "katex";
            string? overrideTarget = null;
            foreach (var (fence, configured) in options.FenceOverrides)
                if (string.Equals(fence, target, StringComparison.OrdinalIgnoreCase))
                {
                    overrideTarget = configured;
                    break;
                }
            if (builtIn && overrideTarget is null) continue;
            var candidates = ordered.Where(item =>
                    selector(item).Contains(target, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (candidates.Length == 0) continue;
            ActiveArtifactPresenter? selected = null;
            if (overrideTarget is not null)
            {
                var slash = overrideTarget.IndexOf('/');
                selected = slash > 0
                    ? candidates.FirstOrDefault(item =>
                        item.PluginId == overrideTarget[..slash] &&
                        item.Presenter.Name == overrideTarget[(slash + 1)..])
                    : candidates.FirstOrDefault(item => item.Presenter.Name == overrideTarget);
                if (selected is null)
                    logger?.LogWarning(
                        "ArtifactPresenter override '{Target}' for target '{Fence}' did not match an active presenter.",
                        overrideTarget, target);
                if (selected is null && builtIn) continue;
            }
            selected ??= candidates[0];
            if (candidates.Length > 1)
                logger?.LogWarning(
                    "ArtifactPresenter target '{Fence}' conflict: keeping {PluginId}/{Presenter} over {Count} other claim(s).",
                    target, selected.PluginId, selected.Presenter.Name, candidates.Length - 1);
            result[target] = selected;
        }
        return result;
    }

    private async Task<string?> RenderAsync(
        PluginHostManager hosts,
        ActiveArtifactPresenter presenter,
        string kind,
        string language,
        string source,
        FrontendRenderMarkdown request,
        MaieuticsPluginRenderingOptions options,
        string? workspaceRoot,
        string? attributedSession,
        CancellationToken cancellationToken)
    {
        var theme = request.Theme is "dark" or "light" or "high-contrast" ? request.Theme : "light";
        var epoch = hosts.GenerationEpoch;
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        var cacheKey = $"{kind}|{language}|{presenter.PluginId}|{presenter.Presenter.Name}|{epoch}|{theme}|{sourceHash}";
        lock (_gate)
        {
            if (_cache.TryGetValue(cacheKey, out var cached))
            {
                _cache[cacheKey] = cached with { Sequence = ++_sequence };
                return cached.Html;
            }
        }
        var sessionKey = attributedSession ?? "anonymous";
        if (!TryAcquireQuota(sessionKey)) return null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Math.Max(100, options.SsrTimeoutMs));
            if (presenter.Presenter.Mode == "component")
            {
                if (!options.InteractiveComponents) return null;
                var component = await hosts.GetComponentSourceAsync(
                    presenter.PluginId, presenter.Presenter.Name, workspaceRoot, timeout.Token)
                    .ConfigureAwait(false);
                if (component is null) return null;
                JsonElement? parsedPayload = null;
                if (source.Length > 1 && source.Length <= MaximumInputBytes &&
                    (source[0] == '{' || source[0] == '[') &&
                    TryParseJson(source, out var payloadJson))
                    parsedPayload = payloadJson;
                var props = JsonSerializer.SerializeToElement(
                    new FrontendArtifactComponentProps(
                        kind == "mime" ? language : null,
                        kind == "fence" ? language : null,
                        source, parsedPayload, theme, attributedSession,
                        request.InteractionId, request.MessageId),
                    FrontendArtifactJsonContext.Default.FrontendArtifactComponentProps);
                var componentHtml = BuildComponentArtifactHtml(presenter, source, props);
                if (Encoding.UTF8.GetByteCount(componentHtml) > MaximumOutputBytes) return null;
                Remember(cacheKey, componentHtml);
                return componentHtml;
            }
            var payload = JsonSerializer.SerializeToElement(
                new FrontendArtifactPresenterRequest(
                    kind == "mime" ? language : null,
                    kind == "fence" ? language : null,
                    source, theme, Math.Min(MaximumInputBytes, Math.Max(1, options.MaxPayloadBytes)),
                    attributedSession, request.InteractionId, request.MessageId),
                FrontendArtifactJsonContext.Default.FrontendArtifactPresenterRequest);
            var outcome = await hosts.InvokeArtifactPresenterAsync(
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
            var html = Materialize(response);
            if (html is null || Encoding.UTF8.GetByteCount(html) > MaximumOutputBytes) return null;
            Remember(cacheKey, html);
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

    private void Remember(string cacheKey, string html)
    {
        lock (_gate)
        {
            _cache[cacheKey] = new CacheEntry(html, ++_sequence);
            while (_cache.Count > MaximumCacheEntries)
            {
                var oldest = _cache.MinBy(static pair => pair.Value.Sequence);
                _cache.Remove(oldest.Key);
            }
        }
    }

    private static bool TryParseJson(string source, out JsonElement element)
    {
        try
        {
            using var document = JsonDocument.Parse(source);
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }

    private static string BuildComponentArtifactHtml(
        ActiveArtifactPresenter presenter,
        string source,
        JsonElement props)
    {
        var presenterName = System.Net.WebUtility.HtmlEncode(presenter.Presenter.Name);
        var pluginId = System.Net.WebUtility.HtmlEncode(presenter.PluginId);
        var encodedProps = System.Net.WebUtility.HtmlEncode(props.GetRawText());
        var fallback = System.Net.WebUtility.HtmlEncode(source);
        return "<div class=\"maieutics-artifact\" data-maieutics-artifact=\"true\">" +
            "<div class=\"presentation-component\" data-presenter=\"" + presenterName +
            "\" data-plugin-id=\"" + pluginId + "\" data-props=\"" + encodedProps + "\">" +
            "<pre class=\"maieutics-artifact-fallback\">" + fallback + "</pre></div></div>";
    }

    private bool TryAcquireQuota(string sessionKey)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var stale in _sessions.Where(pair =>
                         pair.Value.InFlight == 0 &&
                         now - pair.Value.LastSeen > TimeSpan.FromMinutes(5)).ToArray())
                _sessions.Remove(stale.Key);
            if (!_sessions.TryGetValue(sessionKey, out var state))
            {
                if (_sessions.Count >= 256)
                {
                    var victim = _sessions.Where(pair => pair.Key != sessionKey && pair.Value.InFlight == 0)
                        .OrderBy(pair => pair.Value.LastSeen).FirstOrDefault();
                    if (victim.Key is null) return false;
                    _sessions.Remove(victim.Key);
                }
                state = new SessionState();
                _sessions[sessionKey] = state;
            }
            state.LastSeen = now;
            while (state.Invocations.Count > 0 && now - state.Invocations.Peek() > TimeSpan.FromMinutes(1))
                state.Invocations.Dequeue();
            if (state.Invocations.Count >= MaximumInvocationsPerMinute ||
                state.InFlight >= MaximumConcurrentPerSession)
                return false;
            state.Invocations.Enqueue(now);
            state.InFlight++;
            return true;
        }
    }

    private void ReleaseQuota(string sessionKey)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionKey, out var state))
            {
                state.InFlight = Math.Max(0, state.InFlight - 1);
                state.LastSeen = _clock.GetUtcNow();
            }
        }
    }

    private static string? Materialize(FrontendArtifactPresenterResponse response)
    {
        if (!string.IsNullOrEmpty(response.Html))
            return Wrap(FrontendHtmlSanitizer.Sanitize(response.Html));
        if (!string.IsNullOrEmpty(response.Svg))
            return Wrap(FrontendHtmlSanitizer.Sanitize(response.Svg));
        if (!string.IsNullOrEmpty(response.Markdown))
            return Wrap(RenderMarkdown(response.Markdown));
        if (response.Blocks is { } blocks &&
            PluginToolProtocol.TryParseBlocks(blocks, out var parsedBlocks) &&
            parsedBlocks is not null)
            return Wrap(RenderBlocks(parsedBlocks));
        if (!string.IsNullOrEmpty(response.PlainTextFallback))
            return Wrap($"<pre>{System.Net.WebUtility.HtmlEncode(response.PlainTextFallback)}</pre>");
        return null;
    }

    private static string Wrap(string inner) =>
        $"<div class=\"maieutics-artifact\" data-maieutics-artifact=\"true\">{inner}</div>";

    private static string RenderMarkdown(string source)
    {
        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var builder = new StringBuilder();
        var paragraph = new StringBuilder();
        void FlushParagraph()
        {
            if (paragraph.Length == 0) return;
            builder.Append("<p>").Append(InlineMarkdown(paragraph.ToString().Trim())).Append("</p>");
            paragraph.Clear();
        }
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }
            if (trimmed.StartsWith('#'))
            {
                FlushParagraph();
                var level = 0;
                while (level < trimmed.Length && level < 6 && trimmed[level] == '#') level++;
                if (level > 0 && level < trimmed.Length && char.IsWhiteSpace(trimmed[level]))
                {
                    var title = trimmed[(level + 1)..].Trim();
                    builder.Append("<h").Append(level).Append('>')
                        .Append(InlineMarkdown(title)).Append("</h").Append(level).Append('>');
                    continue;
                }
            }
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                FlushParagraph();
                builder.Append("<ul><li>").Append(InlineMarkdown(trimmed[2..].Trim())).Append("</li></ul>");
                continue;
            }
            if (paragraph.Length > 0) paragraph.Append(' ');
            paragraph.Append(trimmed);
        }
        FlushParagraph();
        return builder.ToString();
    }

    private static string InlineMarkdown(string text)
    {
        var encoded = System.Net.WebUtility.HtmlEncode(text);
        encoded = Regex.Replace(encoded, @"`([^`]+)`", "<code>$1</code>");
        encoded = Regex.Replace(encoded, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
        encoded = Regex.Replace(encoded, @"\*([^*]+)\*", "<em>$1</em>");
        return encoded;
    }

    private static string RenderBlocks(PluginToolPresentationBlock[] blocks)
    {
        var builder = new StringBuilder();
        foreach (var block in blocks.Take(32))
        {
            switch (block.Kind)
            {
                case "markdown":
                    if (block.Text is { } markdown)
                        builder.Append(RenderMarkdown(markdown));
                    break;
                case "code":
                    if (block.Code is { } code)
                    {
                        builder.Append("<pre><code>")
                            .Append(System.Net.WebUtility.HtmlEncode(code))
                            .Append("</code></pre>");
                    }
                    break;
                case "diff":
                    if (block.Unified is { } unified)
                        builder.Append("<pre>").Append(System.Net.WebUtility.HtmlEncode(unified)).Append("</pre>");
                    break;
                case "keyValue":
                    if (block.Items is { } items)
                    {
                        builder.Append("<dl>");
                        foreach (var item in items.Take(256))
                        {
                            if (item is not { Key: { } key, Value: { } value }) continue;
                            builder.Append("<dt>").Append(System.Net.WebUtility.HtmlEncode(key))
                                .Append("</dt><dd>").Append(System.Net.WebUtility.HtmlEncode(value))
                                .Append("</dd>");
                        }
                        builder.Append("</dl>");
                    }
                    break;
                case "table":
                    if (block.Columns is { } columns && block.Rows is { } rows)
                    {
                        builder.Append("<table><thead><tr>");
                        foreach (var column in columns.Take(64))
                            builder.Append("<th>").Append(System.Net.WebUtility.HtmlEncode(column ?? string.Empty)).Append("</th>");
                        builder.Append("</tr></thead><tbody>");
                        foreach (var row in rows.Take(1000))
                        {
                            builder.Append("<tr>");
                            if (row is not null)
                                foreach (var cell in row.Take(64))
                                    builder.Append("<td>").Append(System.Net.WebUtility.HtmlEncode(cell ?? string.Empty)).Append("</td>");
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
