using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Unicode;
using Maieutics.Agent;

namespace Maieutics.Web;

/// <summary>
///     The bounded fetch pipeline behind the model-facing <c>web_fetch</c> tool. Each hop is
///     authorized, resolved, and judged before its address is pinned for the transport, so a
///     redirect or a DNS answer change cannot turn an allowed host into a private destination.
///     The pipeline follows a bounded number of redirects, enforces one deadline, reads a
///     bounded body, and hands HTML to the Markdown extractor.
/// </summary>
internal sealed class WebFetchClient : IDisposable
{
    private readonly WebFetchOptions _options;
    private readonly IWebAddressResolver _resolver;
    private readonly IWebFetchTransport _transport;

    internal WebFetchClient(
        WebFetchOptions? options = null,
        IWebAddressResolver? resolver = null,
        IWebFetchTransport? transport = null)
    {
        _options = options ?? WebFetchOptions.Default;
        _options.Validate();
        _resolver = resolver ?? new SystemWebAddressResolver();
        _transport = transport ?? new HttpWebFetchTransport(_options);
    }

    public void Dispose()
    {
        (_transport as IDisposable)?.Dispose();
    }

    internal async Task<WebFetchResult> FetchAsync(
        Uri uri,
        Func<Uri, CancellationToken, ValueTask>? authorize,
        int? maximumCharacters,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var characterBudget = maximumCharacters ?? _options.DefaultMaximumCharacters;
        if (characterBudget is < 1 || characterBudget > _options.MaximumCharacters)
            throw new AgentToolException(
                "web_fetch_invalid_arguments",
                $"maximumCharacters must be between 1 and {_options.MaximumCharacters}.");

        using var deadline = _options.Timeout > TimeSpan.Zero
            ? new CancellationTokenSource(_options.Timeout, _options.TimeProvider)
            : null;
        using var linked = deadline is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await FetchCoreAsync(uri, authorize, characterBudget, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            deadline?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            throw new AgentToolException(
                "web_fetch_timeout",
                $"The web fetch exceeded its {_options.Timeout.TotalSeconds:0} second deadline.");
        }
    }

    private async Task<WebFetchResult> FetchCoreAsync(
        Uri initial,
        Func<Uri, CancellationToken, ValueTask>? authorize,
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        var current = initial;
        var redirects = 0;
        while (true)
        {
            ValidateTarget(current);
            if (authorize is not null)
                await authorize(current, cancellationToken).ConfigureAwait(false);

            var addresses = await ResolveAsync(current, cancellationToken).ConfigureAwait(false);
            var response = await SendAsync(current, addresses, cancellationToken).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode))
            {
                if (redirects >= _options.MaximumRedirects)
                    throw new AgentToolException(
                        "web_fetch_too_many_redirects",
                        $"The web fetch exceeded its {_options.MaximumRedirects} redirect limit.");
                if (string.IsNullOrWhiteSpace(response.Location))
                    throw new AgentToolException(
                        "web_fetch_redirect_invalid",
                        "The remote server returned a redirect without a Location header.");
                if (!Uri.TryCreate(current, response.Location.Trim(), out var next))
                    throw new AgentToolException(
                        "web_fetch_redirect_invalid",
                        "The remote server returned an invalid redirect location.");
                current = next;
                redirects++;
                continue;
            }

            if (response.StatusCode is < 200 or > 299)
                throw new AgentToolException(
                    "web_fetch_http_error",
                    $"The remote server returned HTTP {response.StatusCode} for '{current.AbsoluteUri}'.");

            return Extract(current, response, redirects, maximumCharacters);
        }
    }

    private void ValidateTarget(Uri uri)
    {
        if (!uri.IsAbsoluteUri ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new AgentToolException(
                "web_fetch_scheme_forbidden",
                "web_fetch accepts absolute http and https URLs without embedded credentials.");
        if (WebAddressPolicy.IsLocalHost(uri.DnsSafeHost))
            throw new AgentToolException(
                "web_fetch_forbidden_address",
                $"web_fetch does not allow the local host '{uri.DnsSafeHost}'.");
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveAsync(Uri uri, CancellationToken cancellationToken)
    {
        IReadOnlyList<IPAddress> addresses;
        try
        {
            addresses = await _resolver.ResolveAsync(uri.DnsSafeHost, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            throw new AgentToolException(
                "web_fetch_dns_failed",
                $"The host '{uri.DnsSafeHost}' could not be resolved.");
        }

        if (addresses.Count == 0)
            throw new AgentToolException(
                "web_fetch_dns_failed",
                $"The host '{uri.DnsSafeHost}' returned no addresses.");
        if (addresses.Any(static address => !WebAddressPolicy.IsPublic(address)))
            throw new AgentToolException(
                "web_fetch_forbidden_address",
                $"The host '{uri.DnsSafeHost}' resolves to an address that is not publicly routable.");
        return addresses;
    }

    private async Task<WebFetchTransportResponse> SendAsync(
        Uri uri,
        IReadOnlyList<IPAddress> addresses,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _transport.SendAsync(
                new WebFetchTransportRequest(uri, addresses, _options.MaximumResponseBytes, _options.UserAgent),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException)
        {
            throw new AgentToolException(
                "web_fetch_transport_failed",
                $"The request to '{uri.DnsSafeHost}' failed before a response was received.");
        }
    }

    private WebFetchResult Extract(
        Uri finalUri,
        WebFetchTransportResponse response,
        int redirects,
        int maximumCharacters)
    {
        var body = response.Body;
        var bodyTruncated = response.BodyTruncated;
        if (body.Length > _options.MaximumResponseBytes)
        {
            body = body[.._options.MaximumResponseBytes];
            bodyTruncated = true;
        }

        var (mediaType, charset) = ParseContentType(response.ContentType);
        var fileName = ParseFileName(response.ContentDisposition);
        if (mediaType is "text/html" or "application/xhtml+xml" ||
            (mediaType is "application/octet-stream" or "" && LooksLikeHtml(body)))
        {
            var html = Decode(body, charset);
            var document = HtmlMarkdown.Convert(html, finalUri, maximumCharacters);
            return new WebFetchResult(
                finalUri.AbsoluteUri,
                response.StatusCode,
                mediaType.Length == 0 ? "text/html" : mediaType,
                "markdown",
                document.Title,
                document.Content,
                bodyTruncated || document.Truncated,
                body.Length,
                redirects,
                fileName,
                bodyTruncated,
                document.Truncated);
        }

        if (IsText(mediaType) || (mediaType is "application/octet-stream" or "" && !LooksBinary(body)))
        {
            var text = Decode(body, charset);
            var truncatedText = text.Length > maximumCharacters;
            if (truncatedText) text = Truncate(text, maximumCharacters) + "\n\n[truncated]";
            return new WebFetchResult(
                finalUri.AbsoluteUri,
                response.StatusCode,
                mediaType.Length == 0 ? "text/plain" : mediaType,
                "text",
                null,
                text,
                bodyTruncated || truncatedText,
                body.Length,
                redirects,
                fileName,
                bodyTruncated,
                truncatedText);
        }

        var summary = $"Binary response ({mediaType}, {body.Length} bytes) was not decoded.";
        if (fileName is not null) summary += $" File name: {fileName}.";
        return new WebFetchResult(
            finalUri.AbsoluteUri,
            response.StatusCode,
            mediaType,
            "binary",
            null,
            summary,
            bodyTruncated,
            body.Length,
            redirects,
            fileName,
            bodyTruncated);
    }

    private static bool IsRedirect(int statusCode) => statusCode is 301 or 302 or 303 or 307 or 308;

    private static (string MediaType, string? Charset) ParseContentType(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return (string.Empty, null);
        var parts = header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var mediaType = parts.Length == 0 ? string.Empty : parts[0].ToLowerInvariant();
        string? charset = null;
        foreach (var part in parts.AsSpan(1))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) continue;
            if (!part[..equals].Trim().Equals("charset", StringComparison.OrdinalIgnoreCase)) continue;
            charset = part[(equals + 1)..].Trim().Trim('"', '\'');
        }

        return (mediaType, charset);
    }

    private static bool IsText(string mediaType)
    {
        if (mediaType.StartsWith("text/", StringComparison.Ordinal)) return true;
        return mediaType is "application/json" or "application/ld+json" or "application/xml" or
            "application/rss+xml" or "application/atom+xml" or "application/yaml" or "application/x-yaml" or
            "application/csv" or "application/markdown" or "application/javascript" or
            "application/x-javascript";
    }

    private static string Decode(byte[] body, string? charset)
    {
        return charset?.ToLowerInvariant() switch
        {
            "utf-8" or "utf8" or "us-ascii" or "ascii" => Encoding.UTF8.GetString(body),
            "iso-8859-1" or "latin1" or "latin-1" => Encoding.Latin1.GetString(body),
            "utf-16" or "utf-16le" => Encoding.Unicode.GetString(body),
            "utf-16be" => Encoding.BigEndianUnicode.GetString(body),
            _ => Encoding.UTF8.GetString(body)
        };
    }

    private static bool LooksLikeHtml(byte[] body)
    {
        if (body.Length == 0) return false;
        var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 512)).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksBinary(byte[] body)
    {
        var limit = Math.Min(body.Length, 4096);
        for (var index = 0; index < limit; index++)
            if (body[index] == 0)
                return true;
        return !Utf8.IsValid(body);
    }

    private static string Truncate(string value, int length)
    {
        if (length <= 0) return string.Empty;
        if (length >= value.Length) return value;
        var end = length;
        if (char.IsHighSurrogate(value[end - 1])) end--;
        return value[..end];
    }

    private static string? ParseFileName(string? contentDisposition)
    {
        if (string.IsNullOrWhiteSpace(contentDisposition)) return null;
        var extended = FindParameter(contentDisposition, "filename*");
        if (extended is not null)
        {
            var separator = extended.IndexOf("''", StringComparison.Ordinal);
            if (separator >= 0)
            {
                if (separator + 2 >= extended.Length) return null;
                extended = TryUnescape(extended[(separator + 2)..]);
                if (extended is null) return null;
            }
        }

        var candidate = extended ?? FindParameter(contentDisposition, "filename");
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var name = candidate.Trim().Trim('"');
        name = name.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        var builder = new StringBuilder(name.Length);
        foreach (var current in name)
            if (!char.IsControl(current) && current is not ('/' or '\\'))
                builder.Append(current);
        var result = builder.ToString().Trim();
        return result.Length == 0 ? null : result[..Math.Min(result.Length, 128)];
    }

    /// <summary>Decodes an RFC 5987 value without letting a malformed percent escape abort the
    /// fetch. A malformed value yields no filename rather than an unhandled
    /// <see cref="UriFormatException" />.</summary>
    private static string? TryUnescape(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '%') continue;
            if (index + 2 >= value.Length ||
                !char.IsAsciiHexDigit(value[index + 1]) ||
                !char.IsAsciiHexDigit(value[index + 2]))
                return null;
            index += 2;
        }

        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static string? FindParameter(string header, string name)
    {
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0) continue;
            if (!part[..equals].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            return part[(equals + 1)..].Trim().Trim('"');
        }

        return null;
    }
}
