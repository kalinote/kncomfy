using System.IO;
using System.Text.Json;
using KNComfy;

internal static class StorageTests
{
    public static void Run(Bundle bundle, string home, Action<bool, string> check)
    {
        var profile = Path.Combine(home, "storage");
        var storage = new StorageManager(bundle, profile);
        static string Id() => Guid.NewGuid().ToString("N");
        static string Put(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }
        static void Fail(Action run, string message, Action<bool, string> verify)
        {
            try { run(); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            { verify(true, message); return; }
            throw new Exception(message);
        }
        string Add(string key, bool bound = false)
        {
            var group = Path.Combine(profile, "envs", key);
            var id = Id();
            var path = Path.Combine(group, id);
            Put(Path.Combine(path, "tools", "python.exe"), "test");
            Put(Path.Combine(path, "ready.json"), JsonSerializer.Serialize(new RuntimeSpec("3.12.10", "2.11.0", "cpu")));
            if (bound) Put(Path.Combine(group, "active.txt"), id);
            return path;
        }
        List<StorageEntry> Scan() => storage.ScanAsync(_ => { }, default).GetAwaiter().GetResult();
        long Delete(params StorageEntry[] entries) => storage.DeleteAsync(entries, _ => { }, default).GetAwaiter().GetResult();

        var bound = Add("original", true);
        var old = Add("original");
        File.SetLastWriteTime(Path.Combine(old, "ready.json"), DateTime.Now.AddDays(-10));
        var recent = Add("original");
        var missing = new string('a', 40);
        var orphan = Add(missing);
        var other = Add(missing, true);
        var installed = new string('b', 40);
        var retained = Add(installed);
        Put(Path.Combine(profile, "cores", installed, ".git", "kncomfy-release"), "v0.49.0");
        var history = new string('c', 40);
        var fallback = Add(history);
        Put(Path.Combine(profile, "core-selection.json"),
            JsonSerializer.Serialize(new CoreSelection(null, [new CoreRelease("v0.48.0", history)])));
        var broken = Add(new string('d', 40));
        Put(Path.Combine(Path.GetDirectoryName(broken)!, "active.txt"), "invalid");
        var bad = Add("original");
        File.Delete(Path.Combine(bad, "ready.json"));
        var backup = Path.Combine(profile, "snapshots", "original", Id());
        Put(Path.Combine(backup, "runtime.zip"), "snapshot");
        var downloads = Path.Combine(profile, "downloads");
        var wheel = Put(Path.Combine(downloads, "torch-2.11.0+cu130-cp312-cp312-win_amd64.whl"), new string('x', 16384));
        var package = Put(Path.Combine(downloads, "python.3.12.10.nupkg"), "python");
        var recentPart = Put(Path.Combine(downloads, Id() + ".part"), "new");
        var part = Put(Path.Combine(downloads, Id() + ".part"), "old");
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddDays(-2));
        var unknown = Put(Path.Combine(downloads, "private.whl"), "unrelated");

        var items = Scan();
        StorageEntry Find(string path) => items.Single(i => i.Path == path);
        check(!items.Single(i => i.Kind == StorageKind.Base).CanDelete &&
            !Find(bound).CanDelete && !Find(other).CanDelete && !Find(backup).CanDelete, "Protect base, all core bindings and snapshots");
        check(Find(orphan).Kind == StorageKind.Orphan && Find(orphan).CanDelete &&
            Find(retained).Kind == StorageKind.History && Find(fallback).Kind == StorageKind.History,
            "Distinguish missing cores from installed cores and rollback targets");
        check(!Find(bad).CanDelete && !Find(broken).CanDelete, "Never delete incomplete or ambiguously bound directories");
        check(StorageManager.OlderHistory(items).Single().Path == old, "Keep the latest unbound runtime of each core");
        check(Find(wheel).Logical == 16384 && Find(wheel).Files == 1 && Find(package).CanDelete &&
            Find(part).CanDelete && !Find(recentPart).CanDelete && items.All(i => i.Path != unknown),
            "Recognize only supported downloads and expired partial files");
        Fail(() => Delete(Find(bound) with { Kind = StorageKind.History, Protection = "" }), "Reject forged active target", check);
        Fail(() => storage.CompactAsync([Find(bound)], _ => { }, default).GetAwaiter().GetResult(),
            "Never compact an active environment", check);
        Fail(() => storage.CompactAsync([Find(wheel)], _ => { }, default).GetAwaiter().GetResult(),
            "Never compact downloaded archives", check);
        Fail(() => Delete(Find(wheel) with { Path = unknown }), "Reject forged cache path", check);
        Fail(() => Delete(Find(package), Find(backup)), "Reject protected mixed batch before first deletion", check);
        using (new PluginManager(bundle, profile).Acquire())
            Fail(() => Delete(Find(old)), "Storage cleanup respects running session", check);
        Fail(() => storage.DeleteAsync([Find(old)], _ => { }, new(true)).GetAwaiter().GetResult(), "Cancel before cleanup", check);
        var runtime = new RuntimeManager(bundle, profile);
        runtime.Select(Path.GetFileName(old));
        Fail(() => Delete(Find(wheel), Find(old)), "Recheck active bindings before cleanup", check);
        runtime.Select(Path.GetFileName(bound));
        File.AppendAllText(wheel, "changed");
        Fail(() => Delete(Find(old), Find(wheel)), "Reject stale metadata for entire cleanup selection", check);
        check(File.Exists(package) && Directory.Exists(old) && File.Exists(wheel), "Rejected selections preserve earlier candidates");
        var text = new string('A', 256 * 1024);
        var payload = Put(Path.Combine(old, "tools", "test.txt"), text);
        Fail(() => Delete(Find(old)), "Reject modified directory before removal", check);
        items = Scan();
        var previous = Find(old);
        try
        {
            var delta = storage.CompactAsync([previous], _ => { }, default).GetAwaiter().GetResult();
            var current = Scan().Single(i => i.Path == old);
            check(delta == previous.Allocated - current.Allocated && current.Compressed > 0,
                "Report the measured difference after transparent compression");
        }
        catch (IOException ex) when (ex.InnerException is System.ComponentModel.Win32Exception)
        {
            Console.WriteLine("SKIP  NTFS compression unavailable on this volume");
        }
        check(File.ReadAllText(payload) == text && runtime.Active()!.Root == bound,
            "Compaction retains the entire file and active selection");
        items = Scan();
        var selected = new[] { Find(old), Find(orphan), Find(part), Find(wheel), Find(package) };
        var preview = selected.Select(x => x with { Allocated = x.Allocated + 4096 }).ToArray();
        check(Delete(preview) == selected.Sum(i => i.Allocated) &&
            selected.All(i => !Path.Exists(i.Path)), "Delete only explicitly selected history, orphan and cache entries");
        check(runtime.Active()!.Root == bound && Directory.Exists(recent) && Directory.Exists(other) &&
            File.Exists(recentPart) && File.Exists(unknown) && Directory.Exists(backup), "Keep live and unrelated files intact");
    }
}
