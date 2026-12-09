using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrbisExtract.Core.Recovery;

/// <summary>
/// Identifies a package without secrets: a redacted name, its length, HTTP validators when
/// available, and a digest of the PKG header (which itself carries content digests).
/// </summary>
public sealed record SourceIdentity(
    string DisplayName,
    long Length,
    string? ContentId = null,
    string? HeaderDigest = null,
    string? ETag = null,
    string? LastModified = null)
{
    /// <summary>Returns null when compatible, otherwise the reason the checkpoint cannot be trusted.</summary>
    public string? Incompatibility(SourceIdentity other)
    {
        if (Length != other.Length) return "source length changed";
        if (Differs(ContentId, other.ContentId)) return "content ID changed";
        if (Differs(HeaderDigest, other.HeaderDigest)) return "package header changed";
        if (Differs(ETag, other.ETag)) return "remote ETag changed";
        if (Differs(LastModified, other.LastModified)) return "remote Last-Modified changed";
        if (HeaderDigest is null && other.HeaderDigest is null && ETag is null && LastModified is null)
            return "the source has no validator";
        return null;
    }

    private static bool Differs(string? a, string? b) => a is not null && b is not null && !string.Equals(a, b, StringComparison.Ordinal);
}

public sealed record ManifestEntry(string Path, long Size);
public sealed record CompletedEntry(long Size, string Sha256);

public sealed class CheckpointStatistics
{
    public long FilesExtracted { get; set; }
    public long BytesExtracted { get; set; }
    public long FilesVerified { get; set; }
    public long NetworkBytes { get; set; }
    public double ElapsedSeconds { get; set; }
    public int Sessions { get; set; }
}

public sealed class CheckpointHeader
{
    public const int CurrentVersion = 1;
    public int FormatVersion { get; set; } = CurrentVersion;
    public string JobId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public SourceIdentity Source { get; set; } = new("", 0);
    public string DestinationIdentity { get; set; } = "";
    public List<ManifestEntry> Manifest { get; set; } = [];
    public string ManifestDigest { get; set; } = "";
    public string? Checksum { get; set; }
}

public sealed class CheckpointState
{
    public string State { get; set; } = "Running";
    public DateTimeOffset UpdatedAt { get; set; }
    public CheckpointStatistics Statistics { get; set; } = new();
    public string? LastError { get; set; }
}

internal sealed class JournalRecord
{
    [JsonPropertyName("k")] public string Kind { get; set; } = "";
    [JsonPropertyName("p")] public string Path { get; set; } = "";
    [JsonPropertyName("n")] public long Size { get; set; }
    [JsonPropertyName("h")] public string? Hash { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CheckpointHeader))]
[JsonSerializable(typeof(CheckpointState))]
[JsonSerializable(typeof(JournalRecord))]
internal sealed partial class CheckpointJson : JsonSerializerContext;

public interface IExtractionJournalStore
{
    /// <summary>
    /// Opens (or creates) the checkpoint for a destination and source. Holds an exclusive
    /// destination lock until the journal is disposed.
    /// </summary>
    Task<ExtractionJournal> OpenAsync(string destinationIdentity, SourceIdentity source,
        IReadOnlyList<ManifestEntry> manifest, CancellationToken cancellationToken = default);
}

public sealed class DestinationBusyException(string message) : PkgExtractionException(message);

/// <summary>
/// Stores checkpoints in a private directory:
/// <c>jobs/&lt;key&gt;/header.json</c> is written once (temp + rename) and carries a checksum;
/// <c>jobs/&lt;key&gt;/progress.log</c> is append-only with one checksummed record per line, so a
/// torn final line after a crash is detected and ignored; <c>state.json</c> is replaced atomically.
/// No URL, query string or token is ever written.
/// </summary>
public sealed class FileExtractionJournalStore(string directory) : IExtractionJournalStore
{
    private static readonly ConcurrentDictionary<string, byte> HeldInProcess = new(StringComparer.Ordinal);
    public string Directory { get; } = Path.GetFullPath(directory);

    public static string Key(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();

    public async Task<ExtractionJournal> OpenAsync(string destinationIdentity, SourceIdentity source,
        IReadOnlyList<ManifestEntry> manifest, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destinationKey = Key(destinationIdentity);
        var locks = System.IO.Directory.CreateDirectory(Path.Combine(Directory, "locks")).FullName;
        if (!HeldInProcess.TryAdd(destinationKey, 0))
            throw new DestinationBusyException("Outra extração já está gravando neste destino.");
        FileStream? lockFile = null;
        try
        {
            try
            {
                // The OS releases this lock if the process dies; no stale lock survives a crash.
                lockFile = new FileStream(Path.Combine(locks, destinationKey + ".lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException)
            {
                throw new DestinationBusyException("Outra extração já está gravando neste destino.");
            }

            var jobDirectory = Path.Combine(Directory, "jobs", destinationKey);
            var manifestDigest = DigestManifest(manifest);
            var (header, rejected) = TryLoadHeader(jobDirectory, destinationIdentity, source, manifestDigest);
            if (header is null)
            {
                if (System.IO.Directory.Exists(jobDirectory)) System.IO.Directory.Delete(jobDirectory, recursive: true);
                System.IO.Directory.CreateDirectory(jobDirectory);
                header = new CheckpointHeader
                {
                    JobId = Guid.NewGuid().ToString("N"),
                    CreatedAt = DateTimeOffset.UtcNow,
                    Source = source,
                    DestinationIdentity = destinationIdentity,
                    Manifest = manifest.ToList(),
                    ManifestDigest = manifestDigest,
                };
                header.Checksum = ChecksumOf(header);
                await AtomicWriteAsync(Path.Combine(jobDirectory, "header.json"),
                    JsonSerializer.SerializeToUtf8Bytes(header, CheckpointJson.Default.CheckpointHeader), cancellationToken).ConfigureAwait(false);
            }

            var journal = new ExtractionJournal(jobDirectory, header, rejected, lockFile, () => HeldInProcess.TryRemove(destinationKey, out _));
            await journal.LoadAsync(cancellationToken).ConfigureAwait(false);
            lockFile = null;
            return journal;
        }
        catch
        {
            lockFile?.Dispose();
            HeldInProcess.TryRemove(destinationKey, out _);
            throw;
        }
    }

    /// <summary>Lists unfinished jobs so the app can offer to resume them after a restart.</summary>
    public IReadOnlyList<(CheckpointHeader Header, CheckpointState? State)> ListUnfinished()
    {
        var root = Path.Combine(Directory, "jobs");
        if (!System.IO.Directory.Exists(root)) return [];
        var list = new List<(CheckpointHeader, CheckpointState?)>();
        foreach (var job in System.IO.Directory.EnumerateDirectories(root))
        {
            try
            {
                var header = JsonSerializer.Deserialize(File.ReadAllBytes(Path.Combine(job, "header.json")), CheckpointJson.Default.CheckpointHeader);
                if (header is null || header.Checksum != ChecksumOf(header)) continue;
                CheckpointState? state = null;
                var statePath = Path.Combine(job, "state.json");
                if (File.Exists(statePath)) state = JsonSerializer.Deserialize(File.ReadAllBytes(statePath), CheckpointJson.Default.CheckpointState);
                if (state?.State == "Completed") continue;
                list.Add((header, state));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return list;
    }

    private static (CheckpointHeader? Header, string? Rejected) TryLoadHeader(string jobDirectory, string destination,
        SourceIdentity source, string manifestDigest)
    {
        var path = Path.Combine(jobDirectory, "header.json");
        if (!File.Exists(path)) return (null, null);
        CheckpointHeader? header;
        try { header = JsonSerializer.Deserialize(File.ReadAllBytes(path), CheckpointJson.Default.CheckpointHeader); }
        catch (Exception ex) when (ex is JsonException or IOException) { return (null, "checkpoint is corrupted"); }
        if (header is null || header.Checksum is null || header.Checksum != ChecksumOf(header))
            return (null, "checkpoint is corrupted");
        if (header.FormatVersion != CheckpointHeader.CurrentVersion)
            return (null, $"checkpoint format {header.FormatVersion} is not supported");
        if (header.DestinationIdentity != destination) return (null, "checkpoint belongs to another destination");
        if (header.Source.Incompatibility(source) is { } reason) return (null, reason);
        if (header.ManifestDigest != manifestDigest) return (null, "file manifest changed");
        return (header, null);
    }

    internal static string ChecksumOf(CheckpointHeader header)
    {
        var saved = header.Checksum;
        header.Checksum = null;
        try { return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(header, CheckpointJson.Default.CheckpointHeader))); }
        finally { header.Checksum = saved; }
    }

    private static string DigestManifest(IReadOnlyList<ManifestEntry> manifest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> size = stackalloc byte[8];
        foreach (var entry in manifest)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(entry.Path));
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(size, entry.Size);
            hash.AppendData(size);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken token)
    {
        var temporary = path + ".tmp";
        await using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            await file.WriteAsync(bytes, token).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>An open checkpoint. Thread-safe; owned by one extraction run.</summary>
public sealed class ExtractionJournal : IAsyncDisposable
{
    private readonly string directory;
    private readonly FileStream lockFile;
    private readonly Action releaseInProcess;
    private readonly object sync = new();
    private readonly Dictionary<string, CompletedEntry> completed = new(StringComparer.Ordinal);
    private readonly HashSet<string> inProgress = new(StringComparer.Ordinal);
    private readonly StringBuilder pending = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private FileStream? log;
    private DateTime lastFlush = DateTime.UtcNow;
    private bool disposed;

    internal ExtractionJournal(string directory, CheckpointHeader header, string? rejectedReason, FileStream lockFile, Action releaseInProcess)
    {
        this.directory = directory;
        Header = header;
        RejectedReason = rejectedReason;
        this.lockFile = lockFile;
        this.releaseInProcess = releaseInProcess;
    }

    public CheckpointHeader Header { get; }
    /// <summary>Why a previous checkpoint was discarded, if one existed and could not be trusted.</summary>
    public string? RejectedReason { get; }
    public CheckpointState State { get; private set; } = new();
    public int IgnoredRecords { get; private set; }
    public bool IsResumed => completed.Count > 0 || inProgress.Count > 0 || State.Statistics.Sessions > 0;

    public bool TryGetCompleted(string path, out CompletedEntry entry)
    {
        lock (sync) return completed.TryGetValue(path, out entry!);
    }

    public bool WasInProgress(string path)
    {
        lock (sync) return inProgress.Contains(path);
    }

    public int CompletedCount { get { lock (sync) return completed.Count; } }
    public long CompletedBytes { get { lock (sync) return completed.Values.Sum(entry => entry.Size); } }

    internal async Task LoadAsync(CancellationToken token)
    {
        var statePath = Path.Combine(directory, "state.json");
        if (File.Exists(statePath))
        {
            try { State = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(statePath, token).ConfigureAwait(false), CheckpointJson.Default.CheckpointState) ?? new(); }
            catch (JsonException) { State = new(); }
        }
        var logPath = Path.Combine(directory, "progress.log");
        long validLength = 0;
        if (File.Exists(logPath))
        {
            var bytes = await File.ReadAllBytesAsync(logPath, token).ConfigureAwait(false);
            int start = 0;
            while (start < bytes.Length)
            {
                int end = Array.IndexOf(bytes, (byte)'\n', start);
                if (end < 0) { IgnoredRecords++; break; } // torn final write
                if (!Apply(bytes.AsSpan(start, end - start))) { IgnoredRecords++; break; }
                start = end + 1;
                validLength = start;
            }
        }
        log = new FileStream(logPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 4096);
        // Drop anything after the last valid record so new records are not appended to garbage.
        log.SetLength(validLength);
        log.Position = validLength;
        State.Statistics.Sessions++;
        State.State = "Running";
    }

    private bool Apply(ReadOnlySpan<byte> line)
    {
        int tab = line.LastIndexOf((byte)'\t');
        if (tab < 0) return false;
        var body = line[..tab];
        var checksum = Encoding.ASCII.GetString(line[(tab + 1)..]);
        if (!string.Equals(checksum, LineChecksum(body), StringComparison.Ordinal)) return false;
        JournalRecord? record;
        try { record = JsonSerializer.Deserialize(body, CheckpointJson.Default.JournalRecord); }
        catch (JsonException) { return false; }
        if (record is null) return false;
        switch (record.Kind)
        {
            case "s": inProgress.Add(record.Path); break;
            case "d":
                inProgress.Remove(record.Path);
                if (record.Hash is not null) completed[record.Path] = new CompletedEntry(record.Size, record.Hash);
                break;
            case "x": inProgress.Remove(record.Path); completed.Remove(record.Path); break;
            default: return false;
        }
        return true;
    }

    private static string LineChecksum(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body))[..16];

    private void Append(JournalRecord record)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(record, CheckpointJson.Default.JournalRecord);
        lock (sync)
        {
            pending.Append(Encoding.UTF8.GetString(body)).Append('\t').Append(LineChecksum(body)).Append('\n');
            switch (record.Kind)
            {
                case "s": inProgress.Add(record.Path); break;
                case "d": inProgress.Remove(record.Path); completed[record.Path] = new CompletedEntry(record.Size, record.Hash!); break;
                case "x": inProgress.Remove(record.Path); completed.Remove(record.Path); break;
            }
        }
    }

    public void MarkStarted(string path) => Append(new JournalRecord { Kind = "s", Path = path });
    public void MarkCompleted(string path, long size, byte[] sha256) =>
        Append(new JournalRecord { Kind = "d", Path = path, Size = size, Hash = Convert.ToHexString(sha256) });
    public void MarkDiscarded(string path) => Append(new JournalRecord { Kind = "x", Path = path });

    /// <summary>Writes pending records when the interval elapsed. Cheap to call after every file.</summary>
    public Task FlushIfDueAsync(TimeSpan interval, CancellationToken token = default)
    {
        lock (sync)
            if (pending.Length == 0 || DateTime.UtcNow - lastFlush < interval) return Task.CompletedTask;
        return FlushAsync(durable: false, token);
    }

    public async Task FlushAsync(bool durable = true, CancellationToken token = default)
    {
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string text;
            lock (sync)
            {
                text = pending.ToString();
                pending.Clear();
                lastFlush = DateTime.UtcNow;
            }
            if (log is null) return;
            if (text.Length > 0)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                // Not cancellable: a record must be written whole once started.
                await log.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
            }
            log.Flush(flushToDisk: durable);
        }
        finally { writeGate.Release(); }
    }

    public async Task SaveStateAsync(string state, CheckpointStatistics statistics, string? error = null, CancellationToken token = default)
    {
        State.State = state;
        State.UpdatedAt = DateTimeOffset.UtcNow;
        State.LastError = error;
        statistics.Sessions = State.Statistics.Sessions;
        State.Statistics = statistics;
        await FlushAsync(durable: true, token).ConfigureAwait(false);
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (log is null) return; // already deleted
            await FileExtractionJournalStore.AtomicWriteAsync(Path.Combine(directory, "state.json"),
                JsonSerializer.SerializeToUtf8Bytes(State, CheckpointJson.Default.CheckpointState), token).ConfigureAwait(false);
        }
        finally { writeGate.Release(); }
    }

    /// <summary>Removes the checkpoint after a fully successful extraction.</summary>
    public async Task DeleteAsync()
    {
        await writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            log?.Dispose();
            log = null;
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        finally { writeGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try { await FlushAsync(durable: true).ConfigureAwait(false); }
        catch (IOException) { }
        log?.Dispose();
        lockFile.Dispose();
        releaseInProcess();
        writeGate.Dispose();
    }
}
