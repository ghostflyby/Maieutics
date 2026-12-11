using System.Net;
using System.Text.Json.Serialization;

namespace Maieutics.Web;

/// <summary>Bounds the model-facing web fetch tool. The byte ceiling applies to the decoded
/// body after decompression, so a compressed response cannot expand without limit.</summary>
internal sealed record WebFetchOptions
{
    internal static WebFetchOptions Default { get; } = new();

    /// <summary>The maximum decoded body bytes read from one response.</summary>
    internal int MaximumResponseBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>The maximum redirect hops followed for one fetch.</summary>
    internal int MaximumRedirects { get; init; } = 5;

    /// <summary>The end-to-end deadline for one fetch, including every redirect hop.</summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The connection deadline for one hop.</summary>
    internal TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The default body character budget when the model does not request one.</summary>
    internal int DefaultMaximumCharacters { get; init; } = 50_000;

    /// <summary>The maximum body character budget the model may request.</summary>
    internal int MaximumCharacters { get; init; } = 200_000;

    /// <summary>The user agent sent on every hop.</summary>
    internal string UserAgent { get; init; } = "Maieutics/web-fetch";

    /// <summary>The clock used for the fetch deadline; tests substitute a fake clock.</summary>
    internal TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumResponseBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumRedirects, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(Timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(ConnectTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(DefaultMaximumCharacters, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumCharacters, DefaultMaximumCharacters);
        ArgumentException.ThrowIfNullOrWhiteSpace(UserAgent);
        ArgumentNullException.ThrowIfNull(TimeProvider);
    }
}

/// <summary>One validated hop handed to a fetch transport. The address list is the DNS answer
/// the caller already judged; the transport must connect to one of those addresses and must
/// not resolve the host again.</summary>
internal sealed record WebFetchTransportRequest(
    Uri Uri,
    IReadOnlyList<IPAddress> Addresses,
    int MaximumResponseBytes,
    string UserAgent);

/// <summary>The bounded wire result of one hop.</summary>
internal sealed record WebFetchTransportResponse(
    int StatusCode,
    string? Location,
    string? ContentType,
    string? ContentDisposition,
    byte[] Body,
    bool BodyTruncated);

/// <summary>Sends one validated HTTP GET and returns its bounded response. The production
/// transport pins the connection to the supplied addresses; tests substitute a transport that
/// returns scripted responses without opening a socket.</summary>
internal interface IWebFetchTransport
{
    Task<WebFetchTransportResponse> SendAsync(
        WebFetchTransportRequest request,
        CancellationToken cancellationToken);
}

/// <summary>The model-facing result of one web fetch.</summary>
/// <param name="Url">The final URL after redirects.</param>
/// <param name="StatusCode">The final HTTP status code.</param>
/// <param name="ContentType">The normalized media type, or <c>application/octet-stream</c> when the response declared none.</param>
/// <param name="Kind">One of <c>markdown</c>, <c>text</c>, or <c>binary</c>.</param>
/// <param name="Title">The HTML title when one was present.</param>
/// <param name="Content">The extracted body, or a safe summary for a binary response.</param>
/// <param name="Truncated">Whether the byte or character budget cut the body.</param>
/// <param name="Bytes">The number of decoded body bytes read.</param>
/// <param name="Redirects">The number of redirect hops followed.</param>
/// <param name="FileName">A safe file name from Content-Disposition, when the response declared one.</param>
/// <param name="BodyTruncated">Whether the decoded body exceeded the byte limit.</param>
/// <param name="ContentTruncated">Whether the extracted text exceeded the character limit.</param>
internal sealed record WebFetchResult(
    string Url,
    int StatusCode,
    string ContentType,
    string Kind,
    string? Title,
    string? Content,
    bool Truncated,
    int Bytes,
    int Redirects,
    string? FileName = null,
    bool BodyTruncated = false,
    bool ContentTruncated = false);

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WebFetchResult))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int?))]
internal sealed partial class WebFetchJsonSerializerContext : JsonSerializerContext;
