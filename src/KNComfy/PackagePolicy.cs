using System.IO;
using System.Text.RegularExpressions;

namespace KNComfy;

public static class PackagePolicy
{
    static readonly HashSet<string> Critical = new(StringComparer.Ordinal)
    {
        "torch", "torchaudio", "torchvision", "torch-directml", "xformers", "triton", "triton-windows",
        "numpy", "pip", "setuptools", "wheel", "comfy-kitchen", "comfy-aimdo"
    };

    public static string Normalize(string name)
    {
        name = name.Trim();
        if (name.Length > 160 || !Regex.IsMatch(name, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9._-]*[a-zA-Z0-9])?\z"))
            throw new IOException("请输入单个有效包名，不接受命令、URL 或路径。");
        return Regex.Replace(name.ToLowerInvariant(), "[-_.]+", "-");
    }

    internal static string Version(string value)
    {
        if (value.Length > 100 || !Regex.IsMatch(value, @"\A[0-9][a-zA-Z0-9+_.!-]*\z"))
            throw new IOException("请输入准确的版本号。");
        return value;
    }

    public static bool Protected(string name)
    {
        var key = Normalize(name);
        return Critical.Contains(key) || key.StartsWith("nvidia-", StringComparison.Ordinal);
    }

    public static bool OpenCv(string name) => name is "opencv-python" or "opencv-contrib-python"
        or "opencv-python-headless" or "opencv-contrib-python-headless";

    public static string? Provider(string name) => name switch
    {
        _ when OpenCv(name) => "cv2",
        "onnxruntime" or "onnxruntime-gpu" or "onnxruntime-directml" => "onnxruntime",
        "albumentations" or "albumentationsx" => "albumentations",
        _ => null
    };

    // Explicit adapters for known optional features and nested manifests. Never run install.py or VCS requirements.
    internal static List<string[]> PluginExtras(Bundle bundle)
    {
        List<string[]> result = [];
        foreach (var n in bundle.Nodes.Where(n => !n.Disabled))
        {
            if (n.Name.Equals("ComfyUI-WanVideoWrapper", StringComparison.OrdinalIgnoreCase))
                result.Add([n.Name + " / FantasyPortrait", "onnx"]);
            if (!n.Name.Equals("ComfyUI_Custom_Nodes_AlekPet", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var (folder, package) in new[] { ("GoogleTranslateNode","googletrans-py"),
                ("DeepTranslatorNode","deep-translator"), ("ArgosTranslateNode","argostranslate") })
                if (File.Exists(Path.Combine(n.DirectoryPath, folder, "requirements.txt")))
                    result.Add([n.Name + " / " + folder, package]);
        }
        return result;
    }
}

public sealed record PackageInventory(string Interpreter, DependencyReport Report, Dictionary<string,string> Pins)
{
    public IEnumerable<DependencyLink> Needs(string name) =>
        Report.Links.Where(x => !x.Project && x.Owner == name);
    public IEnumerable<DependencyLink> UsedBy(string name) =>
        Report.Links.Where(x => (x.Name == name || PackagePolicy.OpenCv(name) && PackagePolicy.OpenCv(x.Name))
            && (x.Project || x.Owner != name)).Distinct();

    public IEnumerable<string> IndirectProjects(string name)
    {
        var visited = new HashSet<string> { name };
        var queue = new Queue<string>();
        queue.Enqueue(name);
        var direct = UsedBy(name).Where(d => d.Project).Select(d => d.Owner).ToHashSet();
        while (queue.TryDequeue(out var key))
            foreach (var edge in UsedBy(key))
            {
                if (edge.Project)
                {
                    if (direct.Add(edge.Owner)) yield return edge.Owner;
                }
                else if (visited.Add(edge.Owner)) queue.Enqueue(edge.Owner);
            }
    }

    public string LockLabel(PackageInfo item) => PackagePolicy.Protected(item.Name) ? "核心锁定" :
        Pins.TryGetValue(item.Name, out var version) ? "锁定 " + version :
        item.Duplicate ? "多版本" : item.Layer ? "依赖层" : "";

    internal void Allow(string name, bool remove = false)
    {
        if (PackagePolicy.Protected(name) || Pins.ContainsKey(name))
            throw new IOException(name + " 已锁定。关键组件请通过「运行环境」安装。");
        var item = Report.Inventory.Find(p => p.Name == name);
        if (item is { Layer: true } or { Duplicate: true })
            throw new IOException(name + " 来自依赖层或有重复安装，请先处理覆盖关系。");
        if (PackagePolicy.Provider(name) is string module && Report.Inventory.Any(p =>
            p.Name != name && PackagePolicy.Provider(p.Name) == module))
            throw new IOException($"其他发行包也提供 {module}，请先核对文件覆盖关系。");
        if (remove)
        {
            if (item == null) throw new IOException("未安装该包。");
            var users = UsedBy(name).Select(d => d.Owner).Distinct().ToList();
            if (users.Count > 0) throw new IOException("无法卸载，以下项目依赖它：" + string.Join("、", users.Take(12)));
        }
    }

    public string[] PluginRequirements()
    {
        var links = Report.Links.Where(d => d.Project && d.Owner != "ComfyUI")
            .Where(d => Report.Issues.Any(i => i.Source == d.Owner && i.Package == d.Name))
            .Where(d => !PackagePolicy.Protected(d.Name) && !Pins.ContainsKey(d.Name)).ToList();
        var needs = links.Where(d => !PackagePolicy.OpenCv(d.Name)).Select(d => d.Requirement).Distinct().ToList();
        if (links.Any(d => PackagePolicy.OpenCv(d.Name)) && !Report.Inventory.Any(p => PackagePolicy.OpenCv(p.Name)))
            needs.Add("opencv-contrib-python");
        return needs.Order(StringComparer.Ordinal).ToArray();
    }
}
