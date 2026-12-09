namespace OrbisExtract.Core.IO;

/// <summary>
/// Routes reads between two block caches over one source. Sequential streams (and blocks
/// already resident) use large blocks with read-ahead; isolated random reads use small blocks,
/// so a 64 KiB random read costs one small fetch instead of a whole large block. A random read
/// that is continued sequentially is promoted to the large cache on its next access.
/// </summary>
public sealed class AdaptiveBlockCache : IPositionalReader, ISourceStatisticsProvider, IDisposable
{
    private struct Cursor { public long End; public long Stamp; public int Run; public bool Active; }
    private const int PromoteAfter = 1;

    private readonly IRangeFetcher fetcher;
    private readonly BlockCache large;
    private readonly BlockCache? small;
    private readonly Cursor[] cursors;
    private readonly object gate = new();
    private long stamp;
    private readonly int smallBlockSize;

    public AdaptiveBlockCache(IRangeFetcher fetcher, BlockCacheOptions largeOptions, BlockCacheOptions? smallOptions)
    {
        this.fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
        Statistics = new SourceStatistics();
        large = new BlockCache(fetcher, largeOptions, Statistics, ownsFetcher: false);
        if (smallOptions is not null && smallOptions.BlockSize < largeOptions.BlockSize)
            small = new BlockCache(fetcher, smallOptions with { PrefetchBytes = 0 }, Statistics, ownsFetcher: false);
        cursors = new Cursor[largeOptions.TrackedStreams];
        smallBlockSize = smallOptions?.BlockSize ?? 0;
        Length = fetcher.Length;
        BlockSize = largeOptions.BlockSize;
    }

    public long Length { get; }
    public int BlockSize { get; }
    public SourceStatistics Statistics { get; }
    public SourceStatisticsSnapshot GetStatistics() => Statistics.Snapshot();
    public long ResidentBytes => large.ResidentBytes + (small?.ResidentBytes ?? 0);

    private BlockCache Route(long position, int length)
    {
        if (small is null) return large;
        long index = position / BlockSize;
        long slack = smallBlockSize;
        bool sequential = false;
        lock (gate)
        {
            stamp++;
            int oldest = 0, match = -1;
            for (int i = 0; i < cursors.Length; i++)
            {
                ref var c = ref cursors[i];
                // Contiguous (or nearly contiguous) with where a tracked stream left off.
                if (c.Active && position >= c.End - slack && position <= c.End + slack)
                {
                    match = i;
                    break;
                }
                if (!c.Active || c.Stamp < cursors[oldest].Stamp) oldest = i;
            }
            if (match >= 0)
            {
                ref var c = ref cursors[match];
                c.Run++;
                c.End = Math.Max(c.End, position + length);
                c.Stamp = stamp;
                sequential = c.Run >= PromoteAfter;
            }
            else cursors[oldest] = new Cursor { Active = true, End = position + length, Stamp = stamp };
        }
        // A read spanning several small blocks is itself a sequential transfer.
        return sequential || length >= 2L * smallBlockSize || large.IsResident(index) ? large : small;
    }

    public int ReadAt(long position, Span<byte> buffer, CancellationToken cancellationToken = default)
    {
        int total = 0;
        while (buffer.Length > 0 && position < Length)
        {
            int chunk = (int)Math.Min(buffer.Length, BlockSize - position % BlockSize);
            int read = Route(position, chunk).ReadAt(position, buffer[..chunk], cancellationToken);
            if (read == 0) break;
            total += read;
            position += read;
            buffer = buffer[read..];
        }
        return total;
    }

    public async ValueTask<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int total = 0;
        while (buffer.Length > 0 && position < Length)
        {
            int chunk = (int)Math.Min(buffer.Length, BlockSize - position % BlockSize);
            int read = await Route(position, chunk).ReadAtAsync(position, buffer[..chunk], cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            position += read;
            buffer = buffer[read..];
        }
        return total;
    }

    public void Dispose()
    {
        large.Dispose();
        small?.Dispose();
        fetcher.Dispose();
    }
}
