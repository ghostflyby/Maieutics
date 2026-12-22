using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;

namespace Maieutics.Frontend;

/// <summary>Bounded committed history reads. Durable cursors hold a prefix watermark and volatile
/// cursors are valid only for the captured version of the live transcript.</summary>
internal sealed class FrontendCommittedHistory(MaieuticsAgentSessionManager sessions)
{
    private const int SearchScanTurns = 16;
    private const int PageByteBudget = 6 * 1024 * 1024;
    private const int CursorLifetimeSeconds = 600;
    private readonly byte[] _cursorKey = RandomNumberGenerator.GetBytes(32);

    internal ReadOnlyMemory<byte> Read(string sessionId, string? cursor, int limit, long start)
    {
        var state = Begin(sessionId, cursor, query: null, limit, start);
        var (position, turns) = Load(state, limit);
        return WritePage(position.Durable ? "durable" : "retained", position.Total, position.Offset,
            turns.Select(turn => FrontendTranscriptMapper.ToTurn(turn, sanitize: position.Durable)),
            next => Encode(position with { Offset = next }));
    }

    internal static ReadOnlyMemory<byte> WritePage(string coverage, long total, long offset,
        IEnumerable<FrontendTranscriptTurn> turns, Func<long, string> cursor, int remaining = PageByteBudget)
    {
        var output = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteString("coverage", coverage);
        writer.WriteNumber("total", total);
        writer.WriteNumber("offset", offset);
        writer.WriteStartArray("turns");
        var next = offset;
        var scratch = new ArrayBufferWriter<byte>();
        using var item = new Utf8JsonWriter(scratch);
        foreach (var turn in turns)
        {
            scratch.ResetWrittenCount();
            item.Reset(scratch);
            JsonSerializer.Serialize(item, turn, FrontendJsonContext.Default.FrontendTranscriptTurn);
            item.Flush();
            if (scratch.WrittenCount > remaining)
            {
                if (next == offset)
                    throw new FrontendFailureException("history_turn_too_large", "The committed turn exceeds the page byte limit. Select another range.");
                break;
            }

            writer.WriteRawValue(scratch.WrittenSpan, skipInputValidation: true);
            remaining -= scratch.WrittenCount;
            next++;
        }
        writer.WriteEndArray();
        if (next < total) writer.WriteString("cursor", cursor(next));
        writer.WriteEndObject();
        writer.Flush();
        return output.WrittenMemory;
    }

    internal FrontendHistorySearchPage Search(string sessionId, string query, string? cursor, int limit)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 256)
            throw Invalid("Search requires 1–256 characters.");
        var state = Begin(sessionId, cursor, query, limit, 0);
        var (position, turns) = Load(state, SearchScanTurns);
        var hits = new List<FrontendHistoryHit>();
        var offset = position.Offset;
        var messageIndex = position.MessageIndex;
        var occurrence = position.Occurrence;
        foreach (var turn in turns)
        {
            var mapped = FrontendTranscriptMapper.ToTurn(turn, sanitize: position.Durable);
            for (; messageIndex < mapped.Messages.Count; messageIndex++, occurrence = 0)
            {
                var message = mapped.Messages[messageIndex];
                var matches = FindOccurrences(message, messageIndex == 0 ? mapped.AuthoredInput : null,
                    query, occurrence, limit - hits.Count);
                foreach (var match in matches.Selected)
                {
                    hits.Add(new(mapped.RunId, messageIndex, message.Role, match.Excerpt, query,
                        match.Occurrence, matches.Count));
                    if (hits.Count == limit)
                    {
                        var next = match.Occurrence + 1 < matches.Count
                            ? position with { Offset = offset, MessageIndex = messageIndex, Occurrence = match.Occurrence + 1 }
                            : messageIndex + 1 == mapped.Messages.Count
                                ? position with { Offset = offset + 1, MessageIndex = 0, Occurrence = 0 }
                                : position with { Offset = offset, MessageIndex = messageIndex + 1, Occurrence = 0 };
                        return SearchPage(position, hits, next);
                    }
                }
            }
            messageIndex = 0;
            offset++;
        }
        return SearchPage(position, hits, position with { Offset = offset, MessageIndex = 0, Occurrence = 0 });
    }

    private FrontendHistorySearchPage SearchPage(FrontendHistoryCursor position, List<FrontendHistoryHit> hits,
        FrontendHistoryCursor next) => new(position.Durable ? "durable" : "retained", hits.ToArray(),
            next.Offset < position.Total ? Encode(next) : null);

    private static (int Count, (int Occurrence, string Excerpt)[] Selected) FindOccurrences(
        FrontendMessage message, FrontendStructuredInput? input, string query, int occurrenceFloor, int limit)
    {
        var selected = new List<(int Occurrence, string Excerpt)>();
        var count = 0;
        if (input is { } authored)
        {
            AddMatches(authored.Text);
            return (count, selected.ToArray());
        }
        var markdown = message.Role != "user";
        foreach (var part in message.Parts)
        {
            if (part.Text is { } text)
                AddMatches(markdown ? MarkdownSearchText.Project(text) : text);
            if (part.Name is { } name) AddMatches(name);
            if (part.Value is { } value) AddMatches(value.GetRawText());
        }
        return (count, selected.ToArray());

        void AddMatches(string text)
        {
            var start = 0;
            while (start < text.Length)
            {
                var match = text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
                if (match < 0) return;
                if (count >= occurrenceFloor && selected.Count < limit)
                {
                    var excerptStart = Math.Max(0, match - 80);
                    selected.Add((count,
                        text.Substring(excerptStart, Math.Min(400, text.Length - excerptStart))));
                }
                count++;
                start = match + query.Length;
            }
        }
    }

    private FrontendHistoryCursor Begin(string sessionId, string? cursor, string? query, int limit, long start)
    {
        if (limit is < 1 or > 32 || start is < 0 or > int.MaxValue) throw Invalid("Invalid history range.");
        if (!Guid.TryParseExact(sessionId, "N", out var parsed) || parsed == Guid.Empty) throw Invalid("Invalid session id.");
        var id = new AgentSessionId(parsed).ToString();
        if (cursor is null)
            return new(id, query, limit, start, 0, -1, -1, false,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() + CursorLifetimeSeconds);
        if (start != 0) throw Invalid("A cursor already carries its position.");
        var state = Decode(cursor);
        if (state.SessionId != id || state.Query != query || state.Limit != limit)
            throw Invalid("The history cursor belongs to another read.");
        return state;
    }

    private (FrontendHistoryCursor Position, IEnumerable<AgentTranscriptTurn> Turns) Load(FrontendHistoryCursor position, int count)
    {
        var id = new AgentSessionId(Guid.ParseExact(position.SessionId, "N"));
        if (position.Total < 0 || position.Durable)
        {
            var stored = sessions.ReadStoredHistory(id, position.Offset, count, position.Total < 0 ? null : position.Total);
            if (stored is { } durable)
            {
                if (durable.Count < position.Total) throw Expired();
                return (position with { Total = position.Total < 0 ? durable.Count : position.Total, Durable = true }, durable.Turns);
            }
            if (position.Durable) throw Expired();
        }
        if (!sessions.IsLive(id))
        {
            if (position.Total >= 0) throw Expired();
            throw new FrontendFailureException(FrontendErrors.NotFound, "No session matches this history address.");
        }
        var snapshot = sessions.Resolve(id).GetTranscriptSnapshot();
        if (position.Total >= 0 && snapshot.Version != position.Version) throw Expired();
        var end = snapshot.Turns.Length;
        return (position with { Version = snapshot.Version, Total = end },
            snapshot.Turns.Skip((int)position.Offset).Take(count));
    }

    private string Encode(FrontendHistoryCursor cursor)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(cursor, FrontendJsonContext.Default.FrontendHistoryCursor);
        var mac = HMACSHA256.HashData(_cursorKey, payload);
        return Convert.ToBase64String([.. mac, .. payload]).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private FrontendHistoryCursor Decode(string encoded)
    {
        if (encoded.Length is < 1 or > 4096) throw Invalid("Invalid history cursor.");
        byte[] value;
        try
        {
            var canonical = encoded.Replace('-', '+').Replace('_', '/');
            value = Convert.FromBase64String(canonical.PadRight((canonical.Length + 3) / 4 * 4, '='));
        }
        catch (FormatException) { throw Invalid("Invalid history cursor."); }
        if (value.Length <= 32 || !CryptographicOperations.FixedTimeEquals(value.AsSpan(0, 32),
            HMACSHA256.HashData(_cursorKey, value.AsSpan(32)))) throw Expired();
        var cursor = JsonSerializer.Deserialize(value.AsSpan(32), FrontendJsonContext.Default.FrontendHistoryCursor);
        if (cursor is null || cursor.Expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw Expired();
        return cursor;
    }

    private static FrontendFailureException Invalid(string message) => new(FrontendErrors.InvalidRequest, message);
    private static FrontendFailureException Expired() =>
        new("history_snapshot_expired", "This history snapshot expired. Restart the read to use a fresh snapshot.");
}
