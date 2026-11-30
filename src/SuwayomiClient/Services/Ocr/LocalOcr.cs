using System.Text;
using System.Text.RegularExpressions;
using SkiaSharp;
using SS.PaddleOCR;
using SS.PaddleOCR.Models.ChineseV6Small;
using SS.PaddleOCR.Models.KoreanV5Mobile;

namespace Suwayomi.Client.Services.Ocr;

/// <summary>一条识别出的文本行，使用归一化的页面坐标（0..1）。</summary>
public sealed record OcrLine(string Text, double X, double Y, double W, double H, bool Vertical)
{
    public double Right => X + W;

    public double Bottom => Y + H;

    public double CenterY => Y + (H / 2);

    public double CenterX => X + (W / 2);
}

/// <summary>
/// 离线 OCR：统一用 SS.PaddleOCR（纯 C# 推理，源码在 D:\Project\SimdPaddleOCR 工作区）。
/// 中英日用 PP-OCRv6 small 模型（ChineseV6Small 包内嵌），韩文用 PP-OCRv5 韩文模型（KoreanV5Mobile 包内嵌），
/// 两套模型都在程序集里，不依赖任何磁盘 onnx 文件，也不需要原生二进制或系统语言包。
/// 文字与气泡框都由模型给出，因此用纯文本模型也能完成翻译这一步，而不必消耗视觉 token。
/// </summary>
public static partial class LocalOcr
{
    /// <summary>默认模型语言标记（设置里没选或选 auto 时用它）。</summary>
    public const string ModelTag = "zh";

    private const int MinLinePixels = 6;
    private const int MaxBlocksPerBubble = 5;
    private const int MaxBlockChars = 160;

    /// <summary>
    /// SS.PaddleOCR 的 RecognitionScore 是「每字符胜出概率的均值」，取值 0..1：
    /// 清晰文字 0.99+，轻到重度模糊、低对比度也仍在 0.85 以上，分格线/网点之类的假检测只有 0.2 上下。
    /// 所以阈值压在 0.30，主要靠它挡掉图上没有文字时的乱码，真字交给后面的字形过滤。
    /// </summary>
    private const double MinPaddleScore = 0.30;

    /// <summary>中文模型认出的汉字达到这个数，就认为这页确实是中文（言下之意：韩文模型那遍不用再兜了）。</summary>
    private const int MinHanToTrustChinese = 6;

    /// <summary>韩文模型至少要读出这么多谚文，才认定这页是韩文、值得用它（否则换中文模型兜底）。</summary>
    private const int MinHangulToTrustKorean = 3;

    /// <summary>检测框常被误认成这些装饰符号（网点、边框、拟声框），整行都是它们就丢掉。</summary>
    private const string NoiseGlyphs = "□■◻◼▢▣○●◯◉◎△▲▽▼◇◆☆★∨∧|｜¦";

    /// <summary>
    /// OCR 并发闸门：上限来自设置页的「OCR 最大并发数」，默认 1（逐页串行）。
    /// 单个引擎实例不能同时跑两页，所以并发是靠池化多个实例撑起来的。
    /// </summary>
    private static readonly ConcurrencyGate Gate = new(1);

    /// <summary>空闲引擎池：每种语言最多留 <see cref="ConcurrencyGate.Limit"/> 个实例，超出的让 GC 回收。</summary>
    private static readonly object PoolSync = new();
    private static readonly Dictionary<string, List<OcrEngine>> EnginePool = new(StringComparer.Ordinal);

    /// <summary>每个语言标记一个引擎，按需加载：中文引擎在启动时预热，韩文引擎第一次遇到韩漫时才建。</summary>
    private static readonly Dictionary<string, Lazy<Task<OcrEngine?>>> Engines = new(StringComparer.Ordinal)
    {
        ["zh"] = new(() => CreateEngineAsync("zh"), LazyThreadSafetyMode.ExecutionAndPublication),
        ["ko"] = new(() => CreateEngineAsync("ko"), LazyThreadSafetyMode.ExecutionAndPublication)
    };

    public static IReadOnlyList<string> AvailableLanguages { get; } = ["zh", "ko"];

    /// <summary>OCR 引擎创建成功后为 true。</summary>
    public static bool IsAvailable => _available;

    private static volatile bool _available = true;

    public static string AvailabilityLabel => IsAvailable
        ? "PaddleOCR v6（中英日）/ v5（韩）"
        : "OCR 模型加载失败";

    /// <summary>提前加载默认模型，避免第一次翻译时才开始等待；预热出来的实例直接进池待用。</summary>
    public static async Task WarmupAsync()
    {
        var engine = await Engines[ModelTag].Value.ConfigureAwait(false);
        if (engine is not null)
        {
            ReturnEngine(ModelTag, engine);
        }
    }

    /// <summary>
    /// 显式选择优先；选 auto 时先看原文语言，原文语言也是 auto 就用设置页里指定的那套模型
    /// （默认韩文：韩文页在中文模型下几乎什么都认不出，反过来中文页交给韩文模型试一遍代价也不大）。
    /// </summary>
    public static string ResolveTag(string? preferred, string? sourceLanguage)
    {
        var tag = preferred?.Trim().ToLowerInvariant();
        if (tag is "zh" or "ko")
        {
            return tag;
        }

        var language = sourceLanguage?.Trim() ?? string.Empty;
        if (language.Contains('韩') ||
            language.Equals("ko", StringComparison.OrdinalIgnoreCase) ||
            language.Equals("korean", StringComparison.OrdinalIgnoreCase))
        {
            return "ko";
        }

        // 原文语言也是 auto：先用设置页选的那套模型（见 RecognizeAutoAsync 里的互补兜底）。
        return IsAutomatic(preferred) && IsAutomatic(sourceLanguage) ? AutoTag : ModelTag;
    }

    /// <summary>执行 OCR，返回合并并归一化后的文本块。</summary>
    public static async Task<(IReadOnlyList<OcrLine> Lines, int Width, int Height)> RecognizeAsync(
        byte[] image,
        string tag,
        CancellationToken ct = default)
    {
        if (image.Length == 0)
        {
            return (Array.Empty<OcrLine>(), 0, 0);
        }

        ct.ThrowIfCancellationRequested();

        // 先拿执行位再借引擎：上限是 1 时，第二个调用者连模型都不用碰就在队列里等着了。
        await Gate.EnterAsync(ct).ConfigureAwait(false);
        var key = AvailableLanguages.Contains(tag) ? tag : ModelTag;

        try
        {
            var engine = await RentEngineAsync(key).ConfigureAwait(false);

            try
            {
                // 解码与推理都是同步的重活；整话并排翻译时若留在调用线程上，会把 UI 线程占满，
                // 读者这时滚动页面就会一顿一顿的。扔到线程池上跑，UI 线程只管画。
                var box = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();

                    using var bitmap = SKBitmap.Decode(image)
                        ?? throw new InvalidOperationException("无法解码这一页的图片。");

                    return (Lines: engine.Detect(bitmap, ct), Width: bitmap.Width, Height: bitmap.Height);
                }, ct).ConfigureAwait(false);

                return (PostProcess(box.Lines, box.Width, box.Height, engine.MinScore), box.Width, box.Height);
            }
            finally
            {
                ReturnEngine(key, engine);
            }
        }
        finally
        {
            Gate.Exit();
        }
    }

    /// <summary>
    /// 选好语言标记再识别。显式选了 zh / ko 就只用那一套模型；都选 auto 时先按设置页指定的那套跑，
    /// 读不出它的招牌字符（韩文模型 → 一句谚文都没有；中英日模型 → 既没汉字也没谚文）再换另一套重试，
    /// 谁读出的字母更多就用谁。
    /// </summary>
    public static async Task<(IReadOnlyList<OcrLine> Lines, int Width, int Height, string Tag)> RecognizeAutoAsync(
        byte[] image,
        string? preferred,
        string? sourceLanguage,
        CancellationToken ct = default)
    {
        var tag = ResolveTag(preferred, sourceLanguage);
        var automatic = IsAutomatic(preferred) && IsAutomatic(sourceLanguage);
        var (lines, width, height) = await RecognizeAsync(image, tag, ct).ConfigureAwait(false);

        if (!automatic)
        {
            return (lines, width, height, tag);
        }

        if (tag == "ko" && HangulCount(lines) < MinHangulToTrustKorean)
        {
            // 一句谚文都没读出来，多半这页不是韩文（中文页只剩站名水印、英文页被读成一堆乱字母），
            // 换中英日模型再试一次 —— 它认得汉字，也认得拉丁字母。
            var (chinese, _, _) = await RecognizeAsync(image, ModelTag, ct).ConfigureAwait(false);

            // 中文模型读出了像样的汉字，或者单纯读出的字母更多，说明这页确实是它更拿手。
            if (HanCount(chinese) >= MinHanToTrustChinese || LetterCount(chinese) > LetterCount(lines))
            {
                return (chinese, width, height, ModelTag);
            }
        }
        else if (tag == ModelTag && HanCount(lines) < MinHanToTrustChinese && HangulCount(lines) < MinHangulToTrustKorean)
        {
            // 反过来：先跑中英日模型却既没汉字也没谚文（韩文页、英文页都会这样），
            // 换韩文模型试一次；只有它多读出谚文、字母也更多，才采用。
            var (korean, _, _) = await RecognizeAsync(image, "ko", ct).ConfigureAwait(false);
            if (HangulCount(korean) > HangulCount(lines) && LetterCount(korean) > LetterCount(lines))
            {
                return (korean, width, height, "ko");
            }
        }

        return (lines, width, height, tag);
    }

    private static bool IsAutomatic(string? preferred) =>
        string.IsNullOrWhiteSpace(preferred) || preferred.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase);

    /// <summary>认出多少汉字：够多说明这一页确实是中文，不必再去试韩文模型。</summary>
    private static int HanCount(IReadOnlyList<OcrLine> lines)
    {
        var total = 0;
        foreach (var line in lines)
        {
            foreach (var ch in line.Text)
            {
                if (ch is >= '一' and <= '鿿')
                {
                    total++;
                }
            }
        }

        return total;
    }

    /// <summary>认出多少个谚文，用来判断这一页到底是不是韩文。</summary>
    private static int HangulCount(IReadOnlyList<OcrLine> lines)
    {
        var total = 0;
        foreach (var line in lines)
        {
            foreach (var ch in line.Text)
            {
                if (ch is >= '가' and <= '힣')
                {
                    total++;
                }
            }
        }

        return total;
    }

    /// <summary>认出多少个字母（汉字、假名、谚文、拉丁字母都算），用来比较两套模型谁读得更像话。</summary>
    private static int LetterCount(IReadOnlyList<OcrLine> lines)
    {
        var total = 0;
        foreach (var line in lines)
        {
            foreach (var ch in line.Text)
            {
                if (char.IsLetter(ch))
                {
                    total++;
                }
            }
        }

        return total;
    }

    /// <summary>auto 时先用哪套模型（"ko" 韩文 / "zh" 中英日），由设置页「auto 时先用」决定。</summary>
    public static string AutoTag { get; private set; } = "ko";

    /// <summary>设置页改了并发数或 auto 偏好就调它：两项都立刻生效，不用重启。</summary>
    public static void Configure(int maxConcurrency, string? autoTag = null)
    {
        Gate.Limit = maxConcurrency;
        AutoTag = (autoTag?.Trim().ToLowerInvariant()) == ModelTag ? ModelTag : "ko";
    }

    /// <summary>
    /// 借一个引擎实例：池里有空闲的直接给，没有就现建一个。
    /// 同一个实例不能同时跑两页，所以「池里空着」和「并发数还没用满」是等价的。
    /// </summary>
    private static async Task<OcrEngine> RentEngineAsync(string key)
    {
        lock (PoolSync)
        {
            if (EnginePool.TryGetValue(key, out var idle) && idle.Count > 0)
            {
                var borrowed = idle[^1];
                idle.RemoveAt(idle.Count - 1);
                return borrowed;
            }
        }

        return await CreateEngineAsync(key).ConfigureAwait(false)
            ?? throw new InvalidOperationException("OCR 模型未能加载。");
    }

    /// <summary>
    /// 用完归还；池子容量按「所有语言合计」算，而不是每种语言各算一份 ——
    /// 每个实例都要独占一整套模型（十几到几十 MB），按语言分开计会把内存放大好几倍。
    /// </summary>
    private static void ReturnEngine(string key, OcrEngine engine)
    {
        lock (PoolSync)
        {
            var total = 0;
            var sameLanguage = 0;
            foreach (var pair in EnginePool)
            {
                total += pair.Value.Count;
                if (string.Equals(pair.Key, key, StringComparison.Ordinal))
                {
                    sameLanguage = pair.Value.Count;
                }
            }

            // 总容量按并发上限算；但每种语言至少留一个空闲实例，
            // 否则韩文模型每次归还都被丢掉、下次又要重新加载一遍模型。
            if (total < Gate.Limit || sameLanguage == 0)
            {
                if (!EnginePool.TryGetValue(key, out var idle))
                {
                    idle = [];
                    EnginePool[key] = idle;
                }

                idle.Add(engine);
                return;
            }
        }

        // 池子满了（上限被调小）：多出来的实例交给 GC 回收。
        // 不要在这里主动 Dispose —— 引擎内部持有推理会话，提前释放会让还在收尾的推理直接崩掉进程。
    }

    private static async Task<OcrEngine?> CreateEngineAsync(string tag)
    {
        try
        {
            var engine = OcrEngine.Create(await CreatePaddleEngineAsync(tag).ConfigureAwait(false));

            if (tag == ModelTag)
            {
                _available = true;
            }

            return engine;
        }
        catch (Exception ex)
        {
            if (tag == ModelTag)
            {
                _available = false;
            }

            System.Diagnostics.Debug.WriteLine($"OCR ({tag}) load failed: {ex}");
            return null;
        }
    }

    /// <summary>
    /// 一个语言的引擎：模型全都内嵌在模型包里（中英日 PP-OCRv6 small / 韩文 PP-OCRv5），
    /// 所以不需要 models 目录下的 onnx 文件，也就不依赖输出目录的相对路径。
    /// </summary>
    private static async Task<PaddleOcrAll> CreatePaddleEngineAsync(string tag)
    {
        var options = new PaddleOcrOptions
        {
            UseDirectionClassification = true,
            // 本机的 Vulkan 后端建图会失败再回落到 CPU（实测 Auto 反而比 Cpu 慢一倍），显式钉死 CPU。
            Detector = new PaddleOcrDetectorOptions
            {
                // 长边超过这个值才等比缩小，漫画页基本按原分辨率检测，小字不会先被缩没。
                LimitSideLength = 2000,
                Backend = OcrBackend.Cpu
            },
            Recognizer = new PaddleOcrRecognizerOptions { Backend = OcrBackend.Cpu },
            Classifier = new PaddleOcrClassifierOptions { Backend = OcrBackend.Cpu }
        };

        var bundle = tag == "ko" ? KoreanV5MobileModels.Default : ChineseV6SmallModels.Default;
        return await PaddleOcrAll.LoadAsync(bundle, options).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 后处理

    /// <summary>一条候选文本行：文字 + 分数（各引擎自己的尺度）+ 原图像素坐标。</summary>
    private readonly record struct RawLine(string Text, double Score, double X, double Y, double Width, double Height);

    private static IReadOnlyList<OcrLine> PostProcess(List<RawLine> detected, int width, int height, double minScore)
    {
        var raw = new List<OcrLine>(detected.Count);
        foreach (var block in detected)
        {
            var text = Clean(block.Text);
            var score = block.Score;
            if (text.Length == 0 || score < minScore)
            {
                continue;
            }

            // 检测器有时会把音效字或页面装饰误报成零散字形。
            if (text.Length < 2 && !char.IsLetter(text[0]))
            {
                continue;
            }

            if (text.Length <= 2 && text.All(char.IsAsciiDigit))
            {
                continue;
            }

            // 边框、网点、几何图形会被认成「□□」「口」这类符号，分数还很高，只能靠字形本身挡掉。
            if (IsNoiseGlyphs(text))
            {
                continue;
            }

            if (block.Width < MinLinePixels || block.Height < MinLinePixels)
            {
                continue;
            }

            var vertical = block.Height >= block.Width * 1.15 && text.Length >= 2;
            raw.Add(new OcrLine(
                text,
                block.X / width,
                block.Y / height,
                block.Width / width,
                block.Height / height,
                vertical));
        }

        return Merge(raw);
    }

    /// <summary>整行都是装饰符号（没有任何字母/假名/谚文）就当作误报。</summary>
    private static bool IsNoiseGlyphs(string text)
    {
        foreach (var ch in text)
        {
            if (NoiseGlyphs.Contains(ch))
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    // ------------------------------------------------------------------ 合并

    private static IReadOnlyList<OcrLine> Merge(List<OcrLine> lines)
    {
        if (lines.Count <= 1)
        {
            return lines;
        }

        var merged = new List<OcrLine>();
        merged.AddRange(MergeGroup(lines.Where(l => l.Vertical).ToList(), vertical: true));
        merged.AddRange(MergeGroup(lines.Where(l => !l.Vertical).ToList(), vertical: false));

        return merged
            .OrderBy(l => l.Y)
            .ThenByDescending(l => l.X)
            .ToList();
    }

    /// <summary>
    /// 把同一个气泡内相邻的行归为一组，使三列竖排的对话气泡
    /// 变成一个翻译块，而不是三段碎片。
    /// </summary>
    private static List<OcrLine> MergeGroup(List<OcrLine> lines, bool vertical)
    {
        if (lines.Count <= 1)
        {
            return lines;
        }

        // 竖排：从右到左。横排：从上到下。
        var ordered = vertical
            ? lines.OrderByDescending(l => l.CenterX).ThenBy(l => l.Y).ToList()
            : lines.OrderBy(l => l.Y).ThenBy(l => l.X).ToList();

        var groups = new List<List<OcrLine>>();
        foreach (var line in ordered)
        {
            List<OcrLine>? target = null;
            foreach (var group in groups)
            {
                if (group.Count >= MaxBlocksPerBubble)
                {
                    continue;
                }

                var chars = group.Sum(g => g.Text.Length) + line.Text.Length;
                if (chars > MaxBlockChars)
                {
                    continue;
                }

                var last = group[^1];
                if (vertical ? CanMergeVertical(last, line) : CanMergeHorizontal(last, line))
                {
                    target = group;
                    break;
                }
            }

            if (target is null)
            {
                groups.Add([line]);
            }
            else
            {
                target.Add(line);
            }
        }

        var result = new List<OcrLine>(groups.Count);
        foreach (var group in groups)
        {
            if (group.Count == 1)
            {
                result.Add(group[0]);
                continue;
            }

            var orderedGroup = vertical
                ? group.OrderByDescending(g => g.CenterX).ToList()
                : group.OrderBy(g => g.Y).ThenBy(g => g.X).ToList();

            // 片段要么是拉丁词（需要分隔空格），要么是被从句中切开的 CJK 列
            // （必须黏在一起），因此每个边界单独决定是否插入分隔符。
            var text = JoinFragments(orderedGroup.Select(p => p.Text));

            var x1 = group.Min(g => g.X);
            var y1 = group.Min(g => g.Y);
            var x2 = group.Max(g => g.Right);
            var y2 = group.Max(g => g.Bottom);
            var mergedText = Whitespace().Replace(text, " ").Trim();

            result.Add(new OcrLine(mergedText, x1, y1, x2 - x1, y2 - y1, vertical));
        }

        return result;
    }

    /// <summary>
    /// 拼接 OCR 片段，只在拉丁词相接处插入空格。日文/中文各列会被重新黏合，
    /// 因为检测器是在句中把它们切开的。
    /// </summary>
    private static string JoinFragments(IEnumerable<string> parts)
    {
        var builder = new StringBuilder();
        string? previous = null;
        foreach (var raw in parts)
        {
            var part = raw.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            if (previous is not null &&
                (IsLatinWordChar(previous[^1]) || IsLatinWordChar(part[0])))
            {
                builder.Append(' ');
            }

            builder.Append(part);
            previous = part;
        }

        return builder.ToString();
    }

    private static bool IsLatinWordChar(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '\'' or '-' or '.';

    private static bool CanMergeVertical(OcrLine a, OcrLine b)
    {
        // 同一列，纵向堆叠。
        var xOverlap = Overlap(a.X, a.Right, b.X, b.Right) / Math.Max(1e-6, Math.Min(a.W, b.W));
        var gap = Math.Max(0, Math.Max(a.Y, b.Y) - Math.Min(a.Bottom, b.Bottom));
        if (xOverlap >= 0.6 && gap <= Math.Max(a.H, b.H) * 0.35)
        {
            return true;
        }

        // 同一个气泡内相邻的列，按从右到左的顺序。
        var yOverlap = Overlap(a.Y, a.Bottom, b.Y, b.Bottom) / Math.Max(1e-6, Math.Min(a.H, b.H));
        var xGap = Math.Max(0, Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right));
        return yOverlap >= 0.45 && xGap <= Math.Max(a.W, b.W) * 1.1;
    }

    private static bool CanMergeHorizontal(OcrLine a, OcrLine b)
    {
        var xOverlap = Overlap(a.X, a.Right, b.X, b.Right) / Math.Max(1e-6, Math.Min(a.W, b.W));
        var yGap = Math.Max(0, Math.Max(a.Y, b.Y) - Math.Min(a.Bottom, b.Bottom));
        return xOverlap >= 0.35 && yGap <= Math.Max(a.H, b.H) * 0.9;
    }

    private static double Overlap(double a1, double a2, double b1, double b2) =>
        Math.Max(0, Math.Min(a2, b2) - Math.Max(a1, b1));

    // ------------------------------------------------------------------ 引擎

    /// <summary>一个引擎实例：中文/拉丁是 PP-OCRv6 模型，韩文是 PP-OCRv5 韩文模型，推理引擎都是 SS.PaddleOCR。</summary>
    private sealed class OcrEngine
    {
        private readonly PaddleOcrAll _paddle;

        private OcrEngine(PaddleOcrAll paddle)
        {
            _paddle = paddle;
        }

        /// <summary>可信度阈值，尺度随模型而定（见 MinPaddleScore）。</summary>
        public double MinScore => MinPaddleScore;

        public static OcrEngine Create(PaddleOcrAll paddle) => new(paddle);

        public List<RawLine> Detect(SKBitmap bitmap, CancellationToken ct) => DetectPaddle(_paddle, bitmap, ct);

        private static List<RawLine> DetectPaddle(PaddleOcrAll paddle, SKBitmap bitmap, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // Skia 解出来的图多半是 BGRA，但灰度页（Gray8）也常见；SS.PaddleOCR 只认
            // BGR24 / RGB24 / BGRA32 / RGBA32，灰度先转成 BGRA 再送进去。
            if (bitmap.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888)
            {
                return RunPaddle(paddle, bitmap);
            }

            using var converted = new SKBitmap(new SKImageInfo(
                bitmap.Width,
                bitmap.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Opaque));

            using (var canvas = new SKCanvas(converted))
            {
                canvas.DrawBitmap(bitmap, 0, 0);
            }

            return RunPaddle(paddle, converted);
        }

        private static List<RawLine> RunPaddle(PaddleOcrAll paddle, SKBitmap bitmap)
        {
            var format = bitmap.ColorType == SKColorType.Rgba8888
                ? ImagePixelFormat.Rgba32
                : ImagePixelFormat.Bgra32;

            var result = paddle.Run(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, bitmap.RowBytes, format);
            var lines = new List<RawLine>(result.Lines.Length);
            foreach (var line in result.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text))
                {
                    continue;
                }

                // Box 给的是原图像素坐标下的四边形（旋转文本会有倾斜），取外接矩形即可。
                var box = line.Box;
                var x1 = Math.Min(Math.Min(box.X1, box.X2), Math.Min(box.X3, box.X4));
                var y1 = Math.Min(Math.Min(box.Y1, box.Y2), Math.Min(box.Y3, box.Y4));
                var x2 = Math.Max(Math.Max(box.X1, box.X2), Math.Max(box.X3, box.X4));
                var y2 = Math.Max(Math.Max(box.Y1, box.Y2), Math.Max(box.Y3, box.Y4));

                lines.Add(new RawLine(line.Text, line.RecognitionScore, x1, y1, x2 - x1, y2 - y1));
            }

            return lines;
        }
    }

    // ------------------------------------------------------------------ 文本

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[A-Za-z0-9]")]
    private static partial Regex Latin();

    /// <summary>竖排 CJK 的 OCR 输出是按空格分隔的（"お は よ う"）——去掉这些间隙。</summary>
    private static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = Whitespace().Replace(value, " ").Trim();
        return Latin().IsMatch(text) ? text : text.Replace(" ", string.Empty);
    }
}
