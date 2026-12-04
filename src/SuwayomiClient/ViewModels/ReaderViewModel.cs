using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.Services.Ai;
using Suwayomi.Client.Services.Ocr;
using TKCode.Arc;

namespace Suwayomi.Client.ViewModels;

public partial class ReaderPage : ViewModelBase, ITrackCell
{
    public ReaderPage(int index, string source, bool isDemo)
    {
        Index = index;
        Source = source;
        IsDemo = isDemo;
        // 同 StripPage：轨道只反映本次阅读的预加载状态，不拿旧磁盘缓存预置。
    }

    public int Index { get; }

    public string Source { get; }

    public bool IsDemo { get; }

    public byte[]? Bytes { get; private set; }

    [ObservableProperty]
    private Bitmap? _image;

    /// <summary>2x 超分后的位图；宽高比与原图一致，换上来不改变页面比例。</summary>
    [ObservableProperty]
    private Bitmap? _upgradedImage;

    private bool _upgrading;

    /// <summary>丢掉已升级的位图（关掉超分或换挡位时用），回到原图显示。</summary>
    public void DropUpgraded()
    {
        UpgradedImage = null;
    }

    /// <summary>页面实际绘制的位图：超分完成用 2x，否则原图。</summary>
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

    private bool _cached;

    /// <summary>已缓存在本机（内存或磁盘），无论当前是否持有位图。</summary>
    public bool IsCached => Image is not null || _cached;

    [ObservableProperty]
    private PageTranslation? _translation;

    [ObservableProperty]
    private bool _isTranslating;

    [ObservableProperty]
    private string? _translateError;

    /// <summary>正在获取或解码页面位图时为 true；用于显示骨架占位图。</summary>
    [ObservableProperty]
    private bool _isLoadingImage;

    /// <summary>取图失败。失败时页面右上角常驻重试按钮，成功页只在鼠标移入时浮现。</summary>
    [ObservableProperty]
    private bool _loadFailed;

    /// <summary>重试请求正在执行，按钮转圈并挡住连点。</summary>
    [ObservableProperty]
    private bool _isRetrying;

    /// <summary>首次取图失败后的自动补试正在进行，挡住同时进入的第二次补试。</summary>
    private bool _autoRetrying;

    /// <summary>本次回到视口后的「再补一次」已经用掉了；离开视口时清掉。</summary>
    private bool _visibleRetried;

    public bool HasTranslation => Translation is { IsEmpty: false };

    public int PixelWidth => Image?.PixelSize.Width ?? 0;

    public int PixelHeight => Image?.PixelSize.Height ?? 0;

    /// <summary>页面位图的宽高，用于在条漫和双页布局中调整尺寸。</summary>
    public double Aspect => PixelWidth > 0 && PixelHeight > 0 ? (double)PixelWidth / PixelHeight : 0.695;

    public string IndexLabel => $"{Index + 1}";

    partial void OnTranslationChanged(PageTranslation? value)
    {
        OnPropertyChanged(nameof(HasTranslation));
    }

    partial void OnImageChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(Aspect));
        OnPropertyChanged(nameof(PixelWidth));
        OnPropertyChanged(nameof(PixelHeight));
        OnPropertyChanged(nameof(IsCached));
        OnPropertyChanged(nameof(DisplayImage));

        // 原图到位就开始超分。
        _ = EnsureUpgradedAsync();
    }

    /// <summary>
    /// 放掉像素但保留「磁盘缓存里已经有」的标记。
    /// 网页渲染时宿主不画这一页，留着十几 MB 的位图没有意义；
    /// 真需要再显示时 <see cref="EnsureImageAsync"/> 会从磁盘缓存瞬时解码回来。
    /// </summary>
    public void Release()
    {
        if (Image is null)
        {
            return;
        }

        Image = null;
        UpgradedImage = null;
        _cached = true;
        IsLoadingImage = false;
        LoadFailed = false;
    }

    /// <summary>加载页面位图，并复用图像缓存中已有的内容。</summary>
    public async Task EnsureImageAsync()
    {
        if (Image is not null || IsLoadingImage)
        {
            return;
        }

        IsLoadingImage = true;
        try
        {
            var bitmap = await ImageCache.LoadAsync(Source, 1600).ConfigureAwait(true);
            if (bitmap is not null)
            {
                _cached = true;
                Image = bitmap;
            }
        }
        finally
        {
            IsLoadingImage = false;
            LoadFailed = Image is null;
        }

        // 首次没取到就自动补试几次。分页模式下读者只有「翻到这一页」这一个动作，
        // 让他自己去点右上角按钮等于把一次网络抖动变成一次阅读中断。
        if (Image is null)
        {
            _ = AutoRetryAsync(ImageCache.DefaultRetryCount);
        }
    }

    /// <summary>
    /// 首次取图失败后的自动补试。界面保持骨架占位，读者看到的是「还在加载」。
    /// </summary>
    private async Task AutoRetryAsync(int count)
    {
        if (Image is not null || _autoRetrying || IsLoadingImage)
        {
            return;
        }

        _autoRetrying = true;
        try
        {
            var bitmap = await ImageCache.RetryBitmapAsync(
                Source,
                1600,
                count,
                attempt =>
                {
                    LoadFailed = false;
                    IsLoadingImage = true;
                    IsRetrying = true;
                }).ConfigureAwait(true);

            if (bitmap is not null)
            {
                _cached = true;
                Image = bitmap;
            }
        }
        finally
        {
            _autoRetrying = false;
            IsRetrying = false;
            IsLoadingImage = Image is null;
            LoadFailed = Image is null;
        }
    }

    /// <summary>
    /// 这一页重新回到视口，且此前取图失败过：再补试一次。
    /// 读者翻走又翻回来，那次失败多半已经过去了。
    /// </summary>
    public void OnBecameVisible()
    {
        if (Image is not null || _autoRetrying || IsLoadingImage || !LoadFailed || _visibleRetried)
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
    /// 重新取本页位图。必须绕开图片缓存：失败结果同样被缓存成 null，
    /// 直接再读缓存只会立刻拿到同一个失败结论。
    /// </summary>
    [RelayCommand]
    private async Task RetryImageAsync()
    {
        if (IsLoadingImage || IsRetrying)
        {
            return;
        }

        IsRetrying = true;
        IsLoadingImage = true;
        try
        {
            var bitmap = await ImageCache.LoadAsync(Source, 1600, ignoreCache: true).ConfigureAwait(true);
            if (bitmap is not null)
            {
                _cached = true;
                Image = bitmap;
            }
        }
        finally
        {
            IsRetrying = false;
            IsLoadingImage = Image is null;
            LoadFailed = Image is null;
        }
    }

    public async Task<byte[]?> EnsureBytesAsync(CancellationToken ct = default)
    {
        if (Bytes is { Length: > 0 })
        {
            return Bytes;
        }

        // 走磁盘缓存的原始字节：`ReadBytesAsync` 每次都会重新下载，
        // 整话并行翻译时几十页一起重下，既拖垮服务器也把带宽从预加载手里抢走。
        Bytes = await ImageCache.ReadCachedBytesAsync(Source, ct).ConfigureAwait(true);
        return Bytes;
    }
}

public partial class ReaderViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;
    private readonly List<Chapter> _chapters;
    private int _chapterIndex;
    private CancellationTokenSource? _translateCts;
    private DateTime _lastProgressSync = DateTime.MinValue;
    private readonly Dictionary<int, IReadOnlyList<string>> _pageSourceCache = [];

    public ReaderViewModel(
        MainWindowViewModel shell,
        Manga manga,
        IReadOnlyList<Chapter> chapters,
        int chapterIndex)
    {
        _shell = shell;
        Manga = manga;
        _isFavorite = manga.InLibrary;
        _chapters = chapters.ToList();

        // 选择器按列表顺序编号：服务端的 chapterNumber 在分季作品里会重复
        // （「第2季01话」「第2季25话」的 chapterNumber 都是 2），
        // 直接拿它当按钮文字会得到一排相同的数字。
        for (var i = 0; i < _chapters.Count; i++)
        {
            _chapters[i].SequenceNumber = i + 1;
        }
        _chapterIndex = Math.Clamp(chapterIndex, 0, Math.Max(0, _chapters.Count - 1));
        Chapter = _chapters.Count > 0 ? _chapters[_chapterIndex] : null;

        // 重新打开章节时恢复到服务端记录的阅读位置（lastPageRead 是从 0 开始的
        // 当前显示页面的索引）。已读完的章节则从第一页重新开始，
        // 这与其他漫画阅读器的行为一致。
        _pendingResumePage = Chapter is { IsRead: false, LastPageRead: > 0 } started
            ? started.LastPageRead
            : -1;
        OnPropertyChanged(nameof(Chapter));
        SyncCurrentChapter();
        RefreshChapterList();

        // 截图遮罩增删都要让 HasShotOverlays 跟着变：提示胶囊与工具栏状态都绑在它上面。
        // 同时把这一话的遮罩写回磁盘——退出阅读器再进来时它们要留在原地。
        ShotOverlays.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasShotOverlays));
            OnPropertyChanged(nameof(IsShotActive));
            OnPropertyChanged(nameof(IsShotOverlayVisible));
            PersistShotOverlays();
        };
    }

    /// <summary>新加载章节的起始页索引（0 表示顶部，也可以是恢复阅读的位置）。</summary>
    public int StartPage => _startPage;

    /// <summary>
    /// 由视图设置：将条漫滚动带移至恢复阅读的页面。这里使用委托而非事件，
    /// 这样加载遮罩可以一直显示，直到页面实际滚动到位。
    /// </summary>
    public Func<int, Task>? ResumeHandler { get; set; }

    private int _startPage;
    private int _pendingResumePage = -1;
    private bool _resumeChapterProgress = true;

    /// <summary>
    /// 暂停自动回写“当前阅读到第 N 页”的进度。在滚动带移至恢复位置时启用：
    /// 滚动过程会让视口经过多个页面，若记录这些位置，
    /// 就会覆盖刚刚恢复的阅读位置。
    /// </summary>
    public bool SuppressAutoProgress { get; set; }

    public Manga Manga { get; }

    /// <summary>这一话所属作品是否在书架里。切换后同时回写 Manga.InLibrary，详情页和书架列表才跟得上。</summary>
    [ObservableProperty]
    private bool _isFavorite;

    /// <summary>演示书库没有服务端可写，收藏按钮直接藏起来。</summary>
    public bool CanFavorite => !_shell.Settings.UseDemoLibrary;

    public string FavoriteLabel => IsFavorite ? "取消收藏" : "收藏";

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (!CanFavorite)
        {
            return;
        }

        var next = !IsFavorite;
        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            await _shell.Api.SetMangaInLibraryAsync(Manga.Id, next).ConfigureAwait(true);
            IsFavorite = next;
            Manga.InLibrary = next;
            ToastNotifier.Show(next ? "已加入书架" : "已移出书架");
        }
        catch (Exception ex)
        {
            ToastNotifier.Show($"收藏失败：{ex.Message}", ToastKind.Error);
        }
    }

    partial void OnIsFavoriteChanged(bool value) => OnPropertyChanged(nameof(FavoriteLabel));

    public Chapter? Chapter { get; private set; }

    public ObservableCollection<ReaderPage> Pages { get; } = [];

    /// <summary>上一次算作「在视口里」的页索引，翻页时用来判断哪一页刚刚离开。</summary>
    private int _visiblePageIndex = -1;

    [ObservableProperty]
    private int _currentIndex;

    [ObservableProperty]
    private ReaderPage? _currentPage;

    [ObservableProperty]
    private PageTranslation? _currentTranslation;

    [ObservableProperty]
    private bool _showOverlay = true;

    [ObservableProperty]
    private bool _isTranslating;

    [ObservableProperty]
    private string _translateStatus = string.Empty;

    [ObservableProperty]
    private string _translateHint = "点击右上角「AI 翻译」逐页识别气泡";

    [ObservableProperty]
    private bool _isChromeVisible = true;

    [ObservableProperty]
    private bool _showOriginal;

    /// <summary>条漫滚动带正在滚动到进度轨道所选页面时为 true。</summary>
    [ObservableProperty]
    private bool _isJumping;

    public double PageAspect
    {
        get
        {
            if (CurrentPage is { PixelWidth: > 0, PixelHeight: > 0 } page)
            {
                return (double)page.PixelWidth / page.PixelHeight;
            }

            return 0.695;
        }
    }

    public string ChapterTitle => Chapter?.TitleLabel ?? "未命名章节";

    public string ChapterSubtitle => Chapter?.SubtitleLabel ?? string.Empty;

    public string PageCurrentText => PageLabel.Split('/')[0].Trim();

    public string PageTotalText
    {
        get
        {
            var parts = PageLabel.Split('/');
            return parts.Length > 1 ? parts[^1].Trim() : string.Empty;
        }
    }

    // 网页渲染与原生条带共用同一套页码：网页文档的页序就是条带顺序，
    // 滚过话边界之后两者都按「这一话内的第几页 / 这一话共几页」显示。
    public string PageLabel => IsWebtoon && _activeStripIndex >= 0 && _activeStripIndex < Strip.Count
        ? $"{Strip[_activeStripIndex].PageIndex + 1} / {Math.Max(1, StripChapterSpan(Strip[_activeStripIndex].ChapterIndex).count)}"
        : Pages.Count == 0 ? "—" : $"{CurrentIndex + 1} / {Pages.Count}";

    public string ChapterLabel => _chapters.Count == 0
        ? "无章节"
        : $"第 {_chapterIndex + 1} / {_chapters.Count} 话";

    /// <summary>该漫画的章节列表，阅读器可据此直接跳到任意一话。</summary>
    public IReadOnlyList<Chapter> Chapters => _chapters;

    /// <summary>章节选择器中显示的过滤副本。</summary>
    public ObservableCollection<Chapter> ChapterList { get; } = [];

    [ObservableProperty]
    private bool _isChapterPickerOpen;

    /// <summary>
    /// 折叠工具区在界面上的可见性。收起时先播完透明度缩放过渡再真正隐藏，
    /// 否则 IsVisible 一变元素立刻消失，过渡根本看不到。
    /// </summary>
    [ObservableProperty]
    private bool _isToolbarAreaVisible;

    private int _toolbarHideToken;

    partial void OnIsToolbarExpandedChanged(bool value)
    {
        var token = ++_toolbarHideToken;
        if (value)
        {
            IsToolbarAreaVisible = true;
            return;
        }

        // 收起：留出过渡时长再撤掉布局，期间元素仍然参与命中测试之外的就位过渡。
        DispatcherTimer.RunOnce(
            () =>
            {
                if (token == _toolbarHideToken)
                {
                    IsToolbarAreaVisible = false;
                }
            },
            TimeSpan.FromMilliseconds(220));
    }

    /// <summary>章节浮层的可见性：关闭后同样留一段时间给缩小过渡。</summary>
    [ObservableProperty]
    private bool _isChapterPickerVisible;

    private int _pickerHideToken;

    /// <summary>浮层高度按当前视图与章节数估算，供高度过渡用（超过上限会被 MaxHeight 截住）。</summary>
    public double ChapterPickerHeight
    {
        get
        {
            if (ChapterList.Count == 0)
            {
                return 168;
            }

            var rows = IsChapterGridMode
                ? Math.Ceiling(ChapterList.Count / 8.0)
                : ChapterList.Count;

            var rowHeight = IsChapterGridMode ? 34.0 : 28.0;
            return Math.Clamp(132 + rows * rowHeight, 168, 600);
        }
    }

    [ObservableProperty]
    private string _chapterFilterText = string.Empty;

    /// <summary>选择器初始为小方块网格；标题栏按钮可切换成列表。</summary>
    [ObservableProperty]
    private bool _isChapterGridMode = true;

    /// <summary>顶栏工具栏默认折叠：只留「工具」与「AI 翻译」，点「工具」才展开模式切换等控件。</summary>
    [ObservableProperty]
    private bool _isToolbarExpanded;

    [RelayCommand]
    private void ToggleToolbar() => IsToolbarExpanded = !IsToolbarExpanded;

    public bool IsChapterListMode => !IsChapterGridMode;

    partial void OnIsChapterGridModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsChapterListMode));
        OnPropertyChanged(nameof(ChapterPickerHeight));
    }

    [RelayCommand]
    private void ToggleChapterViewMode() => IsChapterGridMode = !IsChapterGridMode;

    public string ChapterPickerSummary => _chapters.Count == 0
        ? "没有可跳转的章节"
        : string.IsNullOrWhiteSpace(ChapterFilterText)
            ? $"共 {_chapters.Count} 话"
            : $"{ChapterList.Count} / {_chapters.Count} 话";

    partial void OnChapterFilterTextChanged(string value) => RefreshChapterList();

    /// <summary>
    /// 章节浮层即将打开。网页模式下浮层压不住 WebView2，只能把网页收起来，
    /// 所以先让视图层抓一张当前画面，垫在浮层下面充当「被压暗的网页」。
    /// </summary>
    public event Func<Task>? ChapterPickerOpening;

    /// <summary>
    /// 网页模式下章节浮层改由页面自己画：宿主画的原生浮层会被 WebView2 整块盖住。
    /// 视图层收到请求后把章节清单推给网页，弹层、搜索、点击都在页面里完成。
    /// </summary>
    public event Action? WebPickerRequested;

    /// <summary>
    /// 预加载时从文件头量出了某一页的真实宽高比。网页渲染没有宿主位图可量，
    /// 排版全靠这个值，收到后要立刻推给内嵌页面（下标是条带下标）。
    /// </summary>
    public event Action<int, double>? PageAspectKnown;

    private bool _chapterPickerOpening;

    partial void OnIsChapterPickerOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWebStripVisible));

        var token = ++_pickerHideToken;
        if (value)
        {
            IsChapterPickerVisible = true;
            RefreshChapterList();
            return;
        }

        // 关闭：等缩放/淡出过渡播完再撤掉浮层，收起动画才看得见。
        DispatcherTimer.RunOnce(
            () =>
            {
                if (token == _pickerHideToken)
                {
                    IsChapterPickerVisible = false;
                }
            },
            TimeSpan.FromMilliseconds(200));
    }

    private void RefreshChapterList()
    {
        ChapterList.Clear();

        var filter = ChapterFilterText?.Trim();
        foreach (var chapter in _chapters)
        {
            if (!string.IsNullOrEmpty(filter)
                && chapter.TitleLabel.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                && chapter.NumberLabel.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            ChapterList.Add(chapter);
        }

        OnPropertyChanged(nameof(ChapterPickerSummary));
        OnPropertyChanged(nameof(ChapterPickerHeight));
    }

    /// <summary>任何一次章节切换之后，同步选择器中的“当前章节”标记。</summary>
    private void SyncCurrentChapter()
    {
        foreach (var chapter in _chapters)
        {
            chapter.IsCurrent = ReferenceEquals(chapter, Chapter);
        }
    }

    [RelayCommand]
    private async Task ToggleChapterPicker()
    {
        // 网页模式：原生浮层压在 WebView2 下面根本看不见，交给页面自己弹。
        if (IsWebStrip)
        {
            WebPickerRequested?.Invoke();
            return;
        }

        if (IsChapterPickerOpen)
        {
            IsChapterPickerOpen = false;
            return;
        }

        if (_chapterPickerOpening)
        {
            return;
        }

        // 先把网页拍下来再收起它。抓屏在线程池里跑，这一段 UI 线程照常响应；
        // 只有产下垫底图之后才真正打开浮层，网页与浮层因此在同一帧切换，不会闪白。
        if (ChapterPickerOpening is { } capture)
        {
            _chapterPickerOpening = true;
            try
            {
                await capture();
            }
            finally
            {
                _chapterPickerOpening = false;
            }
        }

        IsChapterPickerOpen = true;
    }

    [RelayCommand]
    private void CloseChapterPicker()
    {
        IsChapterPickerOpen = false;
        ChapterFilterText = string.Empty;
    }

    [RelayCommand]
    private async Task OpenChapterAsync(Chapter? chapter)
    {
        IsChapterPickerOpen = false;
        ChapterFilterText = string.Empty;

        if (chapter is null || _chapters.Count == 0)
        {
            return;
        }

        var index = _chapters.IndexOf(chapter);
        if (index < 0 || index == _chapterIndex)
        {
            return;
        }

        _chapterIndex = index;
        _resumeChapterProgress = false;
        _pendingResumePage = -1;
        HideShotOverlays();
        Chapter = _chapters[index];
        SyncCurrentChapter();
        OnPropertyChanged(nameof(Chapter));
        OnPropertyChanged(nameof(ChapterTitle));
        OnPropertyChanged(nameof(ChapterSubtitle));
        OnPropertyChanged(nameof(ChapterLabel));
        OnPropertyChanged(nameof(CanGoNextChapter));
        OnPropertyChanged(nameof(CanGoPrevChapter));

        await LoadAsync().ConfigureAwait(true);
    }

    private double _scrollFraction;

    /// <summary>
    /// 条漫模式下报告当前屏幕上这一话内部的位置，让进度条始终描述可见内容；
    /// 分页模式则报告页索引。
    /// </summary>
    public double ReadingProgress
    {
        get
        {
            if (IsWebtoon && _activeStripIndex >= 0 && _activeStripIndex < Strip.Count)
            {
                var page = Strip[_activeStripIndex];
                var span = Math.Max(1, StripChapterSpan(page.ChapterIndex).count);
                return Math.Clamp((page.PageIndex + _stripIntraFraction) / span, 0, 1) * 100;
            }

            return Pages.Count == 0
                ? 0
                : IsWebtoon
                    ? Math.Clamp(_scrollFraction, 0, 1) * 100
                    : (CurrentIndex + 1d) / Pages.Count * 100;
        }
    }

    /// <summary>条带滚动时由视图调用。</summary>
    public void SetScrollFraction(double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        if (Math.Abs(fraction - _scrollFraction) < 0.001)
        {
            return;
        }

        _scrollFraction = fraction;
        OnPropertyChanged(nameof(ReadingProgress));
    }

    public bool CanGoNextChapter => _chapterIndex < _chapters.Count - 1;

    public bool CanGoPrevChapter => _chapterIndex > 0;

    public bool HasTranslation => CurrentTranslation is { IsEmpty: false };

    /// <summary>翻译按钮正在执行中，或有消息需要展示时为 true。</summary>
    public bool ShowNotice => IsTranslating || !string.IsNullOrWhiteSpace(TranslateStatus);

    public string NoticeText => !string.IsNullOrWhiteSpace(TranslateStatus)
        ? TranslateHint.StartsWith("翻译失败", StringComparison.Ordinal)
            ? $"{TranslateStatus} · {TranslateHint}"
            : TranslateStatus
        : TranslationDetail;

    partial void OnIsTranslatingChanged(bool value) => OnPropertyChanged(nameof(ShowNotice));

    partial void OnTranslateStatusChanged(string value)
    {
        OnPropertyChanged(nameof(ShowNotice));
        OnPropertyChanged(nameof(NoticeText));
    }


    public string TranslationDetail
    {
        get
        {
            if (CurrentTranslation is not { } t || t.IsEmpty)
            {
                return string.Empty;
            }

            var model = t.Model;
            return $"{t.Blocks.Count} 处文本 · {model} · {t.ElapsedMs} ms";
        }
    }

    public AiSettings Ai => _shell.Settings.Ai;

    // ======================= 阅读器内的原文语言 =======================

    /// <summary>
    /// 工具栏上的原文语言，和设置页「原文语言」是同一份设置：改了立刻写盘，
    /// 整话翻译、截图翻译、右键重新翻译下一次请求就用新值，不用回设置页。
    /// </summary>
    public string SourceLanguage
    {
        get => _shell.Settings.Ai.SourceLanguage;
        set
        {
            var next = string.IsNullOrWhiteSpace(value) ? "auto" : value;
            if (next == _shell.Settings.Ai.SourceLanguage)
            {
                return;
            }

            _shell.Settings.Ai.SourceLanguage = next;
            SettingsStore.Save(_shell.Settings);
            OnPropertyChanged();
        }
    }

    public ReaderSettings Reader => _shell.Settings.Reader;

    public bool AiConfigured => _shell.Settings.Ai.IsConfigured;

    /// <summary>右键菜单「重新翻译」里可以临时选用的模型配置（在「模型」页维护）。</summary>
    public IReadOnlyList<AiModelProfile> ModelChoices => _shell.Settings.AiModels;

    /// <summary>当前正在使用的模型配置 Id，菜单据此标出「使用中」的那一项。</summary>
    public string ActiveModelId => _shell.Settings.ActiveAiModelId;

    /// <summary>按配置 Id 找到「模型」页里维护的那份配置。</summary>
    public AiModelProfile? FindModel(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : _shell.Settings.AiModels.FirstOrDefault(model => model.Id == id);

    /// <summary>
    /// 右键菜单「重新翻译 → 用其他模型重译」：这一次重译临时换一份模型配置，不动全局当前模型。
    /// 目标语言、附加提示词、黑名单等非模型字段仍沿用当前设置。
    /// </summary>
    public Task RetranslateOverlayWithModelAsync(object? page, AiModelProfile profile, int blockIndex = -1)
        => RetranslateOverlayAsync(page, null, blockIndex, BuildProbeSettings(profile));

    /// <summary>同上，用于截图遮罩。</summary>
    public Task RetranslateShotOverlayWithModelAsync(ShotOverlay? overlay, AiModelProfile profile)
        => RetranslateShotOverlayAsync(overlay, null, BuildProbeSettings(profile));

    private AiSettings BuildProbeSettings(AiModelProfile profile)
    {
        var probe = _shell.Settings.Ai.Clone();
        profile.ApplyTo(probe);
        return probe;
    }

    // ======================= 阅读模式 =======================

    public ReaderMode Mode => _shell.Settings.Reader.Mode;

    public bool IsWebtoon => Mode == ReaderMode.Webtoon;

    public bool IsSingle => Mode == ReaderMode.Single;

    public bool IsSpread => Mode == ReaderMode.Double;

    public ReaderPage? SpreadRight =>
        IsSpread && CurrentIndex + 1 < Pages.Count ? Pages[CurrentIndex + 1] : null;

    // ======================= 条漫渲染实现（原生 / 网页） =======================

    /// <summary>条漫图片列表是否由内嵌 WebView 渲染：工具栏按钮切换后立即生效。</summary>
    public bool IsWebStrip => IsWebtoon
        && string.Equals(Reader.WebtoonRenderer, "web", StringComparison.OrdinalIgnoreCase);

    /// <summary>条漫图片列表是否由原生控件渲染。高度补偿只对这条路径有效。</summary>
    public bool IsNativeStrip => IsWebtoon && !IsWebStrip;

    /// <summary>切换按钮上的文字：显示当前在用的实现。</summary>
    public string WebtoonRendererLabel => IsWebStrip ? "网页" : "原生";

    // ======================= 超分（AnimeJaNaiSharp 2x） =======================

    /// <summary>超分的推理开关。工具栏那组按钮常显（菜单里可以关掉），这里只表示会不会真的去算。</summary>
    public bool CanSuperResolution => _shell.Settings.Reader.SuperResolution;

    /// <summary>下拉菜单里的「关闭」项：推理开关没开。</summary>
    public bool IsSuperResolutionOff => !SuperResolution.Enabled;

    public bool IsSuperResolutionAuto => SuperResolution.Enabled
        && !IsSuperResolutionBalanced && !IsSuperResolutionLow;

    public bool IsSuperResolutionBalanced => SuperResolution.Tier == SuperResolution.TierBalanced;

    public bool IsSuperResolutionLow => SuperResolution.Tier == SuperResolution.TierLow;

    /// <summary>工具栏下拉的标题文字：当前挡位，关掉后显示「关」。</summary>
    public string SuperResolutionMenuLabel => SuperResolution.Enabled
        ? $"超分：{SuperResolution.Label(SuperResolution.Tier)}"
        : "超分：关";

    /// <summary>工具栏下拉菜单：切挡位或关掉，切换后立即存盘，并对已经显示的页面重新排队超分。</summary>
    [RelayCommand]
    private void UseSuperResolution(string? tier)
    {
        if (string.IsNullOrEmpty(tier))
        {
            return;
        }

        var reader = _shell.Settings.Reader;
        var off = string.Equals(tier, SuperResolution.TierOff, StringComparison.OrdinalIgnoreCase);
        if (off)
        {
            reader.SuperResolution = false;
        }
        else
        {
            reader.SuperResolution = true;
            reader.SuperResolutionTier = tier;
        }

        SettingsStore.Save(_shell.Settings);
        ApplySuperResolutionSettings();

        OnPropertyChanged(nameof(CanSuperResolution));
        OnPropertyChanged(nameof(IsSuperResolutionOff));
        OnPropertyChanged(nameof(IsSuperResolutionAuto));
        OnPropertyChanged(nameof(IsSuperResolutionBalanced));
        OnPropertyChanged(nameof(IsSuperResolutionLow));
        OnPropertyChanged(nameof(SuperResolutionMenuLabel));

        ToastNotifier.Show(off ? "超分：关闭" : $"超分：{SuperResolution.Label(tier)}");
        RefreshSuperResolutionPages();
    }

    // ======================= 图片宽度 =======================

    /// <summary>设计基准列宽：原生每页与网页文档都以 920px 为 100%。</summary>
    private const double BasePageWidth = 920;

    /// <summary>页面宽度百分比（30–150）。100% 就是基准列宽。</summary>
    [ObservableProperty]
    private double _imageWidthPercent = 100;

    /// <summary>原生条带里每页的最大宽度；网页那边由页面脚本按同一个百分比算自己的列宽。</summary>
    public double PageMaxWidth => BasePageWidth * Math.Clamp(ImageWidthPercent, 30, 150) / 100;

    public string ImageWidthLabel => $"图片宽度 {ImageWidthPercent:0}%";

    partial void OnImageWidthPercentChanged(double value)
    {
        var clamped = Math.Clamp(value, 20, 150);
        if (Math.Abs(clamped - value) > 0.01)
        {
            // 只夹范围，不做刻度吸附：宽度按实际值走，刻度只是视觉参考。
            ImageWidthPercent = clamped;
            return;
        }

        OnPropertyChanged(nameof(PageMaxWidth));
        OnPropertyChanged(nameof(ImageWidthLabel));

    }

    /// <summary>Ctrl+滚轮临时缩放列宽（只影响当前阅读，不写回设置里的默认值）。</summary>
    public void NudgeImageWidth(double delta) =>
        ImageWidthPercent = Math.Clamp(ImageWidthPercent + delta, 20, 150);

    /// <summary>网页里拖了宽度条：比例已经由页面脚本即时套用，这里只把设置同步回来。</summary>
    public void SetImageWidthFromWeb(double percent) => ImageWidthPercent = Math.Clamp(percent, 20, 150);

    /// <summary>打开章节时把存盘的宽度百分比套回去。</summary>
    public void ApplyImageWidthSettings() => ImageWidthPercent = Math.Clamp(_shell.Settings.Reader.ImageWidthPercent, 20, 150);

    /// <summary>把设置里的超分开关/挡位同步到推理入口（打开章节时调用）。</summary>
    public void ApplySuperResolutionSettings()
    {
        var reader = _shell.Settings.Reader;
        SuperResolution.Enabled = reader.SuperResolution;
        SuperResolution.Tier = string.IsNullOrWhiteSpace(reader.SuperResolutionTier)
            ? SuperResolution.TierAuto
            : reader.SuperResolutionTier;
    }

    /// <summary>
    /// 设置页里拨了「自动开启超分」／换了挡位时，已经打开的阅读器要立刻跟上：
    /// 同步推理入口、通知工具栏与网页脚本，并把窗口里的页面重新排队。
    /// </summary>
    public void ReloadSuperResolutionSettings()
    {
        ApplySuperResolutionSettings();
        OnPropertyChanged(nameof(CanSuperResolution));
        OnPropertyChanged(nameof(IsSuperResolutionOff));
        OnPropertyChanged(nameof(IsSuperResolutionAuto));
        OnPropertyChanged(nameof(IsSuperResolutionBalanced));
        OnPropertyChanged(nameof(IsSuperResolutionLow));
        OnPropertyChanged(nameof(SuperResolutionMenuLabel));
        RefreshSuperResolutionPages();
    }

    /// <summary>
    /// 原生渲染：只给当前视口前后的页面排队超分（一页约 5 秒，预加载的二十页全排队
    /// 会把 CPU 占满好几秒）；换挡位时先把旧挡位的升级图全部退回原图。
    /// </summary>
    public void RefreshSuperResolutionPages()
    {
        if (IsWebtoon)
        {
            if (Strip.Count == 0)
            {
                return;
            }

            var current = Math.Clamp(CurrentIndex, 0, Strip.Count - 1);
            for (var i = 0; i < Strip.Count; i++)
            {
                var page = Strip[i];
                page.DropUpgraded();
                page.SuperResolutionWanted = SuperResolution.Enabled
                    && i >= current - 1
                    && i <= current + 2;

                if (page.SuperResolutionWanted)
                {
                    _ = page.EnsureUpgradedAsync();
                    // 网页渲染没有 Avalonia 位图，预取 2× PNG 落盘让 /p/ 直接命中。
                    _ = SuperResolution.GetUpgradedBytesAsync(page.Source);
                }
            }

            // 换挡位/刚打开超分时强制重排一轮预热窗口（缓存键随挡位变化）。
            CancelSuperResolutionWarm();
            WarmSuperResolutionAhead();
            return;
        }

        if (Pages.Count <= 0)
        {
            return;
        }

        foreach (var page in Pages)
        {
            page.DropUpgraded();
        }

        if (!SuperResolution.Enabled)
        {
            return;
        }

        var index = Math.Clamp(CurrentIndex, 0, Pages.Count - 1);
        _ = Pages[index].EnsureUpgradedAsync();
        if (SpreadRight is { } right)
        {
            _ = right.EnsureUpgradedAsync();
        }

        CancelSuperResolutionWarm();
        WarmSuperResolutionAhead();
    }

    private CancellationTokenSource? _srWarmCts;
    private int _srWarmStart = int.MinValue;
    private int _srWarmCount = -1;
    private int _srWarmChapter = -1;

    /// <summary>
    /// 超分预热：把当前页之后「预加载范围内」的页面提前送进推理队列。
    /// 推理是串行的（一页几秒），所以按离当前页由近到远排，且每次换页只保留最新一轮窗口，
    /// 拖动滚动条时不会把整话塞进队列。网页渲染只负责把 2× PNG 生成并落进 data/sr，
    /// 网页随后的 /p/ 请求直接命中；原生渲染则给页面点亮升级标记，原图一到就换 2×。
    /// </summary>
    public void WarmSuperResolutionAhead()
    {
        if (!SuperResolution.Enabled || Strip.Count == 0)
        {
            CancelSuperResolutionWarm();
            return;
        }

        // 条漫/网页模式下 CurrentIndex 只在开章时写入，滚动位置在 _activeStripIndex 上。
        var start = _activeStripIndex >= 0 && _activeStripIndex < Strip.Count
            ? _activeStripIndex
            : Math.Clamp(CurrentIndex, 0, Strip.Count - 1);
        if (start == _srWarmStart && Strip.Count == _srWarmCount && _srWarmChapter == _chapterIndex)
        {
            return;
        }

        CancelSuperResolutionWarm();
        _srWarmStart = start;
        _srWarmCount = Strip.Count;
        _srWarmChapter = _chapterIndex;
        var cts = new CancellationTokenSource();
        _srWarmCts = cts;

        // 预热页数按实测推理耗时（CPU 性能）动态定：快机器多排几页，慢机器少排，
        // 保证排队总时长大致等于一轮快速滚动的时间，再多也追不上。
        var ahead = SuperResolution.SuggestedAheadPages(_shell.Settings.Reader.PreloadCount);
        _ = WarmSuperResolutionLoopAsync(start, ahead, cts);
    }

    private async Task WarmSuperResolutionLoopAsync(int start, int ahead, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            for (var step = 1; step <= ahead; step++)
            {
                // 先往前（读者滚动的方向），再补一两页回滚位。
                await WarmSuperResolutionPageAsync(start + step, ct).ConfigureAwait(true);
                if (step <= 2)
                {
                    await WarmSuperResolutionPageAsync(start - step, ct).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_srWarmCts, cts))
            {
                _srWarmCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task WarmSuperResolutionPageAsync(int index, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || index < 0 || index >= Strip.Count || !SuperResolution.Enabled)
        {
            return;
        }

        var page = Strip[index];
        if (string.IsNullOrEmpty(page.Source) || page.UpgradedImage is not null)
        {
            return;
        }

        // 原生渲染：先把这一页标进超分窗口，原图还没解出来时也能在它到位后自动接着升级。
        page.SuperResolutionWanted = true;

        if (IsWebtoon)
        {
            // 网页渲染：预生成 2× PNG 落到 data/sr，网页来取时直接命中。
            await SuperResolution.GetUpgradedBytesAsync(page.Source, ct).ConfigureAwait(true);
            return;
        }

        await page.EnsureUpgradedAsync().ConfigureAwait(true);
    }

    private void CancelSuperResolutionWarm()
    {
        var cts = _srWarmCts;
        _srWarmCts = null;
        _srWarmStart = int.MinValue;
        _srWarmCount = -1;
        _srWarmChapter = -1;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>网页渲染时视口顶边下方那一页的索引；页码、进度、轨道都按它走。</summary>
    [ObservableProperty]
    private int _webPageIndex;

    private double _webIntraFraction;

    /// <summary>
    /// 在网络页里滚动的回调：<c>invokeCSharpAction</c> 把顶边下方的页索引送回来。
    /// 这里刻意不经过 <see cref="OnCurrentIndexChanged"/>，否则每滚过一页都会触发
    /// 一次解码加二十页预加载——网页自己已经把图拉下来了。
    /// </summary>
    public void SetWebPageIndex(int index, double fraction)
    {
        if (Strip.Count == 0)
        {
            return;
        }

        // 网页文档的页序与条带顺序一致（滚到底部时宿主会把下一话接在文档末尾），
        // 所以网页报回来的索引就是条带索引。
        index = Math.Clamp(index, 0, Strip.Count - 1);
        fraction = Math.Clamp(fraction, 0, 1);
        if (index == WebPageIndex && Math.Abs(fraction - _webIntraFraction) < 0.01)
        {
            return;
        }

        _webIntraFraction = fraction;
        WebPageIndex = index;

        // 章节切换、轨道重建、进度回写全部交给条带位置处理：网页滚过话边界时，
        // 顶栏的章节名、底部轨道和高亮都必须跟着换，行为和原生条带保持一致。
        SetStripPosition(index, fraction);

        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(PageCurrentText));
        OnPropertyChanged(nameof(PageTotalText));
        OnPropertyChanged(nameof(ReadingProgress));
    }

    /// <summary>
    /// 网页渲染里某一页的图片已经由浏览器取走：底部轨道据此把这一格点亮。
    /// 这条路径不经过 <see cref="StripPage.EnsureImageAsync"/>，条带不持有位图，
    /// 所以「已加载」的阴影必须单独标记，否则轨道永远显示成一片未加载。
    /// </summary>
    public void MarkWebPageLoaded(int stripIndex)
    {

        if (stripIndex < 0 || stripIndex >= Strip.Count)
        {
            return;
        }

        Strip[stripIndex].MarkLoaded();
    }

    /// <summary>
    /// 给一段条带页面补上真实宽高比。网页渲染时新一话是滚到底部才接到文档末尾的，
    /// 那几页必须先用文件头探测排好高度，否则图片落地时会把读者眼前的画面顶走。
    /// </summary>
    /// <param name="budget">
    /// 最多愿意为这件事等多久。图源偶尔会把一次探测拖到几十秒，不能让网页一直空着等比例：
    /// 超时就先用已经拿到的比例排版，剩下的探测在后台继续（下一页滚动时自然就补齐了）。
    /// </param>
    public async Task PrepareStripAspectsAsync(int from, int to, TimeSpan? budget = null, bool allowNetwork = true)
    {
        from = Math.Max(0, from);
        to = Math.Min(Strip.Count - 1, to);
        if (to < from)
        {
            return;
        }

        var gate = new SemaphoreSlim(6);
        var tasks = new List<Task>();
        for (var i = from; i <= to; i++)
        {
            var page = Strip[i];
            if (page.HasKnownAspect || page.Image is not null)
            {
                continue;
            }

            // 并发闸门放在任务内部等，不能在这里等：这里一 await 就把整个循环拖住，
            // 下面那个 budget 要等循环结束才开始计时，等于形同虚设。
            tasks.Add(ProbeAspectAsync(page, gate, allowNetwork));
        }

        if (tasks.Count == 0)
        {
            return;
        }

        var all = Task.WhenAll(tasks);
        if (budget is { } limit)
        {
            var reached = await Task.WhenAny(all, Task.Delay(limit)).ConfigureAwait(true);
            if (reached != all)
            {
                return;
            }
        }

        await all.ConfigureAwait(true);
    }

    /// <summary>网页排版用的宽高比：能查到就用真实比例，查不到才退回占位比例。</summary>
    public double AspectForPage(int pageIndex)
    {
        var i = StripIndexForChapterPage(pageIndex);
        return i >= 0 && i < Strip.Count ? Strip[i].Aspect : 0.695;
    }

    /// <summary>
    /// 让本话每一页都先拥有真实宽高比。网页渲染靠它预留每页高度：没有这个，
    /// 图片懒加载落地时会把视口下方整段推走，跳到后面的页也会落在错误的位置。
    /// </summary>
    public async Task PrepareWebAspectsAsync()
    {
        if (Pages.Count == 0)
        {
            return;
        }

        // 按「这一话的第几页」去找条带项，而不是依赖 StripChapterSpan：
        // 刚加载时章节索引可能还没落定，那时算出来的区间是空的，网页就会全部按
        // 占位比例排版，图片落地时横向留黑边、纵向高度也不对。
        var gate = new SemaphoreSlim(6);
        var tasks = new List<Task>();
        var seen = new HashSet<int>();
        for (var pageIndex = 0; pageIndex < Pages.Count; pageIndex++)
        {
            var stripIndex = StripIndexForChapterPage(pageIndex);
            if (stripIndex < 0 || !seen.Add(stripIndex))
            {
                continue;
            }

            var page = Strip[stripIndex];
            if (page.HasKnownAspect || page.Image is not null)
            {
                continue;
            }

            await gate.WaitAsync().ConfigureAwait(true);
            tasks.Add(ProbeAspectAsync(page, gate));
        }

        await Task.WhenAll(tasks).ConfigureAwait(true);
    }

    private static async Task ProbeAspectAsync(StripPage page, SemaphoreSlim gate, bool allowNetwork = true)
    {
        var held = false;
        try
        {
            // 并发闸门在这里等：调用方要能一口气把整批任务都排上，预算才计得准。
            await gate.WaitAsync().ConfigureAwait(true);
            held = true;

            // 单页也设上限：图源偶尔会挂在一个探测上，不设上限就会拖住整批。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var aspect = await ImageCache.PeekAspectAsync(page.Source, timeout.Token, allowNetwork).ConfigureAwait(true);
            if (aspect is > 0.01)
            {
                page.ApplyKnownAspect(aspect.Value);
            }
        }
        catch (Exception)
        {
            // 探测失败就当没探测到：阅读器按占位比例继续，位图到达后再改高度。
        }
        finally
        {
            if (held)
            {
                gate.Release();
            }
        }
    }

    /// <summary>工具栏按钮：在原生控件与内嵌网页之间切换条漫的图片列表实现。</summary>
    [RelayCommand]
    private void ToggleWebtoonRenderer()
    {
        // 必须在改渲染实现之前取当前页：改完之后 ActivePageIndex 就会去读 WebPageIndex 了。
        var currentPage = ActivePageIndex;

        // 截图遮罩的坐标是绑在渲染实现上的（原生是 DIP 加滚动偏移，网页是页面内归一化矩形），
        // 换过去之后旧落点全部失效，先收起画面；磁盘记录留着，切回来会按新实现再摆一次。
        HideShotOverlays();

        var web = !IsWebStrip;
        Reader.WebtoonRenderer = web ? "web" : "native";
        SettingsStore.Save(_shell.Settings);

        if (web)
        {
            // WebPageIndex 是条带索引（网页文档的页序＝条带顺序），不是话内页号。
            var stripIndex = StripIndexForChapterPage(currentPage);
            WebPageIndex = stripIndex >= 0 ? stripIndex : currentPage;
            _webIntraFraction = 0;
        }

        OnPropertyChanged(nameof(IsWebStrip));
        OnPropertyChanged(nameof(IsWebStripLive));
        OnPropertyChanged(nameof(IsWebStripVisible));
        OnPropertyChanged(nameof(IsShotOverlayVisible));
        OnPropertyChanged(nameof(IsNativeStrip));
        OnPropertyChanged(nameof(WebtoonRendererLabel));
        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(PageCurrentText));
        OnPropertyChanged(nameof(PageTotalText));
        OnPropertyChanged(nameof(ReadingProgress));
    }

    public string ModeLabel => Mode switch
    {
        ReaderMode.Webtoon => "条漫",
        ReaderMode.Single => "单页",
        _ => "双页",
    };

    /// <summary>当前阅读模式的字符串形式，供分段控件双向绑定。</summary>
    public string ModeKey
    {
        get => Mode.ToString();
        set
        {
            if (string.IsNullOrEmpty(value) ||
                string.Equals(value, Mode.ToString(), System.StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _ = SetModeAsync(value);
        }
    }

    /// <summary>页面列表仍在请求中：此时只显示加载动画，「没有可显示的页面」等请求结束再判断。</summary>
    [ObservableProperty]
    private bool _isPagesLoading = true;

    /// <summary>本话确实没有任何可显示的页面（请求已结束）。</summary>
    public bool HasNoPages => !IsPagesLoading && Pages.Count == 0;

    /// <summary>
    /// 需要盖住阅读区、给出「失败原因 + 重试」的情形：请求报错，或图源确实返回了空列表。
    /// 只在请求结束后成立——请求进行中由跳页遮罩负责，两层同时出现会闪一下。
    /// </summary>
    public bool ShowLoadProblem => !IsPagesLoading && (HasError || Pages.Count == 0);

    partial void OnIsPagesLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(HasNoPages));
        OnPropertyChanged(nameof(ShowLoadProblem));
    }

    [RelayCommand]
    private async Task SetModeAsync(string? mode)
    {
        var parsed = mode is not null && Enum.TryParse<ReaderMode>(mode, true, out var value)
            ? value
            : ReaderMode.Webtoon;

        if (_shell.Settings.Reader.Mode == parsed)
        {
            return;
        }

        _shell.Settings.Reader.Mode = parsed;
        SettingsStore.Save(_shell.Settings);

        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(IsWebtoon));
        OnPropertyChanged(nameof(IsSingle));
        OnPropertyChanged(nameof(IsSpread));
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(ModeKey));
        OnPropertyChanged(nameof(SpreadRight));

        if (parsed == ReaderMode.Webtoon)
        {
            await BuildStripAsync().ConfigureAwait(true);
            _trackChapter = -1;
            RebuildTrackForChapter(_chapterIndex);

            // 切到条漫时同样要对齐当前页：网页打开就落在读者刚才看的那一页，
            // 页码与底部进度也按它起算。
            var stripAt = StripIndexForChapterPage(CurrentIndex);
            if (stripAt >= 0)
            {
                _activeStripIndex = stripAt;
            }

            TrackIndex = CurrentIndex;
        }
        else
        {
            _trackChapter = -1;
            TrackPages = Pages.ToList();
            TrackIndex = CurrentIndex;
        }
    }

    /// <summary>为条漫条带加载页面图片（限流、按顺序）。</summary>
    private async Task EnsureVisiblePagesAsync()
    {
        for (var i = 0; i < Pages.Count; i++)
        {
            var page = Pages[i];
            if (page.Image is null)
            {
                await page.EnsureImageAsync().ConfigureAwait(true);
            }
        }
    }

    partial void OnCurrentIndexChanged(int value)
    {
        if (!IsWebtoon)
        {
            TrackIndex = value;
        }

        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(PageCurrentText));
        OnPropertyChanged(nameof(PageTotalText));
        OnPropertyChanged(nameof(ReadingProgress));
        OnPropertyChanged(nameof(SpreadRight));
        NotifyPageVisibility(value);
        _ = ActivatePageAsync(value);

        if (IsNativeStrip && SuperResolution.Enabled)
        {
            RefreshSuperResolutionPages();
        }
    }

    /// <summary>
    /// 翻页时同步「上一页离开视口」。分页模式下没有滚动，当前页就是唯一在视口里的页，
    /// 所以只要清掉离开那一页的上次标记，它再翻回来时就能补试一次。
    /// </summary>
    private void NotifyPageVisibility(int index)
    {
        if (_visiblePageIndex == index)
        {
            return;
        }

        var previous = _visiblePageIndex;
        _visiblePageIndex = index;
        if (previous >= 0 && previous < Pages.Count)
        {
            Pages[previous].OnLeftViewport();
        }
    }

    partial void OnCurrentTranslationChanged(PageTranslation? value)
    {
        OnPropertyChanged(nameof(HasTranslation));
        OnPropertyChanged(nameof(TranslationDetail));
    }

    /// <summary>重试本话的页面列表；绑定在阅读器的空态上。</summary>
    [RelayCommand]
    private async Task ReloadChapterAsync()
    {
        if (Chapter is { } chapter)
        {
            _pageSourceCache.Remove(chapter.Id);
        }

        await LoadAsync().ConfigureAwait(true);
    }

    public async Task LoadAsync()
    {
        IsBusy = true;
        IsPagesLoading = true;

        // 超分开关/挡位每次打开章节都从设置同步一次：设置页可能刚改过。
        ApplySuperResolutionSettings();
        ApplyImageWidthSettings();
        OnPropertyChanged(nameof(CanSuperResolution));
        OnPropertyChanged(nameof(IsSuperResolutionOff));
        OnPropertyChanged(nameof(SuperResolutionMenuLabel));
        OnPropertyChanged(nameof(IsSuperResolutionAuto));
        OnPropertyChanged(nameof(IsSuperResolutionBalanced));
        OnPropertyChanged(nameof(IsSuperResolutionLow));

        // 立刻升起遮罩：它盖住的是本话页面列表仍在请求的那段时间，
        // 以前这段时间会渲染成一个全黑的空阅读器。
        IsJumping = true;
        ClearError();
        OnPropertyChanged(nameof(ShowLoadProblem));

        try
        {
            var sources = await ResolvePageSourcesAsync().ConfigureAwait(true);

            // 首页已经解码好时可以瞬间切换：直接撤掉遮罩，
            // 否则一直保留到该页位图就绪。
            if (sources.Count > 0 && ImageCache.TryGetDecoded(sources[0], 1600, out _))
            {
                IsJumping = false;
            }

            Pages.Clear();
            for (var i = 0; i < sources.Count; i++)
            {
                var page = new ReaderPage(i, sources[i], _shell.Settings.UseDemoLibrary);

                if (!_shell.Settings.UseDemoLibrary)
                {
                    page.Translation = TranslationStore.GetPage(Manga.Id, Chapter?.Id ?? 0, i);
                    if (page.Translation is null)
                    {
                        page.Translation = null;
                    }
                }
                else
                {
                    page.Translation = null;
                }

                Pages.Add(page);
            }

            OnPropertyChanged(nameof(PageLabel));
            OnPropertyChanged(nameof(PageCurrentText));
            OnPropertyChanged(nameof(PageTotalText));
            OnPropertyChanged(nameof(ChapterTitle));
            OnPropertyChanged(nameof(ChapterSubtitle));
            OnPropertyChanged(nameof(ChapterLabel));
            OnPropertyChanged(nameof(CanGoNextChapter));
            OnPropertyChanged(nameof(CanGoPrevChapter));
            OnPropertyChanged(nameof(HasNoPages));
            OnPropertyChanged(nameof(SpreadRight));

            _ = PrefetchNeighboursAsync();

            // 从这一话上次停下的位置继续（服务器的 lastPageRead 是从 0 开始的页索引）。
            // Pages.Count 这时才知道，因此把夹取放在这里。
            var wanted = !_resumeChapterProgress
                ? 0
                : _pendingResumePage >= 0 ? _pendingResumePage : Chapter?.LastPageRead ?? 0;
            var resume = wanted > 0 && wanted < Pages.Count ? wanted : 0;
            _pendingResumePage = -1;
            _startPage = resume;

            if (IsWebtoon)
            {
                await BuildStripAsync().ConfigureAwait(true);
                _trackChapter = -1;
                RebuildTrackForChapter(_chapterIndex);

                // 恢复阅读时条带位置要在一开始就对齐上次那一页：网页第一次打开是按
                // 这里的条带索引定位的。若还停在 BuildStripAsync 给的第 0 页，读者
                // 会先看到第一页，页码与底部进度也跟着错，直到网页回报滚动位置才纠正。
                var resumeStrip = StripIndexForChapterPage(resume);
                if (resumeStrip >= 0)
                {
                    _activeStripIndex = resumeStrip;
                }

                TrackIndex = resume;
            }
            else
            {
                _trackChapter = -1;
                TrackPages = Pages.ToList();
                TrackIndex = resume;
            }

            CurrentIndex = resume;
            await ActivatePageAsync(resume).ConfigureAwait(true);

            if (IsWebtoon && resume > 0 && ResumeHandler is { } resumeHandler)
            {
                // 条带是一个滚动列表，视图必须把页面滚进视野——
                // 而且必须在遮罩后面完成，否则读者会看到先停在第 1 页然后跳走。
                // 
                await resumeHandler(resume).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            // 换话失败时不能把上一话的内容留在屏幕上：这时 Chapter 已经是新的一话，
            // 页码列表、条带和页数轨道却还是旧的。撤掉遮罩后读者会看到「标题换了、
            // 内容没换」的错位画面，而且旧页面会把空态层整个挡住，连错误都看不见。
            // 所以这里清空本话内容，交给失败遮罩显示原因和重试按钮。
            Pages.Clear();
            Strip.Clear();
            _trackChapter = -1;
            TrackPages = [];
            TrackIndex = 0;
            _startPage = 0;
            CurrentPage = null;
            CurrentTranslation = null;
            CurrentIndex = 0;
            Error = ex.Message;
            OnPropertyChanged(nameof(HasNoPages));
            OnPropertyChanged(nameof(ShowLoadProblem));
        }
        finally
        {
            // 保持不透明遮罩直到首页解码完成，否则切换章节时
            // 条带/页面也会闪一下占位背景。
            try
            {
                if (IsWebtoon && Strip.Count > 0)
                {
                    await Strip[0].EnsureImageAsync().ConfigureAwait(true);
                }
                else if (CurrentPage is { } first)
                {
                    await first.EnsureImageAsync().ConfigureAwait(true);
                }
            }
            catch
            {
                // 首页加载失败不能把阅读器留在遮罩下面。
            }

            IsBusy = false;
            IsPagesLoading = false;
            IsJumping = false;
        }
    }

    private async Task<IReadOnlyList<string>> ResolvePageSourcesAsync()
    {
        if (Chapter is null)
        {
            return [];
        }

        if (_pageSourceCache.TryGetValue(Chapter.Id, out var cached))
        {
            return cached;
        }

        if (_shell.Settings.UseDemoLibrary)
        {
            return Enumerable.Range(0, Math.Max(1, Chapter.PageCount))
                .Select(DemoLibrary.PageAsset)
                .ToList();
        }

        _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);

        // 冷门章节的第一次请求可能失败或返回空，因为服务器还在向图源抓取；
        // 片刻之后同样的请求通常就能成功。这里重试正是为了
        // 让章节不至于空白打开、非要用户点第二次。
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var paths = await _shell.Api.FetchChapterPagesAsync(Chapter.Id).ConfigureAwait(true);
                if (paths.Count > 0 || attempt >= 1)
                {
                    var sources = paths.Select(_shell.Api.AbsoluteUrl).ToList();
                    _pageSourceCache[Chapter.Id] = sources;
                    return sources;
                }
            }
            catch (SuwayomiException) when (attempt < 1)
            {
                // 故意吞掉：下面的重试还有一次机会。
            }
            catch (Exception ex) when (attempt < 1 && ex is not OperationCanceledException)
            {
                // 理由同上：下面的重试还有一次机会。
            }

            await Task.Delay(1500).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Warms up the neighbouring chapters: their page list is cached and the first
    /// page is decoded into the image cache, so 上一话 / 下一话 (and the automatic
    /// continuation at the end of a webtoon strip) open without a network stall.
    /// </summary>
    private async Task PrefetchNeighboursAsync()
    {
        if (_shell.Settings.UseDemoLibrary || Chapter is null)
        {
            return;
        }

        _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);

        foreach (var delta in new[] { 1, -1 })
        {
            var index = _chapterIndex + delta;
            if (index < 0 || index >= _chapters.Count)
            {
                continue;
            }

            var chapter = _chapters[index];
            try
            {
                if (!_pageSourceCache.TryGetValue(chapter.Id, out var sources))
                {
                    var paths = await _shell.Api.FetchChapterPagesAsync(chapter.Id).ConfigureAwait(true);
                    sources = paths.Select(_shell.Api.AbsoluteUrl).ToList();
                    _pageSourceCache[chapter.Id] = sources;
                }

                var first = sources.FirstOrDefault();
                if (first is not null)
                {
                    // 预热磁盘/内存缓存；位图本身不保留。
                    _ = ImageCache.LoadAsync(first, 1200);
                }
            }
            catch (Exception)
            {
                // 预取是尽力而为：相邻章节取不到也绝不能中断阅读。
            }
        }
    }

    // ------------------------------------------------------------------ 条漫条带

    /// <summary>
    /// 条漫模式使用的连续条带：当前章节的页面项加上相邻章节的页面项，
    /// 使章节边界能够无缝滚过。
    /// </summary>
    public ObservableCollection<StripPage> Strip { get; } = [];

    /// <summary>底部页数轨道显示的格子：始终是当前屏幕上的那一话。</summary>
    public IReadOnlyList<ITrackCell> TrackPages
    {
        get => _trackPages;
        private set
        {
            _trackPages = value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前可见的页面在 <see cref="TrackPages"/> 中的索引。</summary>
    public int TrackIndex
    {
        get => _trackIndex;
        private set
        {
            if (_trackIndex == value)
            {
                return;
            }

            _trackIndex = value;
            OnPropertyChanged();
        }
    }

    private IReadOnlyList<ITrackCell> _trackPages = [];
    private int _trackIndex = -1;

    private int _stripFrontChapter = -1;
    private int _stripBackChapter = -1;
    private bool _stripExtending;

    /// <summary>同一时刻允许有多少张页面位图处于处理中（下载 + 解码）。</summary>
    private static readonly int MaxConcurrentImageLoads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    /// <summary>预加载共用的并发上限：宽窗口并发加载，但有界。</summary>
    private readonly SemaphoreSlim _imageLoadGate = new(MaxConcurrentImageLoads, MaxConcurrentImageLoads);
    private int _activeStripIndex = -1;
    private double _stripIntraFraction;

    /// <summary>用当前章节填充条带，并开始追加下一话。</summary>
    public async Task BuildStripAsync()
    {
        Strip.Clear();
        _stripFrontChapter = _stripBackChapter = _chapterIndex;
        _activeStripIndex = 0;
        _stripIntraFraction = 0;

        var chapter = _chapters.Count > 0 ? _chapters[_chapterIndex] : null;
        if (chapter is null)
        {
            return;
        }

        var sources = await ResolveChapterSourcesAsync(_chapterIndex).ConfigureAwait(true);
        for (var i = 0; i < sources.Count; i++)
        {
            Strip.Add(CreateStripPage(_chapterIndex, chapter, i, sources[i]));
        }

        // 立刻预热下一话：不只把页面条目挂进条带，还顺带取回它的头几页位图，
        // 这样滚到本话底部时下一话的第一屏已经就绪。
        RequestPrewarmNextChapter();
    }

    private int _prewarmedChapter = -1;

    // 网页模式下 pos 消息很密，靠「同一页 + 时间窗」把重复窗口扫描压掉。
    private int _webAheadIndex = -1;
    private long _webAheadAt;
    private const int WebAheadThrottleMs = 200;

    /// <summary>
    /// 提前取回下一话的头几页位图。条带的加载窗口只覆盖「视口 + 预加载页数」，
    /// 也就是说下一话的图片要在读者快滚到本章末尾时才开始下载；这里把这件事提前。
    /// 每次滚动窗口刷新都会调用，靠 <c>_prewarmedChapter</c> 保证同一话只预热一次。
    /// </summary>
    public void RequestPrewarmNextChapter()
    {
        var next = _stripBackChapter + 1;
        if (next <= _chapterIndex || next >= _chapters.Count || _prewarmedChapter == next)
        {
            return;
        }

        _prewarmedChapter = next;
        _ = PrewarmNextChapterAsync(next);
    }

    private async Task PrewarmNextChapterAsync(int next)
    {
        try
        {
            if (!Strip.Any(page => page.ChapterIndex == next) && !await ExtendStripAsync(1).ConfigureAwait(true))
            {
                return;
            }

            var start = -1;
            for (var i = 0; i < Strip.Count; i++)
            {
                if (Strip[i].ChapterIndex == next)
                {
                    start = i;
                    break;
                }
            }

            if (start < 0)
            {
                return;
            }

            // 一屏半到两屏左右就够衔接，没必要把整话拉下来占内存。
            var pages = Math.Clamp(Reader.PreloadCount, 3, 8);
            var end = Math.Min(start + pages - 1, Strip.Count - 1);
            for (var i = start; i <= end; i++)
            {
                var page = Strip[i];
                if (page.HasImage || !_prewarmInFlight.Add(page.Source))
                {
                    continue;
                }

                _ = LoadWithGateAsync(async () =>
                {
                    try
                    {
                        await page.EnsureImageAsync().ConfigureAwait(true);
                    }
                    finally
                    {
                        _prewarmInFlight.Remove(page.Source);
                    }
                });
            }
        }
        catch (Exception)
        {
            // 预热是尽力而为：失败了等读者滚过去时正常加载。
        }
    }

    private readonly HashSet<string> _prewarmInFlight = new(StringComparer.Ordinal);

    private StripPage CreateStripPage(int chapterIndex, Chapter chapter, int pageIndex, string source)
    {
        var page = new StripPage(chapterIndex, chapter, pageIndex, source);
        var chapterId = chapter.Id;
        var stored = TranslationStore.GetPage(Manga.Id, chapterId, pageIndex);
        if (stored is { IsEmpty: false })
        {
            page.Translation = stored;
        }

        return page;
    }

    /// <summary>条漫条带是按页渲染的，所以新拿到的翻译也必须落到那里。</summary>
    private void ApplyTranslationToStrip(int pageIndex, PageTranslation translation)
    {
        foreach (var strip in Strip)
        {
            if (strip.ChapterIndex == _chapterIndex && strip.PageIndex == pageIndex)
            {
                strip.Translation = translation;
            }
        }
    }

    private async Task<IReadOnlyList<string>> ResolveChapterSourcesAsync(int chapterIndex)
    {
        if (chapterIndex < 0 || chapterIndex >= _chapters.Count)
        {
            return [];
        }

        var chapter = _chapters[chapterIndex];
        if (_pageSourceCache.TryGetValue(chapter.Id, out var cached))
        {
            return cached;
        }

        if (_shell.Settings.UseDemoLibrary)
        {
            var demo = Enumerable.Range(0, Math.Max(1, chapter.PageCount))
                .Select(DemoLibrary.PageAsset)
                .ToList();
            _pageSourceCache[chapter.Id] = demo;
            return demo;
        }

        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            var paths = await _shell.Api.FetchChapterPagesAsync(chapter.Id).ConfigureAwait(true);
            var sources = paths.Select(_shell.Api.AbsoluteUrl).ToList();
            if (sources.Count > 0)
            {
                _pageSourceCache[chapter.Id] = sources;
            }

            return sources;
        }
        catch (Exception ex)
        {
            // 相邻章节加载失败不能把条带弄坏。
            System.Diagnostics.Debug.WriteLine($"[strip] chapter {chapterIndex} failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// 追加（direction &gt; 0）或前置（direction &lt; 0）相邻章节。
    /// 真正加入了条目时返回 true。
    /// </summary>
    public async Task<bool> ExtendStripAsync(int direction)
    {
        if (_stripExtending || Strip.Count == 0)
        {
            return false;
        }

        var target = direction > 0 ? _stripBackChapter + 1 : _stripFrontChapter - 1;
        if (target < 0 || target >= _chapters.Count)
        {
            return false;
        }

        if (Strip.Any(p => p.ChapterIndex == target))
        {
            return false;
        }

        _stripExtending = true;
        try
        {
            var sources = await ResolveChapterSourcesAsync(target).ConfigureAwait(true);
            if (sources.Count == 0)
            {
                return false;
            }

            var chapter = _chapters[target];
            if (direction > 0)
            {
                for (var i = 0; i < sources.Count; i++)
                {
                    Strip.Add(CreateStripPage(target, chapter, i, sources[i]));
                }

                _stripBackChapter = target;
            }
            else
            {
                for (var i = sources.Count - 1; i >= 0; i--)
                {
                    Strip.Insert(0, CreateStripPage(target, chapter, i, sources[i]));
                }

                _stripFrontChapter = target;
                _activeStripIndex += sources.Count;
            }

            return true;
        }
        finally
        {
            _stripExtending = false;
        }
    }

    /// <summary>
    /// 网页渲染模式下的「足量预加载」：每次页码变化都保证视口后方至少有
    /// <paramref name="count"/> 页的图片就绪，不够就继续补，直到跟上设置里的预加载页数。
    /// 网页里的 &lt;img&gt; 由 WebView2 自己取 /p/{i}，而 /p/ 只拿磁盘缓存出图，
    /// 所以这里补的其实是缓存：命中时网页几乎立刻就能画出来，不用等一次网络。
    /// </summary>
    public void RequestWebAhead(int index, int count)
    {
        if (count <= 0 || Strip.Count == 0)
        {
            return;
        }

        // 滚动时 pos 消息来得很密：同一页位置上重复扫同一个窗口没有意义。
        var now = Environment.TickCount64;
        if (index == _webAheadIndex && now - _webAheadAt < WebAheadThrottleMs)
        {
            return;
        }

        _webAheadIndex = index;
        _webAheadAt = now;
        _ = FillWebAheadAsync(index, count);
    }

    private async Task FillWebAheadAsync(int index, int count)
    {
        // 条带末尾已经不够一个窗口时先把下一话挂上来，否则补到本话最后一页就断了。
        if (Strip.Count - 1 - index <= count)
        {
            await ExtendStripAsync(1).ConfigureAwait(true);
        }

        var from = Math.Max(index + 1, 0);
        var to = Math.Min(index + count, Strip.Count - 1);
        if (to < from)
        {
            return;
        }

        await PrefetchStripBytesAsync(from, to).ConfigureAwait(true);

        // 网页模式一根宿主位图都用不上：刚才解码过的也一并放掉，
        // 真正留给网页的是磁盘缓存——/p/ 直接读文件，不再解一次码。
        ReleaseAllStripImages();
    }

    /// <summary>为一个索引窗口加载位图；窗口之外一律保持占位。</summary>
    public async Task EnsureStripImagesAsync(int from, int to)
    {
        from = Math.Max(0, from);
        to = Math.Min(Strip.Count - 1, to);
        if (to < from)
        {
            return;
        }

        // 并发但有界：窗口里可能有 20+ 页，一次一页会让冷启动滚动慢得难以忍受。
        // 而全部同时开始又会打开几十个 HTTP 请求和解码，所以它们统一经过
        // 共享闸门（近的页面优先入队）。
        var loads = new List<Task>(to - from + 1);
        for (var i = from; i <= to; i++)
        {
            loads.Add(LoadWithGateAsync(Strip[i].EnsureImageAsync));
        }

        await Task.WhenAll(loads).ConfigureAwait(true);
    }

    /// <summary>
    /// 在共享并发上限下执行一次页面加载，并防止单页失败拖垮
    /// 整个预加载窗口。
    /// </summary>
    private async Task LoadWithGateAsync(Func<Task> load)
    {
        await _imageLoadGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await load().ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 尽力而为：占位会一直保留到用户再滚回来。
        }
        finally
        {
            _imageLoadGate.Release();
        }
    }

    /// <summary>
    /// 把窗口内页面的原始字节灌进磁盘缓存。网页渲染只需要这个：
    /// 解码出的位图（每页十几 MB）宿主根本不画，纯属白占内存。
    /// </summary>
    private async Task PrefetchStripBytesAsync(int from, int to)
    {
        var tasks = new List<Task>(to - from + 1);
        for (var i = from; i <= to; i++)
        {
            var page = Strip[i];
            tasks.Add(LoadWithGateAsync(async () =>
            {
                var bytes = await ImageCache.ReadCachedBytesAsync(page.Source).ConfigureAwait(true);

                // 字节真的落到本地缓存才算这一页预加载完成：底部轨道要立刻点亮它。
                // 网页真正的取图发生在浏览器发 /p/ 的时候，如果只等那一步，
                // 轨道显示的「已加载」会比实际预加载慢半拍以上，读者看着就是进度条不动。
                // 取失败（null）时绝不能点亮：否则轨道会显示成「已预加载」，
                // 可那一页其实既没进缓存、浏览器也没取到。
                if (bytes is { Length: > 0 })
                {
                    page.MarkLoaded();

                    // 真实宽高比在字节到手的这一刻就能从文件头读出来。网页排版靠它
                    // 撑高度，早一步送到，读者滚过去时就不会再为「占位比例→真实比例」跳动。
                    if (ImageCache.TryReadPixelSize(bytes, out var width, out var height))
                    {
                        var aspect = (double)width / height;
                        if (Math.Abs(aspect - page.Aspect) > 0.002)
                        {
                            page.ApplyKnownAspect(aspect);
                            PageAspectKnown?.Invoke(i, aspect);
                        }
                    }

                    // 超分开着的时候，预加载的每一页都要顺带把 2× 图算出来（结果落 data/sr）。
                    // 只在上屏那一刻才算，读者就会滚一页等一页；这里让推理跟着预加载走。
                    if (SuperResolution.Enabled)
                    {
                        _ = SuperResolution.GetUpgradedBytesAsync(page.Source);
                    }
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(true);
    }

    /// <summary>条带里的位图全部释放（网页渲染模式用）。</summary>
    public void ReleaseAllStripImages()
    {
        for (var i = 0; i < Strip.Count; i++)
        {
            Strip[i].Release();
        }
    }

    /// <summary>释放窗口之外的位图，避免长条带耗尽内存。</summary>
    public void ReleaseStripImagesOutside(int from, int to)
    {
        for (var i = 0; i < Strip.Count; i++)
        {
            if (i < from || i > to)
            {
                Strip[i].Release();
            }
        }
    }

    /// <summary>
    /// 切换章节之后调用：阅读器必须报告新章节的第 1 页，
    /// 而不是继承之前可见页面的索引。
    /// </summary>
    public void ResetToFirstPage()
    {
        if (Pages.Count > 0)
        {
            CurrentIndex = 0;
        }

        if (Strip.Count == 0)
        {
            return;
        }

        var first = 0;
        for (var i = 0; i < Strip.Count; i++)
        {
            if (Strip[i].ChapterIndex == _chapterIndex)
            {
                first = i;
                break;
            }
        }

        SetStripPosition(first, 0);
    }

    /// <summary>滚动过程中调用：顶边下面是哪一页/哪一话。</summary>
    public void SetStripPosition(int index, double intraFraction)
    {
        if (Strip.Count == 0)
        {
            return;
        }

        index = Math.Clamp(index, 0, Strip.Count - 1);
        _stripIntraFraction = Math.Clamp(intraFraction, 0, 1);

        var changedPage = index != _activeStripIndex;
        _activeStripIndex = index;

        var page = Strip[index];
        var chapterChanged = false;
        if (page.ChapterIndex != _chapterIndex)
        {
            var previous = Chapter;
            _chapterIndex = page.ChapterIndex;
            Chapter = _chapters[_chapterIndex];
            chapterChanged = true;
            SyncCurrentChapter();
            OnPropertyChanged(nameof(Chapter));
            OnPropertyChanged(nameof(ChapterTitle));
            OnPropertyChanged(nameof(ChapterSubtitle));
            OnPropertyChanged(nameof(ChapterLabel));
            OnPropertyChanged(nameof(CanGoNextChapter));
            OnPropertyChanged(nameof(CanGoPrevChapter));
            if (previous?.Id != Chapter?.Id)
            {
                _ = PersistProgressAsync(page.PageIndex);
            }
        }

        if (chapterChanged || _trackChapter != page.ChapterIndex)
        {
            RebuildTrackForChapter(page.ChapterIndex);
        }

        TrackIndex = page.PageIndex;

        // 读者滚到哪，就把接下来「预加载范围内」的页面提前送进超分推理：
        // 等滚到那一页时已经是 2×，而不是上屏之后才开始跑。
        WarmSuperResolutionAhead();

        // 记住读者实际所在的位置：条带是连续滚动的，分页模式下的
        // ActivatePageAsync 在这里根本不会执行。限流方式与分页路径一致，
        // 并且在恢复进度后条带仍在稳定期间保持静默——否则自动滚动本身
        // 就会记录下读者从未选择过的页面。
        if (changedPage && !SuppressAutoProgress && !_shell.Settings.UseDemoLibrary && Chapter is not null)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastProgressSync).TotalMilliseconds > 1500)
            {
                _lastProgressSync = now;
                Chapter.LastPageRead = page.PageIndex;
                _ = _shell.Api.SetChapterProgressAsync(Chapter.Id, page.PageIndex);
            }
        }

        if (changedPage)
        {
            CurrentTranslation = page.Translation;
        }

        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(PageCurrentText));
        OnPropertyChanged(nameof(PageTotalText));
        OnPropertyChanged(nameof(ReadingProgress));
    }

    private int _trackChapter = -1;

    /// <summary>
    /// 把底部页数轨道重新指向刚滚入视野的章节，使其格子数量、已加载阴影
    /// 和高亮始终描述可见的那一话。
    /// </summary>
    private void RebuildTrackForChapter(int chapterIndex)
    {
        var span = StripChapterSpan(chapterIndex);
        if (span.start < 0 || span.count == 0)
        {
            return;
        }

        var cells = new List<ITrackCell>(span.count);
        for (var i = 0; i < span.count; i++)
        {
            cells.Add(Strip[span.start + i]);
        }

        _trackChapter = chapterIndex;
        TrackPages = cells;
        TrackIndex = 0;
    }

    /// <summary>把屏幕上这一话内部的页索引映射成条带索引。</summary>
    public int StripIndexForChapterPage(int pageIndex)
    {
        if (Strip.Count == 0)
        {
            return -1;
        }

        var chapterIndex = _activeStripIndex >= 0 && _activeStripIndex < Strip.Count
            ? Strip[_activeStripIndex].ChapterIndex
            : _chapterIndex;

        // 用页号匹配而不是对章节跨度做算术：条带扩张期间，同一话可能
        // 在条带里出现不止一次。
        var first = -1;
        for (var i = 0; i < Strip.Count; i++)
        {
            if (Strip[i].ChapterIndex != chapterIndex)
            {
                continue;
            }

            if (first < 0)
            {
                first = i;
            }

            if (Strip[i].PageIndex == pageIndex)
            {
                return i;
            }
        }

        return first < 0 ? -1 : first + Math.Max(0, pageIndex);
    }
    private (int start, int count) StripChapterSpan(int chapterIndex)
    {
        var start = -1;
        var count = 0;
        for (var i = 0; i < Strip.Count; i++)
        {
            if (Strip[i].ChapterIndex != chapterIndex)
            {
                continue;
            }

            if (start < 0)
            {
                start = i;
            }

            count++;
        }

        return (start, count);
    }

    private async Task PersistProgressAsync(int pageIndex)
    {
        try
        {
            if (_shell.Settings.UseDemoLibrary || Chapter is null)
            {
                return;
            }

            await _shell.Api.SetChapterProgressAsync(Chapter.Id, pageIndex).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // 进度记录是尽力而为。
        }
    }

    private async Task ActivatePageAsync(int index)
    {
        if (index < 0 || index >= Pages.Count)
        {
            return;
        }

        var page = Pages[index];
        CurrentPage = page;
        CurrentTranslation = page.Translation;

        OnPropertyChanged(nameof(PageAspect));
        try
        {
            await page.EnsureImageAsync().ConfigureAwait(true);
        }
        finally
        {
            OnPropertyChanged(nameof(PageAspect));
        }

        // 首次取图自带 3 次自动补试；这里管的是「翻走又翻回来」那种情形，
        // 让读者重新看到这一页时再补一次，而不是把失败页一直晾在那里。
        page.OnBecameVisible();

        // 预热后续页面，数量由（可选的）预加载设置决定。
        var ahead = Reader.PreloadCount;
        if (ahead <= 0)
        {
            ahead = Pages.Count;
        }

        // 网页模式下这些页由 WebView 自己取 /p/，宿主这边读进来的位图一张都画不出来，
        // 磁盘缓存已经由 RequestWebAhead 预热过了，所以跳过。
        if (!IsWebStrip)
        {
            for (var offset = 1; offset <= ahead; offset++)
            {
                if (index + offset >= Pages.Count)
                {
                    break;
                }

                _ = LoadWithGateAsync(Pages[index + offset].EnsureImageAsync);
            }
        }

        TranslateHint = page.HasTranslation
            ? "本页已有翻译 · 可作为参考"
            : AiConfigured
                ? "点击 AI 翻译：本地 OCR 先识别文字，再交给模型翻译"
                : _shell.Settings.UseDemoLibrary
                    ? "示例模式 · 点击 AI 翻译即可预览翻译效果"
                    : "前往「设置 · AI 翻译」配置视觉模型";

        // 限流服务器端进度写入：条漫模式下索引会在每次滚动跨越时变化，
        // 不能把 API 刷爆。
        if (Chapter is not null && !_shell.Settings.UseDemoLibrary)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastProgressSync).TotalMilliseconds > 1500)
            {
                _lastProgressSync = now;
                _ = _shell.Api.SetChapterProgressAsync(Chapter.Id, index);
            }
        }
    }

    [RelayCommand]
    private async Task TranslatePageAsync()
    {
        _translateCts?.Cancel();
        _translateCts = new CancellationTokenSource();
        await TranslateCoreAsync(CurrentPage, _translateCts.Token, manageBusy: true).ConfigureAwait(true);
    }

    /// <summary>
    /// 同一时刻并行翻译多少页。翻译的瓶颈几乎总是模型端的往返时间，
    /// 串行等只是白等；但压得太猛会被服务端限流，所以给个 4 的闸门。
    /// </summary>
    private const int MaxConcurrentPageTranslations = 4;

    /// <summary>并发翻译当前章节的每一页。</summary>
    [RelayCommand]
    private async Task TranslateChapterAsync()
    {
        if (Pages.Count == 0)
        {
            return;
        }

        if (!AiConfigured)
        {
            TranslateStatus = "未配置模型";
            TranslateHint = "尚未配置翻译模型。打开「设置 · AI 翻译」选择服务提供方并填入 API Key。";
            return;
        }

        _translateCts?.Cancel();
        _translateCts = new CancellationTokenSource();
        var ct = _translateCts.Token;

        IsTranslating = true;
        var done = 0;
        var pages = Pages.ToList();
        var total = pages.Count;

        // 闸门限住在跑的页数。本地 OCR 自己还有一把锁（同一时刻只推理一张），
        // 但每页的模型请求可以重叠，所以「OCR 串行 + 翻译并行」仍然省掉大半时间。
        var gate = new SemaphoreSlim(MaxConcurrentPageTranslations, MaxConcurrentPageTranslations);
        var running = new List<Task<bool>>(total);
        _chapterDone = 0;
        _parallelChapter = true;
        try
        {
            foreach (var page in pages)
            {
                await gate.WaitAsync(ct).ConfigureAwait(true);
                running.Add(TranslateOnePageAsync(page, gate, running.Count + 1, total, ct));
            }

            var results = await Task.WhenAll(running).ConfigureAwait(true);
            done = results.Count(ok => ok);
            TranslateStatus = $"整话翻译完成 · {done} 页";
            TranslateHint = "点击气泡可查看原文";
        }
        catch (OperationCanceledException)
        {
            // 已经派出去的页会自己把状态收尾，等它们落定再报「已取消」，免得状态又被覆盖。
            try
            {
                await Task.WhenAll(running).ConfigureAwait(true);
            }
            catch
            {
                // 取消期间的单页异常不必再冒泡。
            }

            if (!_clearRequested)
            {
                TranslateStatus = "已取消";
            }
        }
        catch (Exception ex)
        {
            TranslateStatus = $"整话翻译中断：{ex.Message}";
            TranslateHint = "可稍后重试，或逐页翻译";
        }
        finally
        {
            _parallelChapter = false;
            _chapterProgress = string.Empty;
            _clearRequested = false;
            IsTranslating = false;
            OnPropertyChanged(nameof(TranslationDetail));
            OnPropertyChanged(nameof(HasTranslation));
        }
    }

    /// <summary>翻一页并把闸门还回去；返回值表示这一页是否真的拿到了译文。</summary>
    private async Task<bool> TranslateOnePageAsync(
        ReaderPage page,
        SemaphoreSlim gate,
        int ordinal,
        int total,
        CancellationToken ct)
    {
        try
        {
            _chapterProgress = $"[{ordinal}/{total}] ";
            await TranslateCoreAsync(page, ct, manageBusy: false).ConfigureAwait(true);

            // 并发下每页完成都刷新一次总进度，读者才知道整体还剩多少。
            var finished = Interlocked.Increment(ref _chapterDone);
            if (!ct.IsCancellationRequested)
            {
                TranslateStatus = $"翻译整话 {finished} / {total}…";
            }

            return page.Translation is { IsEmpty: false };
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>整话翻译里已经落定的页数（跨并发页共享，只用于显示进度）。</summary>
    private int _chapterDone;

    /// <summary>
    /// 整话并发翻译期间为 true。这时单页的阶段文案（「正在识别…」「正在翻译…」）
    /// 会被四页同时写进状态栏，读者只看到闪烁，所以整话模式只汇报「完成 X / Y」。
    /// </summary>
    private bool _parallelChapter;

    /// <summary>汇报单页的翻译阶段；整话并发时让位给总进度。</summary>
    private void ReportStage(string text)
    {
        if (!_parallelChapter)
        {
            TranslateStatus = _chapterProgress + text;
        }
    }

    /// <summary>中断正在进行的翻译。已经翻好的页保留，没翻到的页下次再翻。</summary>
    [RelayCommand]
    private void CancelTranslation()
    {
        if (!IsTranslating)
        {
            return;
        }

        _translateCts?.Cancel();

        // 上一次失败留下的提示别跟「已取消」拼在一起。
        TranslateHint = string.Empty;
    }

    /// <summary>
    /// 右键菜单「重新翻译」：只把点中的那一枚气泡的原文按指定语言重新翻译一遍。
    /// 同一页其它气泡、译文位置都不动，也不改动设置里保存的目标语言。
    /// </summary>
    /// <param name="modelOverride">不为空时这一次重译用这份配置（「用其他模型重译」），不改动全局当前模型。</param>
    public async Task RetranslateOverlayAsync(object? page, string? sourceLanguage, int blockIndex = -1, AiSettings? modelOverride = null)
    {
        if (!TryResolveOverlayPage(page, out var chapterId, out var pageIndex, out _, out var apply))
        {
            return;
        }

        var translation = ResolvePageTranslation(page, chapterId, pageIndex);
        if (translation is not { Blocks.Count: > 0 } || blockIndex < 0 || blockIndex >= translation.Blocks.Count)
        {
            return;
        }

        var block = translation.Blocks[blockIndex];
        var original = (block.Original ?? string.Empty).Trim();
        if (original.Length == 0)
        {
            TranslateStatus = "这一枚气泡没有原文，无法重新翻译";
            return;
        }

        var ai = modelOverride ?? _shell.Settings.Ai;
        if (!ai.IsConfigured)
        {
            TranslateStatus = "未配置模型";
            TranslateHint = "尚未配置翻译模型。打开「设置 · AI 翻译」选择服务提供方并填入 API Key。";
            return;
        }

        _translateCts?.Cancel();
        _translateCts = new CancellationTokenSource();
        var ct = _translateCts.Token;

        // 临时换模型时用独立实例，不碰共享 Translator 的当前配置。
        var translator = modelOverride is null ? _shell.Translator : new AiTranslator(ai);

        var target = string.IsNullOrWhiteSpace(ai.TargetLanguage) ? "简体中文" : ai.TargetLanguage;
        var from = string.IsNullOrWhiteSpace(sourceLanguage) ? ai.SourceLanguage : sourceLanguage.Trim();
        if (string.IsNullOrWhiteSpace(from) || from == "自动识别")
        {
            from = "auto";
        }

        IsTranslating = true;
        TranslateStatus = $"正在重新翻译这一枚遮罩（原文语言：{sourceLanguage}）…";
        try
        {
            var translated = await translator
                .TranslateTextsAsync([original], from, target, ct)
                .ConfigureAwait(true);

            ct.ThrowIfCancellationRequested();
            var text = translated.Count > 0 ? translated[0] : null;
            if (string.IsNullOrWhiteSpace(text))
            {
                TranslateStatus = "这一枚气泡没有译出内容";
                return;
            }

            var blocks = translation.Blocks
                .Select((item, index) => index == blockIndex
                    ? new TranslationBlock
                    {
                        X = item.X,
                        Y = item.Y,
                        W = item.W,
                        H = item.H,
                        Original = item.Original,
                        Translated = text.Trim(),
                        Kind = item.Kind,
                        Vertical = item.Vertical,
                        Confidence = item.Confidence
                    }
                    : item)
                .ToList();

            var updated = new PageTranslation
            {
                PageIndex = translation.PageIndex,
                Blocks = blocks,
                Model = translation.Model,
                SourceLanguage = from,
                TargetLanguage = target,
                CreatedAt = translation.CreatedAt,
                IsDemo = translation.IsDemo,
                ElapsedMs = translation.ElapsedMs
            };

            if (!_shell.Settings.UseDemoLibrary)
            {
                // 写盘是同步整文件重写；并发翻译时几页同时落盘会连着卡住 UI 线程。
                var pages = updated;
                var mangaId = Manga.Id;
                var chapterIdForStore = chapterId;
                await Task.Run(
                        () => TranslationStore.Upsert(mangaId, chapterIdForStore, pages),
                        CancellationToken.None)
                    .ConfigureAwait(true);
            }

            apply(updated);
            TranslateStatus = string.Empty;
            TranslateHint = "点击气泡可查看原文";
        }
        catch (OperationCanceledException)
        {
            TranslateStatus = "已取消";
        }
        catch (Exception ex)
        {
            TranslateStatus = ex.Message;
            TranslateHint = "翻译失败，可稍后重试";
        }
        finally
        {
            IsTranslating = false;
            OnPropertyChanged(nameof(TranslationDetail));
            OnPropertyChanged(nameof(HasTranslation));
        }
    }

    /// <summary>
    /// 右键菜单「删除这个遮罩」：只丢掉点中的那一枚气泡，同页其它气泡保持不动。
    /// 一页删空时才把整页译文移除，下次读到这里会重新请求模型。
    /// </summary>
    public void DeleteOverlayBlock(object? page, int blockIndex)
    {
        if (!TryResolveOverlayPage(page, out var chapterId, out var pageIndex, out _, out var apply))
        {
            return;
        }

        var translation = ResolvePageTranslation(page, chapterId, pageIndex);

        if (translation is not { Blocks.Count: > 0 } || blockIndex < 0 || blockIndex >= translation.Blocks.Count)
        {
            return;
        }

        var removed = translation.Blocks[blockIndex];
        var remaining = translation.Blocks
            .Where((_, index) => index != blockIndex)
            .ToList();

        if (remaining.Count == 0)
        {
            TranslationStore.RemovePage(Manga.Id, chapterId, pageIndex);
            apply(null);
            TranslateStatus = $"已删除第 {pageIndex + 1} 页的遮罩";
        }
        else
        {
            // 换一个新的 PageTranslation 实例：属性赋值才会触发通知，网页与原生浮层都靠它重画气泡。
            var updated = new PageTranslation
            {
                PageIndex = translation.PageIndex,
                Blocks = remaining,
                Model = translation.Model,
                SourceLanguage = translation.SourceLanguage,
                TargetLanguage = translation.TargetLanguage,
                CreatedAt = translation.CreatedAt,
                IsDemo = translation.IsDemo,
                ElapsedMs = translation.ElapsedMs
            };

            if (!_shell.Settings.UseDemoLibrary)
            {
                // 写盘是同步整文件重写，扔到线程池上，别让删一枚气泡卡住画面。
                var pages = updated;
                var mangaId = Manga.Id;
                var chapterIdForStore = chapterId;
                _ = Task.Run(() => TranslationStore.Upsert(mangaId, chapterIdForStore, pages));
            }

            apply(updated);
            TranslateStatus = $"已删除「{(removed.Translated ?? removed.Original ?? string.Empty).Trim()}」";
        }

        TranslateHint = "需要时可以重新翻译这一页";
        OnPropertyChanged(nameof(TranslationDetail));
        OnPropertyChanged(nameof(HasTranslation));
    }

    /// <summary>
    /// 右键菜单「删除遮罩」：丢掉这一页存下的译文。下次翻译这一页时会重新请求模型。
    /// </summary>
    public void DeleteOverlay(object? page)
    {
        if (!TryResolveOverlayPage(page, out var chapterId, out var pageIndex, out _, out var apply))
        {
            return;
        }

        TranslationStore.RemovePage(Manga.Id, chapterId, pageIndex);
        apply(null);
        TranslateStatus = $"已删除第 {pageIndex + 1} 页的遮罩";
        TranslateHint = "需要时可以重新翻译这一页";
        OnPropertyChanged(nameof(TranslationDetail));
        OnPropertyChanged(nameof(HasTranslation));
    }

    /// <summary>取这一页当前生效的译文：先看页面对象上挂着的，没有再回存储里取。</summary>
    private PageTranslation? ResolvePageTranslation(object? page, int chapterId, int pageIndex)
    {
        return page switch
        {
            StripPage strip => strip.Translation,
            ReaderPage reader => reader.Translation,
            _ => null
        } ?? TranslationStore.GetPage(Manga.Id, chapterId, pageIndex);
    }

    /// <summary>
    /// 把右键点到的页面对象解成「章节 + 页号 + 图片来源」，并给出把新译文写回该页的动作。
    /// 条漫条带页是 <see cref="StripPage"/>，单页/跨页是 <see cref="ReaderPage"/>。
    /// </summary>
    private bool TryResolveOverlayPage(
        object? page,
        out int chapterId,
        out int pageIndex,
        out string source,
        out Action<PageTranslation?> apply)
    {
        chapterId = 0;
        pageIndex = 0;
        source = string.Empty;
        apply = _ => { };

        switch (page)
        {
            case StripPage strip:
                if (strip.ChapterIndex < 0 || strip.ChapterIndex >= _chapters.Count)
                {
                    return false;
                }

                chapterId = _chapters[strip.ChapterIndex].Id;
                pageIndex = strip.PageIndex;
                source = strip.Source;
                apply = translation =>
                {
                    strip.Translation = translation;
                    var active = _activeStripIndex >= 0 && _activeStripIndex < Strip.Count
                        ? Strip[_activeStripIndex]
                        : null;
                    if (ReferenceEquals(strip, active))
                    {
                        CurrentTranslation = translation;
                        ShowOverlay = translation is not null;
                    }
                };
                return true;

            case ReaderPage reader when Chapter is not null:
                chapterId = Chapter.Id;
                pageIndex = reader.Index;
                source = reader.Source;
                apply = translation =>
                {
                    reader.Translation = translation;
                    if (ReferenceEquals(reader, CurrentPage))
                    {
                        CurrentTranslation = translation;
                        ShowOverlay = translation is not null;
                    }
                };
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// 单独翻译一页（右键菜单用）：先走本地 OCR，识别不到文字再退回视觉模型。
    /// 与 <see cref="TranslateCoreAsync"/> 的区别只在于它不碰当前页的忙碌状态，并且可以指定目标语言。
    /// </summary>
    private async Task<PageTranslation> BuildTranslationForPageAsync(
        int pageIndex,
        string source,
        string? sourceLanguageHint,
        CancellationToken ct)
    {
        var ai = _shell.Settings.Ai;
        var bytes = await ImageCache.ReadBytesAsync(source, ct).ConfigureAwait(true)
            ?? throw new AiTranslationException("无法获取页面图片数据。");

        // 右键菜单「重新翻译」只指定原文语言，目标语言仍是用户设置里的那一项。
        var target = string.IsNullOrWhiteSpace(ai.TargetLanguage) ? "简体中文" : ai.TargetLanguage;
        var hint = string.IsNullOrWhiteSpace(sourceLanguageHint) || sourceLanguageHint == "自动识别"
            ? null
            : sourceLanguageHint;
        var sourceLanguage = hint
            ?? (string.IsNullOrWhiteSpace(ai.SourceLanguage) || ai.SourceLanguage == "auto" ? "auto" : ai.SourceLanguage);

        if (ai.UseLocalOcr && LocalOcr.IsAvailable)
        {
            TranslateStatus = $"第 {pageIndex + 1} 页：本地 OCR 正在识别文字…";
            try
            {
                var (lines, _, _, tag) = await LocalOcr
                    .RecognizeAutoAsync(bytes, ai.OcrLanguage, sourceLanguage, ct)
                    .ConfigureAwait(true);

                if (lines.Count > 0)
                {
                    // sourceLanguage 在上方已经算好「提示语种或 auto」，它本身就是原文语言；
                    // 别再用 tag 顶替（tag 恒为中英模型的 "zh"，英文页会被误标成中文）。
                    var from = sourceLanguage;
                    var translated = await _shell.Translator
                        .TranslateTextsAsync(lines.Select(l => l.Text).ToList(), from, target, ct)
                        .ConfigureAwait(true);
                    return ComposeOcrTranslation(lines, from, translated, tag, pageIndex, target);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                TranslateHint = $"本地 OCR 失败（{ex.Message}），改用视觉模型";
            }
        }

        TranslateStatus = $"第 {pageIndex + 1} 页：正在翻译…";
        return await _shell.Translator
            .TranslateAsync(bytes, pageIndex, 0, 0, ct, target, sourceLanguage)
            .ConfigureAwait(true);
    }

    /// <summary>丢弃本话已存储的所有翻译，让下次运行时重新请求模型。</summary>
    [RelayCommand]
    private void ClearChapterTranslations()
    {
        if (Chapter is null)
        {
            return;
        }

        // 同时停止正在进行的整话翻译，因此清除总是立即生效。
        _clearRequested = true;
        _translateCts?.Cancel();

        TranslationStore.ClearChapter(Manga.Id, Chapter.Id);
        // 「清除本章翻译」是整话清空：截图译文也算这一话的翻译，一起丢掉。
        ClearShotTranslation();

        foreach (var page in Pages)
        {
            page.Translation = null;
        }

        foreach (var strip in Strip.Where(p => p.ChapterIndex == _chapterIndex))
        {
            strip.Translation = null;
        }

        CurrentTranslation = null;
        TranslateStatus = "已清除本章翻译缓存";
        TranslateHint = "下次翻译会重新请求模型";
    }

    // ======================= 截图翻译 =======================

    /// <summary>框选模式：整个阅读区被半透明蒙层盖住，等用户拖出要翻译的矩形。</summary>
    [ObservableProperty]
    private bool _isShotSelecting;

    /// <summary>
    /// 已经框选过、正在显示译文的那些截图遮罩。可以有好几块：
    /// 每按一次「截图翻译」就在同一张定格画面上再框一块，之前的遮罩继续留着，
    /// 只有手动删除（右键菜单）才会消失 —— 和普通翻译遮罩一样是常驻的。
    /// </summary>
    public ObservableCollection<ShotOverlay> ShotOverlays { get; } = [];

    /// <summary>画面上挂着至少一块截图遮罩。</summary>
    public bool HasShotOverlays => ShotOverlays.Count > 0;

    /// <summary>截图翻译正占着阅读区（正在框选，或画面上还挂着译文）。</summary>
    public bool IsShotActive => IsShotSelecting || ShotOverlays.Count > 0;

    /// <summary>网页宿主的可见性。截图翻译不再把网页藏起来：框选与译文都由网页自己画。</summary>
    public bool IsWebStripLive => IsWebStrip;

    /// <summary>
    /// 网页宿主的实际可见性。章节选择浮层是 Avalonia 画在同一个窗口里的，
    /// 压不住 WebView2 那张独立原生表面（它总在最上面），所以浮层开着的这段时间
    /// 先把网页收起来——浮层本身带着暗色遮罩，收起来看不出突兀；关掉立刻放回去，
    /// 网页 DOM 与阅读位置都不受影响。
    /// </summary>
    public bool IsWebStripVisible => IsWebStripLive && !IsChapterPickerOpen;

    /// <summary>原生遮罩层是否要显示。网页模式的气泡画在网页里，宿主的遮罩层让开。</summary>
    public bool IsShotOverlayVisible => !IsWebStrip && ShotOverlays.Count > 0;

    /// <summary>
    /// 宿主那层框选蒙版是否要显示。网页模式下框选由网页自己画（WebView2 会吃掉鼠标），
    /// 宿主这一层留着只会在网页四周露一圈暗色边。
    /// </summary>
    public bool IsShotSelectLayerVisible => IsShotSelecting && !IsWebStrip;

    partial void OnIsShotSelectingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsShotActive));
        OnPropertyChanged(nameof(IsShotSelectLayerVisible));
    }

    /// <summary>
    /// 退出截图翻译（Esc 或菜单「关闭截图翻译」）：只把遮罩从画面上收起来，
    /// 实时内容接管阅读区，磁盘记录原样留着——读者按 Esc 只是想继续看画面，
    /// 再进阅读器时这些译文要还在原地。真的不想再要了用 ClearShotTranslationCommand。
    /// </summary>
    [RelayCommand]
    public void CloseShot()
    {
        HideShotOverlays();
    }

    /// <summary>
    /// 只为换话/换渲染实现把画面上的遮罩收拾干净：磁盘里这一话的记录原样保留，
    /// 下次打开同一话还会按当时的位置摆回来。
    /// </summary>
    private void HideShotOverlays()
    {
        IsShotSelecting = false;
        // 退出/切话后再次进入同一话要能重新恢复，别被「本话已恢复过」挡住。
        _shotRestoredChapterId = int.MinValue;
        _suppressShotPersist = true;
        try
        {
            ShotOverlays.Clear();
        }
        finally
        {
            _suppressShotPersist = false;
        }
    }

    /// <summary>截图遮罩的自增编号：网页侧拿它当键，增删别人时不会错位。</summary>
    private int _shotSeq;

    /// <summary>
    /// 新建一块截图遮罩。<paramref name="top"/> 是「内容坐标」的纵向位置
    /// （框选时的屏幕位置 + 当时的滚动偏移），所以之后滚动时按偏移重算屏幕落点即可。
    /// </summary>
    public ShotOverlay AddShotOverlay(
        double left,
        double top,
        double contentTop,
        double width,
        double height,
        int pageIndex = -1,
        int id = 0,
        Rect? pageRect = null)
    {
        var overlay = new ShotOverlay(id > 0 ? id : ++_shotSeq, left, top, width, height)
        {
            ContentTop = contentTop,
            PageIndex = pageIndex,
            PageRect = pageRect
        };
        ShotOverlays.Add(overlay);
        return overlay;
    }

    /// <summary>
    /// 条漫滚动时把所有截图遮罩挪到新位置。译文必须跟着内容走：
    /// 读者往下滚一屏，被框住的那句台词也往上走一屏，译文得跟过去。
    /// </summary>
    public void SyncShotScroll(double offset)
    {
        foreach (var overlay in ShotOverlays)
        {
            overlay.ApplyScrollOffset(offset);
        }
    }

    /// <summary>收起截图翻译的遮罩，并丢掉这一话存下的记录（文本级缓存不动，再框同一块地方仍可命中）。</summary>
    [RelayCommand]
    public void ClearShotTranslation()
    {
        if (_suppressShotPersist)
        {
            ShotOverlays.Clear();
            return;
        }

        if (Chapter is not null && !_shell.Settings.UseDemoLibrary)
        {
            ShotOverlayStore.ClearChapter(Manga.Id, Chapter.Id);
        }

        _suppressShotPersist = true;
        try
        {
            ShotOverlays.Clear();
        }
        finally
        {
            _suppressShotPersist = false;
        }
    }

    /// <summary>
    /// 恢复遮罩期间不要回写磁盘：读出来的东西原样写回去只会多一次整文件重写。
    /// 换话/换渲染实现时清空画面也不该把上一话的记录删掉，同样靠它挡住。
    /// </summary>
    private bool _suppressShotPersist;

    /// <summary>这一话是否已经从磁盘恢复过（同一话重载时不重复叠加）。</summary>
    private int _shotRestoredChapterId = int.MinValue;

    /// <summary>把画面上现有的遮罩整表写回这一话的记录文件。</summary>
    private void PersistShotOverlays()
    {
        if (_suppressShotPersist || Chapter is null || _shell.Settings.UseDemoLibrary)
        {
            return;
        }

        var records = new List<ShotOverlayRecord>(ShotOverlays.Count);
        foreach (var overlay in ShotOverlays)
        {
            records.Add(new ShotOverlayRecord
            {
                Id = overlay.Id,
                PageIndex = overlay.PageIndex,
                Left = overlay.Left,
                Top = overlay.Top,
                Width = overlay.Width,
                Height = overlay.Height,
                ContentTop = overlay.ContentTop,
                PageX = overlay.PageRect?.X,
                PageY = overlay.PageRect?.Y,
                PageW = overlay.PageRect?.Width,
                PageH = overlay.PageRect?.Height,
                OcrTag = overlay.OcrTag,
                Translation = overlay.Translation
            });
        }

        ShotOverlayStore.Save(Manga.Id, Chapter.Id, records);
    }

    /// <summary>
    /// 把这一话上次留下的遮罩摆回画面。退出阅读器再进来、重启应用都会走到这里。
    ///
    /// 只恢复「框在哪、译了什么」：框选时裁下来的像素没有存，所以这些块之后
    /// 若想换语种重译，走的是「把已有原文再翻一遍」，不会重新 OCR。
    /// </summary>
    /// <param name="scrollOffset">当前条漫滚动偏移，用来把内容坐标换算成屏幕落点。</param>
    public void RestoreShotOverlays(double scrollOffset = 0)
    {
        if (Chapter is null || _shell.Settings.UseDemoLibrary)
        {
            return;
        }

        if (_shotRestoredChapterId == Chapter.Id)
        {
            return;
        }

        _shotRestoredChapterId = Chapter.Id;

        var records = ShotOverlayStore.Load(Manga.Id, Chapter.Id);
        if (records.Count == 0)
        {
            return;
        }

        _suppressShotPersist = true;
        try
        {
            ShotOverlays.Clear();
            foreach (var record in records)
            {
                var overlay = new ShotOverlay(
                    record.Id,
                    record.Left,
                    record.ContentTop - scrollOffset,
                    record.Width,
                    record.Height)
                {
                    ContentTop = record.ContentTop,
                    PageIndex = record.PageIndex,
                    OcrTag = record.OcrTag,
                    Translation = record.Translation
                };

                if (record.PageX is { } px && record.PageY is { } py && record.PageW is { } pw && record.PageH is { } ph)
                {
                    overlay.PageRect = new Rect(px, py, pw, ph);
                }

                // 恢复出来的块已经译好，不要再盖一层「正在识别文字…」。
                overlay.IsBusy = false;
                ShotOverlays.Add(overlay);
                if (record.Id > _shotSeq)
                {
                    _shotSeq = record.Id;
                }
            }
        }
        finally
        {
            _suppressShotPersist = false;
        }

        OnPropertyChanged(nameof(HasShotOverlays));
        OnPropertyChanged(nameof(IsShotActive));
        OnPropertyChanged(nameof(IsShotOverlayVisible));
    }

    /// <summary>右键菜单「删除这个遮罩」：只丢掉这一块，画面上其它块继续留着。</summary>
    public void RemoveShotOverlay(ShotOverlay overlay)
    {
        ShotOverlays.Remove(overlay);
    }

    /// <summary>截图遮罩专用的取消源：重译一块遮罩不该打断整话翻译。</summary>
    private CancellationTokenSource? _shotRetranslateCts;

    /// <summary>
    /// 右键菜单「重新翻译」：按指定源语言把这一块遮罩重做一遍。
    ///
    /// 换了语种就换了识别模型——原文本来就是用错的模型认出来的，只把认错的字再翻一遍
    /// 没有意义。所以语种和当初 OCR 用的模型不一致时，先拿框选时留下的像素按新语种
    /// 重新 OCR，再翻译；模型没变就只重翻文字。矩形和别的遮罩一律不动，也不写整页缓存。
    /// </summary>
    public async Task RetranslateShotOverlayAsync(ShotOverlay? overlay, string? sourceLanguage, AiSettings? modelOverride = null)
    {
        if (overlay is null)
        {
            return;
        }

        var ai = modelOverride ?? _shell.Settings.Ai;
        if (!ai.IsConfigured)
        {
            TranslateStatus = "未配置模型";
            TranslateHint = "尚未配置翻译模型。打开「设置 · AI 翻译」选择服务提供方并填入 API Key。";
            return;
        }

        _shotRetranslateCts?.Cancel();
        _shotRetranslateCts = new CancellationTokenSource();
        var ct = _shotRetranslateCts.Token;

        // 临时换模型时用独立实例，不碰共享 Translator 的当前配置。
        var translator = modelOverride is null ? _shell.Translator : new AiTranslator(ai);
        var target = string.IsNullOrWhiteSpace(ai.TargetLanguage) ? "简体中文" : ai.TargetLanguage;
        var automatic = string.IsNullOrWhiteSpace(sourceLanguage) || sourceLanguage == "自动识别";
        var wantedTag = OcrTagFor(sourceLanguage);
        var from = automatic ? "auto" : sourceLanguage!.Trim();

        // 语种变了、又留着那一块像素、而且本地 OCR 可用：先按新语种重新识别文字。
        var needsOcr = !automatic
            && wantedTag is not null
            && overlay.Image is { Length: > 0 }
            && !string.Equals(wantedTag, overlay.OcrTag, StringComparison.Ordinal)
            && LocalOcr.IsAvailable;

        TranslateStatus = automatic
            ? "正在按自动识别重新翻译这一块…"
            : $"正在按「{sourceLanguage}」重新识别并翻译这一块…";

        try
        {
            if (needsOcr)
            {
                // 语种明确给了就用那一套模型，不再跑自动猜测（否则韩文页又会被中文模型盖掉）。
                var recognized = await LocalOcr
                    .RecognizeAsync(overlay.Image!, wantedTag!, ct)
                    .ConfigureAwait(true);
                var lines = recognized.Lines;
                var tag = wantedTag!;

                if (lines.Count == 0)
                {
                    TranslateStatus = $"用{sourceLanguage}模型没认出文字";
                    TranslateHint = "这一块可能不是该语种，换个源语言再试";
                    return;
                }

                var keptLines = DropBlacklisted(ai, lines);
                if (keptLines.Count == 0)
                {
                    TranslateStatus = "识别到的文字全部命中翻译黑名单，已跳过";
                    TranslateHint = "可在「设置 → AI 翻译 → 翻译黑名单」里调整";
                    return;
                }

                // from 在方法开头就算好了（明确语种或 auto），这里直接沿用：
                // 用它当原文语言，词表缓存也按它分桶；tag 只记录用的是哪套模型。
                var translatedLines = await TranslateShotLinesAsync(keptLines, from, target, ct, translator).ConfigureAwait(true);
                overlay.OcrTag = tag;
                overlay.Translation = ComposeOcrTranslation(
                    keptLines, from, translatedLines, tag, overlay.Translation?.PageIndex ?? (CurrentPage?.Index ?? 0), target);
                TranslateStatus = $"已按「{sourceLanguage}」重新识别 · {keptLines.Count} 行文字";
                TranslateHint = "点击气泡可查看原文";
                PersistShotOverlays();
                return;
            }

            if (overlay.Translation is not { Blocks.Count: > 0 } translation)
            {
                TranslateStatus = "这一块遮罩没有原文，无法重新翻译";
                return;
            }

            var originals = translation.Blocks
                .Select(block => (block.Original ?? string.Empty).Trim())
                .ToList();
            if (originals.All(text => text.Length == 0))
            {
                TranslateStatus = "这一块遮罩没有原文，无法重新翻译";
                return;
            }

            var translated = await translator
                .TranslateTextsAsync(originals, from, target, ct)
                .ConfigureAwait(true);

            var blocks = new List<TranslationBlock>(translation.Blocks.Count);
            for (var i = 0; i < translation.Blocks.Count; i++)
            {
                var item = translation.Blocks[i];
                blocks.Add(new TranslationBlock
                {
                    X = item.X,
                    Y = item.Y,
                    W = item.W,
                    H = item.H,
                    Original = item.Original,
                    // 黑名单命中的块保持原样，不要因为一次重译又把水印翻出来。
                    Translated = ai.IsBlacklisted(item.Original) ? item.Translated : (i < translated.Count ? translated[i] : item.Translated),
                    Kind = item.Kind,
                    Vertical = item.Vertical,
                    Confidence = item.Confidence
                });
            }

            // 换一个新实例：遮罩控件靠属性变更重画气泡。
            overlay.Translation = new PageTranslation
            {
                PageIndex = translation.PageIndex,
                Blocks = blocks,
                Model = translation.Model,
                SourceLanguage = from,
                TargetLanguage = target,
                CreatedAt = translation.CreatedAt,
                IsDemo = translation.IsDemo,
                ElapsedMs = translation.ElapsedMs
            };

            TranslateStatus = string.Empty;
            TranslateHint = "点击气泡可查看原文";
            PersistShotOverlays();
        }
        catch (OperationCanceledException)
        {
            TranslateStatus = "已取消";
        }
        catch (Exception ex)
        {
            TranslateStatus = ex.Message;
            TranslateHint = "翻译失败，可稍后重试";
        }
    }

    /// <summary>
    /// 右键菜单选的源语言对应哪套 OCR 模型。韩语用韩文模型，日语/英语用中英模型
    /// （它能认拉丁字母，日文汉字也凑合）；「自动识别」返回 null 表示走自动猜测。
    /// </summary>
    private static string? OcrTagFor(string? sourceLanguage)
    {
        if (string.IsNullOrWhiteSpace(sourceLanguage) || sourceLanguage == "自动识别")
        {
            return null;
        }

        return sourceLanguage.Contains('韩') ? "ko" : LocalOcr.ModelTag;
    }

    /// <summary>
    /// 截图翻译：对框选出来的那一块画面做 OCR 与翻译，结果作为遮罩浮在截图位置上。
    /// 完全独立于当前页的翻译：只认截图里的字，几何位置就是截图矩形。
    /// 每调用一次就在画面上多挂一块遮罩，之前那些原样留着。
    /// </summary>
    public async Task TranslateShotAsync(
        byte[] image,
        double left,
        double top,
        double width,
        double height,
        int pageIndex = -1,
        double contentTop = double.NaN,
        int id = 0,
        Rect? pageRect = null,
        CancellationToken ct = default)
    {
        // 未给内容坐标时就把屏幕位置当内容坐标（分页模式没有滚动，两者其实是一回事）。
        var overlay = AddShotOverlay(
            left,
            top,
            double.IsNaN(contentTop) ? top : contentTop,
            width,
            height,
            pageIndex,
            id,
            pageRect);

        // 留好这一块像素：右键「重新翻译 → 韩语/日语」时要换识别模型重跑，
        // 光把已经认错的原文再翻一遍没有意义。
        overlay.Image = image;

        try
        {
            var ai = _shell.Settings.Ai;
            var target = string.IsNullOrWhiteSpace(ai.TargetLanguage) ? "简体中文" : ai.TargetLanguage;
            var hint = string.IsNullOrWhiteSpace(ai.SourceLanguage) || ai.SourceLanguage == "auto"
                ? null
                : ai.SourceLanguage;

            if (ai.UseLocalOcr && LocalOcr.IsAvailable)
            {
                TranslateStatus = "截图翻译：本地 OCR 正在识别文字…";
                try
                {
                    var (lines, _, _, tag) = await LocalOcr
                        .RecognizeAutoAsync(image, ai.OcrLanguage, ai.SourceLanguage, ct)
                        .ConfigureAwait(true);

                    var kept = DropBlacklisted(ai, lines);
                    if (kept.Count > 0)
                    {
                        // hint 为空就是「自动识别」，同样不能用 OCR tag 冒充页面语言。
                        var from = hint ?? "auto";
                        var translated = await TranslateShotLinesAsync(kept, from, target, ct).ConfigureAwait(true);
                        overlay.OcrTag = tag;
                        overlay.Translation = ComposeOcrTranslation(kept, from, translated, tag, CurrentPage?.Index ?? 0, target);
                        TranslateStatus = $"截图翻译完成 · {kept.Count} 行文字";
                        ToastNotifier.Show($"截图翻译完成 · {kept.Count} 行文字");
                        return;
                    }

                    if (lines.Count > 0)
                    {
                        // 认出字了，但全命中黑名单：没必要再花一次视觉模型的额度。
                        ToastNotifier.Show("识别到的文字都命中翻译黑名单，已跳过");
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    TranslateHint = $"截图 OCR 失败（{ex.Message}），改用视觉模型";
                }
            }

            if (!AiConfigured)
            {
                TranslateStatus = "未配置模型";
                TranslateHint = "本地 OCR 没认出文字，而尚未配置翻译模型。打开「设置 · AI 翻译」选择服务提供方并填入 API Key。";
                return;
            }

            // 兜底：把这一块截图直接交给视觉模型，块的坐标同样是归一化的。
            TranslateStatus = "截图翻译：正在用视觉模型翻译…";
            var raw = await _shell.Translator
                .TranslateAsync(image, 0, 0, 0, ct, target, hint ?? "auto")
                .ConfigureAwait(true);

            // 视觉模型自己框的块，只能事后按原文过滤黑名单。
            var result = DropBlacklisted(ai, raw);

            if (result.IsEmpty)
            {
                // 认不出字的框不必在画面上留一块空壳。
                ShotOverlays.Remove(overlay);
                TranslateStatus = raw.IsEmpty ? "截图里没有识别到文字" : "文字命中翻译黑名单，已跳过";
                return;
            }

            overlay.Translation = result;
            TranslateStatus = $"截图翻译完成 · {result.Blocks.Count} 行文字";
            ToastNotifier.Show($"截图翻译完成 · {result.Blocks.Count} 行文字");
        }
        catch (OperationCanceledException)
        {
            ShotOverlays.Remove(overlay);
            TranslateStatus = string.Empty;
        }
        catch (Exception ex)
        {
            ShotOverlays.Remove(overlay);
            TranslateStatus = "截图翻译失败";
            TranslateHint = ex.Message;
            ToastNotifier.Show($"截图翻译失败：{ex.Message}", TKCode.Arc.ToastKind.Error);
        }
        finally
        {
            overlay.IsBusy = false;
            IsShotSelecting = false;
            // Translation / OcrTag 是遮罩入集合后才写上去的，CollectionChanged 那时
            // 已经过去了；这里补一次落盘，译文和判定用的 OCR 标记才会一起存下。
            PersistShotOverlays();
        }
    }

    /// <summary>
    /// 逐行翻译截图里的文字，先用文本级缓存命中一部分，只把没见过的句子发给模型。
    /// 同一句台词在不同截图里重复出现时不会重复消耗 token。
    /// </summary>
    private async Task<IReadOnlyList<string>> TranslateShotLinesAsync(
        IReadOnlyList<OcrLine> lines,
        string from,
        string to,
        CancellationToken ct,
        AiTranslator? translator = null)
    {
        var result = new string[lines.Count];
        var pending = new List<string>();
        var slotOf = new int[lines.Count];
        var slotIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < lines.Count; i++)
        {
            var text = (lines[i].Text ?? string.Empty).Trim();
            slotOf[i] = -1;
            if (text.Length == 0)
            {
                result[i] = string.Empty;
                continue;
            }

            if (ScreenshotTextCache.TryGet(from, to, text, out var cached))
            {
                result[i] = cached;
                continue;
            }

            if (!slotIndex.TryGetValue(text, out var slot))
            {
                slot = pending.Count;
                slotIndex[text] = slot;
                pending.Add(text);
            }

            slotOf[i] = slot;
        }

        if (pending.Count == 0)
        {
            return result;
        }

        TranslateStatus = $"截图翻译：{pending.Count} 行文字正在翻译…";
        var worker = translator ?? _shell.Translator;
        var fresh = await worker
            .TranslateTextsAsync(pending, from, to, ct)
            .ConfigureAwait(true);

        for (var slot = 0; slot < pending.Count; slot++)
        {
            var text = slot < fresh.Count ? fresh[slot] : string.Empty;
            if (!string.IsNullOrWhiteSpace(text))
            {
                ScreenshotTextCache.Put(from, to, pending[slot], text);
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (slotOf[i] >= 0)
            {
                result[i] = slotOf[i] < fresh.Count ? fresh[slotOf[i]] : lines[i].Text;
            }
        }

        return result;
    }


    private async Task TranslateCoreAsync(ReaderPage? page, CancellationToken ct, bool manageBusy)
    {
        if (page is null)
        {
            return;
        }

        if (page.Translation is { IsEmpty: false } cached)
        {
            // 整话翻译过程中，这不能从可见页面手里抢走浮层。
            if (ReferenceEquals(page, CurrentPage))
            {
                CurrentTranslation = cached;
                ShowOverlay = true;
            }

            ReportStage($"本页已有翻译（{cached.Model}）");
            ApplyTranslationToStrip(page.Index, cached);
            return;
        }

        // 翻译始终走已配置的模型：OCR 只负责准备文本。
        if (!AiConfigured)
        {
            TranslateStatus = _chapterProgress + "未配置模型";
            TranslateHint = "尚未配置翻译模型。打开「设置 · AI 翻译」选择服务提供方并填入 API Key。";
            return;
        }

        if (manageBusy)
        {
            IsTranslating = true;
        }

        page.IsTranslating = true;
        page.TranslateError = null;
        ReportStage("正在识别画面与文字…");

        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            PageTranslation? result = null;

            {
                var ai = _shell.Settings.Ai;
                byte[]? bytes = null;

                // 阶段 1：离线 OCR —— 在本地找出文字与气泡框。
                if (ai.UseLocalOcr && LocalOcr.IsAvailable)
                {
                    ReportStage("本地 OCR 正在识别文字…");
                    try
                    {
                        bytes = await page.EnsureBytesAsync(ct).ConfigureAwait(true);
                        if (bytes is not null)
                        {
                            var (lines, width, height, tag) = await LocalOcr
                                .RecognizeAutoAsync(bytes, ai.OcrLanguage, ai.SourceLanguage, ct)
                                .ConfigureAwait(true);

                            if (lines.Count > 0)
                            {
                                result = await BuildOcrTranslationAsync(lines, tag, ct, page.Index).ConfigureAwait(true);
                            }
                            else
                            {
                                TranslateHint = "本地 OCR 未识别到文字，改用视觉模型重试";
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        TranslateHint = $"本地 OCR 失败（{ex.Message}），改用视觉模型";
                    }
                }

                // 阶段 2b：退回到视觉模型路径。
                if (result is null)
                {
                    ReportStage("视觉模型正在框选气泡…");
                    bytes ??= await page.EnsureBytesAsync(ct).ConfigureAwait(true);
                    if (bytes is null)
                    {
                        throw new AiTranslationException("无法获取页面图片数据。");
                    }

                    ReportStage("正在翻译…");
                    result = await _shell.Translator
                        .TranslateAsync(bytes, page.Index, page.PixelWidth, page.PixelHeight, ct)
                        .ConfigureAwait(true);

                    // 视觉模型自己框的块，只能事后按原文过滤黑名单。
                    result = DropBlacklisted(_shell.Settings.Ai, result);
                }

                if (!_shell.Settings.UseDemoLibrary && Chapter is not null)
                {
                    TranslationStore.Upsert(Manga.Id, Chapter.Id, result);
                }
            }
            ct.ThrowIfCancellationRequested();

            if (result is null)
            {
                throw new AiTranslationException("本页没有可翻译的文本。");
            }

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;

            page.Translation = result;
            if (ReferenceEquals(page, CurrentPage))
            {
                CurrentTranslation = result;
                ShowOverlay = true;
            }

            ApplyTranslationToStrip(page.Index, result);
            if (result.IsEmpty)
            {
                ReportStage("本页没有检测到需要翻译的文本");
            }
            else if (!_parallelChapter)
            {
                // 整话并发时这里不能清空状态栏，否则别的页刚写上的进度会被抹掉。
                TranslateStatus = string.Empty;
                TranslateHint = "点击气泡可查看原文";
            }
        }
        catch (OperationCanceledException)
        {
            // 清除翻译 cancels the run on purpose; that message must survive.
            if (!_clearRequested)
            {
                ReportStage("已取消");
            }
        }
        catch (Exception ex)
        {
            page.TranslateError = ex.Message;
            TranslateStatus = ex.Message;
            TranslateHint = "翻译失败，可稍后重试";
        }
        finally
        {
            page.IsTranslating = false;
            if (manageBusy)
            {
                IsTranslating = false;
            }

            OnPropertyChanged(nameof(TranslationDetail));
            OnPropertyChanged(nameof(HasTranslation));
        }
    }

    /// <summary>隐藏提示胶囊（视图在短暂延迟后调用）。</summary>
    public void DismissNotice()
    {
        TranslateStatus = string.Empty;
        OnPropertyChanged(nameof(ShowNotice));
    }


    /// <summary>上一次 OCR 产出的行（未配置模型时使用）。</summary>
    private IReadOnlyList<OcrLine> OcrTextOnly { get; set; } = Array.Empty<OcrLine>();

    private string OcrLanguageTag { get; set; } = string.Empty;

    /// <summary>例如整话翻译中的 "[12/209] "，否则为空。</summary>
    private string _chapterProgress = string.Empty;

    /// <summary>Set while 清除翻译 is cancelling a run, so the cancel is not reported as an error.</summary>
    private bool _clearRequested;

    /// <summary>阶段 2：把 OCR 行发给文本模型并重建文本块。</summary>
    private async Task<PageTranslation> BuildOcrTranslationAsync(
        IReadOnlyList<OcrLine> lines,
        string tag,
        CancellationToken ct,
        int pageIndex = -1)
    {
        var ai = _shell.Settings.Ai;
        // tag 说的是「哪套 OCR 模型读的」，不是页面语言——中英共用同一套模型，
        // 英文页的 tag 同样是 "zh"。把它当原文语言发给模型，英文原文会被当成
        // 已经是中文的条目原样吐回来。自动识别就交给模型自己判断。
        var source = string.IsNullOrWhiteSpace(ai.SourceLanguage) || ai.SourceLanguage == "auto"
            ? "auto"
            : ai.SourceLanguage;

        // 黑名单命中的行就地丢掉：不翻、也不占气泡。
        var kept = DropBlacklisted(ai, lines);
        if (kept.Count == 0)
        {
            ReportStage("识别到的文字全部命中翻译黑名单，已跳过");
            return new PageTranslation();
        }

        ReportStage($"已识别 {kept.Count} 行文字，正在翻译…");

        var translated = await _shell.Translator
            .TranslateTextsAsync(kept.Select(l => l.Text).ToList(), source, ai.TargetLanguage, ct)
            .ConfigureAwait(true);

        // 整话并发翻译时不能用 CurrentPage：那几页都不是当前页，页号会全写错。
        var index = pageIndex >= 0 ? pageIndex : CurrentPage?.Index ?? 0;
        return ComposeOcrTranslation(kept, source, translated, tag, index, ai.TargetLanguage);
    }

    /// <summary>
    /// 丢掉命中翻译黑名单的 OCR 行。设置里的黑名单是每行一个词条，
    /// 原文只要包含其中任意一条就整行跳过。
    /// </summary>
    private static List<OcrLine> DropBlacklisted(Models.AiSettings ai, IReadOnlyList<OcrLine> lines)
    {
        if (lines.Count == 0)
        {
            return [];
        }

        if (ai.Blacklist.Count == 0)
        {
            return [.. lines];
        }

        var kept = new List<OcrLine>(lines.Count);
        foreach (var line in lines)
        {
            if (!ai.IsBlacklisted(line.Text))
            {
                kept.Add(line);
            }
        }

        return kept;
    }

    /// <summary>把命中黑名单的译文块剔掉（视觉模型路径用：框已经画好了，只能事后过滤）。</summary>
    private static PageTranslation DropBlacklisted(Models.AiSettings ai, PageTranslation translation)
    {
        if (ai.Blacklist.Count == 0 || translation.Blocks.Count == 0)
        {
            return translation;
        }

        var kept = translation.Blocks.Where(b => !ai.IsBlacklisted(b.Original)).ToList();
        if (kept.Count == translation.Blocks.Count)
        {
            return translation;
        }

        var filtered = new PageTranslation
        {
            PageIndex = translation.PageIndex,
            Model = translation.Model,
            SourceLanguage = translation.SourceLanguage,
            TargetLanguage = translation.TargetLanguage,
            CreatedAt = translation.CreatedAt,
            IsDemo = translation.IsDemo,
            ElapsedMs = translation.ElapsedMs
        };

        foreach (var block in kept)
        {
            filtered.Blocks.Add(block);
        }

        return filtered;
    }

    /// <summary>
    /// 把 OCR 行与译文拼成一页的翻译结果。整话翻译与右键菜单「重新翻译为…」共用，
    /// 区别只在页号与目标语言由调用方给定。
    /// </summary>
    private PageTranslation ComposeOcrTranslation(
        IReadOnlyList<OcrLine> lines,
        string sourceLanguage,
        IReadOnlyList<string> translated,
        string tag,
        int pageIndex,
        string targetLanguage)
    {
        var blocks = new List<TranslationBlock>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var (bx, by, bw, bh) = FitBox(line, isTranslation: true);
            blocks.Add(new TranslationBlock
            {
                X = bx,
                Y = by,
                W = bw,
                H = bh,
                Original = line.Text,
                Translated = i < translated.Count ? translated[i] : line.Text,
                Kind = "speech",
                Vertical = line.Vertical,
                Confidence = 0.78
            });
        }

        return new PageTranslation
        {
            PageIndex = pageIndex,
            Blocks = blocks,
            Model = $"本地 OCR（{tag}）+ {_shell.Translator.ModelLabel}",
            SourceLanguage = sourceLanguage,
            TargetLanguage = targetLanguage,
            IsDemo = false
        };
    }

    /// <summary>
    /// 竖排日文的列又高又窄，而中文/拉丁文替换需要更宽的框，
    /// 因此围绕矩形中心放大，而不是画在原来的列里。
    /// </summary>
    private static (double X, double Y, double W, double H) FitBox(OcrLine line, bool isTranslation)
    {
        if (!line.Vertical)
        {
            var extra = isTranslation ? 0.06 : 0.02;
            var w = Math.Clamp(line.W + extra, 0.05, 0.92);
            var x = Math.Clamp(line.CenterX - w / 2, 0, 1 - w);
            return (x, line.Y, w, Math.Clamp(line.H, 0.03, 0.9));
        }

        var factor = isTranslation ? 2.6 : 1.25;
        var width = Math.Clamp(line.W * factor, 0.09, 0.62);
        var cx = Math.Clamp(line.CenterX - width / 2, 0, 1 - width);
        var height = Math.Clamp(line.H * (isTranslation ? 1.05 : 1.0), 0.05, 0.7);
        return (cx, line.Y, width, height);
    }

    private void GoTo(int index)
    {
        if (Pages.Count == 0)
        {
            return;
        }

        var target = Math.Clamp(index, 0, Pages.Count - 1);
        if (IsSpread)
        {
            target -= target % 2;
        }

        CurrentIndex = target;
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        var next = CurrentIndex + (IsSpread ? 2 : 1);
        if (next < Pages.Count)
        {
            CurrentIndex = next;
            return;
        }

        await MoveChapterAsync(1).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task PreviousAsync()
    {
        var previous = CurrentIndex - (IsSpread ? 2 : 1);
        if (previous >= 0)
        {
            CurrentIndex = previous;
            return;
        }

        await MoveChapterAsync(-1).ConfigureAwait(true);
    }

    /// <summary>绑定在页数轨道上：点击格子跳到那一页。</summary>
    [RelayCommand]
    private void GoToPage(int index) => GoTo(index);

    [RelayCommand]
    private void ToggleOverlay() => ShowOverlay = !ShowOverlay;

    [RelayCommand]
    private void ToggleChrome() => IsChromeVisible = !IsChromeVisible;

    [RelayCommand]
    private async Task NextChapterAsync() => await MoveChapterAsync(1).ConfigureAwait(true);

    [RelayCommand]
    private async Task PreviousChapterAsync() => await MoveChapterAsync(-1).ConfigureAwait(true);

    [RelayCommand]
    private async Task ClearTranslationAsync()
    {
        var page = CurrentPage;
        if (page is null)
        {
            return;
        }

        page.Translation = null;
        CurrentTranslation = null;

        if (!_shell.Settings.UseDemoLibrary && Chapter is not null)
        {
            TranslationStore.ClearChapter(Manga.Id, Chapter.Id);
        }

        TranslateStatus = "已清除本话翻译";
        await Task.CompletedTask;
    }

    [RelayCommand]
    private void Close()
    {
        PersistProgress();
        _shell.GoBackCommand.Execute(null);
    }

    public void PersistProgress()
    {
        if (Chapter is null)
        {
            return;
        }

        // 条漫模式下位置由条带驱动：CurrentIndex 只在章节加载时（或分页模式下）写入，
        // 因此滚过之后再关闭阅读器，会被存成章节打开时的那一页。
        // 
        var page = ActivePageIndex;
        CurrentIndex = page;
        Chapter.LastPageRead = page;

        if (_shell.Settings.UseDemoLibrary)
        {
            return;
        }

        try
        {
            _ = _shell.Api.SetChapterProgressAsync(Chapter.Id, page);

            if (page >= Pages.Count - 1)
            {
                Chapter.IsRead = true;
                _ = _shell.Api.SetChapterReadAsync(Chapter.Id, true);
            }
        }
        catch
        {
            // 进度同步是尽力而为。
        }
    }

    /// <summary>阅读器此刻实际显示的页面（这一话内的页号），网页渲染与原生条带共用。</summary>
    public int ActivePageIndex => IsWebtoon && _activeStripIndex >= 0 && _activeStripIndex < Strip.Count
        ? Strip[_activeStripIndex].PageIndex
        : CurrentIndex;

    private async Task MoveChapterAsync(int delta)
    {
        var target = _chapterIndex + delta;
        if (target < 0 || target >= _chapters.Count)
        {
            return;
        }

        PersistProgress();

        _chapterIndex = target;
        _resumeChapterProgress = false;
        _pendingResumePage = -1;
        // 换话瞬间把「当前页」归零：条带重建前后会各同步一次网页文档，
        // 若这里还留着上一话的页码，新一话就会从上一话停下的地方打开，
        // 浏览器也照那个位置往下取图（看起来就是「预加载了上一话进度之后的页数」）。
        _activeStripIndex = 0;
        Chapter = _chapters[target];
        SyncCurrentChapter();
        OnPropertyChanged(nameof(Chapter));
        OnPropertyChanged(nameof(ChapterLabel));
        OnPropertyChanged(nameof(CanGoNextChapter));
        OnPropertyChanged(nameof(CanGoPrevChapter));

        await LoadAsync().ConfigureAwait(true);
    }
}
