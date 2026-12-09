using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using OrbisExtract.Core;
using OrbisExtract.Core.IO;
using OrbisExtract.Core.Recovery;
using OrbisExtract.Core.Remote;

namespace OrbisExtract.App.Views;

/// <summary>A package the user selected: a document from a storage provider or an HTTPS URL.</summary>
internal abstract class PackageInput
{
    public abstract string Name { get; }
    /// <summary>Stable key for de-duplication; never shown or logged for remote inputs.</summary>
    public abstract string Key { get; }
    public virtual bool IsRemote => false;
    public abstract Task<Stream> OpenReadAsync(CancellationToken cancellationToken);
    /// <summary>Validators to pin in the checkpoint (no credentials).</summary>
    public virtual SourceIdentity? Identity(Stream opened) => new(Name, opened.CanSeek ? opened.Length : -1);

    /// <summary>All cached remote and provider blocks share one budget across a batch.</summary>
    public static MemoryBudget SharedBudget { get; } = new(128L * 1024 * 1024);
}

internal sealed class StoragePackageInput(IStorageFile file) : PackageInput
{
    public IStorageFile File { get; } = file;
    public override string Name => File.Name;
    public override string Key => "storage:" + File.Path;
    public override Task<Stream> OpenReadAsync(CancellationToken cancellationToken) => File.OpenReadAsync();
}

internal sealed class RemotePackageInput : PackageInput
{
    private static readonly Lazy<HttpClient> Client = new(() => HttpRangeFetcher.CreateClient(new HttpRangeOptions()));
    private readonly Uri uri;

    public RemotePackageInput(Uri uri)
    {
        HttpRangeFetcher.ValidateUri(uri);
        this.uri = uri;
        Name = UrlRedactor.FileName(uri);
        RedactedUrl = UrlRedactor.Redact(uri);
    }

    public override string Name { get; }
    /// <summary>Safe for logs: no user info, no query string.</summary>
    public string RedactedUrl { get; }
    public override string Key => "url:" + uri.AbsoluteUri;
    public override bool IsRemote => true;

    public static bool TryCreate(string text, out RemotePackageInput? input, out string? error)
    {
        input = null;
        error = null;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "URL inválida.";
            return false;
        }
        try { input = new RemotePackageInput(parsed); return true; }
        catch (ArgumentException) { error = "Use um endereço HTTPS."; return false; }
    }

    public override async Task<Stream> OpenReadAsync(CancellationToken cancellationToken) =>
        await RemotePackage.OpenAsync(uri, new HttpRangeOptions(), SharedBudget, Client.Value, cancellationToken);

    public override SourceIdentity? Identity(Stream opened) => opened is WindowedReadStream
        ? new SourceIdentity(RedactedUrl, opened.Length, ETag: ETagOf(opened), LastModified: LastModifiedOf(opened))
        : base.Identity(opened);

    private static string? ETagOf(Stream stream) => (stream as WindowedReadStream)?.SourceInfo?.ETag;
    private static string? LastModifiedOf(Stream stream) => (stream as WindowedReadStream)?.SourceInfo?.LastModified?.ToString("R");
}
