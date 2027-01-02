using System.IO;
using System.Text.Json;

namespace KNComfy;

public sealed record CompatibilityResult(List<Diagnosis> Items, DependencyReport? Dependencies, bool Cpu, DateTime Time);

public static class CompatibilityCheck
{
    const string Device = """
        import torch, sys
        cpu = sys.argv[1] == 'cpu'
        if not cpu and not torch.cuda.is_available():
            raise RuntimeError('CUDA unavailable')
        device = 'cpu' if cpu else 'cuda'
        value = torch.arange(5, device=device).sum().item()
        if value != 10:
            raise RuntimeError('Unexpected tensor result')
        print('KN_DEVICE=' + ('CPU' if cpu else torch.cuda.get_device_name(0)))
        """;

    public static Task<CompatibilityResult> RunAsync(Bundle bundle, string profile, Options options,
        CoreRelease? expectedCore, string expectedPython, Action<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var guard = new PluginManager(bundle, profile).Acquire();
            var fresh = Bundle.Scan(bundle.Root);
            var target = new CoreManager(fresh, profile).Resolve();
            var runtime = new RuntimeManager(fresh, profile, target.Release).Active();
            var plan = Launch.PlanFor(fresh, options with { SkipNodes = true, SeparateUser = true }, profile, target, runtime);
            if (fresh.Core != bundle.Core || target.Release != expectedCore ||
                !plan.FileName.Equals(expectedPython, StringComparison.OrdinalIgnoreCase))
                throw new IOException("实例、核心或解释器已变化，请先重新扫描。");
            var cpu = plan.ArgumentList.Contains("--cpu");
            var checks = new List<Diagnosis>();
            DependencyReport? deps = null;
            var job = Directory.CreateDirectory(Path.Combine(profile, "diagnose-" + Guid.NewGuid().ToString("N"))).FullName;

            void Failed(Exception ex, string code, string title)
            {
                var analyzer = new StartupAnalyzer();
                foreach (var line in ex.Message.Split('\n')) analyzer.Accept(line);
                checks.Add(new(code, title, "请查看检测详情，核对当前解释器与核心的版本。", Remedy.Runtime, ex.Message.Truncate(500)));
                foreach (var issue in analyzer.Issues)
                    if (checks.All(i => i.Code != issue.Code)) checks.Add(issue);
            }

            try
            {
                progress("读取核心、插件与 Python 包声明…");
                try
                {
                    deps = await DependencyCheck.InspectLocked(fresh, profile, runtime, token);
                    var onlyCv = deps.Issues.Count > 0 && deps.Issues.All(i => i.OpenCv) && !string.IsNullOrEmpty(deps.CvProvider);
                    var detail = string.Join("\n", deps.Issues.Take(16).Select(i =>
                        $"{i.Source}  ·  {i.Requirement}  ·  {i.DisplayProblem}"));
                    checks.Add(new("DEPENDENCIES", onlyCv ? "OpenCV 发行包声明" : "依赖声明",
                        onlyCv ? "多个发行包共用 cv2。请先核对实际功能，不要为消除包名提示而重复安装。" :
                        "按当前版本和加载顺序比对，含已启用插件的声明。完整清单见「运行环境」。",
                        deps.Issues.Count == 0 ? Remedy.None : onlyCv && !deps.CvProvider!.Contains("headless") ?
                            Remedy.Runtime : Remedy.Dependencies,
                        string.IsNullOrEmpty(detail) ? deps.Summary : deps.Summary + "\n\n" + detail, deps.Issues.Count > 0));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { Failed(ex, "METADATA", "依赖扫描未完成"); }

                token.ThrowIfCancellationRequested();
                progress("验证 PyTorch 及" + (cpu ? " CPU " : " CUDA ") + "张量计算…");
                // Reproduce the core-only repair layers explicitly because isolated Python ignores PYTHONPATH.
                var paths = plan.Environment.TryGetValue("PYTHONPATH", out var value) ? value!.Split(';') : [];
                var prefix = "import sys,json; sys.path[:0]=json.loads(sys.argv.pop(1))\n";
                var layers = JsonSerializer.Serialize(paths);
                try
                {
                    var output = await RuntimeInstaller.Run(plan.FileName, job, token, "-c", prefix + Device, layers,
                        cpu ? "cpu" : "cuda");
                    var device = output.Split('\n').LastOrDefault(x => x.StartsWith("KN_DEVICE=", StringComparison.Ordinal));
                    if (device == null) throw new IOException("未收到计算结果。");
                    checks.Add(new(cpu ? "CPU_OK" : "CUDA_OK", cpu ? "CPU 计算通过" : "CUDA 计算通过",
                        "PyTorch 已在指定设备上完成张量计算。", Evidence: device[10..].Trim().Truncate(120), Warning: false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { Failed(ex, "DEVICE", "PyTorch 计算未通过"); }

                token.ThrowIfCancellationRequested();
                progress("在临时目录自检核心，禁用所有自定义节点…");
                try
                {
                    var cli = Path.Combine(target.Directory, "comfy", "cli_args.py");
                    var text = File.Exists(cli) ? File.ReadAllText(cli) : "";
                    string[] flags = ["--quick-test-for-ci", "--disable-all-custom-nodes", "--disable-auto-launch",
                        "--base-directory", "--user-directory", "--temp-directory", "--input-directory", "--output-directory"];
                    if (!flags.All(f => text.Contains(f, StringComparison.Ordinal)))
                        checks.Add(new("UNSUPPORTED", "已跳过核心自检", "当前核心缺少快速测试或目录隔离参数。", Remedy.Core));
                    else
                    {
                        string Dir(string name) => Directory.CreateDirectory(Path.Combine(job, name)).FullName;
                        Dir("custom_nodes");
                        List<string> args = ["-c", prefix + """
                            import os, runpy
                            core = sys.argv.pop(1)
                            sys.path.insert(0, core)
                            runpy.run_path(os.path.join(core, 'main.py'), run_name='__main__')
                            """, layers, target.Directory, flags[0], flags[1], flags[2], flags[3], job,
                            flags[4], Dir("user"), flags[5], Dir("tmp"), flags[6], Dir("input"), flags[7], Dir("output")];
                        if (text.Contains("\"--offline\"")) args.Add("--offline");
                        if (cpu) args.Add("--cpu");
                        await RuntimeInstaller.Run(plan.FileName, job, token, args.ToArray());
                        checks.Add(new("CORE_OK", "核心快速自检通过", "使用临时目录和禁用节点模式，未执行生成任务。",
                            Warning: false));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { Failed(ex, "CORE_TEST", "核心快速自检失败"); }
                token.ThrowIfCancellationRequested();
                return new CompatibilityResult(checks, deps, cpu, DateTime.Now);
            }
            finally { LocalFiles.Discard(job); }
        }, token);
}
