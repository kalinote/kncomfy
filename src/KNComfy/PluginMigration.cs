using System.IO;

namespace KNComfy;

public sealed record MigrationEntry(string Folder, string Name, bool Disabled, string Reason)
{
    public bool Available => Reason.Length == 0;
    public bool Chosen { get; set; } = Reason.Length == 0;
    public string Label => $"{Name}   ·   {(Disabled ? "已禁用" : "已启用")}" +
        (Available ? "" : "   ·   " + Reason);
}

public sealed partial class PluginManager
{
    static bool ContainsPath(string parent, string path) =>
        Path.TrimEndingDirectorySeparator(path).Equals(parent, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    string MigrationRoot(string source)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        if (!Path.GetFileName(root).Equals("custom_nodes", StringComparison.OrdinalIgnoreCase))
            root = Path.Combine(Bundle.Scan(root).Core, "custom_nodes");
        if (!Directory.Exists(root)) throw new IOException("请选择整合包、核心或 custom_nodes 目录。");
        if (ContainsPath(root, Nodes) || ContainsPath(Nodes, root) || ContainsPath(root, Store) || ContainsPath(Store, root))
            throw new IOException("来源与目标目录重叠。");
        NoLink(root);
        NoLink(Nodes);
        return root;
    }

    public List<MigrationEntry> PreviewMigration(string source)
    {
        var root = MigrationRoot(source);
        HashSet<string> origins = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(Nodes))
            foreach (var dir in Directory.EnumerateDirectories(Nodes))
            {
                names.Add(NodeInfo.BaseName(Path.GetFileName(dir)));
                if (Origin(dir) is string url) origins.Add(Canonical(url));
            }
        List<MigrationEntry> items = [];
        foreach (var path in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
        {
            var folder = Path.GetFileName(path);
            if (folder.StartsWith('.') || folder == "__pycache__") continue;
            var name = NodeInfo.BaseName(folder);
            string reason = "";
            try
            {
                ValidateName(name);
                NoLink(path);
                NoLink(Path.Combine(path, ".git"));
                if (File.Exists(Path.Combine(path, ".git"))) reason = "外部 Git 工作树";
                else if (!File.Exists(Path.Combine(path, "__init__.py"))) reason = "缺少入口";
                else if (names.Contains(name) || File.Exists(Path.Combine(Nodes, folder))) reason = "同名节点";
                else if (Origin(path) is string url && !origins.Add(Canonical(url))) reason = "相同仓库";
                else names.Add(name);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            { reason = "路径不可用"; }
            items.Add(new(folder, name, folder != name, reason));
        }
        return items;
    }

    public Task<int> MigrateAsync(string source, IReadOnlyCollection<string> selected, Action<string> progress,
        CancellationToken token) => Task.Run(() =>
    {
        using var guard = Acquire();
        var root = MigrationRoot(source);
        var selection = selected.ToHashSet(StringComparer.Ordinal);
        var items = PreviewMigration(root).Where(x => x.Available && selection.Contains(x.Folder)).ToList();
        if (items.Count == 0 || items.Count != selected.Count) throw new IOException("所选节点已变化，请重新预览。");
        var staging = Path.Combine(Store, "migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        List<(string Path, string Staged)> moved = [];
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var entry = items[i];
                progress($"复制 {entry.Name}  ·  {i + 1} / {items.Count}");
                var from = Child(root, entry.Folder);
                var to = Child(staging, entry.Folder);
                foreach (var file in LocalFiles.Files(from, token))
                {
                    var relative = Path.GetRelativePath(from, file);
                    if (relative.Split(Path.DirectorySeparatorChar).Any(p => p == "__pycache__")) continue;
                    var dest = Path.Combine(to, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, false);
                }
                if (!File.Exists(Path.Combine(to, "__init__.py"))) throw new IOException("复制期间节点已变化。");
            }
            Directory.CreateDirectory(Nodes);
            foreach (var entry in items)
            {
                token.ThrowIfCancellationRequested();
                var target = Destination(entry.Name, entry.Disabled);
                if (Path.Exists(Destination(entry.Name, !entry.Disabled))) throw new IOException("目标已有同名节点。");
                var from = Child(staging, entry.Folder);
                Directory.Move(from, target);
                moved.Add((target, from));
            }
            return moved.Count;
        }
        catch
        {
            foreach (var (target, temp) in moved.AsEnumerable().Reverse()) Directory.Move(target, temp);
            throw;
        }
        finally { LocalFiles.Discard(staging); }
    }, token);
}
