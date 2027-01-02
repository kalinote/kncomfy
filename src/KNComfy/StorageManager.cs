using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

public enum StorageKind { Base, Bound, History, Orphan, Snapshot, Download, Partial, Unknown }

public sealed record StorageEntry(string Path, StorageKind Kind, string Label, string Core, DateTime Modified,
    long Logical, long Allocated, int Files, int Compressed, string Stamp, string Protection)
{
    public bool Cache => Kind is StorageKind.Download or StorageKind.Partial;
    public bool CanDelete => Protection == "" && (Cache || Kind is StorageKind.History or StorageKind.Orphan);
    public string Category => Kind switch
    {
        StorageKind.Base => "原始 Python",
        StorageKind.Bound => "已绑定",
        StorageKind.History => "历史环境",
        StorageKind.Orphan => "孤立环境",
        StorageKind.Snapshot => "快照",
        StorageKind.Download => "下载缓存",
        StorageKind.Partial => "下载残留",
        _ => "待核对"
    };
    public string Size => Format(Allocated);
    public string Detail => $"{Core}   ·   {Modified:yyyy-MM-dd HH:mm}   ·   {Files:N0} 个文件" +
        (Compressed > 0 ? $"   ·   已压缩 {Compressed:N0} 个" : "") + (Protection == "" ? "" : "   ·   " + Protection);

    public static string Format(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / 1073741824d:N2} GiB",
        >= 1L << 20 => $"{bytes / 1048576d:N1} MiB",
        >= 1024 => $"{bytes / 1024d:N1} KiB",
        _ => $"{bytes} B"
    };
}

public sealed class StorageManager(Bundle bundle, string profile)
{
    static bool Id(string value) => Guid.TryParseExact(value, "N", out var id) && id.ToString("N") == value;
    static bool CoreKey(string value) => value == "original" || Regex.IsMatch(value, @"\A[0-9a-f]{40}\z");

    static void CheckParents(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists || dir.LinkTarget != null) LocalFiles.Plain(dir.FullName);
    }

    FileStream Lock()
    {
        CheckParents(profile);
        var file = Path.Combine(profile, "session.lock");
        if (Path.Exists(file)) LocalFiles.Plain(file);
        return new PluginManager(bundle, profile).Acquire();
    }

    public Task<List<StorageEntry>> ScanAsync(Action<string> progress, CancellationToken token) => Task.Run(() =>
    {
        using var guard = Lock();
        return Scan(null, progress, token).OrderByDescending(x => x.Allocated).ThenBy(x => x.Path).ToList();
    }, token);

    // Keep the newest unbound copy of each installed core out of the suggested cleanup.
    public static IEnumerable<StorageEntry> OlderHistory(IEnumerable<StorageEntry> entries) =>
        entries.Where(x => x.CanDelete && x.Kind == StorageKind.History)
            .GroupBy(x => System.IO.Path.GetDirectoryName(x.Path))
            .SelectMany(group => group.OrderByDescending(x => x.Modified).ThenBy(x => x.Path).Skip(1));

    public Task<long> DeleteAsync(IEnumerable<StorageEntry> selected, Action<string> progress, CancellationToken token) =>
        ApplyAsync(selected, false, progress, token);

    public Task<long> CompactAsync(IEnumerable<StorageEntry> selected, Action<string> progress, CancellationToken token) =>
        ApplyAsync(selected, true, progress, token);

    Task<long> ApplyAsync(IEnumerable<StorageEntry> selected, bool compact, Action<string> progress, CancellationToken token)
    {
        var requested = selected.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
        return Task.Run(() =>
        {
            using var guard = Lock();
            if (requested.Count == 0 || requested.Values.Any(x => !x.CanDelete || (compact && x.Cache)))
                throw new IOException("请选择支持此操作的项目。");
            progress("正在重新核对文件、核心和环境绑定…");
            // Only use canonical targets rediscovered under this profile, never paths supplied by the caller.
            var fresh = Scan(requested.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), progress, token);
            // Allocation can settle after NTFS flushes compressed data, even with unchanged metadata.
            if (fresh.Count != requested.Count || fresh.Any(item =>
                !item.CanDelete || requested[item.Path] with { Allocated = item.Allocated } != item))
                throw new IOException("文件或绑定自预览后已变化，请重新扫描。");
            token.ThrowIfCancellationRequested();
            long bytes = 0;
            foreach (var item in fresh)
            {
                token.ThrowIfCancellationRequested();
                progress((compact ? "正在压缩  ·  " : "正在清理  ·  ") + item.Label);
                CheckParents(Path.GetDirectoryName(item.Path)!);
                LocalFiles.Plain(item.Path);
                if (item.Cache) File.Delete(item.Path);
                else
                {
                    CheckBinding(Path.GetDirectoryName(item.Path)!, out string? bound);
                    if (bound == Path.GetFileName(item.Path)) throw new IOException("该环境已被绑定。");
                    if (compact)
                    {
                        int count = 0;
                        foreach (var path in LocalFiles.Files(item.Path, token))
                            if (RuntimeDisk.Compact(path) && ++count % 1000 == 0) progress($"已压缩 {count:N0} 个文件…");
                        var after = Measure(new DirectoryInfo(item.Path), item.Kind, item.Label, item.Core,
                            item.Modified, item.Protection, token);
                        bytes -= after.Allocated;
                    }
                    else
                    {
                        // Finish each directory as a unit; cancellation is observed between entries.
                        Directory.Delete(item.Path, true);
                    }
                }
                bytes += item.Allocated;
            }
            return bytes;
        }, token);
    }

    static void CheckBinding(string group, out string? bound)
    {
        bound = null;
        var file = Path.Combine(group, "active.txt");
        try { LocalFiles.Plain(file); }
        catch (FileNotFoundException) { return; }
        bound = File.ReadAllText(file).Trim();
        if (!Id(bound) || !Directory.Exists(Path.Combine(group, bound)))
            throw new IOException("环境绑定记录异常，请先在「运行环境」恢复选择。");
    }

    List<StorageEntry> Scan(HashSet<string>? wanted, Action<string> progress, CancellationToken token)
    {
        var entries = new List<StorageEntry>();
        bool Include(string path) => wanted == null || wanted.Contains(path);
        void Inspect(FileSystemInfo root, StorageKind kind, string label, string core, DateTime time, string protection)
        {
            token.ThrowIfCancellationRequested();
            if (root is DirectoryInfo) progress("统计占用  ·  " + core + "  ·  " + label);
            try { entries.Add(Measure(root, kind, label, core, time, protection, token)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entries.Add(new(root.FullName, StorageKind.Unknown, label, core, time, 0, 0, 0, 0, "", "含链接或读取失败，未统计"));
            }
        }

        if (wanted == null)
        {
            var dir = new DirectoryInfo(Path.GetDirectoryName(bundle.Python)!);
            if (dir.Name.Equals("Scripts", StringComparison.OrdinalIgnoreCase) && dir.Parent != null)
                dir = dir.Parent;
            Inspect(dir, StorageKind.Base, "Python " + bundle.PythonVersion + "   ·   PyTorch " + bundle.Torch,
                "实例自带", dir.CreationTime, "始终保留");
        }

        var coreRoot = Path.Combine(profile, "cores");
        CheckParents(coreRoot);
        var selectionFile = Path.Combine(profile, "core-selection.json");
        if (Path.Exists(selectionFile)) LocalFiles.Plain(selectionFile);
        var selection = new CoreManager(bundle, profile).Read();
        foreach (var name in new[] { "envs", "snapshots" })
        {
            var folder = new DirectoryInfo(Path.Combine(profile, name));
            if (!folder.Exists) continue;
            LocalFiles.Plain(folder.FullName);
            foreach (var group in folder.EnumerateDirectories())
            {
                token.ThrowIfCancellationRequested();
                if (!CoreKey(group.Name)) continue;
                LocalFiles.Plain(group.FullName);
                bool original = group.Name == "original";
                string core = original ? "安装目录中的核心" : group.Name[..10];
                var location = Path.Combine(coreRoot, group.Name);
                bool missing = !original && !Path.Exists(location) && selection.Active?.Sha != group.Name &&
                    !selection.History.Any(x => x?.Sha == group.Name);
                if (!original && Directory.Exists(location))
                {
                    CheckParents(Path.Combine(location, ".git"));
                    var marker = Path.Combine(location, ".git", "kncomfy-release");
                    if (File.Exists(marker))
                    {
                        LocalFiles.Plain(marker);
                        var release = new CoreRelease(File.ReadAllText(marker).Trim(), group.Name);
                        if (release.Valid) core = release.Tag + " / " + core;
                    }
                }

                string? bound = null;
                bool broken = false;
                if (name == "envs")
                    try { CheckBinding(group.FullName, out bound); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { broken = true; }
                foreach (var dir in group.EnumerateDirectories())
                {
                    if (!Id(dir.Name) || !Include(dir.FullName)) continue;
                    string label = dir.Name[..10], reason = "记录不完整，仅供核对";
                    var kind = StorageKind.Unknown;
                    var time = dir.CreationTime;
                    try
                    {
                        LocalFiles.Plain(dir.FullName);
                        if (name == "snapshots")
                        {
                            kind = StorageKind.Snapshot;
                            reason = "保留还原点";
                            label = "运行环境快照  ·  " + label;
                        }
                        else
                        {
                            var marker = Path.Combine(dir.FullName, "ready.json");
                            LocalFiles.Plain(marker);
                            var spec = JsonSerializer.Deserialize<RuntimeSpec>(File.ReadAllText(marker));
                            LocalFiles.Plain(Path.Combine(dir.FullName, "tools"));
                            var python = Path.Combine(dir.FullName, "tools", "python.exe");
                            if (spec is { Recognized: true } && File.Exists(python))
                            {
                                time = File.GetLastWriteTime(marker);
                                label = spec + "   ·   " + label;
                                kind = broken ? StorageKind.Unknown : bound == dir.Name ? StorageKind.Bound :
                                    missing ? StorageKind.Orphan : StorageKind.History;
                                reason = broken ? "绑定异常，禁止清理" : kind == StorageKind.Bound ? "核心正在使用" : "";
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
                    Inspect(dir, kind, label, core, time, reason);
                }
            }
        }

        var downloads = new DirectoryInfo(Path.Combine(profile, "downloads"));
        if (downloads.Exists)
        {
            LocalFiles.Plain(downloads.FullName);
            foreach (var file in downloads.EnumerateFiles())
            {
                if (!Include(file.FullName)) continue;
                bool partial = file.Extension == ".part" && Id(Path.GetFileNameWithoutExtension(file.Name));
                if (!partial && file.Name != Path.GetFileName(PromptResources.Url) &&
                    file.Name != "googletrans-py-4.0.0.tar.gz" && !Regex.IsMatch(file.Name,
                    @"\A(?:python\.[0-9]+\.[0-9]+\.[0-9]+\.nupkg|[a-zA-Z0-9_]+-[a-zA-Z0-9_.+]+-(?:[a-zA-Z0-9_.]+-){2,3}[a-zA-Z0-9_.]+\.whl)\z"))
                    continue;
                Inspect(file, partial ? StorageKind.Partial : StorageKind.Download, file.Name, "实例缓存",
                    file.LastWriteTime, partial && file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1) ? "不足 24 小时" : "");
            }
        }
        return entries;
    }

    static StorageEntry Measure(FileSystemInfo root, StorageKind kind, string label, string core,
        DateTime time, string protection, CancellationToken token)
    {
        long logical = 0, allocated = 0;
        int files = 0, compressed = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Walk(FileSystemInfo item)
        {
            token.ThrowIfCancellationRequested();
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("目录含链接。");
            hash.AppendData(Encoding.Unicode.GetBytes(item.Name));
            hash.AppendData(BitConverter.GetBytes(item.CreationTimeUtc.Ticks));
            hash.AppendData(BitConverter.GetBytes(item.LastWriteTimeUtc.Ticks));
            hash.AppendData(BitConverter.GetBytes((int)item.Attributes));
            if (item is DirectoryInfo dir)
            {
                foreach (var child in dir.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
                    Walk(child);
                hash.AppendData([0, 0]);
                return;
            }
            var file = (FileInfo)item;
            var (size, shared) = RuntimeDisk.Measure(file);
            if (shared || file.IsReadOnly) protection = "含硬链接或只读文件";
            hash.AppendData(BitConverter.GetBytes(file.Length));
            files++;
            logical += file.Length;
            allocated += size;
            if ((file.Attributes & FileAttributes.Compressed) != 0) compressed++;
        }
        Walk(root);
        return new(root.FullName, kind, label, core, time, logical, allocated, files, compressed,
            Convert.ToHexString(hash.GetHashAndReset()), protection);
    }
}
