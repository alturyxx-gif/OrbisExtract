using OrbisExtract.Core;
using OrbisExtract.Core.Recovery;
using OrbisExtract.Core.Remote;
using OrbisExtract.Infrastructure.OpenOrbis;

namespace OrbisExtract.Tests;

public sealed class RecoveryAndConcurrencyTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("orbisextract-recovery-").FullName;
    private static readonly Lazy<(byte[] Package, Dictionary<string, byte[]> Files)> Fixture = new(() =>
    {
        var package = TestPackages.Build(new TestPackages.Spec(SmallFiles: 120, LargeFiles: 3, LargeFileSize: 2 * 1024 * 1024 + 11), out var files);
        return (package, files);
    });

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    private static MemoryStream Package() => new(Fixture.Value.Package, writable: false);

    private static void AssertPayload(string output)
    {
        foreach (var (path, bytes) in Fixture.Value.Files)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(output, path)));
        Assert.Empty(Directory.GetFiles(output, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SingleAndMultiWorkerAndBothOrdersProduceIdenticalOutput()
    {
        var hashes = new List<Dictionary<string, string>>();
        foreach (var (workers, order, file) in new[]
        {
            (1, ExtractionOrder.Alphabetical, false),
            (1, ExtractionOrder.SourceLocality, false),
            (4, ExtractionOrder.SourceLocality, false),
            (4, ExtractionOrder.SourceLocality, true),
            (8, ExtractionOrder.Alphabetical, true),
        })
        {
            var output = Dir($"out-{workers}-{order}-{file}");
            Stream source = Package();
            if (file)
            {
                var path = Path.Combine(root, $"pkg-{workers}-{order}.pkg");
                await File.WriteAllBytesAsync(path, Fixture.Value.Package);
                source = File.OpenRead(path);
            }
            await using (source)
            {
                var result = await new OpenOrbisPkgExtractor().ExtractAsync(
                    new ExtractionRequest(source, output, MaxFileWorkers: workers) { Order = order });
                Assert.Contains($"file-workers={workers};", result.PerformanceSummary);
            }
            AssertPayload(output);
            hashes.Add(TestPackages.HashTree(output));
        }
        Assert.All(hashes, tree => Assert.Equal(hashes[0], tree));
    }

    [Fact]
    public async Task WindowedRemoteSourceMatchesLocalOutputWithBoundedDownloads()
    {
        using var server = new TestRangeServer(Fixture.Value.Package) { Latency = TimeSpan.FromMilliseconds(2) };
        var options = new HttpRangeOptions
        {
            AllowInsecureHttp = true, BlockSize = 256 * 1024, Workers = 4,
            PrefetchBytes = 2 * 1024 * 1024, MaxBufferedBytes = 4 * 1024 * 1024,
        };
        await using var remote = await RemotePackage.OpenAsync(server.Url(), options);
        var output = Dir("remote");
        var result = await new OpenOrbisPkgExtractor().ExtractAsync(new ExtractionRequest(remote, output, MaxFileWorkers: 4)
        {
            SourceStatistics = remote,
        });
        AssertPayload(output);
        var stats = Assert.IsType<OrbisExtract.Core.IO.SourceStatisticsSnapshot>(result.SourceStatistics);
        Assert.True(stats.PeakBufferedBytes <= 4 * 1024 * 1024 + 4 * 256 * 1024, $"peak {stats.PeakBufferedBytes}");
        Assert.True(server.BytesServed < 3L * Fixture.Value.Package.Length, $"served {server.BytesServed}");
        Assert.DoesNotContain(server.RawRequests, request => !request.Contains("token=secret-value"));
    }

    [Fact]
    public async Task CheckpointResumeSkipsVerifiedFilesWithoutReadingTheirSourceAgain()
    {
        var output = Dir("journal");
        var store = new FileExtractionJournalStore(Dir("state"));
        using var cancel = new CancellationTokenSource();
        int completedBeforeCancel = 0;
        var progress = new CallbackProgress(p =>
        {
            if (p.FilesCompleted >= 60 && completedBeforeCancel == 0)
            {
                completedBeforeCancel = (int)p.FilesCompleted;
                cancel.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output) { Journal = store, ProgressInterval = TimeSpan.Zero }, progress, cancel.Token));
        Assert.NotEmpty(store.ListUnfinished());

        using var counted = new WindowedReadStreamTests.CountingStream(Fixture.Value.Package);
        var result = await new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(counted, output, ResumeExistingFiles: true) { Journal = store });
        AssertPayload(output);
        Assert.True(result.FilesSkipped >= 55, $"skipped {result.FilesSkipped}");
        // Completed files were verified from the checkpoint hash, not against the source.
        Assert.Contains("verified-against-source=0;", result.PerformanceSummary);
        Assert.Empty(store.ListUnfinished());
    }

    [Fact]
    public async Task RestartAfterSimulatedProcessTerminationRecoversPartialFilesAndTornJournal()
    {
        var output = Dir("crash");
        var stateDir = Dir("crash-state");
        var store = new FileExtractionJournalStore(stateDir);
        using var cancel = new CancellationTokenSource();
        var progress = new CallbackProgress(p => { if (p.FilesCompleted >= 30) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output) { Journal = store, ProgressInterval = TimeSpan.Zero }, progress, cancel.Token));

        // Simulate what a killed process leaves behind: a torn journal record and partial temp files
        // (no cleanup ran), one of them for a file the checkpoint never recorded.
        var log = Directory.GetFiles(stateDir, "progress.log", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(log, "{\"k\":\"d\",\"p\":\"data/dir00/torn");
        var victim = Fixture.Value.Files.Keys.Order(StringComparer.Ordinal).Last();
        var victimPath = Path.Combine(output, victim);
        Directory.CreateDirectory(Path.GetDirectoryName(victimPath)!);
        var partial = Path.Combine(Path.GetDirectoryName(victimPath)!, LocalExtractionDestination.PartialName(victim));
        await File.WriteAllBytesAsync(partial, new byte[] { 1, 2, 3 });
        File.Delete(victimPath);

        var result = await new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output, ResumeExistingFiles: true, MaxFileWorkers: 4) { Journal = store });
        AssertPayload(output);
        Assert.False(File.Exists(partial));
        Assert.True(result.FilesSkipped > 0);
    }

    [Fact]
    public async Task CorruptedOrMismatchedCheckpointsAreRejectedAndSourceVerificationIsUsed()
    {
        var output = Dir("corrupt");
        var stateDir = Dir("corrupt-state");
        var store = new FileExtractionJournalStore(stateDir);
        using var cancel = new CancellationTokenSource();
        var progress = new CallbackProgress(p => { if (p.FilesCompleted >= 20) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output) { Journal = store, ProgressInterval = TimeSpan.Zero }, progress, cancel.Token));
        var header = Directory.GetFiles(stateDir, "header.json", SearchOption.AllDirectories).Single();
        var text = await File.ReadAllTextAsync(header);
        await File.WriteAllTextAsync(header, text.Replace("\"Length\":", "\"Length\":1"));

        var destination = new LocalExtractionDestination(output, failOnExistingFiles: true);
        var journal = await store.OpenAsync(((IExtractionDestination)destination).Identity!,
            new SourceIdentity("x", Fixture.Value.Package.Length, HeaderDigest: "AA"), [new("a", 1)]);
        Assert.Equal("checkpoint is corrupted", journal.RejectedReason);
        await journal.DisposeAsync();

        var result = await new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output, ResumeExistingFiles: true) { Journal = store });
        AssertPayload(output);
        // Without a trusted checkpoint, existing files are verified against the package.
        Assert.DoesNotContain("verified-against-source=0;", result.PerformanceSummary);
    }

    [Fact]
    public async Task ChangedSourceInvalidatesCheckpoint()
    {
        var store = new FileExtractionJournalStore(Dir("identity"));
        var first = await store.OpenAsync("dest", new SourceIdentity("a", 100, "C", "D1"), [new("x", 1)]);
        first.MarkCompleted("x", 1, new byte[32]);
        await first.DisposeAsync();
        var same = await store.OpenAsync("dest", new SourceIdentity("renamed", 100, "C", "D1"), [new("x", 1)]);
        Assert.True(same.TryGetCompleted("x", out _));
        await same.DisposeAsync();
        var changed = await store.OpenAsync("dest", new SourceIdentity("a", 100, "C", "D2"), [new("x", 1)]);
        Assert.Equal("package header changed", changed.RejectedReason);
        Assert.False(changed.TryGetCompleted("x", out _));
        await changed.DisposeAsync();
    }

    [Fact]
    public async Task TwoJobsCannotModifyTheSameDestination()
    {
        var store = new FileExtractionJournalStore(Dir("locks"));
        var held = await store.OpenAsync("dest", new SourceIdentity("a", 1, HeaderDigest: "x"), []);
        await Assert.ThrowsAsync<DestinationBusyException>(() => store.OpenAsync("dest", new SourceIdentity("b", 1, HeaderDigest: "y"), []));
        await held.DisposeAsync();
        await (await store.OpenAsync("dest", new SourceIdentity("b", 1, HeaderDigest: "y"), [])).DisposeAsync();
    }

    [Fact]
    public async Task CheckpointsNeverContainUrlsOrTokens()
    {
        using var server = new TestRangeServer(Fixture.Value.Package);
        await using var remote = await RemotePackage.OpenAsync(server.Url(query: "sig=TOPSECRET"), new HttpRangeOptions { AllowInsecureHttp = true });
        var fetcherInfo = UrlRedactor.Redact(server.Url(query: "sig=TOPSECRET"));
        var stateDir = Dir("secret-state");
        using var cancel = new CancellationTokenSource();
        var progress = new CallbackProgress(p => { if (p.FilesCompleted >= 10) cancel.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(remote, Dir("secret-out"))
            {
                Journal = new FileExtractionJournalStore(stateDir),
                SourceIdentity = new SourceIdentity(fetcherInfo, remote.Length, ETag: "\"v1\""),
                ProgressInterval = TimeSpan.Zero,
            }, progress, cancel.Token));
        foreach (var file in Directory.GetFiles(stateDir, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("TOPSECRET", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task StopsBeforeExhaustingStorage()
    {
        var output = Dir("full");
        var destination = new LimitedSpaceDestination(output, freeBytes: 1024 * 1024);
        var error = await Assert.ThrowsAsync<InsufficientStorageException>(() => new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output, Destination: destination) { MinimumFreeSpace = 0 }));
        Assert.Contains("Espaço insuficiente", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(output));
    }

    [Fact]
    public async Task RejectsUnsafeAndSymlinkedDestinationPaths()
    {
        var items = new[] { new ExtractionItem("../escape.bin", 1, 0, () => new MemoryStream(new byte[1])) };
        await Assert.ThrowsAsync<PkgExtractionException>(() => ExtractionEngine.RunAsync(
            new ExtractionEngine.Plan(items, true), new ExtractionRequest(Stream.Null, Dir("unsafe")), null, default));
        Assert.False(File.Exists(Path.Combine(root, "escape.bin")));

        if (OperatingSystem.IsWindows()) return;
        var output = Dir("linked");
        var outside = Dir("outside");
        Directory.CreateSymbolicLink(Path.Combine(output, "data"), outside);
        var error = await Assert.ThrowsAsync<PkgExtractionException>(() => new OpenOrbisPkgExtractor().ExtractAsync(
            new ExtractionRequest(Package(), output)));
        Assert.Contains("link", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task PreservesUnrelatedFilesAndReportsByteProgressWithEta()
    {
        var output = Dir("unrelated");
        await File.WriteAllTextAsync(Path.Combine(output, "notes.txt"), "mine");
        var reports = new List<ExtractionProgress>();
        await new OpenOrbisPkgExtractor().ExtractAsync(new ExtractionRequest(Package(), output, ResumeExistingFiles: true, MaxFileWorkers: 4)
        { ProgressInterval = TimeSpan.Zero }, new CallbackProgress(p => { lock (reports) reports.Add(p); }));
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(output, "notes.txt")));
        AssertPayload(output);
        Assert.Contains(reports, p => p.Phase == ExtractionPhase.Extracting && p.BytesTotal > 0);
        Assert.Equal(ExtractionPhase.Completed, reports[^1].Phase);
        Assert.Equal(0, reports[^1].FilesRemaining);
        Assert.True(reports.Max(p => p.ActiveWorkers) >= 1);
    }

    private sealed class LimitedSpaceDestination(string root, long freeBytes) : IResumableExtractionDestination
    {
        private readonly LocalExtractionDestination inner = new(root);
        public long? GetAvailableFreeSpace() => freeBytes;
        public string Identity => "limited:" + root;
        public Task<Stream?> OpenExistingFileAsync(string relativePath, CancellationToken cancellationToken = default) => inner.OpenExistingFileAsync(relativePath, cancellationToken);
        public Task<Stream> CreateTemporaryFileAsync(string relativePath, CancellationToken cancellationToken = default) => inner.CreateTemporaryFileAsync(relativePath, cancellationToken);
        public Task CommitAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) => inner.CommitAsync(temporaryFile, relativePath, cancellationToken);
        public Task DeleteTemporaryFileAsync(Stream temporaryFile, CancellationToken cancellationToken = default) => inner.DeleteTemporaryFileAsync(temporaryFile, cancellationToken);
    }

    private sealed class CallbackProgress(Action<ExtractionProgress> callback) : IProgress<ExtractionProgress>
    {
        public void Report(ExtractionProgress value) => callback(value);
    }
}
