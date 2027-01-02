using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace KNComfy;

public sealed record NodeBackup(string Path, string Name, DateTime Time, string Action)
{
    public string Label => $"{Time:yyyy-MM-dd HH:mm:ss}   {Name}  ·  {Action}";
}

public sealed partial class PluginManager(Bundle bundle, string profile)
{
    private string Nodes => Path.Combine(bundle.Core, "custom_nodes");
    private string Store => Path.Combine(bundle.Core, ".kncomfy");
    private string History => Path.Combine(Store, "backups");
    public static string? Git => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe")
    }.FirstOrDefault(File.Exists);

    public static string? Origin(string dir)
    {
        var path = Path.Combine(dir, ".git", "config");
        if (!File.Exists(path) || new FileInfo(path).Length > 262144) return null;
        bool origin = false;
        foreach (var line in File.ReadLines(path).Select(x => x.Trim()))
        {
            if (line.StartsWith('[')) origin = line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (origin && pair.Length == 2 && pair[0].Equals("url", StringComparison.OrdinalIgnoreCase))
                return pair[1];
        }
        return null;
    }

    internal static string Canonical(string repo)
    {
        repo = repo.TrimEnd('/');
        return repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;
    }

    public static string NameFromUrl(string url)
    {
        var match = Regex.Match(url, @"\Ahttps://(?:github\.com|gitlab\.com|gitee\.com|jihulab\.com)/[a-zA-Z0-9_.-]+/([a-zA-Z0-9_.-]+)/?\z", RegexOptions.IgnoreCase);
        if (!match.Success || url.Contains("/../") || url.Contains("/./"))
            throw new ArgumentException("请输入公开仓库的 HTTPS 地址，例如 https://github.com/作者/仓库名。");
        var name = match.Groups[1].Value;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return ValidateName(name);
    }

    static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name[0] == '.' || name.EndsWith('.') || name != name.Trim() ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 || name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(name, @"^(?:CON|PRN|AUX|NUL|COM\d|LPT\d|__pycache__)(?:\.|$)", RegexOptions.IgnoreCase))
            throw new ArgumentException("节点目录名称无效。");
        return name;
    }

    static void NoLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("为保护链接指向的文件，不管理符号链接或目录联接。");
    }

    static string Child(string parent, string name)
    {
        var path = Path.GetFullPath(Path.Combine(parent, name));
        if (!string.Equals(Path.GetDirectoryName(path), parent, StringComparison.OrdinalIgnoreCase))
            throw new IOException("路径超出管理目录。");
        NoLink(path);
        return path;
    }

    public FileStream Acquire()
    {
        if (!bundle.Ready) throw new IOException("请先选择有效的整合包。");
        NoLink(Nodes);
        NoLink(Store);
        NoLink(History);
        NoLink(Path.Combine(bundle.Root, ".kncomfy"));
        NoLink(Path.Combine(bundle.Root, ".kncomfy", "libraries"));
        Directory.CreateDirectory(profile);
        try { return File.Open(Path.Combine(profile, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("请停止本整合包的实例，等其他操作完成后再试。", ex); }
    }

    string Existing(NodeInfo node)
    {
        var dir = Child(Nodes, Path.GetFileName(node.DirectoryPath));
        if (!dir.Equals(node.DirectoryPath, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(dir))
            throw new IOException("节点路径已失效，请重新扫描。");
        ValidateName(node.Name);
        return dir;
    }

    string Destination(string name, bool disabled) => Child(Nodes, ValidateName(name) + (disabled ? ".disabled" : ""));

    public void Toggle(NodeInfo node)
    {
        using var guard = Acquire();
        Directory.Move(Existing(node), Destination(node.Name, !node.Disabled));
    }

    public void Remove(NodeInfo node)
    {
        using var guard = Acquire();
        Archive(Existing(node), "卸载");
    }

    string Archive(string current, string reason)
    {
        var slot = Path.Combine(History, $"{DateTime.UtcNow.Ticks}-{reason}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(slot);
        var target = Path.Combine(slot, Path.GetFileName(current));
        Directory.Move(current, target);
        return target;
    }

    public List<NodeBackup> Backups()
    {
        NoLink(Store);
        NoLink(History);
        if (!Directory.Exists(History)) return [];
        var result = new List<NodeBackup>();
        foreach (var slot in Directory.EnumerateDirectories(History))
        {
            NoLink(slot);
            var parts = Path.GetFileName(slot).Split('-');
            if (parts.Length != 3 || !long.TryParse(parts[0], out var ticks) ||
                ticks < 0 || ticks > DateTime.MaxValue.Ticks || !Guid.TryParseExact(parts[2], "N", out _)) continue;
            foreach (var dir in Directory.EnumerateDirectories(slot))
            {
                NoLink(dir);
                result.Add(new(dir, Path.GetFileName(dir), new DateTime(ticks, DateTimeKind.Utc).ToLocalTime(), parts[1]));
            }
        }
        return result.OrderByDescending(item => item.Time).ToList();
    }

    public void Restore(NodeBackup item)
    {
        using var guard = Acquire();
        if (!Backups().Contains(item)) throw new IOException("备份已变化，请刷新列表。");
        var name = NodeInfo.BaseName(item.Name);
        var enabled = Destination(name, false);
        var disabled = Destination(name, true);
        if (Directory.Exists(enabled) && Directory.Exists(disabled)) throw new IOException("存在两个同名节点，请先处理冲突。");
        Directory.CreateDirectory(Nodes);
        Swap(item.Path, Child(Nodes, item.Name), Directory.Exists(enabled) ? enabled : disabled, "还原前");
    }

    void Swap(string staged, string target, string current, string reason)
    {
        var old = Directory.Exists(current) ? Archive(current, reason) : null;
        try { Directory.Move(staged, target); }
        catch
        {
            if (old != null && !Directory.Exists(current)) Directory.Move(old, current);
            throw;
        }
    }

    // Work only in a fresh clone. Never run Git in an installed plugin's own .git directory.
    internal static string Run(string dir, CancellationToken cancel, params string[] args)
    {
        var origin = args.FirstOrDefault(a => a.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (origin == null || args[0] is not ("clone" or "ls-remote")) return RunOnce(dir, cancel, null, args);
        var settings = DownloadSettings.Read();
        using var activity = new DownloadActivity("Git  ·  " + (args[0] == "clone" ? "克隆 " : "读取版本 ") + new Uri(origin).Host);
        for (int attempt = 0; ; attempt++)
            try { return RunOnce(dir, cancel, settings, args); }
            catch (IOException) when (attempt < settings.Retries && (args[0] != "clone" || !Path.Exists(args[^1])))
            {
                activity.Retry(attempt + 1);
                Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancel).GetAwaiter().GetResult();
            }
    }

    static string RunOnce(string dir, CancellationToken cancel, DownloadSettings? settings, string[] args)
    {
        var info = new ProcessStartInfo(Git ?? throw new IOException("请先安装 Git for Windows。"))
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_ALLOW_PROTOCOL"] = "https:file";
        settings?.Configure(info);
        foreach (var a in new[] { "-c", "core.hooksPath=NUL", "-c", "core.autocrlf=true",
            "-c", "core.longpaths=true", "-c", "credential.helper=", "-c", "http.sslVerify=true" }.Concat(args))
            info.ArgumentList.Add(a);
        cancel.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("Git 启动失败。");
        using var registration = cancel.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (InvalidOperationException) { }
        });
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        cancel.ThrowIfCancellationRequested();
        var error = stderr.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new IOException(error.Length == 0 ? "无法快进更新，可能有本地修改、分支分叉或上游历史不完整。" : error[..Math.Min(600, error.Length)]);
        return stdout.GetAwaiter().GetResult();
    }

    public Task<string> InstallAsync(string url, CancellationToken token, bool dependencies = false) =>
        Stage(url, NameFromUrl(url), null, token, dependencies);

    public Task<string> InstallLocalAsync(string directory, CancellationToken token)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        CheckLocal(path);
        return Stage(path, ValidateName(Path.GetFileName(path)), null, token);
    }

    static void CheckLocal(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || !Directory.Exists(Path.Combine(path, ".git")))
            throw new ArgumentException("请选择本地 Git 仓库的根目录。");
        NoLink(path);
        NoLink(Path.Combine(path, ".git"));
    }

    public Task<string> UpdateAsync(NodeInfo node, CancellationToken token)
    {
        var path = Existing(node);
        NoLink(Path.Combine(path, ".git"));
        if (!Directory.Exists(Path.Combine(path, ".git")) ||
            new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "rebase-merge", "rebase-apply", "index.lock" }
                .Any(name => Path.Exists(Path.Combine(path, ".git", name))))
            throw new IOException("当前 Git 操作尚未完成或为独立工作树，无法安全更新。");
        var origin = Origin(path) ?? throw new IOException("缺少 Git origin，无法更新本地节点。");
        if (Path.IsPathFullyQualified(origin)) CheckLocal(origin);
        else NameFromUrl(origin);
        return Stage(origin, node.Name, node, token);
    }

    Task<string> Stage(string source, string name, NodeInfo? installed, CancellationToken token, bool dependencies = false) => Task.Run(async () =>
    {
        using var guard = Acquire();
        var target = Destination(name, installed?.Disabled ?? false);
        if (installed == null && (Directory.Exists(target) || Directory.Exists(Destination(name, true))))
            throw new IOException("同名节点已存在（含禁用项）。");
        if (installed == null && !Path.IsPathFullyQualified(source) && Directory.Exists(Nodes) &&
            Directory.EnumerateDirectories(Nodes).Any(path => Origin(path) is { } url &&
                Canonical(url).Equals(Canonical(source), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("该仓库已安装，请重新扫描节点。");
        if (installed != null && Existing(installed) != target) throw new IOException("请重新扫描节点。");
        var stage = Path.Combine(Store, "stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Store);
        string? branch = null;
        if (installed != null)
        {
            var head = File.ReadAllText(Path.Combine(target, ".git", "HEAD")).Trim();
            if (!head.StartsWith("ref: refs/heads/", StringComparison.Ordinal))
                throw new IOException("当前为固定版本或游离 HEAD，请保留该版本或先切回分支。");
            branch = head["ref: refs/heads/".Length..];
            if (!Regex.IsMatch(branch, @"^[\w][\w./-]*$") || branch.Contains(".."))
                throw new IOException("分支名不受支持。");
        }
        string GitInStage(params string[] args) => Run(stage, token, args).TrimEnd('\r','\n');
        try
        {
            List<string> clone = ["clone", "--no-local", "--no-recurse-submodules"];
            if (branch != null) clone.AddRange(["--branch", branch]);
            clone.AddRange(["--", source, stage]);
            Run(Store, token, clone.ToArray());
            if (!File.Exists(Path.Combine(stage, "__init__.py"))) throw new IOException("仓库根目录没有 __init__.py，不是可加载的目录节点。");
            var revision = GitInStage("rev-parse", "HEAD");
            if (branch != null)
            {
                var old = ReadRevision(target, branch);
                if (old == revision) return $"已是最新版本  ·  {revision[..8]}";
                GitInStage("merge-base", "--is-ancestor", old, revision);
                GitInStage("read-tree", old);
                GitInStage("--work-tree=" + target, "diff", "--quiet", "--no-ext-diff", old, "--");
                var extra = GitInStage("--work-tree=" + target, "ls-files", "--others", "-z");
                GitInStage("read-tree", revision);
                foreach (var file in extra.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    token.ThrowIfCancellationRequested();
                    if (file.Split('/').Any(part => part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("存在嵌套仓库或特殊目录，请手动核对。");
                    var from = target;
                    var to = stage;
                    foreach (var part in file.Split('/'))
                    {
                        from = Child(from, part);
                        to = Child(to, part);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, false);
                }
                if (old != ReadRevision(target, branch)) throw new IOException("更新期间版本发生变化。");
            }
            string packages = "";
            if (dependencies && File.Exists(Path.Combine(stage, "requirements.txt")))
            {
                var candidate = new NodeInfo(name, stage, new Uri(source).Host, "requirements.txt");
                packages = "  ·  " + await Layers.InstallLockedAsync(bundle, candidate, profile, token);
            }
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Nodes);
            if (installed == null) Directory.Move(stage, target);
            else Swap(stage, target, target, "更新前");
            return $"{(installed == null ? "安装" : "更新")}成功  ·  {revision[..8]}{packages}";
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(stage, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(stage, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }, token);

    static string ReadRevision(string path, string branch)
    {
        var git = Path.Combine(path, ".git");
        var reference = "refs/heads/" + branch;
        if (File.ReadAllText(Path.Combine(git, "HEAD")).Trim() != "ref: " + reference)
            throw new IOException("更新期间分支已变化。");
        var loose = Path.Combine(git, reference);
        var packed = Path.Combine(git, "packed-refs");
        var sha = File.Exists(loose) ? File.ReadAllText(loose).Trim()
            : File.Exists(packed) ? File.ReadLines(packed).FirstOrDefault(line => line.EndsWith(" " + reference, StringComparison.Ordinal))?.Split(' ')[0] : null;
        if (sha == null || !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z")) throw new IOException("无法读取当前提交。");
        return sha;
    }
}
