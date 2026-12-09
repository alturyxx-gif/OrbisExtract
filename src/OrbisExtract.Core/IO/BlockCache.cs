namespace OrbisExtract.Core.IO;

public sealed record BlockCacheOptions
{
    public const int DefaultBlockSize = 4 * 1024 * 1024;

    /// <summary>Aligned block size in bytes.</summary>
    public int BlockSize { get; init; } = DefaultBlockSize;

    /// <summary>Resident blocks (cached plus in flight). Default 8 × 4 MiB = 32 MiB.</summary>
    public int CapacityBlocks { get; init; } = 8;

    /// <summary>Concurrent fetches. Capped by the fetcher's own limit.</summary>
    public int Workers { get; init; } = 1;

    /// <summary>Maximum speculative read-ahead, in bytes. 0 disables prefetching.</summary>
    public long PrefetchBytes { get; init; } = 2L * DefaultBlockSize;

    /// <summary>Optional budget shared with other caches.</summary>
    public MemoryBudget? Budget { get; init; }

    /// <summary>Number of independent sequential streams tracked for read-ahead.</summary>
    public int TrackedStreams { get; init; } = 8;

    internal void Validate()
    {
        if (BlockSize < 4096 || (BlockSize & (BlockSize - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(BlockSize), "Block size must be a power of two of at least 4 KiB.");
        if (CapacityBlocks < 1) throw new ArgumentOutOfRangeException(nameof(CapacityBlocks));
        if (Workers < 1) throw new ArgumentOutOfRangeException(nameof(Workers));
        if (PrefetchBytes < 0) throw new ArgumentOutOfRangeException(nameof(PrefetchBytes));
        if (TrackedStreams < 1) throw new ArgumentOutOfRangeException(nameof(TrackedStreams));
    }
}

/// <summary>
/// Thread-safe block cache over an <see cref="IRangeFetcher"/>.
/// <list type="bullet">
/// <item>Aligned blocks with least-recently-used eviction; cached blocks survive random seeks.</item>
/// <item>Concurrent requests for one block share a single fetch.</item>
/// <item>A fixed set of workers serves demand reads before speculative prefetches.</item>
/// <item>Sequential streams trigger an adaptive read-ahead window; abandoned windows are cancelled.</item>
/// <item>Memory is bounded by capacity plus at most one overflow block per concurrent reader.</item>
/// </list>
/// </summary>
public sealed class BlockCache : IPositionalReader, ISourceStatisticsProvider, IDisposable
{
    private sealed class Block(long index)
    {
        public readonly long Index = index;
        public byte[]? Buffer;
        public int Length;
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Pins;
        public bool Speculative, Used, Completed, Overflow, Started, Removed, Finished;
        public CancellationTokenSource? Cancel;
        public LinkedListNode<Block>? LruNode, QueueNode;
    }

    private struct Cursor { public long Last; public int Window; public long Stamp; public bool Active; }

    private readonly IRangeFetcher fetcher;
    private readonly BlockCacheOptions options;
    private readonly object gate = new();
    private readonly Dictionary<long, Block> blocks = new();
    private readonly LinkedList<Block> lru = new(), demand = new(), prefetch = new();
    private readonly Stack<byte[]> free = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly CancellationTokenSource disposal = new();
    private readonly Cursor[] cursors;
    private readonly Task?[] workers;
    private readonly long blockCount;
    private readonly int maxPrefetchBlocks;
    private int allocated;
    private long stamp;
    private bool disposed;

    private readonly bool ownsFetcher;

    public BlockCache(IRangeFetcher fetcher, BlockCacheOptions? options = null, SourceStatistics? statistics = null, bool ownsFetcher = true)
    {
        Statistics = statistics ?? new SourceStatistics();
        this.ownsFetcher = ownsFetcher;
        this.fetcher = fetcher ?? throw new ArgumentNullException(nameof(fetcher));
        this.options = options ?? new BlockCacheOptions();
        this.options.Validate();
        Length = fetcher.Length;
        if (Length < 0) throw new ArgumentException("Source length is unknown.", nameof(fetcher));
        blockCount = (Length + this.options.BlockSize - 1) / this.options.BlockSize;
        cursors = new Cursor[this.options.TrackedStreams];
        workers = new Task?[Math.Max(1, Math.Min(this.options.Workers, fetcher.MaxConcurrency))];
        // Prefetch must leave room for the block being read, or it would evict its own work.
        maxPrefetchBlocks = (int)Math.Min(this.options.PrefetchBytes / this.options.BlockSize,
            Math.Max(0, this.options.CapacityBlocks - 1));
    }

    public long Length { get; }
    public int BlockSize => options.BlockSize;
    public SourceStatistics Statistics { get; }

    /// <summary>True when the block is cached or being fetched.</summary>
    public bool IsResident(long index)
    {
        lock (gate) return blocks.ContainsKey(index);
    }
    public SourceStatisticsSnapshot GetStatistics() => Statistics.Snapshot();

    /// <summary>Bytes currently held in buffers owned by this cache.</summary>
    public long ResidentBytes { get { lock (gate) return (long)allocated * options.BlockSize; } }

    public int ReadAt(long position, Span<byte> buffer, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        int total = 0;
        while (buffer.Length > 0 && position < Length)
        {
            var block = Acquire(position / options.BlockSize);
            try
            {
                if (!block.Ready.Task.IsCompleted)
                    block.Ready.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
                block.Ready.Task.GetAwaiter().GetResult();
                int copied = Copy(block, position, buffer);
                if (copied == 0) break;
                total += copied;
                position += copied;
                buffer = buffer[copied..];
            }
            finally { Release(block); }
        }
        return total;
    }

    public async ValueTask<int> ReadAtAsync(long position, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        int total = 0;
        while (buffer.Length > 0 && position < Length)
        {
            var block = Acquire(position / options.BlockSize);
            try
            {
                await block.Ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                int copied = Copy(block, position, buffer.Span);
                if (copied == 0) break;
                total += copied;
                position += copied;
                buffer = buffer[copied..];
            }
            finally { Release(block); }
        }
        return total;
    }

    private int Copy(Block block, long position, Span<byte> destination)
    {
        int offset = (int)(position - block.Index * options.BlockSize);
        int count = Math.Min(block.Length - offset, destination.Length);
        if (count <= 0) return 0;
        block.Buffer.AsSpan(offset, count).CopyTo(destination);
        return count;
    }

    private Block Acquire(long index)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (blocks.TryGetValue(index, out var block))
            {
                if (block.Completed)
                {
                    Interlocked.Increment(ref Statistics.CacheHits);
                    if (block.LruNode is not null)
                    {
                        lru.Remove(block.LruNode);
                        lru.AddFirst(block.LruNode);
                    }
                }
                else
                {
                    // Joining an in-flight fetch rather than issuing a duplicate request.
                    Interlocked.Increment(ref Statistics.Deduplicated);
                    Interlocked.Increment(ref Statistics.CacheMisses);
                    if (block.Speculative) Promote(block);
                }
                if (block.Speculative && !block.Used) Interlocked.Increment(ref Statistics.PrefetchUsed);
                block.Speculative = false;
                block.Used = true;
                block.Pins++;
            }
            else
            {
                Interlocked.Increment(ref Statistics.CacheMisses);
                block = new Block(index) { Used = true, Pins = 1 };
                AssignBuffer(block, mandatory: true);
                blocks.Add(index, block);
                Enqueue(block);
            }
            ObserveAccess(index);
            return block;
        }
    }

    private void Release(Block block)
    {
        lock (gate)
        {
            if (--block.Pins > 0) return;
            if (!block.Overflow && !block.Removed) return;
            // Overflow blocks exist only while a reader needs them.
            if (!block.Removed && blocks.TryGetValue(block.Index, out var current) && current == block)
                blocks.Remove(block.Index);
            block.Removed = true;
            if (block.QueueNode is not null)
            {
                block.QueueNode.List!.Remove(block.QueueNode);
                block.QueueNode = null;
                block.Ready.TrySetCanceled();
                ReturnBuffer(block);
            }
            // A running fetch still writes into the buffer; the worker returns it.
            else if (!block.Started || block.Finished) ReturnBuffer(block);
        }
    }

    /// <summary>Must hold the gate. Returns false only for optional (speculative) blocks.</summary>
    private bool AssignBuffer(Block block, bool mandatory)
    {
        if (free.TryPop(out var buffer))
        {
            block.Buffer = buffer;
            return true;
        }
        if (allocated < options.CapacityBlocks && (options.Budget?.TryReserve(options.BlockSize) ?? true))
        {
            allocated++;
            Statistics.AddBuffered(options.BlockSize);
            block.Buffer = GC.AllocateUninitializedArray<byte>(options.BlockSize);
            return true;
        }
        if (EvictOne(out buffer))
        {
            block.Buffer = buffer;
            return true;
        }
        if (!mandatory) return false;
        if (allocated == 0)
        {
            // Guarantee progress even when another cache has taken the whole budget.
            options.Budget?.ForceReserve(options.BlockSize);
            allocated++;
            Statistics.AddBuffered(options.BlockSize);
            block.Buffer = GC.AllocateUninitializedArray<byte>(options.BlockSize);
            return true;
        }
        // Every resident block is pinned or in flight. Use a temporary buffer
        // instead of waiting, which could deadlock concurrent readers.
        block.Overflow = true;
        Statistics.AddBuffered(options.BlockSize);
        block.Buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(options.BlockSize);
        return true;
    }

    private bool EvictOne(out byte[] buffer)
    {
        for (var node = lru.Last; node is not null; node = node.Previous)
        {
            var victim = node.Value;
            if (victim.Pins > 0) continue;
            lru.Remove(node);
            victim.LruNode = null;
            blocks.Remove(victim.Index);
            victim.Removed = true;
            Interlocked.Increment(ref Statistics.Evictions);
            if (victim.Speculative && !victim.Used) Interlocked.Increment(ref Statistics.PrefetchWasted);
            buffer = victim.Buffer!;
            victim.Buffer = null;
            return true;
        }
        buffer = null!;
        return false;
    }

    private void ReturnBuffer(Block block)
    {
        var buffer = block.Buffer;
        block.Buffer = null;
        if (buffer is null) return;
        if (block.Overflow)
        {
            Statistics.AddBuffered(-options.BlockSize);
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        else if (disposed)
        {
            ReleaseAllocation();
        }
        else free.Push(buffer);
    }

    private void ReleaseAllocation()
    {
        allocated--;
        Statistics.AddBuffered(-options.BlockSize);
        options.Budget?.Release(options.BlockSize);
    }

    private void Enqueue(Block block)
    {
        block.QueueNode = block.Speculative ? prefetch.AddLast(block) : demand.AddLast(block);
        EnsureWorkers();
        signal.Release();
    }

    private void Promote(Block block)
    {
        if (block.QueueNode is not null && block.QueueNode.List == prefetch)
        {
            prefetch.Remove(block.QueueNode);
            block.QueueNode = demand.AddFirst(block);
        }
    }

    private void EnsureWorkers()
    {
        // Start workers lazily; a fixed pool bounds task creation.
        int queued = demand.Count + prefetch.Count;
        for (int i = 0; i < workers.Length && queued > 0; i++)
        {
            if (workers[i] is null)
            {
                workers[i] = Task.Run(WorkerLoopAsync);
                queued--;
            }
        }
    }

    private void ObserveAccess(long index)
    {
        if (maxPrefetchBlocks == 0) return;
        stamp++;
        int match = -1, oldest = 0;
        for (int i = 0; i < cursors.Length; i++)
        {
            ref var c = ref cursors[i];
            if (c.Active && index >= c.Last && index <= c.Last + 1)
            {
                match = i;
                break;
            }
            if (!c.Active || c.Stamp < cursors[oldest].Stamp) oldest = i;
        }

        if (match >= 0)
        {
            ref var c = ref cursors[match];
            if (index == c.Last + 1) c.Window = Math.Min(maxPrefetchBlocks, Math.Max(1, c.Window * 2));
            c.Last = index;
            c.Stamp = stamp;
            for (int k = 1; k <= c.Window; k++)
            {
                long next = index + k;
                if (next >= blockCount) break;
                if (blocks.ContainsKey(next)) continue;
                var block = new Block(next) { Speculative = true };
                if (!AssignBuffer(block, mandatory: false)) break;
                blocks.Add(next, block);
                Interlocked.Increment(ref Statistics.PrefetchIssued);
                Enqueue(block);
            }
            return;
        }

        // Random access: replace the least recently used stream and cancel its speculation.
        ref var stale = ref cursors[oldest];
        if (stale.Active) CancelSpeculation(stale.Last + 1, stale.Last + stale.Window);
        stale = new Cursor { Active = true, Last = index, Window = 0, Stamp = stamp };
    }

    private void CancelSpeculation(long first, long last)
    {
        for (long i = first; i <= last; i++)
        {
            if (!blocks.TryGetValue(i, out var block) || !block.Speculative || block.Used || block.Pins > 0) continue;
            if (IsInsideActiveWindow(i)) continue;
            if (!block.Started && block.QueueNode is not null)
            {
                block.QueueNode.List!.Remove(block.QueueNode);
                block.QueueNode = null;
                blocks.Remove(i);
                block.Removed = true;
                ReturnBuffer(block);
                block.Ready.TrySetCanceled();
                Interlocked.Increment(ref Statistics.PrefetchCancelled);
            }
            else if (block.Started && !block.Finished)
            {
                // Detach first so a later reader starts a fresh fetch instead of joining a cancelled one.
                blocks.Remove(i);
                block.Removed = true;
                block.Cancel?.Cancel();
            }
        }
    }

    private bool IsInsideActiveWindow(long index)
    {
        foreach (var c in cursors)
            if (c.Active && index > c.Last && index <= c.Last + c.Window) return true;
        return false;
    }

    private async Task WorkerLoopAsync()
    {
        var stop = disposal.Token;
        while (true)
        {
            try { await signal.WaitAsync(stop).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            Block? block;
            CancellationToken token;
            lock (gate)
            {
                var node = demand.First ?? prefetch.First;
                if (node is null) continue;
                node.List!.Remove(node);
                block = node.Value;
                block.QueueNode = null;
                block.Started = true;
                if (block.Speculative)
                {
                    block.Cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    token = block.Cancel.Token;
                }
                else token = stop;
            }

            Interlocked.Increment(ref Statistics.Outstanding);
            long offset = block.Index * options.BlockSize;
            int expected = (int)Math.Min(options.BlockSize, Length - offset);
            try
            {
                int read = await fetcher.FetchAsync(offset, block.Buffer.AsMemory(0, expected), Statistics, token).ConfigureAwait(false);
                if (read != expected)
                    throw new EndOfStreamException($"The source ended early at {offset + read:N0} of {Length:N0} bytes.");
                lock (gate)
                {
                    block.Length = read;
                    block.Completed = true;
                    block.Finished = true;
                    block.Cancel?.Dispose();
                    block.Cancel = null;
                    if (!block.Removed && !block.Overflow) block.LruNode = lru.AddFirst(block);
                    else if (block.Removed && block.Pins == 0) ReturnBuffer(block);
                }
                block.Ready.TrySetResult();
            }
            catch (Exception ex)
            {
                bool speculative;
                lock (gate)
                {
                    speculative = block.Speculative;
                    if (!block.Removed && blocks.TryGetValue(block.Index, out var current) && current == block)
                        blocks.Remove(block.Index);
                    block.Removed = true;
                    block.Finished = true;
                    block.Cancel?.Dispose();
                    block.Cancel = null;
                    if (block.Pins == 0) ReturnBuffer(block);
                }
                if (ex is OperationCanceledException && speculative)
                {
                    Interlocked.Increment(ref Statistics.PrefetchCancelled);
                    block.Ready.TrySetCanceled();
                }
                else
                {
                    if (ex is not OperationCanceledException) Statistics.AddFailure();
                    block.Ready.TrySetException(ex);
                }
            }
            finally
            {
                Interlocked.Decrement(ref Statistics.Outstanding);
            }
        }
    }

    public void Dispose()
    {
        Task[] running;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            running = workers.OfType<Task>().ToArray();
            foreach (var queued in demand.Concat(prefetch).ToArray())
                queued.Ready.TrySetCanceled();
            demand.Clear();
            prefetch.Clear();
        }
        disposal.Cancel();
        try { Task.WaitAll(running, TimeSpan.FromSeconds(10)); } catch { }
        lock (gate)
        {
            while (free.TryPop(out _)) ReleaseAllocation();
            foreach (var block in blocks.Values)
            {
                if (block.Buffer is null || block.Overflow) continue;
                block.Buffer = null;
                ReleaseAllocation();
            }
            blocks.Clear();
            lru.Clear();
        }
        if (ownsFetcher) fetcher.Dispose();
        disposal.Dispose();
        signal.Dispose();
    }
}
