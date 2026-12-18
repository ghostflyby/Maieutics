using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace Maieutics.Frontend;

internal sealed partial class FrontendHost
{
    private const string UploadHeader = "X-Maieutics-Upload";
    private readonly Lock _uploadGate = new();
    private readonly Dictionary<string, Upload> _uploads = new(StringComparer.Ordinal);

    private sealed record Upload(string Session, Guid View, Guid? Attempt, long Issued)
    {
        internal CancellationTokenSource? Transfer { get; set; }
    }

    private async Task IssueUpload(HttpContext context, string sessionId, Guid viewId, Guid? attempt)
    {
        try
        {
            var session = _service.ResolveSessionId(sessionId).Value.ToString("N");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            lock (_uploadGate)
            {
                context.RequestAborted.ThrowIfCancellationRequested();
                var now = Environment.TickCount64;
                foreach (var entry in _uploads.Where(pair =>
                             pair.Value.Transfer is null && now - pair.Value.Issued >= 30_000).ToArray())
                    _uploads.Remove(entry.Key);
                if (_uploads.Count >= 128 || _lifetime.IsCancellationRequested)
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    return;
                }
                _uploads.Add(token, new Upload(session, viewId, attempt, now));
            }
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                await context.Response.WriteAsync(token, context.RequestAborted).ConfigureAwait(false);
                context.RequestAborted.ThrowIfCancellationRequested();
            }
            catch
            {
                lock (_uploadGate)
                {
                    if (_uploads.TryGetValue(token, out var upload) && upload.Transfer is null)
                        _uploads.Remove(token);
                }
                throw;
            }
        }
        catch (FrontendFailureException error)
        {
            await WriteErrorAsync(context, error.Code, error.Message).ConfigureAwait(false);
        }
    }

    private async Task RevokeUploads(HttpContext context, string sessionId, Guid viewId, Guid? attempt)
    {
        if (!Guid.TryParse(sessionId, out var id))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        List<Task> cancellations = [];
        lock (_uploadGate)
        {
            foreach (var pair in _uploads.Where(pair =>
                         pair.Value.View == viewId && pair.Value.Session == id.ToString("N") &&
                         (attempt is null || pair.Value.Attempt == attempt)).ToArray())
            {
                if (pair.Value.Transfer is { } transfer) cancellations.Add(transfer.CancelAsync());
                else _uploads.Remove(pair.Key);
            }
        }
        await Task.WhenAll(cancellations).ConfigureAwait(false);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task ReceiveUploadAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var origin = request.Headers.Origin.ToString();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.GetLeftPart(UriPartial.Authority) != origin || uri.UserInfo.Length != 0 ||
            !(uri.Scheme == "vscode-webview" && uri.Host.Length > 0 ||
              uri.Scheme == "https" && uri.Host.EndsWith(".vscode-cdn.net", StringComparison.OrdinalIgnoreCase)))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        response.Headers.AccessControlAllowOrigin = origin;
        response.Headers.Vary = "Origin";
        response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsOptions(request.Method))
        {
            response.Headers.AccessControlAllowMethods = "POST";
            response.Headers.AccessControlAllowHeaders = "Content-Type, " + UploadHeader;
            if (request.Headers["Access-Control-Request-Private-Network"] == "true")
                response.Headers["Access-Control-Allow-Private-Network"] = "true";
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }
        var token = request.Headers[UploadHeader].ToString();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, _lifetime.Token);
        cancellation.CancelAfter(TimeSpan.FromMinutes(2));
        Upload upload;
        lock (_uploadGate)
        {
            if (token.Length != 64 || !_uploads.TryGetValue(token, out var match) ||
                match.Transfer is not null || Environment.TickCount64 - match.Issued >= 30_000)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (_uploads.Values.Count(item => item.Transfer is not null) >= 8)
            {
                response.StatusCode = StatusCodes.Status429TooManyRequests;
                return;
            }
            upload = match;
            upload.Transfer = cancellation;
        }
        try
        {
            if (!string.Equals(request.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }
            await IngestAsync(context, upload.Session, Math.Min(_service.MaxIngestBytes, 24 * 1024 * 1024),
                cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            context.Abort();
        }
        finally
        {
            lock (_uploadGate) _uploads.Remove(token);
        }
    }
}
