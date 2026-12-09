using System.Diagnostics;
using System.Globalization;
using System.Text;
using OrbisExtract.Benchmarks.Legacy;
using OrbisExtract.Core;
using OrbisExtract.Core.IO;
using OrbisExtract.Core.Remote;
using OrbisExtract.Infrastructure.OpenOrbis;
using OrbisExtract.Tests;

namespace OrbisExtract.Benchmarks;

/// <summary>
/// Reproducible extraction benchmark on synthetic data. Compares the base-commit extractor fed
/// through the original Android path (BufferedStream 256 KiB) against the optimized pipeline,
/// over a simulated high-latency, bandwidth-limited document provider and a local HTTP server.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var options = BenchmarkOptions.Parse(args);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (options.Child is { } childScenario) return await RunChildAsync(childScenario, options);
        Console.WriteLine($"Building synthetic package: {options.SmallFiles} small files (0–{options.SmallFileMaxKiB} KiB), " +
            $"{options.LargeFiles} × {options.LargeFileMiB} MiB…");
        // The package is written to disk and never held in one array, so it may exceed 2 GiB.
        var work = Directory.CreateTempSubdirectory("orbisextract-bench-").FullName;
        var packagePath = Path.Combine(work, "package.pkg");
        var files = TestPackages.BuildToFile(new TestPackages.Spec(options.SmallFiles, options.SmallFileMaxKiB * 1024,
            options.LargeFiles, options.LargeFileMiB * 1024 * 1024, Seed: 1234, Directories: options.Directories), packagePath);
        long packageLength = new FileInfo(packagePath).Length;
        long payload = files.Values.Sum();
        Console.WriteLine($"Package: {packageLength / 1048576.0:F1} MiB; payload {files.Count} files, {payload / 1048576.0:F1} MiB; " +
            $"{files.Values.Count(size => size < 1024 * 1024) * 100.0 / files.Count:F1}% under 1 MiB.");
        Console.WriteLine($"Simulated provider: {options.LatencyMs} ms per read call, {options.BandwidthMiBps} MiB/s.");
        var results = new List<Result>();
        Dictionary<string, string>? reference = null;
        try
        {
            foreach (var scenario in Scenarios(options))
            {
                if (options.Only.Count > 0 && !options.Only.Contains(scenario.Name)) continue;
                Console.Write($"  {scenario.Name,-34}");
                var output = Path.Combine(work, scenario.Name);
                Directory.CreateDirectory(output);
                // Each scenario runs in a fresh process so peak RSS is attributable to it.
                var result = await RunInChildAsync(scenario.Name, packagePath, output, args);
                var tree = TestPackages.HashTree(output);
                reference ??= tree;
                result = result with { OutputMatches = tree.Count == reference.Count && tree.All(pair => reference.TryGetValue(pair.Key, out var hash) && hash == pair.Value) };
                results.Add(result);
                Console.WriteLine($"{result.Seconds,8:F2}s  {result.Throughput / 1048576,7:F2} MiB/s  requests={result.SourceRequests,-6} match={result.OutputMatches}");
                Directory.Delete(output, recursive: true);
            }

            var random = await RandomAccessAsync(packagePath, options);
            var report = Render(options, packageLength, files.Count, payload, results, random);
            Console.WriteLine();
            Console.WriteLine(report);
            if (options.Output is { } path) await File.WriteAllTextAsync(path, report);
            return results.All(result => result.OutputMatches) ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private sealed record Scenario(string Name, string Description, Func<string, BenchmarkOptions, Task<(Stream Source, Func<SourceStatisticsSnapshot?> Stats, IDisposable? Server)>> Open,
        bool Legacy, int Workers, ExtractionOrder Order);

    private static IEnumerable<Scenario> Scenarios(BenchmarkOptions o)
    {
        Task<(Stream, Func<SourceStatisticsSnapshot?>, IDisposable?)> Provider(string data, Func<SimulatedProviderStream, Stream> wrap)
        {
            var provider = new SimulatedProviderStream(data, TimeSpan.FromMilliseconds(o.LatencyMs), o.BandwidthMiBps * 1048576L);
            var stream = wrap(provider);
            return Task.FromResult<(Stream, Func<SourceStatisticsSnapshot?>, IDisposable?)>((stream,
                () => provider.Snapshot(stream as ISourceStatisticsProvider), provider));
        }
        async Task<(Stream, Func<SourceStatisticsSnapshot?>, IDisposable?)> Http(string data, int transportWorkers, long perConnection)
        {
            var server = TestRangeServer.FromFile(data);
            server.Latency = TimeSpan.FromMilliseconds(o.LatencyMs);
            server.BandwidthPerConnection = perConnection;
            {
            }
            var stream = await RemotePackage.OpenAsync(server.Url(), new HttpRangeOptions { AllowInsecureHttp = true, Workers = transportWorkers });
            return (stream, () => stream.GetStatistics(), server);
        }
        long full = o.BandwidthMiBps * 1048576L, limited = full / 4;

        yield return new("original-buffered-alphabetical", "Base-commit extractor, BufferedStream(256 KiB), alphabetical, 1 worker",
            (d, _) => Provider(d, p => new BufferedStream(p, 256 * 1024)), Legacy: true, 1, ExtractionOrder.Alphabetical);
        yield return new("windowed-alphabetical-1w", "WindowedReadStream, alphabetical order, 1 worker",
            (d, _) => Provider(d, p => new WindowedReadStream(p)), false, 1, ExtractionOrder.Alphabetical);
        yield return new("windowed-locality-1w", "WindowedReadStream, locality order, 1 worker",
            (d, _) => Provider(d, p => new WindowedReadStream(p)), false, 1, ExtractionOrder.SourceLocality);
        yield return new("windowed-locality-4w", "WindowedReadStream, locality order, 4 workers",
            (d, _) => Provider(d, p => new WindowedReadStream(p)), false, 4, ExtractionOrder.SourceLocality);
        // HTTP. "fullrate": one connection can use the whole link. "limited": each connection is
        // capped at a quarter of it (typical when per-stream TCP throughput is the bottleneck).
        yield return new("http-1conn-fullrate-locality", $"HTTP ranges, 1 connection @ {o.BandwidthMiBps} MiB/s, locality, 4 workers",
            (d, _) => Http(d, 1, full), false, 4, ExtractionOrder.SourceLocality);
        yield return new("http-1conn-limited-locality", $"HTTP ranges, 1 connection @ {o.BandwidthMiBps / 4.0} MiB/s, locality, 4 workers",
            (d, _) => Http(d, 1, limited), false, 4, ExtractionOrder.SourceLocality);
        yield return new("http-4conn-limited-locality", $"HTTP ranges, 4 connections @ {o.BandwidthMiBps / 4.0} MiB/s each, locality, 4 workers",
            (d, _) => Http(d, 4, limited), false, 4, ExtractionOrder.SourceLocality);
        yield return new("http-4conn-limited-alphabetical", $"HTTP ranges, 4 connections @ {o.BandwidthMiBps / 4.0} MiB/s each, alphabetical, 4 workers",
            (d, _) => Http(d, 4, limited), false, 4, ExtractionOrder.Alphabetical);
    }

    private sealed record Result(string Name, string Description, double Seconds, long PayloadBytes, long SourceRequests,
        long SourceBytes, double CacheHitRate, long PeakRssAboveBaseline, long AllocatedBytes, long PeakBufferedBytes, double CreateCommitMs, bool OutputMatches)
    {
        public double Throughput => PayloadBytes / Math.Max(Seconds, 1e-9);
    }

    private static async Task<Result> RunInChildAsync(string scenario, string packagePath, string output, string[] parentArgs)
    {
        var self = Environment.ProcessPath!;
        var start = new ProcessStartInfo(self) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(self) == "dotnet") start.ArgumentList.Add(typeof(Program).Assembly.Location);
        for (int i = 0; i < parentArgs.Length; i++)
        {
            if (parentArgs[i] is "--out" or "--only") { i++; continue; }
            start.ArgumentList.Add(parentArgs[i]);
        }
        foreach (var arg in new[] { "--child", scenario, "--package", packagePath, "--output", output }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var line = stdout.Split('\n').FirstOrDefault(text => text.StartsWith("RESULT ", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Scenario {scenario} failed:\n{stdout}\n{stderr}");
        return System.Text.Json.JsonSerializer.Deserialize<Result>(line["RESULT ".Length..])!;
    }

    private static async Task<int> RunChildAsync(string name, BenchmarkOptions options)
    {
        var package = options.Package!;
        var scenario = Scenarios(options).Single(item => item.Name == name);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baselineRss = Memory.CurrentRss();
        Memory.ResetPeak();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        var (source, stats, server) = await scenario.Open(package, options);
        var destination = new TimedDestination(new LocalExtractionDestination(options.OutputDirectory!));
        var watch = Stopwatch.StartNew();
        var request = new ExtractionRequest(source, options.OutputDirectory!, Destination: destination, MaxFileWorkers: scenario.Workers)
        {
            Order = scenario.Order,
            SourceStatistics = source as ISourceStatisticsProvider,
        };
        var result = scenario.Legacy
            ? await new LegacyOpenOrbisPkgExtractor().ExtractAsync(request)
            : await new OpenOrbisPkgExtractor().ExtractAsync(request);
        watch.Stop();
        var snapshot = stats();
        long peak = Memory.PeakRss();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        await source.DisposeAsync();
        server?.Dispose();
        var outcome = new Result(scenario.Name, scenario.Description, watch.Elapsed.TotalSeconds, result.BytesExtracted,
            snapshot?.Requests ?? 0, snapshot?.BytesDownloaded ?? 0, snapshot?.CacheHitRate ?? 0,
            Math.Max(0, peak - baselineRss), allocated, snapshot?.PeakBufferedBytes ?? 0, destination.AverageMilliseconds, false);
        Console.WriteLine("RESULT " + System.Text.Json.JsonSerializer.Serialize(outcome));
        return 0;
    }

    private sealed record RandomResult(string Name, double Seconds, long Requests, long Bytes);

    /// <summary>Random and sequential 64 KiB reads through each buffering strategy.</summary>
    private static async Task<List<RandomResult>> RandomAccessAsync(string packagePath, BenchmarkOptions options)
    {
        var list = new List<RandomResult>();
        foreach (var pattern in new[] { "sequential", "random-local", "random-uniform" })
        foreach (var kind in new[] { "BufferedStream-256KiB", "WindowedReadStream-4MiBx8" })
        {
            long packageLength = new FileInfo(packagePath).Length;
            var provider = new SimulatedProviderStream(packagePath, TimeSpan.FromMilliseconds(options.LatencyMs), options.BandwidthMiBps * 1048576L);
            Stream stream = kind.StartsWith("Buffered") ? new BufferedStream(provider, 256 * 1024) : new WindowedReadStream(provider);
            var random = new Random(99);
            var buffer = new byte[64 * 1024];
            long position = 0, region = 0;
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 400; i++)
            {
                position = pattern switch
                {
                    "sequential" => (position + buffer.Length) % (packageLength - buffer.Length),
                    // Jumps within a few MiB of a slowly advancing region, like interleaved small files.
                    "random-local" => Math.Min(packageLength - buffer.Length, (region += 96 * 1024) + random.Next(0, 6 * 1024 * 1024)),
                    _ => random.NextInt64(0, packageLength - buffer.Length),
                };
                stream.Position = position;
                await stream.ReadExactlyAsync(buffer);
            }
            watch.Stop();
            list.Add(new RandomResult($"{pattern} / {kind}", watch.Elapsed.TotalSeconds, provider.Calls, provider.BytesRead));
            await stream.DisposeAsync();
        }
        return list;
    }

    private static string Render(BenchmarkOptions o, long packageLength, int files, long payload, List<Result> results, List<RandomResult> random)
    {
        var text = new StringBuilder();
        text.AppendLine("## Extraction benchmark (synthetic data)");
        text.AppendLine();
        text.AppendLine($"- Package: {packageLength / 1048576.0:F1} MiB, {files} payload files, {payload / 1048576.0:F1} MiB payload");
        text.AppendLine($"- Small files: {o.SmallFiles} × 0–{o.SmallFileMaxKiB} KiB; large files: {o.LargeFiles} × {o.LargeFileMiB} MiB");
        text.AppendLine($"- Simulated source: {o.LatencyMs} ms latency per read call/request, {o.BandwidthMiBps} MiB/s total bandwidth");
        text.AppendLine($"- Runtime: .NET {Environment.Version}, {Environment.ProcessorCount} logical CPUs, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
        text.AppendLine();
        text.AppendLine("Peak RSS is measured per scenario in a separate process (Linux VmHWM, reset just before the scenario starts; the package is read from disk, not held in memory); it includes the runtime, the extraction pipeline and, for HTTP scenarios, the in-process test server.");
        text.AppendLine();
        text.AppendLine("| Scenario | Time (s) | Payload MiB/s | Source requests | Source MiB read | Cache hit rate | Peak RSS above baseline (MiB) | Managed allocations (MiB) | Peak cache buffers (MiB) | Avg create+commit (ms) | Output identical |");
        text.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|:---:|");
        foreach (var r in results)
            text.AppendLine($"| `{r.Name}` — {r.Description} | {r.Seconds:F2} | {r.Throughput / 1048576:F2} | {r.SourceRequests} | {r.SourceBytes / 1048576.0:F1} | {r.CacheHitRate:P1} | {r.PeakRssAboveBaseline / 1048576.0:F1} | {r.AllocatedBytes / 1048576.0:F0} | {r.PeakBufferedBytes / 1048576.0:F1} | {r.CreateCommitMs:F2} | {(r.OutputMatches ? "yes" : "**NO**")} |");
        text.AppendLine();
        text.AppendLine("### Read-pattern microbenchmark (400 × 64 KiB reads)");
        text.AppendLine();
        text.AppendLine("| Pattern / buffering | Time (s) | Provider calls | Provider MiB read |");
        text.AppendLine("|---|---:|---:|---:|");
        foreach (var r in random)
            text.AppendLine($"| {r.Name} | {r.Seconds:F2} | {r.Requests} | {r.Bytes / 1048576.0:F1} |");
        return text.ToString();
    }

    private sealed class BenchmarkOptions
    {
        public int Directories = 24, SmallFiles = 3000, SmallFileMaxKiB = 64, LargeFiles = 4, LargeFileMiB = 16, LatencyMs = 15, BandwidthMiBps = 20;
        public string? Output, Child, Package, OutputDirectory;
        public HashSet<string> Only = [];

        public static BenchmarkOptions Parse(string[] args)
        {
            var o = new BenchmarkOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string Next() => args[++i];
                switch (args[i])
                {
                    case "--small": o.SmallFiles = int.Parse(Next()); break;
                    case "--directories": o.Directories = int.Parse(Next()); break;
                    case "--small-max-kib": o.SmallFileMaxKiB = int.Parse(Next()); break;
                    case "--large": o.LargeFiles = int.Parse(Next()); break;
                    case "--large-mib": o.LargeFileMiB = int.Parse(Next()); break;
                    case "--latency-ms": o.LatencyMs = int.Parse(Next()); break;
                    case "--bandwidth-mibps": o.BandwidthMiBps = int.Parse(Next()); break;
                    case "--out": o.Output = Next(); break;
                    case "--only": o.Only = Next().Split(',').ToHashSet(); break;
                    case "--child": o.Child = Next(); break;
                    case "--package": o.Package = Next(); break;
                    case "--output": o.OutputDirectory = Next(); break;
                    default: throw new ArgumentException($"Unknown option {args[i]}");
                }
            }
            return o;
        }
    }
}

/// <summary>
/// Models a remote document provider (SAF/RSAF): every read call pays a round-trip latency
/// plus transfer time at a fixed bandwidth. Seeking is free; calls are serialized.
/// </summary>
public sealed class SimulatedProviderStream(string path, TimeSpan latency, long bytesPerSecond) : Stream
{
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    private readonly long length = new FileInfo(path).Length;
    private readonly object sync = new();
    private long position;
    public long Calls;
    public long BytesRead;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        lock (sync)
        {
            int n = (int)Math.Max(0, Math.Min(buffer.Length, length - position));
            var delay = latency + TimeSpan.FromSeconds((double)n / bytesPerSecond);
            if (delay > TimeSpan.Zero) PreciseSleep(delay);
            for (int done = 0; done < n;)
                done += RandomAccess.Read(file, buffer.Slice(done, n - done), position + done);
            position += n;
            Interlocked.Increment(ref Calls);
            Interlocked.Add(ref BytesRead, n);
            return n;
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Read(buffer.Span));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        Task.FromResult(Read(buffer.AsSpan(offset, count)));

    private static void PreciseSleep(TimeSpan delay)
    {
        var watch = Stopwatch.StartNew();
        if (delay > TimeSpan.FromMilliseconds(2)) Thread.Sleep(delay - TimeSpan.FromMilliseconds(1));
        while (watch.Elapsed < delay) Thread.SpinWait(50);
    }

    public SourceStatisticsSnapshot Snapshot(ISourceStatisticsProvider? cache)
    {
        var inner = cache?.GetStatistics();
        return (inner ?? new SourceStatisticsSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, TimeSpan.Zero, 0, 0, TimeSpan.Zero))
            with { Requests = Calls, BytesDownloaded = BytesRead };
    }

    public override long Seek(long offset, SeekOrigin origin) => position = origin switch
    {
        SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, _ => length + offset,
    };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) file.Dispose(); base.Dispose(disposing); }
}

/// <summary>Measures destination create and commit latency.</summary>
public sealed class TimedDestination(LocalExtractionDestination inner) : IResumableExtractionDestination
{
    private long ticks, operations;
    private IExtractionDestination Inner => inner;
    public double AverageMilliseconds => operations == 0 ? 0 : (double)ticks / Stopwatch.Frequency * 1000 / operations;
    public bool SupportsConcurrentWrites => true;
    public string? Identity => Inner.Identity;
    public long? GetAvailableFreeSpace() => Inner.GetAvailableFreeSpace();
    public Task<bool> TryDeleteStalePartialAsync(string relativePath, CancellationToken cancellationToken = default) => Inner.TryDeleteStalePartialAsync(relativePath, cancellationToken);
    public Task<Stream?> OpenExistingFileAsync(string relativePath, CancellationToken cancellationToken = default) => inner.OpenExistingFileAsync(relativePath, cancellationToken);
    public Task<Stream> CreateTemporaryFileAsync(string relativePath, CancellationToken cancellationToken = default) => Time(() => inner.CreateTemporaryFileAsync(relativePath, cancellationToken));
    public Task CommitAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) => Time(async () => { await inner.CommitAsync(temporaryFile, relativePath, cancellationToken); return 0; });
    public Task DeleteTemporaryFileAsync(Stream temporaryFile, CancellationToken cancellationToken = default) => inner.DeleteTemporaryFileAsync(temporaryFile, cancellationToken);

    private async Task<T> Time<T>(Func<Task<T>> operation)
    {
        var started = Stopwatch.GetTimestamp();
        try { return await operation(); }
        finally
        {
            Interlocked.Add(ref ticks, Stopwatch.GetTimestamp() - started);
            Interlocked.Increment(ref operations);
        }
    }
}

/// <summary>Process memory probes (Linux /proc; falls back to Process counters elsewhere).</summary>
internal static class Memory
{
    public static long CurrentRss() => ReadStatus("VmRSS:") ?? Process.GetCurrentProcess().WorkingSet64;
    public static long PeakRss() => ReadStatus("VmHWM:") ?? Process.GetCurrentProcess().PeakWorkingSet64;

    /// <summary>Resets VmHWM to the current RSS (Linux 4.0+), so the peak covers only the scenario.</summary>
    public static void ResetPeak()
    {
        try { File.WriteAllText("/proc/self/clear_refs", "5"); } catch { }
    }

    private static long? ReadStatus(string key)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
                if (line.StartsWith(key, StringComparison.Ordinal))
                    return long.Parse(line[key.Length..].Trim().Split(' ')[0]) * 1024;
        }
        catch { }
        return null;
    }
}
