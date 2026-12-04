using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;

namespace Suwayomi.Client.ViewModels;

public partial class LibraryViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;
    private readonly List<Manga> _all = [];
    private bool _loaded;

    // 「继续阅读」要的那一条历史对服务端来说是一次带排序的全表查询（实测 1.3–2.3 秒），
    // 每次点击都现查会让按钮像卡住了一样。这里在书架加载时就先查一次留着，
    // 点击时直接用；读完一话回到书架时再用阅读器自己的进度覆盖缓存，保证不会指向旧位置。
    //
    // 缓存不设有效期：它记的是「我上一次读到哪」，只有本进程里又读了新的一话才会变。
    // 早先给它加了 90 秒过期，结果启动预热来的那份在两分钟后就成了废纸——按钮又开始
    // 现查那一两秒的全表历史，用户看到的正是「点进去又要等一会」。只有网络失败时
    // 才在后台重试刷新，见 ScheduleHistoryRefresh。
    private IReadOnlyList<Services.SuwayomiApi.ChapterHistoryItem>? _historyCache;
    private System.DateTime _historyCacheAt;
    private System.Threading.Tasks.Task<IReadOnlyList<Services.SuwayomiApi.ChapterHistoryItem>>? _historyFetchTask;
    private System.Threading.Tasks.Task? _historyRefreshTask;
    private static readonly System.TimeSpan HistoryRetryInterval = System.TimeSpan.FromSeconds(20);

    public LibraryViewModel(MainWindowViewModel shell)
    {
        _noticeTimer = new Avalonia.Threading.DispatcherTimer(
            System.TimeSpan.FromSeconds(2),
            Avalonia.Threading.DispatcherPriority.Background,
            OnNoticeTimeout);

        // 横幅轮换：每 6 秒换下一本，鼠标点小封面也能直接切过去。
        _heroTimer = new Avalonia.Threading.DispatcherTimer(
            System.TimeSpan.FromSeconds(6),
            Avalonia.Threading.DispatcherPriority.Background,
            OnHeroTick);

        _shell = shell;
        SortOptions = ["最近更新", "标题 A→Z", "未读优先", "收藏时间"];
        SelectedSort = SortOptions[0];
    }

    private readonly Avalonia.Threading.DispatcherTimer _heroTimer;

    /// <summary>横幅里轮换展示的书（最多 3 本），由定时器与点击共同驱动。</summary>
    public ObservableCollection<HeroSlide> HeroItems { get; } = [];

    [ObservableProperty]
    private int _heroIndex;

    /// <summary>中间那张：当前展示的书，在 XAML 里最后绘制，所以永远压在最上层。</summary>
    [ObservableProperty]
    private HeroSlide? _heroCenter;

    /// <summary>右侧后层：下一本。</summary>
    [ObservableProperty]
    private HeroSlide? _heroRight;

    /// <summary>左侧后层：上一本。</summary>
    [ObservableProperty]
    private HeroSlide? _heroLeft;

    partial void OnHeroIndexChanged(int value)
    {
        if (value >= 0 && value < HeroItems.Count)
        {
            ApplyHeroSelection(value);
        }
    }

    private void OnHeroTick(object? sender, System.EventArgs e)
    {
        if (HeroItems.Count < 2)
        {
            return;
        }

        HeroIndex = (HeroIndex + 1) % HeroItems.Count;
    }

    [RelayCommand]
    private void SelectHero(HeroSlide? slide)
    {
        if (slide is null)
        {
            return;
        }

        var index = HeroItems.IndexOf(slide);
        if (index < 0)
        {
            return;
        }

        HeroIndex = index;
        ApplyHeroSelection(index);

        // 手动点过之后重新计满 6 秒，别让刚点中的那本马上被换走；
        // 但鼠标还停在封面上时不重启——否则会一边悬停一边又被自动换走。
        if (!IsHeroHovered)
        {
            ResumeHeroRotation();
        }
    }

    /// <summary>指针是否停在封面扇形上（由视图层写入，用来决定点选后要不要重启计时）。</summary>
    public bool IsHeroHovered { get; set; }

    /// <summary>重算横幅候选并点亮第一本。</summary>
    private void RefreshHero()
    {
        var picks = _all
            .OrderByDescending(m => m.UnreadCount)
            .ThenByDescending(m => m.InLibraryAt)
            .Take(3)
            .ToList();

        HeroItems.Clear();
        foreach (var manga in picks)
        {
            HeroItems.Add(new HeroSlide(manga));
        }

        if (HeroItems.Count == 0)
        {
            Featured = null;
            HeroCenter = null;
            HeroRight = null;
            HeroLeft = null;
            _heroTimer.Stop();
            return;
        }

        var index = Math.Clamp(HeroIndex, 0, HeroItems.Count - 1);
        HeroIndex = index;
        ApplyHeroSelection(index);

        if (HeroItems.Count > 1)
        {
            _heroTimer.Start();
        }
        else
        {
            _heroTimer.Stop();
        }
    }

    private void ApplyHeroSelection(int index)
    {
        var count = HeroItems.Count;
        var center = HeroItems[index];

        // 三个位置各自独立绑定；XAML 里「中间」那个按钮排在最后，所以当前这本一定在最上层。
        HeroCenter = center;
        HeroRight = count > 1 ? HeroItems[(index + 1) % count] : null;
        HeroLeft = count > 2 ? HeroItems[(index + count - 1) % count] : null;

        Featured = center.Manga;

        // 书架网格的封面改成懒加载后不再有整表预取，但横幅这三张一进页面就该有图，
        // 所以在这里显式取一次（EnsureCoverAsync 自带去重，轮换回来不会重复抓）。
        _ = center.Manga.EnsureCoverAsync();
        if (HeroRight is { } right)
        {
            _ = right.Manga.EnsureCoverAsync();
        }

        if (HeroLeft is { } left)
        {
            _ = left.Manga.EnsureCoverAsync();
        }
    }

    /// <summary>鼠标停在封面上时暂停自动轮换。</summary>
    public void PauseHeroRotation() => _heroTimer.Stop();

    /// <summary>鼠标移开后再从头计时，避免刚移开就立刻跳走。</summary>
    public void ResumeHeroRotation()
    {
        if (HeroItems.Count < 2)
        {
            return;
        }

        _heroTimer.Stop();
        _heroTimer.Start();
    }

    public ObservableCollection<Manga> Items { get; } = [];

    /// <summary>卡片按行分组后的视图：外层列表只虚拟化行，行内是普通 StackPanel。</summary>
    public ObservableCollection<MangaRow> Rows { get; } = [];

    private int _columns = 6;

    /// <summary>每行几张卡片；视图量出可用宽度后推进来。</summary>
    public int Columns
    {
        get => _columns;
        set
        {
            if (value < 1 || value == _columns)
            {
                return;
            }

            _columns = value;
            RebuildRows();
        }
    }

    private void RebuildRows()
    {
        Rows.Clear();
        for (var i = 0; i < Items.Count; i += _columns)
        {
            var row = new List<Manga>(_columns);
            for (var j = i; j < Items.Count && row.Count < _columns; j++)
            {
                row.Add(Items[j]);
            }

            Rows.Add(new MangaRow(row));
        }
    }

    public ObservableCollection<string> Categories { get; } = ["全部"];

    public IReadOnlyList<string> SortOptions { get; }

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedSort = "最近更新";

    [ObservableProperty]
    private string _selectedCategory = "全部";

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _unreadTotal;

    [ObservableProperty]
    private Manga? _featured;

    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>书架首页加载期间显示的占位槽位。</summary>
    public IReadOnlyList<int> SkeletonSlots { get; } = Enumerable.Range(0, 6).ToArray();

    private readonly Avalonia.Threading.DispatcherTimer _noticeTimer;

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private string _clipboardNotice = string.Empty;

    public bool HasClipboardNotice => !string.IsNullOrEmpty(ClipboardNotice);

    private bool _hasLoaded;

    public override bool ShowSkeleton => !_hasLoaded || (IsBusy && Items.Count == 0);

    public bool ShowEmpty => _hasLoaded && IsEmpty && !IsBusy;

    protected override void OnBusyChanged() => OnPropertyChanged(nameof(ShowEmpty));

    partial void OnIsEmptyChanged(bool value) => OnPropertyChanged(nameof(ShowEmpty));

    public string CountLabel => _hasLoaded ? $"{TotalCount} 部作品" : "正在载入…";

    public string UnreadLabel => !_hasLoaded ? "书架同步中" : UnreadTotal == 0 ? "全部读完" : $"{UnreadTotal} 章待读";

    public string Greeting => DateTime.Now.Hour switch
    {
        < 5 => "夜深了，来点安静的漫画",
        < 11 => "早上好，继续昨天的故事",
        < 14 => "午间小憩，翻几页吧",
        < 19 => "下午好，书架更新了",
        _ => "晚上好，沉浸一会儿"
    };

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(HasSearch));
    }

    public bool HasSearch => !string.IsNullOrWhiteSpace(SearchText);

    public bool IsDemo => _shell.Settings.UseDemoLibrary;

    public string SourceBadge => IsDemo ? "离线演示" : "已连接服务端";

    public string ShelfBadge => IsDemo ? "示例数据" : "服务端书架";

    partial void OnSelectedSortChanged(string value) => ApplyFilter();

    partial void OnSelectedCategoryChanged(string value) => ApplyFilter();

    partial void OnTotalCountChanged(int value) => OnPropertyChanged(nameof(CountLabel));

    partial void OnUnreadTotalChanged(int value) => OnPropertyChanged(nameof(UnreadLabel));

    private void RaiseDataSourceBadges()
    {
        OnPropertyChanged(nameof(IsDemo));
        OnPropertyChanged(nameof(SourceBadge));
        OnPropertyChanged(nameof(ShelfBadge));
    }

    public async Task LoadAsync(bool force = false)
    {
        if (_loaded && !force)
        {
            return;
        }

        _loaded = true;
        IsBusy = true;
        ClearError();

        try
        {
            _all.Clear();

            if (_shell.Settings.UseDemoLibrary)
            {
                _all.AddRange(DemoLibrary.Mangas);
            }
            else
            {
                _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
                var library = await _shell.Api.GetLibraryAsync().ConfigureAwait(true);
                _all.AddRange(library);

                if (_all.Count == 0)
                {
                    _all.AddRange(DemoLibrary.Mangas);
                    Error = "服务器书架为空，已回退到示例书库。";
                }
            }

            TotalCount = _all.Count;
            UnreadTotal = _all.Sum(m => m.UnreadCount);
            Categories.Clear();
            Categories.Add("全部");
            foreach (var genre in _all.SelectMany(m => m.Genre).Distinct().Take(8))
            {
                Categories.Add(genre);
            }

            HeroIndex = 0;
            RefreshHero();

            ApplyFilter();
            RaiseDataSourceBadges();

            // 书架出来就去预热「继续阅读」要用的那条历史（用户点击时通常已经回来了）。
            WarmHistory();

            // 封面不再在这里整表预取：卡片被虚拟化面板实例化到屏幕上时才去加载
            // （见 LibraryView.axaml 卡片上的 AttachedToVisualTree 与
            //  LibraryView.axaml.cs 的 OnCardAttached）。139 本一次性抓图会在启动时
            // 同时打出上百个请求，并把封面位图全解出来常驻。
        }
        catch (Exception ex)
        {
            // 绝不让书架空着：回退到内置演示书库，
            // 这样即使服务器挂了界面依然可以浏览。
            _all.Clear();
            _all.AddRange(DemoLibrary.Mangas);
            TotalCount = _all.Count;
            UnreadTotal = _all.Sum(m => m.UnreadCount);
            Categories.Clear();
            Categories.Add("全部");
            foreach (var genre in _all.SelectMany(m => m.Genre).Distinct().Take(8))
            {
                Categories.Add(genre);
            }

            HeroIndex = 0;
            RefreshHero();
            ApplyFilter();
            Error = $"无法连接 Suwayomi 服务：{ex.Message} — 已临时显示示例书库。";
        }
        finally
        {
            IsBusy = false;
            IsEmpty = Items.Count == 0;
            _hasLoaded = true;
            OnPropertyChanged(nameof(ShowSkeleton));
            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(CountLabel));
            OnPropertyChanged(nameof(UnreadLabel));
        }
    }

    /// <summary>标题复制到剪贴板后显示一条简短确认。</summary>
    public void ShowCopied(string title) => ShowNotice($"已复制「{title}」");

    /// <summary>在底部提示条上显示一条简短消息，2 秒后自动消失。</summary>
    public void ShowNotice(string message)
    {
        ClipboardNotice = message;
        OnPropertyChanged(nameof(HasClipboardNotice));
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    partial void OnClipboardNoticeChanged(string value) => OnPropertyChanged(nameof(HasClipboardNotice));

    private void OnNoticeTimeout(object? sender, System.EventArgs e)
    {
        _noticeTimer.Stop();
        ClipboardNotice = string.Empty;
    }

    private void ApplyFilter()
    {
        if (_all.Count == 0)
        {
            Items.Clear();
            IsEmpty = true;
            return;
        }

        IEnumerable<Manga> query = _all;

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var text = SearchText.Trim();
            query = query.Where(m =>
                m.Title.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                m.AuthorLine.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                m.Genre.Any(g => g.Contains(text, StringComparison.OrdinalIgnoreCase)));
        }

        if (SelectedCategory is { Length: > 0 } category && category != "全部")
        {
            query = query.Where(m => m.Genre.Contains(category));
        }

        query = SelectedSort switch
        {
            "标题 A→Z" => query.OrderBy(m => m.Title, StringComparer.CurrentCulture),
            "未读优先" => query.OrderByDescending(m => m.UnreadCount).ThenBy(m => m.Title),
            "收藏时间" => query.OrderByDescending(m => m.InLibraryAt),
            _ => query.OrderByDescending(m => m.InLibraryAt).ThenByDescending(m => m.UnreadCount)
        };

        Items.Clear();
        foreach (var manga in query)
        {
            Items.Add(manga);
        }

        RebuildRows();

        IsEmpty = Items.Count == 0;
        OnPropertyChanged(nameof(Items));
    }

    /// <summary>供历史记录页使用的查找（在完整书架中查找，而非过滤后的视图）。</summary>
    public Manga? Find(int mangaid) => _all.FirstOrDefault(m => m.Id == mangaid);

    [RelayCommand]
    private void Open(Manga? manga)
    {
        if (manga is not null)
        {
            _shell.OpenManga(manga);
        }
    }

    /// <summary>
    /// 「继续阅读」：取服务端历史里最新的一条，直接接着读那一话；没有历史（演示源、
    /// 服务端没数据或连不上）时退回当前推荐那本的详情页，点了不会没反应。
    /// </summary>
    /// <summary>在后台把「继续阅读」要用的历史查好；失败就安静地等用户点击时再试。</summary>
    private void WarmHistory()
    {
        try
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    await EnsureHistoryAsync(force: false).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // 服务端不可用：留给点击时再失败一次，界面会退化到推荐书目。
                }
            });
        }
        catch (Exception)
        {
            // 启动阶段线程池不给排程也不影响主流程。
        }
    }

    /// <summary>
    /// 有缓存就立刻返回，绝不为了「新鲜」再等一次网络；只有完全没有缓存（或调用方
    /// 明确要求强制刷新）时才去服务端要，并发调用合并到同一个请求上。
    /// </summary>
    private async Task<IReadOnlyList<Services.SuwayomiApi.ChapterHistoryItem>> EnsureHistoryAsync(bool force)
    {
        if (!force && _historyCache is { } cached)
        {
            return cached;
        }

        if (_historyFetchTask is { } inFlight)
        {
            return await inFlight.ConfigureAwait(true);
        }

        _historyFetchTask = FetchHistoryAsync();
        try
        {
            return await _historyFetchTask.ConfigureAwait(true);
        }
        finally
        {
            _historyFetchTask = null;
        }
    }

    /// <summary>
    /// 后台补一份历史（用来把启动时那次失败/太慢的预热补上）。同一时间只跑一个，
    /// 成功就写进缓存，失败就隔一会儿再来，绝不让界面等它。
    /// </summary>
    private void ScheduleHistoryRefresh()
    {
        if (_historyRefreshTask is { IsCompleted: false })
        {
            return;
        }

        _historyRefreshTask = System.Threading.Tasks.Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(HistoryRetryInterval).ConfigureAwait(false);
                    await EnsureHistoryAsync(force: true).ConfigureAwait(false);
                    return;
                }
                catch (Exception)
                {
                    // 服务端还是不行：过一会儿再试，界面照常用旧缓存。
                }
            }
        });
    }

    private async Task<IReadOnlyList<Services.SuwayomiApi.ChapterHistoryItem>> FetchHistoryAsync()
    {
        _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
        var rows = await _shell.Api.GetHistoryAsync(1).ConfigureAwait(true);
        _historyCache = rows;
        _historyCacheAt = System.DateTime.UtcNow;
        return rows;
    }

    /// <summary>
    /// 阅读器退出时把「刚刚读到哪」写回缓存：用户最常见的操作就是读完一话回到书架再点
    /// 「继续阅读」，这一步不该再去等服务端那 1～2 秒，也不能指回上一次的位置。
    /// </summary>
    public void RecordContinue(Manga manga, Chapter chapter, int page)
    {
        _historyCache =
        [
            new Services.SuwayomiApi.ChapterHistoryItem(
                chapter.Id,
                chapter.Name,
                chapter.ChapterNumber,
                chapter.PageCount,
                manga.Id,
                manga.Title,
                manga.CoverSource,
                null,
                page,
                System.DateTimeOffset.UtcNow)
        ];
        _historyCacheAt = System.DateTime.UtcNow;
    }

    [RelayCommand]
    private async Task ContinueLatestAsync()
    {
        try
        {
            var rows = await EnsureHistoryAsync(force: false).ConfigureAwait(true);
            var row = rows.Count > 0 ? rows[0] : null;
            if (row is not null)
            {
                await _shell.OpenHistoryAsync(new HistoryEntry
                {
                    MangaId = row.MangaId,
                    ChapterId = row.ChapterId,
                    Title = row.MangaTitle,
                    Cover = row.ThumbnailUrl,
                    ChapterNumber = row.ChapterNumber,
                    ChapterName = row.ChapterName,
                    Page = row.LastPageRead,
                    PageCount = row.PageCount,
                    Source = row.SourceName,
                    ReadAt = row.ReadAt
                }).ConfigureAwait(true);
                return;
            }
        }
        catch (Exception)
        {
            // 服务端不可用时安静退化到下面那个分支。
            ScheduleHistoryRefresh();
        }

        if (Featured is not null)
        {
            _shell.OpenManga(Featured);
        }
    }

    /// <summary>撤回窗口：长按确认后卡片先变灰禁用，这段时间内点「撤回」即可撤销。</summary>
    private static readonly TimeSpan RemovalUndoWindow = TimeSpan.FromSeconds(6);

    private readonly System.Collections.Generic.Dictionary<Manga, CancellationTokenSource> _pendingRemovals = [];

    /// <summary>长按确认移出书架：只把卡片标成待移除（禁用 + 显示撤回），窗口结束才真正提交。</summary>
    [RelayCommand]
    private void BeginRemove(Manga? manga)
    {
        if (manga is null || manga.IsRemovalPending)
        {
            return;
        }

        // 同一部作品重复长按时，旧的计时器作废，重新开始计时。
        if (_pendingRemovals.Remove(manga, out var previous))
        {
            previous.Cancel();
            previous.Dispose();
        }

        var pending = new CancellationTokenSource();
        _pendingRemovals[manga] = pending;
        manga.IsRemovalPending = true;

        ShowNotice($"已移出「{manga.Title}」，{RemovalUndoWindow.TotalSeconds:0} 秒内可撤回");
        _ = CommitRemoveAfterWindowAsync(manga, pending.Token);
    }

    /// <summary>撤回：取消计时器并把卡片恢复成可点击状态。</summary>
    [RelayCommand]
    private void UndoRemove(Manga? manga)
    {
        if (manga is null || !manga.IsRemovalPending)
        {
            return;
        }

        if (_pendingRemovals.Remove(manga, out var pending))
        {
            pending.Cancel();
            pending.Dispose();
        }

        manga.IsRemovalPending = false;
        ShowNotice($"已撤回「{manga.Title}」");
    }

    private async Task CommitRemoveAfterWindowAsync(Manga manga, CancellationToken token)
    {
        try
        {
            await Task.Delay(RemovalUndoWindow, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        _pendingRemovals.Remove(manga);
        await CommitRemoveAsync(manga).ConfigureAwait(true);
    }

    /// <summary>真正移出：先通知服务端，再更新本地列表与顶部统计。</summary>
    private async Task CommitRemoveAsync(Manga manga)
    {
        // 演示书库是本地数据，没有服务端可通知，直接从列表里移除。
        if (!_shell.Settings.UseDemoLibrary)
        {
            try
            {
                _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
                await _shell.Api.SetMangaInLibraryAsync(manga.Id, false).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                // 提交失败就把卡片恢复原状，别让它一直停在禁用态。
                manga.IsRemovalPending = false;
                Error = $"移出书架失败：{ex.Message}";
                ShowNotice($"「{manga.Title}」没能移出，已恢复");
                return;
            }
        }

        manga.IsRemovalPending = false;
        _all.Remove(manga);
        Items.Remove(manga);

        TotalCount = _all.Count;
        UnreadTotal = _all.Sum(m => m.UnreadCount);

        RefreshHero();

        IsEmpty = Items.Count == 0;
        ShowNotice($"已移出书架「{manga.Title}」");
    }

    [RelayCommand]
    private void Search()
    {
        ApplyFilter();
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchText = string.Empty;
        SelectedCategory = "全部";
    }

    [RelayCommand]
    private async Task RefreshAsync() => await LoadAsync(true).ConfigureAwait(true);
}

/// <summary>横幅里的一本书。位置由 <c>HeroLeft</c> / <c>HeroCenter</c> / <c>HeroRight</c> 三个属性决定。</summary>
public class HeroSlide
{
    public HeroSlide(Manga manga) => Manga = manga;

    public Manga Manga { get; }
}

/// <summary>书架网格的一行。只为虚拟化服务，卡片本身仍是 <see cref="Manga"/>。</summary>
public sealed class MangaRow
{
    public MangaRow(IReadOnlyList<Manga> cards) => Cards = cards;

    public IReadOnlyList<Manga> Cards { get; }
}
