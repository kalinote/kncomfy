using System.IO;
using System.Text.Json;
using KNComfy;

internal static class DiagnosticTests
{
    public static void Run(Bundle bundle, string home, Action<bool, string> check)
    {
        (string Line, string Code, Remedy Action)[] signals =
        [
            ("OSError: [WinError 10048] bind", "PORT", Remedy.Port),
            ("torch.OutOfMemoryError: CUDA out of memory", "VRAM", Remedy.LowMemory),
            ("AssertionError: Torch not compiled with CUDA enabled", "CUDA", Remedy.Cpu),
            ("RuntimeError: Found no NVIDIA driver on your system", "CUDA", Remedy.Cpu),
            ("CUDA error: no kernel image is available", "CUDA", Remedy.Cpu),
            ("OSError: [WinError 1455] paging file too small", "RAM", Remedy.Storage),
            ("ImportError: DLL load failed while importing _C", "BINARY", Remedy.Runtime),
            ("ValueError: numpy.dtype size changed", "BINARY", Remedy.Runtime),
            ("RuntimeError: operator torchvision::nms does not exist", "BINARY", Remedy.Runtime),
            ("ModuleNotFoundError: No module named 'missing'", "IMPORT", Remedy.Dependencies),
            ("ImportError: cannot import name 'x' from 'package'", "IMPORT", Remedy.Dependencies),
            ("sqlite3.OperationalError: database is locked", "DATABASE", Remedy.Isolate),
            ("OSError: [Errno 28] No space left on device", "DISK", Remedy.Storage),
            ("PermissionError: [WinError 5] Access is denied", "ACCESS", Remedy.Instance),
            ("safetensors_rust.SafetensorError: Error while deserializing header", "MODEL", Remedy.Models),
            ("error: unrecognized arguments: --unexpected", "CLI", Remedy.Core),
            ("SSLError: CERTIFICATE_VERIFY_FAILED", "NETWORK", Remedy.Downloads),
            ("FileNotFoundError: [Errno 2]", "FILE", Remedy.Logs),
            ("[ERROR] !!! Exception during processing !!! 缺少 CPU 推理程序：path", "PROMPT_FILES", Remedy.Plugins),
            ("FileNotFoundError: 缺少完整的本地 Qwen 模型", "PROMPT_FILES", Remedy.Plugins),
            ("An error occurred while retrieving information for the 'Example' node.", "NODE_INFO", Remedy.Plugins),
            ("Node 'Example' not found. The custom node may not be installed.", "NODE_MISSING", Remedy.Plugins),
            ("[Crystools ERROR] Could not get GPU utilization. Unknown Error", "GPU_MONITOR", Remedy.Logs),
            ("Value not in list: ipadapter_file: 'image'", "MODEL", Remedy.Models),
            ("Value not in list: control_net_name: 'control'", "MODEL", Remedy.Models),
            ("!!! Exception during processing !!! unexpected shape", "WORKFLOW", Remedy.Logs),
            ("无法锁定实例目录，请检查其他窗口。", "LOCK", Remedy.Instance)
        ];
        foreach (var signal in signals)
        {
            var log = new StartupAnalyzer();
            check(log.Accept(signal.Line) && !log.Accept(signal.Line) &&
                log.Issues.Single().Code == signal.Code && log.Issues.Single().Action == signal.Action,
                "Recognize and group " + signal.Code + " / " + signal.Line.Split(':')[0]);
        }
        var parser = new StartupAnalyzer();
        parser.Accept("Warning: Could not load sageattention: No module named 'sageattention'");
        parser.Accept("skipping disabled nodes");
        parser.Accept("ComfyUI-Manager network_mode: offline");
        parser.Finish(1, true, false);
        check(parser.Issues.Count == 0, "Ignore optional acceleration warnings and intentional stops");
        PromptFiles(home, check);
        parser.Accept("[WARNING] Cannot import C:\\custom_nodes\\my plugin module for custom nodes: No module named 'x'");
        parser.Accept("\x1b[32m[INFO]\x1b[0m  1.0 seconds (IMPORT FAILED): C:\\custom_nodes\\my plugin");
        check(parser.FailedNodes == 1 && parser.Issues.Single().Evidence == "my plugin",
            "Deduplicate ComfyUI traceback and colored failure summary");
        parser.Accept("0.01 seconds (PRESTARTUP FAILED): C:\\custom_nodes\\other");
        check(parser.FailedNodes == 2, "Count distinct prestartup failures");
        parser.Finish(0, false, false);
        check(parser.Issues.Any(x => x.Code == "EXIT"), "Early clean exit before readiness requires attention");
        var crash = new StartupAnalyzer();
        crash.Finish(unchecked((int)0xc0000005), false, true);
        check(crash.Issues.Single().Evidence.Contains("0xC0000005"), "Preserve native crash exit status");

        var original = new Options(8188, 3, false, false, false);
        var port = Diagnosis.Adjust(original, Remedy.Port, p => p == 8191);
        check(port == original with { Port = 8191 }, "Port repair preserves all other options");
        check(Diagnosis.Adjust(original, Remedy.Safe, p => p == 8190) == new Options(8190, 4, true),
            "Safe settings use CPU, skip plugins and isolate user data");
        check(Diagnosis.Adjust(original, Remedy.SkipNodes) == original with { SkipNodes = true, SeparateUser = true },
            "Plugin isolation never needs a directory rename");
        check(Diagnosis.Adjust(original, Remedy.LowMemory) == original with { Memory = 1, CpuVae = true },
            "Reduce memory use without changing the interpreter");
        try { Diagnosis.Adjust(original, Remedy.Port, _ => false); throw new Exception("Invalid port selection"); }
        catch (IOException) { check(true, "No fallback to an occupied port"); }

        const string secret = "NEVER_EXPORT_TEST";
        var logReport = new StartupAnalyzer();
        logReport.Accept("ModuleNotFoundError: " + secret + " " + home);
        logReport.Accept("(IMPORT FAILED): C:\\private\\" + secret);
        var source = bundle with { Torch = "2.0+" + secret, PythonVersion = secret, Version = secret };
        var probe = new CompatibilityResult([], new DependencyReport(5, 1, [new(secret, secret, secret)]), true, DateTime.Now);
        var report = DiagnosticReport.Build(source, null, null, port, logReport.Issues, probe, 1, false);
        var md = Path.Combine(home, "report.md");
        var json = Path.Combine(home, "report.json");
        report.Save(md);
        report.Save(json);
        foreach (var path in new[] { md, json })
        {
            var text = File.ReadAllText(path);
            check(!text.Contains(secret) && !text.Contains(home) && !text.Contains("custom_nodes") &&
                text.Contains("IMPORT") && text.Contains("NODE_IMPORT"), "Export only catalog diagnoses to " + Path.GetExtension(path));
        }
        using var parsed = JsonDocument.Parse(File.ReadAllText(json));
        check(parsed.RootElement.GetProperty("Checks").GetArrayLength() == 2, "JSON report contains structured findings");
        try { report.Save(Path.Combine(home, "report.exe")); throw new Exception("unexpected report file"); }
        catch (IOException) { check(true, "Refuse non-report file extensions"); }
        var layouts = new[] { "python", "python_embeded", "python_embedded", "ComfyUI/.venv/Scripts",
            ".venv/Scripts", "ComfyUI/venv/Scripts", "venv/Scripts" };
        for (var i = 0; i < layouts.Length; i++)
        {
            var root = Path.Combine(home, "脱离旧启动器 " + i);
            var core = Directory.CreateDirectory(Path.Combine(root, "ComfyUI")).FullName;
            File.WriteAllText(Path.Combine(core, "main.py"), "");
            var interpreter = Path.Combine(Directory.CreateDirectory(Path.Combine(root, layouts[i])).FullName, "python.exe");
            File.WriteAllText(interpreter, "");
            var detected = Bundle.Scan(i % 2 == 0 ? root : core);
            var safe = Diagnosis.Adjust(new Options(), Remedy.Safe, _ => true);
            var start = Launch.Plan(detected, safe, Path.Combine(home, "test-layout-" + i));
            check(detected.Ready && start.FileName == interpreter && start.ArgumentList.Contains("--cpu") &&
                start.ArgumentList.Contains("--disable-all-custom-nodes") && start.ArgumentList.Contains("--user-directory") &&
                !Directory.Exists(Path.Combine(root, ".launcher")), "Independent launch layout " + layouts[i]);
        }
    }

    static void PromptFiles(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "独立实例 RC2");
        var core = Path.Combine(root, "ComfyUI");
        var plugin = Directory.CreateDirectory(Path.Combine(core, "custom_nodes", "ComfyUI-Prompt-Clarifier")).FullName;
        var script = Path.Combine(plugin, "model.py");
        File.WriteAllText(Path.Combine(core, "main.py"), "");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "python")).FullName, "python.exe"), "");
        var b = Bundle.Scan(root);
        check(PromptResources.Locate(b) == null, "Do not assume a plugin contract based on its name");
        const string declarations = """
            MODEL_DIRECTORY = 'Qwen-Test'
            MODEL_NAME = 'Qwen-Test-Q4_K_M.gguf'
            MODEL_REVISION = 'c09cdbcdb1fefad6d335809d445621b5f5ba0c6e'
            # runtime/llama.cpp-b10909-cpu/llama-server.exe
            # models/prompt_clarifier
            raise Exception("Never execute me")
            """;
        File.WriteAllText(script, declarations.Replace("Qwen-Test", "Qwen/../../outside"));
        check(PromptResources.Locate(b) == null, "Reject paths in plugin model declarations");
        File.WriteAllText(script, declarations);
        var files = PromptResources.Locate(b)!;
        check(files.Inspect().Action == Remedy.PromptFiles && files.NeedModel && files.NeedRuntime,
            "Recognize missing non-Python resources independently of import status");
        var profile = Path.Combine(home, "prompt-profile");
        try
        {
            files.InstallAsync(b, profile, script, _ => { }, default).GetAwaiter().GetResult();
            throw new Exception("Invalid model accepted");
        }
        catch (IOException)
        {
            check(!File.Exists(files.Model) && !Directory.Exists(files.Runtime) &&
                !Directory.Exists(Path.Combine(profile, "downloads")), "Reject wrong GGUF before downloading or publishing");
        }
        Directory.CreateDirectory(files.Runtime);
        check(files.Inspect().Action == Remedy.Plugins, "Do not replace incomplete runtime directories");
        foreach (var name in PromptResources.Required) File.WriteAllText(Path.Combine(files.Runtime, name), "existing");
        check(files.Inspect().Action == Remedy.PromptFiles && !files.NeedRuntime, "Re-use existing runtime when adding weights");
        Directory.CreateDirectory(Path.GetDirectoryName(files.Model)!);
        File.WriteAllText(files.Model, "existing");
        check(files.Inspect().Action == Remedy.Plugins, "Preserve incomplete or customized model");
        var task = DownloadTask.FromUrl(PromptResources.Url, PromptResources.ArchiveHash);
        check(task.Name == Path.GetFileName(PromptResources.Url), "Allow pinned CPU runtime");
        foreach (var bad in new[] { (task.Url, new string('0', 64)), (task.Url.Replace("b10909", "latest"), task.Sha) })
        {
            try { DownloadTask.FromUrl(bad.Item1, bad.Item2); throw new Exception("Unpinned runtime accepted"); }
            catch (IOException) { check(true, "Reject unpinned CPU runtime URL or digest"); }
        }
    }

    public static async Task FailureAsync(string home, string python, Action<bool, string> check)
    {
        var root = Directory.CreateDirectory(Path.Combine(home, "diagnostic fixture", "ComfyUI")).FullName;
        File.WriteAllText(Path.Combine(root, "main.py"), """
            import sys
            print("ModuleNotFoundError: No module named 'test_fixture'", file=sys.stderr)
            raise SystemExit(7)
            """);
        var bundle = Bundle.Scan(root) with { Python = Path.GetFullPath(python) };
        var analyzer = new StartupAnalyzer();
        using var run = new Session();
        var options = Diagnosis.Adjust(new(), Remedy.Port);
        run.Start(bundle, options, Path.Combine(home, "failure-profile"), line =>
        {
            lock (analyzer) analyzer.Accept(line);
        });
        if (!SpinWait.SpinUntil(() => !run.Running, 8000)) { run.Stop(); throw new Exception("Fixture did not exit"); }
        await run.DrainAsync();
        analyzer.Finish(run.ExitCode, false, false);
        check(run.ExitCode == 7 && analyzer.Issues.Select(i => i.Code).SequenceEqual(["IMPORT", "EXIT"]),
            "Drain final Python stderr before reporting early exit");
    }
}
