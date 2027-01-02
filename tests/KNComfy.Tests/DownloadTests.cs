using KNComfy;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

internal static class DownloadTests
{
    sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(answer(request));
    }

    static HttpResponseMessage Success(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
    static HttpResponseMessage Partial(byte[] data, int start)
    {
        var message = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data[start..]) };
        message.Content.Headers.ContentRange = new(start, data.Length - 1, data.Length);
        return message;
    }

    public static async Task Run(string home, Action<bool, string> check)
    {
        var root = Path.Combine(home, "transfer");
        var center = new DownloadCenter(root);
        var direct = new DownloadSettings(ProxyMode.Direct, Retries: 0);
        var binary = new byte[250000];
        new Random(99).NextBytes(binary);
        var sha = Convert.ToHexString(SHA256.HashData(binary));
        const string name = "sample-1.0-py3-none-any.whl";
        var url = new Uri("https://files.pythonhosted.org/packages/aa/" + name);
        var item = DownloadTask.FromUrl(url.AbsoluteUri, sha);
        var part = center.Part(item);
        var target = center.Target(item);
        static void Reject(Action call)
        {
            try { call(); }
            catch (IOException) { return; }
            throw new Exception("Accepted invalid transfer input");
        }
        async Task RejectAsync(Task task)
        {
            try { await task; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { return; }
            throw new Exception("Expected transfer to stop");
        }
        async Task Fetch(Func<HttpRequestMessage, HttpResponseMessage> handler, DownloadSettings? settings = null,
            CancellationToken token = default, Action<string>? progress = null)
        {
            using var client = new HttpClient(new Handler(handler));
            await new WheelCache(root, progress ?? (_ => { }), settings ?? direct, client)
                .FetchAsync(url, name, sha, token);
        }

        foreach (var address in new[] { "http://files.pythonhosted.org/packages/a.whl", "https://u:p@files.pythonhosted.org/packages/a.whl",
            "https://other.invalid/x.whl", "https://files.pythonhosted.org/packages/%2fescape.whl",
            "https://files.pythonhosted.org/packages/a.whl?token=hidden", "https://files.pythonhosted.org/packages/NUL.whl" })
            Reject(() => DownloadTask.FromUrl(address, sha));
        Reject(() => DownloadTask.FromUrl(url.AbsoluteUri, "abc"));
        Reject(() => DownloadTask.FromUrl(DownloadTask.Python("3.12.10").Url, sha));
        check(true, "Check origins, filenames, hash format and pinned CPython digests");
        var config = new DownloadSettings(ProxyMode.Manual, "http://127.0.0.1:8888", "https://mirror.invalid/pypi",
            "https://mirror.invalid/torch", 2);
        var path = Path.Combine(home, "network.json");
        config.Save(path);
        check(DownloadSettings.Read(path) == config, "Persist proxy, mirrors and retry preference");
        Reject(() => (config with { Proxy = "http://me:password@localhost" }).Save(path));
        Reject(() => (config with { PyPI = "http://mirror.invalid" }).Save(path));
        Reject(() => (config with { Retries = 6 }).Save(path));
        check(DownloadSettings.Read(path) == config, "Invalid settings cannot replace valid preferences");
        var child = new ProcessStartInfo();
        config.Configure(child);
        check(child.Environment["HTTPS_PROXY"] == config.Proxy, "Apply proxy to downloader child process");
        direct.Configure(child);
        check(child.Environment["NO_PROXY"] == "*" && !child.Environment.ContainsKey("HTTPS_PROXY"), "Direct mode removes inherited proxy");
        check(config.Mirror(new("https://download.pytorch.org/whl/cpu/a.whl")).AbsoluteUri ==
            "https://mirror.invalid/torch/whl/cpu/a.whl" && config.Mirror(new(DownloadTask.Python("3.12.10").Url)).Host == "api.nuget.org",
            "Preserve PyTorch wheel path and keep NuGet official");
        center.Check();
        File.WriteAllBytes(part, binary[..24000]);
        await Fetch(req =>
        {
            check(req.Headers.Range?.Ranges.Single().From == 24000, "Resume from persisted byte count");
            return Partial(binary, 24000);
        });
        check(File.ReadAllBytes(target).SequenceEqual(binary) && !File.Exists(part) &&
            new DownloadCenter(root).Read().Single().State == TransferState.Complete, "Verify before atomic publish and reload history");
        await Fetch(_ => throw new Exception("Cache hit attempted network access"));
        check(true, "Reuse verified file while offline");

        File.Delete(target);
        check(center.Read().Single().State == TransferState.Missing, "Recognize cache removed in storage management");
        File.WriteAllBytes(part, binary[..5000]);
        await Fetch(_ => Success(binary));
        check(File.ReadAllBytes(target).SequenceEqual(binary), "Server ignoring Range restarts without concatenating");
        File.Delete(target);
        File.WriteAllBytes(part, binary[..5000]);
        await RejectAsync(Fetch(_ => Partial(binary, 10)));
        check(!File.Exists(target) && new FileInfo(part).Length == 5000, "Reject wrong Content-Range without appending");
        int attempts = 0;
        await Fetch(_ => ++attempts == 1 ? new(HttpStatusCode.RequestedRangeNotSatisfiable) : Success(binary));
        check(attempts == 2 && File.Exists(target), "Reset stale offset on HTTP 416");
        File.Delete(target);
        File.WriteAllBytes(part, binary[..1]);
        using (var stop = new CancellationTokenSource())
            await RejectAsync(Fetch(_ => Partial(binary, 1), token: stop.Token, progress: _ => stop.Cancel()));
        check(center.Read().Single().State == TransferState.Paused && !File.Exists(target) && File.Exists(part),
            "Pause leaves checkpoint but no published file");
        File.Delete(part);
        var hosts = new List<string>();
        await Fetch(req =>
        {
            hosts.Add(req.RequestUri!.Host);
            return Success(hosts.Count == 1 ? [1, 2, 3] : binary);
        }, config);
        check(hosts.SequenceEqual(["mirror.invalid", "files.pythonhosted.org"]) && File.ReadAllBytes(target).SequenceEqual(binary),
            "Untrusted mirror data is discarded before upstream fallback");
        await center.VerifyAsync(item, default);
        check(center.Read().Single().Retries == 1, "Manual verification retains retry count");
        File.WriteAllText(target, "old");
        await RejectAsync(center.VerifyAsync(item, default));
        await RejectAsync(Fetch(_ => Success([42])));
        check(File.ReadAllText(target) == "old" && !File.Exists(part) && center.Read().Single().State == TransferState.Failed,
            "Invalid digest preserves previous cache and marks failure");
        attempts = 0;
        await Fetch(_ => ++attempts == 1 ? new(HttpStatusCode.ServiceUnavailable) : Success(binary), direct with { Retries = 1 });
        check(attempts == 2 && center.Read().Single().Retries == 1, "Retry transient HTTP failure within configured limit");
        File.Delete(target);
        attempts = 0;
        await RejectAsync(Fetch(_ => { attempts++; return new(HttpStatusCode.NotFound); }, direct with { Retries = 3 }));
        check(attempts == 1, "Never loop on permanent HTTP failure");
        File.WriteAllText(Path.Combine(root, ".tasks", "invalid.json"), "{");
        check(center.Read().Count == 1, "Ignore invalid history files without losing valid jobs");
        File.WriteAllBytes(part, binary[..20]);
        center.Forget(item);
        check(center.Read().Count == 0 && File.Exists(part), "Removing history keeps the partial download");
    }
}
