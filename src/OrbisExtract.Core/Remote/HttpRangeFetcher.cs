using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using OrbisExtract.Core.IO;

namespace OrbisExtract.Core.Remote;

public sealed record HttpRangeOptions
{
    public const int DefaultBlockSize = 4 * 1024 * 1024;
    public int Workers { get; init; } = 4;
    public int BlockSize { get; init; } = DefaultBlockSize;
    public long PrefetchBytes { get; init; } = 32L * 1024 * 1024;
    public long MaxBufferedBytes { get; init; } = 128L * 1024 * 1024;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxRetries { get; init; } = 5;
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Upper bound on a server-requested Retry-After delay.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(2);
    public bool AllowInsecureHttp { get; init; }

    /// <summary>Cache options matching these transport settings.</summary>
    public WindowedReadStreamOptions ToStreamOptions(MemoryBudget? budget = null) => new()
    {
        BlockSize = BlockSize,
        CacheBlocks = (int)Math.Max(Workers + 1, MaxBufferedBytes / BlockSize),
        PrefetchBytes = PrefetchBytes,
        Workers = Workers,
        Budget = budget,
        OwnsSource = true,
    };
}

/// <summary>Identity and validators of a remote object, safe to persist (no credentials).</summary>
public sealed record RemoteObjectInfo(string RedactedUrl, long Length, string? ETag, DateTimeOffset? LastModified, bool StrongETag);

public class RemoteSourceException : IOException
{
    public RemoteSourceException(string message, bool transient, Exception? inner = null) : base(message, inner) => IsTransient = transient;
    public bool IsTransient { get; }
}

public sealed class RemoteObjectChangedException(string message) : RemoteSourceException(message, transient: false);

/// <summary>
/// Random-access reads of an authorized HTTPS object with Range requests. Responses must be
/// 206 with a Content-Range that exactly matches the request; a 200 full-body response is
/// rejected rather than downloaded. ETag/Last-Modified are pinned when the source is opened and
/// every later response is checked against them, so a replaced object fails fast instead of
/// mixing bytes from two versions.
/// </summary>
public sealed class HttpRangeFetcher : IRangeFetcher
{
    private readonly HttpClient client;
    private readonly bool ownsClient;
    private readonly Uri uri;
    private readonly HttpRangeOptions options;

    private HttpRangeFetcher(HttpClient client, bool ownsClient, Uri uri, HttpRangeOptions options, RemoteObjectInfo info)
    {
        this.client = client;
        this.ownsClient = ownsClient;
        this.uri = uri;
        this.options = options;
        Info = info;
    }

    public RemoteObjectInfo Info { get; }
    public long Length => Info.Length;
    public int MaxConcurrency => Math.Max(1, options.Workers);

    /// <summary>Creates a client tuned for range requests: pooled keep-alive connections, no auto-decompression.</summary>
    public static HttpClient CreateClient(HttpRangeOptions? options = null)
    {
        options ??= new HttpRangeOptions();
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = Math.Max(2, options.Workers + 1),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = options.RequestTimeout,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        // Per-request timeouts are enforced by the fetcher; the client timeout is only a backstop.
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static async Task<HttpRangeFetcher> OpenAsync(Uri uri, HttpRangeOptions? options = null,
        HttpClient? client = null, SourceStatistics? statistics = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        options ??= new HttpRangeOptions();
        ValidateUri(uri, options);
        bool owns = client is null;
        client ??= CreateClient(options);
        try
        {
            statistics ??= new SourceStatistics();
            var info = await ExecuteWithRetryAsync(options, statistics, ct => ProbeAsync(client, uri, options, ct), cancellationToken).ConfigureAwait(false);
            return new HttpRangeFetcher(client, owns, uri, options, info);
        }
        catch
        {
            if (owns) client.Dispose();
            throw;
        }
    }

    public static void ValidateUri(Uri uri, HttpRangeOptions? options = null)
    {
        if (!uri.IsAbsoluteUri)
            throw new ArgumentException("Use an absolute HTTPS URL.", nameof(uri));
        bool https = uri.Scheme == Uri.UriSchemeHttps;
        bool http = uri.Scheme == Uri.UriSchemeHttp && (options?.AllowInsecureHttp ?? false);
        if (!https && !http)
            throw new ArgumentException("Only HTTPS URLs are accepted.", nameof(uri));
    }

    private static async Task<RemoteObjectInfo> ProbeAsync(HttpClient client, Uri uri, HttpRangeOptions options, CancellationToken token)
    {
        // A one-byte range both proves range support and reports the total length.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(options.RequestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RemoteSourceException("The server did not answer in time.", transient: true);
        }
        catch (HttpRequestException ex)
        {
            throw new RemoteSourceException($"Could not connect to {UrlRedactor.Redact(uri)}: {ex.Message}", transient: true, ex);
        }
        using (response)
        {
            ThrowForStatus(response, uri);
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new RemoteSourceException(
                    $"The server does not support byte ranges for {UrlRedactor.Redact(uri)} (HTTP {(int)response.StatusCode}). " +
                    "Remote extraction needs HTTP range requests and will not download the whole file.", transient: false);
            var range = response.Content.Headers.ContentRange;
            if (range is not { HasRange: true, HasLength: true } || range.Unit != "bytes" || range.From != 0 || range.To != 0 || range.Length <= 0)
                throw new RemoteSourceException("The server returned an invalid Content-Range for the probe request.", transient: false);
            var etag = response.Headers.ETag;
            return new RemoteObjectInfo(UrlRedactor.Redact(uri), range.Length!.Value, etag?.ToString(),
                response.Content.Headers.LastModified, etag is { IsWeak: false });
        }
    }

    public async ValueTask<int> FetchAsync(long offset, Memory<byte> destination, SourceStatistics statistics, CancellationToken cancellationToken)
    {
        if (offset < 0 || offset > Length) throw new ArgumentOutOfRangeException(nameof(offset));
        int count = (int)Math.Min(destination.Length, Length - offset);
        if (count == 0) return 0;
        return await ExecuteWithRetryAsync(options, statistics,
            ct => FetchOnceAsync(offset, destination[..count], statistics, ct), cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> FetchOnceAsync(long offset, Memory<byte> destination, SourceStatistics statistics, CancellationToken token)
    {
        long last = offset + destination.Length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(offset, last);
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        // If-Range makes a changed object answer 200 (rejected below) instead of mixing versions.
        if (Info.StrongETag) request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(Info.ETag!));
        else if (Info.LastModified is { } modified) request.Headers.IfRange = new RangeConditionHeaderValue(modified);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(options.RequestTimeout);
        var started = Stopwatch.GetTimestamp();
        int total = 0;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            ThrowForStatus(response, uri);
            if (response.StatusCode == HttpStatusCode.OK)
                throw new RemoteObjectChangedException(
                    $"The server returned the full object instead of the requested range for {UrlRedactor.Redact(uri)}. " +
                    "The remote file may have changed.");
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new RemoteSourceException($"Unexpected HTTP {(int)response.StatusCode} for a range request.", transient: false);
            var range = response.Content.Headers.ContentRange;
            if (range is not { HasRange: true } || range.Unit != "bytes" || range.From != offset || range.To != last)
                throw new RemoteSourceException(
                    $"The server returned range {range} instead of bytes {offset}-{last}.", transient: false);
            if (range.HasLength && range.Length != Length)
                throw new RemoteObjectChangedException("The remote file size changed during extraction.");
            var etag = response.Headers.ETag?.ToString();
            if (Info.ETag is not null && etag is not null && etag != Info.ETag)
                throw new RemoteObjectChangedException("The remote file changed during extraction (ETag mismatch).");
            if (Info.LastModified is { } expected && response.Content.Headers.LastModified is { } actual && actual != expected)
                throw new RemoteObjectChangedException("The remote file changed during extraction (Last-Modified mismatch).");
            if (response.Content.Headers.ContentLength is long length && length != destination.Length)
                throw new RemoteSourceException("The server sent a body whose length does not match the requested range.", transient: false);

            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            while (total < destination.Length)
            {
                int read = await body.ReadAsync(destination[total..], timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            if (total != destination.Length)
                throw new RemoteSourceException("The connection ended before the requested range was complete.", transient: true);
            // Trailing bytes would mean the body does not match the range.
            if (await body.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) != 0)
                throw new RemoteSourceException("The server sent more bytes than requested.", transient: false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RemoteSourceException("The range request timed out.", transient: true);
        }
        catch (HttpRequestException ex)
        {
            throw new RemoteSourceException($"Network error: {ex.Message}", transient: true, ex);
        }
        catch (IOException ex) when (ex is not RemoteSourceException)
        {
            throw new RemoteSourceException($"Connection interrupted: {ex.Message}", transient: true, ex);
        }
        statistics.RecordRequest(total, Stopwatch.GetTimestamp() - started);
        return total;
    }

    private static void ThrowForStatus(HttpResponseMessage response, Uri uri)
    {
        int status = (int)response.StatusCode;
        if (status is 200 or 206) return;
        if (status == 416)
            throw new RemoteObjectChangedException("The server rejected the requested range; the remote file may have shrunk.");
        if (status == 412)
            throw new RemoteObjectChangedException("The remote file changed (precondition failed).");
        bool transient = status is 408 or 425 or 429 or >= 500;
        var error = new RemoteSourceException(status switch
        {
            401 or 403 => $"Access denied by the server (HTTP {status}). Check that the link is authorized and not expired.",
            404 or 410 => $"The remote file was not found (HTTP {status}).",
            _ => $"HTTP {status} from {UrlRedactor.Redact(uri)}.",
        }, transient);
        if (transient) error.Data["RetryAfter"] = GetRetryAfter(response);
        throw error;
    }

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow;
        return null;
    }

    internal static async Task<T> ExecuteWithRetryAsync<T>(HttpRangeOptions options, SourceStatistics statistics,
        Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await operation(token).ConfigureAwait(false);
            }
            catch (RemoteSourceException ex) when (ex.IsTransient && attempt < options.MaxRetries && !token.IsCancellationRequested)
            {
                statistics.AddRetry();
                var delay = RetryDelay(options, attempt, ex.Data["RetryAfter"] as TimeSpan?);
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Exponential backoff with full jitter; a server Retry-After is honored as a lower bound.</summary>
    public static TimeSpan RetryDelay(HttpRangeOptions options, int attempt, TimeSpan? retryAfter)
    {
        double ceiling = Math.Min(options.MaxBackoff.TotalMilliseconds,
            options.InitialBackoff.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 20)));
        var delay = TimeSpan.FromMilliseconds(ceiling / 2 + Random.Shared.NextDouble() * ceiling / 2);
        if (retryAfter is { } server && server > delay)
            delay = server < options.MaxRetryAfter ? server : options.MaxRetryAfter;
        return delay;
    }

    public void Dispose()
    {
        if (ownsClient) client.Dispose();
    }
}

/// <summary>Opens remote packages as bounded, seekable streams.</summary>
public static class RemotePackage
{
    public static async Task<WindowedReadStream> OpenAsync(Uri uri, HttpRangeOptions? options = null,
        MemoryBudget? budget = null, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        options ??= new HttpRangeOptions();
        var fetcher = await HttpRangeFetcher.OpenAsync(uri, options, client, cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            return new WindowedReadStream(fetcher, CancellationToken.None, options.ToStreamOptions(budget));
        }
        catch
        {
            fetcher.Dispose();
            throw;
        }
    }
}

/// <summary>Removes credentials and query strings (signatures, tokens) before a URL is logged or stored.</summary>
public static class UrlRedactor
{
    public static string Redact(Uri uri)
    {
        if (!uri.IsAbsoluteUri) return "(relative URL)";
        var builder = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" };
        var text = builder.Uri.GetLeftPart(UriPartial.Path);
        return uri.Query.Length > 1 ? text + "?…" : text;
    }

    public static string Redact(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Redact(uri) : "(invalid URL)";

    /// <summary>Display name from the path, without the query.</summary>
    public static string FileName(Uri uri)
    {
        var name = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault() ?? "");
        return string.IsNullOrWhiteSpace(name) ? uri.Host : name;
    }
}
