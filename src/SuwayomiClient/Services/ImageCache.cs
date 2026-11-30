using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Suwayomi.Client.Services;

/// <summary>
/// 远程封面图的内存 + 磁盘缓存，另外还负责加载内置的 avares:// 资源。
/// </summary>
public static class ImageCache
{
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Memory = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(45) };

    /// <summary>一页取图失败后默认补试几次。</summary>
    public const int DefaultRetryCount = 3;

    /// <summary>
    /// 补试专用的并发闸门。它和阅读器的解码闸门是两套：补试要在两次尝试之间等待退避，
    /// 若挂在解码闸门上，一批失败页面会把后来才需要的页面全堵在后面（实测能把下一话的
    /// 预加载拖成几十秒）。
    /// </summary>
    private static readonly SemaphoreSlim RetryGate = new(2, 2);


    public static string CacheDirectory => AppPaths.ImageCacheRoot;

    public static void ClearDiskCache()
    {
        try
        {
            if (Directory.Exists(CacheDirectory))
            {
                Directory.Delete(CacheDirectory, true);
            }
        }
        catch
        {
            // 忽略
        }
    }

    public static void ClearMemory() => Memory.Clear();

    /// <summary>
    /// 丢掉某一页在内存里的失败结论。取图失败也会被记进 <see cref="Memory"/>（记成 null），
    /// 所以自动补试必须先把它删掉，否则下一次读缓存只会立刻拿到同一个失败结果，
    /// 补试等于空转。
    /// </summary>
    public static void ForgetMemory(string? source, int decodeWidth)
    {
        if (!string.IsNullOrWhiteSpace(source))
        {
            Memory.TryRemove($"{source}|{decodeWidth}", out _);
        }
    }

    /// <summary>
    /// 一页没取到图时的自动补试：在 <see cref="RetryGate"/> 下先丢缓存再重取，
    /// 每次尝试之间退避。全部失败返回 null，判定权留给调用方。
    /// </summary>
    /// <param name="count">总共补试几次，不含最初那一次。</param>
    /// <param name="target">取图目标。原生条带要位图，网页条带只要字节，因此不写死。</param>
    /// <param name="onAttempt">每一次重试开始时回调（1 起算），供界面显示「重试中」。</param>
    public static async Task<T?> RetryWithBackoffAsync<T>(
        Func<CancellationToken, Task<T?>> target,
        int count,
        Action<int>? onAttempt,
        CancellationToken ct = default)
        where T : class
    {
        for (var attempt = 1; attempt <= count; attempt++)
        {
            // 退避：源站偶发的 5xx/超时往往持续一两秒，立刻重发只会三连撞同一堵墙。
            var delay = attempt switch
            {
                1 => TimeSpan.FromMilliseconds(300),
                2 => TimeSpan.FromMilliseconds(900),
                _ => TimeSpan.FromMilliseconds(1800),
            };

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return null;
            }

            if (ct.IsCancellationRequested)
            {
                return null;
            }

            onAttempt?.Invoke(attempt);

            var held = false;
            try
            {
                await RetryGate.WaitAsync(ct).ConfigureAwait(true);
                held = true;
                var result = await target(ct).ConfigureAwait(true);
                if (result is not null)
                {
                    return result;
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception)
            {
                // 单次尝试失败不算终点，继续下一轮。
            }
            finally
            {
                if (held)
                {
                    RetryGate.Release();
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 补试一页位图：失败结论同时存在于内存表和磁盘缓存里，两边都要丢掉才算真的重取。
    /// </summary>
    public static async Task<Bitmap?> RetryBitmapAsync(
        string source,
        int decodeWidth,
        int count = DefaultRetryCount,
        Action<int>? onAttempt = null,
        CancellationToken ct = default)
    {
        return await RetryWithBackoffAsync(
            _ =>
            {
                ForgetMemory(source, decodeWidth);
                InvalidateCache(source);
                return LoadAsync(source, decodeWidth, ignoreCache: true);
            },
            count,
            onAttempt,
            ct).ConfigureAwait(true);
    }

    /// <summary>从 http(s) url 或 avares:// 路径加载图像。失败时返回 null。</summary>
    public static Task<Bitmap?> LoadAsync(string? source, int decodeWidth = 0, bool ignoreCache = false)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return Task.FromResult<Bitmap?>(null);
        }

        if (source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(LoadAsset(source));
        }

        var key = $"{source}|{decodeWidth}";
        if (!ignoreCache && Memory.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var task = LoadRemoteAsync(source, decodeWidth);
        Memory[key] = task;
        return task;
    }

    /// <summary>
    /// 同步检查是否已有解码好的位图，使调用方在页面可瞬时可用时跳过加载遮罩。
    /// </summary>
    public static bool TryGetDecoded(string? source, int decodeWidth, out Bitmap? bitmap)
    {
        bitmap = null;

        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (!Memory.TryGetValue($"{source}|{decodeWidth}", out var task) || !task.IsCompletedSuccessfully)
        {
            return false;
        }

        bitmap = task.Result;
        return bitmap is not null;
    }

    /// <summary>
    /// <paramref name="source"/> 的字节已经在本机（内置资源、内存中已解码，或已写入磁盘缓存）时为 true——
    /// 页面轨道用它按「已缓存」而非「当前已渲染」来着色。
    /// </summary>
    public static bool HasCached(string? source, int decodeWidth)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return false;
        }

        if (source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Memory.TryGetValue($"{source}|{decodeWidth}", out var task)
            && task.IsCompletedSuccessfully
            && task.Result is not null)
        {
            return true;
        }

        try
        {
            return File.Exists(CachePath(source));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只取图片文件开头的若干字节，读出像素尺寸换算宽高比，不解码、不落盘。
    /// 阅读器用它提前知道视口上方那几页的真实高度：占位比例（0.695）往往和真实
    /// 长条页差好几千像素，等位图到达才改高度，读者眼前的内容就会被整页抽走。
    /// </summary>
    /// <param name="allowNetwork">
    /// 只允许读本地缓存时传 false：网页渲染要在打开瞬间就排好整条条带，
    /// 为此去逐页发 Range 请求会和浏览器自己的取图抢带宽（实测第一张图会被拖到 30 秒）。
    /// </param>
    public static async Task<double?> PeekAspectAsync(string? source, CancellationToken ct = default, bool allowNetwork = true)
    {
        if (string.IsNullOrWhiteSpace(source) || source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        const int ProbeBytes = 512 * 1024;
        try
        {
            byte[] head;
            var file = CachePath(source);
            if (File.Exists(file))
            {
                await using var fs = File.OpenRead(file);
                var buff = new byte[(int)Math.Min(fs.Length, ProbeBytes)];
                var total = 0;
                int n;
                while (total < buff.Length && (n = await fs.ReadAsync(buff.AsMemory(total), ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                }

                head = total == buff.Length ? buff : buff[..total];
            }
            else
            {
                if (!allowNetwork)
                {
                    return null;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, source);
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, ProbeBytes - 1);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buff = new byte[ProbeBytes];
                var total = 0;
                int n;
                while (total < buff.Length && (n = await stream.ReadAsync(buff.AsMemory(total), ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                }

                head = buff[..total];
            }

            return TryReadAspect(head, out var aspect) ? aspect : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>从文件头解析像素尺寸：PNG 的 IHDR、GIF 的逻辑屏幕、JPEG 的 SOF 段。</summary>
    private static bool TryReadAspect(byte[] data, out double aspect)
    {
        aspect = 0;
        if (data.Length < 26)
        {
            return false;
        }

        // PNG：8 字节签名 + IHDR，宽高是大端 32 位。
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            var w = ReadBigEndian(data, 16);
            var h = ReadBigEndian(data, 20);
            return Set(w, h, out aspect);
        }

        // GIF：逻辑屏幕宽高是小端 16 位。
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46)
        {
            int w = data[6] | (data[7] << 8);
            int h = data[8] | (data[9] << 8);
            return Set(w, h, out aspect);
        }

        // WebP：RIFF 容器，尺寸在 VP8X（画布）、VP8（有损帧头）或 VP8L（无损 14 位）里。
        if (data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46
            && data[8] == 0x57 && data[9] == 0x45 && data[10] == 0x42 && data[11] == 0x50)
        {
            var p = 12;
            while (p + 8 <= data.Length)
            {
                var fourcc = data[p] | (data[p + 1] << 8) | (data[p + 2] << 16) | (data[p + 3] << 24);
                var size = data[p + 4] | (data[p + 5] << 8) | (data[p + 6] << 16) | (data[p + 7] << 24);
                var payload = p + 8;
                if (fourcc == 0x584E3856) // "VP8X"
                {
                    if (payload + 10 > data.Length) break;
                    int w = (data[payload + 4] | (data[payload + 5] << 8) | (data[payload + 6] << 16)) + 1;
                    int h = (data[payload + 7] | (data[payload + 8] << 8) | (data[payload + 9] << 16)) + 1;
                    return Set(w, h, out aspect);
                }

                if (fourcc == 0x20385056) // "VP8 "
                {
                    if (payload + 10 > data.Length) break;
                    if (data[payload + 3] == 0x9D && data[payload + 4] == 0x01 && data[payload + 5] == 0x2A)
                    {
                        int w = (data[payload + 6] | (data[payload + 7] << 8)) & 0x3FFF;
                        int h = (data[payload + 8] | (data[payload + 9] << 8)) & 0x3FFF;
                        return Set(w, h, out aspect);
                    }
                }

                if (fourcc == 0x4C385056) // "VP8L"
                {
                    if (payload + 5 > data.Length) break;
                    if (data[payload] == 0x2F)
                    {
                        var bits = data[payload + 1] | (data[payload + 2] << 8) | (data[payload + 3] << 16) | (data[payload + 4] << 24);
                        int w = (bits & 0x3FFF) + 1;
                        int h = ((bits >> 14) & 0x3FFF) + 1;
                        return Set(w, h, out aspect);
                    }
                }

                if (size < 0 || size > data.Length)
                {
                    break;
                }

                p = payload + size + (size & 1);
            }
        }

        // AVIF/HEIF：扫 ISO-BMFF 的 ispe 盒（版本+标志 4 字节，随后大端宽高）。
        var ispe = FindIspe(data);
        if (ispe >= 0 && ispe + 12 <= data.Length)
        {
            int w = ReadBigEndian(data, ispe + 4);
            int h = ReadBigEndian(data, ispe + 8);
            if (Set(w, h, out aspect))
            {
                return true;
            }
        }

        // JPEG：逐段扫描，遇到 SOF0..SOF3/SOF5..SOF7/SOF9..SOF15 就有尺寸。
        if (data[0] == 0xFF && data[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < data.Length)
            {
                if (data[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var marker = data[i + 1];
                if (marker is 0xD8 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    i += 2;
                    continue;
                }

                if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                {
                    int h = (data[i + 5] << 8) | data[i + 6];
                    int w = (data[i + 7] << 8) | data[i + 8];
                    return Set(w, h, out aspect);
                }

                var length = (data[i + 2] << 8) | data[i + 3];
                if (length < 2)
                {
                    break;
                }

                i += 2 + length;
            }
        }

        return false;
    }

    private static bool Set(int width, int height, out double aspect)
    {
        aspect = 0;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        aspect = (double)width / height;
        return true;
    }

    /// <summary>找到 ISO-BMFF 里 ispe 盒的盒尾（其后依次是版本+标志、宽、高），找不到返回 -1。</summary>
    private static int FindIspe(byte[] data)
    {
        for (var i = 0; i + 16 <= data.Length; i++)
        {
            if (data[i] == 0x69 && data[i + 1] == 0x73 && data[i + 2] == 0x70 && data[i + 3] == 0x65)
            {
                return i + 4;
            }
        }

        return -1;
    }

    private static int ReadBigEndian(byte[] data, int offset) =>
        (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

    private static Bitmap? LoadAsset(string path)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(path));
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<Bitmap?> LoadRemoteAsync(string url, int decodeWidth)
    {
        try
        {
            var file = CachePath(url);
            if (File.Exists(file))
            {
                var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                var bmp = await Task.Run(() => Decode(bytes, decodeWidth)).ConfigureAwait(false);
                if (bmp is not null)
                {
                    return bmp;
                }

                TryDelete(file);
            }

            var data = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
            if (data.Length == 0)
            {
                return null;
            }

            try
            {
                System.IO.Directory.CreateDirectory(CacheDirectory);
                await File.WriteAllBytesAsync(file, data).ConfigureAwait(false);
            }
            catch
            {
                // 磁盘缓存尽力而为
            }

            return await Task.Run(() => Decode(data, decodeWidth)).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap? Decode(byte[] bytes, int decodeWidth)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            return decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch
        {
            // 忽略
        }
    }

    private static string CachePath(string url)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(url));
        var name = Convert.ToHexString(hash).ToLowerInvariant();
        return Path.Combine(CacheDirectory, name + ".img");
    }

    /// <summary>
    /// 带磁盘缓存的原始字节，供内嵌网页取图：命中缓存直接读文件，未命中才下载并落盘。
    /// <see cref="ReadBytesAsync"/> 每次都重新下载，长条带里几百页会把服务器打爆。
    /// </summary>
    public static async Task<byte[]?> ReadCachedBytesAsync(string? source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        if (!source.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadBytesAsync(source, ct).ConfigureAwait(false);
        }

        var file = CachePath(source);
        try
        {
            if (File.Exists(file))
            {
                return await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 缓存文件读不了就当作未命中。
        }

        var data = await DownloadBytesAsync(source, ct).ConfigureAwait(false);
        if (data.Length == 0)
        {
            return null;
        }

        try
        {
            System.IO.Directory.CreateDirectory(CacheDirectory);
            await File.WriteAllBytesAsync(file, data, ct).ConfigureAwait(false);
        }
        catch
        {
            // 磁盘缓存尽力而为
        }

        return data;
    }

    /// <summary>丢掉某一页的磁盘缓存，网页里的「重试」按钮据此重新下载。</summary>
    public static void InvalidateCache(string source)
    {
        if (source.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(CachePath(source));
        }
    }

    public static async Task<byte[]> DownloadBytesAsync(string url, CancellationToken ct = default)
    {
        // 复用共享的 HttpClient：以前每次 new 一个，整话并行翻译时几页同时下载会
        // 各自握着一套连接池，既慢又把端口耗尽。
        return await Http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 任意受支持来源的原始字节：内置 <c>avares://</c> 资源、本地文件或远程页面。
    /// OCR 环节需要它——那里要的是像素而不是 Bitmap。
    /// </summary>
    public static async Task<byte[]?> ReadBytesAsync(string? source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        if (source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(source);
            await using var stream = AssetLoader.Open(uri);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            return buffer.ToArray();
        }

        if (File.Exists(source))
        {
            return await File.ReadAllBytesAsync(source, ct).ConfigureAwait(false);
        }

        if (source.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return await DownloadBytesAsync(source, ct).ConfigureAwait(false);
        }

        return null;
    }
}
