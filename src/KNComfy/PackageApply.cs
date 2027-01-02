using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace KNComfy;

public sealed partial class RuntimeManager
{
    async Task PrepareWheels(PackagePlan plan, string exe, string job, Action<string> progress, CancellationToken token)
    {
        var downloads = Path.Combine(profile, "downloads");
        RejectLink(downloads);
        var cache = new WheelCache(downloads, progress);
        List<string> requirements = [];
        foreach (var change in plan.Changes.Where(x => x.After != null))
        {
            progress("校验 wheel  ·  " + change.Name);
            var source = change.Source!;
            string file;
            if (source == "googletrans-py")
                file = await Translation(exe, job, token);
            else if (Path.IsPathFullyQualified(source))
            {
                var local = LocalWheel(source);
                file = Path.Combine(job, Path.GetFileName(local));
                File.Copy(local, file);
            }
            else
            {
                var uri = new Uri(source);
                var name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
                var verified = await cache.FetchAsync(uri, name, change.Hash!, token);
                file = Path.Combine(job, name);
                File.Copy(verified, file);
            }
            using var stream = File.OpenRead(file);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            if (!hash.Equals(change.Hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("wheel 自预览后已变化，请重新检查。");
            requirements.Add($"{change.Name}=={change.After} --hash=sha256:{change.Hash}");
        }
        await File.WriteAllLinesAsync(Path.Combine(job, "approved.txt"), requirements, token);
    }

    Dictionary<string, string> CopySources(ManagedRuntime? active)
    {
        var sources = new Dictionary<string, string>
        {
            ["tools"] = Path.GetDirectoryName(active?.Interpreter ?? bundle.Python)!,
            ["libraries"] = active?.Libraries ?? Path.Combine(bundle.Root, ".kncomfy", "libraries")
        };
        if (active != null) sources["compat"] = Path.Combine(active.Root, "compat");
        else if (Layers.Ready(bundle)) sources["compat"] = Layers.Compat(bundle);
        return sources;
    }

    long CopySize(CancellationToken token)
    {
        long bytes = 0;
        foreach (var dir in CopySources(Active()).Values.Where(Directory.Exists))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*", options))
            {
                token.ThrowIfCancellationRequested();
                bytes += file.Length;
            }
        }
        return bytes;
    }

    // Make independent, writable files. Hard links would let pip or plugin scripts change the source.
    async Task CopyPackages(ManagedRuntime? active, ManagedRuntime target, Action<string> progress, CancellationToken token)
    {
        int count = 0;
        foreach (var (label, dir) in CopySources(active))
        {
            if (!Directory.Exists(dir)) continue;
            if (target.Root.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)) throw new IOException("副本不能嵌套在源目录中。");
            await Parallel.ForEachAsync(LocalFiles.Files(dir, token), new ParallelOptions
                { MaxDegreeOfParallelism = 4, CancellationToken = token }, (file, ct) =>
            {
                var dest = Path.Combine(target.Root, label, Path.GetRelativePath(dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
                var n = Interlocked.Increment(ref count);
                if (n % 5000 == 0) progress($"创建环境副本  ·  {n:N0} 个文件");
                return ValueTask.CompletedTask;
            });
        }
        var prefix = await RuntimeInstaller.Run(target.Interpreter, target.Root, token, "-S", "-c",
            "import sys,os; print(os.path.realpath(sys.prefix))");
        if (!prefix.Equals(Path.GetDirectoryName(target.Interpreter), StringComparison.OrdinalIgnoreCase))
            throw new IOException("副本仍依赖外部解释器，已停止。");
    }

    public Task<ManagedRuntime> ApplyPackagesAsync(PackagePlan plan, Action<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            var state = await Inventory(token);
            if (plan.Changes.Count == 0 || Stamp(state) != plan.Stamp)
                throw new IOException("环境、版本锁或变更计划已失效，请重新预览。");
            var active = Active();
            var spec = active?.Spec ?? PortableSpec();
            var id = Guid.NewGuid().ToString("N");
            var root = Path.Combine(Storage, id);
            var next = new ManagedRuntime(id, root, spec with { Copied = true }, DateTime.Now);
            var job = Directory.CreateTempSubdirectory("kncomfy-wheels-").FullName;
            try
            {
                await PrepareWheels(plan, state.Interpreter, job, progress, token);
                if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < plan.CopyBytes)
                    throw new IOException("副本所在磁盘可用空间不足，已停止。");
                progress("正在复制 Python 和依赖层，保留原环境…");
                RuntimeDisk.Create(root, progress);
                await CopyPackages(active, next, progress, token);
                var existing = plan.Changes.Where(x => x.Before != null).Select(x => x.Name).ToArray();
                if (existing.Length > 0)
                    await Tool(next.Interpreter, job, token, ["records", .. existing]);
                progress("正在应用已核对的变更…");
                if (plan.Changes.SingleOrDefault(x => x.After == null) is { } remove)
                    await Tool(next.Interpreter, job, token, "pip", "uninstall", "-y", remove.Name);
                else
                    await Tool(next.Interpreter, job, token, "pip", "install", "--no-index", "--find-links", job,
                        "--no-deps", "--only-binary=:all:", "--no-compile", "--require-hashes", "-r", "approved.txt");
                progress("复检已安装版本与依赖关系…");
                var report = await DependencyCheck.InspectLocked(Bundle.Scan(bundle.Root), profile, next, token);
                var expected = state.Report.Inventory.ToDictionary(p => p.Name, p => p.Version);
                foreach (var change in plan.Changes)
                    if (change.After != null) expected[change.Name] = change.After;
                    else expected.Remove(change.Name);
                if (report.Inventory.Count != expected.Count ||
                    report.Inventory.Any(p => expected.GetValueOrDefault(p.Name) != p.Version))
                    throw new IOException("副本中的包版本与计划不符，已停止切换。");
                var problems = report.Issues.Except(state.Report.Issues).ToList();
                if (problems.Count > 0)
                    throw new IOException("出现新冲突，保留原环境。\n" + string.Join("\n", problems.Take(8)
                        .Select(i => $"{i.Source}  ·  {i.Requirement}  ·  {i.Problem}")));
                token.ThrowIfCancellationRequested();
                SavePins(next, state.Pins);
                File.WriteAllText(Path.Combine(root, "ready.json"), JsonSerializer.Serialize(next.Spec));
                var installed = Read(id);
                Bind(id);
                return installed;
            }
            catch { LocalFiles.Discard(root); throw; }
            finally { LocalFiles.Discard(job); }
        }, token);
}
