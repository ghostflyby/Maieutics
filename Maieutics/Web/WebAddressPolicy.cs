using System.Net;
using System.Net.Sockets;

namespace Maieutics.Web;

/// <summary>
///     The address policy of the model-facing web fetch tool. Every DNS answer and every
///     redirect target is judged here before a socket is opened: loopback, private, link-local,
///     site-local, multicast, documentation, translation, and metadata addresses are never
///     reachable. The tool fails closed on the whole answer set, so a host that resolves to one
///     public and one private address is rejected instead of raced.
/// </summary>
internal static class WebAddressPolicy
{
    /// <summary>Whether one address may be contacted by the web fetch tool.</summary>
    internal static bool IsPublic(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => IsPublicIPv4(address.GetAddressBytes()),
            AddressFamily.InterNetworkV6 => IsPublicIPv6(address.GetAddressBytes()),
            _ => false
        };
    }

    /// <summary>Whether a host name is inherently local and must not even be resolved.</summary>
    internal static bool IsLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var normalized = host.Trim('[', ']');
        if (normalized.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (normalized.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("instance-data", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsPublicIPv4(byte[] bytes)
    {
        return !(bytes[0] == 0 ||
                 bytes[0] == 10 ||
                 bytes[0] == 127 ||
                 (bytes[0] == 100 && (bytes[1] & 0xC0) == 64) ||
                 (bytes[0] == 169 && bytes[1] == 254) ||
                 (bytes[0] == 172 && (bytes[1] & 0xF0) == 16) ||
                 (bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2) ||
                 (bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99) ||
                 (bytes[0] == 192 && bytes[1] == 168) ||
                 (bytes[0] == 198 && (bytes[1] & 0xFE) == 18) ||
                 (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) ||
                 (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) ||
                 (bytes[0] & 0xF0) == 224 ||
                 (bytes[0] & 0xF0) == 240);
    }

    private static bool IsPublicIPv6(byte[] bytes)
    {
        if (IsAllZero(bytes)) return false;
        if (bytes[..15].All(static value => value == 0) && bytes[15] == 1) return false;
        if ((bytes[0] & 0xFE) == 0xFC) return false;
        // fe80::/10 link-local and the deprecated fec0::/10 site-local range.
        if (bytes[0] == 0xFE && (bytes[1] & 0xC0) is 0x80 or 0xC0) return false;
        if (bytes[0] == 0xFF) return false;
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) return false;
        if (bytes[0] == 0x3F && (bytes[1] & 0xF0) == 0xF0) return false;
        if (bytes[0] == 0x01 && bytes[1] == 0x00 &&
            bytes[2] == 0 && bytes[3] == 0 && bytes[4] == 0 && bytes[5] == 0 && bytes[6] == 0 && bytes[7] == 0)
            return false;
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) return false;
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x10) return false;
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && (bytes[3] & 0xF0) == 0x20) return false;

        if (IsNat64(bytes, [0x00, 0x64, 0xFF, 0x9B, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]))
            return IsPublicIPv4(bytes[12..]);

        if (IsNat64(bytes, [0x00, 0x64, 0xFF, 0x9B, 0x00, 0x01]))
            return IsPublicIPv4(bytes[12..]);

        // 6to4 embeds the IPv4 address in bytes 2-5.
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
            return IsPublicIPv4(bytes[2..6]);

        // IPv4-compatible and IPv4-mapped forms; MapToIPv4 normally handles the mapped form,
        // but a literal such as ::ffff:7f00:1 must still be rejected when it arrives here.
        if (bytes[..10].All(static value => value == 0) &&
            !(bytes[10] == 0xFF && bytes[11] == 0xFF))
            return IsPublicIPv4(bytes[12..]);

        return true;
    }

    private static bool IsAllZero(byte[] bytes) => bytes.All(static value => value == 0);

    private static bool IsNat64(byte[] address, byte[] prefix)
    {
        return address.AsSpan(0, prefix.Length).SequenceEqual(prefix);
    }
}

/// <summary>
///     Reports a policy or DNS rejection raised before a socket connection is opened.
/// </summary>
internal sealed class WebFetchGuardException(
    string code,
    string message,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    internal string Code { get; } = code;
}

/// <summary>
///     Validates target URLs before authorization or DNS resolution. Shared by
///     <see cref="WebFetchClient" /> and <see cref="WebFetchHttpHandler" /> so both layers
///     enforce the same scheme, credential, and local-host rules.
/// </summary>
internal static class WebTargetPolicy
{
    internal static Uri Validate(Uri? uri)
    {
        if (uri is null ||
            !uri.IsAbsoluteUri ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new WebFetchGuardException(
                "web_fetch_scheme_forbidden",
                "web_fetch accepts absolute http and https URLs without embedded credentials.");
        if (WebAddressPolicy.IsLocalHost(uri.DnsSafeHost))
            throw new WebFetchGuardException(
                "web_fetch_forbidden_address",
                $"web_fetch does not allow the local host '{uri.DnsSafeHost}'.");
        return uri;
    }
}

/// <summary>Resolves the addresses of one web fetch hop.</summary>
internal interface IWebAddressResolver
{
    ValueTask<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken);
}

/// <summary>The process resolver used by the production web fetch handler.</summary>
internal sealed class SystemWebAddressResolver : IWebAddressResolver
{
    public async ValueTask<IReadOnlyList<IPAddress>> ResolveAsync(
        string host,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
            return [literal];

        return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
    }
}
