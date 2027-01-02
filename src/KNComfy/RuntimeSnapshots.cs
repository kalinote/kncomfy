using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace KNComfy;

public sealed record RuntimeSnapshot(string Id, RuntimeSpec Spec, DateTime Created, long Bytes, string Digest)
{
    public override string ToString() => $"{Created:yyyy-MM-dd HH:mm:ss}   ·   {Spec}   ·   {Bytes / 1048576:N0} MB";
}

internal static class LocalFiles
{
    public static void Transfer(Stream from, Stream to, byte[] buffer, CancellationToken token)
    {
        int size;
        while ((size = from.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            to.Write(buffer, 0, size);
        }
    }

    public static void Plain(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("不支持目录联接或符号链接 " + Path.GetFileName(path));
    }

    public static IEnumerable<string> Files(string root, CancellationToken token)
    {
        Plain(root);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            token.ThrowIfCancellationRequested();
            Plain(path);
            if (!Directory.Exists(path)) yield return path;
            else foreach (var item in Files(path, token)) yield return item;
        }
    }

    public static void Discard(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            foreach (var file in Files(path, default))
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

public sealed partial class RuntimeManager
{
    internal string ArchiveRoot => Path.Combine(profile, "snapshots", core?.Sha ?? "original");

    void CheckArchiveRoot()
    {
        CheckRoot();
        RejectLink(Path.Combine(profile, "snapshots"));
        RejectLink(ArchiveRoot);
    }

    RuntimeSnapshot Snapshot(string id)
    {
        CheckArchiveRoot();
        if (!Guid.TryParseExact(id, "N", out var value) || value.ToString("N") != id)
            throw new IOException("快照编号无效。");
        var folder = Path.Combine(ArchiveRoot, id);
        var marker = Path.Combine(folder, "snapshot.json");
        var file = Path.Combine(folder, "runtime.zip");
        RejectLink(folder);
        RejectLink(marker);
        RejectLink(file);
        if (File.Exists(marker) && File.Exists(file))
        {
            var data = JsonSerializer.Deserialize<RuntimeSnapshot>(File.ReadAllText(marker));
            if (data is { Spec.Recognized: true, Digest.Length: 64 } && data.Id == id &&
                data.Bytes == new FileInfo(file).Length) return data;
        }
        throw new IOException("快照缺失或不完整。");
    }

    public List<RuntimeSnapshot> Snapshots()
    {
        CheckArchiveRoot();
        List<RuntimeSnapshot> list = [];
        if (Directory.Exists(ArchiveRoot))
            foreach (var dir in Directory.EnumerateDirectories(ArchiveRoot))
                try { list.Add(Snapshot(Path.GetFileName(dir))); }
                catch (Exception e) when (e is IOException or JsonException) { }
        return list.OrderByDescending(x => x.Created).ToList();
    }

    RuntimeSpec PortableSpec()
    {
        var dir = Path.GetDirectoryName(bundle.Python)!;
        var torch = bundle.Torch.Split('+');
        var spec = new RuntimeSpec(bundle.PythonVersion, torch[0], torch.Length == 2 ? torch[1] : "cpu") { Copied = true };
        if (!spec.Recognized || !Directory.Exists(Path.Combine(dir, "Lib", "site-packages")) ||
            File.Exists(Path.Combine(dir, "pyvenv.cfg")) || !Directory.EnumerateFiles(dir, "python3*.dll").Any() ||
            !Path.GetFileName(bundle.Python).Equals("python.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("仅支持可独立复制的 Windows 便携 Python 或 KNComfy 独立环境，虚拟环境请先新建独立环境。");
        if (profile.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("快照目录不能位于解释器目录中。");
        return spec;
    }

    public Task<RuntimeSnapshot> CreateSnapshotAsync(Action<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            Current();
            return await SaveSnapshot(progress, token);
        }, token);

    async Task<RuntimeSnapshot> SaveSnapshot(Action<string> progress, CancellationToken token)
    {
        CheckArchiveRoot();
        var active = Active();
        var spec = active?.Spec ?? PortableSpec();
        var sources = new Dictionary<string, string> {
            ["tools"] = Path.GetDirectoryName(active?.Interpreter ?? bundle.Python)!,
            ["libraries"] = active?.Libraries ?? Path.Combine(bundle.Root, ".kncomfy", "libraries")
        };
        if (active != null) sources["compat"] = Path.Combine(active.Root, "compat");
        else if (Layers.Ready(bundle)) sources["compat"] = Layers.Compat(bundle);
        var id = Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(Path.Combine(ArchiveRoot, id)).FullName;
        string file = Path.Combine(folder, "runtime.zip");
        try
        {
            progress("正在保存 Python、已安装包和独立依赖层…");
            var count = 0;
            byte[] buffer = new byte[256 * 1024];
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
            {
                var pins = Pins(active);
                if (pins.Count != 0)
                {
                    using var locks = zip.CreateEntry("package-locks.json").Open();
                    JsonSerializer.Serialize(locks, pins);
                }
                foreach (var (label, path) in sources)
                {
                    if (!Directory.Exists(path)) continue;
                    foreach (var item in LocalFiles.Files(path, token))
                    {
                        var name = label + "/" + Path.GetRelativePath(path, item).Replace('\\','/');
                        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
                        using var input = File.OpenRead(item);
                        using var output = entry.Open();
                        LocalFiles.Transfer(input, output, buffer, token);
                        if (++count % 5000 == 0) progress($"保存快照  ·  {count:N0} 个文件");
                    }
                }
            }
            progress("正在校验快照…");
            using var stream = File.OpenRead(file);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            var record = new RuntimeSnapshot(id, spec, DateTime.Now, stream.Length, digest);
            await File.WriteAllTextAsync(Path.Combine(folder,"snapshot.json"), JsonSerializer.Serialize(record), token);
            return record;
        }
        catch { LocalFiles.Discard(folder); throw; }
    }

    public Task<ManagedRuntime> RestoreAsync(string id, Action<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            Current();
            return await ExtractAsync(Snapshot(id), progress, token, null);
        }, token);

    async Task<ManagedRuntime> ExtractAsync(RuntimeSnapshot snapshot, Action<string> progress, CancellationToken token,
        Func<ManagedRuntime, Task>? repair)
    {
        var zipPath = Path.Combine(ArchiveRoot, snapshot.Id, "runtime.zip");
        using var input = File.OpenRead(zipPath);
        progress("核对快照 SHA-256…");
        if (Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != snapshot.Digest)
            throw new IOException("快照校验失败，已保留原环境。");
        input.Position = 0;
        var id = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Storage, id);
        Directory.CreateDirectory(root);
        var candidate = new ManagedRuntime(id, root, snapshot.Spec with { Copied = true }, DateTime.Now);
        try
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var count = 0;
            byte[] buffer = new byte[256 * 1024];
            progress("正在还原到新目录…");
            foreach (var item in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (item.FullName == "package-locks.json")
                {
                    if (item.Length > 1024 * 1024) throw new IOException("版本锁记录过大。");
                    item.ExtractToFile(PinFile(candidate));
                    Pins(candidate);
                    continue;
                }
                var parts = item.FullName.Split('/');
                if (parts.Length < 2 || parts[0] is not ("tools" or "libraries" or "compat") ||
                    parts.Any(x => x is "" or "." or ".." || x.EndsWith('.') || x.EndsWith(' ') ||
                        x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                    throw new IOException("快照内含异常路径。");
                var path = Path.GetFullPath(Path.Combine(root, item.FullName));
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("路径超出目标目录。");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var from = item.Open();
                using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                LocalFiles.Transfer(from, to, buffer, token);
                if (++count % 5000 == 0) progress($"还原环境  ·  {count:N0} / {zip.Entries.Count:N0}");
            }
            if (!File.Exists(candidate.Interpreter)) throw new IOException("快照内没有可用的 Python。");
            var actual = await RuntimeInstaller.Run(candidate.Interpreter, root, token, "-S", "-c",
                "import sys,os; print(os.path.normcase(os.path.realpath(sys.prefix)))");
            if (!actual.Equals(Path.GetDirectoryName(candidate.Interpreter), StringComparison.OrdinalIgnoreCase))
                throw new IOException("还原的 Python 仍依赖外部目录，已中止。");
            if (repair != null) await repair(candidate);
            token.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(root, "ready.json"), JsonSerializer.Serialize(candidate.Spec));
            var saved = Read(id);
            if (repair == null) Bind(id);
            return saved;
        }
        catch { LocalFiles.Discard(root); throw; }
    }
}
