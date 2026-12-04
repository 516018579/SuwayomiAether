using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AnimeJaNaiSharp;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Suwayomi.Client.Services;

/// <summary>
/// AnimeJaNai 2× 动漫超分（AnimeJaNaiSharp：纯托管 SimdOnnx 推理，无原生依赖）。
///
/// 两个模型都内嵌在程序集里，不需要用户下载：
/// - <c>balanced</c> = 2x_AnimeJaNai_HD_V3_Compact，画质/速度均衡；
/// - <c>low</c>      = 2x_AnimeJaNai_SD_V1beta34_Compact，面向低分辨率片源。
///
/// 自动挡按源图宽度选模型：宽 &lt; <see cref="AutoLowWidth"/> 用低分模型，否则均衡模型。
///
/// 推理一页（1088×1788）在本机约 5 秒，所以这里不做「解码前同步超分」：页面先显示原图，
/// 超分在后台串行跑完后再原位换成 2× 位图（宽高比不变，不会跳版）。结果按
/// 「原图字节 + 模型」哈希落到 <c>data/sr</c>，再次打开同一话直接读盘。
/// </summary>
public static class SuperResolution
{
    public const string TierAuto = "auto";
    public const string TierBalanced = "balanced";
    public const string TierLow = "low";

    /// <summary>工具栏下拉里的「关闭」项：把推理关掉，页面回到原图。</summary>
    public const string TierOff = "off";

    /// <summary>自动挡的模型分界：源图宽度小于它就用低分模型。</summary>
    public const int AutoLowWidth = 1000;

    /// <summary>
    /// 2× 之后的总像素上限。条漫里偶有整话拼成的超长图（实测 690×18424），
    /// 2× 就是 200MB 位图、十几秒推理，收益全在「放大一张本来就很长的图」上，
    /// 直接跳过、保留原图。
    /// </summary>
    private const long MaxUpscaledPixels = 24L * 1024 * 1024;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    /// <summary>同一份源图（含当前挡位）正在推理的任务；用于把预热与真实请求合成一次。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<byte[]?>> InFlight = new(StringComparer.Ordinal);

    /// <summary>最近一次真实推理耗时的指数移动平均（毫秒）；它就是这台机器的 CPU 性能度量。</summary>
    private static double _averageUpscaleMs;

    private static readonly object StatsLock = new();
    private static readonly object ModelLock = new();

    private static AnimeJaNaiUpscaler? _balanced;
    private static AnimeJaNaiUpscaler? _low;
    private static bool _balancedFailed;
    private static bool _lowFailed;
    private static bool _wideLogged;

    /// <summary>阅读器会话内是否开启超分（由设置里的「自动开启超分」初始化，工具栏可切换）。</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>当前挡位：<see cref="TierAuto"/> / <see cref="TierBalanced"/> / <see cref="TierLow"/>。</summary>
    public static string Tier { get; set; } = TierAuto;

    public static string Label(string tier) => tier switch
    {
        TierBalanced => "均衡",
        TierLow => "低分",
        _ => "自动",
    };

    public static string ModelFor(int sourceWidth, string? tier = null)
    {
        var t = tier ?? Tier;
        return t switch
        {
            TierBalanced => TierBalanced,
            TierLow => TierLow,
            _ => sourceWidth < AutoLowWidth ? TierLow : TierBalanced,
        };
    }

    /// <summary>最近一次真实推理（不含缓存命中）的耗时毫秒数。</summary>
    public static double AverageUpscaleMilliseconds
    {
        get
        {
            lock (StatsLock)
            {
                return _averageUpscaleMs;
            }
        }
    }

    /// <summary>
    /// 建议预热多少页：用实测的每页推理耗时（CPU 性能的直接度量）和核数决定，
    /// 让「排队预热」的总时长控制在一轮快速滚动（约 24 秒）之内——排更多也追不上。
    /// 还没有实测数据时先按核数给保守值，跑过一两页后自动校准。
    /// </summary>
    public static int SuggestedAheadPages(int maxPages)
    {
        var cap = Math.Max(1, maxPages);
        var cores = Math.Max(1, Environment.ProcessorCount);
        var measured = AverageUpscaleMilliseconds;
        if (measured <= 0)
        {
            // 十核先给 6 页、四核给 3 页；上限仍是用户预加载数。
            return Math.Clamp((cores + 1) / 2, 2, Math.Min(cap, 8));
        }

        const double BudgetMs = 24000;
        var pages = (int)(BudgetMs / Math.Max(measured, 400));
        return Math.Clamp(pages, 2, Math.Min(cap, 12));
    }

    /// <summary>记一次真实推理耗时，作为后续判断预热页数的依据。</summary>
    private static void RecordUpscale(TimeSpan elapsed)
    {
        lock (StatsLock)
        {
            _averageUpscaleMs = _averageUpscaleMs <= 0
                ? elapsed.TotalMilliseconds
                : (_averageUpscaleMs * 0.7) + (elapsed.TotalMilliseconds * 0.3);
        }
    }

    private static string CacheDirectory
    {
        get
        {
            var dir = Path.Combine(AppPaths.DataRoot, "sr");
            AppPaths.Ensure(dir);
            return dir;
        }
    }

    /// <summary>
    /// 网页渲染模式取 <c>/p/{i}</c> 的响应体：已升级就返回升级后的 PNG，否则 null（宿主回原图）。
    /// </summary>
    public static async Task<byte[]?> GetUpgradedBytesAsync(string source, CancellationToken ct = default)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        // 预热（阅读器提前给预加载页排队）和网页 /p/ 的真实请求可能同时要同一页。
        // 同一份源图只排一次推理，后来的调用者等同一个结果；取消只影响等待者，
        // 不让已经排进队列的推理半途作废——它的结果还要落到缓存里给下一次用。
        var key = source + "\n" + Tier;
        var work = InFlight.GetOrAdd(key, _ => Task.Run(() => UpscaleCoreAsync(source)));
        try
        {
            return await work.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (work.IsCompleted)
            {
                InFlight.TryRemove(key, out _);
            }
        }
    }

    /// <summary>真正跑一次推理并写缓存；同一个 source 同时只会有一份在飞。</summary>
    private static async Task<byte[]?> UpscaleCoreAsync(string source)
    {
        try
        {
            var original = await ImageCache.ReadCachedBytesAsync(source, CancellationToken.None).ConfigureAwait(false);
            if (original is null || original.Length == 0)
            {
                return null;
            }

            var cached = TryReadCachedPng(original);
            if (cached is not null)
            {
                return cached;
            }

            var watch = Stopwatch.StartNew();
            var png = await Task.Run(() => UpscaleToPng(original), CancellationToken.None).ConfigureAwait(false);
            watch.Stop();
            if (png is not null)
            {
                RecordUpscale(watch.Elapsed);
            }

            if (png is null)
            {
                return null;
            }

            TryWriteCachedPng(original, png);
            return png;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 原生渲染取 2× 位图。推理串行，读到原来的解码宽度再解成显示尺寸。
    /// </summary>
    public static async Task<Bitmap?> GetUpgradedBitmapAsync(string source, int decodeWidth, CancellationToken ct = default)
    {
        var png = await GetUpgradedBytesAsync(source, ct).ConfigureAwait(false);
        if (png is null)
        {
            return null;
        }

        return await Task.Run(() =>
        {
            try
            {
                using var stream = new MemoryStream(png);
                return decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
            }
            catch
            {
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    private static string CacheFile(byte[] original, string model)
    {
        var hash = SHA1.HashData(Concat(original, System.Text.Encoding.ASCII.GetBytes("|" + model + "|2x")));
        return Path.Combine(CacheDirectory, Convert.ToHexString(hash).ToLowerInvariant() + ".png");
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var buffer = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, buffer, 0, a.Length);
        Buffer.BlockCopy(b, 0, buffer, a.Length, b.Length);
        return buffer;
    }

    private static int HeaderWidth(byte[] encoded)
    {
        try
        {
            using var stream = new MemoryStream(encoded);
            using var codec = SKCodec.Create(stream);
            return codec?.Info.Width ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static byte[]? TryReadCachedPng(byte[] original)
    {
        try
        {
            var width = HeaderWidth(original);
            if (width <= 0)
            {
                return null;
            }

            var file = CacheFile(original, ModelFor(width));
            if (!File.Exists(file))
            {
                return null;
            }

            var bytes = File.ReadAllBytes(file);

            // 只认完整的 PNG：写到一半的文件（上一次写到一半被杀、或与读取撞车）
            // 交给浏览器会解出下半截的「花屏」，宁可删掉重算。
            if (!IsCompletePng(bytes))
            {
                TryDelete(file);
                return null;
            }

            return bytes;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>PNG 结尾必须是 IEND 块：缺了它说明文件被截断，解码会出现半截花屏。</summary>
    private static bool IsCompletePng(byte[] bytes)
    {
        if (bytes is null || bytes.Length < 24)
        {
            return false;
        }

        // PNG 签名
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!bytes.AsSpan(0, 8).SequenceEqual(signature))
        {
            return false;
        }

        // 结尾 12 字节固定是「长度 0 + IEND + CRC」，CRC 不校验，只认块名。
        return bytes.AsSpan(bytes.Length - 8, 4).SequenceEqual("IEND"u8);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // 尽力而为
        }
    }

    private static void TryWriteCachedPng(byte[] original, byte[] png)
    {
        try
        {
            var width = HeaderWidth(original);
            if (width <= 0)
            {
                return;
            }

            // 先写临时文件再改名：读者翻回来时正好撞上一次写入，也不会读到写了一半的 PNG。
            var file = CacheFile(original, ModelFor(width));
            var temp = file + ".part";
            File.WriteAllBytes(temp, png);
            File.Move(temp, file, overwrite: true);
        }
        catch
        {
            // 磁盘缓存尽力而为
        }
    }

    /// <summary>把一张已编码图片做 2× 超分并编码成 PNG；不适用（过长/失败）时返回 null。</summary>
    private static byte[]? UpscaleToPng(byte[] encoded)
    {
        try
        {
            using var decoded = SKBitmap.Decode(encoded);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                return null;
            }

            // 推理输入/output 都按 BGRA 字节序读写，而 SKBitmap.Decode 常常给的是 RGBA8888：
            // 直接把它的像素当 BGRA 用会让输出的红蓝对调（粉色的花会变成蓝色），
            // 所以先统一转成 BGRA 再喂给模型。
            using var source = new SKBitmap(new SKImageInfo(
                decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            if (!decoded.CopyTo(source, SKColorType.Bgra8888))
            {
                return null;
            }

            var outPixels = (long)source.Width * 2 * source.Height * 2;
            if (outPixels > MaxUpscaledPixels)
            {
                if (!_wideLogged)
                {
                    _wideLogged = true;
                    Debug.WriteLine($"[sr] skip {source.Width}x{source.Height}: 2x would be {outPixels / 1000000.0:F1}MP");
                }

                return null;
            }

            var model = ModelFor(source.Width);
            var upscaler = GetUpscaler(model);
            if (upscaler is null)
            {
                return null;
            }

            var stride = source.RowBytes;
            var pixels = new byte[(long)stride * source.Height];
            Marshal.Copy(source.GetPixels(), pixels, 0, pixels.Length);

            var sw = Stopwatch.StartNew();
            SuperResolutionResult result;
            Gate.Wait();
            try
            {
                result = upscaler.Upscale(pixels, source.Width, source.Height, stride, ImagePixelFormat.Bgra32);
            }
            finally
            {
                Gate.Release();
            }

            Debug.WriteLine($"[sr] {model} {source.Width}x{source.Height} -> {result.Width}x{result.Height} in {sw.ElapsedMilliseconds}ms");
            return EncodePng(result);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[sr] upscale failed: {ex.Message}");
            return null;
        }
    }

    private static byte[]? EncodePng(SuperResolutionResult result)
    {
        try
        {
            var handle = GCHandle.Alloc(result.Pixels, GCHandleType.Pinned);
            try
            {
                var info = new SKImageInfo(result.Width, result.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var bitmap = new SKBitmap();
                if (!bitmap.InstallPixels(info, handle.AddrOfPinnedObject(), result.Stride))
                {
                    return null;
                }

                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                return data?.ToArray();
            }
            finally
            {
                handle.Free();
            }
        }
        catch
        {
            return null;
        }
    }

    private static AnimeJaNaiUpscaler? GetUpscaler(string model)
    {
        lock (ModelLock)
        {
            if (model == TierLow)
            {
                if (_low is not null || _lowFailed)
                {
                    return _low;
                }

                return _low = Load(
                    "SD V1beta34 Compact",
                    AnimeJaNaiSharp.SDV1Beta34Compact.SDV1Beta34CompactModel.Create,
                    () => _lowFailed = true);
            }

            if (_balanced is not null || _balancedFailed)
            {
                return _balanced;
            }

            return _balanced = Load(
                "HD V3 Compact",
                AnimeJaNaiSharp.HDV3Compact.HDV3CompactModel.Create,
                () => _balancedFailed = true);
        }
    }

    private static AnimeJaNaiUpscaler? Load(
        string name, Func<AnimeJaNaiOptions, AnimeJaNaiUpscaler> create, Action onFail)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            var upscaler = create(new AnimeJaNaiOptions
            {
                ThreadCount = 0,
                TileSize = 512,
                TileOverlap = 32,
            });
            Debug.WriteLine($"[sr] loaded {name} in {sw.ElapsedMilliseconds}ms backend={upscaler.Backend} {upscaler.DeviceName}");
            return upscaler;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[sr] load {name} failed: {ex.Message}");
            onFail();
            return null;
        }
    }
}
