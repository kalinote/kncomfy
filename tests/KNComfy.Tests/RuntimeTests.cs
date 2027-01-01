using KNComfy;
using System.IO;
using System.Text.Json;

internal static class RuntimeTests
{
    public static void CheckMetadata(Bundle bundle, string home, string python, Action<bool, string> check)
    {
        string source = Directory.CreateDirectory(Path.Combine(home, "audit-node")).FullName;
        var node = new NodeInfo("test-node", source, "", "requirements.txt");
        var input = bundle with { Python = Path.GetFullPath(python), Nodes = [node] };
        File.WriteAllText(Path.Combine(source, "__init__.py"), "raise RuntimeError('must not import')");
        File.WriteAllText(Path.Combine(source, "requirements.txt"),
            "kncomfy-fixture>=2\nkncomfy-unavailable\nkncomfy-other; sys_platform == 'linux'\n-r example.txt");
        var metadata = Directory.CreateDirectory(Path.Combine(Layers.DependencyDir(input, node),
            "kncomfy_fixture-1.0.dist-info")).FullName;
        File.WriteAllText(Path.Combine(metadata, "METADATA"), "Metadata-Version: 2.1\nName: kncomfy-fixture\nVersion: 1.0\n");
        var result = DependencyCheck.InspectAsync(input, home, default).GetAwaiter().GetResult();
        var issues = result.Issues.Where(x => x.Source == node.Name).ToList();
        check(result.Plugins == 1 && issues.Count == 3 &&
              issues.Any(x => x.Problem.Contains("1.0")) && issues.Any(x => x.Problem.Contains("缺少")) &&
              issues.Any(x => x.Problem.Contains("核对")), "Audit version conflicts, missing packages, markers and unsupported declarations");
        var disabled = input with { Nodes = [node with { DirectoryPath = source + ".disabled" }] };
        check(DependencyCheck.InspectAsync(disabled, home, default).GetAwaiter().GetResult().Plugins == 0,
            "Disabled plugin requirements are excluded from audit");
    }

    public static void Run(Bundle bundle, string home, Action<bool, string> check)
    {
        var cpu = new RuntimeSpec("3.11.9", "2.11.0", "cpu");
        var gpu = new RuntimeSpec("3.12.10", "2.10.0", "cu130");
        check(cpu.Valid && gpu.Valid && !(gpu with { Python = "../outside" }).Valid &&
              !(cpu with { Torch = "nightly" }).Valid && !(cpu with { Build = "unknown" }).Valid,
            "Runtime selector only accepts supported releases and backends");

        var manager = new RuntimeManager(bundle, home);
        var core = new CoreManager(bundle, home);
        var release = new CoreRelease("v1.0.0", new string('d', 40));
        string New(RuntimeSpec spec, string key, bool ready)
        {
            var id = Guid.NewGuid().ToString("N");
            var path = Path.Combine(home, "envs", key, id);
            Directory.CreateDirectory(Path.Combine(path, "tools"));
            File.WriteAllText(Path.Combine(path, "tools", "python.exe"), "");
            if (ready) File.WriteAllText(Path.Combine(path, "ready.json"), JsonSerializer.Serialize(spec));
            return id;
        }
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            { check(true, label); return; }
            throw new Exception(label);
        }

        var cpuId = New(cpu, "original", true);
        var gpuId = New(gpu, release.Sha, true);
        var incomplete = New(cpu, "original", false);
        check(manager.Active() == null && manager.Installed().Single().Id == cpuId,
            "Only complete environments appear and none activates implicitly");
        Reject(() => manager.Select(incomplete), "An incomplete install cannot be selected");
        Reject(() => manager.Select("../outside"), "Runtime path traversal is rejected");
        Reject(() => manager.Select(gpuId), "IDs cannot straddle core versions");
        using (new PluginManager(bundle, home).Acquire())
            Reject(() => manager.Select(cpuId), "Cannot rebind a running instance");
        manager.Select(cpuId);
        var plan = Launch.Plan(bundle, new(Memory: 3), home);
        check(plan.FileName == manager.Active()!.Interpreter && plan.ArgumentList.Contains("--cpu") &&
            !plan.ArgumentList.Contains("--highvram") && !plan.Environment.ContainsKey("CUDA_PATH"),
            "CPU-only runtime overrides GPU memory flags in launch plan");
        Reject(() => manager.CreateAsync(cpu, _ => { }, new(true)).GetAwaiter().GetResult(),
            "Cancellation leaves selected interpreter intact");
        Reject(() => manager.CreateAsync(gpu, _ => { }, default).GetAwaiter().GetResult(),
            "Missing core requirements stop installation before networking");
        check(manager.Active()!.Id == cpuId && manager.Installed().Count == 1, "Failed creation preserves prior binding");

        var cached = Path.Combine(home, "cores", release.Sha);
        Directory.CreateDirectory(Path.Combine(cached, ".git"));
        Directory.CreateDirectory(Path.Combine(cached, "comfy"));
        File.WriteAllText(Path.Combine(cached, "main.py"), "# second");
        File.WriteAllText(Path.Combine(cached, ".git", "HEAD"), release.Sha);
        File.WriteAllText(Path.Combine(cached, ".git", "kncomfy-release"), release.Tag);
        File.WriteAllText(Path.Combine(cached, "comfy", "cli_args.py"),
            "--base-directory --temp-directory --user-directory --disable-all-custom-nodes --disable-auto-launch");
        core.SwitchAsync(release, default).GetAwaiter().GetResult();
        Reject(() => manager.Select(null), "Stale core window cannot remove a binding");
        var other = new RuntimeManager(bundle, home);
        check(Launch.Plan(bundle, new(), home).FileName == bundle.Python, "Unbound core defaults to bundled Python");
        other.Select(gpuId);
        var otherPlan = Launch.Plan(bundle, new(Memory: 1, SkipNodes: false), home);
        check(otherPlan.FileName == other.Active()!.Interpreter && otherPlan.WorkingDirectory == cached &&
            otherPlan.ArgumentList.Contains("--lowvram") && otherPlan.Environment["PATH"]!.StartsWith(Path.GetDirectoryName(otherPlan.FileName)!),
            "Per-core GPU interpreter and executable search path");
        var nodeDir = Directory.CreateDirectory(Path.Combine(home, "mock-node")).FullName;
        File.WriteAllText(Path.Combine(nodeDir, "requirements.txt"), "Pillow");
        var node = new NodeInfo("mock", nodeDir, "", "");
        var data = bundle with { Nodes = [node] };
        var dep = Directory.CreateDirectory(Layers.DependencyDir(data, node, other.Active())).FullName;
        check(Launch.Plan(data, new(SkipNodes: false), home).Environment["PYTHONPATH"] == dep &&
            !Launch.Plan(data, new(), home).Environment.ContainsKey("PYTHONPATH"),
            "Only the active runtime's enabled plugin overlay is loaded");
        core.Rollback();
        var restored = Launch.Plan(data, new(SkipNodes: false), home);
        check(restored.FileName == plan.FileName && !restored.Environment.ContainsKey("PYTHONPATH"),
            "Rollback restores the previous interpreter without leaking plugin packages");
        File.WriteAllText(Path.Combine(home, "envs", "original", "active.txt"), "../../outside");
        Reject(() => Launch.Plan(bundle, new(), home), "Invalid runtime binding blocks accidental fallback");
        manager.Select(null);
        check(Launch.Plan(bundle, new(), home).FileName == bundle.Python && manager.Installed().Count == 1,
            "Restore original Python while keeping installed runtimes");
    }
}
