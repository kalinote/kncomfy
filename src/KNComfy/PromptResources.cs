using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace KNComfy;

// This plugin resolves both files relative to folder_paths.base_path, bypassing shared-models.yaml.
// Read declarations as text. Never run the plugin or trust executable paths from it.
internal sealed record PromptResources(string Runtime, string Model)
{
    internal const string Url = "https://github.com/ggml-org/llama.cpp/releases/download/b10909/llama-b10909-bin-win-cpu-x64.zip";
    internal const string ArchiveHash = "4d4e3341d94f729d343a8e67e4ab692032645122c99368b88e02868212e639a8";
    const string WeightHash = "79e28ecacf84e75b6056cf4059636d435aa9eb67795780f7b7dbc7d32a962741";
    const long WeightSize = 2707513696;
    const string Build = "llama.cpp-b10909-cpu";
    internal static readonly string[] Required = ["llama-server.exe", "llama-server-impl.dll", "llama.dll",
        "llama-common.dll", "ggml.dll", "ggml-base.dll", "ggml-cpu-x64.dll", "libomp.dll", "mtmd.dll"];

    internal static PromptResources? Locate(Bundle bundle)
    {
        var node = bundle.Nodes.FirstOrDefault(n => !n.Disabled &&
            n.Name.Equals("ComfyUI-Prompt-Clarifier", StringComparison.OrdinalIgnoreCase));
        if (node == null) return null;
        var script = Path.Combine(node.DirectoryPath, "model.py");
        if (!File.Exists(script) || new FileInfo(script).Length > 256 * 1024) return null;
        var text = File.ReadAllText(script);
        if (!text.Contains($"runtime/{Build}/llama-server.exe") || !text.Contains("models/prompt_clarifier") ||
            !text.Contains("MODEL_REVISION = 'c09cdbcdb1fefad6d335809d445621b5f5ba0c6e'")) return null;
        string Read(string key) => Regex.Match(text,
            "(?m)^" + key + """ *= *['"](Qwen[0-9a-zA-Z_.-]{1,120})['"] *\r?$""",
            RegexOptions.NonBacktracking).Groups[1].Value;
        string folder = Read("MODEL_DIRECTORY"), name = Read("MODEL_NAME");
        if (folder.Length == 0 || folder.EndsWith('.') || name != folder + "-Q4_K_M.gguf") return null;
        return new(Path.Combine(bundle.Core, "runtime", Build),
            Path.Combine(bundle.Core, "models", "prompt_clarifier", folder, name));
    }

    internal bool NeedModel => !File.Exists(Model);
    internal bool NeedRuntime => !Directory.Exists(Runtime);
    bool CompleteRuntime => Required.All(name => File.Exists(Path.Combine(Runtime, name)));

    internal Diagnosis Inspect()
    {
        var blocked = !NeedRuntime && !CompleteRuntime || !NeedModel && new FileInfo(Model).Length != WeightSize;
        var missing = blocked || NeedRuntime || NeedModel;
        return new("PROMPT_FILES", missing ? "提示词插件缺少本地推理组件" : "提示词插件本地资源",
            blocked ? "现有目录不完整或模型大小异常。请先备份并人工检查，启动器不会覆盖。" :
            missing ? "翻译和交互澄清需要插件固定路径下的组件。可从本机导入权重并下载已锁定的 CPU 程序。只使用原文且不翻译时可跳过。" :
            "程序文件和权重大小检查通过。未运行第三方程序。",
            blocked ? Remedy.Plugins : missing ? Remedy.PromptFiles : Remedy.None,
            $"CPU 运行库  ·  {(CompleteRuntime ? "已找到" : "缺失或不完整")}\n{Runtime}\n\nGGUF  ·  {(NeedModel ? "未找到" : "已找到")}\n{Model}", missing);
    }

    static void Ensure(string root, string target)
    {
        LocalFiles.Plain(root);
        var dir = root;
        foreach (string part in Path.GetRelativePath(root, target).Split(Path.DirectorySeparatorChar))
        {
            if (part is ".." or "." || Path.IsPathRooted(part)) throw new IOException("目标路径无效。");
            dir = Path.Combine(dir, part);
            Directory.CreateDirectory(dir);
            LocalFiles.Plain(dir);
        }
    }

    static async Task Extract(string archive, string folder, CancellationToken token)
    {
        using var input = File.OpenRead(archive);
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token)) != ArchiveHash)
            throw new IOException("推理程序 SHA-256 校验失败。");
        input.Position = 0;
        using var zip = new ZipArchive(input);
        Directory.CreateDirectory(folder);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.Name;
            if (entry.FullName != name || !(Required.Contains(name) ||
                name.StartsWith("ggml-cpu-") && name.EndsWith(".dll") || name.StartsWith("LICENSE"))) continue;
            entry.ExtractToFile(Path.Combine(folder, name));
        }
        if (!Required.All(n => File.Exists(Path.Combine(folder, n)))) throw new IOException("推理程序不完整。");
    }

    internal Task<string> InstallAsync(Bundle bundle, string profile, string? source,
        Action<string> progress, CancellationToken token) => Task.Run(async () =>
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        if (Locate(Bundle.Scan(bundle.Root)) != this || Inspect().Action != Remedy.PromptFiles)
            throw new IOException("插件或目标文件已变化，请重新检查。");
        bool model = NeedModel, cpu = NeedRuntime;
        string store = Path.Combine(bundle.Core, ".kncomfy");
        string job = Path.Combine(store, "prompt-" + Guid.NewGuid().ToString("N"));
        string staged = Path.Combine(job, "model.gguf"), files = Path.Combine(job, Build);
        Ensure(bundle.Core, job);
        try
        {
            if (model)
            {
                if (source == null || new FileInfo(source).Length != WeightSize)
                    throw new IOException("请选择此插件要求的完整 GGUF 文件。");
                progress("复制并校验本地权重…");
                using (var input = File.OpenRead(source))
                using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
                    await input.CopyToAsync(output, token);
            }
            if (!await WheelCache.Verified(model ? staged : Model, WeightHash, token))
                throw new IOException("GGUF 的 SHA-256 与已验证版本不符，保留现有文件。");
            if (cpu)
            {
                var cache = new WheelCache(Path.Combine(profile, "downloads"), progress);
                var path = await cache.FetchAsync(new Uri(Url), Path.GetFileName(Url), ArchiveHash, token);
                await Extract(path, files, token);
            }
            token.ThrowIfCancellationRequested();
            if (model) Ensure(bundle.Core, Path.GetDirectoryName(Model)!);
            if (cpu) Ensure(bundle.Core, Path.GetDirectoryName(Runtime)!);
            if (cpu) Directory.Move(files, Runtime);
            try { if (model) File.Move(staged, Model); }
            catch
            {
                if (cpu) Directory.Move(Runtime, files);
                throw;
            }
            return "已补齐本地推理组件。请重启验证提示词翻译。";
        }
        finally { LocalFiles.Discard(job); }
    }, token);
}
