using OrbisExtract.Core;
using OrbisExtract.Core.IO;
using OrbisExtract.Core.Remote;

namespace OrbisExtract.Tests;

public sealed class HttpRangeTransportTests
{
    private const int Block = 64 * 1024;

    private static byte[] Data(int length, int seed = 11)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static HttpRangeOptions Options(int workers = 4) => new()
    {
        AllowInsecureHttp = true,
        BlockSize = Block,
        Workers = workers,
        PrefetchBytes = 4L * Block,
        MaxBufferedBytes = 16L * Block,
        InitialBackoff = TimeSpan.FromMilliseconds(5),
        MaxBackoff = TimeSpan.FromMilliseconds(50),
        RequestTimeout = TimeSpan.FromSeconds(5),
        MaxRetries = 5,
    };

    [Fact]
    public async Task ReadsValidRangesSequentiallyAndRandomly()
    {
        var data = Data(20 * Block + 333);
        using var server = new TestRangeServer(data);
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options());
        Assert.Equal(data.Length, stream.Length);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Assert.Equal(data, copy.ToArray());

        var buffer = new byte[5000];
        foreach (var offset in new[] { 3 * Block - 100, 19 * Block + 1, 7 })
        {
            stream.Position = offset;
            await stream.ReadExactlyAsync(buffer);
            Assert.Equal(data.AsSpan(offset, 5000).ToArray(), buffer);
        }
        // The whole object was never requested in one response.
        Assert.True(server.BytesServed <= data.Length + 16L * Block);
    }

    [Fact]
    public async Task RejectsUnexpectedFullResponses()
    {
        using var server = new TestRangeServer(Data(4 * Block)) { IgnoreRange = true };
        var error = await Assert.ThrowsAsync<RemoteSourceException>(() => HttpRangeFetcher.OpenAsync(server.Url(), Options()));
        Assert.Contains("range", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret-value", error.Message);
    }

    [Fact]
    public async Task RejectsMismatchedContentRange()
    {
        var data = Data(4 * Block);
        using var server = new TestRangeServer(data);
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options());
        server.ShiftRange = true;
        stream.Position = Block;
        await Assert.ThrowsAsync<RemoteSourceException>(() => stream.ReadExactlyAsync(new byte[10]).AsTask());
    }

    [Fact]
    public async Task RetriesInterruptedConnectionsAndServerErrors()
    {
        var data = Data(6 * Block);
        using var server = new TestRangeServer(data);
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options(workers: 1));
        server.DropNext = 2;
        server.FailNext = 2;
        var copy = new byte[data.Length];
        await stream.ReadExactlyAsync(copy);
        Assert.Equal(data, copy);
        Assert.True(stream.GetStatistics().Retries >= 4);
    }

    [Fact]
    public async Task HonorsRetryAfter()
    {
        using var server = new TestRangeServer(Data(2 * Block)) { RetryAfterSeconds = 1 };
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options(workers: 1));
        server.FailNext = 1;
        var started = DateTime.UtcNow;
        await stream.ReadExactlyAsync(new byte[10]);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromMilliseconds(900));
        Assert.Equal(TimeSpan.FromSeconds(1), HttpRangeFetcher.RetryDelay(Options(), 0, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task TimesOutStalledRequestsAndGivesUpAfterMaxRetries()
    {
        using var server = new TestRangeServer(Data(2 * Block));
        var options = Options(workers: 1) with { RequestTimeout = TimeSpan.FromMilliseconds(200), MaxRetries = 1 };
        await using var stream = await RemotePackage.OpenAsync(server.Url(), options);
        server.StallNext = 10;
        var error = await Assert.ThrowsAsync<RemoteSourceException>(() => stream.ReadExactlyAsync(new byte[10]).AsTask());
        Assert.True(error.IsTransient);
        Assert.Equal(1, stream.GetStatistics().Retries);
    }

    [Fact]
    public async Task DetectsRemoteObjectChanges()
    {
        var data = Data(4 * Block);
        using var server = new TestRangeServer(data);
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options(workers: 1) with { PrefetchBytes = 0 });
        await stream.ReadExactlyAsync(new byte[10]);
        server.Replace(Data(4 * Block, 99), "\"v2\"");
        stream.Position = 3 * Block;
        await Assert.ThrowsAsync<RemoteObjectChangedException>(() => stream.ReadExactlyAsync(new byte[10]).AsTask());
    }

    [Fact]
    public async Task ConcurrentReadsAreDeduplicatedAndUseParallelConnections()
    {
        var data = Data(16 * Block);
        using var server = new TestRangeServer(data) { Latency = TimeSpan.FromMilliseconds(50) };
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options(workers: 4) with { PrefetchBytes = 0 });
        var tasks = Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
        {
            long offset = (i % 8) * (long)Block + i;
            var buffer = new byte[2000];
            Assert.Equal(2000, await stream.ReadAtAsync(offset, buffer));
            Assert.Equal(data.AsSpan((int)offset, 2000).ToArray(), buffer);
        }));
        await Task.WhenAll(tasks);
        // One request per block; offset 0 also served the length probe.
        Assert.Equal(8, server.RequestsByOffset.Count);
        Assert.All(server.RequestsByOffset, pair => Assert.Equal(pair.Key == 0 ? 2 : 1, pair.Value));
        Assert.True(server.MaxConcurrent >= 2, $"max concurrent {server.MaxConcurrent}");
    }

    [Fact]
    public async Task DisposingDuringPrefetchCancelsOutstandingRequests()
    {
        using var server = new TestRangeServer(Data(64 * Block)) { Latency = TimeSpan.FromMilliseconds(200) };
        var stream = await RemotePackage.OpenAsync(server.Url(), Options(workers: 4) with { PrefetchBytes = 8L * Block });
        var buffer = new byte[Block];
        await stream.ReadExactlyAsync(buffer);
        await stream.ReadExactlyAsync(buffer);
        var started = DateTime.UtcNow;
        await stream.DisposeAsync();
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Equal(0, stream.GetStatistics().OutstandingRequests);
    }

    [Fact]
    public async Task CancellingAReadDuringPrefetchLeavesTheStreamUsable()
    {
        var data = Data(32 * Block);
        using var server = new TestRangeServer(data) { Latency = TimeSpan.FromMilliseconds(100) };
        await using var stream = await RemotePackage.OpenAsync(server.Url(), Options());
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadExactlyAsync(new byte[10], cancel.Token).AsTask());
        stream.Position = 0;
        var buffer = new byte[3 * Block];
        await stream.ReadExactlyAsync(buffer);
        Assert.Equal(data[..buffer.Length], buffer);
    }

    [Fact]
    public void RedactsCredentialsAndQueryStrings()
    {
        var redacted = UrlRedactor.Redact(new Uri("https://user:pass@example.com/files/game.pkg?X-Amz-Signature=abc&token=def#frag"));
        Assert.Equal("https://example.com/files/game.pkg?…", redacted);
        Assert.Equal("game.pkg", UrlRedactor.FileName(new Uri("https://example.com/files/game.pkg?token=1")));
        Assert.Throws<ArgumentException>(() => HttpRangeFetcher.ValidateUri(new Uri("http://example.com/a.pkg")));
        Assert.Throws<ArgumentException>(() => HttpRangeFetcher.ValidateUri(new Uri("ftp://example.com/a.pkg")));
        HttpRangeFetcher.ValidateUri(new Uri("https://example.com/a.pkg"));
    }
}
