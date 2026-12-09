using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.Util;
using OrbisExtract.Core;
using OrbisExtract.Core.IO;
using OrbisExtract.Core.Recovery;
using System.Diagnostics;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace OrbisExtract.Infrastructure.OpenOrbis;

public sealed class OpenOrbisPkgExtractor : IPkgExtractor
{

    public async Task<ExtractionResult> ExtractAsync(
        ExtractionRequest request,
        IProgress<ExtractionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request.Package);
        var preparationStarted = Stopwatch.GetTimestamp();
        if (!request.Package.CanRead || !request.Package.CanSeek)
            throw new PkgExtractionException("A biblioteca LibOrbisPkg exige uma origem pesquisável.");

        var package = await Task.Run(() => ReadPackage(request.Package, cancellationToken), cancellationToken).ConfigureAwait(false);
        var packageLength = (ulong)request.Package.Length;
        if (package.Header.pfs_image_offset > packageLength ||
            package.Header.pfs_image_size > packageLength - package.Header.pfs_image_offset ||
            package.Header.pfs_image_size == 0)
            throw new PkgExtractionException("Imagem PFS ausente ou fora dos limites do PKG.");

        // Fake PKGs commonly use the all-zero passcode. Verify it against the
        // package digest rather than assuming it applies to every PKG.
        var passcode = request.Passcode;
        passcode = string.IsNullOrEmpty(passcode) ? new string('0', 32) : passcode;
        var passcodeValid = package.EntryKeys is not null && package.CheckPasscode(passcode);
        if (!string.IsNullOrEmpty(request.Passcode) && !passcodeValid)
            throw new PkgExtractionException("Passcode inválido para este PKG.");
        if (!passcodeValid) passcode = null;
        var ekpfs = passcodeValid
            ? Crypto.ComputeKeys(package.Header.content_id, passcode!, 1)
            : package.GetEkpfs();
        if (ekpfs is null)
            throw new PkgExtractionException("Este PKG é criptografado ou exige passcode.");

        cancellationToken.ThrowIfCancellationRequested();
        var timings = new ReadTimings();
        var packageSource = new PackageSource(request.Package);
        var imageOffset = (long)package.Header.pfs_image_offset;
        var imageLength = (long)package.Header.pfs_image_size;
        using var accessor = new PkgMemoryReader(packageSource, imageOffset, imageLength, timings, cancellationToken);
        var outer = new PfsReader(accessor, package.Header.pfs_flags, ekpfs, timings: timings, imageLength: imageLength);
        var innerImage = outer.GetFile("pfs_image.dat") ??
            throw new PkgExtractionException("O PKG não contém a imagem interna pfs_image.dat.");
        using var pfsc = new PFSCReader(innerImage.GetView(), innerImage.size) { Timings = timings };
        var inner = new PfsReader(pfsc, timings: timings, imageLength: pfsc.Length);
        // SourceOffset is the file's physical position in the PKG: inner files are mapped
        // through the PFSC sector table and the outer image's block list, so extraction can
        // follow the package layout instead of jumping around alphabetically.
        var files = new List<ExtractionItem>();
        foreach (var file in inner.GetAllFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = NormalizePkgToolPath(file.FullName);
            path = RemoveContainerRoot(path, "uroot");
            path = RemoveContainerRoot(path, "Image0");
            long location = imageOffset + innerImage.MapToImageOffset(pfsc.MapToContainerOffset(file.MapToImageOffset()));
            files.Add(new(path, file.size, location, () => new PfsFileStream(file)));
        }

        foreach (var file in outer.GetAllFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = NormalizePkgToolPath(file.FullName);
            if (path.Equals("pfs_image.dat", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/pfs_image.dat", StringComparison.OrdinalIgnoreCase))
                continue;

            // Only Sc0 is an extractable system tree in the outer PFS. The
            // remaining outer entries are PKG containers/index data and must not
            // be emitted as game files (especially pfs_image.dat).
            path = RemoveContainerRoot(path, "uroot");
            if (path.StartsWith("Sc0/", StringComparison.OrdinalIgnoreCase))
                path = "sce_sys/" + path["Sc0/".Length..];
            else if (path.StartsWith("sce_sys/", StringComparison.OrdinalIgnoreCase))
            {
                // Already in the final system-tree layout.
            }
            else
            {
                continue;
            }

            path = NormalizePkgToolPath(path);
            files.Add(new(path, file.size, imageOffset + file.MapToImageOffset(), () => new PfsFileStream(file)));
        }

        // sce_sys assets in a full PKG are *package table entries*, not files
        // inside either PFS image. This is how Gp4Creator in PkgTool extracts
        // param.sfo, icons, licenses, PlayGo data and trophies. Copy the raw
        // bytes at the entry's DataOffset (decrypting encrypted entries);
        // parsing/re-serializing param.sfo would change the dump.
        foreach (var entry in package.Metas.Metas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EntryNames.IdToName.TryGetValue(entry.id, out var name) ||
                name.StartsWith(".", StringComparison.Ordinal))
                continue;

            var path = NormalizePkgToolPath("sce_sys/" + name);
            var readSize = entry.Encrypted ? ((long)entry.DataSize + 15) & ~15L : entry.DataSize;
            if ((ulong)entry.DataOffset + (ulong)readSize > (ulong)request.Package.Length)
                throw new PkgExtractionException($"Entrada PKG fora dos limites: {path}");
            files.Add(new(path, entry.DataSize, entry.DataOffset,
                () => OpenPkgEntry(packageSource, package, entry, passcode, readSize)));
        }

        var preparationTime = Stopwatch.GetElapsedTime(preparationStarted);
        var identity = DescribeSource(packageSource, package, request);
        var result = await ExtractionEngine.RunAsync(new ExtractionEngine.Plan(files, packageSource.IsThreadSafe, identity),
            request, progress, cancellationToken).ConfigureAwait(false);
        return result with
        {
            PerformanceSummary = result.PerformanceSummary + FormattableString.Invariant(
                $"; parallel-source-io={packageSource.SupportsParallelIo}; preparation={preparationTime.TotalSeconds:F2}s; PKG-read={(double)timings.PackageReadTicks / Stopwatch.Frequency:F2}s; AES-XTS={(double)timings.DecryptionTicks / Stopwatch.Frequency:F2}s; deflate={(double)timings.DecompressionTicks / Stopwatch.Frequency:F2}s")
        };
    }

    /// <summary>Identifies the package by its header digest and content ID; never by URL or token.</summary>
    private static SourceIdentity DescribeSource(PackageSource source, Pkg package, ExtractionRequest request)
    {
        var length = request.Package.Length;
        var header = new byte[(int)Math.Min(length, 0x1000)];
        int read = 0;
        while (read < header.Length)
        {
            int n = source.Read(read, header, read, header.Length - read);
            if (n == 0) break;
            read += n;
        }
        var digest = Convert.ToHexString(SHA256.HashData(header.AsSpan(0, read)));
        var given = request.SourceIdentity;
        return new SourceIdentity(given?.DisplayName ?? package.Header.content_id ?? "PKG", length,
            package.Header.content_id, digest, given?.ETag, given?.LastModified);
    }

    private static string NormalizePfsPath(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (normalized.Split('/').Any(segment => segment is "." or ".."))
            throw new PkgExtractionException($"Caminho interno inseguro no PKG: {path}");
        return normalized;
    }

    private static string NormalizePkgToolPath(string path)
    {
        var normalized = NormalizePfsPath(path);
        if (normalized.Length == 0)
            throw new PkgExtractionException("O PKG contém uma entrada sem nome.");
        return normalized.TrimStart('/');
    }

    private static string RemoveContainerRoot(string path, string root)
    {
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        var prefix = root + "/";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? path[prefix.Length..]
            : path;
    }

    private static Stream OpenPkgEntry(PackageSource stream, Pkg package, MetaEntry entry, string? passcode, long readSize)
    {
        if (!entry.Encrypted)
            return new PkgStreamAccessor(stream, entry.DataOffset, entry.DataSize);
        if (entry.KeyIndex != 3 && string.IsNullOrEmpty(passcode))
            throw new PkgExtractionException($"A entrada {entry.id} exige passcode para descriptografia.");
        var keySeed = entry.KeyIndex == 3
            ? Crypto.RSA2048Decrypt(package.EntryKeys.Keys[3].key, RSAKeyset.PkgDerivedKey3Keyset)
            : Crypto.ComputeKeys(package.Header.content_id, passcode!, entry.KeyIndex);
        var keyAndIv = SHA256.HashData(entry.GetBytes().Concat(keySeed).ToArray());
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        var decryptor = aes.CreateDecryptor(keyAndIv[16..], keyAndIv[..16]);
        var encrypted = new PkgStreamAccessor(stream, entry.DataOffset, readSize);
        return new CryptoStream(encrypted, decryptor, CryptoStreamMode.Read);
    }

    private static Pkg ReadPackage(Stream stream, CancellationToken cancellationToken)
    {
        try { return new PkgReader(stream).ReadPkg(readOptionalEntries: false, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PkgExtractionException("O arquivo não é um PKG válido ou está corrompido.", ex);
        }
    }

    private sealed class PfsFileStream : Stream
    {
        private readonly IMemoryReader view;
        private long position;
        public PfsFileStream(PfsReader.File file)
        {
            Length = file.size;
            view = file.GetView();
        }
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override long Length { get; }
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var allowed = (int)Math.Min(count, Length - position); if (allowed <= 0) return 0; view.Read(position, buffer, offset, allowed); position += allowed; return allowed; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MemoryMarshal.TryGetArray<byte>(buffer, out var segment))
                return ValueTask.FromResult(Read(segment.Array!, segment.Offset, segment.Count));
            return base.ReadAsync(buffer, cancellationToken);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) view.Dispose();
            base.Dispose(disposing);
        }
        public override long Seek(long offset, SeekOrigin origin) { var next = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, SeekOrigin.End => Length + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) }; if (next < 0 || next > Length) throw new IOException("Seek fora dos limites do arquivo PFS."); position = next; return position; }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PackageSource
    {
        private readonly IPositionalReader reader;
        public PackageSource(Stream stream) => reader = PositionalReader.Create(stream, out parallel);
        private readonly bool parallel;
        /// <summary>Reads never share a mutable position, so workers may call concurrently.</summary>
        public bool IsThreadSafe => true;
        /// <summary>True when concurrent reads also proceed in parallel at the I/O level.</summary>
        public bool SupportsParallelIo => parallel;
        public int Read(long position, byte[] buffer, int offset, int count) =>
            reader.ReadAt(position, buffer.AsSpan(offset, count));
    }

    private sealed class PkgMemoryReader : IMemoryReader
    {
        private readonly PackageSource stream; private readonly long start, length;
        private readonly ReadTimings timings;
        private readonly CancellationToken cancellationToken;
        public PkgMemoryReader(PackageSource stream, long start, long length, ReadTimings timings, CancellationToken cancellationToken)
        {
            this.stream = stream;
            this.start = start;
            this.length = length;
            this.timings = timings;
            this.cancellationToken = cancellationToken;
        }
        public void Read(long position, byte[] buffer, int offset, int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (position < 0 || count < 0 || position > length - count) throw new EndOfStreamException("Leitura fora dos limites do PKG.");
            var started = Stopwatch.GetTimestamp();
            var read = 0;
            while (read < count)
            {
                var n = stream.Read(start + position + read, buffer, offset + read, count - read);
                if (n == 0) throw new EndOfStreamException("PKG truncado.");
                read += n;
            }
            Interlocked.Add(ref timings.PackageReadTicks, Stopwatch.GetTimestamp() - started);
        }
        public void Dispose() { }
    }

    private sealed class PkgStreamAccessor : Stream
    {
        private readonly PackageSource inner; private readonly long start, length; private long position;
        public PkgStreamAccessor(PackageSource inner, long start, long length) { this.inner = inner; this.start = start; this.length = length; }
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override long Length => length; public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var allowed = (int)Math.Min(count, length - position); if (allowed <= 0) return 0; var n = inner.Read(start + position, buffer, offset, allowed); position += n; return n; }
        public override long Seek(long offset, SeekOrigin origin) { var next = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => position + offset, SeekOrigin.End => length + offset, _ => throw new ArgumentOutOfRangeException(nameof(origin)) }; if (next < 0 || next > length) throw new IOException("Seek fora dos limites do PFS."); position = next; return position; }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
