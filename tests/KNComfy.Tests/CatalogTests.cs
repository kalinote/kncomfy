using KNComfy;
using System.IO;
using System.Net;
using System.Net.Http;

internal static class CatalogTests
{
    static readonly CoreRelease Older = new("v0.9.1", new string('a', 40));
    static readonly CoreRelease Newer = new("v0.10.0", new string('b', 40));

    public static MainWindow.ReleaseRow[] Versions() =>
        [new(Newer, "在线", false), new(Older, "已下载", true)];

    public static StoreNode[] Samples() =>
    [
        new("example", "Example Nodes", "A short description of a custom node package.", "https://github.com/example/nodes", "1.1.0", 121234, ""),
        new("second", "示例节点", "示例描述", "https://github.com/example/second", "0.1.0", 457, "") { Action = "已禁用" },
        new("invalid", "Unsupported", "", "", "0.1.0", 23, "来源不支持")
    ];

    static void Reject(Action action, string message, Action<bool, string> check)
    {
        try { action(); }
        catch (IOException) { check(true, message); return; }
        throw new Exception(message);
    }

    public static void Run(Bundle bundle, string home, Action<bool, string> check)
    {
        var manager = new CoreManager(bundle, home);
        var tags = CoreManager.ParseTags($"{Older.Sha}\trefs/tags/v0.9.1\n{Older.Sha}\trefs/tags/v0.10.0\n" +
            $"{Newer.Sha}\trefs/tags/v0.10.0^{{}}\n{Older.Sha}\trefs/tags/v0.10.1-rc1\nbad\trefs/tags/v0.11.0");
        check(tags.SequenceEqual([Newer, Older]), "Peel annotated tags, filter and sort numerically");
        check(!new CoreRelease("v1.0.0\n", Older.Sha).Valid &&
            !new CoreRelease("v1.0.0", "../outside").Valid, "Reject malformed versions and non-commit paths");
        string Cache(CoreRelease r, bool valid)
        {
            var dir = Path.Combine(home, "cores", r.Sha);
            Directory.CreateDirectory(Path.Combine(dir, ".git"));
            Directory.CreateDirectory(Path.Combine(dir, "comfy"));
            File.WriteAllText(Path.Combine(dir, "main.py"), "# isolated");
            File.WriteAllText(Path.Combine(dir, ".git", "HEAD"), r.Sha);
            File.WriteAllText(Path.Combine(dir, ".git", "kncomfy-release"), r.Tag);
            File.WriteAllText(Path.Combine(dir, "comfy", "cli_args.py"), valid ?
                "--base-directory --temp-directory --user-directory --disable-all-custom-nodes --disable-auto-launch" : "");
            return dir;
        }
        void Select(CoreRelease release, bool update = false) =>
            manager.SwitchAsync(release, default, update).GetAwaiter().GetResult();
        var old = Cache(Older, true);
        Cache(Newer, false);
        Select(Older, true);
        check(manager.Read().Active == null, "Update never downgrades original core");
        using (new PluginManager(bundle, home).Acquire())
            Reject(() => Select(Older), "Session lock prevents core switch", check);
        Select(Older);
        using (var stale = new Session())
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            bool rejected = false;
            try { stale.Start(bundle, new(port), home, _ => { }, new(null, [])); }
            catch (IOException ex) { rejected = ex.Message.Contains("核心版本"); }
            check(rejected, "Reject another window's stale launch selection");
        }
        var plan = Launch.Plan(bundle, new(SeparateUser: false), home);
        check(plan.WorkingDirectory == old && plan.ArgumentList.Contains("--base-directory") &&
            plan.ArgumentList.Contains(bundle.Core) && plan.ArgumentList.Contains(Path.Combine(home, "users", Older.Sha)),
            "Managed launch shares data root and isolates user directory even with original settings");
        Reject(() => Select(Newer, true), "Unsupported isolation flags prevent activation", check);
        check(manager.Read().Active == Older && manager.Read().History.Count == 1, "Failed update preserves selection and history");
        var current = Cache(Newer, true);
        var marker = Path.Combine(current, ".git", "kncomfy-release");
        File.Delete(marker);
        Reject(() => Select(Newer), "Incomplete local cache cannot be activated", check);
        Cache(Newer, true);
        Select(Newer, true);
        Select(Older, true);
        check(new CoreManager(bundle, home).Resolve().Directory == current && manager.Installed().SequenceEqual(tags),
            "Persist selection and list cached releases offline");
        File.WriteAllText(Path.Combine(current, ".git", "HEAD"), Older.Sha);
        Reject(() => manager.Resolve(), "Refuse changed HEAD", check);
        manager.Rollback();
        check(manager.Resolve().Release == Older, "Rollback even if selected copy is broken");
        manager.Rollback();
        check(manager.Resolve().Directory == bundle.Core && manager.Read().History.Count == 0, "Rollback to untouched original");
        File.WriteAllText(Path.Combine(home, "core-selection.json"), "bad");
        Reject(() => manager.Resolve(), "Corrupt profile cannot change launch path", check);
        manager.UseOriginal();
        check(manager.Resolve().Directory == bundle.Core, "Recover original selection without Git");
        Shop(bundle, home, check);
    }

    sealed class Handler(string search, string detail) : HttpMessageHandler
    {
        public Uri? Last;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Last = request.RequestUri!;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(Last.AbsolutePath == "/nodes/search" ? search : detail) });
        }
    }

    static void Shop(Bundle bundle, string home, Action<bool, string> check)
    {
        const string active = """
          {"id":"example","name":"Example","repository":"https://github.com/example/nodes","status":"NodeStatusActive",
          "publisher":{"status":"PublisherStatusActive"},"latest_version":{"status":"NodeVersionStatusActive","version":"1.0.0"}}
          """;
        var flagged = active.Replace("NodeVersionStatusActive", "NodeVersionStatusFlagged").Replace("\"example\"", "\"flagged\"");
        var unsafeUrl = active.Replace("github.com", "github.com.invalid").Replace("\"example\"", "\"unsafe\"");
        var handler = new Handler($$"""{"page":2,"totalPages":4,"total":80,"nodes":[{{flagged}},{{unsafeUrl}},{{active}},{{active}}]}""",
            active.Replace("example/nodes", "other/nodes"));
        using var http = new HttpClient(handler);
        var store = new NodeStore(http);
        var page = store.SearchAsync("A&B +", 2, default).GetAwaiter().GetResult();
        check(handler.Last!.Query.Contains("search=A%26B%20%2B&limit=24&page=2") && page.Pages == 4 && page.Page == 2,
            "Encode query and request registry page");
        page = store.SearchAsync("example", 1, default).GetAwaiter().GetResult();
        var node = page.Nodes[0];
        check(node.Available && node.Id == "example" && page.Nodes.Count == 3 && page.Nodes.Count(x => x.Available) == 1,
            "Prefer exact match, deduplicate, block flagged and untrusted sources");
        var plugins = new PluginManager(bundle, home);
        Reject(() => store.InstallAsync(node, plugins, default).GetAwaiter().GetResult(), "Reject changed repository before clone", check);
        var dir = Path.Combine(home, "renamed.disabled");
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        File.WriteAllText(Path.Combine(dir, ".git", "config"), "[remote \"origin\"]\nurl = https://github.com/example/Nodes.git");
        var existing = new NodeInfo("renamed", dir, "github.com", "");
        var matched = NodeStore.Match(page, bundle with { Nodes = [existing] })[0];
        check(!matched.Available && matched.Label == "已禁用", "Match disabled plugin by origin regardless of directory name");
        var conflict = NodeStore.Match(page, bundle with { Nodes = [bundle.Nodes[0] with { Name = "nodes" }] })[0];
        check(!conflict.Available && conflict.Label == "目录已存在", "Protect conflicting directory with different origin");
    }
}
