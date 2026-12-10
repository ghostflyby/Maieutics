using System.Net.ServerSentEvents;

namespace Maieutics.Providers;

/// <summary>Creates the BCL SSE parser over a provider response stream that may end without a
/// trailing blank line. The parser dispatches an event on a line boundary, so a stream that
/// closes mid-event would otherwise lose its last event; appending blank lines at EOF makes the
/// EOF itself the boundary.</summary>
internal static class SseStreams
{
    internal static SseParser<string> Create(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return SseParser.Create(new EndOfStreamTerminatedStream(stream));
    }

    private sealed class EndOfStreamTerminatedStream(Stream inner) : Stream
    {
        private static readonly byte[] Terminator = "\n\n"u8.ToArray();
        private int _terminatorOffset;
        private bool _terminated;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_terminated) return 0;

            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read != 0) return read;
            if (_terminatorOffset >= Terminator.Length)
            {
                _terminated = true;
                return 0;
            }

            var remaining = Terminator.Length - _terminatorOffset;
            var count = Math.Min(buffer.Length, remaining);
            Terminator.AsMemory(_terminatorOffset, count).CopyTo(buffer);
            _terminatorOffset += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }
}
