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
    /// 只把「大图」从缓存里放掉：条漫一页十几 MB，书架封面不到 1MB。读者退出阅读器时
    /// 调用，既回收了页面位图，又不会让书架上的封面重新解码一遍。
    /// </summary>
    public static void TrimLarge(long thresholdBytes = 4L * 1024 * 1024)
    {
        var removed = 0;
        foreach (var pair in Memory)
        {
            if (!pair.Value.IsCompletedSuccessfully || pair.Value.Result is not { } bitmap)
            {
                continue;
            }

            var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
            if (bytes < thresholdBytes)
            {
                continue;
            }

            if (Memory.TryRemove(pair.Key, out _))
            {
                LastUse.TryRemove(pair.Key, out _);
                removed++;
            }
        }

        if (removed > 0)
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
    }

    /// <summary>
    /// 诊断用：当前内存缓存里活着的位图总量。只在 SUWAYOMI_MEMTRACE=1 时被 App 的定时器调用。
    /// </summary>
    public static (int Entries, int Alive, long Bytes) MemoryStats()
    {
        var alive = 0;
        long bytes = 0;
        foreach (var pair in Memory)
        {
            if (!pair.Value.IsCompletedSuccessfully || pair.Value.Result is not { } bitmap)
            {
                continue;
            }

            alive++;
            bytes += (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
        }

        return (Memory.Count, alive, bytes);
    }

    /// <summary>诊断用：SUWAYOMI_MEMTRACE=1 时把一行事件追加到 /tmp/memtrace.log。</summary>
    public static void Trace(string message)
    {
        if (Environment.GetEnvironmentVariable("SUWAYOMI_MEMTRACE") != "1")
        {
            return;
        }

        try
        {
            File.AppendAllText("/tmp/memtrace.log", $"{DateTime.Now:HH:mm:ss} {message}\n");
        }
        catch (Exception)
        {
            // 诊断输出失败不该影响阅读。
        }
    }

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
            LastUse[key] = Interlocked.Increment(ref _useClock);
            return cached;
        }

        var task = LoadRemoteAsync(source, decodeWidth);
        Memory[key] = task;
        LastUse[key] = Interlocked.Increment(ref _useClock);

        // 原本只有「设置 → 清空图片缓存」会碰 Memory，于是每读过一页就永久多一条位图：
        // 条带的 Release() 只把 StripPage.Image 置空，位图仍被这张表按 URL 持有，
        // 内存随阅读量单调增长。这里按解码宽度的像素预算做 LRU 淘汰。
        TrimMemory();
        return task;
    }

    /// <summary>内存位图表的预算（字节）。只算已解码完成的位图；在途任务不计入。</summary>
// 缓存上限只管「解码出来的位图」。阅读器一页原生尺寸的条漫约 7.5MB，
    // 224MB 等于把 30 页常驻——而重新解码一页磁盘缓存只要几十毫秒。
    // 128MB 大致是 17 页，滚动手感不变，常驻少一百兆。
    private const long MemoryBudgetBytes = 128L * 1024 * 1024;

    /// <summary>每次淘汰循环最多丢多少个条目，避免一次插入触发长时间遍历。</summary>
    private const int TrimBatch = 24;

    /// <summary>每个缓存键最后一次被取用的序号，越小越旧。</summary>
    private static readonly ConcurrentDictionary<string, long> LastUse = new();
    private static long _useClock;

    /// <summary>
    /// 当前内存表里已解码位图占用的总字节数（按像素宽度 × 高度 × 4 估算）。
    /// 在途任务与失败结论（null）不占像素，直接跳过。
    /// </summary>
    private static long MemoryFootprintBytes()
    {
        long total = 0;
        foreach (var entry in Memory)
        {
            if (!entry.Value.IsCompletedSuccessfully)
            {
                continue;
            }

            if (entry.Value.Result is { } bitmap)
            {
                total += (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
            }
        }

        return total;
    }

    /// <summary>
    /// 按 LRU 顺序淘汰，直到已解码位图回到预算之内。正在显示的那几页会由条带的加载窗口
    /// 重新取回（磁盘缓存命中，几乎瞬间），所以这里不需要知道谁「正在用」。
    /// </summary>
    private static void TrimMemory()
    {
        if (MemoryFootprintBytes() <= MemoryBudgetBytes)
        {
            return;
        }

        var victims = LastUse
            .OrderBy(pair => pair.Value)
            .Take(TrimBatch)
            .ToList();

        var dropped = false;
        foreach (var (key, _) in victims)
        {
            LastUse.TryRemove(key, out _);
            if (Memory.TryRemove(key, out var task) && task.IsCompletedSuccessfully)
            {
                dropped = true;
            }
        }

        if (!dropped)
        {
            return;
        }

        // 位图是 Skia 托管内存，必须真的回收才能让 RSS 回落。
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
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
            var file = CachePath(source);
            if (!File.Exists(file))
            {
                return false;
            }

            // 磁盘上躺着半张图（上次连接断掉留下的）时不能算「已缓存」：
            // 轨道会把它点亮成已加载，浏览器取图却发现是坏的，读者看到的就是
            // 「格子亮着、图片空白」。校验失败顺手删掉，下次取图自然重新下载。
            if (!IsCompleteImageFile(file))
            {
                TryDelete(file);
                return false;
            }

            return true;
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
        if (TryReadSize(data, out var width, out var height))
        {
            aspect = (double)width / height;
            return true;
        }

        aspect = 0;
        return false;
    }

    /// <summary>
    /// 只读文件头、不解码像素的尺寸探测。解码前用它判断「目标宽度是否真的比原图窄」，
    /// 避免把窄图放大成更大的位图。
    /// </summary>
    private static bool TryReadSize(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 26)
        {
            return false;
        }

        // PNG：8 字节签名 + IHDR，宽高是大端 32 位。
        if (data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            var w = ReadBigEndian(data, 16);
            var h = ReadBigEndian(data, 20);
            return Set(w, h, out width, out height);
        }

        // GIF：逻辑屏幕宽高是小端 16 位。
        if (data[0] == 0x47 && data[1] == 0x49 && data[2] == 0x46)
        {
            int w = data[6] | (data[7] << 8);
            int h = data[8] | (data[9] << 8);
            return Set(w, h, out width, out height);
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
                    return Set(w, h, out width, out height);
                }

                if (fourcc == 0x20385056) // "VP8 "
                {
                    if (payload + 10 > data.Length) break;
                    if (data[payload + 3] == 0x9D && data[payload + 4] == 0x01 && data[payload + 5] == 0x2A)
                    {
                        int w = (data[payload + 6] | (data[payload + 7] << 8)) & 0x3FFF;
                        int h = (data[payload + 8] | (data[payload + 9] << 8)) & 0x3FFF;
                        return Set(w, h, out width, out height);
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
                        return Set(w, h, out width, out height);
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
            if (Set(w, h, out width, out height))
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
                    return Set(w, h, out width, out height);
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

    private static bool Set(int width, int height, out int pixelWidth, out int pixelHeight)
    {
        pixelWidth = width;
        pixelHeight = height;
        return width > 0 && height > 0;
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
                // 缓存里躺着的可能是上次截断的半张图：结构对上才拿去解码。
                if (IsCompleteImage(bytes))
                {
                    var cached = await Task.Run(() => Decode(bytes, decodeWidth)).ConfigureAwait(false);
                    if (cached is not null)
                    {
                        return cached;
                    }
                }

                TryDelete(file);
            }

            var data = await DownloadCompleteAsync(url, CancellationToken.None).ConfigureAwait(false);
            if (data is null || data.Length == 0)
            {
                return null;
            }

            await WriteCacheFileAsync(file, data, CancellationToken.None).ConfigureAwait(false);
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

            // 图源的实际宽度常常小于请求的解码宽度（条漫页大多只有 850~1088 宽）。
            // DecodeToWidth 在这种情况下会把原图放大到目标宽度：像素数按平方膨胀，
            // 换来的只是渲染时再缩回去——一页 1600 宽的白底图就是 20MB 上下的位图。
            // 所以只在「确实需要缩小」时才走缩放解码，否则按原始尺寸解。
            var needShrink = decodeWidth > 0 &&
                             TryReadSize(bytes, out var sourceWidth, out _) &&
                             sourceWidth > decodeWidth;

            return needShrink ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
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
                var cached = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                // 缓存里的字节先过两关：源站出错时常常回一个 200 的错误页；连接被掐断时
                // 又会把半张图当完整响应发下来——这两种一旦落盘，之后每次打开都拿到同一份
                // 坏文件，只有带 r= 的重试才会把它清掉。
                if (LooksLikeImage(cached) && IsCompleteImage(cached))
                {
                    return cached;
                }

                TryDelete(file);
            }
        }
        catch
        {
            // 缓存文件读不了就当作未命中。
        }

        var data = await DownloadCompleteAsync(source, ct).ConfigureAwait(false);
        if (data is null || !LooksLikeImage(data))
        {
            return null;
        }

        await WriteCacheFileAsync(file, data, ct).ConfigureAwait(false);
        return data;
    }

    /// <summary>
    /// 很便宜的一次体检：只判断「这堆字节像不像图片」。源站 200 回来的 HTML/JSON 错误页
    /// 一旦进了磁盘缓存，之后每次打开都解不出来；认不出的二进制仍然放行，免得把少见格式误杀。
    /// </summary>
    private static bool LooksLikeImage(byte[] bytes)
    {
        if (bytes.Length < 12)
        {
            return false;
        }

        var i = bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        while (i < bytes.Length
            && (bytes[i] == (byte)' ' || bytes[i] == (byte)'\r' || bytes[i] == (byte)'\n' || bytes[i] == (byte)'\t'))
        {
            i++;
        }

        if (i >= bytes.Length)
        {
            return false;
        }

        var first = bytes[i];
        return first != (byte)'<' && first != (byte)'{' && first != (byte)'[';
    }

    /// <summary>
    /// 比 <see cref="LooksLikeImage"/> 更严的一关：确认这堆字节是不是「完整」的图片。
    /// 图源（以及中转的服务器）常常在连接断掉时把半张图当成完整响应发下来，字节头
    /// 是合法 PNG/JPEG，浏览器却只画得出上半截，剩下的永远空白。这里按容器的
    /// 结束标记判定：PNG 要有 IEND，JPEG 要以 FFD9 收尾，GIF 以 0x3B 收尾，
    /// WebP 的 RIFF 长度要和文件长度对上。认不出的格式放行，交给解码器。
    /// </summary>
    public static bool IsCompleteImage(byte[] bytes)
    {
        if (bytes.Length < 16)
        {
            return false;
        }

        if (bytes[0] == 0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G')
        {
            return HasTail(bytes, PngEnd, 16);
        }

        if (bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var end = bytes.Length - 1;
            while (end > 1 && bytes[end] == 0x00)
            {
                end--;
            }

            return bytes[end] == 0xD9 && bytes[end - 1] == 0xFF;
        }

        if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
        {
            return bytes[^1] == 0x3B;
        }

        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F')
        {
            // 声明的长度比文件还长，说明尾部丢了；末尾多出来的填充字节可以不管。
            var declared = BitConverter.ToInt32(bytes, 4) + 8L;
            return declared <= bytes.Length;
        }

        return true;
    }

    /// <summary>
    /// 磁盘缓存的完整性抽查：只读文件头 16 字节和尾部 64 字节，不解码、不整读，
    /// 结果按「路径 + 长度 + 修改时间」记住，轨道每次推状态都能便宜地调用。
    /// </summary>
    private static bool IsCompleteImageFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 16)
            {
                return false;
            }

            var stamp = (info.Length, info.LastWriteTimeUtc);
            if (CacheCheck.TryGetValue(path, out var known) && known.Stamp == stamp)
            {
                return known.Ok;
            }

            var ok = ProbeCompleteFile(path, info.Length);
            CacheCheck[path] = (stamp, ok);
            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static bool ProbeCompleteFile(string path, long length)
    {
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[16];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (read < 16)
        {
            return false;
        }

        var tailLength = (int)Math.Min(64, length);
        var tail = new byte[tailLength];
        stream.Seek(-tailLength, SeekOrigin.End);
        stream.ReadExactly(tail);

        if (head[0] == 0x89 && head[1] == (byte)'P' && head[2] == (byte)'N' && head[3] == (byte)'G')
        {
            return HasTail(tail, PngEnd, 32);
        }

        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            return HasTail(tail, JpegEnd, 16);
        }

        if (head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F')
        {
            return tail[^1] == 0x3B;
        }

        if (head[0] == (byte)'R' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'F')
        {
            var declared = BitConverter.ToInt32(head[4..8]) + 8L;
            return declared <= length;
        }

        return true;
    }

    private static readonly byte[] JpegEnd = { 0xFF, 0xD9 };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        string,
        ((long Length, DateTime Write) Stamp, bool Ok)> CacheCheck = new();

    private static readonly byte[] PngEnd = { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 };

    private static bool HasTail(byte[] bytes, byte[] tail, int window)
    {
        var limit = Math.Max(0, bytes.Length - window);
        for (var start = bytes.Length - tail.Length; start >= limit; start--)
        {
            var match = true;
            for (var k = 0; k < tail.Length; k++)
            {
                if (bytes[start + k] != tail[k])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 先写临时文件再整体改名：调用方可能中途取消（换话、关页面），直接写目标文件
    /// 会留下一个「头部合法、尾部缺失」的半张图，之后每次打开都只画得出上半截。
    /// </summary>
    private static async Task WriteCacheFileAsync(string file, byte[] data, CancellationToken ct)
    {
        try
        {
            System.IO.Directory.CreateDirectory(CacheDirectory);
            var temp = file + ".part";
            await File.WriteAllBytesAsync(temp, data, ct).ConfigureAwait(false);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            // 磁盘缓存尽力而为
        }
    }

    /// <summary>取一张完整的图：图源偶发截断时重试几次，别把半张图写进缓存。</summary>
    private static async Task<byte[]?> DownloadCompleteAsync(string url, CancellationToken ct, int attempts = 3)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            byte[] data;
            try
            {
                data = await DownloadBytesAsync(url, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (attempt == attempts)
                {
                    return null;
                }

                await Task.Delay(200 * attempt, ct).ConfigureAwait(false);
                continue;
            }

            if (IsCompleteImage(data))
            {
                return data;
            }

            if (attempt < attempts)
            {
                await Task.Delay(200 * attempt, ct).ConfigureAwait(false);
            }
        }

        return null;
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
            var remote = await DownloadCompleteAsync(source, ct).ConfigureAwait(false);
            return remote;
        }

        return null;
    }

    /// <summary>
    /// 只读文件头拿像素尺寸，不解码整幅图。网页渲染没有 Avalonia 位图可量，
    /// 排版又需要真实宽高比，所以预取到字节后就在这里量一次。
    /// 认不出格式返回 false，调用方沿用已知比例或占位比例。
    /// </summary>
    public static bool TryReadPixelSize(byte[] bytes, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (bytes.Length < 26)
        {
            return false;
        }

        // PNG：IHDR 紧跟在 8 字节签名之后，宽高各 4 字节大端。
        if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            return width > 0 && height > 0;
        }

        // JPEG：扫到 SOFn 段取宽高。
        if (bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < bytes.Length)
            {
                if (bytes[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var marker = bytes[i + 1];
                if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    i += 2;
                    continue;
                }

                var length = (bytes[i + 2] << 8) | bytes[i + 3];
                if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                {
                    height = (bytes[i + 5] << 8) | bytes[i + 6];
                    width = (bytes[i + 7] << 8) | bytes[i + 8];
                    return width > 0 && height > 0;
                }

                if (length < 2)
                {
                    return false;
                }

                i += 2 + length;
            }

            return false;
        }

        // WebP：只有 VP8X（扩展格式）头部直接写宽高；VP8/VP8L 要先解码流，放弃。
        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P'
            && bytes[12] == (byte)'V' && bytes[13] == (byte)'P' && bytes[14] == (byte)'8' && bytes[15] == (byte)'X')
        {
            width = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
            height = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
            return width > 0 && height > 0;
        }

        return false;
    }
}
