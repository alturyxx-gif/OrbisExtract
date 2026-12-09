using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace OrbisExtract.Tests;

/// <summary>Local HTTP range server with fault injection, latency and bandwidth limits.</summary>
public sealed class TestRangeServer : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task loop;
    /// <summary>Served content: an in-memory array or a file read with positional I/O.</summary>
    private sealed class Content(long length, Action<long, Memory<byte>> read)
    {
        public long Length { get; } = length;
        public void Read(long offset, Memory<byte> destination) => read(offset, destination);
        public static Content Of(byte[] bytes) => new(bytes.Length, (offset, destination) => bytes.AsMemory((int)offset, destination.Length).CopyTo(destination));
    }

    private Content data;
    private int requestCount;
    private Microsoft.Win32.SafeHandles.SafeFileHandle? file;

    /// <summary>Serves a file without loading it into memory (for packages larger than 2 GiB).</summary>
    public static TestRangeServer FromFile(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = RandomAccess.GetLength(handle);
        var server = new TestRangeServer(new Content(length, (offset, destination) => RandomAccess.Read(handle, destination.Span, offset)));
        server.file = handle;
        return server;
    }

    public TestRangeServer(byte[] data) : this(Content.Of(data)) { }

    private TestRangeServer(Content data)
    {
        this.data = data;
        int port = FreePort();
        // http.sys on Windows allows non-elevated "localhost" registrations; elsewhere use IPv4 directly.
        Prefix = OperatingSystem.IsWindows() ? $"http://localhost:{port}/" : $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(Prefix);
        listener.Start();
        loop = Task.Run(AcceptLoopAsync);
    }

    public string Prefix { get; }
    public Uri Url(string name = "game.pkg", string? query = "token=secret-value") =>
        new($"{Prefix}{name}{(query is null ? "" : "?" + query)}");

    public string ETag { get; set; } = "\"v1\"";
    public DateTimeOffset? LastModified { get; set; } = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public TimeSpan Latency { get; set; }
    /// <summary>Bytes per second for each response body; 0 = unlimited.</summary>
    public long BandwidthPerConnection { get; set; }
    public bool IgnoreRange { get; set; }
    public bool ShiftRange { get; set; }
    /// <summary>Number of upcoming range requests to answer with 503 + Retry-After.</summary>
    public int FailNext;
    public int RetryAfterSeconds { get; set; }
    /// <summary>Number of upcoming range requests whose connection is cut mid-body.</summary>
    public int DropNext;
    /// <summary>Requests that stall until cancelled (for timeout tests).</summary>
    public int StallNext;
    public int RequestCount => Volatile.Read(ref requestCount);
    public long BytesServed;
    public ConcurrentDictionary<long, int> RequestsByOffset { get; } = new();
    public ConcurrentQueue<string> RawRequests { get; } = new();
    public int MaxConcurrent;
    private int concurrent;

    public void Replace(byte[] next, string etag) { data = Content.Of(next); ETag = etag; LastModified = LastModified?.AddMinutes(1); }

    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        int now = Interlocked.Increment(ref concurrent);
        int max;
        while (now > (max = Volatile.Read(ref MaxConcurrent)) && Interlocked.CompareExchange(ref MaxConcurrent, now, max) != max) { }
        var response = context.Response;
        try
        {
            Interlocked.Increment(ref requestCount);
            RawRequests.Enqueue(context.Request.RawUrl ?? "");
            if (Latency > TimeSpan.Zero) await Task.Delay(Latency, stop.Token);
            var snapshot = data;
            response.Headers["ETag"] = ETag;
            if (LastModified is { } modified) response.Headers["Last-Modified"] = modified.ToString("R");
            response.Headers["Accept-Ranges"] = "bytes";
            var rangeHeader = context.Request.Headers["Range"];
            var ifRange = context.Request.Headers["If-Range"];
            bool stale = ifRange is not null && ifRange.StartsWith('"') && ifRange != ETag;

            if (rangeHeader is null || IgnoreRange || stale)
            {
                response.StatusCode = 200;
                response.ContentLength64 = snapshot.Length;
                await WriteAsync(response, snapshot, 0, (int)Math.Min(snapshot.Length, 64 * 1024));
                response.Abort();
                return;
            }
            if (Interlocked.Decrement(ref FailNext) >= 0)
            {
                response.StatusCode = 503;
                if (RetryAfterSeconds > 0) response.Headers["Retry-After"] = RetryAfterSeconds.ToString();
                response.Close();
                return;
            }
            if (Interlocked.Decrement(ref StallNext) >= 0)
            {
                await Task.Delay(Timeout.Infinite, stop.Token);
                return;
            }

            var spec = rangeHeader["bytes=".Length..].Split('-');
            long from = long.Parse(spec[0]);
            long to = Math.Min(long.Parse(spec[1]), snapshot.Length - 1);
            if (from >= snapshot.Length)
            {
                response.StatusCode = 416;
                response.Close();
                return;
            }
            RequestsByOffset.AddOrUpdate(from, 1, (_, count) => count + 1);
            if (ShiftRange) { from += 1; to = Math.Min(to + 1, snapshot.Length - 1); }
            int count = (int)(to - from + 1);
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {from}-{to}/{snapshot.Length}";
            response.ContentLength64 = count;
            if (Interlocked.Decrement(ref DropNext) >= 0)
            {
                await WriteAsync(response, snapshot, from, count / 2);
                response.Abort();
                return;
            }
            await WriteAsync(response, snapshot, from, count);
            response.Close();
        }
        catch
        {
            try { response.Abort(); } catch { }
        }
        finally
        {
            Interlocked.Decrement(ref concurrent);
        }
    }

    private async Task WriteAsync(HttpListenerResponse response, Content snapshot, long offset, int count)
    {
        const int Chunk = 64 * 1024;
        var watch = Stopwatch.StartNew();
        var buffer = new byte[Chunk];
        long sent = 0;
        while (sent < count)
        {
            int n = (int)Math.Min(Chunk, count - sent);
            snapshot.Read(offset + sent, buffer.AsMemory(0, n));
            await response.OutputStream.WriteAsync(buffer.AsMemory(0, n), stop.Token);
            sent += n;
            Interlocked.Add(ref BytesServed, n);
            if (BandwidthPerConnection > 0)
            {
                var due = TimeSpan.FromSeconds((double)sent / BandwidthPerConnection);
                if (due > watch.Elapsed) await Task.Delay(due - watch.Elapsed, stop.Token);
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { listener.Stop(); listener.Close(); } catch { }
        try { loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
        file?.Dispose();
    }
}
