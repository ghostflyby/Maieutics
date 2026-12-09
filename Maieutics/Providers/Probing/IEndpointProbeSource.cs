namespace Maieutics.Providers.Probing;

/// <summary>
///     Implemented by a provider source that can perform the lightweight, explicitly triggered
///     endpoint probe. The source owns its credentials and wire shape, so probe requests never
///     leave the provider boundary.
/// </summary>
internal interface IEndpointProbeSource
{
    /// <summary>Gets the endpoint the probe records are scoped to (the configured endpoint, or
    /// the provider's default API base).</summary>
    Uri ProbeEndpointUri { get; }

    /// <summary>Sends the minimal probe sequence for one model and reports what the endpoint
    /// accepted. Per-feature rejections are reported as unsupported capabilities; a transport
    /// failure is reported in <see cref="EndpointProbeReport.Detail" />.</summary>
    ValueTask<EndpointProbeReport> ProbeAsync(string model, CancellationToken cancellationToken = default);
}
