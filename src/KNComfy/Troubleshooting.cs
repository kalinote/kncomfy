using System.IO;
using System.Text.RegularExpressions;

namespace KNComfy;

public enum Remedy
{
    None, Port, LowMemory, Cpu, Isolate, SkipNodes, Safe, Dependencies, Runtime, Core,
    Models, Storage, Downloads, Logs, Instance, Plugins, Settings, PromptFiles
}

public sealed record Diagnosis(string Code, string Title, string Advice, Remedy Action = Remedy.None,
    string Evidence = "", bool Warning = true)
{
    public string Color => Warning ? "#FFCA88" : "#6DE5C0";
    public string State => Warning ? "需关注" : "已检查";
    public string Button => Action switch
    {
        Remedy.Port => "换用空闲端口", Remedy.LowMemory => "切换低显存", Remedy.Cpu => "切换 CPU",
        Remedy.Isolate => "隔离用户目录", Remedy.SkipNodes => "临时禁用插件", Remedy.Safe => "安全设置",
        Remedy.Dependencies => "检查并修复依赖", Remedy.Runtime => "查看运行环境", Remedy.Core => "查看核心版本",
        Remedy.Models or Remedy.Instance => "管理实例", Remedy.Storage => "查看存储", Remedy.Downloads => "下载中心",
        Remedy.PromptFiles => "补齐本地推理组件",
        Remedy.Logs => "查看日志", Remedy.Plugins => "管理插件", Remedy.Settings => "启动设置", _ => "无需处理"
    };
    public bool Temporary => Action is Remedy.Port or Remedy.LowMemory or Remedy.Cpu or Remedy.Isolate or Remedy.SkipNodes or Remedy.Safe;

    public static Options Adjust(Options original, Remedy action, Func<int, bool>? available = null)
    {
        available ??= Launch.Available;
        int NextPort()
        {
            int start = original.Port is >= 1 and < 65535 ? original.Port + 1 : 8188;
            for (int i = 0; i < 256; i++)
            {
                var port = start + i <= 65535 ? start + i : 8188 + i;
                if (port != original.Port && available(port)) return port;
            }
            throw new IOException("附近未找到可用端口，请手动指定端口。");
        }
        return action switch
        {
            Remedy.Port => original with { Port = NextPort() },
            Remedy.LowMemory => original with { Memory = original.Memory is 1 or 2 ? 2 : 1, CpuVae = true },
            Remedy.Cpu => original with { Memory = 4, CpuVae = true },
            Remedy.Isolate => original with { SeparateUser = true },
            Remedy.SkipNodes => original with { SkipNodes = true, SeparateUser = true },
            Remedy.Safe => new(original.Valid && available(original.Port) ? original.Port : NextPort(), 4, true, true, true),
            _ => throw new InvalidOperationException("该问题不支持修改启动参数。")
        };
    }
}

// Log text can come from third-party plugins. It is evidence only, never a command or package specifier.
public sealed class StartupAnalyzer
{
    readonly Dictionary<string, Diagnosis> issues = [];
    readonly HashSet<string> failed = new(StringComparer.OrdinalIgnoreCase);
    static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.NonBacktracking);
    public int FailedNodes => failed.Count;
    public IReadOnlyCollection<Diagnosis> Issues => issues.Values;

    public bool Accept(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var line = Ansi.Replace(input[..Math.Min(input.Length, 4096)], "").Trim();
        bool Has(string text) => line.Contains(text, StringComparison.OrdinalIgnoreCase);
        bool Add(string code, string title, string help, Remedy action) =>
            issues.TryAdd(code, new(code, title, help, action, line[..Math.Min(line.Length, 300)]));
        if (Has("(IMPORT FAILED)") || Has("(PRESTARTUP FAILED)") ||
            (Has("Cannot import ") && Has(" for custom nodes")))
        {
            var path = line;
            const string prefix = "Cannot import ";
            var begin = path.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            var index = path.IndexOf(" for custom nodes", StringComparison.OrdinalIgnoreCase);
            if (begin >= 0 && index > begin + prefix.Length)
            {
                path = path[(begin + prefix.Length)..index];
                if (path.EndsWith(" module", StringComparison.OrdinalIgnoreCase)) path = path[..^7];
            }
            var tail = Path.GetFileName(path.TrimEnd('\\', '/', ' '));
            var changed = failed.Count < 100 && failed.Add(tail);
            issues["NODE_IMPORT"] = new("NODE_IMPORT", "自定义节点加载失败",
                "先禁用第三方节点再启动。若核心正常，逐个排查失败节点的依赖和版本。", Remedy.SkipNodes,
                string.Join("、", failed.Take(12)).Truncate(350));
            return changed;
        }
        if (Has("缺少 CPU 推理程序") || Has("缺少完整的本地 Qwen 模型"))
            return Add("PROMPT_FILES", "提示词插件缺少本地推理组件",
                "停止实例后核对插件专用的推理程序和权重。原文直通且不翻译时可跳过。", Remedy.Plugins);
        if (Has("An error occurred while retrieving information for the"))
            return Add("NODE_INFO", "无法读取节点定义", "插件可能已导入，但节点无法注册。请核对插件自带的配置和运行资源。", Remedy.Plugins);
        if (Has("Could not get GPU utilization") || Has("Monitor of GPU is turning off"))
            return Add("GPU_MONITOR", "插件无法读取 GPU 利用率", "监控功能受限。可在停止实例后用深度检测单独验证 CUDA 计算。", Remedy.Logs);
        if (Has("WinError 10048") || Has("address already in use") || Has("error while attempting to bind") ||
            Has("only one usage of each socket") || Has("端口") && Has("已占用"))
            return Add("PORT", "本机端口被占用", "换用空闲端口，不会停止其他程序。", Remedy.Port);
        if (Has("CUDA out of memory") || Has("torch.OutOfMemoryError") || Has("CUDA error: out of memory") ||
            Has("Allocation on device") || Has("CUDA_ERROR_OUT_OF_MEMORY"))
            return Add("VRAM", "显存分配失败", "可先使用低显存模式并将 VAE 放在 CPU 上，也可以降低分辨率或批量。", Remedy.LowMemory);
        if (Has("not compiled with CUDA") || Has("no NVIDIA driver") || Has("no CUDA GPUs are available") ||
            Has("driver version is insufficient") || Has("driver on your system is too old") ||
            Has("CUDA driver initialization failed") || Has("no kernel image is available") ||
            Has("Found no NVIDIA driver") || Has("CUDA unavailable"))
            return Add("CUDA", "当前 CUDA 后端不可用", "先尝试 CPU 启动。检查驱动、显卡架构与 PyTorch 构建是否兼容。", Remedy.Cpu);
        if (Has("WinError 1455") || Has("MemoryError:") || Has("DefaultCPUAllocator: not enough memory"))
            return Add("RAM", "系统内存或分页空间不足", "关闭占用较高的程序，降低工作流规模，并检查系统盘空间。", Remedy.Storage);
        if (Has("DLL load failed") || Has("WinError 126") || Has("WinError 127") || Has("WinError 193") ||
            Has("WinError 1114") || Has("numpy.dtype size changed") || Has("numpy.core.multiarray failed to import") ||
            Has("operator torchvision::nms does not exist") || Has("couldn't load custom C++ ops"))
            return Add("BINARY", "本机库加载失败", "检查解释器位数、运行库和二进制包版本。可切回已验证环境或创建匹配的新环境。", Remedy.Runtime);
        if (Has("ModuleNotFoundError:") || Has("ImportError: No module named") || Has("ImportError: cannot import name") ||
            Has("PackageNotFoundError:") || Has("comfyui-frontend-package is not installed"))
            return Add("IMPORT", "模块缺失或导入接口不兼容", "核对当前核心和插件的依赖声明。不会直接按日志中的模块名安装软件。", Remedy.Dependencies);
        if (Has("database is locked") || Has("unable to open database file") || Has("database disk image is malformed"))
            return Add("DATABASE", "用户数据库无法打开", "关闭其他占用数据库的进程，或切换到独立用户目录。保留现有数据库。", Remedy.Isolate);
        if (Has("No space left on device") || Has("WinError 112") || Has("not enough space on the disk"))
            return Add("DISK", "磁盘空间不足", "检查实例、缓存和临时目录所在磁盘。清理前请核对所选文件。", Remedy.Storage);
        if (Has("PermissionError:") || Has("WinError 5]") || Has("Access is denied"))
            return Add("ACCESS", "目录访问被拒绝", "检查日志中的文件占用和写入权限，可选择可写的实例目录。", Remedy.Instance);
        if (Has("SafetensorError:") || Has("Error while deserializing header") || Has("invalid load key") ||
            Has("Value not in list:") && new[] { "ckpt_name", "unet_name", "vae_name", "clip_name", "lora_name",
                "control_net_name", "ipadapter_file", "model_name" }.Any(Has))
            return Add("MODEL", "模型文件或路径需要核对", "检查模型是否完整、目录是否已共享，以及工作流中的文件名。", Remedy.Models);
        if (Has("unrecognized arguments:") || Has("no such option:"))
            return Add("CLI", "核心不支持当前启动参数", "核对 CLI 参数，选择兼容版本或回滚到原核心。", Remedy.Core);
        if (Has("CERTIFICATE_VERIFY_FAILED") || Has("ProxyError:") || Has("Failed to establish a new connection") ||
            Has("Temporary failure in name resolution") || Has("getaddrinfo failed"))
            return Add("NETWORK", "网络连接或证书校验失败", "核对网络与系统时间。启动器代理仅用于管理任务，插件联网需另行配置。", Remedy.Downloads);
        if (Has("Cannot execute because node") || Has("The custom node may not be installed") || Has("missing_node_type"))
            return Add("NODE_MISSING", "工作流节点不可用", "检查插件是否安装或被禁用，并在运行日志核对节点类型。", Remedy.Plugins);
        if (Has("!!! Exception during processing !!!"))
            return Add("WORKFLOW", "工作流执行失败", "服务仍可能在线。查看报错节点、输入和后续异常，核对本次任务的历史状态。", Remedy.Logs);
        if (Has("FileNotFoundError:") || Has("can't open file"))
            return Add("FILE", "所需文件不存在", "根据日志检查入口文件、插件资源或工作流路径。", Remedy.Logs);
        if (Has("无法锁定实例目录"))
            return Add("LOCK", "实例正在被使用", "请先停止其他窗口的实例或等待管理任务结束。", Remedy.Instance);
        return false;
    }

    public void Finish(int code, bool stopped, bool ready)
    {
        if (stopped || (code == 0 && ready)) return;
        var title = ready ? "服务意外退出" : "服务就绪前退出";
        issues["EXIT"] = new("EXIT", title, "查看此次启动的错误。可先使用 CPU、禁用第三方节点和独立用户目录验证核心。",
            Remedy.Safe, $"退出码 {code}   ·   0x{code:X8}");
    }
}

internal static class DiagnosticText
{
    public static string Truncate(this string text, int length) => text.Length <= length ? text : text[..length] + "…";
}
