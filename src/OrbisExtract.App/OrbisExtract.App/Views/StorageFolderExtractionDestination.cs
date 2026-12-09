using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using OrbisExtract.Core;

namespace OrbisExtract.App.Views;

/// <summary>
/// Extraction destination on a storage-provider folder (Android SAF/RSAF document trees).
/// <list type="bullet">
/// <item>Files are written under a deterministic temporary name and renamed to the final name
/// only after every byte was written and the provider reports the expected size.</item>
/// <item>When the provider cannot rename, files are written directly; the extraction checkpoint
/// records them as in progress, so a crash leaves a file that resume recognizes as its own.</item>
/// <item>Directory handles and listings are cached: each folder is enumerated at most once,
/// replacing one provider query per existence check.</item>
/// <item>Metadata operations are serialized; data writes to different files run concurrently.</item>
/// </list>
/// </summary>
internal sealed class StorageFolderExtractionDestination : IResumableExtractionDestination
{
    private sealed class Entry(bool isFolder, IStorageItem? item)
    {
        public bool IsFolder { get; } = isFolder;
        public IStorageItem? Item { get; set; } = item;
    }

    private sealed class FolderState(IStorageFolder folder, bool createdHere)
    {
        public IStorageFolder Folder { get; } = folder;
        public Dictionary<string, Entry>? Items { get; set; } = createdHere ? new(StringComparer.OrdinalIgnoreCase) : null;
    }

    private sealed record Pending(IStorageFile File, string FolderPath, string WrittenName, string FinalName, bool Direct, CountingWriteStream Stream);

    private readonly IStorageFolder _root;
    private readonly Action<string> _log;
    private readonly bool _privateWorkspace;
    private readonly bool _overwrite;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, FolderState> _folders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Stream, Pending> _pending = new();
    private bool? _renameSupported;

    public StorageFolderExtractionDestination(IStorageFolder root, Action<string> log,
        bool privateWorkspace = false, bool overwrite = false)
    {
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _log = log ?? (_ => { });
        _privateWorkspace = privateWorkspace;
        _overwrite = overwrite;
        _folders[""] = new FolderState(root, createdHere: false);
    }

    public bool SupportsConcurrentWrites => true;
    public string Identity => "storage:" + _root.Path.OriginalString;
    public bool SupportsReplace => true;

    public long? GetAvailableFreeSpace()
    {
#if ANDROID
        return AndroidDocuments.AvailableBytes(_root);
#else
        return _root.TryGetLocalPath() is { } path ? new LocalExtractionDestination(path, false).GetAvailableFreeSpace() : null;
#endif
    }

    public static string PartialName(string relativePath) => LocalExtractionDestination.PartialName(relativePath);

    public async Task<Stream?> OpenExistingFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var (directory, name) = Split(relativePath);
        IStorageFile? file;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var folder = await ResolveFolderAsync(directory, create: false, cancellationToken);
            if (folder is null) return null;
            var items = await ListAsync(folder);
            if (!items.TryGetValue(name, out var entry)) return null;
            if (entry.IsFolder) throw new PkgExtractionException($"Uma pasta ocupa o caminho do arquivo: {relativePath}");
            file = entry.Item as IStorageFile ?? await folder.Folder.GetFileAsync(name);
            if (file is null) return null;
            if (!string.Equals(file.Name, name, StringComparison.Ordinal))
                throw new PkgExtractionException($"O provedor alterou o nome de '{relativePath}'.");
            entry.Item = file;
        }
        finally { _gate.Release(); }
        return await file.OpenReadAsync();
    }

    public async Task<bool> TryDeleteStalePartialAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var (directory, _) = Split(relativePath);
        var partial = PartialName(relativePath);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var folder = await ResolveFolderAsync(directory, create: false, cancellationToken);
            if (folder is null) return false;
            var items = await ListAsync(folder);
            if (!items.TryGetValue(partial, out var entry) || entry.IsFolder) return false;
            var file = entry.Item as IStorageFile ?? await folder.Folder.GetFileAsync(partial);
            if (file is not null) await file.DeleteAsync();
            items.Remove(partial);
            return true;
        }
        finally { _gate.Release(); }
    }

    public Task<Stream> CreateTemporaryFileAsync(string relativePath, CancellationToken cancellationToken = default) =>
        CreateAsync(relativePath, replace: false, cancellationToken);

    public Task<Stream> CreateReplacementFileAsync(string relativePath, CancellationToken cancellationToken = default) =>
        CreateAsync(relativePath, replace: true, cancellationToken);

    private async Task<Stream> CreateAsync(string relativePath, bool replace, CancellationToken cancellationToken)
    {
        var (directory, name) = Split(relativePath);
        var folderPath = string.Join('/', directory);
        IStorageFile file = null!;
        bool direct;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var folder = (await ResolveFolderAsync(directory, create: true, cancellationToken))!;
            var items = await ListAsync(folder);
            if (items.TryGetValue(name, out var existing))
            {
                if (existing.IsFolder) throw new PkgExtractionException($"Uma pasta ocupa o caminho do arquivo: {relativePath}");
                if (!replace && !_overwrite) throw new PkgExtractionException($"O arquivo já existe: {relativePath}");
            }
            cancellationToken.ThrowIfCancellationRequested();

            direct = _renameSupported == false;
            if (!direct)
            {
                var partial = PartialName(relativePath);
                if (items.TryGetValue(partial, out var stale) && !stale.IsFolder)
                {
                    // A partial with this deterministic name can only be ours from an interrupted run.
                    var old = stale.Item as IStorageFile ?? await folder.Folder.GetFileAsync(partial);
                    if (old is not null) await old.DeleteAsync();
                    items.Remove(partial);
                }
                file = await folder.Folder.CreateFileAsync(partial)
                    ?? throw new PkgExtractionException($"O provedor de armazenamento não criou o arquivo temporário para '{relativePath}'.");
                items[file.Name] = new Entry(false, file);
                if (_renameSupported is null)
                {
                    _renameSupported = SupportsRename(file);
                    if (_renameSupported == false)
                    {
                        _log("O provedor não permite renomear arquivos; gravando diretamente no nome final (a retomada usa o checkpoint).");
                        await file.DeleteAsync();
                        items.Remove(file.Name);
                        direct = true;
                    }
                }
            }
            if (direct)
            {
                IStorageFile? target = existing is not null && (replace || _overwrite)
                    ? existing.Item as IStorageFile ?? await folder.Folder.GetFileAsync(name)
                    : null;
                target ??= await folder.Folder.CreateFileAsync(name)
                    ?? throw new PkgExtractionException($"O provedor de armazenamento não criou o arquivo de destino para '{relativePath}'.");
                if (!string.Equals(target.Name, name, StringComparison.Ordinal))
                {
                    try { await target.DeleteAsync(); } catch { }
                    throw new PkgExtractionException($"O provedor alterou o nome de '{relativePath}'.");
                }
                items[name] = new Entry(false, target);
                file = target;
            }
        }
        finally { _gate.Release(); }

        try
        {
            var stream = new CountingWriteStream(await file.OpenWriteAsync());
            _pending[stream] = new Pending(file, folderPath, file.Name, name, direct, stream);
            return stream;
        }
        catch
        {
            if (!direct) { try { await file.DeleteAsync(); } catch { } }
            throw;
        }
    }

    public Task CommitAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) =>
        CommitCoreAsync(temporaryFile, relativePath, replace: false, cancellationToken);

    public Task ReplaceAsync(Stream temporaryFile, string relativePath, CancellationToken cancellationToken = default) =>
        CommitCoreAsync(temporaryFile, relativePath, replace: true, cancellationToken);

    private async Task CommitCoreAsync(Stream temporaryFile, string relativePath, bool replace, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_pending.TryRemove(temporaryFile, out var pending))
            throw new PkgExtractionException("Arquivo temporário de destino inválido.");
        try
        {
            await pending.Stream.DisposeAsync();
            // The provider's own size must match what was written before the file is published.
            var properties = await pending.File.GetBasicPropertiesAsync();
            if (properties.Size is ulong size && (long)size != pending.Stream.BytesWritten)
                throw new PkgExtractionException(
                    $"O provedor registrou {size:N0} de {pending.Stream.BytesWritten:N0} bytes em '{relativePath}'.");
            await _gate.WaitAsync(CancellationToken.None);
            try
            {
                var folder = _folders[pending.FolderPath];
                var items = await ListAsync(folder);
                if (pending.Direct)
                {
                    // The handle is disposed below; later lookups fetch a fresh one.
                    items[pending.FinalName] = new Entry(false, null);
                    return;
                }
                if (items.TryGetValue(pending.FinalName, out var existing))
                {
                    if (existing.IsFolder || (!replace && !_overwrite))
                        throw new PkgExtractionException($"O arquivo já existe: {relativePath}");
                    // Not atomic on SAF: a crash between delete and rename leaves only our
                    // deterministic partial, which resume removes before extracting again.
                    var old = existing.Item as IStorageFile ?? await folder.Folder.GetFileAsync(pending.FinalName);
                    if (old is not null) await old.DeleteAsync();
                    items.Remove(pending.FinalName);
                }
                var actual = Rename(pending.File, pending.FinalName);
                items.Remove(pending.WrittenName);
                if (!string.Equals(actual, pending.FinalName, StringComparison.Ordinal))
                {
                    if (actual is not null) items[actual] = new Entry(false, null);
                    throw new PkgExtractionException($"O provedor alterou o nome de '{relativePath}' para '{actual}'.");
                }
                items[pending.FinalName] = new Entry(false, null);
            }
            finally { _gate.Release(); }
        }
        catch
        {
            if (!pending.Direct)
            {
                try { await pending.File.DeleteAsync(); } catch { }
                await ForgetAsync(pending);
            }
            throw;
        }
        finally
        {
            pending.File.Dispose();
        }
    }

    private async Task ForgetAsync(Pending pending)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            if (_folders.TryGetValue(pending.FolderPath, out var folder) && folder.Items is { } items &&
                items.TryGetValue(pending.WrittenName, out var entry) && !entry.IsFolder)
                items.Remove(pending.WrittenName);
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteTemporaryFileAsync(Stream temporaryFile, CancellationToken cancellationToken = default)
    {
        if (!_pending.TryRemove(temporaryFile, out var pending)) return;
        try { await pending.Stream.DisposeAsync(); } catch { }
        try { await pending.File.DeleteAsync(); }
        finally
        {
            pending.File.Dispose();
            await ForgetAsync(pending);
        }
    }

    private static (string[] Directory, string Name) Split(string relativePath)
    {
        var segments = SafeExtractionPath.GetSegments(relativePath);
        return (segments[..^1], segments[^1]);
    }

    /// <summary>Must hold the gate.</summary>
    private async Task<FolderState?> ResolveFolderAsync(string[] segments, bool create, CancellationToken token)
    {
        var current = _folders[""];
        var path = "";
        foreach (var segment in segments)
        {
            token.ThrowIfCancellationRequested();
            path = path.Length == 0 ? segment : path + "/" + segment;
            if (_folders.TryGetValue(path, out var cached))
            {
                current = cached;
                continue;
            }
            var items = await ListAsync(current);
            IStorageFolder? child = null;
            bool created = false;
            if (items.TryGetValue(segment, out var entry))
            {
                if (!entry.IsFolder)
                    throw new PkgExtractionException($"Um arquivo ocupa o caminho da pasta '{segment}'.");
                child = entry.Item as IStorageFolder ?? await current.Folder.GetFolderAsync(segment);
            }
            if (child is null)
            {
                if (!create) return null;
                _log($"Criando diretório de saída: {segment}");
                child = await current.Folder.CreateFolderAsync(segment)
                    ?? throw new PkgExtractionException($"O provedor de armazenamento não conseguiu abrir nem criar o diretório '{segment}'.");
                created = true;
            }
            if (!string.Equals(child.Name, segment, StringComparison.Ordinal))
            {
                if (created) { try { await child.DeleteAsync(); } catch { } }
                throw new PkgExtractionException($"O provedor alterou o nome da pasta '{segment}'.");
            }
            items[segment] = new Entry(true, child);
            _folders[path] = current = new FolderState(child, created);
        }
        return current;
    }

    /// <summary>Enumerates a folder once; later existence checks are answered from memory.</summary>
    private static async Task<Dictionary<string, Entry>> ListAsync(FolderState folder)
    {
        if (folder.Items is { } cached) return cached;
        var items = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        await foreach (var item in folder.Folder.GetItemsAsync())
            items[item.Name] = new Entry(item is IStorageFolder, item);
        return folder.Items = items;
    }

    private static bool SupportsRename(IStorageFile file)
    {
#if ANDROID
        return AndroidDocuments.SupportsRename(file);
#else
        return false;
#endif
    }

    private static string? Rename(IStorageFile file, string name)
    {
#if ANDROID
        return AndroidDocuments.Rename(file, name);
#else
        throw new NotSupportedException();
#endif
    }

    /// <summary>Counts bytes written so the commit can be checked against the provider's size.</summary>
    internal sealed class CountingWriteStream(Stream inner) : Stream
    {
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); BytesWritten += count; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            BytesWritten += buffer.Length;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override async ValueTask DisposeAsync() { await inner.DisposeAsync(); await base.DisposeAsync(); }
    }
}

#if ANDROID
internal static class AndroidDocuments
{
    private static global::Android.Content.ContentResolver Resolver =>
        global::Android.App.Application.Context.ContentResolver!;

    private static global::Android.Net.Uri UriOf(IStorageItem item) =>
        global::Android.Net.Uri.Parse(item.Path.OriginalString)
        ?? throw new PkgExtractionException("O provedor não retornou um documento válido.");

    public static bool SupportsRename(IStorageFile file)
    {
        try
        {
            using var cursor = Resolver.Query(UriOf(file),
                [global::Android.Provider.DocumentsContract.Document.ColumnFlags], null, null, null);
            return cursor is not null && cursor.MoveToFirst() &&
                (cursor.GetLong(0) & (long)global::Android.Provider.DocumentContractFlags.SupportsRename) != 0;
        }
        catch (Java.Lang.Exception) { return false; }
    }

    /// <summary>Renames a document; returns the display name the provider actually assigned.</summary>
    public static string? Rename(IStorageFile file, string name)
    {
        global::Android.Net.Uri? renamed;
        try { renamed = global::Android.Provider.DocumentsContract.RenameDocument(Resolver, UriOf(file), name); }
        catch (Java.Lang.Exception ex) { throw new PkgExtractionException($"O provedor não renomeou o arquivo: {ex.Message}"); }
        if (renamed is null) throw new PkgExtractionException("O provedor não renomeou o arquivo.");
        using var cursor = Resolver.Query(renamed,
            [global::Android.Provider.DocumentsContract.Document.ColumnDisplayName], null, null, null);
        return cursor is not null && cursor.MoveToFirst() ? cursor.GetString(0) : null;
    }

    /// <summary>Free space reported by the document root, when the provider publishes it.</summary>
    public static long? AvailableBytes(IStorageFolder folder)
    {
        try
        {
            var tree = UriOf(folder);
            var authority = tree.Authority;
            if (authority is null) return null;
            var roots = global::Android.Provider.DocumentsContract.BuildRootsUri(authority);
            if (roots is null) return null;
            using var cursor = Resolver.Query(roots,
                [global::Android.Provider.DocumentsContract.Root.ColumnRootId, global::Android.Provider.DocumentsContract.Root.ColumnAvailableBytes],
                null, null, null);
            if (cursor is null) return null;
            var documentId = global::Android.Provider.DocumentsContract.IsTreeUri(tree)
                ? global::Android.Provider.DocumentsContract.GetTreeDocumentId(tree) : null;
            long? single = null;
            int count = 0;
            while (cursor.MoveToNext())
            {
                count++;
                var rootId = cursor.GetString(0);
                long? available = cursor.IsNull(1) ? null : cursor.GetLong(1);
                // Tree IDs of the external-storage provider look like "primary:Folder".
                if (rootId is not null && documentId is not null &&
                    (documentId == rootId || documentId.StartsWith(rootId + ":", StringComparison.Ordinal)))
                    return available;
                single = available;
            }
            return count == 1 ? single : null;
        }
        catch (Java.Lang.Exception) { return null; }
    }
}
#endif
