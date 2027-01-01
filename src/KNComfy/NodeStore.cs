using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KNComfy;

public sealed record StorePage(List<StoreNode> Nodes, int Page, int Pages, int Total);
public sealed record StoreNode(string Id, string Name, string Description, string Repository,
    string Version, long Downloads, string Blocked)
{
    public string Detail => $"{Downloads:N0} 次下载   ·   Registry {Version}   ·   {Id}";
    public string Source => Repository.Length == 0 ? "未提供受支持的仓库地址" : Repository;
    public string Action { get; init; } = "";
    public bool Available => Blocked.Length == 0 && Action.Length == 0;
    public string Label => Action.Length != 0 ? Action : Blocked.Length != 0 ? Blocked : "一键安装";
    public string Note => Blocked.Length == 0 ? Detail : $"{Detail}   ·   {Blocked}";
}

public sealed class NodeStore(HttpClient client)
{
    private const string Api = "https://api.comfy.org/nodes/";
    public static NodeStore Default { get; } = new(new HttpClient(new HttpClientHandler
        { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 4 * 1024 * 1024 });

    static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    static string Text(JsonElement item, string key) => Field(item, key) is { ValueKind: JsonValueKind.String } value
        ? value.GetString()!.Trim() : "";
    static long Count(JsonElement item, string key) => Field(item, key) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt64(out var n) ? Math.Max(0, n) : 0;

    static StoreNode? Parse(JsonElement item)
    {
        var id = Text(item, "id");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,127}\z")) return null;
        var name = Text(item, "name");
        var version = Field(item, "latest_version");
        var repo = Text(item, "repository");
        try { PluginManager.NameFromUrl(repo); }
        catch (ArgumentException) { repo = ""; }
        var reason = Text(item, "status") != "NodeStatusActive" ||
            Text(Field(item, "publisher"), "status") != "PublisherStatusActive" ? "未开放安装" :
            Text(version, "status") != "NodeVersionStatusActive" ||
            Field(version, "deprecated").ValueKind == JsonValueKind.True ? "版本不可用" :
            repo.Length == 0 ? "来源不支持" : "";
        var label = Text(version, "version");
        return new(id, name == "" ? id : name, Text(item, "description"), repo,
            label == "" ? "—" : label, Count(item, "downloads"), reason);
    }

    public async Task<StorePage> SearchAsync(string term, int page, CancellationToken token)
    {
        term = term.Trim();
        if (term.Length > 120 || page < 1) throw new ArgumentException("搜索词过长或页码无效。");
        var url = $"{Api}search?search={Uri.EscapeDataString(term)}&limit=24&page={page}";
        using var json = JsonDocument.Parse(await client.GetByteArrayAsync(url, token).ConfigureAwait(false));
        var root = json.RootElement;
        var items = Field(root, "nodes");
        if (items.ValueKind != JsonValueKind.Array) throw new IOException("商店响应格式异常。");
        var nodes = items.EnumerateArray().Select(Parse).OfType<StoreNode>().DistinctBy(n => n.Id)
            .OrderByDescending(n => n.Id.Equals(term, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => n.Name.Equals(term, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => n.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => n.Downloads).ToList();
        return new(nodes, page, Math.Max(1, checked((int)Count(root, "totalPages"))), checked((int)Count(root, "total")));
    }

    public static List<StoreNode> Match(StorePage page, Bundle bundle)
    {
        var origins = new Dictionary<string, NodeInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in bundle.Nodes)
            if (PluginManager.Origin(node.DirectoryPath) is string url) origins[PluginManager.Canonical(url)] = node;
        return page.Nodes.Select(n =>
        {
            if (n.Repository.Length == 0) return n;
            if (origins.TryGetValue(PluginManager.Canonical(n.Repository), out var installed))
                return n with { Action = installed.Disabled ? "已禁用" : "已安装" };
            var name = PluginManager.NameFromUrl(n.Repository);
            return bundle.Nodes.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ? n with { Action = "目录已存在" } : n;
        }).ToList();
    }

    public async Task<string> InstallAsync(StoreNode node, PluginManager manager, CancellationToken token, bool dependencies = false)
    {
        if (!node.Available || !Regex.IsMatch(node.Id, @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,127}\z"))
            throw new IOException("该条目无法安装。");
        using var json = JsonDocument.Parse(await client.GetByteArrayAsync(Api + node.Id, token).ConfigureAwait(false));
        var refreshed = Parse(json.RootElement);
        if (refreshed == null || !refreshed.Available || refreshed.Id != node.Id || refreshed.Repository != node.Repository)
            throw new IOException("条目状态或仓库地址变化，请重新搜索后核对。");
        return await manager.InstallAsync(refreshed.Repository, token, dependencies).ConfigureAwait(false);
    }
}
