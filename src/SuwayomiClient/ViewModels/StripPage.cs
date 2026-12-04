using System;
using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.ViewModels;

/// <summary>
/// 无缝条漫中的一页。与 <see cref="ReaderPage"/> 不同，条带可以同时容纳多个章节的页面，
/// 这正是滚动时章节边界消失的原因。
/// </summary>
public partial class StripPage : ObservableObject, ITrackCell
{
    /// <summary>
    /// 本页还没有位图可画时为 true，用于驱动骨架占位。
    /// 之所以把「尚未开始加载」也算进来，是因为一个空的深色矩形和「正在加载」在画面上
    /// 无法区分，读者只会看到一段空白：先把骨架摆上去，图片到位后再换成真实页面。
    /// </summary>
    [ObservableProperty]
    private bool _isLoadingImage = true;

    /// <summary>本页正在取图/解码。位图可能为 null，所以不能复用 <see cref="IsLoadingImage"/> 做重入判断。</summary>
    private bool _loading;

    /// <summary>
    /// 本页取图失败。读者可以点页面右上角的重试按钮再取一次，
    /// 失败时重试按钮常驻，成功页只在鼠标移到页面上时才浮现。
    /// </summary>
    [ObservableProperty]
    private bool _loadFailed;

    /// <summary>重试请求正在执行，按钮转圈并挡住连点。</summary>
    [ObservableProperty]
    private bool _isRetrying;

    /// <summary>首次取图失败后的自动补试正在进行，挡住同时进入的第二次补试。</summary>
    private bool _autoRetrying;

    /// <summary>
    /// 本次可见期间的「回到视口再补一次」已经用掉了。离开视口时清掉：
    /// 读者滚回来还能再试，但停在同一屏时不会因为每次窗口刷新就反复重发。
    /// </summary>
    private bool _visibleRetried;

    /// <summary>
    /// 浏览器（网页渲染路径）自己取图失败过。网页里的 &lt;img&gt; 是 WebView2 直接下载的，
    /// 补试也由页面自己完成，宿主只记下这个状态，让底部轨道和原生重试按钮保持一致。
    /// </summary>
    private bool _webFailed;


    /// <summary>
    /// 位图解码完成并赋值后触发。此后这一页才拥有真实高度，条带监听它来补偿滚动偏移，
    /// 而不是让视口上方的内容在读者眼皮底下长大。
    /// </summary>
    public event EventHandler? ImageLoaded;

    /// <summary>
    /// 按图片 URL 记住最后已知的宽高比。条带窗口移动时页面会被重建，若没有这张表，
    /// 每个重建的页面都会先以默认比例出现，等位图到达后再跳成真实高度——
    /// 那个跳变正是滚动时条带抖动的来源。
    /// </summary>
    private static readonly ConcurrentDictionary<string, double> KnownAspects = new(StringComparer.Ordinal);

    public StripPage(int chapterIndex, Chapter chapter, int pageIndex, string source)
    {
        ChapterIndex = chapterIndex;
        Chapter = chapter;
        PageIndex = pageIndex;
        Source = source;
        // 这里故意不拿磁盘缓存来预置「已加载」：底部轨道的点亮状态表示
        // 「本次阅读已经预加载/取过这一页」，不是「磁盘上恰好还留着上次的缓存」。
        // 否则换话之后，很久以前读过的页也会整段亮着，看起来像已经预加载。

        if (KnownAspects.TryGetValue(source, out var known))
        {
            _aspect = known;
        }
    }

    public int ChapterIndex { get; }

    public Chapter Chapter { get; }

    /// <summary>在 <see cref="Chapter"/> 内的从零开始页索引。</summary>
    public int PageIndex { get; }

    public string Source { get; }

    [ObservableProperty]
    private Bitmap? _image;
    private bool _cached;

    /// <summary>
    /// 2x 超分后的位图。它和 <see cref="Image"/> 宽高比一致，所以换上来不会让页面改高；
    /// 没有就画原图（首帧先出原图，超分完成后原位替换）。
    /// </summary>
    [ObservableProperty]
    private Bitmap? _upgradedImage;

    private bool _upgrading;

    /// <summary>
    /// 阅读器是否允许给这一页排超分。只有当前视口前后几页会被点亮，
    /// 预加载出来的其余页面保持 false，免得一开超分就把整话二十页排队推理。
    /// </summary>
    public bool SuperResolutionWanted { get; set; }

    /// <summary>丢掉已升级的位图（关掉超分或换挡位时用），回到原图显示。</summary>
    public void DropUpgraded()
    {
        UpgradedImage = null;
    }

    /// <summary>页面实际绘制的位图：超分完成用 2x，否则用原图。</summary>
    public Bitmap? DisplayImage => UpgradedImage ?? Image;

    partial void OnUpgradedImageChanged(Bitmap? value) => OnPropertyChanged(nameof(DisplayImage));

    /// <summary>后台跑 2x 超分，完成后原位换图；失败或越界就静默保留原图。</summary>
    public async Task EnsureUpgradedAsync()
    {
        if (Image is null || UpgradedImage is not null || _upgrading || !SuperResolution.Enabled)
        {
            return;
        }

        _upgrading = true;
        try
        {
            var bitmap = await SuperResolution.GetUpgradedBitmapAsync(Source, 1600).ConfigureAwait(true);
            if (bitmap is not null && Image is not null)
            {
                UpgradedImage = bitmap;
            }
        }
        finally
        {
            _upgrading = false;
        }
    }

    [ObservableProperty]
    private double _aspect = 0.695;

    /// <summary>
    /// 位图到达前该页持有的比例，从未变化过则为 0。阅读器用它计算页面在报告
    /// <see cref="ImageLoaded"/> 时增长了多少。
    /// </summary>
    public double PreviousAspect { get; private set; } = 0.695;

    /// <summary>已经知道真实宽高比（来自位图或文件头探测），不必再靠占位比例排版。</summary>
    public bool HasKnownAspect { get; private set; }

    [ObservableProperty]
    private PageTranslation? _translation;

    /// <summary>位图仍在加载时的高度占位值，单位 DIP。</summary>
    public double PlaceholderHeight => 900;

    public bool HasImage => Image is not null;

    /// <summary>
    /// 绘制 <see cref="Image"/> 的控件。阅读器挂接它的 Loaded 事件，以得知图片在布局中
    /// 占据真实高度的确切时刻。
    /// </summary>
    public Avalonia.Controls.Image? ImageView { get; set; }

    /// <summary>本机（内存或磁盘）已缓存，无论当前是否持有位图。</summary>
    public bool IsCached => Image is not null || _cached;

    /// <summary>
    /// 网页渲染路径上，这一页的字节已经被浏览器取走。底部轨道据此把这一格点亮成
    /// 「已加载」：网页自己下载图片，条带并不持有位图，所以不能只靠 <see cref="Image"/> 判断。
    /// </summary>
    public void MarkLoaded()
    {
        if (_cached)
        {
            return;
        }

        _cached = true;
        OnPropertyChanged(nameof(IsCached));
    }

    /// <summary>本页是章节起始页时为 true，条带据此绘制分界标签。</summary>
    public bool IsChapterStart => PageIndex == 0;

    public string ChapterTitle => Chapter.TitleLabel;

    /// <summary>在条带中两章交界处绘制的文字。</summary>
    public string ChapterHeading
    {
        get
        {
            var title = Chapter.TitleLabel;

            // Many sources already print the number inside the chapter name ("第04话"), so the
            // seam label must not repeat it.
            return string.IsNullOrWhiteSpace(title)
                || title.StartsWith('第')
                || title.StartsWith("Chapter", StringComparison.OrdinalIgnoreCase)
                    ? Chapter.NumberLabel
                    : $"{Chapter.NumberLabel} · {title}";
        }
    }

    partial void OnImageChanged(Bitmap? value)
    {
        if (value is not null && value.PixelSize.Height > 0)
        {
            var aspect = (double)value.PixelSize.Width / value.PixelSize.Height;
            PreviousAspect = Aspect;
            Aspect = aspect;

            // 异常图源可能每页都产生一个条目，因此这张表设有上限。
            if (KnownAspects.Count > 20000)
            {
                KnownAspects.Clear();
            }

            KnownAspects[Source] = aspect;
        }

        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(IsCached));
        OnPropertyChanged(nameof(DisplayImage));

        // 原图到位、且这一页在超分窗口内，才排进后台推理队列：
        // 读者看到的先是原图，几秒后同一位置换成 2x。
        if (SuperResolutionWanted)
        {
            _ = EnsureUpgradedAsync();
        }
    }

    /// <summary>
    /// 用文件头探测出的真实比例先排好版。它在位图到达之前生效，让「占位高度变成
    /// 真实高度」发生在读者还没滚到这一页的时候；等位图真的解码完成，比例已经是
    /// 同一个值，条带就不会再为它做高度补偿，读者眼前的内容也就不会跳。
    /// </summary>
    /// <summary>查一下这一页的真实比例是否已经知道（位图或文件头探测），供网页渲染排版用。</summary>
    public static bool TryGetKnownAspect(string source, out double aspect)
    {
        return KnownAspects.TryGetValue(source, out aspect);
    }

    public void ApplyKnownAspect(double aspect)
    {
        if (HasKnownAspect || Image is not null || aspect <= 0.01 || Math.Abs(aspect - Aspect) < 0.0001)
        {
            return;
        }

        HasKnownAspect = true;
        KnownAspects[Source] = aspect;
        PreviousAspect = Aspect;
        Aspect = aspect;

        // 与位图到达走同一条路径：可见的页照样按比例补偏移。
        ImageLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 浏览器把自己量到的真实尺寸报回来时调用。网页路径上图片是浏览器下载的，
    /// 宿主这边既没有位图也不该再去探测一次，直接沿用浏览器给的比列即可；
    /// 这里不抛 <see cref="ImageLoaded"/>——原生条带没有在排版，不需要补偏移。
    /// </summary>
    public void LearnAspect(double aspect)
    {
        if (aspect <= 0.01 || Image is not null)
        {
            return;
        }

        if (KnownAspects.Count > 20000)
        {
            KnownAspects.Clear();
        }

        KnownAspects[Source] = aspect;
        if (Math.Abs(aspect - Aspect) < 0.0001)
        {
            HasKnownAspect = true;
            return;
        }

        HasKnownAspect = true;
        PreviousAspect = Aspect;
        Aspect = aspect;
    }

    /// <summary>加载本页位图，复用图片缓存中已有的内容。</summary>
    public async Task EnsureImageAsync()
    {
        if (Image is not null || _loading)
        {
            return;
        }

        _loading = true;
        try
        {
            var bitmap = await ImageCache.LoadAsync(Source, 1600).ConfigureAwait(true);
            if (bitmap is not null)
            {
                _cached = true;
                Image = bitmap;

                // 在赋值之后抛出，这样监听方测量高度差时，新比例已经写在页面上。
                // 监听方测到的差值才是页面真正长高的部分。
                ImageLoaded?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _loading = false;

            // 只有真的拿到位图才撤掉骨架；失败时留着占位块，
            // 免得失败页面变成一块什么都不显示的空白。
            IsLoadingImage = Image is null;
            LoadFailed = Image is null;
        }

        // 首次没取到就自动补试几次，不必等读者去点右上角那枚按钮。
        // 补试走独立闸门并带退避，不会把条带里其它页的解码堵在后面。
        if (Image is null)
        {
            _ = AutoRetryAsync(ImageCache.DefaultRetryCount);
        }
    }

    /// <summary>
    /// 首次取图失败后的自动补试。界面保持骨架占位，读者看到的是「还在加载」，
    /// 而不是「坏了，得我自己点一下」。
    /// </summary>
    private async Task AutoRetryAsync(int count)
    {
        if (Image is not null || _autoRetrying || _loading)
        {
            return;
        }

        _autoRetrying = true;
        var loaded = false;
        try
        {
            var bitmap = await ImageCache.RetryBitmapAsync(
                Source,
                1600,
                count,
                attempt =>
                {
                    // 补试期间仍显示加载态：失败角标等真正放弃后再出现。
                    LoadFailed = false;
                    IsLoadingImage = true;
                    IsRetrying = true;
                }).ConfigureAwait(true);

            if (bitmap is not null)
            {
                _cached = true;
                Image = bitmap;
                loaded = true;
            }
        }
        finally
        {
            _autoRetrying = false;
            IsRetrying = false;
            IsLoadingImage = Image is null;
            LoadFailed = Image is null;
        }

        if (loaded)
        {
            // 与首次加载同一条路径：监听方据此补偿条带偏移。失败时不发，
            // 否则监听方会按「页面长高了」去挪滚动位置，把读者眼前的内容抽走。
            ImageLoaded?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 这一页重新进入视口，且此前取图失败过：再补试一次。
    /// 读者滚走又滚回来，说明源站那阵抖动多半已经过去了，不该还要他们去点右上角按钮。
    /// </summary>
    public void OnBecameVisible()
    {
        if (Image is not null || _autoRetrying || _loading || !LoadFailed || _visibleRetried)
        {
            return;
        }

        _visibleRetried = true;
        _ = AutoRetryAsync(1);
    }

    /// <summary>离开视口：重新允许「回到视口时再补一次」。</summary>
    public void OnLeftViewport()
    {
        _visibleRetried = false;
    }

    /// <summary>
    /// 网页渲染路径上的失败标记。网页里的图由浏览器自己取、自己补试，
    /// 宿主这边只同步状态，好让重试按钮与底部轨道和原生路径保持一致。
    /// </summary>
    public void MarkWebFailed()
    {
        if (Image is not null)
        {
            return;
        }

        _webFailed = true;
        LoadFailed = true;
    }

    /// <summary>网页路径上这一页的图已经被浏览器取到了。</summary>
    public void MarkWebLoaded()
    {
        _webFailed = false;
        LoadFailed = false;
    }

    /// <summary>网页路径上这一页坏过且尚未修好。</summary>
    public bool NeedsWebRetry => _webFailed && Image is null;

    /// <summary>
    /// 重新取这一页的位图。必须绕开图片缓存：失败结果同样被缓存成 null，
    /// 直接再读缓存只会立刻拿到同一个失败结论。
    /// </summary>
    [RelayCommand]
    private async Task RetryImageAsync()
    {
        if (_loading || IsRetrying)
        {
            return;
        }

        IsRetrying = true;
        try
        {
            var bitmap = await ImageCache.LoadAsync(Source, 1600, ignoreCache: true).ConfigureAwait(true);
            if (bitmap is not null)
            {
                _cached = true;
                LoadFailed = false;
                Image = bitmap;
                ImageLoaded?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                LoadFailed = true;
            }
        }
        finally
        {
            IsRetrying = false;
            IsLoadingImage = Image is null;
            LoadFailed = Image is null;
        }
    }

    /// <summary>释放位图，避免长条带把几百页都留在内存里。</summary>
    public void Release()
    {
        if (Image is not null)
        {
            Image = null;

            // 位图一旦丢掉，这一页又变回了空白：骨架必须回来，
            // 否则远处滚动窗口内的页面会以空框的形式出现。
            IsLoadingImage = true;
        }
    }
}
