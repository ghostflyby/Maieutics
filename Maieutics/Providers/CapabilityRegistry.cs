using System.Diagnostics.CodeAnalysis;
using Maieutics.Agent;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Providers;

/// <summary>
///     A configurable capability knowledge base keyed by vendor, API format, endpoint, and model.
///     For each configured model source the potential compatibility is the union of what the source's
///     API format can express, what the owning vendor serves for the selected model, and the local
///     kernel capabilities the format can carry. The default compatibility is the full potential
///     for known vendors and only the local kernel capabilities for unknown gateways; explicit
///     endpoint profiles always add on top, and an explicit vendor declaration can withhold a
///     local kernel capability by omission.
/// </summary>
internal sealed class CapabilityRegistry : IEquatable<CapabilityRegistry>
{
    /// <summary>
    ///     The provider-neutral capability names with known canonical spelling. Unknown names are not
    ///     rejected; they pass through with the configured spelling and remain comparable as opaque
    ///     capability identifiers.
    /// </summary>
    private static readonly IReadOnlyList<string> CanonicalCapabilityNames =
    [
        "WebSearch",
        "WebFetch",
        "FileSearch",
        "CodeInterpreter",
        "Shell",
        "ComputerUse",
        "ImageGeneration",
        "ImageInput",
        "DocumentInput",
        "ApplyPatch",
        "Mcp"
    ];

    /// <summary>
    ///     Capabilities the local runtime provides instead of the remote API: the terminal tools
    ///     run in the local kernel, and the provider only carries their function definitions.
    ///     Every source whose API format can express them receives them by default; an explicit
    ///     vendor capability declaration remains authoritative and can withhold them.
    /// </summary>
    private static readonly IReadOnlyList<string> LocalKernelCapabilities = ["Shell"];

    /// <summary>Known vendor endpoints and the capabilities their API serves, keyed by normalized host.</summary>
    private static readonly IReadOnlyDictionary<string, BuiltInVendor> BuiltInVendors =
        new Dictionary<string, BuiltInVendor>(StringComparer.OrdinalIgnoreCase)
        {
            ["api.openai.com"] = new(
                "openai",
                [
                    "WebSearch", "FileSearch", "CodeInterpreter", "ComputerUse", "ImageGeneration",
                    "ImageInput", "DocumentInput", "ApplyPatch", "Mcp"
                ]),
            ["chatgpt.com"] = new(
                "chatgpt-subscription",
                [
                    "WebSearch", "ImageInput", "ApplyPatch"
                ]),
            ["api.anthropic.com"] = new("anthropic",
                ["WebSearch", "WebFetch", "CodeInterpreter", "ImageInput", "DocumentInput"]),
            ["generativelanguage.googleapis.com"] = new("google",
                ["WebSearch", "ImageInput", "DocumentInput"])
        };

    /// <summary>Azure OpenAI resource hosts are per deployment, so the built-in vendor is
    /// recognized by suffix instead of an exact host. The served capabilities are OpenAI's,
    /// gated by the source's API flavor.</summary>
    private static readonly BuiltInVendor AzureOpenAiVendor = new(
        "azure-openai",
        [
            "WebSearch", "FileSearch", "CodeInterpreter", "ComputerUse", "ImageGeneration",
            "ImageInput", "DocumentInput", "ApplyPatch", "Mcp"
        ]);

    private static readonly IReadOnlyList<BuiltInVendorSuffix> BuiltInVendorSuffixes =
    [
        new(".openai.azure.com", AzureOpenAiVendor),
        new(".cognitiveservices.azure.com", AzureOpenAiVendor)
    ];

    /// <summary>The vendor host to assume for each provider when no endpoint is configured.</summary>
    private static readonly IReadOnlyDictionary<string, string> DefaultVendorHosts =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OpenAI"] = "api.openai.com",
            ["ChatGpt"] = "chatgpt.com",
            ["Anthropic"] = "api.anthropic.com",
            ["Google"] = "generativelanguage.googleapis.com"
        };

    private readonly IReadOnlyDictionary<string, EndpointCapabilityProfile> _endpointProfiles;
    private readonly IReadOnlyDictionary<string, VendorCapabilityProfile> _vendorProfiles;

    private CapabilityRegistry(
        IReadOnlyDictionary<string, EndpointCapabilityProfile> endpointProfiles,
        IReadOnlyDictionary<string, VendorCapabilityProfile> vendorProfiles)
    {
        _endpointProfiles = endpointProfiles;
        _vendorProfiles = vendorProfiles;
    }

    /// <summary>
    ///     Resolves the compatibility surface for one model source and model. Returns the vendor
    ///     identity, whether the vendor has known capability knowledge, whether the endpoint
    ///     matched an explicit profile, and the potential and effective capability name sets.
    ///     The potential is the capability ceiling the source's API format and the vendor's served
    ///     capabilities allow, plus the local kernel capabilities the format can express; the
    ///     effective set is the default (the full potential for a known vendor, only the local
    ///     kernel capabilities for an unknown gateway) plus any explicit endpoint profile. A
    ///     configured vendor capability declaration is authoritative and withholds local kernel
    ///     capabilities it omits. The limit is the matched endpoint profile's ceiling on
    ///     provider-side built-in tool calls, or null when no endpoint profile (or no limit) is
    ///     configured.
    /// </summary>
    internal CapabilityResolution Resolve(
        IConfiguredChatClientSource source,
        string model,
        AgentModelDescriptor? discovered = null,
        EndpointProbeEntry? probe = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        var vendorId = ResolveVendorId(source);
        var declared = source is IDeclaredCapabilitySource declaredSource
            ? declaredSource.DeclaredCapabilities
            : [];
        var knownVendor = IsKnownVendor(vendorId) || declared.Count > 0;
        var endpointProfile = GetEndpointProfile(source.EndpointUri);
        var aggregate = ResolveAggregateCapabilities(source, model, vendorId);
        if (vendorId is not null && _vendorProfiles.ContainsKey(vendorId)) declared = [];
        if (declared.Count > 0) aggregate = UnionCapabilities(aggregate, declared);
        var remote = UnionCapabilities(
            IntersectCapabilities(source.FormatCapabilities, aggregate),
            declared);
        var local = ResolveLocalKernelCapabilities(source, vendorId, model);
        var potential = UnionCapabilities(remote, local);
        var effective = knownVendor
            ? UnionCapabilities(remote, endpointProfile?.Capabilities ?? [])
            : endpointProfile?.Capabilities ?? [];
        if (!knownVendor && endpointProfile is null)
        {
            var observed = new List<string>();
            var inputs = discovered?.Id == model ? discovered.InputModalities : [];
            if (probe?.Model != model || source is not IEndpointProbeSource probeSource ||
                probe.Endpoint != probeSource.ProbeEndpointUri.AbsoluteUri)
                probe = null;
            if (inputs.Contains("image", StringComparer.OrdinalIgnoreCase) || probe?.Capabilities.ImageInput == true)
                observed.Add("ImageInput");
            if (inputs.Contains("pdf", StringComparer.OrdinalIgnoreCase) ||
                inputs.Contains("application/pdf", StringComparer.OrdinalIgnoreCase))
                observed.Add("DocumentInput");
            if (probe is { Capabilities: { Responses: true, ApplyPatch: true } } &&
                !probe.IsNegative("ApplyPatch") && !probe.IsNegative("Responses"))
                observed.Add("ApplyPatch");
            effective = IntersectCapabilities(remote, observed);
        }
        effective = UnionCapabilities(effective, local);
        if (source is IDeclaredCapabilitySource { SupportsHostedTools: false })
        {
            static bool Supported(string name) => name is "ImageInput" or "DocumentInput" or "Shell";
            potential = potential.Where(Supported).ToArray();
            effective = effective.Where(Supported).ToArray();
        }

        return new CapabilityResolution(
            vendorId,
            knownVendor,
            IsKnown(source.EndpointUri),
            potential,
            effective,
            endpointProfile?.Limits?.MaxBuiltinToolCalls);
    }

    internal static CapabilityRegistry Create(IConfiguration root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var endpoints = CreateEndpointProfiles(root.GetSection("Endpoints"));
        var vendors = CreateVendorProfiles(root.GetSection("Vendors"));
        return new CapabilityRegistry(endpoints, vendors);
    }

    internal static string ParseCapabilityName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Hosted capability names must not be empty.", nameof(name));

        var trimmed = name.Trim();
        if (!IsValidCapabilityName(trimmed))
            throw new ArgumentException(
                $"Hosted capability name '{name}' must be a universal name or a 'Format.Name' prefixed name.",
                nameof(name));

        var capability = trimmed.Split('.')[^1];
        return FindCanonicalName(capability) ?? trimmed;
    }

    private string? ResolveVendorId(IConfiguredChatClientSource source)
    {
        if (!string.IsNullOrWhiteSpace(source.Vendor)) return source.Vendor;

        if (TryResolveHost(source) is not { } host) return null;

        foreach (var pair in _vendorProfiles)
            if (pair.Value.EndpointHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
                return pair.Key;

        if (BuiltInVendors.TryGetValue(host, out var builtIn)) return builtIn.VendorId;

        foreach (var suffix in BuiltInVendorSuffixes)
            if (host.EndsWith(suffix.HostSuffix, StringComparison.OrdinalIgnoreCase))
                return suffix.Vendor.VendorId;

        return null;
    }

    private string? TryResolveHost(IConfiguredChatClientSource source)
    {
        if (source.EndpointUri is not null)
        {
            return TryNormalizeEndpoint(source.EndpointUri, out var normalized)
                ? new Uri(normalized).Host
                : null;
        }

        return DefaultVendorHosts.GetValueOrDefault(source.ProviderName);
    }

    private IReadOnlyList<string> ResolveAggregateCapabilities(
        IConfiguredChatClientSource source,
        string model,
        string? vendorId)
    {
        // Without vendor knowledge the API format is the only ceiling, so the format
        // capabilities themselves are the aggregate.
        if (vendorId is null) return source.FormatCapabilities;

        // Explicit vendor and model declarations stay authoritative; they describe the
        // remote surface and can withhold local kernel capabilities by omission.
        if (_vendorProfiles.TryGetValue(vendorId, out var vendorProfile))
        {
            if (vendorProfile.ModelCapabilities.TryGetValue(model, out var modelCapabilities))
                return modelCapabilities;

            return vendorProfile.Capabilities;
        }

        if (FindBuiltInVendor(vendorId) is { } builtIn) return builtIn.Capabilities;

        // An explicit vendor without catalog knowledge narrows nothing; the format is the ceiling.
        return source.FormatCapabilities;
    }

    private static BuiltInVendor? FindBuiltInVendor(string? vendorId)
    {
        if (vendorId is null) return null;

        foreach (var builtIn in BuiltInVendors.Values)
            if (string.Equals(builtIn.VendorId, vendorId, StringComparison.OrdinalIgnoreCase))
                return builtIn;

        foreach (var suffix in BuiltInVendorSuffixes)
            if (string.Equals(suffix.Vendor.VendorId, vendorId, StringComparison.OrdinalIgnoreCase))
                return suffix.Vendor;

        return null;
    }

    /// <summary>
    ///     Resolves the local kernel capabilities the source receives by default. They are local
    ///     tools, so they depend on the API format expressing function definitions and on function
    ///     calling being available, not on vendor knowledge. A configured vendor declaration that
    ///     covers this model is the explicit override and withholds an omitted local capability.
    /// </summary>
    private IReadOnlyList<string> ResolveLocalKernelCapabilities(
        IConfiguredChatClientSource source,
        string? vendorId,
        string model)
    {
        if (!source.Capabilities.HasFlag(AgentModelCapabilities.FunctionCalling)) return [];
        if (IsDeclaredByConfiguredVendor(vendorId, model)) return [];
        return IntersectCapabilities(source.FormatCapabilities, LocalKernelCapabilities);
    }

    private bool IsDeclaredByConfiguredVendor(string? vendorId, string model)
    {
        if (vendorId is null || !_vendorProfiles.TryGetValue(vendorId, out var vendorProfile)) return false;
        return vendorProfile.ModelCapabilities.ContainsKey(model) || vendorProfile.Capabilities.Count > 0;
    }

    private bool IsKnownVendor(string? vendorId)
    {
        if (vendorId is null) return false;

        if (_vendorProfiles.ContainsKey(vendorId)) return true;

        return FindBuiltInVendor(vendorId) is not null;
    }

    private EndpointCapabilityProfile? GetEndpointProfile(Uri? endpoint)
    {
        if (endpoint is null || !TryNormalizeEndpoint(endpoint, out var normalized) ||
            !_endpointProfiles.TryGetValue(normalized, out var profile))
            return null;

        return profile;
    }

    private bool IsKnown(Uri? endpoint)
    {
        return endpoint is not null && TryNormalizeEndpoint(endpoint, out var normalized) &&
               _endpointProfiles.ContainsKey(normalized);
    }

    /// <summary>Normalizes a configured capability URL, rejecting non-HTTP URLs and URL components that would make matching ambiguous.</summary>
    internal static string NormalizeEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https"))
            throw new ArgumentException(
                "API endpoint capability URLs must be absolute HTTP or HTTPS URIs.",
                nameof(endpoint));
        if (!string.IsNullOrEmpty(endpoint.UserInfo))
            throw new ArgumentException(
                "API endpoint capability URLs must not contain user information.",
                nameof(endpoint));
        if (!string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException(
                "API endpoint capability URLs must not contain a query or fragment.",
                nameof(endpoint));

        return NormalizeEndpointCore(endpoint);
    }

    /// <summary>
    ///     Normalizes a provider source endpoint for table lookup. Unmatchable endpoints return
    ///     <see langword="false" /> rather than throwing so a previously valid source endpoint never
    ///     fails configuration because it carries components the capability table does not support.
    /// </summary>
    private static bool TryNormalizeEndpoint(
        Uri endpoint,
        [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
            return false;

        normalized = NormalizeEndpointCore(endpoint);
        return true;
    }

    public bool Equals(CapabilityRegistry? other)
    {
        if (other is null ||
            _endpointProfiles.Count != other._endpointProfiles.Count ||
            _vendorProfiles.Count != other._vendorProfiles.Count)
            return false;

        foreach (var pair in _endpointProfiles)
            if (!other._endpointProfiles.TryGetValue(pair.Key, out var otherProfile) ||
                !EndpointProfilesEqual(pair.Value, otherProfile))
                return false;

        foreach (var pair in _vendorProfiles)
            if (!other._vendorProfiles.TryGetValue(pair.Key, out var otherProfile) ||
                !VendorProfilesEqual(pair.Value, otherProfile))
                return false;

        return true;
    }

    public override bool Equals(object? obj)
    {
        return Equals(obj as CapabilityRegistry);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var pair in _endpointProfiles.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            hash.Add(pair.Key);
            hash.Add(pair.Value.Limits);
            foreach (var capability in pair.Value.Capabilities) hash.Add(capability);
        }

        foreach (var pair in _vendorProfiles.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            hash.Add(pair.Key);
            foreach (var host in pair.Value.EndpointHosts) hash.Add(host);
            foreach (var capability in pair.Value.Capabilities) hash.Add(capability);
            foreach (var model in pair.Value.ModelCapabilities.OrderBy(static model => model.Key, StringComparer.Ordinal))
            {
                hash.Add(model.Key);
                foreach (var capability in model.Value) hash.Add(capability);
            }
        }

        return hash.ToHashCode();
    }

    public static bool operator ==(CapabilityRegistry? left, CapabilityRegistry? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(CapabilityRegistry? left, CapabilityRegistry? right)
    {
        return !Equals(left, right);
    }

    private static bool EndpointProfilesEqual(EndpointCapabilityProfile left, EndpointCapabilityProfile right)
    {
        return left.Limits == right.Limits && left.Capabilities.SequenceEqual(right.Capabilities);
    }

    private static bool VendorProfilesEqual(VendorCapabilityProfile left, VendorCapabilityProfile right)
    {
        if (!left.EndpointHosts.SequenceEqual(right.EndpointHosts, StringComparer.OrdinalIgnoreCase) ||
            !left.Capabilities.SequenceEqual(right.Capabilities) ||
            left.ModelCapabilities.Count != right.ModelCapabilities.Count)
            return false;

        foreach (var pair in left.ModelCapabilities)
            if (!right.ModelCapabilities.TryGetValue(pair.Key, out var other) ||
                !pair.Value.SequenceEqual(other))
                return false;

        return true;
    }

    private static IReadOnlyDictionary<string, EndpointCapabilityProfile> CreateEndpointProfiles(
        IConfigurationSection section)
    {
        var entries = section.Get<EndpointCapabilityOptions[]>(static binder => binder.ErrorOnUnknownConfiguration = true);
        if (entries is null || entries.Length == 0)
            return new Dictionary<string, EndpointCapabilityProfile>(StringComparer.Ordinal);

        var builder = new Dictionary<string, EndpointCapabilityProfile>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            entry.Validate();
            if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var url) ||
                url.Scheme is not ("http" or "https"))
                throw new ArgumentException(
                    "API endpoint capability URLs must be absolute HTTP or HTTPS URIs.",
                    nameof(entry.Url));

            var normalized = NormalizeEndpoint(url);
            if (builder.ContainsKey(normalized))
                throw new ArgumentException(
                    $"The API endpoint '{normalized}' is configured more than once.");

            builder.Add(normalized, entry.ToProfile(normalized));
        }

        return builder;
    }

    private static IReadOnlyDictionary<string, VendorCapabilityProfile> CreateVendorProfiles(
        IConfigurationSection section)
    {
        var entries = section.GetChildren().ToList();
        if (entries.Count == 0)
            return new Dictionary<string, VendorCapabilityProfile>(StringComparer.OrdinalIgnoreCase);

        var builder = new Dictionary<string, VendorCapabilityProfile>(StringComparer.OrdinalIgnoreCase);
        var claimedHosts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vendorSection in entries)
        {
            var vendorId = vendorSection.Key;
            if (!IsValidVendorId(vendorId))
                throw new ArgumentException(
                    $"Vendor identifier '{vendorId}' must be a non-empty identifier of letters, digits, '.', '_', or '-'.",
                    nameof(section));

            var options = new VendorCapabilityOptions();
            vendorSection.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true);
            var profile = options.ToProfile(vendorId);
            foreach (var host in profile.EndpointHosts)
                if (!claimedHosts.TryAdd(host, vendorId))
                    throw new ArgumentException(
                        $"The endpoint host '{host}' is claimed by both vendor '{claimedHosts[host]}' and vendor '{vendorId}'.");

            builder.Add(vendorId, profile);
        }

        return builder;
    }

    private static string NormalizeEndpointCore(Uri endpoint)
    {
        var builder = new UriBuilder(endpoint);
        var path = builder.Path.TrimEnd('/');
        builder.Path = path.Length == 0 ? "/" : path;
        builder.Query = string.Empty;
        builder.Fragment = string.Empty;
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    private static bool IsValidCapabilityName(string name)
    {
        var segments = name.Split('.');
        if (segments.Length > 2) return false;

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || !char.IsAsciiLetter(segment[0])) return false;

            foreach (var character in segment)
                if (!char.IsAsciiLetterOrDigit(character))
                    return false;
        }

        return true;
    }

    private static bool IsValidVendorId(string vendorId)
    {
        if (vendorId.Length == 0) return false;

        foreach (var character in vendorId)
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
                return false;

        return true;
    }

    private static string? FindCanonicalName(string candidate)
    {
        foreach (var name in CanonicalCapabilityNames)
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase))
                return name;

        return null;
    }

    private static IReadOnlyList<string> IntersectCapabilities(
        IReadOnlyList<string> left,
        IReadOnlyList<string> right)
    {
        if (left.Count == 0 || right.Count == 0) return [];

        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in left)
            if (ContainsOrdinalIgnoreCase(right, name))
                result.Add(name);

        return [.. result];
    }

    private static IReadOnlyList<string> UnionCapabilities(
        IReadOnlyList<string> left,
        IReadOnlyList<string> right)
    {
        // Copy even when one side is empty so the resolved sets never alias the registry's
        // stored capability arrays, which callers must not be able to mutate.
        if (left.Count == 0) return [.. right];
        if (right.Count == 0) return [.. left];

        var result = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in left) result.Add(name);
        foreach (var name in right) result.Add(name);

        return [.. result];
    }

    private static bool ContainsOrdinalIgnoreCase(IReadOnlyList<string> values, string candidate)
    {
        foreach (var value in values)
            if (string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private sealed record BuiltInVendor(string VendorId, IReadOnlyList<string> Capabilities);

    private sealed record BuiltInVendorSuffix(string HostSuffix, BuiltInVendor Vendor);
}

/// <summary>Capability names a source declares explicitly. A plugin-declared provider is
/// approved configuration, so its hints join the potential and effective sets even when the
/// endpoint host is unknown to the built-in catalog.</summary>
internal interface IDeclaredCapabilitySource
{
    bool SupportsHostedTools => true;
    IReadOnlyList<string> DeclaredCapabilities { get; }
}

/// <summary>The compatibility surface resolved for one model source and model.</summary>
internal sealed record CapabilityResolution(
    string? VendorId,
    bool KnownVendor,
    bool Matched,
    IReadOnlyList<string> Potential,
    IReadOnlyList<string> Effective,
    int? MaxBuiltinToolCalls = null);

// The normalized URL is the profile's identity (the dictionary key); the deliberate
// equality comparison covers only the capability payload, so the field is carried for
// the record's shape and diagnostics.
// ReSharper disable once NotAccessedPositionalProperty.Global
internal sealed record EndpointCapabilityProfile(
    string NormalizedUrl,
    IReadOnlyList<string> Capabilities,
    EndpointCapabilityLimits? Limits);

internal sealed record EndpointCapabilityLimits(int MaxBuiltinToolCalls);

// The vendor id is the profile's identity (the dictionary key); the deliberate equality
// comparison covers only the capability payload, so the field is carried for the record's
// shape and diagnostics.
// ReSharper disable once NotAccessedPositionalProperty.Global
internal sealed record VendorCapabilityProfile(
    string VendorId,
    IReadOnlyList<string> EndpointHosts,
    IReadOnlyList<string> Capabilities,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ModelCapabilities);

internal sealed class EndpointCapabilityOptions
{
    public string? Url { get; set; }

    public string[]? Capabilities { get; set; }

    public EndpointCapabilityLimitsOptions? Limits { get; set; }

    internal EndpointCapabilityProfile ToProfile(string normalizedUrl)
    {
        var capabilities = new SortedSet<string>(StringComparer.Ordinal);
        if (Capabilities is not null)
            foreach (var name in Capabilities)
                capabilities.Add(CapabilityRegistry.ParseCapabilityName(name));

        return new EndpointCapabilityProfile(
            normalizedUrl,
            [.. capabilities],
            Limits?.MaxBuiltinToolCalls is { } max ? new EndpointCapabilityLimits(max) : null);
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Url))
            throw new ArgumentException("Every API endpoint capability entry requires a Url.", nameof(Url));
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException(
                "API endpoint capability URLs must be absolute HTTP or HTTPS URIs.",
                nameof(Url));
        if (Capabilities is not null && Capabilities.Length == 0)
            throw new ArgumentException(
                "Endpoint capability lists must not be empty when present.",
                nameof(Capabilities));
        if (Capabilities is not null)
            foreach (var name in Capabilities)
                _ = CapabilityRegistry.ParseCapabilityName(name);

        Limits?.Validate();
    }
}

internal sealed class EndpointCapabilityLimitsOptions
{
    public int? MaxBuiltinToolCalls { get; set; }

    internal void Validate()
    {
        if (MaxBuiltinToolCalls is { } max and < 1)
            throw new ArgumentOutOfRangeException(
                nameof(MaxBuiltinToolCalls),
                max,
                "MaxBuiltinToolCalls must be at least 1.");
    }
}

internal sealed class VendorCapabilityOptions
{
    public string[]? Endpoints { get; set; }

    public string[]? Capabilities { get; set; }

    public Dictionary<string, VendorModelCapabilityOptions>? Models { get; set; }

    internal VendorCapabilityProfile ToProfile(string vendorId)
    {
        var capabilities = new SortedSet<string>(StringComparer.Ordinal);
        if (Capabilities is not null)
            foreach (var name in Capabilities)
                capabilities.Add(CapabilityRegistry.ParseCapabilityName(name));

        var hosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Endpoints is not null)
            foreach (var endpoint in Endpoints)
            {
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("http" or "https"))
                    throw new ArgumentException(
                        "Vendor endpoint URLs must be absolute HTTP or HTTPS URIs.",
                        nameof(Endpoints));

                hosts.Add(new Uri(CapabilityRegistry.NormalizeEndpoint(uri)).Host);
            }

        var modelCapabilities = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (Models is not null)
            foreach (var pair in Models)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                    throw new ArgumentException("Vendor model identifiers must not be empty.", nameof(Models));

                pair.Value.Validate();
                var names = new SortedSet<string>(StringComparer.Ordinal);
                if (pair.Value.Capabilities is not null)
                    foreach (var name in pair.Value.Capabilities)
                        names.Add(CapabilityRegistry.ParseCapabilityName(name));

                modelCapabilities.Add(pair.Key, [.. names]);
            }

        return new VendorCapabilityProfile(vendorId, [.. hosts], [.. capabilities], modelCapabilities);
    }

    internal void Validate()
    {
        if (Endpoints is not null)
            foreach (var endpoint in Endpoints)
            {
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("http" or "https"))
                    throw new ArgumentException(
                        "Vendor endpoint URLs must be absolute HTTP or HTTPS URIs.",
                        nameof(Endpoints));

                _ = CapabilityRegistry.NormalizeEndpoint(uri);
            }

        if (Capabilities is not null)
            foreach (var name in Capabilities)
                _ = CapabilityRegistry.ParseCapabilityName(name);

        if (Models is not null)
            foreach (var pair in Models)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                    throw new ArgumentException("Vendor model identifiers must not be empty.", nameof(Models));

                pair.Value.Validate();
            }
    }
}

internal sealed class VendorModelCapabilityOptions
{
    public string[]? Capabilities { get; set; }

    internal void Validate()
    {
        if (Capabilities is not null)
            foreach (var name in Capabilities)
                _ = CapabilityRegistry.ParseCapabilityName(name);
    }
}
