using OrbisExtract.Core.IO;

namespace OrbisExtract.Core;

public sealed record WindowedReadStreamOptions
{
    public int BlockSize { get; init; } = BlockCacheOptions.DefaultBlockSize;
    public int CacheBlocks { get; init; } = 8;
    /// <summary>Read-ahead for sequential access. A single worker still overlaps I/O with decryption.</summary>
    public long PrefetchBytes { get; init; } = 2L * BlockCacheOptions.DefaultBlockSize;
    public int Workers { get; init; } = 1;
    /// <summary>When false (default) disposing this stream leaves the source open.</summary>
    public bool OwnsSource { get; init; }
    public MemoryBudget? Budget { get; init; }
    /// <summary>
    /// Block size used for isolated random reads (0 disables). Keeps random access from
    /// fetching whole large blocks; sequential access still uses <see cref="BlockSize"/>.
    /// </summary>
    public int RandomAccessBlockSize { get; init; } = 256 * 1024;
    /// <summary>Capacity of the random-access cache in blocks.</summary>
    public int RandomAccessCacheBlocks { get; init; } = 16;

    internal BlockCacheOptions ToCacheOptions() => new()
    {
        BlockSize = BlockSize,
        CapacityBlocks = CacheBlocks,
        PrefetchBytes = PrefetchBytes,
        Workers = Workers,
        Budget = Budget,
    };

    internal BlockCacheOptions? ToRandomCacheOptions() => RandomAccessBlockSize <= 0 || RandomAccessBlockSize >= BlockSize ? null : new()
    {
        BlockSize = RandomAccessBlockSize,
        CapacityBlocks = RandomAccessCacheBlocks,
        PrefetchBytes = 0,
        Workers = Workers,
        Budget = Budget,
    };
}

/// <summary>
/// Seekable read-only stream backed by a bounded, aligned LRU block cache. Replaces a plain
/// <see cref="BufferedStream"/> for high-latency sources (SAF/RSAF documents, HTTP ranges):
/// cached blocks survive non-sequential seeks, sequential reads are prefetched, and memory never
/// grows with the package size. Also implements <see cref="IPositionalReader"/>, so extraction
/// workers can read concurrently without sharing <see cref="Position"/>.
/// </summary>
public sealed class WindowedReadStream : Stream, IPositionalReader, ISourceStatisticsProvider
{
    private readonly AdaptiveBlockCache cache;
    private readonly CancellationToken token;
    private long position;
    private bool disposed;

    public WindowedReadStream(Stream source, CancellationToken token = default, WindowedReadStreamOptions? options = null)
        : this(new StreamRangeFetcher(source, leaveOpen: !(options?.OwnsSource ?? false)), token, options)
    {
    }

    public WindowedReadStream(IRangeFetcher fetcher, CancellationToken token = default, WindowedReadStreamOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fetcher);
        options ??= new WindowedReadStreamOptions();
        cache = new AdaptiveBlockCache(fetcher, options.ToCacheOptions(), options.ToRandomCacheOptions());
        this.token = token;
        SourceInfo = (fetcher as OrbisExtract.Core.Remote.HttpRangeFetcher)?.Info;
    }

    public SourceStatistics Statistics => cache.Statistics;
    /// <summary>Validators of a remote source (redacted URL, ETag, Last-Modified), when remote.</summary>
    public OrbisExtract.Core.Remote.RemoteObjectInfo? SourceInfo { get; }
    public SourceStatisticsSnapshot GetStatistics() => cache.GetStatistics();
    public long ResidentBytes => cache.ResidentBytes;
    public int BlockSize => cache.BlockSize;

    public override bool CanRead => !disposed;
    public override bool CanSeek => !disposed;
    public override bool CanWrite => false;
    public override long Length => cache.Length;

    public override long Position
    {
        get => position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int read = cache.ReadAt(position, buffer, token);
        position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var linked = Link(cancellationToken, out var effective);
        int read = await cache.ReadAtAsync(position, buffer, effective).ConfigureAwait(false);
        position += read;
        return read;
    }

    public int ReadAt(long offset, Span<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var linked = Link(cancellationToken, out var effective);
        return cache.ReadAt(offset, buffer, effective);
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return ReadAtCoreAsync(offset, buffer, cancellationToken);
    }

    private async ValueTask<int> ReadAtCoreAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var linked = Link(cancellationToken, out var effective);
        return await cache.ReadAtAsync(offset, buffer, effective).ConfigureAwait(false);
    }

    private CancellationTokenSource? Link(CancellationToken other, out CancellationToken effective)
    {
        if (!other.CanBeCanceled || other == token) { effective = token; return null; }
        if (!token.CanBeCanceled) { effective = other; return null; }
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token, other);
        effective = linked.Token;
        return linked;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long next = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (next < 0) throw new IOException("Seek before the beginning of the stream.");
        // Seeking past the end is allowed by Stream; reads there return 0.
        return position = next;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            cache.Dispose();
        }
        base.Dispose(disposing);
    }
}
