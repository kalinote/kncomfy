using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace KNComfy;

public sealed record RuntimeSpec(string Python, string Torch, string Build)
{
    public bool Copied { get; init; }
    internal bool Recognized => Valid || (Copied && Python != null && Torch != null && Build != null &&
        Version.TryParse(Python, out var py) && py.Major == 3 && Version.TryParse(Torch, out _) &&
        System.Text.RegularExpressions.Regex.IsMatch(Build, @"\A(cpu|cu[0-9]{3})\z"));
    internal static readonly Dictionary<string, string> Packages = new()
    {
        ["3.12.10"] = "0EB85C2DFCCCCF1B17352DE4C397F69194035B7D37149EACC16F1147D93DE3B8",
        ["3.13.17"] = "DCE409744B088F94C6E37BA41F8100C384C27E029E843237364C602D30D475E5",
        ["3.11.9"] = "9283876D58C017E0E846F95B490DA3BCA0FC0A6EE1134B2870677CFB7EEC3C67"
    };
    internal static readonly Dictionary<string, string> Vision = new()
        { ["2.11.0"] = "0.26.0", ["2.10.0"] = "0.25.0" };
    internal static readonly Dictionary<string, string> Builds = new()
        { ["cu130"] = "CUDA 13.0", ["cu128"] = "CUDA 12.8", ["cu126"] = "CUDA 12.6", ["cpu"] = "CPU" };
    public bool Valid => Python != null && Torch != null && Build != null &&
        Packages.ContainsKey(Python) && Vision.ContainsKey(Torch) && Builds.ContainsKey(Build);
    public override string ToString() => $"Python {Python}   ·   PyTorch {Torch}   ·   {Builds.GetValueOrDefault(Build, Build)}";
}

internal sealed class RuntimeInstaller(string profile, Action<string> report)
{
    static readonly string[] Pip = ["-m", "pip", "--isolated", "--disable-pip-version-check", "--no-input",
        "--no-cache-dir", "--timeout", "120"];

    internal static async Task<string> Run(string exe, string cwd, CancellationToken ct, params string[] args)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "SystemDrive", "ComSpec", "PATHEXT", "ProgramData",
            "ProgramFiles", "USERNAME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS" })
            if (Environment.GetEnvironmentVariable(key) is string value) info.Environment[key] = value;
        info.Environment["PATH"] = Path.GetDirectoryName(exe) + ";" + Environment.SystemDirectory;
        info.Environment["TEMP"] = info.Environment["TMP"] = cwd;
        info.Environment["TORCHINDUCTOR_CACHE_DIR"] = Path.Combine(cwd, "inductor");
        info.Environment["PIP_CONFIG_FILE"] = "NUL";
        info.Environment["NO_ALBUMENTATIONS_UPDATE"] = "1";
        info.Environment["HF_HUB_OFFLINE"] = "1";
        var network = Path.GetFileName(exe) == "uv.exe" ? "uv  ·  解析核心依赖" :
            args.Contains("versions") ? "PyPI  ·  查询包版本" : args.Contains("--dry-run") ? "pip  ·  预览包依赖" : null;
        using var activity = network == null ? null : new DownloadActivity(network);
        if (network != null) DownloadSettings.Read().Configure(info);
        if (Path.GetFileName(exe) != "uv.exe")
            foreach (string arg in new[] { "-I", "-B", "-X", "utf8" }) info.ArgumentList.Add(arg);
        foreach (string arg in args) info.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("无法启动 Python。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
            throw;
        }
        var stdout = await output;
        var stderr = await error;
        if (process.ExitCode != 0)
        {
            string message = (stdout + "\n" + stderr).Trim();
            throw new IOException(message.Length == 0 ? $"Python 退出码 {process.ExitCode}" :
                message[^Math.Min(1600, message.Length)..]);
        }
        return stdout.Trim();
    }

    public async Task Install(string root, string core, RuntimeSpec spec, CancellationToken ct,
        Func<string, string>? placePython = null)
    {
        if (!spec.Valid) throw new IOException("不支持的版本组合。");
        var req = Path.Combine(core, "requirements.txt");
        if (!File.Exists(req)) throw new IOException("当前核心缺少 requirements.txt。");
        var lines = Layers.Requirements(new NodeInfo("ComfyUI", core, "", ""));
        var downloads = Path.Combine(profile, "downloads");
        var cache = new WheelCache(downloads, report);
        var name = $"python.{spec.Python}.nupkg";
        report("下载并校验 CPython " + spec.Python);
        var zip = await cache.FetchAsync(new($"https://api.nuget.org/v3-flatcontainer/python/{spec.Python}/{name}"),
            name, RuntimeSpec.Packages[spec.Python], ct);
        ZipFile.ExtractToDirectory(zip, root);
        var tools = Path.Combine(root, "tools");
        var exe = Path.Combine(placePython?.Invoke(tools) ?? tools, "python.exe");
        var job = Directory.CreateDirectory(Path.Combine(root, "setup")).FullName;
        report("初始化独立 Python 和 pip");
        await Run(exe, job, ct, "-m", "ensurepip", "--default-pip");
        var uvWheel = await cache.FetchAsync(new("https://files.pythonhosted.org/packages/bf/58/06a44d31faa6c149eb8ff52b5f8788a1a7ab49a99600d648c49c96d0f53d/uv-0.14.0-py3-none-win_amd64.whl"),
            "uv-0.14.0-py3-none-win_amd64.whl", "bf2aa77b0798ddc74520593c4a89f37deca603761eec08a792587a934f42ecb3", ct);
        var uv = Path.Combine(job, "uv.exe");
        using (var archive = ZipFile.OpenRead(uvWheel))
            archive.Entries.Single(e => e.Name == "uv.exe").ExtractToFile(uv);
        var requirements = Path.Combine(job, "requirements.in");
        string[] pins = [$"torch=={spec.Torch}+{spec.Build}", $"torchvision=={RuntimeSpec.Vision[spec.Torch]}+{spec.Build}",
            $"torchaudio=={spec.Torch}+{spec.Build}"];
        await File.WriteAllLinesAsync(requirements, lines.Concat(pins), ct);
        report("解析核心依赖与版本约束  ·  PyPI + PyTorch");
        await Run(uv, job, ct, "pip", "compile", "requirements.in", "--no-config", "--no-cache", "--python", exe,
            "--no-python-downloads", "--format", "pylock.toml", "--default-index", "https://pypi.org/simple",
            "--torch-backend", spec.Build, "--no-build", "--no-progress", "--output-file", "pylock.toml", "--quiet");
        var resolved = await Run(exe, job, ct, "-c", """
            import json, tomllib, urllib.parse
            from pip._vendor.packaging import tags, markers, utils
            priority = {t:i for i,t in enumerate(tags.sys_tags())}
            selected = []
            for p in tomllib.load(open("pylock.toml","rb"))["packages"]:
                if "marker" in p and not markers.Marker(p["marker"]).evaluate(): continue
                choices = []
                for w in p.get("wheels", []):
                    name = urllib.parse.unquote(urllib.parse.urlsplit(w["url"]).path.split("/")[-1])
                    package, version, _, supported = utils.parse_wheel_filename(name)
                    if package != utils.canonicalize_name(p["name"]) or str(version) != p["version"]: continue
                    ranks = [priority[t] for t in supported if t in priority]
                    if ranks: choices.append((min(ranks), w))
                if not choices: raise ValueError("No compatible wheel for "+p["name"])
                w = min(choices, key=lambda x:x[0])[1]
                selected.append([p["name"],w["url"],w["hashes"]["sha256"],w.get("size",0)])
            print(json.dumps(selected))
            """);
        using var json = JsonDocument.Parse(resolved);
        var packages = json.RootElement.EnumerateArray().Select(item =>
        {
            var package = item[0].GetString()!;
            var url = new Uri(item[1].GetString()!);
            var hash = item[2].GetString()!;
            var torch = package is "torch" or "torchvision" or "torchaudio";
            var allowed = torch ? (url.Host is "download.pytorch.org" or "download-r2.pytorch.org") &&
                url.AbsolutePath.StartsWith($"/whl/{spec.Build}/", StringComparison.Ordinal) : url.Host == "files.pythonhosted.org";
            if (url.Scheme != "https" || !allowed || !url.IsDefaultPort || url.UserInfo != "" || url.Query != "" ||
                url.Fragment != "" || !url.AbsolutePath.EndsWith(".whl"))
                throw new IOException("不支持的 wheel 来源 " + package);
            return new { Url = url, Name = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath)),
                Hash = hash, Size = torch ? long.MaxValue : item[3].GetInt64() };
        }).OrderByDescending(p => p.Size).ToArray();

        var wheels = new List<string>();

        int done = 0;
        var quiet = new WheelCache(downloads, _ => { });
        await Parallel.ForEachAsync(packages, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (package, token) =>
            {
                var downloader = package.Size > 30_000_000 ? cache : quiet;
                var file = await downloader.FetchAsync(package.Url, package.Name, package.Hash, token);
                lock (wheels)
                {
                    wheels.Add(file);
                    report($"校验核心依赖  ·  {++done} / {packages.Length}  ·  {package.Name.Split('-')[0]}");
                }
            });
        report("从已校验的 wheel 安装到独立目录");
        var local = Path.Combine(job, "local.txt");
        await File.WriteAllLinesAsync(local, wheels.Select(path => new Uri(path).AbsoluteUri), ct);
        await Run(exe, job, ct, [.. Pip, "install", "--no-index", "--no-deps", "--no-compile", "-r", local]);
        report("检查依赖、PyTorch 导入与设备计算");
        await Run(exe, job, ct, [.. Pip, "check"]);
        var probe = await Run(exe, job, ct, "-c", """
            import sys, torch, torchvision, torchaudio
            assert sys.version.split()[0] == sys.argv[1], sys.version
            assert torch.__version__ == sys.argv[2], torch.__version__
            backend = "cu" + torch.version.cuda.replace(".", "") if torch.version.cuda else "cpu"
            assert backend == sys.argv[3], backend
            device = "cpu" if backend == "cpu" else "cuda"
            assert torch.ones(2, device=device).sum().item() == 2
            print(torch.cuda.get_device_name(0) if device == "cuda" else "CPU")
            """, spec.Python, spec.Torch + "+" + spec.Build, spec.Build);
        report("验证通过  ·  " + probe);
        Directory.Delete(job, true);
    }
}
