using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;

namespace OrbisExtract.Tests;

/// <summary>Builds synthetic, fully valid fake PKGs with generated content for tests and benchmarks.</summary>
public static class TestPackages
{
    public sealed record Spec(int SmallFiles = 40, int SmallFileMax = 48 * 1024, int LargeFiles = 2, int LargeFileSize = 3 * 1024 * 1024, int Seed = 7, int Directories = 6);

    public static byte[] Build(Spec spec, out Dictionary<string, byte[]> files)
    {
        var random = new Random(spec.Seed);
        files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var root = new FSDir();
        var system = new FSDir { name = "sce_sys", Parent = root };
        root.Dirs.Add(system);
        var data = new FSDir { name = "data", Parent = root };
        root.Dirs.Add(data);
        var folders = Enumerable.Range(0, spec.Directories).Select(i =>
        {
            var folder = new FSDir { name = $"dir{i:D2}", Parent = data };
            data.Dirs.Add(folder);
            return folder;
        }).ToArray();

        const string contentId = "AA0000-CCCC00001_00-ZZZZZZZZZZZZZZZZ";
        var sfo = new ParamSfo();
        sfo["TITLE"] = new Utf8Value("TITLE", "Synthetic benchmark", 128);
        sfo["CONTENT_ID"] = new Utf8Value("CONTENT_ID", contentId, 48);
        sfo["TITLE_ID"] = new Utf8Value("TITLE_ID", "CCCC00001", 16);
        sfo["APP_VER"] = new Utf8Value("APP_VER", "01.00", 12);
        sfo["CATEGORY"] = new Utf8Value("CATEGORY", "gd", 4);
        Add(system, "param.sfo", sfo.Serialize(), null);

        for (int i = 0; i < spec.SmallFiles; i++)
        {
            // Names deliberately not in layout order, so alphabetical order jumps around.
            var folder = folders[(i * 7) % folders.Length];
            var bytes = Generated(random, random.Next(0, spec.SmallFileMax));
            Add(folder, $"{(char)('z' - i % 26)}{i:D4}.bin", bytes, files);
        }
        for (int i = 0; i < spec.LargeFiles; i++)
            Add(folders[i % folders.Length], $"large{i}.dat", Generated(random, spec.LargeFileSize), files);

        var builder = new PkgBuilder(new PkgProperties
        {
            VolumeType = VolumeType.pkg_ps4_app,
            ContentId = contentId,
            Passcode = new string('0', 32),
            TimeStamp = new DateTime(2026, 1, 1),
            RootDir = root,
        });
        using var package = new MemoryStream();
        builder.Write(package, _ => { });
        return package.ToArray();
    }

    /// <summary>
    /// Writes a package straight to a file, generating file contents on demand from per-file
    /// seeds, so packages larger than a single .NET array (about 2 GiB) can be built.
    /// Returns the payload file sizes by path.
    /// </summary>
    public static Dictionary<string, long> BuildToFile(Spec spec, string path)
    {
        var random = new Random(spec.Seed);
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var root = new FSDir();
        var system = new FSDir { name = "sce_sys", Parent = root };
        root.Dirs.Add(system);
        var data = new FSDir { name = "data", Parent = root };
        root.Dirs.Add(data);
        var folders = Enumerable.Range(0, spec.Directories).Select(i =>
        {
            var folder = new FSDir { name = $"dir{i:D2}", Parent = data };
            data.Dirs.Add(folder);
            return folder;
        }).ToArray();

        const string contentId = "AA0000-CCCC00001_00-ZZZZZZZZZZZZZZZZ";
        var sfo = new ParamSfo();
        sfo["TITLE"] = new Utf8Value("TITLE", "Synthetic benchmark", 128);
        sfo["CONTENT_ID"] = new Utf8Value("CONTENT_ID", contentId, 48);
        sfo["TITLE_ID"] = new Utf8Value("TITLE_ID", "CCCC00001", 16);
        sfo["APP_VER"] = new Utf8Value("APP_VER", "01.00", 12);
        sfo["CATEGORY"] = new Utf8Value("CATEGORY", "gd", 4);
        Add(system, "param.sfo", sfo.Serialize(), null);

        void AddLazy(FSDir folder, string name, int length, int seed)
        {
            folder.Files.Add(new FSFile(stream => WriteGenerated(stream, seed, length), name, length) { Parent = folder });
            var relative = name;
            for (var dir = folder; dir is not null && dir.name is not null && dir.Parent is not null; dir = dir.Parent)
                relative = dir.name + "/" + relative;
            sizes[relative] = length;
        }

        for (int i = 0; i < spec.SmallFiles; i++)
            AddLazy(folders[(i * 7) % folders.Length], $"{(char)('z' - i % 26)}{i:D6}.bin", random.Next(0, spec.SmallFileMax), random.Next());
        for (int i = 0; i < spec.LargeFiles; i++)
            AddLazy(folders[i % folders.Length], $"large{i:D4}.dat", spec.LargeFileSize, random.Next());

        var builder = new PkgBuilder(new PkgProperties
        {
            VolumeType = VolumeType.pkg_ps4_app,
            ContentId = contentId,
            Passcode = new string('0', 32),
            TimeStamp = new DateTime(2026, 1, 1),
            RootDir = root,
        });
        using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            builder.Write(file, _ => { });
        return sizes;
    }

    private static void WriteGenerated(Stream stream, int seed, int length)
    {
        var random = new Random(seed);
        var chunk = new byte[Math.Min(length, 1 << 20)];
        for (int written = 0; written < length;)
        {
            int n = Math.Min(chunk.Length, length - written);
            random.NextBytes(chunk.AsSpan(0, n));
            for (int i = 0; i < n; i += 4096) Array.Clear(chunk, i, Math.Min(1024, n - i));
            stream.Write(chunk, 0, n);
            written += n;
        }
    }

    /// <summary>Partly compressible content so PFSC compression is exercised.</summary>
    private static byte[] Generated(Random random, int length)
    {
        var bytes = new byte[length];
        random.NextBytes(bytes);
        for (int i = 0; i < length; i += 4096)
            Array.Clear(bytes, i, Math.Min(1024, length - i));
        return bytes;
    }

    private static void Add(FSDir folder, string name, byte[] bytes, Dictionary<string, byte[]>? record)
    {
        folder.Files.Add(new FSFile(s => s.Write(bytes), name, bytes.Length) { Parent = folder });
        if (record is null) return;
        var path = name;
        for (var dir = folder; dir is not null && dir.name is not null && dir.Parent is not null; dir = dir.Parent)
            path = dir.name + "/" + path;
        record[path] = bytes;
    }

    public static Dictionary<string, string> HashTree(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'),
                path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
}
