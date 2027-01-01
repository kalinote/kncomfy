using KNComfy;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

internal static class RecoveryTests
{
    public static void Run(Bundle bundle, string home, Action<bool, string> check)
    {
        var profile = Path.Combine(home, "recovery");
        var manager = new RuntimeManager(bundle, profile);
        void Reject(Action action, string name)
        {
            try { action(); }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            { check(true, name); return; }
            throw new Exception(name);
        }
        void Put(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        var id = Guid.NewGuid().ToString("N");
        var env = Path.Combine(profile, "envs", "original", id);
        Put(Path.Combine(env, "tools", "python.exe"), "fake");
        Put(Path.Combine(env, "tools", "Lib", "example.py"), "v1");
        Put(Path.Combine(env, "libraries", "my-layer", "x.py"), "layer");
        Put(Path.Combine(env, "ready.json"), JsonSerializer.Serialize(new RuntimeSpec("3.12.10", "2.11.0", "cpu")));
        manager.Select(id);
        using (new PluginManager(bundle, profile).Acquire())
            Reject(() => manager.CreateSnapshotAsync(_ => { }, default).GetAwaiter().GetResult(), "Snapshot respects instance lock");
        Reject(() => manager.CreateSnapshotAsync(_ => { }, new(true)).GetAwaiter().GetResult(), "Cancelled snapshot is not published");
        var snapshot = manager.CreateSnapshotAsync(_ => { }, default).GetAwaiter().GetResult();
        check(manager.Snapshots().Single().Id == snapshot.Id, "Snapshot index only contains complete archives");
        var archive = Path.Combine(profile, "snapshots", "original", snapshot.Id, "runtime.zip");
        Put(Path.Combine(env, "tools", "Lib", "example.py"), "v2");
        using (var zip = ZipFile.OpenRead(archive))
        {
            using var text = new StreamReader(zip.GetEntry("tools/Lib/example.py")!.Open());
            check(text.ReadToEnd() == "v1" && zip.GetEntry("libraries/my-layer/x.py") != null &&
                zip.Entries.Count == 3, "Snapshot preserves interpreter and libraries independently of subsequent edits");
        }
        Reject(() => manager.RestoreAsync("../outside", _ => { }, default).GetAwaiter().GetResult(), "Reject invalid snapshot ID");
        using (var file = File.OpenWrite(archive)) file.WriteByte(0);
        Reject(() => manager.RestoreAsync(snapshot.Id, _ => { }, default).GetAwaiter().GetResult(),
            "Detect modified snapshot before extracting or executing it");
        check(manager.Active()!.Id == id && manager.Installed().Count == 1, "Failed restore preserves active runtime");
        var coreLayer = Directory.CreateDirectory(Path.Combine(env, "libraries", "repair-1-core")).FullName;
        var nodeLayer = Directory.CreateDirectory(Path.Combine(env, "libraries", "repair-2-nodes")).FullName;
        var safe = Launch.Plan(bundle, new(SkipNodes: true), profile);
        var enabled = Launch.Plan(bundle, new(SkipNodes: false), profile);
        check(safe.Environment["PYTHONPATH"] == coreLayer &&
            enabled.Environment["PYTHONPATH"] == nodeLayer + ";" + coreLayer,
            "Core repairs remain available when plugin layers are disabled");
        manager.Select(null);
        var report = new DependencyReport(10, 1, [
            new("A","demo>=1.0","缺少依赖","demo"), new("B","demo>=1.0","缺少依赖","demo"),
            new("C","torch==0.1","已安装","torch"), new("D","opencv-python","缺少依赖","opencv-python"),
            new("E","-r file","异常"), new("F","mal @ https://invalid.example/","缺少依赖","mal")]);
        check(RuntimeManager.OrdinaryPackages(report).SequenceEqual(["demo>=1.0"]),
            "Repair deduplicates ordinary packages and protects critical components, OpenCV and external sources");

        var root = Path.Combine(home, "migration");
        var source = Path.Combine(root, "source", "custom_nodes");
        var target = Path.Combine(root, "target");
        var nodes = Path.Combine(target, "ComfyUI", "custom_nodes");
        Put(Path.Combine(target, "ComfyUI", "main.py"), "# main");
        Put(Path.Combine(target, "python", "python.exe"), "");
        Put(Path.Combine(nodes, "old.disabled", "__init__.py"), "original");
        Put(Path.Combine(nodes, "renamed", ".git", "config"), "[remote \"origin\"]\nurl = https://github.com/example/repo.git");
        Put(Path.Combine(source, "old", "__init__.py"), "other");
        Put(Path.Combine(source, "duplicate", "__init__.py"), "");
        Put(Path.Combine(source, "duplicate", ".git", "config"), "[remote \"origin\"]\nurl = https://github.com/example/repo");
        Put(Path.Combine(source, "ready", "__init__.py"), "new");
        Put(Path.Combine(source, "ready", "install.py"), "raise RuntimeError('do not execute')");
        Put(Path.Combine(source, "off.disabled", "__init__.py"), "off");
        Put(Path.Combine(source, "off.disabled", "data", "config.json"), "saved");
        Put(Path.Combine(source, "no-entry", "helper.py"), "");
        var importer = new PluginManager(Bundle.Scan(target), profile);
        var list = importer.PreviewMigration(source);
        check(list.Count == 5 && list.Count(i => i.Available) == 2, "Batch preview excludes duplicates, disabled collisions and non-plugins");
        Reject(() => importer.PreviewMigration(nodes), "Reject migration into the same folder");
        Reject(() => importer.MigrateAsync(source, ["../wrong"], _ => { }, default).GetAwaiter().GetResult(),
            "Reject unlisted selection before touching the target");
        string[] selected = ["ready", "off.disabled"];
        using var token = new CancellationTokenSource();
        Reject(() => importer.MigrateAsync(source, selected, _ => token.Cancel(), token.Token).GetAwaiter().GetResult(),
            "Cancel staged migration");
        check(!Directory.Exists(Path.Combine(nodes, "ready")) && !Directory.Exists(Path.Combine(nodes, "off.disabled")),
            "No partial migration after cancellation");
        var count = importer.MigrateAsync(source, selected, _ => { }, default).GetAwaiter().GetResult();
        check(count == 2 && File.ReadAllText(Path.Combine(nodes, "off.disabled", "data", "config.json")) == "saved" &&
            File.ReadAllText(Path.Combine(source, "ready", "__init__.py")) == "new" &&
            File.ReadAllText(Path.Combine(nodes, "old.disabled", "__init__.py")) == "original" &&
            !importer.PreviewMigration(source).Any(i => i.Available), "Batch copy retains disabled state, source and existing plugins");
    }
}
