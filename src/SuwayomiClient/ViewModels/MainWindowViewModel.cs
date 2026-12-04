using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.ViewModels;

public partial class NavItem : ObservableObject
{
    private bool _isActive;

    public NavItem(string key, string title, string caption, string iconKey)
    {
        Key = key;
        Title = title;
        Caption = caption;
        IconKey = iconKey;
    }

    public string Key { get; }

    public string Title { get; }

    public string Caption { get; }

    /// <summary>图标控件所绘制的 StreamGeometry 的资源键。</summary>
    public string IconKey { get; }

    /// <summary>解析后的几何图形，从应用资源中查找得到。</summary>
    public Avalonia.Media.Geometry? Icon =>
        Avalonia.Application.Current is { } app &&
        app.TryFindResource(IconKey, out var value)
            ? value as Avalonia.Media.Geometry
            : null;

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }
}

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly SuwayomiApi _api = new();

    public MainWindowViewModel()
    {
        Settings = SettingsStore.Load();
        Translator = new AiTranslator(Settings.Ai);
        // OCR 并发上限与 auto 时先用的模型都存在设置里，启动时就把这两项调好。
        Services.Ocr.LocalOcr.Configure(Settings.Ai.OcrMaxConcurrency, Settings.Ai.AutoOcrLanguage);

        NavItems =
        [
            new NavItem("library", "书架", "我的收藏", "IconLibrary"),
            new NavItem("browse", "发现", "图源探索", "IconCompass"),
            new NavItem("history", "历史", "阅读记录", "IconClock"),
            new NavItem("extensions", "扩展", "图源插件", "IconPuzzle"),
            new NavItem("models", "模型", "翻译模型", "IconSparkles"),
            new NavItem("settings", "设置", "偏好与 AI", "IconGear")
        ];

        Library = new LibraryViewModel(this);
        Browse = new BrowseViewModel(this);
        History = new HistoryViewModel(this);
        Extensions = new ExtensionsViewModel(this);
        Models = new ModelsViewModel(this);
        SettingsPage = new SettingsViewModel(this);

        Current = Library;
        UpdateActive("library");
        RefreshServerStatus();
    }

    public AppSettings Settings { get; private set; }

    public AiTranslator Translator { get; private set; }

    public ObservableCollection<NavItem> NavItems { get; }

    public LibraryViewModel Library { get; }

    public BrowseViewModel Browse { get; }

    public HistoryViewModel History { get; }

    public ExtensionsViewModel Extensions { get; }

    /// <summary>「模型」页：管理多份翻译模型配置。</summary>
    public ModelsViewModel Models { get; }

    public SettingsViewModel SettingsPage { get; }

    [ObservableProperty]
    private ViewModelBase? _current;

    [ObservableProperty]
    private bool _isImmersive;

    [ObservableProperty]
    private string _serverStatus = "演示模式";

    [ObservableProperty]
    private bool _isOnline;

    [ObservableProperty]
    private string _statusDetail = "正在使用内置示例书库";

    public Avalonia.Controls.GridLength SidebarWidth =>
        IsImmersive ? new Avalonia.Controls.GridLength(0) : new Avalonia.Controls.GridLength(238);

    /// <summary>
    /// 侧边栏实际宽度。用 double 而不是 GridLength，是为了让它能挂 DoubleTransition——
    /// 进出阅读器时侧栏要跟内容区的交叉淡入一起滑进滑出，而不是瞬间消失/弹出。
    /// </summary>
    public double SidebarWidthValue => IsImmersive ? 0 : 238;

    public double SidebarOpacity => IsImmersive ? 0 : 1;

    public bool IsSidebarVisible => !IsImmersive;

    public bool ShowTitleBar => !IsImmersive;

    public Avalonia.Controls.GridLength TitleBarHeight =>
        IsImmersive ? new Avalonia.Controls.GridLength(0) : new Avalonia.Controls.GridLength(46);

    public double TitleBarHeightValue => IsImmersive ? 0 : 46;

    public double TitleBarOpacity => IsImmersive ? 0 : 1;

    /// <summary>
    /// 页面切换期间为 true。交叉淡入时新旧两页叠在一起，而背景极光每 33ms 就重绘一次、
    /// 玻璃背板跟着重新采样模糊——两页 + 持续重采样的背景，过渡必然掉帧。
    /// 所以过渡一开始就把极光停住，动画结束再放开。
    /// </summary>
    [ObservableProperty]
    private bool _isPageTransitioning;

    public bool AuroraAnimate => !IsPageTransitioning;

    /// <summary>交叉淡入的时长，与 MainWindow.axaml 里 CrossFade 的 Duration 保持一致。</summary>
    private static readonly TimeSpan PageTransitionDuration = TimeSpan.FromMilliseconds(240);

    /// <summary>连续切页时只让最后一次的延时生效，否则早先的计时器会提前把极光放回来。</summary>
    private int _transitionGeneration;

    partial void OnIsPageTransitioningChanged(bool value) =>
        OnPropertyChanged(nameof(AuroraAnimate));

    partial void OnCurrentChanged(ViewModelBase? value)
    {
        IsPageTransitioning = true;
        _ = EndPageTransitionAsync(++_transitionGeneration);
    }

    private async Task EndPageTransitionAsync(int generation)
    {
        await Task.Delay(PageTransitionDuration).ConfigureAwait(true);
        if (generation == _transitionGeneration)
        {
            IsPageTransitioning = false;
        }
    }

    partial void OnIsImmersiveChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(SidebarWidthValue));
        OnPropertyChanged(nameof(SidebarOpacity));
        OnPropertyChanged(nameof(IsSidebarVisible));
        OnPropertyChanged(nameof(ShowTitleBar));
        OnPropertyChanged(nameof(TitleBarHeight));
        OnPropertyChanged(nameof(TitleBarHeightValue));
        OnPropertyChanged(nameof(TitleBarOpacity));
    }

    public string AiStatus => Settings.Ai.IsConfigured
        ? $"AI 已就绪 · {Translator.ModelLabel}"
        : "AI 翻译未配置";

    public bool AiReady => Settings.Ai.IsConfigured;

    public bool AiNotReady => !AiReady;

    public bool IsDemo => Settings.UseDemoLibrary;

    public SuwayomiApi Api => _api;

    /// <summary>
    /// 详情页是从哪个列表页打开来的。从详情页返回时必须回到那里，而不是一律落到书库——
    /// 否则从「发现」打开一部漫画后，返回会把用户扔回书架，搜索结果也随之丢失。
    /// </summary>
    private string _originKey = "library";

    /// <summary>
    /// 进入阅读器之前所在的页面：返回按钮要原路回到这里。从详情页点「开始阅读」进来时
    /// 是一份 MangaDetailViewModel，从历史/书库的「继续阅读」进来时则是那份列表页。
    /// 启动参数直接进阅读器时为空，返回时兜底回详情页。
    /// </summary>
    private ViewModelBase? _readerOrigin;
    private ReaderViewModel? _activeReader;

    private ViewModelBase PageFor(string key) => key switch
    {
        "browse" => Browse,
        "history" => History,
        "extensions" => Extensions,
        "models" => Models,
        "settings" => SettingsPage,
        _ => Library
    };

    private static string KeyFor(ViewModelBase page) => page switch
    {
        BrowseViewModel => "browse",
        HistoryViewModel => "history",
        ExtensionsViewModel => "extensions",
        ModelsViewModel => "models",
        SettingsViewModel => "settings",
        _ => "library"
    };

    [RelayCommand]
    private async Task Navigate(NavItem? item)
    {
        if (item is null)
        {
            return;
        }

        IsImmersive = false;

        var target = item.Key switch
        {
            "browse" => (ViewModelBase)Browse,
            "history" => History,
            "extensions" => Extensions,
            "models" => Models,
            "settings" => SettingsPage,
            _ => Library
        };

        // 已经在该页：重复点击当前激活项不应重新进入页面，
        // 那会重跑一次（昂贵的）首次加载。
        if (ReferenceEquals(Current, target))
        {
            return;
        }

        _originKey = item.Key;
        UpdateActive(item.Key);
        Current = target;

        // 自行拉取数据的页面在首次访问时才懒加载。
        switch (item.Key)
        {
            case "browse":
                // 1600 个图源加上下拉框负担很重；先让页面过渡绘制完成。
                Dispatcher.UIThread.Post(() => _ = Browse.LoadAsync(), DispatcherPriority.Background);
                break;
            case "history":
                // 拉取并填充列表开销很大；先让页面过渡跑完自己的帧，
                // 否则侧栏动画会卡顿。
                Dispatcher.UIThread.Post(
                    () => _ = History.LoadAsync(),
                    DispatcherPriority.Background);
                break;
            case "extensions":
                Dispatcher.UIThread.Post(
                    () => _ = Extensions.LoadAsync(),
                    DispatcherPriority.Background);
                break;
        }
    }

    private void UpdateActive(string key)
    {
        foreach (var nav in NavItems)
        {
            nav.IsActive = string.Equals(nav.Key, key, StringComparison.Ordinal);
        }
    }

    /// <summary>供书库主卡片的「浏览全部」按钮使用。</summary>
    [RelayCommand]
    private Task BrowseAllAsync() => Navigate(NavItems.FirstOrDefault(n => n.Key == "browse"));

    /// <summary>
    /// 页面交叉淡入是 0.24s。沉浸式布局（侧栏 + 标题栏）的收放要等旧页面先淡下去，
    /// 否则过渡中的旧页面会被侧栏宽度/标题栏高度一路挤压，看起来像画面在变形。
    /// </summary>
    private static readonly TimeSpan ChromeTransitionDelay = TimeSpan.FromMilliseconds(240);

    public void OpenManga(Manga manga, bool restoreChrome = true)
    {
        var detail = new MangaDetailViewModel(this, manga);
        if (restoreChrome)
        {
            IsImmersive = false;
        }

        Current = detail;
        _ = detail.LoadAsync();
    }

    public void OpenReader(Manga manga, System.Collections.Generic.IReadOnlyList<Chapter> chapters, int index)
    {
        // 记下进阅读器之前在哪一页，返回按钮要原路返回。
        _readerOrigin = Current;
        var reader = new ReaderViewModel(this, manga, chapters, index);
        _activeReader = reader;
        Current = reader;
        _ = reader.LoadAsync();
        // 先进阅读器、再收侧栏：进入时阅读器是从「带侧栏」的宽度平滑展开到全屏，
        // 而不是一上来就占满全屏、让侧栏凭空消失。
        _ = CollapseChromeAsync(reader);
    }

    private async Task CollapseChromeAsync(ReaderViewModel reader)
    {
        await Task.Delay(ChromeTransitionDelay).ConfigureAwait(true);
        // 用户可能已经开始返回，别把后到的沉浸态盖回去。
        if (ReferenceEquals(Current, reader))
        {
            IsImmersive = true;
        }
    }

    /// <summary>直接从历史记录页打开某一话。</summary>
    public async Task OpenHistoryAsync(HistoryEntry entry)
    {
        var demo = Settings.UseDemoLibrary;
        var isDemoEntry = string.Equals(entry.Source, "\u672c\u5730\u793a\u4f8b\u6e90", StringComparison.Ordinal);

        // 演示数据的 id（1001..1012）会与服务器的真实 id 冲号，
        // 因此演示记录按标题而不是 id 来解析。
        Manga? manga = null;
        var demoIndex = -1;

        if (isDemoEntry)
        {
            var list = DemoLibrary.Mangas;
            for (var i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Title, entry.Title, StringComparison.Ordinal))
                {
                    manga = list[i];
                    demoIndex = i;
                    break;
                }
            }
        }

        if (manga is null)
        {
            manga = Library.Find(entry.MangaId);
            if (manga is not null && !string.Equals(manga.Title, entry.Title, StringComparison.Ordinal))
            {
                manga = null;
            }
        }

        if (manga is null && !demo && !isDemoEntry)
        {
            manga = await Api.GetMangaAsync(entry.MangaId).ConfigureAwait(true);
        }

        manga ??= new Manga
        {
            Id = entry.MangaId,
            Title = entry.Title,
            ThumbnailUrl = entry.Cover,
            SourceName = entry.Source
        };

        System.Collections.Generic.IReadOnlyList<Chapter> chapters;
        if (isDemoEntry || demo)
        {
            chapters = DemoLibrary.BuildChapters(manga.Id, Math.Max(demoIndex, 0));
        }
        else
        {
            try
            {
                chapters = await Api.GetChaptersAsync(manga.Id).ConfigureAwait(true);
            }
            catch (System.Exception)
            {
                chapters = [];
            }
        }

        if (chapters.Count == 0)
        {
            chapters = DemoLibrary.BuildChapters(manga.Id, Math.Max(demoIndex, 0));
        }

        // 先用章节 id 精确定位：同一个漫画的章节编号会重复（分季重编号、外传），
        // 服务端也可能把编号解析成 0，只按编号找会落到第一话上。
        var index = -1;
        if (entry.ChapterId > 0)
        {
            for (var i = 0; i < chapters.Count; i++)
            {
                if (chapters[i].Id == entry.ChapterId)
                {
                    index = i;
                    break;
                }
            }
        }

        if (index < 0 && entry.ChapterNumber > 0)
        {
            for (var i = 0; i < chapters.Count; i++)
            {
                if (System.Math.Abs(chapters[i].ChapterNumber - entry.ChapterNumber) < 0.001)
                {
                    index = i;
                    break;
                }
            }
        }

        if (index < 0 && !string.IsNullOrWhiteSpace(entry.ChapterName))
        {
            var wanted = entry.ChapterName.Trim();
            for (var i = 0; i < chapters.Count; i++)
            {
                if (string.Equals(chapters[i].Name.Trim(), wanted, System.StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }
        }

        if (index < 0)
        {
            index = 0;
        }


        OpenReader(manga, chapters, index);
    }

    [RelayCommand]
    private async Task GoBack()
    {
        switch (Current)
        {
            case ReaderViewModel reader:
            {
                reader.PersistProgress();
                if (reader.Chapter is { } continueChapter)
                {
                    Library.RecordContinue(reader.Manga, continueChapter, reader.CurrentIndex);
                }

                // 原路返回：回到点开这一话之前所在的页面。详情页点「开始阅读」进来的
                // 回详情页；历史/书库「继续阅读」直接进阅读器的，回那份列表页。
                var target = _readerOrigin;
                if (target is null)
                {
                    // 启动参数直接进阅读器，没有来源页：兜底回详情页。
                    OpenManga(reader.Manga, restoreChrome: false);
                    target = Current ?? Library;
                }
                else if (target is not MangaDetailViewModel)
                {
                    // 列表页：侧栏高亮也跟着回到当初那一页。
                    _originKey = KeyFor(target);
                    UpdateActive(_originKey);
                }

                if (!ReferenceEquals(Current, target))
                {
                    Current = target;
                }

                _readerOrigin = null;

                _activeReader = null;
                // 先让目标页在全屏布局里淡入，等阅读器淡得差不多了再收回侧栏与标题栏。
                await Task.Delay(ChromeTransitionDelay).ConfigureAwait(true);
                if (ReferenceEquals(Current, target))
                {
                    IsImmersive = false;
                }

                break;
            }
            case MangaDetailViewModel:
                IsImmersive = false;
                // 回到详情页当初被打开的那个列表页。
                UpdateActive(_originKey);
                Current = PageFor(_originKey);
                break;
            case BrowseViewModel or ExtensionsViewModel or ModelsViewModel or SettingsViewModel:
                IsImmersive = false;
                _originKey = "library";
                UpdateActive("library");
                Current = Library;
                break;
        }
    }

    /// <summary>
    /// 阅读器工具栏的「主页」按钮：回当前漫画的详情页（书架详情），方便看信息、选章节。
    /// 返回箭头走 <see cref="GoBack"/> 是原路返回到进阅读器之前那一页，两者分工不同。
    /// 顺序与 GoBack 一致：先换页让旧页面淡出，再收起侧栏与标题栏，
    /// 否则正在淡出的阅读器会被侧栏宽度一路挤压，看起来像画面在变形。
    /// </summary>
    [RelayCommand]
    private async Task GoHome()
    {
        if (Current is ReaderViewModel reader)
        {
            reader.PersistProgress();
            if (reader.Chapter is { } chapter)
            {
                Library.RecordContinue(reader.Manga, chapter, reader.CurrentIndex);
            }

            _readerOrigin = null;

            _activeReader = null;
            // 新建详情页而不是复用进阅读器前的那份：读了几话之后进度变了，
            // 重新加载才能把最新进度和章节列表显示出来。
            OpenManga(reader.Manga, restoreChrome: false);
            // 「书架详情」按书架的来源处理：从详情页再按返回时回书架。
            _originKey = "library";
            UpdateActive("library");
            await Task.Delay(ChromeTransitionDelay).ConfigureAwait(true);
            if (Current is MangaDetailViewModel)
            {
                IsImmersive = false;
            }
            return;
        }

        // 理论上主页按钮只在阅读器里出现；兜底回书库首页。
        _originKey = "library";
        UpdateActive("library");
        Current = Library;
        await Task.Delay(ChromeTransitionDelay).ConfigureAwait(true);
        if (ReferenceEquals(Current, Library))
        {
            IsImmersive = false;
        }
    }

    /// <summary>设置页改了超分开关后，让已经打开的阅读器立刻同步（工具栏按钮、网页脚本、排队）。</summary>
    public void RefreshOpenReader() => _activeReader?.ReloadSuperResolutionSettings();

    public void ApplySettings(AppSettings settings, bool rebindModels = true)
    {
        Settings = settings;
        Translator.UpdateSettings(settings.Ai);
        Services.Ocr.LocalOcr.Configure(settings.Ai.OcrMaxConcurrency, settings.Ai.AutoOcrLanguage);
        SettingsStore.Save(settings);

        // 设置页可能刚改过超分开关：已经打开的阅读器要立刻跟着变。
        RefreshOpenReader();

        _api.Configure(settings.ServerUrl, settings.Username, settings.Password);
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(AiStatus));
        OnPropertyChanged(nameof(AiReady));
        OnPropertyChanged(nameof(AiNotReady));
        OnPropertyChanged(nameof(IsDemo));
        // 模型配置可能刚在「模型」页改过，让设置页的摘要跟着变。
        SettingsPage.RefreshModelSummary();
        // 设置页保存时整份设置被克隆替换，模型页要重新挂到新的配置实例上；
        // 模型页自己保存时不能再回灌，否则编辑到一半会被重置。
        if (rebindModels)
        {
            Models.Rebind();
        }

        RefreshServerStatus();
    }

    /// <summary>设置页里的「管理翻译模型」入口：跳到「模型」页。</summary>
    public void OpenModels()
    {
        var item = NavItems.FirstOrDefault(n => n.Key == "models");
        if (item is not null)
        {
            NavigateCommand.Execute(item);
        }
    }

    public void RefreshServerStatus()
    {
        if (Settings.UseDemoLibrary)
        {
            ServerStatus = "演示模式";
            StatusDetail = "内置示例书库 · 无需服务器";
            IsOnline = false;
            return;
        }

        ServerStatus = "已连接";
        StatusDetail = SuwayomiApi.NormalizeBase(Settings.ServerUrl);
        IsOnline = true;
    }

    public async Task ProbeServerAsync()
    {
        if (Settings.UseDemoLibrary)
        {
            RefreshServerStatus();
            return;
        }

        try
        {
            _api.Configure(Settings.ServerUrl, Settings.Username, Settings.Password);
            var info = await _api.TestConnectionAsync().ConfigureAwait(true);
            ServerStatus = string.IsNullOrWhiteSpace(info.Name) ? "已连接" : info.Name!;
            StatusDetail = $"v{info.Version} · {SuwayomiApi.NormalizeBase(Settings.ServerUrl)}";
            IsOnline = true;
        }
        catch (Exception ex)
        {
            ServerStatus = "连接失败";
            StatusDetail = ex.Message;
            IsOnline = false;
        }
    }
}
