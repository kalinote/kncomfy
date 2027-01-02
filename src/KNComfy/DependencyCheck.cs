using System.IO;
using System.Text.Json;

namespace KNComfy;

public sealed record DependencyIssue(string Source, string Requirement, string Problem, string? Package = null)
{
    public bool OpenCv => Package is "opencv-python" or "opencv-python-headless" or "opencv-contrib-python" or "opencv-contrib-python-headless";
    public string DisplayProblem => OpenCv && Problem == "缺少依赖" ? "未安装指定发行包" : Problem;
}

public sealed record PackageInfo(string Name, string Version, string Location, bool Layer, bool Duplicate);
public sealed record DependencyLink(string Owner, string Name, string Requirement, bool Project);

public sealed record DependencyReport(int Packages, int Plugins, List<DependencyIssue> Issues, string? CvProvider = null)
{
    public List<PackageInfo> Inventory { get; init; } = [];
    public List<DependencyLink> Links { get; init; } = [];
    public string Summary => $"检查了 {Packages} 个包和 {Plugins} 份插件清单，{Issues.Count} 项需关注。" +
        (Issues.Any(i => i.OpenCv) && !string.IsNullOrEmpty(CvProvider)
            ? $"其中 {Issues.Count(i => i.OpenCv)} 项为 OpenCV 声明。当前提供方为 {CvProvider}。请勿叠装多个 cv2 发行包。" : "");
}

public static class DependencyCheck
{
    // Keep third-party .pth files and plugin modules out of this metadata-only check.
    const string Script = """
        import sys, json, pathlib, importlib.metadata as md
        data = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))
        base = pathlib.Path(sys.executable).parent
        if base.name.lower() == "scripts":
            base = base.parent
        site = base / "Lib" / "site-packages"
        sys.path.append(str(site))
        try:
            from pip._vendor.packaging.requirements import Requirement
            from pip._vendor.packaging.utils import canonicalize_name
        except ImportError:
            from packaging.requirements import Requirement
            from packaging.utils import canonicalize_name
        packages, issues, links, duplicates = {}, [], [], set()
        def issue(owner, req, problem, package=None):
            issues.append(dict(Source=owner, Requirement=req[:240], Problem=problem, Package=package))
        for dist in md.distributions(path=[*data["paths"], str(site)]):
            if not dist.name: continue
            key = canonicalize_name(dist.name)
            if key in packages:
                duplicates.add(key)
                if packages[key].version != dist.version:
                    issue("重复安装", dist.name, packages[key].version + " 优先于 " + dist.version)
                continue
            packages[key] = dist
        def check(owner, line, project=False):
            try:
                req = Requirement(line)
                if req.marker and not req.marker.evaluate({"extra": ""}): return
                key = canonicalize_name(req.name)
                links.append(dict(Owner=owner if project else canonicalize_name(owner), Name=key,
                    Requirement=req.name if req.url else str(req).split(";")[0].strip(), Project=project))
                if req.url:
                    issue(owner, req.name, "外部来源，需人工核对")
                    return
                found = packages.get(key)
                if not found: issue(owner, str(req), "缺少依赖", key)
                elif not req.specifier.contains(found.version, prereleases=True):
                    issue(owner, str(req), "已安装 " + found.version, key)
            except Exception:
                issue(owner, line.split("://")[0], "无法解析，需人工核对")
        for dist in packages.values():
            for req in dist.requires or []: check(dist.name, req)
        for owner, path in data["files"]:
            try:
                file = pathlib.Path(path)
                if file.stat().st_size > 1048576: raise ValueError()
                for line in file.read_text(encoding="utf-8-sig").splitlines():
                    line = line.partition("#")[0].strip()
                    if line: check(owner, line, True)
            except (OSError, ValueError):
                issue(owner, "requirements.txt", "清单缺失、过大或无法读取")
        providers = [k+" "+v.version for k,v in packages.items()
                     if k in ("opencv-python","opencv-contrib-python","opencv-python-headless","opencv-contrib-python-headless")]
        for owner, req in data["extra"]:
            check(owner, req, True)
        inventory = [dict(Name=k, Version=v.version, Location=str(v.locate_file("")),
                     Layer=pathlib.Path(v.locate_file("")) != site, Duplicate=k in duplicates)
                     for k,v in sorted(packages.items())]
        print(json.dumps(dict(Packages=len(packages), Plugins=len(data["files"])-1, Issues=issues,
                              CvProvider=", ".join(providers), Inventory=inventory, Links=links)))
        """;

    public static Task<DependencyReport> InspectAsync(Bundle bundle, string profile, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            return await InspectLocked(bundle, profile, new RuntimeManager(bundle, profile).Active(), token);
        }, token);

    internal static async Task<DependencyReport> InspectLocked(Bundle bundle, string profile, ManagedRuntime? runtime,
        CancellationToken token)
    {
        var target = new CoreManager(bundle, profile).Resolve();
        var plan = Launch.PlanFor(bundle, new(SkipNodes: false), profile, target, runtime);
        var paths = plan.Environment.TryGetValue("PYTHONPATH", out var value) ? value!.Split(';') : Array.Empty<string>();
        List<string[]> files = [["ComfyUI", Path.Combine(target.Directory, "requirements.txt")]];
        foreach (var node in bundle.Nodes.Where(n => !n.Disabled && n.HasRequirements))
            files.Add([node.Name, Path.Combine(node.DirectoryPath, "requirements.txt")]);
        var extra = PackagePolicy.PluginExtras(bundle);
        var cwd = Directory.CreateDirectory(Path.Combine(profile, "check-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var input = Path.Combine(cwd, "input.json");
            await File.WriteAllTextAsync(input, JsonSerializer.Serialize(new { paths, files, extra }), token);
            var output = await RuntimeInstaller.Run(plan.FileName, cwd, token, "-S", "-c", Script, input);
            return JsonSerializer.Deserialize<DependencyReport>(output) ?? throw new IOException("无法解析检查结果。");
        }
        finally { Directory.Delete(cwd, true); }
    }
}
