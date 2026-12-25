using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Maieutics.Frontend;

internal sealed partial class FrontendHost
{
    private readonly byte[] _pluginReadKey = RandomNumberGenerator.GetBytes(32);
    private const int MaximumPluginBody = 8 * 1024 * 1024;
    private readonly HttpClient _pluginPages = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        MaxConnectionsPerServer = 16,
        MaxResponseHeadersLength = 32,
        ActivityHeadersPropagator = null
    });

    internal static string? PluginPagePath(FrontendPluginSurfaceEntry surface, byte[] key, long issued)
    {
        if (PluginMount(surface) is not { } mount) return null;
        var signature = SignMount(key, mount, issued);
        return $"/plugin-ui/{Uri.EscapeDataString(surface.Id)}/{issued}-{Convert.ToHexStringLower(signature)}/";
    }

    private static byte[] SignMount(byte[] key, Uri mount, long issued) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"plugin-ui:GET,HEAD\n{issued}\n{mount.AbsoluteUri}"));

    private static Uri? PluginMount(FrontendPluginSurfaceEntry surface)
    {
        if (surface.ApprovalState != "Approved" || string.IsNullOrWhiteSpace(surface.Id) ||
            surface.Id is "." or ".." || surface.Id.IndexOfAny(['/', '\\', '%', '?', '#']) >= 0 ||
            !Uri.TryCreate(surface.PageUrl, UriKind.Absolute, out var mount) ||
            mount.Scheme != Uri.UriSchemeHttp || mount.Host != "127.0.0.1" ||
            mount.UserInfo.Length != 0 || mount.Query.Length != 0 || mount.Fragment.Length != 0 ||
            mount.Segments.Length != 4 || mount.Segments[2] != "plugins/" ||
            mount.Segments[3] != Uri.EscapeDataString(surface.Id) + "/") return null;
        return mount;
    }

    internal static Uri? ResolvePluginRequest(FrontendPluginSurfaceEntry surface, byte[] key, long now, string target)
    {
        if (target.Length > 8192 || PluginMount(surface) is not { } mount) return null;
        var prefix = $"/plugin-ui/{Uri.EscapeDataString(surface.Id)}/";
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var end = target.IndexOf('/', prefix.Length);
        if (end < prefix.Length + 66) return null;
        var grant = target.AsSpan(prefix.Length, end - prefix.Length);
        if (grant[^65] != '-' || !long.TryParse(grant[..^65], out var issued) ||
            issued > now || issued < now - 90) return null;
        var expected = Convert.ToHexStringLower(SignMount(key, mount, issued));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected),
                Encoding.UTF8.GetBytes(grant[^64..].ToString()))) return null;

        return ResolvePluginPath(mount, target[(end + 1)..]);
    }

    private static Uri? ResolvePluginPath(Uri mount, string suffix)
    {
        var path = suffix.Split('?', 2)[0];
        if (path.StartsWith('/') || path.Contains("//", StringComparison.Ordinal) || suffix.Contains('#')) return null;
        foreach (var part in path.Split('/'))
        {
            var decoded = Uri.UnescapeDataString(part);
            if (decoded is "." or ".." || decoded.IndexOfAny(['%', '/', '\\', ':', '?', '#']) >= 0 ||
                decoded.Any(char.IsControl)) return null;
        }

        return Uri.TryCreate(mount, suffix, out var destination) && mount.IsBaseOf(destination) &&
            destination.AbsolutePath.StartsWith(mount.AbsolutePath, StringComparison.Ordinal) ? destination : null;
    }

    private async Task HandlePluginUi(HttpContext context, string pluginId)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "sandbox allow-scripts; default-src 'none'; base-uri 'none'; " +
            "frame-ancestors 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data:; connect-src 'self'; form-action 'none'; worker-src 'none'";
        var target = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        string? workspaceRoot = null;
        try
        {
            workspaceRoot = ResolveQueryWorkspaceRoot(context);
        }
        catch (FrontendFailureException)
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var surface = _pluginSurface?.TryGetPluginSurface(pluginId, workspaceRoot);
        var resource = context.GetEndpoint()?.Metadata.GetMetadata<PluginUiRoute>() is not null;
        Uri? destination = null;
        if (surface is not null && target is { Length: <= 8192 } && !request.Headers.ContainsKey("Service-Worker"))
        {
            if (resource && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
                context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true)
                destination = ResolvePluginRequest(surface, _pluginReadKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), target);
            else if (!resource && context.GetEndpoint()?.Metadata.GetMetadata<FrontendRouteMetadata>() is not null &&
                     PluginMount(surface) is { } mount)
            {
                var prefix = $"/v1/plugins/{Uri.EscapeDataString(pluginId)}/ui/";
                if (target.StartsWith(prefix, StringComparison.Ordinal))
                    destination = ResolvePluginPath(mount, target[prefix.Length..]);
            }
        }
        if (destination is null)
        {
            response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (resource && request.Headers.Origin == "null")
        {
            response.Headers.AccessControlAllowOrigin = "null";
            response.Headers.AccessControlAllowMethods = "GET, HEAD";
        }
        if (request.ContentLength > MaximumPluginBody)
        {
            response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        using var owner = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, context.RequestAborted);
        owner.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var outbound = new HttpRequestMessage(new HttpMethod(request.Method), destination);
            if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            {
                outbound.Content = new StreamContent(new BoundedBodyStream(request.Body, MaximumPluginBody, Oversized()));
                if (request.ContentType is { } type) outbound.Content.Headers.TryAddWithoutValidation("Content-Type", type);
            }
            outbound.Headers.TryAddWithoutValidation("Accept", request.Headers.Accept.ToString());
            using var upstream = await _pluginPages.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, owner.Token)
                .ConfigureAwait(false);
            if ((int)upstream.StatusCode is >= 300 and < 400 ||
                upstream.Content.Headers.ContentLength > MaximumPluginBody)
            {
                response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            response.StatusCode = (int)upstream.StatusCode;
            response.ContentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            if (HttpMethods.IsHead(request.Method) || upstream.StatusCode == HttpStatusCode.NoContent) return;
            await using var body = await upstream.Content.ReadAsStreamAsync(owner.Token).ConfigureAwait(false);
            await using var bounded = new BoundedBodyStream(body, MaximumPluginBody, Oversized());
            await bounded.CopyToAsync(response.Body, owner.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
            or FrontendFailureException or ObjectDisposedException)
        {
            if (response.HasStarted || context.RequestAborted.IsCancellationRequested) context.Abort();
            else response.StatusCode = exception is OperationCanceledException
                ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway;
        }
    }
}
