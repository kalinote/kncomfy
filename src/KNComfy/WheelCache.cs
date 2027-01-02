using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace KNComfy;

// Only verified complete files enter the shared per-bundle download cache.
internal sealed class WheelCache(string directory, Action<string> report)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private const int Chunk = 2 * 1024 * 1024;

    static async Task<bool> Verified(string file, string sha, CancellationToken token)
    {
        using var input = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(sha, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> FetchAsync(Uri url, string name, string sha, CancellationToken token)
    {
        if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_][a-zA-Z0-9_.+-]+\z") ||
            !Regex.IsMatch(sha, @"\A[a-fA-F0-9]{64}\z")) throw new IOException("无效的下载元数据。");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, name);
        if (File.Exists(file) && File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("缓存中存在链接，请核对下载目录。");
        if (File.Exists(file) && await Verified(file, sha, token))
        {
            report("复用已校验的缓存  ·  " + name);
            return file;
        }
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await DownloadAsync(url, temp, name, token);
            if (!await Verified(temp, sha, token)) throw new IOException("SHA-256 不匹配，已停止安装 " + name);
            File.Move(temp, file, true);
            return file;
        }
        finally { File.Delete(temp); }
    }

    async Task DownloadAsync(Uri url, string path, string name, CancellationToken token)
    {
        using var output = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.Asynchronous);
        long total = 0, received = 0;
        int last = -1;
        async Task ReadChunk(long start, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromMinutes(3));
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    var end = start == 0 ? Chunk - 1 : Math.Min(start + Chunk, total) - 1;
                    request.Headers.Range = new(start, end);
                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode == HttpStatusCode.OK && start == 0)
                    {
                        await using var stream = new FileStream(output, FileAccess.Write, 81920, true);
                        await response.Content.CopyToAsync(stream, ct);
                        return;
                    }
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From != start || range.Length is not > 0 ||
                        (start > 0 && range.Length != total) || range.To != Math.Min(end, range.Length.Value - 1))
                        throw new IOException("分段下载响应异常。");
                    var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
                    if (bytes.Length != range.To - start + 1) throw new IOException("下载内容不完整。");
                    if (start == 0) total = range.Length.Value;
                    await RandomAccess.WriteAsync(output, bytes, start, ct);
                    var percent = (int)(Interlocked.Add(ref received, bytes.Length) * 100 / total);
                    lock (output)
                    {
                        if (percent > last)
                        {
                            last = percent;
                            report($"{name.Split('-')[0]}  ·  {total / 1048576:N0} MB  ·  {percent}%");
                        }
                    }
                    return;
                }
                catch (Exception ex) when ((ex is HttpRequestException or IOException or TaskCanceledException) &&
                    !ct.IsCancellationRequested && attempt < 3)
                { await Task.Delay(1000 << attempt, ct); }
            }
        }
        await ReadChunk(0, token);
        if (total <= Chunk) return;
        await Parallel.ForEachAsync(Enumerable.Range(1, checked((int)((total - 1) / Chunk))),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token },
            (i, ct) => new ValueTask(ReadChunk((long)i * Chunk, ct)));
    }
}
