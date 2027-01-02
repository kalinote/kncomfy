using System.IO;
using System.Text.Json;

namespace KNComfy;

public sealed record ManagedRuntime(string Id, string Root, RuntimeSpec Spec, DateTime Created)
{
    public string Interpreter => Path.Combine(Root, "tools", "python.exe");
    public string Libraries => Path.Combine(Root, "libraries");
    public override string ToString() => $"{Spec}   ·   {Created:yyyy-MM-dd HH:mm:ss}";
}

public sealed partial class RuntimeManager(Bundle bundle, string profile, CoreRelease? core)
{
    string Storage => Path.Combine(profile, "envs", core?.Sha ?? "original");
    string Binding => Path.Combine(Storage, "active.txt");

    public RuntimeManager(Bundle bundle, string profile) : this(bundle, profile, new CoreManager(bundle, profile).Read().Active) { }

    static void RejectLink(string path)
    {
        if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("环境目录包含链接，已停止操作。");
    }

    void CheckRoot()
    {
        if (core is { Valid: false }) throw new IOException("无效的核心提交号。");
        RejectLink(Path.Combine(profile, "envs"));
        RejectLink(Storage);
        RejectLink(Binding);
    }

    ManagedRuntime Read(string id)
    {
        if (!Guid.TryParseExact(id, "N", out var guid) || guid.ToString("N") != id)
            throw new IOException("环境选择无效，请恢复整合包 Python。");
        var root = Path.Combine(Storage, id);
        var marker = Path.Combine(root, "ready.json");
        RejectLink(root);
        RejectLink(marker);
        RejectLink(Path.Combine(root, "tools"));
        RejectLink(Path.Combine(root, "libraries"));
        RuntimeSpec? spec;
        try { spec = File.Exists(marker) ? JsonSerializer.Deserialize<RuntimeSpec>(File.ReadAllText(marker)) : null; }
        catch (JsonException) { spec = null; }
        if (spec is not { Recognized: true }) throw new IOException("环境记录不完整，请重新选择环境。");
        var item = new ManagedRuntime(id, root, spec, File.GetLastWriteTime(marker));
        RejectLink(item.Interpreter);
        if (!File.Exists(item.Interpreter)) throw new IOException("所选 Python 已丢失，请重新选择环境。");
        return item;
    }

    public ManagedRuntime? Active()
    {
        CheckRoot();
        return File.Exists(Binding) ? Read(File.ReadAllText(Binding).Trim()) : null;
    }

    public List<ManagedRuntime> Installed()
    {
        CheckRoot();
        var list = new List<ManagedRuntime>();
        if (Directory.Exists(Storage))
            foreach (var folder in Directory.EnumerateDirectories(Storage))
            {
                try { list.Add(Read(Path.GetFileName(folder))); }
                catch (IOException) { } // Incomplete installs are never selectable.
            }
        return list.OrderByDescending(x => x.Created).ToList();
    }

    CoreTarget Current()
    {
        var target = new CoreManager(bundle, profile).Resolve();
        if (target.Release != core) throw new IOException("核心版本已变化，请重新扫描。");
        return target;
    }

    public void Select(string? id)
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        Bind(id);
    }

    void Bind(string? id)
    {
        Current();
        CheckRoot();
        if (id == null) { if (File.Exists(Binding)) File.Delete(Binding); return; }
        var item = Read(id);
        var temp = Path.Combine(Storage, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temp, item.Id);
        File.Move(temp, Binding, true);
    }

    public Task<ManagedRuntime> CreateAsync(RuntimeSpec spec, Action<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            var target = Current();
            CheckRoot();
            RejectLink(Path.Combine(profile, "downloads"));
            if (!spec.Valid) throw new IOException("不支持的版本组合。");
            var id = Guid.NewGuid().ToString("N");
            var root = Path.Combine(Storage, id);
            Directory.CreateDirectory(Storage);
            if (Path.Exists(root)) throw new IOException("环境目录已存在。");
            RuntimeDisk.Create(root, progress);
            try
            {
                await new RuntimeInstaller(profile, progress).Install(root, target.Directory, spec, token);
                token.ThrowIfCancellationRequested();
                File.WriteAllText(Path.Combine(root, "ready.json"), JsonSerializer.Serialize(spec));
                return Read(id);
            }
            catch
            {
                try { Directory.Delete(root, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { progress("未完成的环境保留在 " + root); }
                throw;
            }
        }, token);
}
