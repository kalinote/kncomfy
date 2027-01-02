using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KNComfy;

public sealed record CoreRelease(string Tag, string Sha)
{
    [JsonIgnore] public bool Valid => Tag != null && Sha != null &&
        Regex.IsMatch(Tag, @"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") &&
        Regex.IsMatch(Sha, @"\A[0-9a-f]{40}\z");
    [JsonIgnore] public string Short => Sha[..10];
    [JsonIgnore] public Version Number => Version.Parse(Tag[1..]);
    public override string ToString() => $"{Tag}    ·    {Short}";
}

public sealed record CoreSelection(CoreRelease? Active, List<CoreRelease?> History);
public sealed record CoreTarget(string Directory, CoreRelease? Release, string UserDirectory);

public sealed class CoreManager(Bundle bundle, string profile)
{
    public const string Upstream = "https://github.com/Comfy-Org/ComfyUI.git";
    string Storage => Path.Combine(profile, "cores");
    string StateFile => Path.Combine(profile, "core-selection.json");
    string Location(CoreRelease release) => Path.Combine(Storage, release.Sha);
    public string Original => $"当前安装目录  ·  {bundle.Version}";

    public static List<CoreRelease> ParseTags(string refs)
    {
        var tags = new Dictionary<string, CoreRelease>();
        foreach (var line in refs.Split('\n'))
        {
            var pair = line.Trim().Split('\t');
            if (pair.Length != 2 || !pair[1].StartsWith("refs/tags/", StringComparison.Ordinal)) continue;
            var tag = pair[1][10..];
            var peeled = tag.EndsWith("^{}", StringComparison.Ordinal);
            if (peeled) tag = tag[..^3];
            var release = new CoreRelease(tag, pair[0]);
            if (release.Valid && (peeled || !tags.ContainsKey(tag))) tags[tag] = release;
        }
        return tags.Values.OrderByDescending(x => x.Number).ToList();
    }

    public static Task<List<CoreRelease>> FetchAsync(CancellationToken token) => Task.Run(() =>
    {
        var refs = PluginManager.Run(Path.GetDirectoryName(PluginManager.Git ??
            throw new IOException("未找到 Git for Windows。"))!, token, "ls-remote", "--tags", Upstream);
        var releases = ParseTags(refs);
        if (releases.Count == 0) throw new IOException("未获取到有效的 ComfyUI 正式版本。");
        return releases;
    }, token);

    public CoreSelection Read()
    {
        if (!File.Exists(StateFile)) return new(null, []);
        try
        {
            var state = JsonSerializer.Deserialize<CoreSelection>(File.ReadAllText(StateFile));
            if (state is { History: not null } && state.Active is not { Valid: false } &&
                state.History.Count <= 30 && state.History.All(r => r is not { Valid: false })) return state;
        }
        catch (JsonException) { }
        throw new IOException("版本选择记录无效，请在「核心版本」切回安装目录中的核心。");
    }

    void Save(CoreSelection selection)
    {
        Directory.CreateDirectory(profile);
        var tmp = Path.Combine(profile, Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(selection));
        File.Move(tmp, StateFile, true);
    }

    static void CheckFiles(string folder, CoreRelease release)
    {
        var marker = Path.Combine(folder, ".git", "kncomfy-release");
        if (!release.Valid || !File.Exists(marker) || File.ReadAllText(marker).Trim() != release.Tag ||
            !File.Exists(Path.Combine(folder, "main.py")) ||
            !File.Exists(Path.Combine(folder, ".git", "HEAD")) ||
            File.ReadAllText(Path.Combine(folder, ".git", "HEAD")).Trim() != release.Sha)
            throw new IOException("独立版本缺失或提交不符，请回滚或切回安装目录中的核心。");
        var cli = Path.Combine(folder, "comfy", "cli_args.py");
        string[] flags = ["--base-directory", "--temp-directory", "--user-directory",
            "--disable-all-custom-nodes", "--disable-auto-launch"];
        var source = File.Exists(cli) ? File.ReadAllText(cli) : "";
        if (flags.Any(flag => !source.Contains(flag, StringComparison.Ordinal)))
            throw new IOException("该版本缺少目录隔离或安全启动参数，不进行切换。");
    }

    public CoreTarget Resolve()
    {
        var active = Read().Active;
        if (active == null) return new(bundle.Core, null, Path.Combine(bundle.Core, "user"));
        CheckFiles(Location(active), active);
        return new(Location(active), active, Path.Combine(profile, "users", active.Sha));
    }

    public List<CoreRelease> Installed()
    {
        List<CoreRelease> list = [];
        if (!Directory.Exists(Storage)) return list;
        foreach (var path in Directory.EnumerateDirectories(Storage))
        {
            var marker = Path.Combine(path, ".git", "kncomfy-release");
            if (!File.Exists(marker)) continue;
            var item = new CoreRelease(File.ReadAllText(marker).Trim(), Path.GetFileName(path));
            if (item.Valid) list.Add(item);
        }
        return list.OrderByDescending(x => x.Number).ToList();
    }

    public bool IsInstalled(CoreRelease release) => release.Valid &&
        File.Exists(Path.Combine(Location(release), ".git", "kncomfy-release"));

    internal static void Clone(string stage, CoreRelease release, CancellationToken token)
    {
        if (!release.Valid) throw new ArgumentException("版本格式无效。");
        PluginManager.Run(Path.GetDirectoryName(stage)!, token, "clone", "--depth", "1", "--single-branch", "--no-checkout",
            "--no-recurse-submodules", "--branch", release.Tag, "--", Upstream, stage);
        var remote = PluginManager.Run(stage, token, "rev-parse", "HEAD").Trim();
        if (remote != release.Sha) throw new IOException("标签提交已变化，已停止。请重新获取版本。");
        PluginManager.Run(stage, token, "checkout", "--detach", release.Sha);
        File.WriteAllText(Path.Combine(stage, ".git", "kncomfy-release"), release.Tag);
        CheckFiles(stage, release);
    }

    void Download(CoreRelease release, CancellationToken token)
    {
        Directory.CreateDirectory(Storage);
        var stage = Path.Combine(Storage, "staging-" + Guid.NewGuid().ToString("N"));
        try
        {
            Clone(stage, release, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(stage, Location(release));
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                try
                {
                    foreach (var file in Directory.EnumerateFiles(stage, "*", new EnumerationOptions
                        { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                        File.SetAttributes(file, FileAttributes.Normal);
                    Directory.Delete(stage, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public Task<string> SwitchAsync(CoreRelease release, CancellationToken token, bool updateOnly = false) =>
        Task.Run(() =>
        {
            if (!release.Valid) throw new ArgumentException("版本格式无效。");
            using var guard = new PluginManager(bundle, profile).Acquire();
            var before = Read();
            if (updateOnly)
            {
                var current = before.Active?.Number;
                if (current == null && Version.TryParse(bundle.Version, out var original)) current = original;
                if (current == null) throw new IOException("无法识别当前版本，请手动选择目标版本。");
                if (release.Number <= current) return "当前版本已是最新或更高，未改动。";
            }
            if (!Directory.Exists(Location(release))) Download(release, token);
            CheckFiles(Location(release), release);
            if (before.Active == release) return "已在使用该版本。";
            token.ThrowIfCancellationRequested();
            Save(new(release, before.History.Prepend(before.Active).Take(30).ToList()));
            return $"已选择 {release.Tag}，下次启动生效。";
        }, token);

    public void Rollback()
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        var state = Read();
        if (state.History.Count == 0) throw new IOException("暂无可回滚的版本。");
        var previous = state.History[0];
        if (previous != null) CheckFiles(Location(previous), previous);
        Save(new(previous, state.History.Skip(1).ToList()));
    }

    public void UseOriginal()
    {
        using var guard = new PluginManager(bundle, profile).Acquire();
        CoreSelection state;
        try { state = Read(); }
        catch (IOException) { Save(new(null, [])); return; }
        if (state.Active != null) Save(new(null, state.History.Prepend(state.Active).Take(30).ToList()));
    }
}
