using System.IO;
using System.Text.RegularExpressions;

namespace KNComfy;

public sealed record RepairPlan(DependencyReport Before, string? ActiveId, bool Compatibility,
    bool Albumentations, bool OpenCv, string[] Packages)
{
    public bool Available => Compatibility || Albumentations || OpenCv || Packages.Length != 0;
    public string Description
    {
        get
        {
            List<string> lines = [];
            if (Compatibility) lines.Add("合并兼容层的 PEFT 0.22.0 和 Diffusers 0.44.0，保留 Triton。");
            if (Albumentations) lines.Add("移除副本中重叠的 AlbumentationsX，重装 Albumentations 2.0.8 和 Albucore 0.0.24。");
            if (OpenCv) lines.Add("将副本的无界面版替换为 opencv-contrib-python 4.11.0.86，验证图像处理和扩展功能。");
            if (Packages.Length != 0) lines.Add("解析普通依赖及子依赖  ·  " + string.Join("、", Packages));
            if (Before.Issues.Any(x => x.OpenCv)) lines.Add("OpenCV 多个发行包共用 cv2，只保留一种。不同包名的声明仍可能报缺失。");
            if (!Available) lines.Add("暂无可自动修复项。特殊来源、关键组件及存在风险的冲突请人工核对。");
            return string.Join("\n", lines);
        }
    }
}

public sealed record RepairResult(ManagedRuntime Runtime, RuntimeSnapshot Backup, DependencyReport Before,
    DependencyReport After, string Verification);

public sealed partial class RuntimeManager
{
    public static string[] OrdinaryPackages(DependencyReport report)
    {
        var protectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pip", "setuptools", "wheel", "numpy", "torch", "torchaudio", "torchvision", "xformers",
            "triton", "triton-windows", "albucore", "albumentations", "albumentationsx", "peft", "diffusers"
        };
        return report.Issues.Where(x => x.Package != null && !x.OpenCv && !protectedNames.Contains(x.Package)
                && !PackagePolicy.Protected(x.Package))
            .Select(x => x.Requirement.Split(';')[0].Trim())
            .Where(x => x.Length < 240 && Regex.IsMatch(x,
                @"\A[a-zA-Z0-9][a-zA-Z0-9_.-]*(?:\[[a-zA-Z0-9_.,-]+\])?(?:(?:==|!=|<=|>=|~=|<|>)[a-zA-Z0-9.*+_-]+,?)*\z",
                RegexOptions.NonBacktracking))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task<RepairPlan> PlanRepairsAsync(CancellationToken token) => Task.Run(async () =>
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        return await Analyze(token);
    }, token);

    async Task<RepairPlan> Analyze(CancellationToken token)
    {
        Current();
        var active = Active();
        var report = await DependencyCheck.InspectLocked(bundle, profile, active, token);
        var packages = OrdinaryPackages(report);
        var site = Path.Combine(Path.GetDirectoryName(active?.Interpreter ?? bundle.Python)!, "Lib", "site-packages");
        var compat = active == null ? Layers.Compat(bundle) : Path.Combine(active.Root, "compat");
        bool Has(string name) => Directory.Exists(Path.Combine(site, name + ".dist-info"));
        bool CanMerge(string old, string current) => Has(old) && Directory.Exists(Path.Combine(compat, current + ".dist-info"));
        bool merge = (active != null || Layers.Ready(bundle)) && CanMerge("peft-0.17.0","peft-0.22.0") &&
            CanMerge("diffusers-0.34.0","diffusers-0.44.0");
        bool match = (active?.Spec.Python ?? bundle.PythonVersion).StartsWith("3.12.") && Has("numpy-1.26.4");
        bool albu = match && Has("albumentations-2.0.8") && Has("albumentationsx-2.3.1") &&
            Has("albucore-0.1.6") && report.Issues.Any(i => i.Requirement == "albucore==0.0.24");
        bool cv = match && Has("opencv_contrib_python_headless-4.11.0.86") &&
            Directory.EnumerateDirectories(site, "opencv*.dist-info").Count() == 1 &&
            report.Issues.Any(i => i.Package == "opencv-contrib-python");
        return new(report, active?.Id, merge, albu, cv, packages);
    }

    public Task<RepairResult> RepairAsync(RepairPlan approved, Action<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            var plan = await Analyze(token);
            if (!plan.Available || plan.ActiveId != approved.ActiveId || plan.Description != approved.Description ||
                !plan.Before.Issues.SequenceEqual(approved.Before.Issues))
                throw new IOException("环境或修复方案已变化，请重新检查。");
            RejectLink(Path.Combine(profile, "downloads"));
            var pins = Pins(Active());
            if (plan.Compatibility && pins.Keys.Any(k => k is "peft" or "diffusers") ||
                plan.Albumentations && pins.Keys.Any(k => k is "albumentations" or "albumentationsx" or "albucore") ||
                plan.OpenCv && pins.Keys.Any(PackagePolicy.OpenCv))
                throw new IOException("修复方案涉及锁定的包，请先核对版本锁。");
            var backup = await SaveSnapshot(progress, token);
            DependencyReport? after = null;
            string verification = "";
            var result = await ExtractAsync(backup, progress, token, async candidate =>
            {
                var job = Directory.CreateDirectory(Path.Combine(candidate.Root, "job")).FullName;
                var site = Path.Combine(candidate.Root, "tools", "Lib", "site-packages");
                var compat = Path.Combine(candidate.Root, "compat");
                // Only remove fixed package directories inside the unpublished copy.
                void Remove(params string[] names)
                {
                    foreach (string name in names)
                    {
                        string path = Path.Combine(site, name);
                        if (Directory.Exists(path)) Directory.Delete(path, true);
                    }
                }

                if (plan.Compatibility)
                {
                    progress("合并兼容层…");
                    Remove("peft", "peft-0.17.0.dist-info", "diffusers", "diffusers-0.34.0.dist-info");
                    foreach (var name in new[] { "peft", "peft-0.22.0.dist-info", "diffusers", "diffusers-0.44.0.dist-info" })
                        Directory.Move(Path.Combine(compat, name), Path.Combine(site, name));
                }

                var cache = new WheelCache(Path.Combine(profile, "downloads"), progress);
                List<string> wheels = [];
                async Task Wheel(string source, string hash)
                {
                    var uri = new Uri(source);
                    wheels.Add(await cache.FetchAsync(uri, Path.GetFileName(uri.AbsolutePath), hash, token));
                }
                if (plan.Albumentations)
                {
                    await Wheel("https://files.pythonhosted.org/packages/8e/64/013409c451a44b61310fb757af4527f3de57fc98a00f40448de28b864290/albumentations-2.0.8-py3-none-any.whl",
                        "c4c4259aaf04a7386ad85c7fdcb73c6c7146ca3057446b745cc035805acb1017");
                    await Wheel("https://files.pythonhosted.org/packages/0a/e2/91f145e1f32428e9e1f21f46a7022ffe63d11f549ee55c3b9265ff5207fc/albucore-0.0.24-py3-none-any.whl",
                        "adef6e434e50e22c2ee127b7a3e71f2e35fa088bcf54431e18970b62d97d0005");
                    Remove("albumentations", "albumentations-2.0.8.dist-info", "albumentationsx-2.3.1.dist-info",
                        "albucore", "albucore-0.1.6.dist-info");
                }
                if (plan.OpenCv)
                {
                    await Wheel("https://files.pythonhosted.org/packages/0d/c6/146487546adc4726f0be591a65b466973feaa58cc3db711087e802e940fb/opencv_contrib_python-4.11.0.86-cp37-abi3-win_amd64.whl",
                        "654758a9ae8ca9a75fca7b64b19163636534f0eedffe1e14c3d7218988625c8d");
                    Remove("cv2", "opencv_contrib_python_headless-4.11.0.86.dist-info");
                }
                if (wheels.Count > 0)
                {
                    progress("安装已校验的图像处理依赖…");
                    await RuntimeInstaller.Run(candidate.Interpreter, job, token, ["-m", "pip", "--isolated",
                        "--disable-pip-version-check", "--no-input", "--no-cache-dir", "install",
                        "--no-index", "--no-deps", "--no-compile", .. wheels]);
                }
                if (plan.Packages.Length != 0)
                {
                    progress("从 PyPI 解析普通依赖…");
                    Directory.CreateDirectory(candidate.Libraries);
                    // Core fixes must also work with all custom nodes disabled.
                    var corePackages = OrdinaryPackages(plan.Before with
                    {
                        Issues = plan.Before.Issues.Where(i => i.Source == "ComfyUI").ToList()
                    });
                    var otherPackages = plan.Packages.Except(corePackages, StringComparer.OrdinalIgnoreCase).ToArray();
                    async Task Install(string[] packages, bool coreOnly)
                    {
                        if (packages.Length == 0) return;
                        var overlay = "repair-" + DateTime.UtcNow.Ticks + (coreOnly ? "-core" : "-nodes");
                        await Layers.InstallWheelsAsync(bundle, profile, packages, job,
                            Path.Combine(candidate.Libraries, overlay), token, candidate, coreOnly);
                    }
                    await Install(corePackages, true);
                    await Install(otherPackages, false);
                }
                progress("验证修复结果…");
                if (plan.Compatibility || plan.OpenCv || plan.Albumentations)
                    verification = await RuntimeInstaller.Run(candidate.Interpreter, job, token, "-c", """
                        import sys
                        if sys.argv[1] == "True":
                            import cv2, numpy as np
                            image = np.zeros((12, 12, 3), dtype=np.uint8)
                            assert cv2.cvtColor(image, cv2.COLOR_BGR2GRAY).shape == (12, 12)
                            assert cv2.imdecode(cv2.imencode(".png", image)[1], 1).shape == image.shape
                            assert hasattr(cv2, 'ximgproc')
                            print("OpenCV", cv2.__version__, "PNG / ximgproc OK")
                        if sys.argv[2] == "True":
                            import albumentations as A, albucore, numpy as np
                            assert A.HorizontalFlip(p=1)(image=np.zeros((8,8,3), dtype=np.uint8))["image"].shape == (8,8,3)
                            print("Albumentations", A.__version__, "Albucore", albucore.__version__)
                        if sys.argv[3] == "True":
                            import peft, diffusers
                            print("PEFT", peft.__version__, "Diffusers", diffusers.__version__)
                        """, plan.OpenCv.ToString(), plan.Albumentations.ToString(), plan.Compatibility.ToString());
                Directory.Delete(job, true);
                after = await DependencyCheck.InspectLocked(bundle, profile, candidate, token);
                var unresolved = after.Issues.Where(i => !i.OpenCv && i.Source != "重复安装").ToList();
                if (unresolved.Any(i => !plan.Before.Issues.Contains(i)) ||
                    !plan.Before.Issues.Except(after.Issues).Any())
                    throw new IOException("复检未通过，未启用修复副本。请检查依赖版本约束。");
            });
            return new RepairResult(result, backup, plan.Before, after!, verification);
        }, token);
}
