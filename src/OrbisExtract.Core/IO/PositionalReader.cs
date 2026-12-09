using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace OrbisExtract.Core.IO;

/// <summary>
/// A thread-safe, random-access byte source. Implementations must not share a
/// mutable position between callers: every read names its own offset.
/// </summary>
public interface IPositionalReader
{
    long Length { get; }

    /// <summary>
    /// Reads up to <paramref name="buffer"/>.Length bytes starting at <paramref name="position"/>.
    /// Returns fewer bytes only at the end of the source; returns 0 at or past the end.
    /// Safe to call concurrently from several threads.
    /// </summary>
    int ReadAt(long position, Span<byte> buffer, CancellationToken cancellationToken = default);

    ValueTask<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken = default);
}

/// <summary>Exposes transport and cache counters for progress reporting.</summary>
public interface ISourceStatisticsProvider
{
    SourceStatisticsSnapshot GetStatistics();
}

/// <summary>
/// Fetches byte ranges from an underlying (possibly high-latency) source. The block
/// cache never asks for more than <see cref="MaxConcurrency"/> ranges at once.
/// </summary>
public interface IRangeFetcher : IDisposable
{
    long Length { get; }
    int MaxConcurrency { get; }

    /// <summary>
    /// Fills <paramref name="destination"/> from <paramref name="offset"/>. Returns the number of
    /// bytes written; less than the buffer length only when the source ends.
    /// </summary>
    ValueTask<int> FetchAsync(long offset, Memory<byte> destination, SourceStatistics statistics, CancellationToken cancellationToken);
}

/// <summary>Thread-safe counters shared by caches and fetchers.</summary>
public sealed class SourceStatistics
{
    internal long CacheHits, CacheMisses, Evictions, BytesFetched, Requests, Retries, Outstanding,
        PrefetchIssued, PrefetchUsed, PrefetchWasted, PrefetchCancelled, Deduplicated, LatencyTicks, Failures,
        PeakBufferedBytes, BufferedBytes;
    private readonly long started = Stopwatch.GetTimestamp();

    public void AddRetry() => Interlocked.Increment(ref Retries);
    public void AddFailure() => Interlocked.Increment(ref Failures);

    public void RecordRequest(long bytes, long elapsedTicks)
    {
        Interlocked.Increment(ref Requests);
        Interlocked.Add(ref BytesFetched, bytes);
        Interlocked.Add(ref LatencyTicks, elapsedTicks);
    }

    internal void AddBuffered(long delta)
    {
        var value = Interlocked.Add(ref BufferedBytes, delta);
        long peak;
        while (value > (peak = Volatile.Read(ref PeakBufferedBytes)) &&
               Interlocked.CompareExchange(ref PeakBufferedBytes, value, peak) != peak) { }
    }

    public SourceStatisticsSnapshot Snapshot()
    {
        long requests = Volatile.Read(ref Requests);
        return new SourceStatisticsSnapshot(
            Volatile.Read(ref CacheHits), Volatile.Read(ref CacheMisses), Volatile.Read(ref Evictions),
            Volatile.Read(ref BytesFetched), requests, Volatile.Read(ref Retries), Volatile.Read(ref Outstanding),
            Volatile.Read(ref PrefetchIssued), Volatile.Read(ref PrefetchUsed), Volatile.Read(ref PrefetchWasted),
            Volatile.Read(ref PrefetchCancelled), Volatile.Read(ref Deduplicated), Volatile.Read(ref Failures),
            requests == 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)Volatile.Read(ref LatencyTicks) / Stopwatch.Frequency / requests),
            Volatile.Read(ref BufferedBytes), Volatile.Read(ref PeakBufferedBytes),
            Stopwatch.GetElapsedTime(started));
    }
}

public sealed record SourceStatisticsSnapshot(
    long CacheHits, long CacheMisses, long Evictions, long BytesDownloaded, long Requests, long Retries,
    long OutstandingRequests, long PrefetchIssued, long PrefetchUsed, long PrefetchWasted, long PrefetchCancelled,
    long DeduplicatedRequests, long Failures, TimeSpan AverageLatency, long BufferedBytes, long PeakBufferedBytes,
    TimeSpan Elapsed)
{
    public double CacheHitRate => CacheHits + CacheMisses == 0 ? 0 : (double)CacheHits / (CacheHits + CacheMisses);
    public double AverageThroughput => Elapsed.TotalSeconds <= 0 ? 0 : BytesDownloaded / Elapsed.TotalSeconds;
}

/// <summary>
/// Global byte budget shared by several caches (for example one per package in a batch).
/// Reservations never block: callers either get bytes or fall back to reuse/eviction.
/// </summary>
public sealed class MemoryBudget(long limitBytes)
{
    private long used;
    public long Limit { get; } = limitBytes > 0 ? limitBytes : throw new ArgumentOutOfRangeException(nameof(limitBytes));
    public long Used => Volatile.Read(ref used);

    public bool TryReserve(long bytes)
    {
        while (true)
        {
            long current = Volatile.Read(ref used);
            if (current + bytes > Limit) return false;
            if (Interlocked.CompareExchange(ref used, current + bytes, current) == current) return true;
        }
    }

    /// <summary>Reserves even when over budget; used only for the minimum progress guarantee.</summary>
    public void ForceReserve(long bytes) => Interlocked.Add(ref used, bytes);
    public void Release(long bytes) => Interlocked.Add(ref used, -bytes);
}

/// <summary>Serializes seek+read on a shared stream. Correct but without parallel I/O.</summary>
public sealed class StreamRangeFetcher : IRangeFetcher
{
    private readonly Stream stream;
    private readonly bool leaveOpen;
    private readonly SemaphoreSlim gate = new(1, 1);

    public StreamRangeFetcher(Stream stream, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("The source must be readable and seekable.", nameof(stream));
        this.stream = stream;
        this.leaveOpen = leaveOpen;
        Length = stream.Length;
    }

    public long Length { get; }
    public int MaxConcurrency => 1;

    public async ValueTask<int> FetchAsync(long offset, Memory<byte> destination, SourceStatistics statistics, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        int total = 0;
        try
        {
            if (stream.Position != offset) stream.Seek(offset, SeekOrigin.Begin);
            while (total < destination.Length)
            {
                int read = await stream.ReadAsync(destination[total..], cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
        }
        finally
        {
            gate.Release();
        }
        statistics.RecordRequest(total, Stopwatch.GetTimestamp() - started);
        return total;
    }

    public void Dispose()
    {
        if (!leaveOpen) stream.Dispose();
        gate.Dispose();
    }
}

/// <summary>Positional reads with an OS file handle (pread); fully concurrent.</summary>
public sealed class FileHandleReader : IPositionalReader
{
    private readonly SafeFileHandle handle;
    public FileHandleReader(SafeFileHandle handle, long length) { this.handle = handle; Length = length; }
    public long Length { get; }

    public int ReadAt(long position, Span<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (position >= Length) return 0;
        if (buffer.Length > Length - position) buffer = buffer[..(int)(Length - position)];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = RandomAccess.Read(handle, buffer[total..], position + total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    public ValueTask<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ReadAt(position, buffer.Span, cancellationToken));
}

/// <summary>Makes any seekable stream safe for concurrent positional reads by serializing access.</summary>
public sealed class LockedStreamReader(Stream stream) : IPositionalReader
{
    private readonly object sync = new();
    public long Length { get; } = stream.Length;

    public int ReadAt(long position, Span<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (position >= Length) return 0;
        if (buffer.Length > Length - position) buffer = buffer[..(int)(Length - position)];
        lock (sync)
        {
            if (stream.Position != position) stream.Seek(position, SeekOrigin.Begin);
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer[total..]);
                if (read == 0) break;
                total += read;
            }
            return total;
        }
    }

    public ValueTask<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ReadAt(position, buffer.Span, cancellationToken));
}

public static class PositionalReader
{
    /// <summary>
    /// Chooses the safest concurrent reader for a stream. Returns whether reads may proceed
    /// in parallel (true) or are serialized by a lock (false).
    /// </summary>
    public static IPositionalReader Create(Stream stream, out bool parallelIo)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream is IPositionalReader positional)
        {
            parallelIo = true;
            return positional;
        }
        // Android document providers can expose unusual descriptors; keep them on
        // the serialized path and use pread only for ordinary desktop files.
        if (!OperatingSystem.IsAndroid() && stream is FileStream file && stream.GetType() == typeof(FileStream))
        {
            parallelIo = true;
            return new FileHandleReader(file.SafeFileHandle, file.Length);
        }
        parallelIo = false;
        return new LockedStreamReader(stream);
    }
}
