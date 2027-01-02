using KNComfy;
using System.IO;
using System.Diagnostics;

internal static class PluginTests
{
    internal static void Run(Bundle bundle, string home, Action<bool, string> check)
    {
        var manager = new PluginManager(bundle, home);
        var example = bundle.Nodes.Single();
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or ArgumentException or OperationCanceledException)
            { check(true, label); return; }
            throw new Exception("Expected rejection: " + label);
        }
        var none = CancellationToken.None;
        check(PluginManager.NameFromUrl("https://github.com/owner/Example.git") == "Example", "HTTPS directory naming");
        Reject(() => PluginManager.NameFromUrl("https://evil.test/foo/bar"), "Reject unexpected host");
        Reject(() => PluginManager.NameFromUrl("https://github.com/owner/.."), "Block traversal");
        Reject(() => PluginManager.NameFromUrl("https://github.com/owner/-bad;dir"), "No shell fragments");
        using (manager.Acquire()) Reject(() => manager.Remove(example), "Cross-window lock");
        Reject(() => manager.Remove(example with { DirectoryPath = bundle.Core }), "No operations outside custom_nodes");
        manager.Toggle(example);
        var off = Bundle.Scan(bundle.Root).Nodes.Single();
        check(off.Disabled && off.Name == example.Name && File.Exists(Path.Combine(off.DirectoryPath, "prestartup_script.py")), "Disable preserves files");
        manager.Remove(off);
        check(Bundle.Scan(bundle.Root).Nodes.Count == 0 && manager.Backups().Count == 1, "Recoverable removal");
        manager.Restore(manager.Backups().Single());
        manager.Toggle(off);
        check(Directory.Exists(example.DirectoryPath), "Restore disabled node and enable");
        var simulated = bundle with { Python = Path.Combine(bundle.Root, "python", "python.exe"), PythonVersion = "3.12.10" };
        foreach (var pkg in new[] { "transformers-5.27.1", "peft-0.17.0", "diffusers-0.34.0", "huggingface_hub-2.9.0" })
            Directory.CreateDirectory(Path.Combine(bundle.Root, "python", "Lib", "site-packages", pkg + ".dist-info"));
        foreach (var pkg in new[] { "peft", "diffusers", "triton" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(bundle.Root, ".kncomfy", "compat-v1", pkg));
            File.WriteAllText(Path.Combine(dir.FullName, "__init__.py"), "");
        }
        var enabled = new Options();
        check(Launch.Plan(simulated, enabled, home).Environment["PYTHONPATH"]!.Contains("compat-v1"), "Targeted compatibility packages");
        check(!Launch.Plan(simulated, new() { SafeMode = true }, home).Environment.ContainsKey("PYTHONPATH"), "No compatibility overlay with all nodes disabled");
        check(!Launch.Plan(simulated with { Torch = "2.9.0" }, enabled, home).Environment.ContainsKey("PYTHONPATH"), "Do not override other Torch versions");
        var git = PluginManager.Git;
        if (git == null) { Console.WriteLine("SKIP Git for Windows unavailable"); return; }

        var repo = Directory.CreateDirectory(Path.Combine(home, "Git source", "ExamplePlugin")).FullName;
        void Git(params string[] arguments)
        {
            var info = new ProcessStartInfo(git)
            {
                UseShellExecute = false, WorkingDirectory = repo, CreateNoWindow = true
            };
            info.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
            info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            foreach (var arg in new[] { "-c", "user.name=Test", "-c", "user.email=test@example.org", "-c", "core.autocrlf=true" }.Concat(arguments)) info.ArgumentList.Add(arg);
            using var p = Process.Start(info)!;
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception("Fixture Git failed");
        }
        Git("init", "-b", "main", "--quiet");
        void Commit(string contents)
        {
            File.WriteAllText(Path.Combine(repo, "__init__.py"), contents);
            Git("add", ".");
            Git("commit", "-q", "-m", contents);
        }
        File.WriteAllText(Path.Combine(repo, "install.py"), "raise Exception('must not run')");
        File.WriteAllText(Path.Combine(repo, "requirements.txt"), "numpy >= 1.2\n# comment\npillow");
        Commit("# v1");
        NodeInfo Scan() => Bundle.Scan(bundle.Root).Nodes.Single(n => n.Name == "ExamplePlugin");
        string Version() => File.ReadAllText(Path.Combine(Scan().DirectoryPath, "__init__.py"));
        Reject(() => manager.InstallLocalAsync(repo, new(true)).GetAwaiter().GetResult(), "Cancel before clone");
        manager.InstallLocalAsync(repo, none).GetAwaiter().GetResult();
        check(Version() == "# v1" && Layers.Requirements(Scan()).Length == 2, "Install local Git repository and parse dependencies");
        Reject(() => manager.InstallLocalAsync(repo, none).GetAwaiter().GetResult(), "No duplicate installs");
        manager.Toggle(Scan());
        File.WriteAllText(Path.Combine(Scan().DirectoryPath, "settings.json"), "mine");
        Commit("# v2");
        manager.UpdateAsync(Scan(), none).GetAwaiter().GetResult();
        check(Scan().Disabled && Version() == "# v2" && File.ReadAllText(Path.Combine(Scan().DirectoryPath, "settings.json")) == "mine",
            "Fast-forward update preserves local data and disabled status");
        check(manager.UpdateAsync(Scan(), none).GetAwaiter().GetResult().Contains("最新"), "Already up to date");
        Commit("# v3");
        File.WriteAllText(Path.Combine(Scan().DirectoryPath, "__init__.py"), "# edited");
        Reject(() => manager.UpdateAsync(Scan(), none).GetAwaiter().GetResult(), "Reject locally edited tracked files");
        check(Version() == "# edited", "Failed update leaves original intact");
        manager.Restore(manager.Backups().First(x => x.Action == "更新前"));
        check(Version() == "# v1" && manager.Backups().Count == 1, "Rollback retains displaced version");
        File.WriteAllText(Path.Combine(Scan().DirectoryPath, "requirements.txt"), "-r ../untrusted.txt");
        Reject(() => Layers.Requirements(Scan()), "No external requirements includes");
    }
}
