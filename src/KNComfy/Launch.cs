using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KNComfy;

public record Options(int Port = 8188, int Memory = 0, bool CpuVae = false, bool AutoOpenBrowser = true)
{
    // Only a diagnostic session may opt in. Never inherit this from a saved profile.
    [JsonIgnore] public bool SafeMode { get; init; }
    public bool Valid => Port is >= 1 and <= 65535 && Memory is >= 0 and <= 4;
    public string Address => $"http://127.0.0.1:{Port}/";
    public string ModeLabel(CoreRelease? release) => SafeMode ? "安全启动  ·  CPU  ·  诊断用户目录" :
        release == null ? "加载插件  ·  默认用户目录" : "加载插件  ·  版本专属用户目录";
}

public sealed class ProfileStore(string home)
{
    public static string DefaultHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KNComfy");

    public string Folder(Bundle bundle) => Folder(bundle.Core);

    string Folder(string core)
    {
        var id = SHA256.HashData(Encoding.UTF8.GetBytes(core.ToUpperInvariant()));
        return Path.Combine(home, Convert.ToHexString(id)[..16]);
    }

    internal int SavedPort(string root) => Load(Bundle.Locate(root).Core, false).Port;

    public Options Load(Bundle bundle) => Load(bundle.Core, bundle.LegacyCpuVae);

    Options Load(string core, bool legacyCpuVae)
    {
        var file = Path.Combine(Folder(core), "settings.json");
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Options>(File.ReadAllText(file)) is { Valid: true } saved)
                return saved;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        return new(CpuVae: legacyCpuVae);
    }

    public void Save(Bundle bundle, Options options)
    {
        if (!options.Valid || options.SafeMode) throw new ArgumentOutOfRangeException(nameof(options));
        var dir = Directory.CreateDirectory(Folder(bundle)).FullName;
        var tmp = Path.Combine(dir, Guid.NewGuid() + ".tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(options));
        File.Move(tmp, Path.Combine(dir, "settings.json"), true);
    }
}

public static class Launch
{
    public static ProcessStartInfo Plan(Bundle bundle, Options options, string profile)
    {
        if (!options.Valid) throw new ArgumentOutOfRangeException(nameof(options));
        var target = new CoreManager(bundle, profile).Resolve();
        var runtime = new RuntimeManager(bundle, profile, target.Release).Active();
        return PlanFor(bundle, options, profile, target, runtime);
    }

    internal static ProcessStartInfo PlanFor(Bundle bundle, Options options, string profile, CoreTarget target,
        ManagedRuntime? runtime)
    {
        var info = new ProcessStartInfo(runtime?.Interpreter ?? bundle.Python)
        {
            WorkingDirectory = target.Directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // Avoid inherited launcher hooks, Python search paths, pip configuration, proxy credentials and API keys.
        info.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "SystemDrive", "ComSpec", "PATHEXT",
            "USERPROFILE", "USERNAME", "APPDATA", "LOCALAPPDATA", "ProgramData", "PUBLIC", "ProgramFiles",
            "ProgramFiles(x86)", "ProgramW6432", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "CUDA_PATH" })
            if (Environment.GetEnvironmentVariable(name) is string value) info.Environment[name] = value;

        var dir = Path.GetDirectoryName(info.FileName)!;
        var scripts = runtime?.Spec.Copied == true ? "" : ";" + Path.Combine(dir, "Scripts");
        info.Environment["PATH"] = string.Join(';', dir + scripts, Environment.SystemDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        info.Environment["TEMP"] = info.Environment["TMP"] = Path.Combine(profile, "runtime");
        info.Environment["PYTHONUTF8"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        info.Environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1";
        if (PluginManager.Git is { } git)
        {
            info.Environment["GIT_PYTHON_GIT_EXECUTABLE"] = git;
            info.Environment["PATH"] += ";" + Path.GetDirectoryName(git);
        }
        if (runtime != null)
        {
            info.Environment.Remove("CUDA_PATH");
            info.Environment["PIP_CONFIG_FILE"] = "NUL";
        }
        Layers.Apply(bundle, info, runtime, options.SafeMode);
        var args = info.ArgumentList;
        foreach (var arg in new[] { "-B", "-s", "-u", "main.py", "--listen", "127.0.0.1", "--port",
            options.Port.ToString(), "--disable-auto-launch", "--temp-directory", Path.Combine(profile, "runtime") })
            args.Add(arg);
        if (target.Release != null)
        {
            args.Add("--base-directory");
            args.Add(bundle.Core);
            var extra = Path.Combine(bundle.Core, "extra_model_paths.yaml");
            if (File.Exists(extra))
            {
                args.Add("--extra-model-paths-config");
                args.Add(extra);
            }
        }
        if (new ModelSharing(bundle, profile).Roots().Count > 0)
        {
            args.Add("--extra-model-paths-config");
            args.Add(ModelSharing.Config(profile));
        }
        if (options.SafeMode || target.Release != null)
        {
            args.Add("--user-directory");
            args.Add(options.SafeMode
                ? Path.Combine(profile, "runtime", "diagnostic-user", target.Release?.Sha ?? "default")
                : target.UserDirectory);
        }
        if (options.SafeMode) args.Add("--disable-all-custom-nodes");
        if (options.CpuVae) args.Add("--cpu-vae");
        if (runtime?.Spec.Build == "cpu" || runtime == null && bundle.Torch.EndsWith("+cpu")) args.Add("--cpu");
        else if (options.Memory != 0) args.Add(new[] { "", "--lowvram", "--novram", "--highvram", "--cpu" }[options.Memory]);
        return info;
    }

    public static string Preview(ProcessStartInfo info) =>
        string.Join(' ', info.ArgumentList.Prepend(info.FileName).Select(s => s.Contains(' ') ? $"\"{s}\"" : s));

    public static bool Available(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.ExclusiveAddressUse = true; listener.Start(); return true; }
        catch (SocketException) { return false; }
    }
}

// Own only the process started here. No lookup or termination by name/port.
public sealed class Session : IDisposable
{
    private readonly Process process = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int remainingStreams = 2;
    internal Task DrainAsync() => Task.WhenAny(drained.Task, Task.Delay(1200));
    private FileStream? profileLock;
    private bool started;
    public bool Running => started && !process.HasExited;
    public int ExitCode => process.ExitCode;
    public int Id => process.Id;
    internal string Command => Launch.Preview(process.StartInfo);

    public void Start(Bundle bundle, Options options, string profile, Action<string> log, CoreSelection? expected = null,
        string? expectedInterpreter = null)
    {
        if (started) throw new InvalidOperationException("请先结束当前会话。");
        if (!bundle.Ready) throw new FileNotFoundException("无法找到 Python 或 main.py，请重新选择目录。");
        if (!Launch.Available(options.Port)) throw new IOException($"本机端口 {options.Port} 已占用或不可用，请更换端口。");
        Directory.CreateDirectory(Path.Combine(profile, "runtime"));
        // ComfyUI cleans its temp directory on startup. Two instances must never share it.
        try
        {
            profileLock = File.Open(Path.Combine(profile, "session.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException("无法锁定实例目录，请检查其他 KNComfy 窗口是否已启动此实例。", ex);
        }
        if (expected != null && new CoreManager(bundle, profile).Read().Active != expected.Active)
            throw new IOException("其他窗口已更改核心版本。请重新扫描并核对启动设置。");
        process.StartInfo = Launch.Plan(bundle, options, profile);
        if (expectedInterpreter != null && !process.StartInfo.FileName.Equals(expectedInterpreter, StringComparison.OrdinalIgnoreCase))
            throw new IOException("其他窗口已更改 Python 环境，请重新扫描。");
        var args = process.StartInfo.ArgumentList;
        var user = args.IndexOf("--user-directory");
        if (user >= 0) Directory.CreateDirectory(args[user + 1]);
        void Output(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != null) log(e.Data);
            else if (Interlocked.Decrement(ref remainingStreams) == 0) drained.TrySetResult();
        }
        process.OutputDataReceived += Output;
        process.ErrorDataReceived += Output;
        started = process.Start();
        if (!started) throw new InvalidOperationException("无法创建 Python 进程。");
        try { process.BeginOutputReadLine(); process.BeginErrorReadLine(); }
        catch { Stop(); throw; }
    }

    public void Stop()
    {
        if (!Running) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (!Running) { }
    }

    public void Dispose()
    {
        process.Dispose();
        profileLock?.Dispose();
    }
}
