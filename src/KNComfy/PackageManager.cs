using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

public enum PackageAction { Install, Upgrade, Version, Remove, LocalWheel, PluginDependencies }
public sealed record PackageRequest(PackageAction Action, string Name = "", string Version = "", string? File = null);
public sealed record PackageChange(string Name, string? Before, string? After, string? Source, string? Hash)
{
    public override string ToString() => $"{Name}    {Before ?? "未安装"} → {After ?? "卸载"}";
}

public sealed class PackagePlan
{
    internal string Stamp { get; }
    public long CopyBytes { get; }
    public IReadOnlyList<PackageChange> Changes { get; }
    public string Summary => string.Join("\n", Changes.Select(x => x.ToString()));
    internal PackagePlan(string stamp, List<PackageChange> items, long bytes = 0)
    {
        Stamp = stamp;
        CopyBytes = bytes;
        Changes = items.AsReadOnly();
    }
}

public sealed partial class RuntimeManager
{
    string PinFile(ManagedRuntime? runtime) => Path.Combine(runtime?.Root ?? Storage, "package-locks.json");

    internal Dictionary<string, string> Pins(ManagedRuntime? runtime)
    {
        CheckRoot();
        var file = PinFile(runtime);
        RejectLink(file);
        if (!File.Exists(file)) return [];
        try
        {
            var pins = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
            if (pins != null && pins.All(p => p.Value != null && PackagePolicy.Normalize(p.Key) == p.Key &&
                PackagePolicy.Version(p.Value) == p.Value)) return pins;
        }
        catch (JsonException) { }
        throw new IOException("版本锁记录无效，请核对 " + file);
    }

    void SavePins(ManagedRuntime? runtime, Dictionary<string, string> pins)
    {
        var file = PinFile(runtime);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(pins));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }

    async Task<PackageInventory> Inventory(CancellationToken token)
    {
        Current();
        var runtime = Active();
        var scan = Bundle.Scan(bundle.Root);
        if (scan.Core != bundle.Core || scan.Python != bundle.Python)
            throw new IOException("实例路径已变化，请重新扫描。");
        var report = await DependencyCheck.InspectLocked(scan, profile, runtime, token);
        return new(runtime?.Interpreter ?? bundle.Python, report, Pins(runtime));
    }

    public Task<PackageInventory> PackagesAsync(CancellationToken token) => Task.Run(async () =>
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        return await Inventory(token);
    }, token);

    public Task SetPinAsync(PackageInventory expected, string name, bool locked, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            var state = await Inventory(token);
            if (Stamp(expected) != Stamp(state)) throw new IOException("环境已变化，请刷新。");
            var key = PackagePolicy.Normalize(name);
            if (PackagePolicy.Protected(key)) throw new IOException("关键组件始终锁定。");
            if (locked)
            {
                var item = state.Report.Inventory.Single(x => x.Name == key);
                state.Pins[key] = PackagePolicy.Version(item.Version);
            }
            else state.Pins.Remove(key);
            token.ThrowIfCancellationRequested();
            SavePins(Active(), state.Pins);
        }, token);

    string Stamp(PackageInventory state) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { profile, core, state })));

    static async Task<string> Tool(string exe, string job, CancellationToken token, params string[] args)
    {
        var script = Path.Combine(job, "PackageTools.py");
        if (!File.Exists(script))
        {
            using var source = typeof(RuntimeManager).Assembly.GetManifestResourceStream("KNComfy.PackageTools.py")!;
            using var file = File.Create(script);
            await source.CopyToAsync(file, token);
        }
        return await RuntimeInstaller.Run(exe, job, token, ["-S", script, .. args]);
    }

    public Task<string[]> VersionsAsync(string name, CancellationToken token) => Task.Run(async () =>
    {
        var key = PackagePolicy.Normalize(name);
        using var guard = new PluginManager(bundle, profile).Acquire();
        Current();
        var job = Directory.CreateTempSubdirectory("kncomfy-index-").FullName;
        try
        {
            if (key == "googletrans-py") return new[] { "4.0.0" };
            var json = await Tool(Active()?.Interpreter ?? bundle.Python, job, token, "versions", key);
            return JsonSerializer.Deserialize<string[]>(json) ?? Array.Empty<string>();
        }
        finally { LocalFiles.Discard(job); }
    }, token);

    async Task<string> Translation(string exe, string job, CancellationToken token)
    {
        const string url = "https://files.pythonhosted.org/packages/50/e5/37d8bd1d6f186b642b29f3c7761eb162c54e2bbd3cfc0182dc2fb6c1327f/googletrans-py-4.0.0.tar.gz";
        var file = await new WheelCache(Path.Combine(profile, "downloads"), _ => { }).FetchAsync(new(url), "googletrans-py-4.0.0.tar.gz",
            "487963819ced88f1f81d848786e2d3e02544833d161cc5edb178a1f74bde6d98", token);
        await Tool(exe, job, token, "translation", file);
        return Path.Combine(job, "googletrans_py-4.0.0-py3-none-any.whl");
    }

    static string LocalWheel(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !Regex.IsMatch(Path.GetFileName(path), @"\A[a-zA-Z0-9][a-zA-Z0-9_.+-]*\.whl\z"))
            throw new IOException("请选择本地 wheel 文件。");
        LocalFiles.Plain(path);
        return Path.GetFullPath(path);
    }

    public Task<PackagePlan> PreviewPackagesAsync(PackageInventory expected, PackageRequest request,
        CancellationToken token) => Task.Run(async () =>
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        var state = await Inventory(token);
        var stamp = Stamp(state);
        if (stamp != Stamp(expected)) throw new IOException("环境或版本锁已变化，请刷新。");
        if (Active() == null) PortableSpec();
        var job = Directory.CreateTempSubdirectory("kncomfy-plan-").FullName;
        try
        {
            var items = state.Report.Inventory.ToDictionary(x => x.Name);
            foreach (var pin in state.Pins)
                if (items.GetValueOrDefault(pin.Key)?.Version != pin.Value)
                    throw new IOException($"已锁定的 {pin.Key} 版本与环境不一致，请核对。");
            string? local = null;
            List<string> requirements = [];
            if (request.Action == PackageAction.LocalWheel)
                local = LocalWheel(request.File);
            else if (request.Action == PackageAction.PluginDependencies)
                requirements.AddRange(state.PluginRequirements());
            else
            {
                var key = PackagePolicy.Normalize(request.Name);
                var old = items.GetValueOrDefault(key);
                state.Allow(key, request.Action == PackageAction.Remove);
                if (request.Action == PackageAction.Remove)
                    return new PackagePlan(stamp, [new(key, old!.Version, null, null, null)], CopySize(token));
                if (request.Action == PackageAction.Upgrade && old == null) throw new IOException("请先安装该包。");
                requirements.Add(request.Action == PackageAction.Version ?
                    key + "==" + PackagePolicy.Version(request.Version.Trim()) : key);
            }
            if (requirements.Count == 0 && local == null) return new PackagePlan(stamp, []);
            bool translation = requirements.Any(r => r is "googletrans-py" or "googletrans-py==4.0.0");
            if (translation) local = await Translation(state.Interpreter, job, token);
            var locks = items.Values.Where(i => PackagePolicy.Protected(i.Name) || state.Pins.ContainsKey(i.Name))
                .Select(i => PackagePolicy.Normalize(i.Name) + "==" + PackagePolicy.Version(i.Version));
            await File.WriteAllLinesAsync(Path.Combine(job, "locks.txt"), locks, token);
            List<string> args = ["pip", "install", "--index-url", "https://pypi.org/simple", "--only-binary=:all:",
                "--dry-run", "--report", "plan.json", "-c", "locks.txt"];
            if (request.Action == PackageAction.Upgrade) args.Add("--upgrade");
            if (local != null) args.Add(local);
            args.AddRange(requirements);
            await Tool(state.Interpreter, job, token, args.ToArray());
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(job, "plan.json")));
            List<PackageChange> changes = [];
            HashSet<string> providers = [];
            foreach (var item in report.RootElement.GetProperty("install").EnumerateArray())
            {
                var meta = item.GetProperty("metadata");
                var name = PackagePolicy.Normalize(meta.GetProperty("name").GetString()!);
                state.Allow(name);
                var version = PackagePolicy.Version(meta.GetProperty("version").GetString()!);
                if (PackagePolicy.Provider(name) is string module && !providers.Add(module))
                    throw new IOException($"计划包含多个 {module} 提供方，不能叠装。");
                var info = item.GetProperty("download_info");
                var uri = new Uri(info.GetProperty("url").GetString()!);
                var hash = info.GetProperty("archive_info").GetProperty("hashes").GetProperty("sha256").GetString()!;
                if (!Regex.IsMatch(hash, @"\A[a-f0-9]{64}\z")) throw new IOException("wheel 缺少有效的 SHA-256。");
                string source;
                if (uri.IsFile && local != null && string.Equals(uri.LocalPath, local, StringComparison.OrdinalIgnoreCase))
                    source = translation ? "googletrans-py" : local;
                else if (uri.Scheme == "https" && uri.Host == "files.pythonhosted.org" && uri.IsDefaultPort &&
                    uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" && uri.AbsolutePath.EndsWith(".whl"))
                    source = uri.AbsoluteUri;
                else throw new IOException("拒绝未知依赖来源 " + name);
                changes.Add(new(name, items.GetValueOrDefault(name)?.Version, version, source, hash));
            }
            if (changes.Count != 0)
            {
                await File.WriteAllTextAsync(Path.Combine(job, "consumers.json"), JsonSerializer.Serialize(state.Report.Links), token);
                var conflicts = await Tool(state.Interpreter, job, token, "conflicts");
                if (conflicts.Length != 0) throw new IOException("以下依赖与计划版本不兼容，已停止。\n" + conflicts);
            }
            return new PackagePlan(stamp, changes, changes.Count > 0 ? CopySize(token) : 0);
        }
        finally { LocalFiles.Discard(job); }
    }, token);
}
