using System;
using System.Collections.Generic;
using System.Linq;

namespace Suwayomi.Client.Models;

public enum AiProviderKind
{
    OpenAi,
    DeepSeek,
    Qwen,
    Zhipu,
    Moonshot,
    Gemini,
    Ollama,
    /// <summary>百度翻译开放平台（通用文本翻译 API）：只吃文本，必须配合本地 OCR。</summary>
    Baidu,
    Custom
}

public sealed class ProviderPreset
{
    public required AiProviderKind Kind { get; init; }
    public required string Name { get; init; }
    public required string BaseUrl { get; init; }
    public required string DefaultModel { get; init; }
    public required string Hint { get; init; }
    public bool SupportsVision { get; init; } = true;

    public static readonly ProviderPreset[] All =
    [
        new()
        {
            Kind = AiProviderKind.OpenAi, Name = "OpenAI",
            BaseUrl = "https://api.openai.com/v1", DefaultModel = "gpt-4o-mini",
            Hint = "gpt-4o / gpt-4o-mini / gpt-4.1 均支持图像输入"
        },
        new()
        {
            Kind = AiProviderKind.Qwen, Name = "通义千问 Qwen-VL",
            BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1", DefaultModel = "qwen-vl-max",
            Hint = "国内直连，漫画竖排日文识别效果优秀（qwen-vl-max / qwen-vl-plus）"
        },
        new()
        {
            Kind = AiProviderKind.Zhipu, Name = "智谱 GLM-4V",
            BaseUrl = "https://open.bigmodel.cn/api/paas/v4", DefaultModel = "glm-4v-plus",
            Hint = "glm-4v-plus / glm-4v 支持多图与中文输出"
        },
        new()
        {
            Kind = AiProviderKind.Moonshot, Name = "Moonshot Kimi",
            BaseUrl = "https://api.moonshot.cn/v1", DefaultModel = "moonshot-v1-8k-vision-preview",
            Hint = "中文理解强，需选择带 vision 的模型"
        },
        new()
        {
            Kind = AiProviderKind.Gemini, Name = "Google Gemini",
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai",
            DefaultModel = "gemini-2.0-flash",
            Hint = "使用 OpenAI 兼容端点，gemini-2.0-flash / 2.5-pro"
        },
        new()
        {
            Kind = AiProviderKind.DeepSeek, Name = "DeepSeek",
            BaseUrl = "https://api.deepseek.com/v1", DefaultModel = "deepseek-chat",
            Hint = "纯文本模型，无法读图：请配合本地 OCR 或改用视觉模型",
            SupportsVision = false
        },
        new()
        {
            Kind = AiProviderKind.Ollama, Name = "Ollama 本地",
            BaseUrl = "http://localhost:11434/v1", DefaultModel = "qwen2.5vl:7b",
            Hint = "完全离线，推荐 qwen2.5vl / llava / minicpm-v"
        },
        new()
        {
            Kind = AiProviderKind.Baidu, Name = "百度翻译",
            BaseUrl = "https://fanyi-api.baidu.com/api/trans/vip/translate", DefaultModel = "",
            Hint = "通用文本翻译 API：只吃文本，必须勾选「本地 OCR 预识别」；下方填 AppID，密钥填在 API Key",
            SupportsVision = false
        },
        new()
        {
            Kind = AiProviderKind.Custom, Name = "自定义兼容接口",
            BaseUrl = "", DefaultModel = "",
            Hint = "任何 OpenAI Chat Completions 兼容端点"
        }
    ];

    /// <summary>下拉控件在未指定 TextSelector 时按 ToString 显示，这里给出可读名称。</summary>
    public override string ToString() => Name;

    public static ProviderPreset For(AiProviderKind kind)
    {
        foreach (var p in All)
        {
            if (p.Kind == kind)
            {
                return p;
            }
        }

        return All[0];
    }
}

/// <summary>
/// 一份可复用的翻译模型配置。「模型」页里可以存多份（不同提供方、不同端点、不同密钥），
/// 由 <see cref="AppSettings.ActiveAiModelId"/> 指定当前使用哪一份。
/// 运行时真正的配置仍是 <see cref="AppSettings.Ai"/>，切换到某个模型时把这里的字段抄过去。
/// </summary>
public sealed class AiModelProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>用户起的展示名；留空时界面用提供方名称兜底。</summary>
    public string Name { get; set; } = string.Empty;

    public AiProviderKind Provider { get; set; } = AiProviderKind.Qwen;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>百度翻译开放平台的 AppID；别的提供方用不到。</summary>
    public string AppId { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.2;
    public int MaxTokens { get; set; } = 3000;

    /// <summary>
    /// 多个文本怎么翻：false = 一次请求把整页的文字数组发给模型；true = 每行单独发一次请求、并发跑。
    /// 有的模型整页数组会漏行或错行，逐条更稳但请求数多，所以做成配置项。
    /// </summary>
    public bool ConcurrentTextTranslation { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? ProviderPreset.For(Provider).Name
        : Name.Trim();

    /// <summary>列表里第二行的摘要：提供方 + 模型名。</summary>
    public string Summary => Provider == AiProviderKind.Baidu
        ? "百度翻译 · 文本接口"
        : string.IsNullOrWhiteSpace(Model)
            ? ProviderPreset.For(Provider).Name
            : $"{ProviderPreset.For(Provider).Name} · {Model}";

    /// <summary>是否填齐了调用所需的字段（判断规则与 AiSettings.IsConfigured 一致）。</summary>
    public bool IsConfigured
    {
        get
        {
            if (Provider == AiProviderKind.Baidu)
            {
                return !string.IsNullOrWhiteSpace(AppId) && !string.IsNullOrWhiteSpace(ApiKey);
            }

            var url = BaseUrl ?? string.Empty;
            return !string.IsNullOrWhiteSpace(url) &&
                   !string.IsNullOrWhiteSpace(Model) &&
                   (!string.IsNullOrWhiteSpace(ApiKey) ||
                    url.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>把这份配置的模型字段抄进运行时设置（语言、OCR 等非模型字段保持不动）。</summary>
    public void ApplyTo(AiSettings target)
    {
        target.Provider = Provider;
        target.BaseUrl = BaseUrl ?? string.Empty;
        target.ApiKey = ApiKey ?? string.Empty;
        target.AppId = AppId ?? string.Empty;
        target.Model = Model ?? string.Empty;
        target.Temperature = Temperature;
        target.MaxTokens = MaxTokens;
        target.ConcurrentTextTranslation = ConcurrentTextTranslation;
    }

    public static AiModelProfile FromAi(AiSettings ai, string? name = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = name ?? string.Empty,
        Provider = ai.Provider,
        BaseUrl = ai.BaseUrl,
        ApiKey = ai.ApiKey,
        AppId = ai.AppId,
        Model = ai.Model,
        Temperature = ai.Temperature,
        MaxTokens = ai.MaxTokens,
        ConcurrentTextTranslation = ai.ConcurrentTextTranslation
    };

    public AiModelProfile Clone() => (AiModelProfile)MemberwiseClone();
}

public sealed class AiSettings
{
    /// <summary>
    /// 可选的目标语言。设置页的下拉框和翻译遮罩右键菜单的「重新翻译为…」共用这一份，
    /// 免得两处各写一遍、以后加语言时漏掉一处。
    /// </summary>
    public static readonly string[] TargetLanguages = ["简体中文", "繁體中文", "English", "日本語", "한국어"];

    /// <summary>
    /// 翻译遮罩右键菜单「重新翻译」子菜单里的源语言选项：重译时告诉模型这一页原文是什么语言，
    /// 目标语言仍用设置里的那一项。中文漫画不需要重译，所以这里不列中文。
    /// </summary>
    public static readonly string[] RetranslateSourceLanguages = ["自动识别", "日语", "英语", "韩语"];

    public AiProviderKind Provider { get; set; } = AiProviderKind.Qwen;
    public string BaseUrl { get; set; } = "https://dashscope.aliyuncs.com/compatible-mode/v1";
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>百度翻译开放平台的 AppID；别的提供方用不到，留空即可。</summary>
    public string AppId { get; set; } = string.Empty;
    public string Model { get; set; } = "qwen-vl-max";
    public string TargetLanguage { get; set; } = "简体中文";
    public string SourceLanguage { get; set; } = "auto";
    public double Temperature { get; set; } = 0.2;
    public int MaxTokens { get; set; } = 3000;

    /// <summary>false = 一次请求翻整页数组；true = 每行单独请求、并发发出（在「模型」页按配置设置）。</summary>
    public bool ConcurrentTextTranslation { get; set; }

    public bool ShowOriginalText { get; set; }
    public string ExtraPrompt { get; set; } = string.Empty;

    /// <summary>
    /// 翻译黑名单：每行一个词条，原文里包含任意一条就整块跳过不翻。
    /// 用来滤掉水印、汉化组签名、赞助者名单这类不需要翻译的东西。
    /// </summary>
    public string TranslationBlacklist { get; set; } = string.Empty;
    public double BubbleOpacity { get; set; } = 0.94;
    public double FontScale { get; set; } = 1.0;
    /// <summary>调用模型之前先跑一遍离线的 Windows OCR。</summary>
    public bool UseLocalOcr { get; set; } = true;
    /// <summary>auto | zh | ko —— 选中的那套本地 OCR 模型；auto 时按下面的 AutoOcrLanguage 先猜一遍。</summary>
    public string OcrLanguage { get; set; } = "auto";

    /// <summary>OCR 语言与原文语言都选 auto 时先用哪套模型：ko = 韩文，zh = 中英日（默认韩文，漫画里韩文页最多）。</summary>
    public string AutoOcrLanguage { get; set; } = "ko";

    /// <summary>同时最多几页在跑 OCR（1 = 逐页串行）。引擎实例按这个上限池化，不会无限加载模型。</summary>
    public int OcrMaxConcurrency { get; set; } = 1;

    /// <summary>百度翻译是纯文本接口，永远不吃图片，也不需要模型名。</summary>
    public bool IsBaidu => Provider == AiProviderKind.Baidu;

    public bool IsConfigured => IsBaidu
        ? !string.IsNullOrWhiteSpace(AppId) && !string.IsNullOrWhiteSpace(ApiKey)
        : !string.IsNullOrWhiteSpace(BaseUrl) &&
          !string.IsNullOrWhiteSpace(Model) &&
          (!string.IsNullOrWhiteSpace(ApiKey) || IsLoopback(BaseUrl));

    private string[]? _blacklist;
    private string? _blacklistFrom;

    /// <summary>
    /// 黑名单词条（已去掉空行与首尾空白）。设置里改了内容会自动重建，
    /// 所以热路径上不会每次都去 split 一遍字符串。
    /// </summary>
    public IReadOnlyList<string> Blacklist
    {
        get
        {
            var raw = TranslationBlacklist ?? string.Empty;
            if (_blacklist is null || !string.Equals(_blacklistFrom, raw, StringComparison.Ordinal))
            {
                _blacklistFrom = raw;
                _blacklist = raw
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim())
                    .Where(line => line.Length > 0)
                    .ToArray();
            }

            return _blacklist;
        }
    }

    /// <summary>原文里包含任意一条黑名单词条就不翻译这一块。</summary>
    public bool IsBlacklisted(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var word in Blacklist)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>本地运行时（Ollama、LM Studio、代理）永远不需要密钥。</summary>
    private static bool IsLoopback(string url) =>
        url.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("[::1]", StringComparison.OrdinalIgnoreCase);

    public AiSettings Clone() => (AiSettings)MemberwiseClone();
}

/// <summary>阅读器里页面的排布方式。</summary>
public enum ReaderMode
{
    /// <summary>纵向条带（条漫）：页面依次堆叠，可自由滚动。</summary>
    Webtoon = 0,

    /// <summary>一次一页，适配视口大小。</summary>
    Single = 1,

    /// <summary>左右并排显示两页。</summary>
    Double = 2
}

public sealed class ReaderSettings
{
    public ReaderMode Mode { get; set; } = ReaderMode.Webtoon;
    public string FitMode { get; set; } = "FitWidth"; // FitWidth | FitHeight | Original
    public bool RightToLeft { get; set; }
    public bool VerticalScroll { get; set; }
    public bool AutoHideChrome { get; set; } = true;
    /// <summary>在当前页之前预先解码多少页。0 = 整话。</summary>
    public int PreloadCount { get; set; } = 20;
    public bool ShowPageNumber { get; set; } = true;
    public double Zoom { get; set; } = 1.0;

    /// <summary>
    /// 条漫图片列表的渲染实现：`native` = 原生控件（默认），`web` = 内嵌 WebView。
    /// 阅读器工具栏上的切换按钮会改写它并立即存盘。
    /// </summary>
    public string WebtoonRenderer { get; set; } = "native";

    /// <summary>
    /// 阅读时对页面做 2× 动漫超分（AnimeJaNaiSharp 纯托管推理）。默认关闭：本机一页
    /// 1088x1788 约需 5 秒，所以打开后页面先显示原图，后台串行超分完成再原位换成 2x 图，
    /// 宽高比不变、不会跳版。
    /// </summary>
    public bool SuperResolution { get; set; }

    /// <summary>
    /// 超分挡位：`auto` 按源图宽度自动选模型（低于 1000 用低分模型），
    /// `balanced` 固定均衡模型（HD V3 Compact），`low` 固定低分模型（SD V1beta34 Compact）。
    /// </summary>
    public string SuperResolutionTier { get; set; } = "auto";

    /// <summary>
    /// 阅读区里页面的宽度百分比（30–150）。100% 对应设计基准列宽（920px），
    /// 阅读器底部的宽度拖动条会改它并立即存盘。
    /// </summary>
    public double ImageWidthPercent { get; set; } = 100;

    public ReaderSettings Clone() => (ReaderSettings)MemberwiseClone();
}

public sealed class AppearanceSettings
{
    public string Theme { get; set; } = "Dark"; // Dark | Light
    public string Accent { get; set; } = "Violet";
    public bool Animations { get; set; } = true;
    public bool AcrylicWindow { get; set; } = true;
    /// <summary>
    /// 极光背景强度（0 = 关闭）。默认关闭：即使换成轻量的椭圆实现，只要画了这层背景，
    /// 窗口就会走 GPU 合成路径并占住上百 MB 的窗口级离屏表面（实测首页 physical footprint
    /// 从约 380MB 起跳到 460MB 的大头就在这里）。需要氛围感时再在设置里打开。
    /// </summary>
    public double AuroraIntensity { get; set; } = 0;

    /// <summary>
    /// 低内存渲染（软件后端）。实测 1440x900 首页：默认 GPU(Skia) 渲染静置约 350MB、深滚动约 390MB，
    /// 换成软件渲染静置约 230MB、深滚动约 260MB——省下的是 GPU 合成管线的窗口级离屏表面，
    /// 和画了什么内容几乎无关（空书架时同样偏大）。
    /// 平台选项只能在 Avalonia 初始化之前设置，所以这个开关要重启应用才生效；代价是滚动、动画
    /// 改走 CPU，复杂页面会略涩。默认关闭，只在内存吃紧的机器上开。
    /// </summary>
    public bool LowMemoryRendering { get; set; }

    public AppearanceSettings Clone() => (AppearanceSettings)MemberwiseClone();
}

/// <summary>
/// 外壳窗口上次出现的位置。位置用物理像素（窗口系统就是这么上报的，也是跨显示器唯一讲得通的单位），
/// 而尺寸用设备无关像素，这样在缩放到不同比例的多块屏幕之间也能沿用。
/// </summary>
public sealed class WindowPlacementSettings
{
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }

    public WindowPlacementSettings Clone() => (WindowPlacementSettings)MemberwiseClone();
}

public sealed class AppSettings
{
    public string ServerUrl { get; set; } = "http://localhost:4567";
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public bool UseDemoLibrary { get; set; }
    public AiSettings Ai { get; set; } = new();

    /// <summary>「模型」页里保存的多个翻译模型配置。老用户第一次升级时由 <see cref="Ai"/> 迁移出一条。</summary>
    public List<AiModelProfile> AiModels { get; set; } = [];

    /// <summary>当前使用的模型配置 id；空表示还没指定（此时回落到 <see cref="Ai"/>）。</summary>
    public string ActiveAiModelId { get; set; } = string.Empty;

    public ReaderSettings Reader { get; set; } = new();
    public AppearanceSettings Appearance { get; set; } = new();
    public string LastReadChapter { get; set; } = string.Empty;
    public string LastTranslateTarget { get; set; } = "简体中文";
    public string LastTranslateSource { get; set; } = "日语";

    /// <summary>上次的窗口尺寸与位置（窗口尚未显示过一次时为 null）。</summary>
    public WindowPlacementSettings? Window { get; set; }

    /// <summary>用户曾经搜索过的关键词，最新在前。</summary>
    public List<string> RecentSearches { get; set; } = [];

    public AppSettings Clone() => new()
    {
        ServerUrl = ServerUrl,
        Username = Username,
        Password = Password,
        UseDemoLibrary = UseDemoLibrary,
        Ai = Ai.Clone(),
        AiModels = AiModels is null ? [] : AiModels.Select(m => m.Clone()).ToList(),
        ActiveAiModelId = ActiveAiModelId,
        Reader = Reader is null ? new ReaderSettings() : Reader.Clone(),
        Appearance = Appearance is null ? new AppearanceSettings() : Appearance.Clone(),
        LastReadChapter = LastReadChapter,
        LastTranslateTarget = LastTranslateTarget,
        LastTranslateSource = LastTranslateSource,
        Window = Window?.Clone(),
        RecentSearches = [.. RecentSearches]
    };
}
