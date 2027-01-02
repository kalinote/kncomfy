using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace KNComfy;

internal static class LegacyComponents
{
    internal static List<string> Inspect(string root)
    {
        List<string> found = [];
        foreach (var name in new[] { "绘世启动器.exe", "绘世.exe", "StableDiffusionWebUILauncher.exe" })
            if (File.Exists(Path.Combine(root, name))) found.Add(name);
        var launcher = Path.Combine(root, ".launcher");
        if (Directory.Exists(launcher))
        {
            if (File.GetAttributes(launcher).HasFlag(FileAttributes.ReparsePoint))
                found.Add(".launcher（链接，未进入）");
            else
            {
                var names = new[] { "StableDiffusionWebUILauncher.exe", "StableDiffusionWebUILauncher.dll",
                    "preference.json", "data.json", "matsu.exe", "micromamba.exe", "aria2c.exe" };
                var files = names.Where(n => File.Exists(Path.Combine(launcher, n))).ToArray();
                found.Add(files.Length == 0 ? ".launcher（来源待核对）" : ".launcher  ·  " + string.Join("、", files));
            }
        }
        if (File.Exists(Path.Combine(root, ".app_path"))) found.Add(".app_path（核心目录提示，可能仍在使用）");
        var cache = Path.Combine(root, ".cache");
        if (Directory.Exists(cache) && !File.GetAttributes(cache).HasFlag(FileAttributes.ReparsePoint) &&
            Directory.Exists(Path.Combine(cache, "sdwebuilauncher")))
            found.Add(".cache\\sdwebuilauncher（专用缓存）");
        return found;
    }
}

internal enum ImportKind { Workflow, Model, Companion, LegacyWeight }

internal sealed record ImportItem(ImportKind Kind, string Relative, string From, string To, long Size, DateTime Modified, bool Exists)
{
    public bool Selected { get; set; } = Kind == ImportKind.Workflow;
    public string Category => Kind switch
    {
        ImportKind.Model => "模型", ImportKind.Companion => "配套文件",
        ImportKind.LegacyWeight => "仅限可信", _ => "工作流"
    };
    public string Description => $"{Relative}   ·   {StorageEntry.Format(Size)}" + (Exists ? "   ·   已有，仅读取比对" : "");
}

internal sealed record ImportResult(int Copied, int Identical, List<string> Conflicts)
{
    public string Summary => $"已复制并校验 {Copied}   ·   内容相同 {Identical}   ·   保留同名冲突 {Conflicts.Count}";
}

internal sealed class BundleMigration
{
    readonly Bundle target;
    readonly string profile;
    readonly bool separate;
    readonly string workflowSource;
    readonly string sourceCore;
    internal string Source { get; }
    internal string Models { get; }
    internal string Workflows { get; }
    internal List<string> Components { get; }
    internal List<ImportItem> Items { get; } = [];
    internal List<string> Skipped { get; } = [];
    internal bool Shared { get; }

    internal static string WorkflowFolder(Bundle b, string profile, bool separate)
    {
        var active = new CoreManager(b, profile).Resolve();
        var user = active.Release != null || separate ? active.UserDirectory : Path.Combine(b.Core, "user");
        return Path.Combine(user, "default", "workflows");
    }

    static bool Inside(string parent, string path) => InstanceCatalog.Same(parent, path) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // Check every existing ancestor, including junctions above a selected library.
    static void PlainPath(string path)
    {
        for (var part = new DirectoryInfo(path); part != null; part = part.Parent)
            if (Path.Exists(part.FullName)) LocalFiles.Plain(part.FullName);
    }

    internal BundleMigration(Bundle target, string profile, bool separate, string source, string? customWorkflows = null)
    {
        this.target = target;
        this.profile = profile;
        this.separate = separate;
        (Source, sourceCore) = Bundle.Locate(source);
        if (!File.Exists(Path.Combine(sourceCore, "main.py")) || !Inside(Source, sourceCore))
            throw new IOException("请选择旧整合包根目录或包含 main.py 的 ComfyUI 目录。");
        workflowSource = customWorkflows == null ? Path.Combine(sourceCore, "user", "default", "workflows")
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(customWorkflows));
        if (customWorkflows != null && !Directory.Exists(workflowSource)) throw new IOException("工作流来源目录不可用。");
        Models = Path.Combine(target.Core, "models");
        Workflows = WorkflowFolder(target, profile, separate);
        foreach (var path in new[] { sourceCore, target.Core, profile, workflowSource, Models, Workflows }) PlainPath(path);
        foreach (var from in new[] { Source, workflowSource })
            foreach (var to in new[] { target.Root, profile, Workflows })
                if (Inside(from, to) || Inside(to, from))
                    throw new IOException("来源与接收实例不能相同或嵌套。请先切换到独立实例，再选择旧目录。");
        Components = LegacyComponents.Inspect(Source);
        Shared = new ModelSharing(target, profile).Roots().Any(root => Inside(Source, root));
    }

    static ImportKind? ModelKind(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name.EndsWith(".progress.json") || name == "source.json") return null;
        return Path.GetExtension(name) switch
        {
            ".safetensors" or ".gguf" or ".onnx" or ".sft" or ".safetensor" => ImportKind.Model,
            ".pt" or ".pth" or ".bin" or ".ckpt" or ".pt2" => ImportKind.LegacyWeight,
            ".json" or ".yaml" or ".yml" or ".model" or ".tiktoken" or ".vocab" or ".data" => ImportKind.Companion,
            ".txt" when name is "merges.txt" or "vocab.txt" => ImportKind.Companion,
            _ => null
        };
    }

    static bool Workflow(string file)
    {
        if (new FileInfo(file).Length > 64 * 1024 * 1024) return false;
        try
        {
            using var stream = File.OpenRead(file);
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 128 });
            var root = json.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                (root.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array ||
                 root.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Object &&
                    p.Value.TryGetProperty("class_type", out var type) && type.ValueKind == JsonValueKind.String));
        }
        catch (JsonException) { return false; }
    }

    internal void Scan(CancellationToken token)
    {
        Items.Clear();
        Skipped.Clear();
        Read(workflowSource, workflowSource, Workflows, true);
        var models = Path.Combine(sourceCore, "models");
        Read(models, models, Models, false);

        void Read(string root, string dir, string destination, bool workflows)
        {
            if (!Directory.Exists(dir)) return;
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            {
                Skipped.Add("链接  ·  " + Path.GetRelativePath(root, dir));
                return;
            }
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || entry.Name.StartsWith('.') || entry.Name == "__pycache__")
                {
                    Skipped.Add("链接或隐藏项  ·  " + relative);
                    continue;
                }
                if (entry is DirectoryInfo) { Read(root, entry.FullName, destination, workflows); continue; }
                var file = (FileInfo)entry;
                ImportKind? kind = !workflows ? ModelKind(relative) :
                    file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase) && Workflow(file.FullName) ? ImportKind.Workflow : null;
                if (kind == null || file.Length == 0)
                {
                    Skipped.Add("未纳入  ·  " + relative);
                    continue;
                }
                string to = Path.GetFullPath(relative, destination);
                if (!Inside(destination, to)) throw new IOException("目标路径无效。");
                PlainPath(to);
                Items.Add(new(kind.Value, relative, file.FullName, to, file.Length, file.LastWriteTimeUtc, Path.Exists(to)));
            }
        }
    }

    internal ImportResult Copy(IReadOnlyList<ImportItem> chosen, Action<string> report, CancellationToken token)
    {
        var known = Items.ToHashSet(ReferenceEqualityComparer.Instance);
        if (chosen.Count == 0 || chosen.Any(i => !known.Remove(i))) throw new IOException("请重新选择迁移文件。");
        token.ThrowIfCancellationRequested();
        PlainPath(target.Core);
        PlainPath(profile);
        using var guard = new PluginManager(target, profile).Acquire();
        if (!InstanceCatalog.Same(Workflows, WorkflowFolder(target, profile, separate)))
            throw new IOException("核心已切换，请重新扫描。");
        foreach (var drive in chosen.Where(i => !i.Exists).GroupBy(i => Path.GetPathRoot(i.To)!, StringComparer.OrdinalIgnoreCase))
            if (drive.Key.Length == 3 &&
                new DriveInfo(drive.Key).AvailableFreeSpace < drive.Sum(i => i.Size))
                throw new IOException($"{drive.Key} 可用空间不足，请减少勾选项。");

        int copied = 0, same = 0;
        List<string> conflicts = [];
        var buffer = new byte[1024 * 1024];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int n = 0; n < chosen.Count; n++)
        {
            token.ThrowIfCancellationRequested();
            var item = chosen[n];
            PlainPath(item.From);
            PlainPath(item.To);
            var prefix = $"{n + 1} / {chosen.Count}  ·  {item.Relative}";
            report(prefix);
            using var input = File.OpenRead(item.From);
            if (input.Length != item.Size || File.GetLastWriteTimeUtc(item.From) != item.Modified)
                throw new IOException($"来源已变化，请重新扫描。{item.Relative}");
            if (Path.Exists(item.To))
            {
                if (File.Exists(item.To) && new FileInfo(item.To).Length == item.Size &&
                    Digest(input, null, "比对来源").SequenceEqual(DigestFile(item.To))) same++;
                else conflicts.Add(item.Relative);
                continue;
            }
            if (item.Exists) throw new IOException("目标文件已变化，请重新扫描。");
            string dir = Path.GetDirectoryName(item.To)!;
            Directory.CreateDirectory(dir);
            PlainPath(dir);
            string temp = Path.Combine(dir, $".kncomfy-{Guid.NewGuid():N}.part");
            var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                byte[] hash;
                using (output)
                {
                    hash = Digest(input, output, "复制");
                    output.Flush(true);
                }
                if (!hash.SequenceEqual(DigestFile(temp))) throw new IOException($"校验失败。{item.Relative}");
                token.ThrowIfCancellationRequested();
                File.Move(temp, item.To, false);
                copied++;
            }
            finally { File.Delete(temp); }

            byte[] DigestFile(string path)
            {
                using var stream = File.OpenRead(path);
                return Digest(stream, null, "校验");
            }

            byte[] Digest(Stream stream, Stream? output, string status)
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int count;
                while ((count = stream.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    sha.AppendData(buffer, 0, count);
                    output?.Write(buffer, 0, count);
                    if (clock.ElapsedMilliseconds < 200) continue;
                    report($"{prefix}  ·  {status} {stream.Position * 100 / item.Size}%");
                    clock.Restart();
                }
                return sha.GetHashAndReset();
            }
        }
        return new(copied, same, conflicts);
    }
}
