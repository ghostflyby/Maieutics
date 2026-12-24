using System.Text.Json;
using Maieutics.Frontend;

namespace Maieutics.Product.Tests;

public sealed class FrontendHistoryEncodingTests
{
    [Fact]
    public void PageBudgetCountsTheExactEscapedTurnAndPreservesTheCursor()
    {
        var turn = new FrontendTranscriptTurn("run", false, null,
            [new FrontendMessage("assistant", [new FrontendMessagePart("text", "界🌍<>")])]);
        var length = JsonSerializer.SerializeToUtf8Bytes(turn, FrontendHistoryJsonContext.Default.FrontendTranscriptTurn).Length;
        ReadOnlyMemory<byte> Write(int budget) =>
            FrontendCommittedHistory.WritePage("durable", 4, 2, [turn, turn], next => $"at-{next}", budget);
        var narrow = Assert.Throws<FrontendFailureException>(() => Write(length - 1));
        Assert.Equal("history_turn_too_large", narrow.Code);
        var page = JsonSerializer.Deserialize(Write(length).Span, FrontendHistoryJsonContext.Default.FrontendHistoryPage);
        Assert.NotNull(page);
        Assert.Equal("at-3", page.Cursor);
        Assert.Equal(2, page.Offset);
        Assert.Equal(4, page.Total);
        Assert.Equal("界🌍<>", Assert.Single(Assert.Single(Assert.Single(page.Turns).Messages).Parts).Text);
        var complete = JsonSerializer.Deserialize(Write(length * 2).Span, FrontendHistoryJsonContext.Default.FrontendHistoryPage);
        Assert.NotNull(complete);
        Assert.Null(complete.Cursor);
        Assert.Equal(2, complete.Turns.Length);
    }

    [Fact]
    public void EncodingVisitsEachMessageOnce()
    {
        var messages = new CountingMessages();
        var turn = new FrontendTranscriptTurn("run", false, null, messages);
        var bytes = FrontendCommittedHistory.WritePage("retained", 32, 0,
            Enumerable.Repeat(turn, 32), _ => throw new InvalidOperationException());
        var page = JsonSerializer.Deserialize(bytes.Span, FrontendHistoryJsonContext.Default.FrontendHistoryPage);
        Assert.NotNull(page);
        Assert.Equal(32, page.Turns.Length);
        Assert.Equal(32, messages.Visits);
    }

    private sealed class CountingMessages : IReadOnlyList<FrontendMessage>
    {
        public int Visits { get; private set; }
        public int Count => 1;
        public FrontendMessage this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNotEqual(index, 0);
                Visits++;
                return new FrontendMessage("assistant", [new FrontendMessagePart("text", "answer")]);
            }
        }

        public IEnumerator<FrontendMessage> GetEnumerator()
        {
            yield return this[0];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
