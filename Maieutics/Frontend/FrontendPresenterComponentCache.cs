using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Configuration;
using Maieutics.DenoExecution;
using Maieutics.Plugins;

namespace Maieutics.Frontend;

/// <summary>A compiled, content-addressed sandboxed presenter component bundle.</summary>
internal sealed record FrontendCompiledPresenterComponent(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("css")] string Css,
    [property: JsonPropertyName("scopeId")] string ScopeId,
    [property: JsonPropertyName("sourceHash")] string SourceHash);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FrontendCompiledPresenterComponent))]
internal sealed partial class FrontendPresentationJsonContext : JsonSerializerContext;

/// <summary>Compiles and caches presenter Vue SFC bundles through the output renderer compiler.</summary>
internal sealed class FrontendPresenterComponentCache
{
    private const int MaximumCachedComponents = 64;
    private static readonly Lock Gate = new();
    private readonly FrontendOutputRenderer _renderer;
    private readonly IMaieuticsRuntimeConfiguration? _configuration;
    private readonly string _cacheRoot;

    public FrontendPresenterComponentCache(
        FrontendOutputRenderer renderer,
        ApplicationPaths? paths = null,
        IMaieuticsRuntimeConfiguration? configuration = null,
        DenoModuleCache? moduleCache = null)
    {
        _renderer = renderer;
        _configuration = configuration;
        _cacheRoot = moduleCache?.PresenterComponentRoot ??
            Path.Combine(paths?.CacheRoot ?? Path.Combine(Path.GetTempPath(), "maieutics-presentation"),
                "plugin-components");
    }

    internal async Task<FrontendCompiledPresenterComponent?> CompileAsync(
        PluginComponentSource source,
        CancellationToken cancellationToken)
    {
        if (_configuration?.CurrentOptions.Plugins.Rendering is { Enabled: false } or { InteractiveComponents: false })
            return null;
        var sourceHash = source.SourceHash;
        if (sourceHash.Length != 64 || sourceHash.Any(character => !char.IsAsciiHexDigitLower(character)))
            return null;
        var target = Path.Combine(_cacheRoot, sourceHash);
        if (TryRead(target, sourceHash) is { } cached) return cached;
        var documentId = "p" + sourceHash[..24];
        FrontendRenderedMarkdown rendered;
        try
        {
            rendered = await _renderer.RenderAsync(
                new FrontendRenderMarkdown(1, documentId, source.Source,
                    Vue: new FrontendVueRequest(1, "sfc"), ExternalStyles: true),
                cancellationToken, FrontendRenderKind.Vue).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FrontendFailureException or IOException or JsonException)
        {
            return null;
        }
        if (rendered.Vue is not { Version: 1, Code.Length: > 0 and <= 400_000 } vue ||
            rendered.Css is null || rendered.Css.Length > 48_000 ||
            vue.ScopeId != $"data-v-{documentId}")
            return null;
        var compiled = new FrontendCompiledPresenterComponent(
            1, vue.Code, rendered.Css, vue.ScopeId, sourceHash);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            compiled, FrontendPresentationJsonContext.Default.FrontendCompiledPresenterComponent);
        lock (Gate)
        {
            if (TryRead(target, sourceHash) is { } raced) return raced;
            Directory.CreateDirectory(_cacheRoot);
            var staging = $"{target}.tmp-{Guid.NewGuid():N}";
            try
            {
                Directory.CreateDirectory(staging);
                File.WriteAllBytes(Path.Combine(staging, "component.json"), bytes);
                if (Directory.Exists(target))
                {
                    try { Directory.Delete(target, recursive: true); }
                    catch (IOException) when (TryRead(target, sourceHash) is not null)
                    {
                        return TryRead(target, sourceHash);
                    }
                }
                Directory.Move(staging, target);
                PruneCache(target);
            }
            catch (IOException) when (TryRead(target, sourceHash) is not null)
            {
                return TryRead(target, sourceHash);
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        return compiled;
    }

    private void PruneCache(string keep)
    {
        try
        {
            var entries = Directory.GetDirectories(_cacheRoot);
            if (entries.Length <= MaximumCachedComponents) return;
            foreach (var entry in entries
                         .Where(path => !string.Equals(path, keep, StringComparison.Ordinal))
                         .OrderBy(static path => Directory.GetLastWriteTimeUtc(path))
                         .Take(entries.Length - MaximumCachedComponents))
            {
                try { Directory.Delete(entry, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static FrontendCompiledPresenterComponent? TryRead(string directory, string expectedHash)
    {
        try
        {
            var path = Path.Combine(directory, "component.json");
            if (!File.Exists(path)) return null;
            var value = JsonSerializer.Deserialize(
                File.ReadAllBytes(path), FrontendPresentationJsonContext.Default.FrontendCompiledPresenterComponent);
            return value is { Version: 1, Code.Length: > 0 and <= 400_000, Css.Length: <= 48_000 } &&
                   value.SourceHash == expectedHash &&
                   value.ScopeId.StartsWith("data-v-p", StringComparison.Ordinal)
                ? value
                : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
