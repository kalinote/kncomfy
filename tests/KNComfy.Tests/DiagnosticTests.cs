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
