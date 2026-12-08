using Ludarium.Domain;

namespace Ludarium.Application;

/// <summary>Where a hash-backlog run stopped and what it did.</summary>
/// <param name="Cursor">The id of the last artifact considered; the next run continues after it.</param>
/// <param name="Finished">True when no unhashed artifact remained after the cursor.</param>
public sealed record HashBacklogResult(int Hashed, int Skipped, long Bytes, Guid Cursor, bool Finished);

/// <summary>
/// Gives present artifacts that a Quick scan never hashed their SHA-256 (and, under the
/// catalog-compatible policy, SHA-1 and CRC32) identity, without rescanning anything else.
/// </summary>
/// <remarks>
/// <para>Work is bounded three ways so a multi-terabyte backlog never monopolises the server: a time
/// budget per run (the job re-enqueues itself from its cursor, which lets a waiting scan run in
/// between), a byte-rate cap, and a check before every file that the caller still wants it to run.</para>
/// <para>Source files are only read. A file whose size differs from its record is skipped, since it changed
/// since the last scan and that scan's successor must classify it first. A file that is gone is skipped
/// as well; Missing reconciliation belongs to scans.</para>
/// </remarks>
public sealed class HashBacklogRunner(ILudariumStore store, IReadOnlyLibraryFileSystem files, TimeProvider clock)
{
    private const int BatchSize = 200;

    public async Task<HashBacklogResult> RunAsync(Guid after, TimeSpan budget, long bytesPerSecond,
        Func<bool> keepRunning, Func<int, Task> progress, CancellationToken cancellationToken)
    {
        var started = clock.GetTimestamp();
        var libraries = (await store.ListLibrariesAsync(cancellationToken)).ToDictionary(root => root.Id);
        var limiter = new ByteRateLimiter(bytesPerSecond, clock);
        int hashed = 0, skipped = 0;
        long bytes = 0;
        var cursor = after;
        while (true)
        {
            var batch = await store.ListUnhashedArtifactsAsync(cursor, BatchSize, cancellationToken);
            if (batch.Count == 0) return new(hashed, skipped, bytes, cursor, true);
            foreach (var artifact in batch)
            {
                if (clock.GetElapsedTime(started) >= budget || !keepRunning())
                    return new(hashed, skipped, bytes, cursor, false);
                cursor = artifact.Id;
                if (!libraries.TryGetValue(artifact.LibraryId, out var root) || !root.Enabled) { skipped++; continue; }
                var hashes = await TryHashAsync(root, artifact, limiter, cancellationToken);
                if (hashes is null) { skipped++; continue; }
                var content = new ContentBlob(Guid.NewGuid(), artifact.Size, hashes.Sha256,
                    hashes.Sha1.Length == 0 ? null : hashes.Sha1, hashes.Crc32.Length == 0 ? null : hashes.Crc32, clock.GetUtcNow());
                var evidence = new Evidence("content.sha256", hashes.Sha256, "hash-backlog", "1", Confidence.Deterministic, clock.GetUtcNow());
                await store.UpsertArtifactAsync(artifact with { ContentBlobId = content.Id, Sha256 = hashes.Sha256, Version = artifact.Version + 1 },
                    content, [evidence], cancellationToken);
                hashed++;
                bytes += artifact.Size;
                await progress(hashed + skipped);
            }
        }
    }

    private async Task<HashResult?> TryHashAsync(LibraryRoot root, Artifact artifact, ByteRateLimiter limiter, CancellationToken cancellationToken)
    {
        try
        {
            await using var source = await files.OpenReadAsync(root, artifact.RelativePath, cancellationToken);
            if (source.CanSeek && source.Length != artifact.Size) return null;
            await using var stream = new RateLimitedReadStream(source, limiter);
            var hashes = await ArtifactAnalysis.HashAsync(stream, root.HashPolicy == HashPolicy.CatalogCompatible, cancellationToken);
            return hashes.BytesRead == artifact.Size ? hashes : null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A token bucket over bytes per second; a rate of 0 or less means unlimited.</summary>
public sealed class ByteRateLimiter(long bytesPerSecond, TimeProvider clock)
{
    private readonly long started = clock.GetTimestamp();
    private long consumed;

    public async ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        if (bytesPerSecond <= 0) return;
        consumed += bytes;
        var due = TimeSpan.FromSeconds((double)consumed / bytesPerSecond);
        var ahead = due - clock.GetElapsedTime(started);
        if (ahead > TimeSpan.Zero) await Task.Delay(ahead, clock, cancellationToken);
    }
}

/// <summary>
/// A read-only pass-through stream that paces reads through a <see cref="ByteRateLimiter"/>. It does
/// not own the inner stream; the caller disposes that.
/// </summary>
public sealed class RateLimitedReadStream(Stream inner, ByteRateLimiter limiter) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        if (read > 0) await limiter.WaitAsync(read, cancellationToken);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read asynchronously.");
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

}
