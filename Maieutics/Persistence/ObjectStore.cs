using System.Buffers;
using System.Security.Cryptography;
using Maieutics.Agent;

namespace Maieutics.Persistence;

/// <summary>
///     Content-addressed object store under <c>objects/</c>: one immutable file per unique byte
///     sequence, named by its lowercase SHA-256 inside a two-hex-character fan-out directory.
///     Publication follows the ADR 0009 protocol: one streaming pass hashes and writes a
///     staging temporary, the file is flushed to disk, and the temporary is atomically renamed
///     into place (the staging area shares the objects volume so the rename cannot degrade into
///     a copy). Durability follows the plugin-store precedent (ADR 0022): the file contents are
///     fsynced before publication, but the directory entry added by the rename is not flushed
///     separately, so a power loss can lose the entry while the complete bytes survive on disk.
///     The loss is detectable and unambiguous — the metadata layer never references an object
///     before publication, and a missing object is a typed error. An identical object already
///     in the store is a CAS hit: the temporary is dropped and the existing bytes are shared.
///     The write path never rewrites or deletes published objects; a crash may leave staging
///     temporaries, which <see cref="SweepStaging" /> reclaims.
/// </summary>
internal sealed class ObjectStore : IAgentObjectStore, IObjectReclaimer
{
    private readonly string _objectsRoot;
    private readonly string _stagingRoot;

    public ObjectStore(IAgentObjectsRootPath objectsRoot, IAgentStagingRootPath stagingRoot)
        : this(objectsRoot.AgentObjectsRoot, stagingRoot.AgentStagingRoot)
    {
    }

    public ObjectStore(string objectsRoot)
        : this(objectsRoot, Path.Combine(objectsRoot, ".staging"))
    {
    }

    private ObjectStore(string objectsRoot, string stagingRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectsRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        _objectsRoot = objectsRoot;
        _stagingRoot = stagingRoot;
    }

    /// <summary>One published object: its content address and byte size.</summary>
    public sealed record IngestedObject(string Sha256, long Size);

    /// <summary>Computes the store path of an object id.</summary>
    internal static string ObjectPath(string objectsRoot, string sha256)
    {
        ValidateId(sha256);
        return Path.Combine(objectsRoot, sha256[..2], sha256);
    }

    /// <summary>Ingests a stream: hashes while writing, then publishes atomically. The stream is
    /// not disposed by the store; the caller owns it.</summary>
    public IngestedObject Ingest(Stream content)
    {
        ArgumentNullException.ThrowIfNull(content);
        Directory.CreateDirectory(_stagingRoot);
        var tempPath = Path.Combine(_stagingRoot, $"{Guid.NewGuid():N}.tmp");
        try
        {
            string sha256;
            long size;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var target = new FileStream(
                       tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                       FileOptions.SequentialScan))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    size = 0;
                    int read;
                    while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        target.Write(buffer, 0, read);
                        size += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                target.Flush(flushToDisk: true);
                sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            return PublishStagingFile(tempPath, sha256, size);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>Asynchronously ingests a stream directly to disk: hashes while writing, then
    /// publishes atomically without buffering the full payload in memory. The stream is not
    /// disposed by the store; the caller owns it.</summary>
    public async Task<IngestedObject> IngestAsync(Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        Directory.CreateDirectory(_stagingRoot);
        var tempPath = Path.Combine(_stagingRoot, $"{Guid.NewGuid():N}.tmp");
        try
        {
            string sha256;
            long size;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var target = new FileStream(
                                 tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                                 FileOptions.SequentialScan | FileOptions.Asynchronous))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                    try
                    {
                        size = 0;
                        int read;
                        while ((read = await content.ReadAsync(buffer.AsMemory(), cancellationToken)
                                   .ConfigureAwait(false)) > 0)
                        {
                            hash.AppendData(buffer, 0, read);
                            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                                .ConfigureAwait(false);
                            size += read;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                    target.Flush(flushToDisk: true);
                }

                sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            return PublishStagingFile(tempPath, sha256, size);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private IngestedObject PublishStagingFile(string tempPath, string sha256, long size)
    {
        var finalPath = ObjectPath(_objectsRoot, sha256);
        var fanout = Path.GetDirectoryName(finalPath);
        if (string.IsNullOrEmpty(fanout))
            throw new InvalidOperationException("Cannot resolve the object fan-out directory.");
        Directory.CreateDirectory(fanout);

        // Publication is a compare-and-set on the destination, not a check-then-act: two
        // concurrent ingests of identical bytes can both observe the destination absent, and
        // then both attempt to publish. The store is shared by the Agent tool-result ingest
        // and the REPL display-object store, so identical payloads racing here is ordinary.
        //
        // POSIX rename replaces the destination atomically, so on Unix the loser simply
        // overwrites the winner with byte-identical content and nothing needs handling. On
        // Windows the destination's existence makes the move fail instead, and the loser must
        // be treated as the hit path rather than surfaced as a failure.
        if (File.Exists(finalPath))
        {
            // CAS hit: the identical bytes are already published; discard the temporary.
            File.Delete(tempPath);
        }
        else
        {
            try
            {
                // Same-volume rename: atomic publication. The directory entry is not fsynced
                // separately (see the type remarks for the accepted power-loss window).
                File.Move(tempPath, finalPath);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                // A concurrent ingest published the identical content between the check and
                // the move. Content-addressed, so the published file is the same object:
                // treat it as the hit path.
                TryDelete(tempPath);
            }
        }

        return new IngestedObject(sha256, size);
    }

    /// <summary>Opens a published object for reading.</summary>
    /// <exception cref="FileNotFoundException">The object is not present in the store.</exception>
    public Stream Open(string sha256)
    {
        ValidateId(sha256);
        var path = ObjectPath(_objectsRoot, sha256);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Object '{sha256}' is not present in the store.", path);

        return new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
    }

    /// <summary>Describes a published object without opening it; null when absent. The turn
    /// build path uses this to resolve attachment markers into sized blob references.</summary>
    internal AgentObjectDescriptor? Describe(string sha256)
    {
        ValidateId(sha256);
        var path = ObjectPath(_objectsRoot, sha256);
        if (!File.Exists(path)) return null;

        return new AgentObjectDescriptor(sha256, new FileInfo(path).Length);
    }

    /// <summary>Returns whether the object is present.</summary>
    public bool Exists(string sha256)
    {
        ValidateId(sha256);
        return File.Exists(ObjectPath(_objectsRoot, sha256));
    }

    /// <summary>Deletes one object. Reclamation is GC work, never part of the write path.</summary>
    public void Delete(string sha256)
    {
        ValidateId(sha256);
        File.Delete(ObjectPath(_objectsRoot, sha256));
    }

    /// <summary>Removes crashed or abandoned staging temporaries older than the cutoff.
    /// Individual failures (a scanner holding a lock) are skipped and left to the next sweep.</summary>
    /// <returns>The number of temporaries removed.</returns>
    public int SweepStaging(TimeSpan maxAge)
    {
        if (!Directory.Exists(_stagingRoot)) return 0;

        var cutoff = DateTime.UtcNow - maxAge;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(_stagingRoot, "*.tmp"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    /// <summary>Reclamation for garbage collection: deletes every published object whose
    /// address is not in the live set and whose file was last written before the grace cutoff —
    /// an unreferenced object written moments ago may belong to a turn that has not committed
    /// yet. Absent objects are ignored and individual failures (a scanner holding a lock) are
    /// skipped; both surface on the next pass.</summary>
    /// <returns>The number of objects removed.</returns>
    public int DeleteExcept(IReadOnlyCollection<string> liveSha256, DateTimeOffset olderThan)
    {
        if (!Directory.Exists(_objectsRoot)) return 0;

        var keep = liveSha256.ToHashSet(StringComparer.Ordinal);
        var removed = 0;
        foreach (var directory in Directory.EnumerateDirectories(_objectsRoot))
        {
            // Dot-prefixed directories (.staging, future .trash) are not object fan-out.
            if (Path.GetFileName(directory).StartsWith(".", StringComparison.Ordinal)) continue;

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (keep.Contains(Path.GetFileName(file))) continue;
                if (File.GetLastWriteTimeUtc(file) >= olderThan) continue;

                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return removed;
    }

    internal static void ValidateId(string sha256)
    {
        if (sha256.Length != 64 || sha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException(
                $"Object id '{sha256}' is not a lowercase SHA-256 hex digest.", nameof(sha256));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The temporary becomes staging garbage and is reclaimed by the next sweep.
        }
    }

    AgentObjectDescriptor IAgentObjectStore.Ingest(Stream content)
    {
        var ingested = Ingest(content);
        return new AgentObjectDescriptor(ingested.Sha256, ingested.Size);
    }
}

/// <summary>Maintenance-only reclamation for the object store; deliberately absent from the
/// commit-path <see cref="IAgentObjectStore"/> so garbage collection can never masquerade as a
/// write-path operation.</summary>
internal interface IObjectReclaimer
{
    /// <summary>Deletes unreferenced objects last written before the grace cutoff.</summary>
    int DeleteExcept(IReadOnlyCollection<string> liveSha256, DateTimeOffset olderThan);
}
