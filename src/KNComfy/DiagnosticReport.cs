using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

// Only catalog strings and validated scalar data cross the export boundary.
// Local evidence, package declarations, names of nodes and raw logs are intentionally absent.
internal sealed record ReportCheck(string Code, string Title, string Advice, bool Warning);
internal sealed record DiagnosticReport(DateTimeOffset Created, Dictionary<string, string> EnvironmentInfo,
    ReportCheck[] Checks)
{
    static string VersionText(string value) =>
        Regex.IsMatch(value, @"\Av?\d{1,5}(?:\.\d{1,5}){1,3}(?:\+(?:cu\d{3}|cpu))?\z") ? value : "未识别";

    internal static DiagnosticReport Build(Bundle bundle, CoreRelease? core, ManagedRuntime? runtime,
        Options? options, IEnumerable<Diagnosis> items, CompatibilityResult? probe, int? exit, bool running)
    {
        var info = new Dictionary<string, string>
        {
            ["KNComfy"] = AppVersion,
            ["系统"] = $"Windows {Environment.OSVersion.Version} · {RuntimeInformation.OSArchitecture}",
            [".NET"] = Environment.Version.ToString(),
            ["ComfyUI"] = VersionText(core?.Tag ?? bundle.Version),
            ["Python"] = VersionText(runtime?.Spec.Python ?? bundle.PythonVersion),
            ["PyTorch"] = VersionText(runtime == null ? bundle.Torch : $"{runtime.Spec.Torch}+{runtime.Spec.Build}"),
            ["环境"] = runtime == null ? "实例自带" : "托管环境",
            ["插件目录"] = $"{bundle.Nodes.Count} 个，单独禁用 {bundle.Nodes.Count(n => n.Disabled)} 个",
            ["会话"] = running ? "运行中" : exit.HasValue ? $"退出码 {exit.Value}" : "未运行",
            ["深度检测"] = probe == null ? "未执行" : $"{probe.Time:yyyy-MM-dd HH:mm} · {(probe.Cpu ? "CPU" : "CUDA")}"
        };
        if (options is { Valid: true })
        {
            info["启动设置"] = $"{new[] { "自动", "低显存", "极低显存", "高显存", "CPU" }[options.Memory]} · " +
                (options.SkipNodes ? "禁用插件" : "启用插件") + (options.SeparateUser || core != null ? " · 独立用户目录" : " · 原用户目录") +
                (options.CpuVae ? " · CPU VAE" : "");
        }
        if (probe?.Dependencies is { } deps)
            info["依赖"] = $"{deps.Packages} 个包，{deps.Plugins} 份插件清单，{deps.Issues.Count} 项提示，其中 OpenCV 声明 {deps.Issues.Count(i => i.OpenCv)} 项";
        return new(DateTimeOffset.Now, info, items.Select(x => new ReportCheck(x.Code, x.Title, x.Advice, x.Warning)).ToArray());
    }

    internal static string AppVersion => typeof(DiagnosticReport).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Split('+')[0];

    internal string Render(bool json)
    {
        if (json) return JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        var text = new StringBuilder("# KNComfy 诊断报告\n\n");
        text.AppendLine($"生成于 {Created:yyyy-MM-dd HH:mm:ss zzz}").AppendLine();
        foreach (var (key, value) in EnvironmentInfo) text.AppendLine($"- **{key}**  {value}");
        foreach (bool warning in new[] { true, false })
        {
            var group = Checks.Where(x => x.Warning == warning).ToList();
            text.AppendLine().AppendLine($"## {(warning ? "需关注" : "已检查")}（{group.Count}）").AppendLine();
            foreach (var item in group) text.AppendLine($"- `{item.Code}` **{item.Title}**  {item.Advice}");
        }
        return text.AppendLine().AppendLine("未包含日志原文、插件名、文件路径、代理或工作流内容。").ToString();
    }

    public void Save(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".json" or ".md")) throw new IOException("请选择 Markdown 或 JSON 文件。");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, Render(extension == ".json"), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
