using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Maieutics.Frontend;

/// <summary>Public inert assets and a one-use, same-origin bootstrap for the local browser host.</summary>
internal sealed class BrowserFrontend(FrontendOptions options, TimeProvider? clock = null)
{
    private readonly Lock _gate = new();
    private byte[]? _grantHash;
    private long _issuedAt;
    private int _attempts;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private string Origin => $"http://127.0.0.1:{options.Port}";

    internal string IssueLaunchLink()
    {
        var grant = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        lock (_gate)
        {
            _grantHash = SHA256.HashData(Encoding.UTF8.GetBytes(grant));
            _issuedAt = _clock.GetTimestamp();
            _attempts = 0;
        }
        return $"{Origin}/ui/#grant={grant}";
    }

    internal void MapEndpoints(WebApplication app)
    {
        app.MapPost("/ui/bootstrap", (Func<HttpContext, Task<IResult>>)RedeemAsync);
        app.MapGet("/ui/{**asset}", Asset);
        // Requests with a browser Origin may use existing API credentials only from this exact
        // host. Non-browser clients without Origin retain the existing bearer contract.
        app.Use(async (context, next) =>
        {
            var api = context.Request.Path.StartsWithSegments("/v1");
            var resource = context.GetEndpoint()?.Metadata.GetMetadata<FrontendHost.PluginUiRoute>() is not null;
            if ((api || resource) && context.Request.Headers.Origin is { Count: > 0 } origin &&
                origin.ToString() != Origin && !(resource && !api && origin.ToString() == "null"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next(context).ConfigureAwait(false);
        });
    }

    private bool IsLocal(HttpContext context) => options.BrowserEnabled &&
        context.Connection.LocalPort == options.Port &&
        context.Request.Host.ToString() == $"127.0.0.1:{options.Port}";

    private async Task<IResult> RedeemAsync(HttpContext context)
    {
        Headers(context);
        if (!IsLocal(context) || context.Request.Headers.Origin.ToString() != Origin)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (context.Request.ContentType is not { } contentType ||
            !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        var bytes = new byte[1025];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await context.Request.Body.ReadAsync(bytes.AsMemory(count), context.RequestAborted).ConfigureAwait(false);
            if (read == 0) break;
            count += read;
        }
        if (count > 1024) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        BrowserGrant? input;
        try
        {
            input = System.Text.Json.JsonSerializer.Deserialize(bytes.AsSpan(0, count), BrowserJsonContext.Default.BrowserGrant);
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.BadRequest();
        }
        var grant = input?.Grant;
        if (input is not null && input.Version != 1) return Results.BadRequest();
        if (grant is null || grant.Length != 64 || grant.Any(c => !char.IsAsciiHexDigit(c)))
            return Results.Unauthorized();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(grant));
        lock (_gate)
        {
            if (_grantHash is not { } expected || ++_attempts > 8 ||
                _clock.GetElapsedTime(_issuedAt) > TimeSpan.FromMinutes(5) ||
                !CryptographicOperations.FixedTimeEquals(expected, hash))
                return Results.Unauthorized();
            _grantHash = null;
        }
        return Results.Json(new BrowserAuthorization(1, Origin, options.Token, Environment.ProcessId),
            BrowserJsonContext.Default.BrowserAuthorization);
    }

    private IResult Asset(HttpContext context, string? asset)
    {
        Headers(context);
        if (!IsLocal(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var name = asset ?? "";
        if (name is "" or "settings" || name.StartsWith("sessions/", StringComparison.Ordinal) ||
            name.StartsWith("snapshots/", StringComparison.Ordinal)) name = "index.html";
        var chunk = name.StartsWith("shared-", StringComparison.Ordinal) &&
            name.EndsWith(".js", StringComparison.Ordinal) && name.Length is > 10 and <= 96 &&
            name[7..^3].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
        var type = name switch
        {
            "index.html" => "text/html; charset=utf-8",
            "app.js" or "components.js" or "component-worker.js" => "text/javascript; charset=utf-8",
            "styles.css" or "conversation.css" or "output.css" => "text/css; charset=utf-8",
            _ when chunk => "text/javascript; charset=utf-8",
            _ => null
        };
        if (type is null) return Results.NotFound();
        if (name == "component-worker.js")
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src blob:; " +
                "connect-src 'none'; worker-src 'none'; object-src 'none'; base-uri 'none'";
        var assembly = typeof(BrowserFrontend).Assembly;
        var stream = assembly.GetManifestResourceStream($"Browser/{name}.gz");
        if (stream is null) return Results.NotFound();
        var headers = context.Response.Headers;
        headers.Vary = "Accept-Encoding";
        if (chunk) headers.CacheControl = "public, max-age=31536000, immutable";
        else if (name != "index.html" && context.Request.Query.TryGetValue("v", out var version))
        {
            using var hash = assembly.GetManifestResourceStream($"Browser/{name}.sha256");
            if (hash is not null)
            {
                using var reader = new StreamReader(hash);
                if (version.Count == 1 && version[0] == reader.ReadToEnd())
                    headers.CacheControl = "public, max-age=31536000, immutable";
            }
        }

        var accepts = context.Request.GetTypedHeaders().AcceptEncoding;
        double? Quality(string encoding) => accepts?.FirstOrDefault(item =>
            string.Equals(item.Value.Value, encoding, StringComparison.OrdinalIgnoreCase)) is { } match
            ? match.Quality ?? 1 : null;
        var wildcard = Quality("*");
        var gzip = Quality("gzip") ?? wildcard ?? 0;
        var identity = Quality("identity") ?? (wildcard == 0 ? 0 : 1);
        if (gzip > 0 && gzip >= identity)
        {
            headers.ContentEncoding = "gzip";
            return Results.Stream(stream, type);
        }
        if (identity > 0) return Results.Stream(new GZipStream(stream, CompressionMode.Decompress), type);
        stream.Dispose();
        headers.CacheControl = "no-store";
        return Results.StatusCode(StatusCodes.Status406NotAcceptable);
    }

    private void Headers(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
            $"connect-src 'self' ws://127.0.0.1:{options.Port}; img-src 'self' blob: data:; " +
            "worker-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; object-src 'none'";
    }
}

internal sealed record BrowserGrant(int Version, string Grant);
internal sealed record BrowserAuthorization(int Version, string Url, string Token, int Pid);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BrowserGrant))]
[JsonSerializable(typeof(BrowserAuthorization))]
internal sealed partial class BrowserJsonContext : JsonSerializerContext;
