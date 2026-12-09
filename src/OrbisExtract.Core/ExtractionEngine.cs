using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using OrbisExtract.Core.IO;
using OrbisExtract.Core.Recovery;

namespace OrbisExtract.Core;

/// <summary>One output file. <see cref="SourceOffset"/> is its approximate position in the package.</summary>
public sealed record ExtractionItem(string RelativePath, long Size, long SourceOffset, Func<Stream> Open);

/// <summary>Raised when storage would drop below the configured reserve. Recoverable: free space and resume.</summary>
public sealed class InsufficientStorageException(string message) : PkgExtractionException(message);

/// <summary>Raised after all other files were processed when some existing files did not match.</summary>
public sealed class ExtractionConflictException(ExtractionResult result) : PkgExtractionException(BuildMessage(result))
{
    public ExtractionResult Result { get; } = result;

    private static string BuildMessage(ExtractionResult result)
    {
        var first = string.Join(", ", result.Conflicts.Take(3).Select(conflict => conflict.RelativePath));
        var more = result.Conflicts.Count > 3 ? $" (+{result.Conflicts.Count - 3})" : "";
        return $"Arquivo existente diferente do PKG: {first}{more}. Use \"Reparar\" para substituí-los ou mova-os antes de retomar.";
    }
}

/// <summary>
/// Writes a list of package files to a destination: deterministic ordering, explicit recovery
/// states for resume, a bounded worker pool, per-file SHA-256, crash-safe checkpoints,
/// storage reserve checks and throttled byte-based progress. Independent of the package format.
/// </summary>
public static class ExtractionEngine
{
    private const int CopyBlockSize = 1024 * 1024;
    private const int ReadAheadMinimum = 8 * CopyBlockSize;
    private const int MaxWorkers = 16;
    private static readonly TimeSpan JournalInterval = TimeSpan.FromSeconds(1);

    public sealed record Plan(
        IReadOnlyList<ExtractionItem> Items,
        bool SourceSupportsConcurrency,
        SourceIdentity? Source = null);

    public static IReadOnlyList<ExtractionItem> Order(IEnumerable<ExtractionItem> items, ExtractionOrder order) => order switch
    {
        // Ties broken by path so the order is deterministic.
        ExtractionOrder.SourceLocality => items.OrderBy(item => item.SourceOffset)
            .ThenBy(item => item.RelativePath, StringComparer.Ordinal).ToList(),
        _ => items.OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
    };

    public static void ValidatePaths(IReadOnlyList<ExtractionItem> items, CancellationToken token = default)
    {
        var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var segments = SafeExtractionPath.GetSegments(item.RelativePath);
            if (!filePaths.Add(item.RelativePath) || directories.Contains(item.RelativePath))
                throw new PkgExtractionException($"Caminho duplicado no PKG: {item.RelativePath}");
            var directory = "";
            foreach (var segment in segments[..^1])
            {
                directory = directory.Length == 0 ? segment : directory + "/" + segment;
                if (filePaths.Contains(directory))
                    throw new PkgExtractionException($"Conflito entre caminhos no PKG: {directory}");
                directories.Add(directory);
            }
        }
        foreach (var path in filePaths)
            if (directories.Contains(path))
                throw new PkgExtractionException($"Conflito entre caminhos no PKG: {path}");
    }

    public static int ChooseWorkers(ExtractionRequest request, IExtractionDestination destination, bool sourceSupportsConcurrency, int files)
    {
        if (files <= 1 || !sourceSupportsConcurrency || !destination.SupportsConcurrentWrites) return 1;
        return Math.Min(files, Math.Clamp(request.MaxFileWorkers, 1, MaxWorkers));
    }

    public static async Task<ExtractionResult> RunAsync(Plan plan, ExtractionRequest request,
        IProgress<ExtractionProgress>? progress, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        ValidatePaths(plan.Items, cancellationToken);
        var items = Order(plan.Items, request.Order);
        var destination = request.Destination ?? new LocalExtractionDestination(request.DestinationDirectory, request.FailOnExistingFiles);
        var resumable = destination as IResumableExtractionDestination;
        if (request.ResumeExistingFiles && resumable is null)
            throw new PkgExtractionException("Este destino não permite verificar arquivos existentes.");

        ExtractionJournal? journal = null;
        if (request.Journal is not null && destination.Identity is { } identity && plan.Source is not null)
        {
            journal = await request.Journal.OpenAsync(identity, plan.Source,
                items.Select(item => new ManifestEntry(item.RelativePath, item.Size)).ToList(), cancellationToken).ConfigureAwait(false);
        }

        var tracker = new ProgressTracker(progress, request, items.Count, items.Sum(item => item.Size));
        var conflicts = new List<ExtractionConflict>();
        long written = 0, extracted = 0, skipped = 0, repaired = 0, verified = 0;
        long readTicks = 0, writeTicks = 0, destinationTicks = 0, verifyTicks = 0;
        var workers = ChooseWorkers(request, destination, plan.SourceSupportsConcurrency, items.Count);
        tracker.Workers = workers;

        try
        {
            // Estimate before writing: files already completed in the checkpoint are excluded,
            // the checkpoint itself and the configured reserve are included.
            long expected = items.Sum(item => item.Size) - (journal?.CompletedBytes ?? 0);
            long journalBytes = journal is null ? 0 : items.Count * 160L;
            CheckSpace(destination, expected + journalBytes, request.MinimumFreeSpace, "antes de iniciar");

            var storageGuard = new StorageGuard(destination, request.MinimumFreeSpace);
            tracker.Phase = request.ResumeExistingFiles ? ExtractionPhase.Verifying : ExtractionPhase.Extracting;
            tracker.Report(null, force: true);

            async ValueTask ProcessAsync(ExtractionItem item, CopyBuffers buffers, CancellationToken token)
            {
                await WaitIfPausedAsync(request, journal, tracker, token).ConfigureAwait(false);
                bool replace = false;
                if (request.ResumeExistingFiles)
                {
                    var verifyStarted = Stopwatch.GetTimestamp();
                    tracker.BeginVerify();
                    FileRecoveryState state;
                    string detail;
                    try { (state, detail) = await ClassifyAsync(item, resumable!, destination, journal, request, token).ConfigureAwait(false); }
                    finally
                    {
                        tracker.EndVerify();
                        Interlocked.Add(ref verifyTicks, Stopwatch.GetTimestamp() - verifyStarted);
                    }
                    switch (state)
                    {
                        case FileRecoveryState.VerifiedFromCheckpoint:
                        case FileRecoveryState.VerifiedAgainstSource:
                            Interlocked.Increment(ref skipped);
                            if (state == FileRecoveryState.VerifiedAgainstSource) Interlocked.Increment(ref verified);
                            tracker.Skip(item);
                            return;
                        case FileRecoveryState.Missing:
                            break;
                        case FileRecoveryState.IncompletePartial:
                            // Our own interrupted direct write: safe to restart without asking.
                            replace = true;
                            break;
                        default:
                            if (!request.RepairConflicts || !destination.SupportsReplace)
                            {
                                lock (conflicts) conflicts.Add(new ExtractionConflict(item.RelativePath, state, detail));
                                journal?.MarkDiscarded(item.RelativePath);
                                tracker.Conflict(item);
                                return;
                            }
                            replace = true;
                            Interlocked.Increment(ref repaired);
                            break;
                    }
                }

                await storageGuard.BeforeFileAsync(item.Size, token).ConfigureAwait(false);
                tracker.BeginWrite();
                try
                {
                    await WriteFileAsync(item, buffers, replace, token).ConfigureAwait(false);
                }
                finally { tracker.EndWrite(); }
                Interlocked.Increment(ref extracted);
                Interlocked.Add(ref written, item.Size);
                storageGuard.AfterFile(item.Size);
                if (journal is not null) await journal.FlushIfDueAsync(JournalInterval, CancellationToken.None).ConfigureAwait(false);
            }

            async ValueTask WriteFileAsync(ExtractionItem item, CopyBuffers buffers, bool replace, CancellationToken token)
            {
                Stream? target = null;
                var relativePath = item.RelativePath;
                journal?.MarkStarted(relativePath);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                try
                {
                    var operationStarted = Stopwatch.GetTimestamp();
                    target = replace
                        ? await destination.CreateReplacementFileAsync(relativePath, token).ConfigureAwait(false)
                        : await destination.CreateTemporaryFileAsync(relativePath, token).ConfigureAwait(false);
                    Interlocked.Add(ref destinationTicks, Stopwatch.GetTimestamp() - operationStarted);
                    using var source = item.Open();
                    long fileBytes = 0, reportedBytes = 0;
                    var buffer = buffers.GetFirst(item.Size);
                    var spare = item.Size >= ReadAheadMinimum ? buffers.Second : null;
                    int? prefetched = null;
                    tracker.Report(relativePath);
                    while (fileBytes < item.Size)
                    {
                        await WaitIfPausedAsync(request, journal, tracker, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        var read = prefetched ?? await ReadChunkAsync(source, buffer, item.Size - fileBytes, token).ConfigureAwait(false);
                        prefetched = null;
                        if (read == 0) break;
                        hash.AppendData(buffer, 0, read);
                        var remaining = item.Size - fileBytes - read;
                        if (spare is not null && remaining > 0 && request.PauseGate?.IsPaused != true)
                        {
                            // At most one read and one write are in flight. A failed write must
                            // drain the read before the buffers are reused or the source is disposed.
                            var writing = WriteChunkAsync(target, buffer, read, token);
                            var reading = ReadChunkAsync(source, spare, remaining, token);
                            try { await writing.ConfigureAwait(false); }
                            catch
                            {
                                try { await reading.ConfigureAwait(false); } catch { }
                                throw;
                            }
                            prefetched = await reading.ConfigureAwait(false);
                            (buffer, spare) = (spare, buffer);
                        }
                        else
                        {
                            await WriteChunkAsync(target, buffer, read, token).ConfigureAwait(false);
                        }
                        fileBytes += read;
                        if (tracker.AddBytes(fileBytes - reportedBytes, relativePath)) { }
                        reportedBytes = fileBytes;
                    }

                    if (fileBytes != item.Size)
                        throw new PkgExtractionException($"Arquivo truncado: {relativePath} ({fileBytes}/{item.Size} bytes).");

                    await WaitIfPausedAsync(request, journal, tracker, token).ConfigureAwait(false);
                    operationStarted = Stopwatch.GetTimestamp();
                    await target.FlushAsync(token).ConfigureAwait(false);
                    if (target.CanSeek && target.Length != item.Size)
                        throw new PkgExtractionException($"O destino gravou {target.Length:N0} de {item.Size:N0} bytes: {relativePath}");
                    if (replace) await destination.ReplaceAsync(target, relativePath, token).ConfigureAwait(false);
                    else await destination.CommitAsync(target, relativePath, token).ConfigureAwait(false);
                    Interlocked.Add(ref destinationTicks, Stopwatch.GetTimestamp() - operationStarted);
                    target = null;
                    journal?.MarkCompleted(relativePath, item.Size, hash.GetHashAndReset());
                    tracker.CompleteFile(relativePath);
                }
                catch
                {
                    if (target is not null)
                    {
                        // Cleanup must never replace the real error or cancellation with a
                        // secondary provider failure; some providers refuse deletes after cancel.
                        try { await destination.DeleteTemporaryFileAsync(target, CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    }
                    throw;
                }
            }

            async ValueTask<int> ReadChunkAsync(Stream source, byte[] buffer, long remaining, CancellationToken token)
            {
                var start = Stopwatch.GetTimestamp();
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(Math.Min(CopyBlockSize, buffer.Length), remaining)), token).ConfigureAwait(false);
                Interlocked.Add(ref readTicks, Stopwatch.GetTimestamp() - start);
                return read;
            }

            async ValueTask WriteChunkAsync(Stream target, byte[] buffer, int count, CancellationToken token)
            {
                var start = Stopwatch.GetTimestamp();
                await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                Interlocked.Add(ref writeTicks, Stopwatch.GetTimestamp() - start);
            }

            if (workers > 1)
            {
                int next = -1;
                // A fixed set of workers takes files in order, so concurrent reads stay near each other.
                await Parallel.ForEachAsync(Enumerable.Range(0, workers), new ParallelOptions
                {
                    MaxDegreeOfParallelism = workers,
                    CancellationToken = cancellationToken,
                }, async (_, token) =>
                {
                    using var buffers = new CopyBuffers();
                    int index;
                    while (!token.IsCancellationRequested && (index = Interlocked.Increment(ref next)) < items.Count)
                        await ProcessAsync(items[index], buffers, token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            else if (items.Count != 0)
            {
                using var buffers = new CopyBuffers();
                foreach (var item in items)
                    await ProcessAsync(item, buffers, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            tracker.Phase = ExtractionPhase.Completed;
            tracker.Report(null, force: true, state: "Concluído");
            var result = new ExtractionResult(tracker.FilesCompleted, tracker.BytesCompleted)
            {
                FilesSkipped = skipped,
                FilesRepaired = repaired,
                Conflicts = conflicts.OrderBy(conflict => conflict.RelativePath, StringComparer.Ordinal).ToList(),
                SourceStatistics = request.SourceStatistics?.GetStatistics(),
                PerformanceSummary = FormattableString.Invariant(
                    $"Performance: file-workers={(items.Count == 0 ? 0 : workers)}; order={request.Order}; written={extracted} files/{written} bytes; skipped={skipped}; verified-against-source={verified}; conflicts={conflicts.Count}; total={Stopwatch.GetElapsedTime(started).TotalSeconds:F2}s; verify={(double)verifyTicks / Stopwatch.Frequency:F2}s; read+decrypt+decompress={(double)readTicks / Stopwatch.Frequency:F2}s; write={(double)writeTicks / Stopwatch.Frequency:F2}s; create+commit={(double)destinationTicks / Stopwatch.Frequency:F2}s"),
            };
            if (journal is not null)
            {
                await journal.SaveStateAsync(conflicts.Count == 0 ? "Completed" : "Conflicts", tracker.ToCheckpoint(request), null, CancellationToken.None).ConfigureAwait(false);
                if (conflicts.Count == 0) await journal.DeleteAsync().ConfigureAwait(false);
            }
            if (conflicts.Count > 0) throw new ExtractionConflictException(result);
            return result;
        }
        catch (Exception ex) when (journal is not null && ex is not ExtractionConflictException)
        {
            var state = ex is OperationCanceledException ? "Cancelled" : "Failed";
            try { await journal.SaveStateAsync(state, tracker.ToCheckpoint(request), ex is OperationCanceledException ? null : ex.Message, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { }
            throw;
        }
        finally
        {
            if (journal is not null) await journal.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async ValueTask WaitIfPausedAsync(ExtractionRequest request, ExtractionJournal? journal,
        ProgressTracker tracker, CancellationToken token)
    {
        var gate = request.PauseGate;
        if (gate is null || !gate.IsPaused) return;
        // Make the pause durable before waiting: the app may be killed while paused.
        if (journal is not null)
        {
            try { await journal.SaveStateAsync("Paused", tracker.ToCheckpoint(request), null, CancellationToken.None).ConfigureAwait(false); }
            catch (IOException) { }
        }
        await gate.WaitAsync(token).ConfigureAwait(false);
    }

    private static async Task<(FileRecoveryState State, string Detail)> ClassifyAsync(ExtractionItem item,
        IResumableExtractionDestination resumable, IExtractionDestination destination, ExtractionJournal? journal,
        ExtractionRequest request, CancellationToken token)
    {
        // An interrupted temporary file for this path is always ours and is simply restarted.
        await destination.TryDeleteStalePartialAsync(item.RelativePath, token).ConfigureAwait(false);
        await using var existing = await resumable.OpenExistingFileAsync(item.RelativePath, token).ConfigureAwait(false);
        if (existing is null) return (FileRecoveryState.Missing, "");
        long? length = existing.CanSeek ? existing.Length : null;

        if (journal is not null && journal.TryGetCompleted(item.RelativePath, out var completed) && completed.Size == item.Size)
        {
            if (length is long actual && actual != item.Size)
                return (FileRecoveryState.IncorrectSize, $"{actual:N0} bytes; esperado {item.Size:N0}");
            if (!request.VerifyCompletedFiles && length == item.Size)
                return (FileRecoveryState.VerifiedFromCheckpoint, "");
            byte[] existingHash;
            try { existingHash = await HashAsync(existing, item.Size, request.PauseGate, token, requireEof: true).ConfigureAwait(false); }
            catch (EndOfStreamException) { return (FileRecoveryState.IncorrectSize, "tamanho diferente do registrado"); }
            // The checkpoint hash was computed from the decrypted source bytes while writing,
            // so the source does not need to be read again.
            return Convert.ToHexString(existingHash) == completed.Sha256
                ? (FileRecoveryState.VerifiedFromCheckpoint, "")
                : (FileRecoveryState.IncorrectHash, "conteúdo diferente do registrado no checkpoint");
        }

        if (journal?.WasInProgress(item.RelativePath) == true)
            return (FileRecoveryState.IncompletePartial, "gravação interrompida");

        if (length is long size && size != item.Size)
            return (FileRecoveryState.IncorrectSize, $"{size:N0} bytes; esperado {item.Size:N0}");
        using var source = item.Open();
        var sourceHash = await HashAsync(source, item.Size, request.PauseGate, token).ConfigureAwait(false);
        byte[] destinationHash;
        try { destinationHash = await HashAsync(existing, item.Size, request.PauseGate, token, requireEof: true).ConfigureAwait(false); }
        catch (EndOfStreamException) { return (FileRecoveryState.IncorrectSize, "tamanho diferente do PKG"); }
        if (!CryptographicOperations.FixedTimeEquals(sourceHash, destinationHash))
            return (FileRecoveryState.IncorrectHash, "conteúdo diferente do PKG");
        journal?.MarkCompleted(item.RelativePath, item.Size, sourceHash);
        return (FileRecoveryState.VerifiedAgainstSource, "");
    }

    public static async Task<byte[]> HashAsync(Stream source, long size, ExtractionPauseGate? pauseGate,
        CancellationToken token, bool requireEof = false)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(size, 1, CopyBlockSize));
        try
        {
            while (size > 0)
            {
                if (pauseGate is not null) await pauseGate.WaitAsync(token).ConfigureAwait(false);
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(size, CopyBlockSize)), token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Arquivo truncado durante a verificação.");
                hash.AppendData(buffer, 0, read);
                size -= read;
            }
            if (requireEof && await source.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                throw new EndOfStreamException("O arquivo contém bytes além do tamanho esperado.");
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void CheckSpace(IExtractionDestination destination, long required, long reserve, string when)
    {
        if (destination.GetAvailableFreeSpace() is not long available) return;
        if (required + reserve > available)
            throw new InsufficientStorageException(
                $"Espaço insuficiente no destino {when}. Necessário: {required:N0} bytes + reserva de {reserve:N0}; disponível: {available:N0} bytes.");
    }

    /// <summary>Re-checks free space during extraction without querying the provider for every small file.</summary>
    private sealed class StorageGuard(IExtractionDestination destination, long reserve)
    {
        private const long CheckEveryBytes = 256L * 1024 * 1024;
        private long sinceCheck = CheckEveryBytes;
        private readonly SemaphoreSlim gate = new(1, 1);

        public async ValueTask BeforeFileAsync(long size, CancellationToken token)
        {
            if (size < 16 * 1024 * 1024 && Volatile.Read(ref sinceCheck) < CheckEveryBytes) return;
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Interlocked.Exchange(ref sinceCheck, 0);
                CheckSpace(destination, size, reserve, "durante a extração");
            }
            finally { gate.Release(); }
        }

        public void AfterFile(long size) => Interlocked.Add(ref sinceCheck, size);
    }

    private sealed class CopyBuffers : IDisposable
    {
        private byte[]? first, second;
        public byte[] GetFirst(long fileSize)
        {
            if (fileSize == 0) return Array.Empty<byte>();
            int size = (int)Math.Clamp(fileSize, 4096, CopyBlockSize);
            if (first is null || first.Length < size)
            {
                var next = ArrayPool<byte>.Shared.Rent(size);
                if (first is not null) ArrayPool<byte>.Shared.Return(first);
                first = next;
            }
            return first;
        }

        public byte[] Second => second ??= ArrayPool<byte>.Shared.Rent(CopyBlockSize);

        public void Dispose()
        {
            if (first is not null) ArrayPool<byte>.Shared.Return(first);
            if (second is not null) ArrayPool<byte>.Shared.Return(second);
        }
    }

    /// <summary>Thread-safe counters with throttled, smoothed progress reports.</summary>
    private sealed class ProgressTracker(IProgress<ExtractionProgress>? progress, ExtractionRequest request, int totalFiles, long totalBytes)
    {
        private readonly object sync = new();
        private readonly long started = Stopwatch.GetTimestamp();
        private long files, bytes, writtenBytes, skippedFiles, conflicts, lastReport;
        private int verifying, writing;
        private readonly ThroughputMeter output = new(), network = new();
        public ExtractionPhase Phase { get; set; } = ExtractionPhase.Preparing;
        public int Workers { get; set; }
        public long FilesCompleted { get { lock (sync) return files; } }
        public long BytesCompleted { get { lock (sync) return bytes; } }

        public void BeginVerify() => Interlocked.Increment(ref verifying);
        public void EndVerify() => Interlocked.Decrement(ref verifying);
        public void BeginWrite() { Interlocked.Increment(ref writing); Phase = ExtractionPhase.Extracting; }
        public void EndWrite() => Interlocked.Decrement(ref writing);

        public bool AddBytes(long delta, string path)
        {
            lock (sync) { bytes += delta; writtenBytes += delta; }
            return Report(path);
        }

        public void CompleteFile(string path)
        {
            lock (sync) files++;
            Report(path, force: files == totalFiles);
        }

        public void Skip(ExtractionItem item)
        {
            lock (sync) { files++; bytes += item.Size; skippedFiles++; }
            Report(item.RelativePath, state: "Verificando");
        }

        public void Conflict(ExtractionItem item)
        {
            lock (sync) { files++; bytes += item.Size; conflicts++; }
            Report(item.RelativePath, force: true, state: "Verificando");
        }

        public CheckpointStatistics ToCheckpoint(ExtractionRequest request)
        {
            lock (sync)
                return new CheckpointStatistics
                {
                    FilesExtracted = files - skippedFiles - conflicts,
                    BytesExtracted = writtenBytes,
                    FilesVerified = skippedFiles,
                    NetworkBytes = request.SourceStatistics?.GetStatistics().BytesDownloaded ?? 0,
                    ElapsedSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds,
                };
        }

        public bool Report(string? path, bool force = false, string? state = null)
        {
            if (progress is null) return false;
            var now = Stopwatch.GetTimestamp();
            long last = Volatile.Read(ref lastReport);
            if (!force && last != 0 && Stopwatch.GetElapsedTime(last, now) < request.ProgressInterval) return false;
            if (!force && Interlocked.CompareExchange(ref lastReport, now, last) != last) return false;
            Volatile.Write(ref lastReport, now);

            ExtractionProgress value;
            lock (sync)
            {
                var stats = request.SourceStatistics?.GetStatistics();
                var elapsed = Stopwatch.GetElapsedTime(started);
                double outputRate = output.Sample(bytes, now);
                double networkRate = stats is null ? 0 : network.Sample(stats.BytesDownloaded, now);
                long remaining = totalBytes - bytes;
                var phase = Volatile.Read(ref writing) > 0 ? ExtractionPhase.Extracting
                    : Volatile.Read(ref verifying) > 0 ? ExtractionPhase.Verifying : Phase;
                state ??= phase switch
                {
                    ExtractionPhase.Verifying => "Verificando",
                    ExtractionPhase.Completed => "Concluído",
                    ExtractionPhase.Preparing => "Preparando",
                    _ => "Extraindo",
                };
                value = new ExtractionProgress(state, path, files, totalFiles, bytes, phase == ExtractionPhase.Completed ? null : totalBytes)
                {
                    Phase = phase,
                    FilesSkipped = skippedFiles,
                    ConflictCount = conflicts,
                    BytesWritten = writtenBytes,
                    NetworkBytes = stats?.BytesDownloaded ?? 0,
                    NetworkThroughput = networkRate,
                    ExtractionThroughput = outputRate,
                    AverageThroughput = elapsed.TotalSeconds > 0 ? writtenBytes / elapsed.TotalSeconds : 0,
                    // ETA from the smoothed rate, never from one instantaneous sample.
                    EstimatedRemaining = output.HasEstimate && outputRate > 0 ? TimeSpan.FromSeconds(Math.Min(remaining / outputRate, TimeSpan.FromDays(30).TotalSeconds)) : null,
                    CacheHitRate = stats?.CacheHitRate ?? 0,
                    OutstandingRequests = stats?.OutstandingRequests ?? 0,
                    Retries = stats?.Retries ?? 0,
                    ActiveWorkers = Volatile.Read(ref writing) + Volatile.Read(ref verifying),
                    Elapsed = elapsed,
                };
                progress.Report(value);
            }
            return true;
        }
    }
}

/// <summary>Exponentially weighted moving average of a byte counter's rate.</summary>
public sealed class ThroughputMeter(double smoothing = 0.2, double minimumSampleSeconds = 0.5)
{
    private long lastValue = -1, lastTimestamp;
    private double rate;
    private int samples;
    public bool HasEstimate => samples >= 2;
    public double Rate => rate;

    /// <summary>Feeds a cumulative byte count; returns the smoothed rate in bytes per second.</summary>
    public double Sample(long value, long timestamp)
    {
        if (lastValue < 0) { lastValue = value; lastTimestamp = timestamp; return rate; }
        var seconds = Stopwatch.GetElapsedTime(lastTimestamp, timestamp).TotalSeconds;
        if (seconds < minimumSampleSeconds) return rate;
        double instant = (value - lastValue) / seconds;
        rate = samples == 0 ? instant : smoothing * instant + (1 - smoothing) * rate;
        samples++;
        lastValue = value;
        lastTimestamp = timestamp;
        return rate;
    }
}
