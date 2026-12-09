using OrbisExtract.Core;
using OrbisExtract.Core.IO;

namespace OrbisExtract.Tests;

public sealed class WindowedReadStreamTests
{
    private const int Block = 64 * 1024;

    private static byte[] Data(int length, int seed = 3)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static WindowedReadStreamOptions Small(int blocks = 4, long prefetch = 0) =>
        new() { BlockSize = Block, CacheBlocks = blocks, PrefetchBytes = prefetch };

    [Fact]
    public void SequentialReadReturnsSourceBytesAndReportsLength()
    {
        var data = Data(10 * Block + 123);
        using var source = new CountingStream(data);
        using var stream = new WindowedReadStream(source, default, Small(prefetch: 2 * Block));
        Assert.Equal(data.Length, stream.Length);
        using var copy = new MemoryStream();
        stream.CopyTo(copy, 7777);
        Assert.Equal(data, copy.ToArray());
        Assert.Equal(data.Length, stream.Position);
        Assert.Equal(0, stream.Read(new byte[10]));
        var stats = stream.GetStatistics();
        Assert.Equal(data.Length, stats.BytesDownloaded);
        Assert.Equal(11, stats.Requests);
        Assert.True(stats.PrefetchIssued > 0);
    }

    [Fact]
    public async Task RandomSeeksKeepCachedBlocksAndMatchSource()
    {
        var data = Data(16 * Block);
        using var source = new CountingStream(data);
        using var stream = new WindowedReadStream(source, default, Small(blocks: 4));
        var buffer = new byte[100];
        foreach (var offset in new long[] { 5 * Block + 7, 1 * Block, 5 * Block + 900, 1 * Block + 4, 5 * Block })
        {
            stream.Position = offset;
            await stream.ReadExactlyAsync(buffer);
            Assert.Equal(data.AsSpan((int)offset, 100).ToArray(), buffer);
        }
        var stats = stream.GetStatistics();
        Assert.Equal(2, stats.CacheMisses);
        Assert.Equal(3, stats.CacheHits);
        Assert.Equal(2, stream.GetStatistics().Requests);
    }

    [Fact]
    public void ReadsSpanningBlockBoundariesAreAssembledFromBothBlocks()
    {
        var data = Data(4 * Block);
        using var stream = new WindowedReadStream(new MemoryStream(data), default, Small());
        stream.Position = Block - 10;
        var buffer = new byte[Block + 20];
        Assert.Equal(buffer.Length, stream.Read(buffer));
        Assert.Equal(data.AsSpan(Block - 10, Block + 20).ToArray(), buffer);
    }

    [Fact]
    public void EvictsLeastRecentlyUsedBlockAndNeverExceedsCapacity()
    {
        var data = Data(8 * Block);
        using var source = new CountingStream(data);
        using var stream = new WindowedReadStream(source, default, Small(blocks: 2));
        var one = new byte[1];
        void At(int block) { stream.Position = (long)block * Block; stream.ReadExactly(one); }
        At(0); At(1); At(0); At(2); // evicts block 1 (least recently used)
        At(0);                       // still cached
        Assert.Equal(3, stream.GetStatistics().Requests);
        At(1);                       // must be fetched again
        Assert.Equal(4, stream.GetStatistics().Requests);
        var stats = stream.GetStatistics();
        Assert.Equal(2, stats.Evictions);
        Assert.True(stats.PeakBufferedBytes <= 2 * Block);
        Assert.True(stream.ResidentBytes <= 2 * Block);
    }

    [Fact]
    public void HandlesPartialReadsFromTheSourceAndEndOfStream()
    {
        var data = Data(3 * Block + 5);
        using var stream = new WindowedReadStream(new TrickleStream(data), default, Small());
        stream.Position = 3 * Block;
        var tail = new byte[100];
        Assert.Equal(5, stream.Read(tail));
        Assert.Equal(data.AsSpan(3 * Block).ToArray(), tail[..5]);
        Assert.Equal(0, stream.Read(tail));
        stream.Position = data.Length + 10;
        Assert.Equal(0, stream.Read(tail));
        Assert.Throws<IOException>(() => stream.Seek(-1, SeekOrigin.Begin));
    }

    [Fact]
    public async Task CancellationStopsAPendingReadWithoutCorruptingLaterReads()
    {
        var data = Data(4 * Block);
        var gate = new SemaphoreSlim(0);
        using var source = new GatedStream(data, gate);
        using var stream = new WindowedReadStream(source, default, Small());
        using var cancel = new CancellationTokenSource();
        var pending = stream.ReadAsync(new byte[10], cancel.Token).AsTask();
        await Task.Delay(50);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        gate.Release(100);
        stream.Position = 0;
        var buffer = new byte[10];
        await stream.ReadExactlyAsync(buffer);
        Assert.Equal(data[..10], buffer);
    }

    [Fact]
    public void ConstructorTokenCancelsReads()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        using var stream = new WindowedReadStream(new GatedStream(Data(Block), new SemaphoreSlim(0)), cancel.Token, Small());
        Assert.ThrowsAny<OperationCanceledException>(() => stream.Read(new byte[1]));
    }

    [Fact]
    public void DoesNotOwnTheSourceUnlessConfigured()
    {
        var shared = new MemoryStream(Data(Block));
        new WindowedReadStream(shared, default, Small()).Dispose();
        Assert.True(shared.CanRead);
        new WindowedReadStream(shared, default, Small() with { OwnsSource = true }).Dispose();
        Assert.False(shared.CanRead);
    }

    [Fact]
    public async Task MemoryStaysBoundedForASourceMuchLargerThanTheCache()
    {
        // 64 MiB of generated content with only 4 × 64 KiB resident.
        const long length = 64L * 1024 * 1024;
        using var stream = new WindowedReadStream(new SyntheticStream(length), default, Small(blocks: 4, prefetch: 2 * Block));
        var buffer = new byte[256 * 1024];
        long total = 0, checksum = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            for (int i = 0; i < read; i += 4096) checksum += buffer[i];
            total += read;
        }
        Assert.Equal(length, total);
        Assert.True(stream.GetStatistics().PeakBufferedBytes <= 4L * Block + 2L * Block,
            $"peak {stream.GetStatistics().PeakBufferedBytes}");
    }

    [Fact]
    public async Task ConcurrentPositionalReadsShareOneFetchPerBlock()
    {
        var data = Data(8 * Block);
        using var source = new CountingStream(data) { Delay = TimeSpan.FromMilliseconds(30) };
        using var stream = new WindowedReadStream(source, default, Small(blocks: 8));
        var reads = Enumerable.Range(0, 32).Select(i => Task.Run(async () =>
        {
            long offset = (i % 4) * (long)Block + i;
            var buffer = new byte[1000];
            Assert.Equal(1000, await stream.ReadAtAsync(offset, buffer));
            Assert.Equal(data.AsSpan((int)offset, 1000).ToArray(), buffer);
        }));
        await Task.WhenAll(reads);
        var stats = stream.GetStatistics();
        Assert.Equal(4, stats.Requests);
        // Every other read either joined an in-flight fetch or hit the cache; the split depends
        // on thread scheduling, but no read issued a second fetch.
        Assert.Equal(28, stats.CacheHits + stats.DeduplicatedRequests);
    }

    [Fact]
    public void SequentialAccessPrefetchesAndRandomAccessCancelsSpeculation()
    {
        var data = Data(64 * Block);
        using var source = new CountingStream(data);
        var options = new WindowedReadStreamOptions { BlockSize = Block, CacheBlocks = 16, PrefetchBytes = 8L * Block };
        using var stream = new WindowedReadStream(source, default, options);
        var buffer = new byte[Block];
        for (int i = 0; i < 6; i++) stream.ReadExactly(buffer);
        SpinWait.SpinUntil(() => stream.GetStatistics().OutstandingRequests == 0, 2000);
        var sequential = stream.GetStatistics();
        Assert.True(sequential.PrefetchUsed >= 4, sequential.ToString());
        Assert.True(sequential.CacheHits + sequential.DeduplicatedRequests >= 4, sequential.ToString());

        var random = new Random(5);
        for (int i = 0; i < 40; i++)
        {
            stream.Position = (long)random.Next(0, 64) * Block + 17;
            stream.ReadExactly(buffer.AsSpan(0, 10));
        }
        var after = stream.GetStatistics();
        // Random access must not keep issuing read-ahead for every read.
        Assert.True(after.PrefetchIssued - sequential.PrefetchIssued < 20, $"issued {after.PrefetchIssued}");
    }

    [Fact]
    public void RandomReadsUseSmallBlocksWhileSequentialReadsUseLargeBlocks()
    {
        const int large = 1024 * 1024, smallBlock = 64 * 1024;
        var data = Data(32 * large);
        using var source = new CountingStream(data);
        var options = new WindowedReadStreamOptions
        {
            BlockSize = large, CacheBlocks = 4, PrefetchBytes = 0,
            RandomAccessBlockSize = smallBlock, RandomAccessCacheBlocks = 8,
        };
        using var stream = new WindowedReadStream(source, default, options);
        var random = new Random(4);
        var buffer = new byte[4096];
        for (int i = 0; i < 50; i++)
        {
            long offset = (long)random.Next(0, 32) * large + random.Next(0, large - buffer.Length);
            Assert.Equal(buffer.Length, stream.ReadAt(offset, buffer));
            Assert.Equal(data.AsSpan((int)offset, buffer.Length).ToArray(), buffer);
        }
        var randomStats = stream.GetStatistics();
        // Isolated reads fetched small blocks, not 1 MiB blocks.
        Assert.True(randomStats.BytesDownloaded <= 50L * 2 * smallBlock, $"downloaded {randomStats.BytesDownloaded}");

        stream.Position = 5L * large;
        var chunk = new byte[256 * 1024];
        for (int i = 0; i < 16; i++) stream.ReadExactly(chunk);
        var sequential = stream.GetStatistics();
        long requests = sequential.Requests - randomStats.Requests;
        // 4 MiB read sequentially: one small fetch before promotion, then about four large blocks.
        Assert.InRange(requests, 4, 7);
        stream.Position = 5L * large;
        var verify = new byte[4 * large];
        stream.ReadExactly(verify);
        Assert.Equal(data.AsSpan(5 * large, 4 * large).ToArray(), verify);
    }

    [Fact]
    public void SharedBudgetLimitsTwoCachesTogether()
    {
        var budget = new MemoryBudget(3L * Block);
        using var first = new WindowedReadStream(new MemoryStream(Data(16 * Block)), default, Small(blocks: 8) with { Budget = budget });
        using var second = new WindowedReadStream(new MemoryStream(Data(16 * Block, 9)), default, Small(blocks: 8) with { Budget = budget });
        var one = new byte[1];
        for (int i = 0; i < 16; i++)
        {
            first.Position = (long)i * Block; first.ReadExactly(one);
            second.Position = (long)i * Block; second.ReadExactly(one);
        }
        Assert.True(first.ResidentBytes + second.ResidentBytes <= 3L * Block + Block);
        Assert.True(budget.Used <= 3L * Block + Block);
        first.Dispose();
        second.Dispose();
        Assert.Equal(0, budget.Used);
    }

    internal sealed class CountingStream(byte[] data) : MemoryStream(data, writable: false)
    {
        private int reads;
        public int Reads => Volatile.Read(ref reads);
        public TimeSpan Delay { get; init; }
        private long lastPosition = -1;
        public override int Read(byte[] buffer, int offset, int count) { Before(); int n = base.Read(buffer, offset, count); lastPosition = Position; return n; }
        public override int Read(Span<byte> buffer)
        {
            var temp = new byte[buffer.Length];
            int n = Read(temp, 0, temp.Length);
            temp.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Delay > TimeSpan.Zero) Thread.Sleep(Delay);
            return ValueTask.FromResult(Read(buffer.Span));
        }
        // Counts each seek+read sequence as one source request.
        private void Before() { if (Position != lastPosition) Interlocked.Increment(ref reads); }
    }

    private sealed class TrickleStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1000));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1000)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));
    }

    private sealed class GatedStream(byte[] data, SemaphoreSlim gate) : MemoryStream(data, writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(cancellationToken);
            return base.Read(buffer.Span);
        }
    }

    internal sealed class SyntheticStream(long length) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => position = value; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = (int)Math.Max(0, Math.Min(count, length - position));
            for (int i = 0; i < n; i++) buffer[offset + i] = (byte)((position + i) * 31 >> 3);
            position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => position = origin switch
        {
            SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
