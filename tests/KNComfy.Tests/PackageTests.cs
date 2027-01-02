using KNComfy;
using System.IO;

internal static class PackageTests
{
    public static void Run(Action<bool, string> check)
    {
        check(PackagePolicy.Normalize("My__Example.Name") == "my-example-name", "Canonicalize package names");
        foreach (var invalid in new[] { "", "-r", "a@https://example.invalid", "../file", "a b", "x==1\n-r file" })
        {
            try { PackagePolicy.Normalize(invalid); throw new Exception("accepted invalid package"); }
            catch (IOException) { check(true, "Reject invalid requirement input"); }
        }
        check(PackagePolicy.Protected("TrItOn_Windows") && PackagePolicy.Protected("torch") &&
              PackagePolicy.Protected("nvidia.cublas") && !PackagePolicy.Protected("torchmetrics"),
              "Lock critical components with canonical aliases");
        var report = new DependencyReport(3, 2, [
            new("custom","dep>=2","缺少依赖","dep"), new("custom","numpy","缺少依赖","numpy"),
            new("custom","opencv-python","缺少依赖","opencv-python")])
        {
            Inventory = [new("a","1","site",false,false), new("b","1","site",false,false),
                new("opencv-contrib-python","4","site",false,false)],
            Links = [new("a","b","b",false),new("b","a","a",false),new("ComfyUI","a","a",true),
                new("custom","dep","dep>=2",true),new("custom","numpy","numpy",true),
                new("custom","opencv-python","opencv-python",true)]
        };
        var state = new PackageInventory("python", report, []);
        check(state.IndirectProjects("b").SequenceEqual(["ComfyUI"]) && !state.IndirectProjects("a").Any(),
            "Dependency traversal handles cycles without repeating direct consumers");
        check(state.UsedBy("opencv-contrib-python").Single().Owner == "custom" &&
              state.PluginRequirements().SequenceEqual(["dep>=2"]), "Respect cv2 provider and protected dependencies");
        state.Pins["dep"] = "1";
        check(state.PluginRequirements().Length == 0, "Never propose replacing a manually pinned plugin dependency");
    }

    public static void Inspect(string home, string python, Action<bool, string> check)
    {
        // Make a tiny isolated installation with its own metadata, using only the test interpreter.
        var root = Path.Combine(home, "packages");
        var core = Directory.CreateDirectory(Path.Combine(root, "ComfyUI")).FullName;
        string Write(string path, string data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, data);
            return path;
        }
        Write(Path.Combine(core, "main.py"), "");
        Write(Path.Combine(core, "requirements.txt"), "fixture-package>=1\n");
        var plugin = Path.Combine(core, "custom_nodes", "ComfyUI_Custom_Nodes_AlekPet");
        Write(Path.Combine(plugin, "__init__.py"), "raise Exception()");
        Write(Path.Combine(plugin, "GoogleTranslateNode", "requirements.txt"), "googletrans-py");
        Write(Path.Combine(root, "python", "python.exe"), "");
        var profile = Path.Combine(home, "pack-test");
        var bundle = Bundle.Scan(root);
        var manager = new RuntimeManager(bundle, profile);
        using (new PluginManager(bundle, profile).Acquire())
        {
            try { manager.PackagesAsync(default).GetAwaiter().GetResult(); throw new Exception("ignored lock"); }
            catch (IOException) { check(true, "Package inspection respects the session lock"); }
        }
        // A fake portable Python must not be executed. Exercise the scanner against a trusted system interpreter.
        var nodePath = Path.Combine(core, "custom_nodes", "fixture");
        Write(Path.Combine(nodePath, "__init__.py"), "");
        Write(Path.Combine(nodePath, "requirements.txt"), "fixture-dep\n");
        var data = Bundle.Scan(root) with { Python = Path.GetFullPath(python) };
        var layer = Layers.DependencyDir(data, data.Nodes.Single(n => n.Name == "fixture"));
        Write(Path.Combine(layer, "fixture_package-1.dist-info", "METADATA"),
            "Metadata-Version: 2.1\nName: fixture-package\nVersion: 1\nRequires-Dist: fixture-dep>=2\n");
        var report = DependencyCheck.InspectAsync(data, profile, default).GetAwaiter().GetResult();
        var state = new PackageInventory(python, report, []);
        check(report.Inventory.Any(i => i.Name == "fixture-package" && i.Layer && i.Version == "1"),
            "Inventory distinguishes independent dependency layers");
        check(state.Needs("fixture-package").Single().Requirement == "fixture-dep>=2" &&
            state.UsedBy("fixture-dep").Count() == 2 && state.IndirectProjects("fixture-dep").Contains("ComfyUI"),
            "Report direct, reverse and indirect project constraints");
        check(state.UsedBy("googletrans-py").Any(d => d.Owner.EndsWith("GoogleTranslateNode")),
            "Recognize known nested plugin requirements without loading any node code");
    }
}
