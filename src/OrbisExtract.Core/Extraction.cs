using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OrbisExtract.Core;

public sealed record ExtractionRequest(
    Stream Package,
    string DestinationDirectory,
    string? Passcode = null,
    bool FailOnExistingFiles = true,
    IExtractionDestination? Destination = null,
    ExtractionPauseGate? PauseGate = null,
    int MaxFileWorkers = 1,
    bool ResumeExistingFiles = false)
{
    /// <summary>Order in which files are written. Locality follows the package layout to avoid seeks.</summary>
    public ExtractionOrder Order { get; init; } = ExtractionOrder.SourceLocality;

    /// <summary>
    /// When resuming, re-extract files that exist with the wrong size or content. Without it
    /// such files are reported as conflicts and left untouched.
    /// </summary>
    public bool RepairConflicts { get; init; }

    /// <summary>Persistent checkpoint store. Enables crash-safe resume and destination locking.</summary>
    public OrbisExtract.Core.Recovery.IExtractionJournalStore? Journal { get; init; }

    /// <summary>Extra validators for the source identity (for example HTTP ETag/Last-Modified).</summary>
    public OrbisExtract.Core.Recovery.SourceIdentity? SourceIdentity { get; init; }

    /// <summary>Free space that must remain on the destination. Extraction stops safely before crossing it.</summary>
    public long MinimumFreeSpace { get; init; } = 256L * 1024 * 1024;

    /// <summary>Re-hash files recorded as complete in the checkpoint before skipping them.</summary>
    public bool VerifyCompletedFiles { get; init; } = true;

    /// <summary>Transport/cache counters to include in progress reports.</summary>
    public OrbisExtract.Core.IO.ISourceStatisticsProvider? SourceStatistics { get; init; }

    /// <summary>Minimum interval between progress reports.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(150);
}

public enum ExtractionOrder { SourceLocality, Alphabetical }

public enum ExtractionPhase { Preparing, Verifying, Extracting, Finalizing, Completed }

public sealed class ExtractionPauseGate
{
    private readonly object _sync = new();
    private TaskCompletionSource<bool>? _resume;
    public bool IsPaused { get { lock (_sync) return _resume is not null; } }
    public void Pause() { lock (_sync) _resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously); }
    public void Resume()
    {
        TaskCompletionSource<bool>? pending;
        lock (_sync) { pending = _resume; _resume = null; }
        pending?.TrySetResult(true);
    }
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task? pending;
            lock (_sync) pending = _resume?.Task;
            if (pending is null) return;
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

public sealed record ExtractionProgress(
    string State,
    string? CurrentPath,
    long FilesCompleted,
    long? FilesTotal,
    long BytesCompleted,
    long? BytesTotal)
{
    public ExtractionPhase Phase { get; init; } = ExtractionPhase.Extracting;
    public long FilesRemaining => FilesTotal is long total ? Math.Max(0, total - FilesCompleted) : 0;
    public long FilesSkipped { get; init; }
    public long ConflictCount { get; init; }
    /// <summary>Bytes written to the destination in this session (excludes verified/skipped files).</summary>
    public long BytesWritten { get; init; }
    public long NetworkBytes { get; init; }
    /// <summary>Smoothed source (network/provider) throughput in bytes per second.</summary>
    public double NetworkThroughput { get; init; }
    /// <summary>Smoothed output throughput in bytes per second.</summary>
    public double ExtractionThroughput { get; init; }
    /// <summary>Output throughput averaged over the whole session.</summary>
    public double AverageThroughput { get; init; }
    public TimeSpan? EstimatedRemaining { get; init; }
    public double CacheHitRate { get; init; }
    public long OutstandingRequests { get; init; }
    public long Retries { get; init; }
    public int ActiveWorkers { get; init; }
    public TimeSpan Elapsed { get; init; }
}

public sealed record ExtractionResult(long FilesExtracted, long BytesExtracted)
{
    public string? PerformanceSummary { get; init; }
    /// <summary>Files that already matched and were kept.</summary>
    public long FilesSkipped { get; init; }
    public long FilesRepaired { get; init; }
    public IReadOnlyList<ExtractionConflict> Conflicts { get; init; } = [];
    public OrbisExtract.Core.IO.SourceStatisticsSnapshot? SourceStatistics { get; init; }
}

public enum FileRecoveryState
{
    Missing,
    VerifiedFromCheckpoint,
    VerifiedAgainstSource,
    IncompletePartial,
    IncorrectSize,
    IncorrectHash,
}

public sealed record ExtractionConflict(string RelativePath, FileRecoveryState State, string Detail);

public interface IExtractionDestination
{
    Task<Stream> CreateTemporaryFileAsync(string relativePath, CancellationToken cancellationToken = default);
    Task CommitAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default);
    Task DeleteTemporaryFileAsync(Stream temporaryFile, CancellationToken cancellationToken = default);

    /// <summary>True when different paths may be created, written and committed concurrently.</summary>
    bool SupportsConcurrentWrites => false;

    /// <summary>Stable identity (path or provider URI) used for checkpoints and locking.</summary>
    string? Identity => null;

    /// <summary>Free bytes on the destination, or null when the provider cannot tell.</summary>
    long? GetAvailableFreeSpace() => null;

    /// <summary>Removes this tool's own leftover partial file for a path after a crash. Never touches other files.</summary>
    Task<bool> TryDeleteStalePartialAsync(string relativePath, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Opens a temporary file that will replace an existing file via <see cref="ReplaceAsync"/>.</summary>
    Task<Stream> CreateReplacementFileAsync(string relativePath, CancellationToken cancellationToken = default) =>
        CreateTemporaryFileAsync(relativePath, cancellationToken);

    /// <summary>True when <see cref="ReplaceAsync"/> can atomically or safely replace an existing file.</summary>
    bool SupportsReplace => false;

    Task ReplaceAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Este destino não permite substituir arquivos existentes.");
}

public interface IResumableExtractionDestination : IExtractionDestination
{
    Task<Stream?> OpenExistingFileAsync(string relativePath, CancellationToken cancellationToken = default);
}

public sealed class LocalExtractionDestination : IResumableExtractionDestination
{
    private readonly string root;
    private readonly bool failOnExistingFiles;

    public LocalExtractionDestination(string root, bool failOnExistingFiles = true)
    {
        this.root = Path.GetFullPath(root);
        this.failOnExistingFiles = failOnExistingFiles;
        Directory.CreateDirectory(this.root);
    }

    public bool SupportsConcurrentWrites => true;
    public string Identity => "file:" + root;
    public bool SupportsReplace => true;

    public long? GetAvailableFreeSpace()
    {
        if (root.StartsWith(@"\\", System.StringComparison.Ordinal)) return null;
        try
        {
            var comparison = System.OperatingSystem.IsWindows()
                ? System.StringComparison.OrdinalIgnoreCase : System.StringComparison.Ordinal;
            DriveInfo? match = null;
            var path = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            foreach (var drive in DriveInfo.GetDrives())
            {
                var prefix = Path.EndsInDirectorySeparator(drive.Name) ? drive.Name : drive.Name + Path.DirectorySeparatorChar;
                if (path.StartsWith(prefix, comparison) && (match is null || drive.Name.Length > match.Name.Length))
                    match = drive;
            }
            return match?.AvailableFreeSpace;
        }
        catch (IOException) { return null; }
        catch (System.UnauthorizedAccessException) { return null; }
    }

    /// <summary>Deterministic partial-file name, so a crash leaves a file recovery can find and remove.</summary>
    public static string PartialName(string relativePath) =>
        ".orbisextract-" + System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(relativePath.Replace('\\', '/'))))[..32].ToLowerInvariant() + ".tmp";

    public Task<bool> TryDeleteStalePartialAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = SafeExtractionPath.Resolve(root, relativePath);
        EnsureNoReparsePoints(relativePath);
        var partial = Path.Combine(Path.GetDirectoryName(output)!, PartialName(relativePath));
        if (!File.Exists(partial)) return Task.FromResult(false);
        File.Delete(partial);
        return Task.FromResult(true);
    }

    public Task ReplaceAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) =>
        CommitCoreAsync(temporaryFile, relativePath, overwrite: true, cancellationToken);

    public void CheckAvailableSpace(long requiredBytes)
    {
        if (requiredBytes <= 0 || root.StartsWith(@"\\", System.StringComparison.Ordinal)) return;
        long available;
        try
        {
            // On Unix the destination may be on a nested mount rather than '/'.
            var comparison = System.OperatingSystem.IsWindows()
                ? System.StringComparison.OrdinalIgnoreCase : System.StringComparison.Ordinal;
            DriveInfo? match = null;
            var path = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
            foreach (var drive in DriveInfo.GetDrives())
            {
                var prefix = Path.EndsInDirectorySeparator(drive.Name) ? drive.Name : drive.Name + Path.DirectorySeparatorChar;
                if (path.StartsWith(prefix, comparison) && (match is null || drive.Name.Length > match.Name.Length))
                    match = drive;
            }
            if (match is null) return;
            available = match.AvailableFreeSpace;
        }
        catch (IOException) { return; }
        catch (System.UnauthorizedAccessException) { return; }
        if (requiredBytes > available)
            throw new PkgExtractionException($"Espaço insuficiente no destino. Necessário: {requiredBytes:N0} bytes; disponível: {available:N0} bytes.");
    }

    public Task<Stream?> OpenExistingFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = SafeExtractionPath.Resolve(root, relativePath);
        EnsureNoReparsePoints(relativePath);
        if (Directory.Exists(output))
            throw new PkgExtractionException($"Uma pasta ocupa o caminho do arquivo: {relativePath}");
        try
        {
            Stream file = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan | FileOptions.Asynchronous);
            return Task.FromResult<Stream?>(file);
        }
        catch (FileNotFoundException) { return Task.FromResult<Stream?>(null); }
        catch (DirectoryNotFoundException) { return Task.FromResult<Stream?>(null); }
    }

    public Task<Stream> CreateTemporaryFileAsync(string relativePath, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(relativePath, failOnExistingFiles, cancellationToken);

    public Task<Stream> CreateReplacementFileAsync(string relativePath, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(relativePath, failIfExists: false, cancellationToken);

    private Task<Stream> CreateCoreAsync(string relativePath, bool failIfExists, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = SafeExtractionPath.Resolve(root, relativePath);
        EnsureNoReparsePoints(relativePath);
        if (Directory.Exists(output) || (failIfExists && File.Exists(output)))
            throw new PkgExtractionException($"O arquivo já existe: {output}");
        var directory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, PartialName(relativePath));
        // A leftover partial from a crashed run of the same path is ours to replace.
        return Task.FromResult<Stream>(new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true));
    }

    public Task CommitAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) =>
        CommitCoreAsync(temporaryFile, relativePath, !failOnExistingFiles, cancellationToken);

    private Task CommitCoreAsync(Stream temporaryFile, string relativePath, bool overwrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (temporaryFile is not FileStream file)
            throw new PkgExtractionException("Destino local recebeu um temporário inválido.");
        var output = SafeExtractionPath.Resolve(root, relativePath);
        file.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        EnsureNoReparsePoints(relativePath);
        File.Move(file.Name, output, overwrite);
        return Task.CompletedTask;
    }

    public Task DeleteTemporaryFileAsync(Stream temporaryFile, CancellationToken cancellationToken = default)
    {
        if (temporaryFile is FileStream file)
        {
            var name = file.Name;
            try { file.Dispose(); }
            finally { File.Delete(name); }
        }
        return Task.CompletedTask;
    }

    private void EnsureNoReparsePoints(string relativePath)
    {
        RejectReparsePoint(root);
        var current = root;
        foreach (var segment in SafeExtractionPath.GetSegments(relativePath))
        {
            current = Path.Combine(current, segment);
            RejectReparsePoint(current);
        }
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new PkgExtractionException($"O destino contém um link ou ponto de redirecionamento: {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}

public interface IPkgExtractor
{
    Task<ExtractionResult> ExtractAsync(ExtractionRequest request, IProgress<ExtractionProgress>? progress = null, CancellationToken cancellationToken = default);
}

public class PkgExtractionException : Exception
{
    public PkgExtractionException(string message) : base(message) { }
    public PkgExtractionException(string message, Exception innerException) : base(message, innerException) { }
}

public static class SafeExtractionPath
{
    public static string[] GetSegments(string packagePath)
    {
        var segments = packagePath.Replace('\\', '/').Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                segment.Contains(':') || segment.Contains('\0') ||
                (System.OperatingSystem.IsWindows() && IsInvalidWindowsName(segment)))
                throw new PkgExtractionException($"Caminho interno inseguro: {packagePath}");
        }
        return segments;
    }

    public static string Resolve(string destinationDirectory, string packagePath)
    {
        var fullDestination = Path.GetFullPath(destinationDirectory);
        return Path.Combine(fullDestination, Path.Combine(GetSegments(packagePath)));
    }

    private static bool IsInvalidWindowsName(string segment)
    {
        if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return true;

        var dot = segment.IndexOf('.');
        var stem = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", System.StringComparison.Ordinal) ||
             stem.StartsWith("LPT", System.StringComparison.Ordinal)) && "123456789¹²³".Contains(stem[3]));
    }
}
