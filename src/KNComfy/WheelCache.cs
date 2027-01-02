using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace KNComfy;

// Keep a contiguous prefix. File length is the checkpoint, even after an unclean shutdown.
// An interrupted transfer never replaces a usable cache entry.
internal sealed class WheelCache(string directory, Action<string> report,
    DownloadSettings? options = null, HttpClient? transport = null)
{
    readonly DownloadCenter center = new(directory);

    internal static async Task<bool> Verified(string file, string sha, CancellationToken token)
    {
        using var input = File.OpenRead(file);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(sha, StringComparison.OrdinalIgnoreCase);
    }

    static long Length(string path)
    {
        if (!File.Exists(path)) return 0;
        LocalFiles.Plain(path);
        var info = new FileInfo(path);
        if (RuntimeDisk.Measure(info).Shared) throw new IOException("拒绝改写含硬链接的下载文件。");
        return info.Length;
    }

    public async Task<string> FetchAsync(Uri url, string name, string sha, CancellationToken token)
    {
        var item = DownloadTask.FromUrl(url.AbsoluteUri, sha);
        if (name != item.Name) throw new IOException("文件名与下载地址不匹配。");
        var settings = (options ?? DownloadSettings.Read()).Validate();
        var client = transport ?? settings.Client();
        center.Check();
        var file = center.Target(item);
        var part = center.Part(item);
        if (File.Exists(file)) LocalFiles.Plain(file);
        int last = -1;
        void Update(TransferState state, string note, bool persist = true)
        {
            item = item with { State = state, Note = note, Time = DateTime.Now };
            center.Publish(item, persist);
        }
        void Progress(long size, long total)
        {
            item = item with { Bytes = size, Total = total };
            int percent = total > 0 ? (int)item.Percent : (int)(size / 1048576);
            if (last == percent) return;
            last = percent;
            center.Publish(item);
            if (total > 1024 * 1024 || total == 0) report($"{name.Split('-')[0]}  ·  {item.Progress}");
        }
        try
        {
            if (File.Exists(file))
            {
                Update(TransferState.Checking, "检查现有缓存");
                if (await Verified(file, sha, token))
                {
                    var size = new FileInfo(file).Length;
                    item = item with { Bytes = size, Total = size };
                    Update(TransferState.Complete, "复用已校验的缓存");
                    report("复用已校验的缓存  ·  " + name);
                    return file;
                }
            }
            var source = settings.Mirror(url);
            int upstreamRetries = 0;
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var offset = Length(part);
                item = item with { Bytes = offset, Host = source.Host, Retries = attempt };
                Update(TransferState.Downloading, offset > 0 ? "断点续传" : "正在下载");
                try
                {
                    if (offset > 0) report($"继续下载 {name}  ·  已保留 {StorageEntry.Format(offset)}");
                    await Receive(client, source, part, offset, Progress, token);
                    token.ThrowIfCancellationRequested();
                    Update(TransferState.Checking, "核对 SHA-256");
                    if (!await Verified(part, sha, token))
                    {
                        File.Delete(part);
                        item = item with { Bytes = 0 };
                        throw new InvalidDataException("SHA-256 不匹配，已丢弃损坏的下载。");
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(part, file, true);
                    Update(TransferState.Complete, "SHA-256 校验通过");
                    return file;
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
                {
                    var mirror = source != url;
                    var permanent = ex is HttpRequestException { StatusCode: { } status } &&
                        (int)status is >= 400 and < 500 and not (408 or 429);
                    if (!mirror && (upstreamRetries >= settings.Retries || permanent || (ex is InvalidDataException && offset == 0)))
                        throw new IOException($"下载 {name} 失败。{ex.Message}", ex);
                    if (mirror) source = url;
                    var reason = mirror ? "镜像不可用，回到官方源" : $"等待重试 {upstreamRetries + 1}/{settings.Retries}";
                    Update(TransferState.Waiting, reason);
                    report($"{name}  ·  {reason}");
                    if (!mirror) await Task.Delay(TimeSpan.FromSeconds(1 << upstreamRetries++), token);
                }
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested)
        {
            Update(TransferState.Paused, "已停止，重试时从已保存数据继续");
            throw new OperationCanceledException("下载已暂停。", ex, token);
        }
        catch (Exception ex)
        {
            Update(TransferState.Failed, ex.Message[..Math.Min(360, ex.Message.Length)]);
            throw;
        }
        finally { center.End(item); }
    }

    static async Task Receive(HttpClient client, Uri source, string path, long start,
        Action<long, long> progress, CancellationToken token)
    {
        long? expected = null;
        byte[] buffer = new byte[128 * 1024];
        while (true)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            request.Headers.UserAgent.ParseAdd("KNComfy/" + DiagnosticReport.AppVersion);
            if (start > 0) request.Headers.Range = new(start, null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && start > 0)
            {
                if (response.Content.Headers.ContentRange?.Length == start) { progress(start, start); return; }
                File.Delete(path);
                start = 0;
                expected = null;
                continue;
            }
            response.EnsureSuccessStatusCode();
            var headers = response.Content.Headers;
            long? end;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = headers.ContentRange;
                if (range == null || range.Unit != "bytes" || range.From != start || range.To == null ||
                    range.Length is not > 0 || range.To >= range.Length ||
                    (expected != null && expected != range.Length) ||
                    (headers.ContentLength != null && headers.ContentLength != range.To - start + 1))
                    throw new InvalidDataException("服务器返回的续传范围不匹配。");
                end = range.To + 1;
                expected = range.Length;
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                // Server ignored Range, so never append this response to the old prefix.
                start = 0;
                end = expected = headers.ContentLength;
            }
            else throw new InvalidDataException("下载状态异常。");

            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            var existing = Length(path);
            if (start > 0 && existing != start) throw new IOException("下载临时文件已变化。");
            var mode = File.Exists(path) ? FileMode.Open : FileMode.CreateNew;
            await using var output = new FileStream(path, mode, FileAccess.Write,
                FileShare.Read, buffer.Length, FileOptions.Asynchronous);
            if (start == 0) output.SetLength(0);
            output.Position = start;
            while (true)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(60));
                var count = await input.ReadAsync(buffer, deadline.Token);
                if (count == 0) break;
                if (start + count > end) throw new InvalidDataException("接收数据超出声明范围。");
                await output.WriteAsync(buffer.AsMemory(0, count), token);
                start += count;
                progress(start, expected ?? 0);
            }
            if (end != null && start != end) throw new IOException("连接中断，文件未接收完整。");
            if (expected == null || start == expected) { progress(start, start); return; }
        }
    }
}
