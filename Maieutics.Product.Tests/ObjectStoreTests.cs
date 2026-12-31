using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;
using Maieutics.Persistence;

namespace Maieutics.Product.Tests;

/// <summary>Product tests for the content-addressed object store: hash-addressed publication,
/// deduplication by CAS hit, readback, id validation, and staging reclamation.</summary>
public sealed class ObjectStoreTests : IAsyncDisposable
{
    // SHA-256 of the UTF-8 bytes "abc" (RFC 9160 test vector).
    private const string AbcDigest = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    private readonly string _objectsRoot = Path.Combine(
        Path.GetTempPath(),
        "maieutics-object-store-tests",
        Guid.NewGuid().ToString("N"));

    public async ValueTask DisposeAsync()
    {
        await TempArea.DeleteAsync(_objectsRoot, CancellationToken.None);
    }

    private ObjectStore CreateStore() => new(_objectsRoot);

    [Fact(Timeout = 30_000)]
    public async Task FetchRejectsOversizedObjectsBeforeParsing()
    {
        var store = CreateStore();
        Assert.False(Directory.Exists(_objectsRoot));
        var path = Path.Combine(_objectsRoot, "ba");
        Directory.CreateDirectory(path);
        using (var file = File.Create(Path.Combine(path, AbcDigest))) file.SetLength(16 * 1024 * 1024 + 1);
        var error = await Assert.ThrowsAsync<Agent.AgentToolException>(() =>
            AgentObjectFunctions.FetchAsync(store, AbcDigest, TestContext.Current.CancellationToken));
        Assert.Equal("object_too_large", error.Code);
    }

    [Fact]
    public void IngestPublishesTheObjectAtItsHashAddress()
    {
        var store = CreateStore();
        var ingested = store.Ingest(new MemoryStream(Encoding.UTF8.GetBytes("abc")));

        Assert.Equal(AbcDigest, ingested.Sha256);
        Assert.Equal(3, ingested.Size);
        Assert.True(File.Exists(Path.Combine(_objectsRoot, "ba", AbcDigest)));

        using var read = store.Open(AbcDigest);
        using var reader = new StreamReader(read);
        Assert.Equal("abc", reader.ReadToEnd());
    }

    [Fact]
    public void IngestingIdenticalContentIsACasHit()
    {
        var store = CreateStore();
        var first = store.Ingest(new MemoryStream(Encoding.UTF8.GetBytes("abc")));
        var second = store.Ingest(new MemoryStream(Encoding.UTF8.GetBytes("abc")));

        Assert.Equal(first, second);
        Assert.Single(Directory.GetFiles(Path.Combine(_objectsRoot, "ba")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_objectsRoot, ".staging")));
    }

    [Fact]
    public void IngestLargeContentMatchesAReferenceHash()
    {
        var payload = new byte[3 * (1 << 20) + 7];
        Random.Shared.NextBytes(payload);
        var expected = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var store = CreateStore();
        var ingested = store.Ingest(new MemoryStream(payload));

        Assert.Equal(payload.Length, ingested.Size);
        Assert.Equal(expected, ingested.Sha256);
        Assert.True(store.Exists(expected));
    }

    [Fact]
    public void UnknownObjectsAreAbsentAndRejected()
    {
        var store = CreateStore();
        var digest = new string('a', 64);

        Assert.False(store.Exists(digest));
        Assert.ThrowsAny<FileNotFoundException>(() => store.Open(digest));
        Assert.ThrowsAny<ArgumentException>(() => store.Open("not-a-digest"));
        Assert.ThrowsAny<ArgumentException>(() => store.Open(new string('A', 64)));
    }

    [Fact]
    public void SweepStagingReclaimsOnlyExpiredTemporaries()
    {
        var store = CreateStore();
        var staging = Path.Combine(_objectsRoot, ".staging");
        Directory.CreateDirectory(staging);
        var stale = Path.Combine(staging, "00000000000000000000000000000000.tmp");
        var fresh = Path.Combine(staging, "11111111111111111111111111111111.tmp");
        File.WriteAllBytes(stale, [1]);
        File.WriteAllBytes(fresh, [2]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromHours(2));

        var removed = store.SweepStaging(TimeSpan.FromMinutes(30));

        Assert.Equal(1, removed);
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void DeleteExceptReclaimsUnreferencedObjects()
    {
        var store = CreateStore();
        var keep = store.Ingest(new MemoryStream(Encoding.UTF8.GetBytes("keep")));
        var drop = store.Ingest(new MemoryStream(Encoding.UTF8.GetBytes("drop")));

        var removed = store.DeleteExcept([keep.Sha256], DateTimeOffset.UtcNow);

        Assert.Equal(1, removed);
        Assert.True(store.Exists(keep.Sha256));
        Assert.False(store.Exists(drop.Sha256));
        Assert.Equal(0, store.DeleteExcept([keep.Sha256], DateTimeOffset.UtcNow));
    }

    [Fact]
    public void DeleteRemovesThePublishedObject()
    {
        var store = CreateStore();
        store.Ingest(new MemoryStream(Encoding.UTF8.GetBytes("abc")));

        store.Delete(AbcDigest);

        Assert.False(store.Exists(AbcDigest));
    }

    [Fact(Timeout = 30_000)]
    public async Task IngestAsyncStreamsAsyncOnlyInputAndDeletesStagingOnCancellation()
    {
        var store = CreateStore();
        await using (var asyncOnly = new AsyncOnlyStream(Encoding.UTF8.GetBytes("abc")))
        {
            var ingested = await store.IngestAsync(asyncOnly, TestContext.Current.CancellationToken);
            Assert.Equal(AbcDigest, ingested.Sha256);
            Assert.Equal(3, ingested.Size);
            Assert.True(store.Exists(AbcDigest));
            Assert.Empty(Directory.GetFiles(Path.Combine(_objectsRoot, ".staging")));
        }

        using var cts = new CancellationTokenSource();
        await using var failing = new CancelingAfterFirstReadStream(cts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.IngestAsync(failing, cts.Token));
        Assert.Empty(Directory.GetFiles(Path.Combine(_objectsRoot, ".staging")));
    }

    [Fact(Timeout = 30_000)]
    public async Task FetchAsync_ReadsNonSeekableJsonIncrementallyWithoutOversizedAllocation()
    {
        var sha = new string('a', 64);
        var payload = "{\"ok\":true,\"value\":42}"u8.ToArray();
        var store = new NonSeekableObjectStore(() => new AsyncOnlyStream(payload));

        var result = await AgentObjectFunctions.FetchAsync(store, sha, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(result.Value.GetProperty("ok").GetBoolean());
        Assert.Equal(42, result.Value.GetProperty("value").GetInt32());
    }

    private sealed class NonSeekableObjectStore(Func<Stream> open) : IAgentObjectStore
    {
        public AgentObjectDescriptor Ingest(Stream content) => throw new NotSupportedException();
        public Stream Open(string sha256) => open();
        public bool Exists(string sha256) => true;
    }

    private sealed class AsyncOnlyStream(byte[] payload) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_offset >= payload.Length) return ValueTask.FromResult(0);
            var copy = Math.Min(buffer.Length, payload.Length - _offset);
            payload.AsSpan(_offset, copy).CopyTo(buffer.Span);
            _offset += copy;
            return ValueTask.FromResult(copy);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancelingAfterFirstReadStream(CancellationTokenSource cts) : Stream
    {
        private bool _firstRead;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_firstRead)
            {
                _firstRead = true;
                buffer.Span[0] = 42;
                cts.Cancel();
                return ValueTask.FromResult(1);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
