using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

public record NodeInfo(string Name, string DirectoryPath, string Source, string Scripts)
{
    public static string BaseName(string name) => name.EndsWith(".disabled", StringComparison.Ordinal) ? name[..^9] : name;
    public bool Disabled => DirectoryPath.EndsWith(".disabled", StringComparison.Ordinal);
    public string ToggleLabel => Disabled ? "启用" : "禁用";
    public string Status => Disabled ? "已禁用" : "已启用";
    public string StatusColor => Disabled ? "#F6BF75" : "#6DE5C0";
    public bool CanUpdate => Source != "本地目录" && Source != "Git";
    public bool HasRequirements => File.Exists(Path.Combine(DirectoryPath, "requirements.txt"));
}
public record Finding(string Title, string Detail, bool Warning = false);

public record Bundle(string Root, string Core, string Python, string Version, string PythonVersion,
    string Torch, bool LegacyCpuVae, List<NodeInfo> Nodes, List<Finding> Findings)
{
    public string Entry => Path.Combine(Core, "main.py");
    public bool Ready => File.Exists(Entry) && File.Exists(Python);

    public static string Discover(string from)
    {
        var directory = new DirectoryInfo(from);
        for (var i = 0; directory != null && i < 7; i++, directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "ComfyUI", "main.py")))
                return directory.FullName;
        return Path.GetFullPath(from);
    }

    static string Text(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) return "";
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    static string VersionIn(string path)
    {
        var match = Regex.Match(Text(path), """(?m)^__version__\s*=\s*['"]([a-zA-Z0-9.+_-]+)['"]""");
        return match.Success ? match.Groups[1].Value : "未识别";
    }

    // Deliberately do not import arbitrary launch flags, mirrors, proxies or executable paths.
    static bool ReadLegacy(string root)
    {
        var raw = Text(Path.Combine(root, ".launcher", "preference.json"));
        if (raw.Length == 0) return false;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object &&
                args.TryGetProperty("cpu_vae", out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    static NodeInfo Describe(string path)
    {
        var url = PluginManager.Origin(path);
        var source = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri.Host : url != null && Path.IsPathFullyQualified(url) ? "本地 Git" :
                Directory.Exists(Path.Combine(path, ".git")) ? "Git" : "本地目录";
        var scripts = new[] { "requirements.txt", "install.py", "prestartup_script.py" }
            .Where(file => File.Exists(Path.Combine(path, file))).ToArray();
        return new(NodeInfo.BaseName(Path.GetFileName(path)), path, source, scripts.Length == 0 ? "—" : string.Join("   ·   ", scripts));
    }

    internal static (string Root, string Core) Locate(string selected)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        var core = Path.Combine(root, "ComfyUI");
        if (!File.Exists(Path.Combine(core, "main.py")))
        {
            if (File.Exists(Path.Combine(root, "main.py")))
            {
                core = root;
                if (Path.GetFileName(core).Equals("ComfyUI", StringComparison.OrdinalIgnoreCase))
                    root = Path.GetDirectoryName(core) ?? root;
            }
            else
            {
                var hint = Text(Path.Combine(root, ".app_path")).Trim();
                if (Regex.IsMatch(hint, @"^[\w -][\w. -]{0,99}$") &&
                    File.Exists(Path.Combine(root, hint, "main.py")))
                    core = Path.Combine(root, hint);
            }
        }
        return (root, core);
    }

    public static Bundle Scan(string selected)
    {
        var (root, core) = Locate(selected);
        var candidates = new[] {
            Path.Combine(root,"python","python.exe"), Path.Combine(root,"python_embeded","python.exe"),
            Path.Combine(root,"python_embedded","python.exe"), Path.Combine(core,".venv","Scripts","python.exe"),
            Path.Combine(root,".venv","Scripts","python.exe"), Path.Combine(core,"venv","Scripts","python.exe"),
            Path.Combine(root,"venv","Scripts","python.exe")
        };
        var python = candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        var interpreterDir = Path.GetDirectoryName(python)!;
        var prefix = Path.GetFileName(interpreterDir).Equals("Scripts", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(interpreterDir)! : interpreterDir;
        var site = Path.Combine(prefix, "Lib", "site-packages");
        var version = VersionIn(Path.Combine(core, "comfyui_version.py"));
        var torch = VersionIn(Path.Combine(site, "torch", "version.py"));
        var pyVersion = "未识别";
        var checks = new List<Finding>();
        var main = Path.Combine(core, "main.py");
        checks.Add(new("核心入口", main, !File.Exists(main)));
        checks.Add(new("Python 解释器", python, !File.Exists(python)));
        if (File.Exists(python))
        {
            try { pyVersion = FileVersionInfo.GetVersionInfo(python).ProductVersion ?? pyVersion; }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { }
        }
        checks.Add(new("PyTorch", torch == "未识别" ? "未读到 torch/version.py，请核对环境。" : torch + "  ·  仅读取版本文件，未测试显卡", torch == "未识别"));
        if (version == "0.50.0" && torch == "2.8.0+cu129")
            checks.Add(new("CUDA 优化", "此 ComfyUI 版本对 CUDA 12.9 提示性能警告。请在独立环境测试 cu130，不要直接替换原 PyTorch。", true));
        if (Directory.Exists(site) && Directory.EnumerateDirectories(site, "onnxruntime-*.dist-info").Any()
            && Directory.EnumerateDirectories(site, "onnxruntime_gpu-*.dist-info").Any())
            checks.Add(new("ONNX Runtime 包重叠", "同时发现 CPU 和 GPU 版元数据。两者可能共享文件，请先备份环境，避免直接卸载。", true));

        var nodeRoot = Path.Combine(core, "custom_nodes");
        List<NodeInfo> nodes = [];
        if (Directory.Exists(nodeRoot))
        {
            nodes = Directory.EnumerateDirectories(nodeRoot)
                .Where(d => !Path.GetFileName(d).StartsWith('.') && Path.GetFileName(d) != "__pycache__")
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Select(Describe).ToList();
        }
        var scripts = nodes.Count(node => !node.Disabled && node.Scripts.Contains("prestartup_script.py"));
        checks.Add(new("节点预启动脚本", $"在 {nodes.Count} 个目录中发现 {scripts} 个预启动脚本。启用节点后第三方代码可执行安装操作。", scripts > 0));
        var legacy = ReadLegacy(root);
        checks.Add(new("旧版兼容", legacy ? "识别到 CPU VAE 偏好。首次使用时沿用该选项，后续配置独立保存。" : "使用独立配置，不依赖其他启动器。"));
        var result = new Bundle(root, core, python, version, pyVersion, torch, legacy, nodes, checks);
        checks.Add(new("Git for Windows", PluginManager.Git ?? "未找到系统 Git，Git 更新与部分插件将不可用。", PluginManager.Git == null));
        if (Layers.Matches(result))
            checks.Add(new("插件兼容依赖", Layers.Ready(result) ? "启用节点时优先使用独立的 PEFT、Diffusers 与 Triton，不替换原包。" :
                "检测到旧版 PEFT / Diffusers 与 Transformers 5 的组合，请按说明安装独立兼容依赖。", !Layers.Ready(result)));
        return result;
    }
}
