using System.IO;
using KNComfy;

internal static class ImportTests
{
    internal static void Run(string home, Action<bool, string> check)
    {
        var area = Path.Combine(home, "迁移 测试");
        string source = Path.Combine(area, "旧版"), target = Path.Combine(area, "独立");
        string profile = Path.Combine(area, "profile");
        static string Write(string root, string relative, string text = "test")
        {
            var path = Path.GetFullPath(relative, root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception e) when (e is IOException or OperationCanceledException) { return; }
            throw new InvalidOperationException("Expected migration to stop");
        }

        foreach (var root in new[] { source, target })
        {
            Write(root, "ComfyUI/main.py");
            Write(root, "python/python.exe");
        }
        Write(source, "绘世启动器.exe");
        Write(source, ".launcher/StableDiffusionWebUILauncher.exe");
        Write(source, ".launcher/preference.json", "private");
        Write(source, ".app_path", "ComfyUI");
        Write(source, ".cache/sdwebuilauncher/files/cache");
        Write(source, ".cache/pip/temp");
        Write(source, "git/bin/git.exe");
        Write(source, "ComfyUI/models/LLM/modeling.py");
        Write(source, "ComfyUI/models/.cache/private.safetensors");
        Write(source, "ComfyUI/models/LLM/vocab.json");
        Write(source, "ComfyUI/models/LLM/legacy.bin");
        Write(source, "ComfyUI/models/vae/相同.safetensors", "same");
        Write(source, "ComfyUI/models/vae/冲突.safetensors", "AAAA");
        var weight = Write(source, "ComfyUI/models/unet/嵌套/model.safetensors", "weight");
        const string workflow = """{"nodes":[{"type":"test"}],"links":[]}""";
        Write(source, "ComfyUI/user/default/workflows/分类/测试.json", workflow);
        Write(source, "ComfyUI/user/default/workflows/api.json", """{"3":{"class_type":"SaveImage"}}""");
        Write(source, "ComfyUI/user/default/workflows/broken.json", "{");
        Write(source, "ComfyUI/user/default/workflows/secret.json", """{"token":"example"}""");
        Write(source, "ComfyUI/user/default/comfy.settings.json", "private");
        Write(target, "ComfyUI/models/vae/相同.safetensors", "same");
        var conflict = Write(target, "ComfyUI/models/vae/冲突.safetensors", "BBBB");
        var b = Bundle.Scan(target);
        var share = new ModelSharing(b, profile);
        var library = Path.Combine(source, "ComfyUI", "models");
        share.Add(library);
        var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(x => x, File.ReadAllText);
        var plan = new BundleMigration(b, profile, true, Path.Combine(source, "ComfyUI"));
        plan.Scan(default);
        check(plan.Shared && plan.Components.Count == 4 &&
              !plan.Components.Any(n => n.Contains("python") || n.Contains("git") || n.Contains("pip")),
            "Identify launcher-specific components and active shared library only");
        check(plan.Items.Count == 7 && plan.Items.Count(i => i.Selected) == 2 &&
              plan.Items.All(i => i.Selected == (i.Kind == ImportKind.Workflow)),
            "Only valid workflows preselected, excluding scripts, settings and caches");
        check(plan.Items.Single(i => i.Kind == ImportKind.LegacyWeight).Relative.EndsWith("legacy.bin"),
            "Flag legacy model formats for explicit trust");
        Reject(() => new BundleMigration(b, profile, true, target));
        Reject(() => new BundleMigration(b, profile, true, source, b.Core));
        check(true, "Reject overlapping migration roots");
        var first = plan.Items.Single(i => i.From == weight);
        Reject(() => plan.Copy([first with { To = conflict }], _ => { }, default));
        using (var guard = new PluginManager(b, profile).Acquire())
            Reject(() => plan.Copy([first], _ => { }, default));
        check(!File.Exists(first.To), "Reject altered selections and running instances");
        using var cancel = new CancellationTokenSource();
        Reject(() => plan.Copy([first], _ => cancel.Cancel(), cancel.Token));
        check(!File.Exists(first.To) && !Directory.EnumerateFiles(target, "*.part", SearchOption.AllDirectories).Any(),
            "Cancellation leaves no partially published model");
        var result = plan.Copy(plan.Items, _ => { }, default);
        check(result is { Copied: 5, Identical: 1, Conflicts.Count: 1 } && File.ReadAllText(conflict) == "BBBB",
            "Different contents of equal length are never overwritten");
        check(File.ReadAllText(Path.Combine(profile, "user/default/workflows/分类/测试.json")) == workflow &&
            File.ReadAllText(first.To) == "weight" && !Directory.Exists(Path.Combine(target, ".launcher")),
            "Preserve relative paths and launch-specific workflow destination");
        plan.Scan(default);
        check(plan.Copy(plan.Items, _ => { }, default) is { Copied: 0, Identical: 6, Conflicts.Count: 1 },
            "Repeated import compares SHA-256 and does not duplicate");
        check(share.Roots().Single() == library && before.Count == Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length
            && before.All(pair => File.ReadAllText(pair.Key) == pair.Value), "Original bundle and sharing configuration unchanged");
        var custom = Path.Combine(area, "workflows");
        Write(custom, "new.json", workflow);
        var other = new BundleMigration(b, profile, false, source, custom);
        other.Scan(default);
        other.Copy(other.Items.Where(i => i.Selected).ToArray(), _ => { }, default);
        check(File.ReadAllText(Path.Combine(b.Core, "user/default/workflows/new.json")) == workflow,
            "Custom workflow source reaches native user folder");
        File.AppendAllText(weight, "modified");
        Reject(() => other.Copy([other.Items.Single(i => i.From == weight)], _ => { }, default));
        check(File.ReadAllText(first.To) == "weight", "Reject changed source after preview");
    }
}
