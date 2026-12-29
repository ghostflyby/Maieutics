using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maieutics.Providers.Probing;

/// <summary>The detected wire capabilities of one endpoint and model pair.</summary>
internal sealed record EndpointProbeCapabilities(
    bool Responses,
    bool ChatCompletions,
    bool FunctionCalling,
    bool StrictSchema,
    bool ApplyPatch,
    bool ImageInput,
    bool Reasoning,
    bool PromptCaching)
{
    internal static EndpointProbeCapabilities None { get; } = new(false, false, false, false, false, false, false, false);
}

/// <summary>One persisted probe result. <see cref="Negative" /> carries capability names the
/// runtime learned were rejected after a deterministic failure; a probe report replaces the
/// positive flags and clears rejections disproved by the new report.</summary>
internal sealed record EndpointProbeEntry(
    string Endpoint,
    string Model,
    DateTimeOffset ProbedAt,
    EndpointProbeCapabilities Capabilities,
    IReadOnlyList<string> Negative,
    string? Detail = null)
{
    public Dictionary<string, DateTimeOffset>? RejectedAt { get; init; }

    internal bool IsNegative(string capability)
    {
        return Negative.Contains(capability, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>The persisted probe file shape.</summary>
internal sealed record EndpointProbeFile(List<EndpointProbeEntry> Entries);

/// <summary>
///     Persists explicit endpoint probe results and runtime-learned negative capability entries
///     under the application data root. Reads are lazy and TTL-bound; writes are atomic
///     replacements of the one JSON file. A missing or unreadable file is an empty cache, never
///     a startup failure.
/// </summary>
internal sealed class EndpointProbeStore
{
    internal static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly string _path;
    private readonly TimeProvider _timeProvider;
    private Dictionary<string, EndpointProbeEntry>? _entries;

    public EndpointProbeStore(IEndpointProbesPath probesPath, TimeProvider timeProvider)
        : this(probesPath.EndpointProbesPath, timeProvider)
    {
    }

    internal EndpointProbeStore(string path, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Returns the unexpired entry for the pair, or null.</summary>
    internal EndpointProbeEntry? TryGet(string endpoint, string model)
    {
        lock (_gate)
        {
            var entries = LoadLocked();
            if (!entries.TryGetValue(Key(endpoint, model), out var entry)) return null;
            if (!IsExpired(entry))
                return Visible(entry);

            entries.Remove(Key(endpoint, model));
            return null;
        }
    }

    /// <summary>Returns every unexpired entry, newest first.</summary>
    internal IReadOnlyList<EndpointProbeEntry> Snapshot()
    {
        lock (_gate)
        {
            var entries = LoadLocked();
            var live = entries.Values.Where(entry => !IsExpired(entry))
                .Select(Visible)
                .OrderByDescending(static entry => entry.ProbedAt)
                .ToArray();
            return live;
        }
    }

    /// <summary>Stores a report and clears only rejections contradicted by positive probes.</summary>
    internal EndpointProbeEntry Save(string endpoint, string model, EndpointProbeReport report)
    {
        lock (_gate)
        {
            var entries = LoadLocked();
            var key = Key(endpoint, model);
            var negatives = entries.TryGetValue(key, out var previous)
                ? LiveRejections(previous)
                : new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            var verified = report.Capabilities;
            if (verified.Responses) negatives.Remove("Responses");
            if (verified.ChatCompletions) negatives.Remove("ChatCompletions");
            if (verified.Reasoning) negatives.Remove("Reasoning");
            if (verified.StrictSchema) negatives.Remove("StrictSchema");
            if (verified.PromptCaching) negatives.Remove("PromptCaching");
            if (verified.ApplyPatch) negatives.Remove("ApplyPatch");
            var entry = new EndpointProbeEntry(
                endpoint,
                model,
                _timeProvider.GetUtcNow(),
                report.Capabilities,
                [.. negatives.Keys],
                report.Detail)
            { RejectedAt = negatives };
            entries[key] = entry;
            PersistLocked(entries);
            return entry;
        }
    }

    /// <summary>Records one scoped negative capability for the pair, creating the entry when the
    /// pair was never probed.</summary>
    internal void RecordNegative(string endpoint, string model, string capability, string detail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        lock (_gate)
        {
            var entries = LoadLocked();
            var key = Key(endpoint, model);
            var previous = entries.TryGetValue(key, out var existing) && !IsExpired(existing)
                ? existing
                : null;
            var negatives = previous is null
                ? new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase)
                : LiveRejections(previous);
            var now = _timeProvider.GetUtcNow();
            negatives[capability] = now;
            entries[key] = new EndpointProbeEntry(
                endpoint,
                model,
                previous?.ProbedAt ?? now,
                previous?.Capabilities ?? EndpointProbeCapabilities.None,
                [.. negatives.Keys.Order(StringComparer.OrdinalIgnoreCase)],
                detail)
            { RejectedAt = negatives };
            PersistLocked(entries);
        }
    }

    /// <summary>Whether the pair is known to reject the capability inside the TTL.</summary>
    internal bool IsNegative(string endpoint, string model, string capability)
    {
        return TryGet(endpoint, model)?.IsNegative(capability) == true;
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _entries = new Dictionary<string, EndpointProbeEntry>(StringComparer.Ordinal);
            PersistLocked(_entries);
        }
    }

    private bool IsExpired(EndpointProbeEntry entry)
    {
        return _timeProvider.GetUtcNow() - entry.ProbedAt >= Ttl && LiveRejections(entry).Count == 0;
    }

    private Dictionary<string, DateTimeOffset> LiveRejections(EndpointProbeEntry entry)
    {
        var now = _timeProvider.GetUtcNow();
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in entry.Negative)
        {
            var rejected = entry.RejectedAt?.GetValueOrDefault(name, entry.ProbedAt) ?? entry.ProbedAt;
            if (now - rejected < Ttl) result[name] = rejected;
        }
        return result;
    }

    private EndpointProbeEntry Visible(EndpointProbeEntry entry)
    {
        var negatives = LiveRejections(entry);
        return entry with
        {
            Negative = [.. negatives.Keys],
            RejectedAt = negatives,
            Capabilities = _timeProvider.GetUtcNow() - entry.ProbedAt >= Ttl
                ? EndpointProbeCapabilities.None
                : entry.Capabilities
        };
    }

    private static string Key(string endpoint, string model)
    {
        if (Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            endpoint = uri.AbsoluteUri;
        return string.Concat(endpoint.Trim(), "\0", model.Trim());
    }

    private Dictionary<string, EndpointProbeEntry> LoadLocked()
    {
        if (_entries is not null) return _entries;

        _entries = new Dictionary<string, EndpointProbeEntry>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(_path)) return _entries;

            var bytes = File.ReadAllBytes(_path);
            var file = JsonSerializer.Deserialize(bytes, EndpointProbeJsonContext.Default.EndpointProbeFile);
            if (file?.Entries is null) return _entries;

            foreach (var entry in file.Entries)
            {
                if (IsExpired(entry)) continue;
                _entries[Key(entry.Endpoint, entry.Model)] = entry;
                if (_entries.Count > 512) Trim(_entries);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            // A corrupt or unreadable cache is rebuilt from the next probe; it never blocks
            // provider configuration or startup.
        }

        return _entries;
    }

    private static void Trim(Dictionary<string, EndpointProbeEntry> entries)
    {
        if (entries.Count <= 512) return;
        foreach (var key in entries.OrderBy(pair => pair.Value.RejectedAt?.Values
                     .Append(pair.Value.ProbedAt).Max() ?? pair.Value.ProbedAt)
                 .Take(entries.Count - 512).Select(pair => pair.Key).ToArray())
            entries.Remove(key);
    }

    private void PersistLocked(Dictionary<string, EndpointProbeEntry> entries)
    {
        Trim(entries);
        var live = entries.Values.Where(entry => !IsExpired(entry))
            .OrderBy(static entry => entry.Endpoint, StringComparer.Ordinal)
            .ThenBy(static entry => entry.Model, StringComparer.Ordinal)
            .ToList();
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                new EndpointProbeFile(live),
                EndpointProbeJsonContext.Default.EndpointProbeFile);
            var temporary = _path + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The in-memory cache remains authoritative for this process; persistence retries
            // on the next mutation.
        }
    }
}

/// <summary>The report one provider source produces for an explicit probe.</summary>
internal sealed record EndpointProbeReport(EndpointProbeCapabilities Capabilities, string? Detail = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EndpointProbeFile))]
[JsonSerializable(typeof(string))]
internal sealed partial class EndpointProbeJsonContext : JsonSerializerContext;
