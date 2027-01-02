using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

// Operations delegated to Git and package resolvers cannot be resumed as HTTP files.
internal sealed class DownloadActivity : IDisposable
{
    static readonly ConcurrentDictionary<DownloadActivity, string> Active = new();
    readonly string label;
    public DownloadActivity(string label) => Active[this] = this.label = label;
    public static string Summary => string.Join("   /   ", Active.Values);
    public void Retry(int n) => Active[this] = $"{label}  ·  重试 {n}";
    public void Dispose() => Active.TryRemove(this, out _);
}

public enum TransferState { Downloading, Checking, Waiting, Paused, Failed, Complete, Missing }

public sealed record DownloadTask(string Name, string Url, string Sha, TransferState State, DateTime Time,
    long Bytes = 0, long Total = 0, int Retries = 0, string Host = "", string Note = "")
{
    public string Status => State switch
    {
        TransferState.Downloading => "下载中", TransferState.Checking => "校验中", TransferState.Waiting => "待重试",
        TransferState.Paused => "已暂停", TransferState.Failed => "失败", TransferState.Complete => "已校验", _ => "缓存已清理"
    };
    public string Color => State == TransferState.Failed ? "#FFBCAC" :
        State is TransferState.Paused or TransferState.Missing ? "#A2B1BD" : "#6DE5C0";
    public double Percent => Total > 0 ? Math.Clamp(100d * Bytes / Total, 0, 100) : 0;
    public string Progress => Total > 0 ? $"{Percent:N0}%   ·   {StorageEntry.Format(Bytes)} / {StorageEntry.Format(Total)}" :
        StorageEntry.Format(Bytes);
    public string Description => $"{Host}   ·   {Progress}   ·   重试 {Retries} 次";
    public bool Pending => State is TransferState.Paused or TransferState.Failed;

    public static DownloadTask FromUrl(string address, string hash)
    {
        if (address == null || hash == null || !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
            !Regex.IsMatch(hash, @"\A[a-fA-F0-9]{64}\z"))
            throw new IOException("需要官方 HTTPS 下载地址和完整的 64 位 SHA-256。");
        var name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
        var supported = uri.Host switch
        {
            "github.com" => address == PromptResources.Url && hash.Equals(PromptResources.ArchiveHash, StringComparison.OrdinalIgnoreCase),
            "files.pythonhosted.org" => uri.AbsolutePath.StartsWith("/packages/", StringComparison.Ordinal) &&
                (name.EndsWith(".whl", StringComparison.Ordinal) || name == "googletrans-py-4.0.0.tar.gz"),
            "download.pytorch.org" or "download-r2.pytorch.org" =>
                uri.AbsolutePath.StartsWith("/whl/", StringComparison.Ordinal) && name.EndsWith(".whl", StringComparison.Ordinal),
            "api.nuget.org" => RuntimeSpec.Packages.Any(p => uri.AbsolutePath ==
                $"/v3-flatcontainer/python/{p.Key}/python.{p.Key}.nupkg" && p.Value.Equals(hash, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };
        if (!supported || !Regex.IsMatch(name, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.+-]{1,210}\z") ||
            Regex.IsMatch(name, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\.", RegexOptions.IgnoreCase))
            throw new IOException("仅支持 PyPI、PyTorch 官方 wheel 或已知的 Python 和插件运行包。");
        return new(name, uri.AbsoluteUri, hash.ToLowerInvariant(), TransferState.Paused, DateTime.Now, Host: uri.Host);
    }

    public static DownloadTask Python(string version) => FromUrl(
        $"https://api.nuget.org/v3-flatcontainer/python/{version}/python.{version}.nupkg", RuntimeSpec.Packages[version]);
}

// The caller holds the instance/session lock when transferring. History is read-only during refresh.
public sealed class DownloadCenter(string directory)
{
    static readonly ConcurrentDictionary<string, DownloadTask> Live = new(StringComparer.OrdinalIgnoreCase);
    static long revision;
    internal static long Revision => Interlocked.Read(ref revision);
    static string Id(DownloadTask item) => Convert.ToHexString(SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(item.Name + "\n" + item.Sha)))[..32].ToLowerInvariant();
    string Records => Path.Combine(directory, ".tasks");
    string Record(DownloadTask item) => Path.Combine(Records, Id(item) + ".json");
    internal string Part(DownloadTask item) => Path.Combine(directory, Id(item) + ".part");
    internal string Target(DownloadTask item) => Path.Combine(directory, item.Name);

    internal void Check()
    {
        LocalFiles.Plain(Directory.CreateDirectory(directory).FullName);
        LocalFiles.Plain(Directory.CreateDirectory(Records).FullName);
    }

    internal void Publish(DownloadTask item, bool persist = false)
    {
        var path = Record(item);
        if (persist) DownloadSettings.WriteJson(path, item);
        Live[path] = item;
        Interlocked.Increment(ref revision);
    }

    internal void End(DownloadTask item)
    {
        Live.TryRemove(Record(item), out _);
        Interlocked.Increment(ref revision);
    }

    public List<DownloadTask> Read()
    {
        List<DownloadTask> list = [];
        if (!Directory.Exists(directory)) return list;
        LocalFiles.Plain(directory);
        if (!Directory.Exists(Records)) return list;
        LocalFiles.Plain(Records);
        foreach (var path in Directory.EnumerateFiles(Records, "*.json"))
        {
            if (Live.TryGetValue(path, out var live)) { list.Add(live); continue; }
            try
            {
                LocalFiles.Plain(path);
                if (new FileInfo(path).Length > 32768) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var item = JsonSerializer.Deserialize<DownloadTask>(stream);
                if (item == null || item.Name != DownloadTask.FromUrl(item.Url, item.Sha).Name ||
                    Record(item) != path || !Enum.IsDefined(item.State)) continue;
                var state = item.State;
                if (state == TransferState.Complete && !File.Exists(Target(item))) state = TransferState.Missing;
                if (state is TransferState.Downloading or TransferState.Waiting or TransferState.Checking)
                    state = TransferState.Paused;
                var file = state == TransferState.Complete ? Target(item) : Part(item);
                var bytes = File.Exists(file) ? new FileInfo(file).Length : 0;
                if (state == TransferState.Complete && bytes != item.Total) state = TransferState.Failed;
                list.Add(item with { State = state, Bytes = bytes });
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or UriFormatException) { }
        }
        return list.OrderByDescending(i => i.Time).ThenBy(i => i.Name).ToList();
    }

    public async Task VerifyAsync(DownloadTask item, CancellationToken token)
    {
        var canonical = DownloadTask.FromUrl(item.Url, item.Sha);
        Check();
        var previous = Read().FirstOrDefault(x => x.Name == canonical.Name && x.Sha == canonical.Sha);
        item = previous == null ? canonical : canonical with { Host = previous.Host, Retries = previous.Retries };
        var file = Target(item);
        LocalFiles.Plain(file);
        var size = new FileInfo(file).Length;
        var entry = item with { State = TransferState.Checking, Total = size, Bytes = size };
        Publish(entry);
        try
        {
            var ok = await WheelCache.Verified(file, item.Sha, token);
            Publish(entry with { State = ok ? TransferState.Complete : TransferState.Failed,
                Note = ok ? "本地 SHA-256 校验通过" : "哈希不符，文件已保留。请重新下载。" }, true);
            if (!ok) throw new IOException("SHA-256 校验失败，未修改本地文件。");
        }
        finally { End(item); }
    }

    internal void Forget(DownloadTask item)
    {
        Check();
        var path = Record(DownloadTask.FromUrl(item.Url, item.Sha));
        if (Live.ContainsKey(path)) throw new IOException("请等该任务结束。");
        if (File.Exists(path))
        {
            LocalFiles.Plain(path);
            File.Delete(path);
            Interlocked.Increment(ref revision);
        }
    }
}
