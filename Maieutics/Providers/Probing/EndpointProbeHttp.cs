using System.Net;

namespace Maieutics.Providers.Probing;

/// <summary>How one minimal probe request ended.</summary>
internal enum EndpointProbeOutcome
{
    /// <summary>The endpoint accepted the request.</summary>
    Accepted,

    /// <summary>The endpoint deterministically rejected the request's feature or route.</summary>
    Rejected,

    /// <summary>The endpoint rejected the credentials; later probes cannot succeed.</summary>
    AuthenticationFailed,

    /// <summary>The endpoint failed transiently or returned an unexpected status.</summary>
    Unavailable
}

/// <summary>The shared HTTP surface for explicit endpoint probes. Probes are tiny, user-triggered
/// requests, so one pooled client serves all of them.</summary>
internal static class EndpointProbeHttp
{
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    internal static async Task<EndpointProbeOutcome> PostAsync(
        Uri endpoint,
        string body,
        Action<HttpRequestMessage>? configureRequest,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        configureRequest?.Invoke(request);
        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.StatusCode switch
        {
            >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices => EndpointProbeOutcome.Accepted,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => EndpointProbeOutcome.AuthenticationFailed,
            HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                or HttpStatusCode.UnprocessableEntity => EndpointProbeOutcome.Rejected,
            _ => EndpointProbeOutcome.Unavailable
        };
    }

    internal static string Describe(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => "The probe timed out.",
            HttpRequestException => "The probe could not reach the endpoint.",
            _ => "The probe failed."
        };
    }
}
