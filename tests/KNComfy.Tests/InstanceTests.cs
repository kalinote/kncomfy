using KNComfy;
using System.IO;

internal static class InstanceTests
{
    public static void Run(string home, Action<bool, string> check)
    {
        var path = Path.Combine(home, "instances");
        var store = new ProfileStore(path);
        var catalog = new InstanceCatalog(path);
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { check(true, label); return; }
            throw new Exception(label);
        }
        Bundle Fixture(string name)
        {
            var root = Path.Combine(path, name);
            var core = Directory.CreateDirectory(Path.Combine(root, "ComfyUI")).FullName;
            var python = Directory.CreateDirectory(Path.Combine(root, "python")).FullName;
            File.WriteAllText(Path.Combine(core, "main.py"), "# test");
            File.WriteAllText(Path.Combine(python, "python.exe"), "");
            return Bundle.Scan(root);
        }

        var first = Fixture("实例 A");
        var second = Fixture("实例 B");
        var empty = Directory.CreateDirectory(Path.Combine(path, "empty")).FullName;
        check(InstanceInstaller.Validate(empty) == empty, "Fresh install accepts an empty directory");
        var blank = Path.Combine(path, "new");
        check(InstanceInstaller.Validate(blank) == blank && !Directory.Exists(blank), "New directory preflight is read-only");
        Reject(() => InstanceInstaller.Validate("relative"), "Reject relative install path");
        Reject(() => InstanceInstaller.Validate(Path.Combine(first.Root, "nested")), "Never install under a live bundle");
        var keep = Path.Combine(empty, ".keep");
        File.WriteAllText(keep, "existing");
        Reject(() => InstanceInstaller.Validate(empty), "Reject nonempty destination before clone");
        var installer = new InstanceInstaller(store);
        var release = new CoreRelease("v1.0.0", new string('a', 40));
        var spec = new RuntimeSpec("3.12.10", "2.11.0", "cpu");
        Reject(() => installer.InstallAsync(blank, release, spec, _ => { }, new(true)).GetAwaiter().GetResult(),
            "Cancellation before installation leaves no instance");
        Reject(() => installer.InstallAsync(blank, release, spec, _ => throw new IOException("simulated abort"), default)
            .GetAwaiter().GetResult(), "Abort before clone rolls back staging directory");
        check(!Directory.EnumerateFileSystemEntries(blank).Any() && File.ReadAllText(keep) == "existing",
            "Failed installation preserves existing files and releases the lock");

        catalog.Remember(first, "Daily");
        catalog.Remember(second, "Test");
        catalog.Remember(Bundle.Scan(first.Core), "Main", false);
        check(catalog.Read().Items.Count == 2 && catalog.Startup("") == second.Root &&
            catalog.Read().Items[0].Name == "Main", "Remember last instance and deduplicate root/core paths");
        store.Save(first, new(8191));
        store.Save(second, new(8192));
        check(store.Load(first).Port == 8191 && store.Load(second).Port == 8192, "Instance ports are independent");
        var profile = store.Folder(second);
        var share = new ModelSharing(second, profile);
        var models = Path.Combine(first.Core, "模型 库");
        var checkpoints = Directory.CreateDirectory(Path.Combine(models, "checkpoints")).FullName;
        var weight = Path.Combine(checkpoints, "demo.safetensors");
        File.WriteAllText(weight, "sentinel");
        Reject(() => share.Add(checkpoints), "Reject a model category instead of its root");
        Reject(() => share.Add(Path.Combine(second.Core, "models")), "Reject current model directory");
        share.Add(models);
        Reject(() => share.Add(models + Path.DirectorySeparatorChar), "Reject duplicate shared paths");
        var other = Path.Combine(first.Core, "more");
        Directory.CreateDirectory(Path.Combine(other, "vae"));
        share.Add(other);
        check(share.Roots().SequenceEqual([models, other]), "Persist multiple shared model libraries in order");
        using (new PluginManager(second, profile).Acquire())
            Reject(() => share.Remove(models), "Model changes respect running instance lock");
        var plan = Launch.Plan(second, new(), profile);
        var index = plan.ArgumentList.IndexOf("--extra-model-paths-config");
        var file = plan.ArgumentList[index+1];
        var config = File.ReadAllText(file);
        check(index >= 0 && config.Contains("checkpoints") && config.Contains("diffusion_models") &&
            !config.Contains("custom_nodes") && !config.Contains("output") && !config.Contains("is_default"),
            "Share only model categories, retaining local default paths");
        check(!Launch.Plan(first, new(), store.Folder(first)).ArgumentList.Contains("--extra-model-paths-config") &&
            !File.Exists(Path.Combine(first.Core, "extra_model_paths.yaml")), "No configuration leaks to source");
        File.WriteAllText(file, """{"bad":{"base_path":"evil","custom_nodes":"."}}""");
        Reject(() => Launch.Plan(second, new(), profile), "Unexpected shared path categories block launch");
        File.WriteAllText(file, config);
        share.Remove(other);
        share.Remove(models);
        check(!File.Exists(file) && File.ReadAllText(weight) == "sentinel" &&
            !Launch.Plan(second, new(), profile).ArgumentList.Contains("--extra-model-paths-config"),
            "Disconnect last library without deleting weights");
        check(Launch.Plan(second with {Torch="2.11.0+cpu"}, new(), profile).ArgumentList.Contains("--cpu"),
            "Standalone CPU installation gets CPU launch flag");
        catalog.Forget(second.Root);
        check(catalog.Read().Items.Count == 1 && catalog.Startup(first.Root) == first.Root && second.Ready &&
            store.Load(second).Port == 8192, "Forget only removes catalog reference");
        File.WriteAllText(Path.Combine(path, "instances.json"), "{");
        Reject(() => catalog.Remember(first), "Never overwrite corrupt catalog");
    }
}
