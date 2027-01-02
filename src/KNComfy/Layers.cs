using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

public static class Layers
{
    internal static string Compat(Bundle b) => Path.Combine(b.Root, ".kncomfy", "compat-v1");

    public static bool Matches(Bundle b)
    {
        string site = Path.Combine(b.Root, "python", "Lib", "site-packages");
        return b.PythonVersion.StartsWith("3.12.") && b.Torch == "2.8.0+cu129" &&
            b.Python.Equals(Path.Combine(b.Root, "python", "python.exe"), StringComparison.OrdinalIgnoreCase) &&
            new[] { "transformers-5.27.1", "peft-0.17.0", "diffusers-0.34.0", "huggingface_hub-2.9.0" }
                .All(pkg => Directory.Exists(Path.Combine(site, pkg + ".dist-info")));
    }

    public static bool Ready(Bundle b) => Matches(b) &&
        new[] { "peft", "diffusers", "triton" }.All(pkg => File.Exists(Path.Combine(Compat(b), pkg, "__init__.py")));

    public static string DependencyDir(Bundle b, NodeInfo node, ManagedRuntime? runtime = null)
    {
        var file = Path.Combine(node.DirectoryPath, "requirements.txt");
        var input = string.Join('\n', b.PythonVersion, b.Torch, node.Name, PluginManager.Origin(node.DirectoryPath),
            Digest(file));
        return Path.Combine(runtime?.Libraries ?? Path.Combine(b.Root, ".kncomfy", "libraries"),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..24]);
    }

    static string Digest(string file)
    {
        using var input = File.OpenRead(file);
        if (input.Length > 1024 * 1024) throw new IOException("依赖清单过大，请手动核对。");
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public static void Apply(Bundle b, ProcessStartInfo info, ManagedRuntime? runtime = null, bool skipNodes = false)
    {
        List<string> paths = [];
        if (runtime != null && Directory.Exists(runtime.Libraries))
            paths.AddRange(Directory.EnumerateDirectories(runtime.Libraries, skipNodes ? "repair-*-core" : "repair-*")
                .OrderDescending(StringComparer.Ordinal));
        var compat = runtime == null ? Compat(b) : Path.Combine(runtime.Root, "compat");
        if (!skipNodes && (runtime == null ? Ready(b) : Directory.Exists(compat)))
        {
            var dir = compat;
            paths.Add(dir);
            if (!info.Environment.ContainsKey("CUDA_PATH"))
                info.Environment["CUDA_PATH"] = Path.Combine(dir, "triton", "backends", "nvidia");
        }
        if (!skipNodes && Directory.Exists(runtime?.Libraries ?? Path.Combine(b.Root, ".kncomfy", "libraries")))
        {
            foreach (var node in b.Nodes.Where(x => !x.Disabled && x.HasRequirements))
            {
                var dir = DependencyDir(b, node, runtime);
                if (Directory.Exists(dir)) paths.Add(dir);
            }
        }
        if (paths.Count != 0)
        {
            if (paths.Any(p => p.Contains(';'))) throw new IOException("独立依赖路径不能包含分号。");
            info.Environment["PYTHONPATH"] = string.Join(';', paths);
        }
    }

    // Only accept simple package declarations. No VCS URLs, scripts, options or arbitrary indexes.
    public static string[] Requirements(NodeInfo node)
    {
        var path = Path.Combine(node.DirectoryPath, "requirements.txt");
        if (new FileInfo(path).Length > 1024 * 1024) throw new IOException("依赖清单过大，请手动核对。");
        var declarations = File.ReadLines(path)
            .Select(line => line.Split('#')[0].Trim()).Where(line => line != "").ToArray();
        foreach (var line in declarations)
            if (line.Length > 256 || !Regex.IsMatch(line,
                @"\A[A-Za-z0-9][\w.-]*(?:\[[a-zA-Z0-9_.,-]+\])?(?:\s*(?:==|!=|<=|>=|~=|<|>)\s*[\w.*+-]+\s*,?)*\z", RegexOptions.NonBacktracking))
                throw new IOException("仅支持普通 PyPI 包名与版本约束，请人工检查 requirements.txt 中的特殊声明。");
        return declarations;
    }

    public static async Task<string> InstallAsync(Bundle b, NodeInfo node, string profile, CancellationToken token)
    {
        using var guard = new PluginManager(b, profile).Acquire();
        if (!b.Nodes.Contains(node)) throw new IOException("请先重新扫描节点。");
        return await InstallLockedAsync(b, node, profile, token);
    }

    // The caller holds the profile lock. During a store install the node is still in staging.
    internal static async Task<string> InstallLockedAsync(Bundle b, NodeInfo node, string profile, CancellationToken token)
    {
        if (!node.HasRequirements || node.Disabled ||
            File.GetAttributes(node.DirectoryPath).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("请先启用节点并重新扫描。");
        var declarations = Requirements(node);
        if (declarations.Length == 0) return "没有声明依赖。";
        var target = DependencyDir(b, node, new RuntimeManager(b, profile).Active());
        var storage = Path.GetDirectoryName(target)!;
        var job = Path.Combine(storage, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        try { return await InstallWheelsAsync(b, profile, declarations, job, target, token); }
        finally
        {
            try { Directory.Delete(job, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static async Task<string> InstallWheelsAsync(Bundle b, string profile, string[] declarations, string job,
        string target, CancellationToken token, ManagedRuntime? candidate = null, bool coreOnly = false)
    {
        var packages = Path.Combine(job, "packages");
        async Task Pip(params string[] arguments)
        {
            var info = candidate == null ? Launch.Plan(b, new(SkipNodes: false), profile) :
                Launch.PlanFor(b, new(SkipNodes: coreOnly), profile, new CoreManager(b, profile).Resolve(), candidate);
            info.WorkingDirectory = job;
            info.Environment["TEMP"] = info.Environment["TMP"] = job;
            info.ArgumentList.Clear();
            info.Environment["PIP_CONFIG_FILE"] = "NUL";
            using var activity = arguments.Contains("--dry-run") ? new DownloadActivity("pip  ·  解析插件依赖") : null;
            if (activity != null) DownloadSettings.Read().Configure(info);
            foreach (var a in new[] { "-B", "-s", "-m", "pip", "--isolated", "--no-input", "--disable-pip-version-check",
                "install", "--only-binary=:all:", "--no-cache-dir", "--no-compile" }.Concat(arguments)) info.ArgumentList.Add(a);
            using var p = Process.Start(info) ?? throw new IOException("无法启动 pip。");
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            try { await p.WaitForExitAsync(token); }
            catch (OperationCanceledException) { if (!p.HasExited) p.Kill(true); await p.WaitForExitAsync(); throw; }
            await output;
            var err = (await errors).Trim();
            if (p.ExitCode != 0) throw new IOException($"pip 无法安装所需 wheel。{err[..Math.Min(480, err.Length)]}");
        }
        var req = Path.Combine(job, "requirements.txt");
        var report = Path.Combine(job, "report.json");
        var locked = Path.Combine(job, "locked.txt");
        File.WriteAllLines(req, declarations);
        await Pip("--index-url", "https://pypi.org/simple", "--dry-run", "--report", report, "-r", req);
        using var plan = JsonDocument.Parse(File.ReadAllText(report));
        var manager = new RuntimeManager(b, profile);
        var pins = manager.Pins(candidate ?? manager.Active());
        List<string> lines = [];
        var cache = new WheelCache(Path.Combine(profile, "downloads"), _ => { });
        foreach (var item in plan.RootElement.GetProperty("install").EnumerateArray())
        {
            var name = PackagePolicy.Normalize(item.GetProperty("metadata").GetProperty("name").GetString()!);
            if (candidate != null && name.StartsWith("opencv", StringComparison.OrdinalIgnoreCase))
                throw new IOException("修复方案会引入新的 OpenCV 提供方，已停止。");
            if (PackagePolicy.Protected(name) || pins.ContainsKey(name))
                throw new IOException($"涉及锁定组件 {name}，已停止。请核对版本。");
            var data = item.GetProperty("download_info");
            var uri = new Uri(data.GetProperty("url").GetString()!);
            var hash = data.GetProperty("archive_info").GetProperty("hashes").GetProperty("sha256").GetString()!;
            if (uri.Scheme != "https" || uri.Host != "files.pythonhosted.org" || !uri.AbsolutePath.EndsWith(".whl") ||
                uri.UserInfo != "" || uri.Fragment != "" || uri.Query != "" || !Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z"))
                throw new IOException("仅允许带 SHA-256 的 PyPI wheel。");
            var file = await cache.FetchAsync(uri, Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath)), hash, token);
            lines.Add($"{new Uri(file).AbsoluteUri} --hash=sha256:{hash}");
        }
        if (lines.Count == 0) return "当前环境已满足声明的依赖。";
        if (Directory.Exists(target)) throw new IOException("已有独立依赖目录，请先检查版本冲突。");
        File.WriteAllLines(locked, lines);
        await Pip("--no-index", "--no-deps", "--require-hashes", "--target", packages, "-r", locked);
        token.ThrowIfCancellationRequested();
        Directory.Move(packages, target);
        return $"已安装 {lines.Count} 个独立 wheel，未写入原 Python。";
    }
}
