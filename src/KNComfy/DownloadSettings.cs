using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace KNComfy;

public enum ProxyMode { System, Direct, Manual }

public sealed record DownloadSettings(ProxyMode Mode = ProxyMode.System, string Proxy = "",
    string PyPI = "", string Torch = "", int Retries = 3)
{
    public const string Tsinghua = "https://pypi.tuna.tsinghua.edu.cn";
    public const string Aliyun = "https://mirrors.aliyun.com/pypi";
    public const string Ustc = "https://mirrors.ustc.edu.cn/pypi";
    static string SettingsFile => Path.Combine(ProfileStore.DefaultHome, "downloads.json");

    static Uri Endpoint(string text, string scheme)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != scheme ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || text.Contains('\\') ||
            text.Any(char.IsWhiteSpace) || uri.Port == 0 ||
            (scheme == "http" && uri.AbsolutePath != "/"))
            throw new IOException("请输入不含凭据、查询参数或片段的 " + scheme.ToUpperInvariant() + " 地址。");
        return uri;
    }

    public DownloadSettings Validate()
    {
        if (!Enum.IsDefined(Mode) || Retries is < 0 or > 5 || Proxy == null || PyPI == null || Torch == null)
            throw new IOException("下载设置无效。");
        if (Mode == ProxyMode.Manual) Endpoint(Proxy, "http");
        else if (Proxy != "") throw new IOException("仅手动代理模式支持填写代理地址。");
        if (PyPI != "") Endpoint(PyPI, "https");
        if (Torch != "") Endpoint(Torch, "https");
        return this;
    }

    public static DownloadSettings Read(string? file = null)
    {
        file ??= SettingsFile;
        if (!File.Exists(file)) return new();
        LocalFiles.Plain(file);
        try
        {
            return JsonSerializer.Deserialize<DownloadSettings>(File.ReadAllText(file))?.Validate()
                ?? throw new IOException("请重新保存下载设置。");
        }
        catch (JsonException) { throw new IOException("请重新保存下载设置。"); }
    }

    public void Save(string? file = null)
    {
        Validate();
        WriteJson(file ?? SettingsFile, this);
    }

    internal static void WriteJson<T>(string path, T value)
    {
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        LocalFiles.Plain(folder.FullName);
        if (Path.Exists(path)) LocalFiles.Plain(path);
        var temp = Path.Combine(folder.FullName, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    // Redirect artifact bytes only. Resolver metadata, package names and hashes stay upstream.
    internal Uri Mirror(Uri origin)
    {
        var root = origin.Host switch
        {
            "files.pythonhosted.org" => PyPI,
            "download.pytorch.org" or "download-r2.pytorch.org" => Torch,
            _ => ""
        };
        return root == "" ? origin : new Uri(root.TrimEnd('/') + origin.AbsolutePath);
    }

    internal void Configure(ProcessStartInfo info)
    {
        if (Mode == ProxyMode.System) return;
        foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
            info.Environment.Remove(key);
        if (Mode == ProxyMode.Direct) info.Environment["NO_PROXY"] = "*";
        else info.Environment["HTTP_PROXY"] = info.Environment["HTTPS_PROXY"] = Proxy;
    }

    static readonly object Sync = new();
    static (ProxyMode, string) Last;
    static HttpClient? artifacts, registry;

    internal HttpClient Client(bool store = false)
    {
        lock (Sync)
        {
            if (Last != (Mode, Proxy))
            {
                // Keep independent pools for catalog metadata and artifact downloads.
                artifacts = registry = null;
                Last = (Mode, Proxy);
            }
            ref var current = ref (store ? ref registry : ref artifacts);
            return current ??= new HttpClient(new SocketsHttpHandler
            {
                UseProxy = Mode != ProxyMode.Direct,
                Proxy = Mode == ProxyMode.Manual ? new WebProxy(Proxy) : null,
                AllowAutoRedirect = !store,
                ConnectTimeout = TimeSpan.FromSeconds(25),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                UseCookies = false
            })
            {
                Timeout = store ? TimeSpan.FromSeconds(25) : Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = 4 * 1024 * 1024
            };
        }
    }
}
