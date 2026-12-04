using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;

namespace Suwayomi.Client.ViewModels;

/// <summary>
/// 发现页的一个图源结果分组：搜索全部图源时，哪个图源先返回就先把它的
/// 一组结果挂到界面上，用户不必等所有图源都跑完才看到内容。
/// </summary>
public partial class BrowseSourceGroup : ObservableObject
{
    public BrowseSourceGroup(SourceInfo source)
    {
        SourceId = source.Id;
        DisplayName = source.DisplayName;
        Lang = source.Lang;

        Items.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CountLabel));
            OnPropertyChanged(nameof(HasItems));
        };
    }

    public long SourceId { get; }

    public string DisplayName { get; }

    public string Lang { get; }

    public ObservableCollection<Manga> Items { get; } = [];

    public string CountLabel => $"{Items.Count} 个";

    public bool HasItems => Items.Count > 0;

    /// <summary>「全部图源」这种占位图源没有语言，不要显示语言胶囊。</summary>
    public bool ShowLang =>
        !string.IsNullOrWhiteSpace(Lang) && !string.Equals(Lang, "all", StringComparison.OrdinalIgnoreCase);

    /// <summary>分组默认展开；点分组标题可以折叠，方便一眼扫过所有图源。</summary>
    [ObservableProperty]
    private bool _isExpanded = true;

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;
}

public partial class BrowseViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;

    private CancellationTokenSource? _sourceCts;

    public BrowseViewModel(MainWindowViewModel shell)
    {
        _shell = shell;

        // 搜索结果是在请求返回之后才填充的，所以可见性标志
        // （HasResults / ShowEmpty）必须跟随集合变化，而不是跟随调用点。
        Groups.CollectionChanged += (_, _) => RaiseResultFlags();
        LoadRecentSearches();
    }

    private void RaiseResultFlags()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(IsSearching));
    }

    /// <summary>
    /// 加载完成后整体替换：逐个添加 1600 个图源会让下拉框在 UI 线程上
    /// 重新测量 1600 次，正是首次进入该页面时转场卡顿的原因。
    /// </summary>
    [ObservableProperty]
    private ObservableCollection<SourceInfo> _sources = [];

    /// <summary>图源选择器（Combobox）的下拉是否展开，双向绑定到 IsOpen。</summary>
    [ObservableProperty]
    private bool _isSourceOpen;

    /// <summary>
    /// 按图源分组的结果。搜索全部图源时哪个图源先返回就先挂上这一组，
    /// 后面返回的图源继续往下追加。
    /// </summary>
    public ObservableCollection<BrowseSourceGroup> Groups { get; } = [];

    /// <summary>已收进界面的结果总数（各分组之和），Hint 里的进度文案用它。</summary>
    public int ResultCount => Groups.Sum(g => g.Items.Count);

    private BrowseSourceGroup AddGroup(SourceInfo source)
    {
        var group = new BrowseSourceGroup(source);
        Groups.Add(group);
        return group;
    }

    private void ClearGroups()
    {
        if (Groups.Count == 0)
        {
            return;
        }

        Groups.Clear();
        RaiseResultFlags();
    }

    /// <summary>同一图源内按标题去重，避免重复条目占掉卡片位置。</summary>
    private static List<Manga> DistinctByTitle(IEnumerable<Manga> source)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<Manga>();
        foreach (var manga in source)
        {
            if (seen.Add(manga.Title.Trim()))
            {
                kept.Add(manga);
            }
        }

        return kept;
    }

    [ObservableProperty]
    private SourceInfo? _selectedSource;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private bool _isShowingResults;

    [ObservableProperty]
    private string _hint = "不选图源也可以直接搜索，会在所有图源中并发查找";

    /// <summary>最近使用的关键字，最新在前（同步写入 settings.json）。</summary>
    public ObservableCollection<string> RecentSearches { get; } = [];

    [ObservableProperty]
    private bool _isRecentOpen;

    public bool HasRecentSearches => RecentSearches.Count > 0;

    private const int MaxRecentSearches = 12;

    private void LoadRecentSearches()
    {
        RecentSearches.Clear();
        foreach (var item in _shell.Settings.RecentSearches.Take(MaxRecentSearches))
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                RecentSearches.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasRecentSearches));
    }

    /// <summary>记录一个关键字（去重、最新在前）并持久化。</summary>
    private void RememberSearch(string? keyword)
    {
        var text = keyword?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 60)
        {
            return;
        }

        var existing = RecentSearches.FirstOrDefault(x => string.Equals(x, text, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            RecentSearches.Remove(existing);
        }

        RecentSearches.Insert(0, text);
        while (RecentSearches.Count > MaxRecentSearches)
        {
            RecentSearches.RemoveAt(RecentSearches.Count - 1);
        }

        _shell.Settings.RecentSearches = [.. RecentSearches];
        SettingsStore.Save(_shell.Settings);
        OnPropertyChanged(nameof(HasRecentSearches));
    }

    [RelayCommand]
    private void ToggleRecent() => IsRecentOpen = HasRecentSearches && !IsRecentOpen;

    private Avalonia.Threading.DispatcherTimer? _reopenTimer;

    /// <summary>
    /// 在点击输入框之后稍等一拍再重新弹出下拉框。Popup 自身的光源关闭逻辑
    /// 会在同一次输入流程的更晚阶段执行，同步打开会被它撤销；
    /// 等这一流程结束后再显示则总能胜出。
    /// </summary>
    public void OpenRecentDelayed()
    {
        if (!HasRecentSearches)
        {
            return;
        }

        _reopenTimer?.Stop();
        _reopenTimer = new Avalonia.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(80),
            Avalonia.Threading.DispatcherPriority.Background,
            (_, _) =>
            {
                _reopenTimer?.Stop();
                if (HasRecentSearches)
                {
                    IsRecentOpen = true;
                }
            });
        _reopenTimer.Start();
    }

    /// <summary>点击时钟按钮时由视图调用。</summary>
    public void ToggleRecentPanel() => ToggleRecent();

    /// <summary>
    /// 延后一个调度器回合：若在 GotFocus 里同步打开，Popup 自身的光源关闭处理
    /// 会看到正是这次点击让输入框获得焦点的，于是立刻又把它关掉。
    /// </summary>
    public void OpenRecent()
    {
        // 应用关键字之后重新取回焦点时，不能把列表又弹出来。
        if (!string.IsNullOrWhiteSpace(Query))
        {
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(
            () =>
            {
                if (HasRecentSearches)
                {
                    IsRecentOpen = true;
                }
            },
            Avalonia.Threading.DispatcherPriority.Background);
    }

    public void CloseRecent() => IsRecentOpen = false;

    /// <summary>显示下拉框，而不是切换它的开关状态。</summary>
    public void OpenRecentPanel()
    {
        if (HasRecentSearches)
        {
            IsRecentOpen = true;
        }
    }

    [RelayCommand]
    private void HideRecent() => IsRecentOpen = false;

    [RelayCommand]
    private async Task UseRecent(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return;
        }

        Query = keyword;
        IsRecentOpen = false;
        await SearchAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void ClearRecent()
    {
        RecentSearches.Clear();
        _shell.Settings.RecentSearches = [];
        SettingsStore.Save(_shell.Settings);
        IsRecentOpen = false;
        OnPropertyChanged(nameof(HasRecentSearches));
    }

    public bool HasResults => Groups.Count > 0;

    public bool ShowEmpty => !HasResults && !IsBusy;

    public bool IsSearching => IsBusy && IsShowingResults;

    partial void OnSelectedSourceChanged(SourceInfo? value)
    {
        Hint = value is null || value.IsAllSources
            ? "搜索全部图源 · 关键词留空则返回各图源的热门作品"
            : $"已选择 {value.DisplayName} · {value.Lang}";

        // 选中图源后立即展示该图源的默认（热门）列表。
        if (value is not null && !value.IsAllSources)
        {
            _ = LoadSourceDefaultAsync(value);
        }
    }

    /// <summary>
    /// 图源匹配：显示名、内部名、语言码，以及中文名的拼音首字母——“中文”“ZH”“mhg”（漫画柜）
    /// 都会命中同一个图源。Combobox 每次按键对每个图源各调一次，必须保持廉价。
    /// </summary>
    public static bool MatchesSource(SourceInfo source, string needle) =>
        source.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || source.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
        || source.Lang.Contains(needle, StringComparison.OrdinalIgnoreCase)
        // "mhg" or "manhua" for 漫画柜 — typing latin letters must find a Chinese-named source.
        || Pinyin.Matches(source.DisplayName, needle)
        || Pinyin.Matches(source.Name, needle);

    /// <summary>加载某图源默认（热门）列表的第一页。</summary>
    private async Task LoadSourceDefaultAsync(SourceInfo source)
    {
        _sourceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _sourceCts = cts;

        try
        {
            // 让快速的图源切换先稳定下来，再去请求服务器。
            await Task.Delay(220, cts.Token).ConfigureAwait(true);

            IsBusy = true;
            ClearError();
            IsShowingResults = true;
            RaiseResultFlags();

            var list = new List<Manga>();

            if (!_shell.Settings.UseDemoLibrary)
            {
                _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
                list.AddRange(await _shell.Api.SearchSourceAsync(source.Id, string.Empty, 1).ConfigureAwait(true));
            }

            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (list.Count == 0 && _shell.Settings.UseDemoLibrary)
            {
                list.AddRange(DemoLibrary.Mangas.Take(8));
            }

            ClearGroups();

            var kept = DistinctByTitle(list);
            if (kept.Count > 0)
            {
                var group = AddGroup(source);
                foreach (var manga in kept)
                {
                    group.Items.Add(manga);
                    _ = manga.EnsureCoverAsync();
                }
            }

            Hint = kept.Count == 0
                ? $"{source.DisplayName} 暂无内容，换个关键词试试"
                : $"{source.DisplayName} · 热门 {kept.Count} 个";
        }
        catch (OperationCanceledException)
        {
            // 用户已选中了更新的图源，丢弃这批结果。
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
            {
                Error = ex.Message;
            }
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                IsBusy = false;
                RaiseResultFlags();
            }
        }
    }

    public async Task LoadAsync()
    {
        if (Sources.Count > 0)
        {
            return;
        }

        IsBusy = true;
        ClearError();

        try
        {
            var loaded = new List<SourceInfo>();

            if (!_shell.Settings.UseDemoLibrary)
            {
                _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
                loaded.AddRange(await _shell.Api.GetSourcesAsync().ConfigureAwait(true));
            }

            if (loaded.Count == 0)
            {
                loaded.AddRange(DemoLibrary.DemoSources);
                Hint = "演示模式 · 内置图源（连接 Suwayomi 后可载入真实图源）";
            }

            // “全部图源”是默认值，因此页面打开时不预选任何图源。
            loaded.Insert(0, SourceInfo.AllSources);

            Sources = new ObservableCollection<SourceInfo>(loaded);
            SelectedSource = Sources[0];
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        var source = SelectedSource;
        if (source is null)
        {
            return;
        }

        // 搜索一开始就把最近搜索下拉框收起来：结果区要立刻接管视线，
        // 下拉框若还挂在查询框下面，会挡住刚出现的分组卡片。
        IsRecentOpen = false;
        RememberSearch(Query);

        if (!_shell.Settings.UseDemoLibrary && source.IsAllSources)
        {
            await SearchEverySourceAsync().ConfigureAwait(true);
            return;
        }

        IsBusy = true;
        IsShowingResults = true;
        ClearError();
        ClearGroups();
        RaiseResultFlags();

        try
        {
            var collected = new List<Manga>();

            if (!_shell.Settings.UseDemoLibrary)
            {
                _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
                collected.AddRange(await _shell.Api
                    .SearchSourceAsync(source.Id, Query, 1)
                    .ConfigureAwait(true));
            }

            if (collected.Count == 0 && _shell.Settings.UseDemoLibrary)
            {
                var words = string.IsNullOrWhiteSpace(Query) ? "推荐" : Query.Trim();
                collected.AddRange(DemoLibrary.Mangas
                    .Where(m => words == "推荐" ||
                                m.Title.Contains(words, StringComparison.OrdinalIgnoreCase) ||
                                m.Genre.Any(g => g.Contains(words, StringComparison.OrdinalIgnoreCase)))
                    .Take(8));
            }

            var kept = DistinctByTitle(collected);
            if (kept.Count > 0)
            {
                var group = AddGroup(source);
                foreach (var manga in kept)
                {
                    group.Items.Add(manga);
                    _ = manga.EnsureCoverAsync();
                }
            }

            Hint = kept.Count == 0 ? "没有找到匹配的作品" : $"找到 {kept.Count} 个结果";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
            RaiseResultFlags();
        }
    }

    /// <summary>
    /// 用较小的并发窗口把查询发到所有已安装图源。哪个图源先返回，就先把它的
    /// 一组结果挂到界面上：边搜边显示，并按图源分组。
    /// </summary>
    private async Task SearchEverySourceAsync()
    {
        // 一个 Suwayomi 实例可能暴露 1500+ 个图源；扫一个受限的、按语言排序过的
        // 窗口，让“搜索全部”既保持响应，又不会把服务器打满。
        const int MaxSources = 36;
        const int MaxResults = 120;
        const int PerSource = 10;

        var targets = Sources
            .Where(s => !s.IsAllSources)
            .Take(MaxSources)
            .ToList();

        if (targets.Count == 0)
        {
            return;
        }

        IsBusy = true;
        IsShowingResults = true;
        ClearError();
        ClearGroups();
        RaiseResultFlags();

        _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);

        var gate = new SemaphoreSlim(6);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var searched = 0;
        var stop = false;

        try
        {
            var tasks = targets.Select(async src =>
            {
                if (Volatile.Read(ref stop))
                {
                    return;
                }

                IReadOnlyList<Manga> hits = [];
                await gate.WaitAsync().ConfigureAwait(true);
                try
                {
                    if (Volatile.Read(ref stop))
                    {
                        return;
                    }
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                    hits = await _shell.Api.SearchSourceAsync(src.Id, Query, 1, cts.Token).ConfigureAwait(true);
                }
                catch
                {
                    // 单个图源失效不能中断整个搜索。
                    hits = [];
                }
                finally
                {
                    gate.Release();
                }

                var finished = System.Threading.Interlocked.Increment(ref searched);

                // 去重和限量都在 UI 线程上完成：各图源的续体都回到这里，
                // 所以不需要锁，界面也不会看到半截分组。
                var kept = new List<Manga>();
                foreach (var manga in hits)
                {
                    if (kept.Count >= PerSource || ResultCount + kept.Count >= MaxResults)
                    {
                        break;
                    }

                    if (seen.Add($"{manga.SourceName}|{manga.Title}"))
                    {
                        kept.Add(manga);
                    }
                }

                if (kept.Count > 0)
                {
                    var group = AddGroup(src);
                    foreach (var manga in kept)
                    {
                        group.Items.Add(manga);
                        _ = manga.EnsureCoverAsync();
                    }

                    if (ResultCount >= MaxResults)
                    {
                        Volatile.Write(ref stop, true);
                    }
                }

                Hint = $"已搜索 {finished}/{targets.Count} 个图源 · 已找到 {ResultCount} 个结果";
            });

            await Task.WhenAll(tasks).ConfigureAwait(true);

            Hint = ResultCount == 0
                ? $"已在 {searched} 个图源中搜索，没有找到匹配的作品"
                : $"已在 {searched} 个图源中搜索 · {ResultCount} 个结果 · 按图源分组";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            gate.Dispose();
            IsBusy = false;
            RaiseResultFlags();
        }
    }

    [RelayCommand]
    private void Open(Manga? manga)
    {
        if (manga is not null)
        {
            _shell.OpenManga(manga);
        }
    }
}

public partial class ExtensionsViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;

    public ExtensionsViewModel(MainWindowViewModel shell)
    {
        _shell = shell;
    }

    [ObservableProperty]
    private ObservableCollection<ExtensionInfo> _items = [];

    [ObservableProperty]
    private string _summary = "0 个扩展";

    [ObservableProperty]
    private bool _isLoaded;

    [ObservableProperty]
    private int _updateCount;

    [ObservableProperty]
    private string _actionStatus = string.Empty;

    [ObservableProperty]
    private bool _isActionRunning;

    /// <summary>手动刷新期间为 true，供刷新按钮的图标旋转动画使用（比一次网络往返更久）。</summary>
    [ObservableProperty]
    private bool _isRefreshing;

    public bool HasActionStatus => !string.IsNullOrWhiteSpace(ActionStatus);
    public bool HasUpdates => UpdateCount > 0;

    public string UpdateAllLabel => HasUpdates ? $"全部更新 · {UpdateCount}" : "全部更新";
    public bool IsEmpty => IsLoaded && Items.Count == 0 && !IsBusy;
    public bool IsNotActionRunning => !IsActionRunning;

    partial void OnActionStatusChanged(string value)
    {
        // 页面内的提示条已换成 Toast：进度消息原位驻留，结果消息替换同一条。
        Services.ToastNotifier.ShowStatus(value, "ext-status");
        OnPropertyChanged(nameof(HasActionStatus));
    }
    partial void OnUpdateCountChanged(int value) => OnPropertyChanged(nameof(HasUpdates));
    partial void OnIsActionRunningChanged(bool value) => OnPropertyChanged(nameof(IsNotActionRunning));

    protected override void OnBusyChanged() => OnPropertyChanged(nameof(IsEmpty));

    public async Task LoadAsync()
    {
        if (IsLoaded)
        {
            return;
        }

        IsBusy = true;
        ClearError();

        try
        {
            if (!_shell.Settings.UseDemoLibrary)
            {
                _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
                var list = await _shell.Api.GetExtensionsAsync().ConfigureAwait(true);

                // 换整个集合只触发一次重置；逐条添加 1600 行会让首次进入
                // 时在页面转场期间卡住。
                Items = new ObservableCollection<ExtensionInfo>(list);

                // 先把列表画出来，再让图标随后流入
                IsLoaded = true;
                OnPropertyChanged(nameof(IsEmpty));
                RecalculateSummary();
                IsBusy = false;
            }

            if (Items.Count == 0 && _shell.Settings.UseDemoLibrary)
            {
                foreach (var demo in DemoLibrary.DemoExtensions)
                {
                    Items.Add(demo);
                }
            }

            IsLoaded = true;
            OnPropertyChanged(nameof(IsEmpty));
            RecalculateSummary();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Services.ToastNotifier.Show($"扩展列表加载失败：{ex.Message}", TKCode.Arc.ToastKind.Error, "ext-status");
        }
        finally
        {
            IsBusy = false;
        }
    }


    private void RecalculateSummary()
    {
        var installed = Items.Count(e => e.IsInstalled);
        UpdateCount = Items.Count(e => e.HasUpdate);
        Summary = Items.Count == 0
            ? "服务端未返回扩展"
            : $"{installed} 个已安装 · {Items.Count} 个可用" + (UpdateCount > 0 ? $" · {UpdateCount} 个待更新" : string.Empty);

        OnPropertyChanged(nameof(HasUpdates));
        OnPropertyChanged(nameof(UpdateAllLabel));
    }

    private async Task RunExtensionActionAsync(
        ExtensionInfo ext,
        bool? install,
        bool? uninstall,
        bool? update)
    {
        ext.IsBusy = true;
        ext.Error = null;
        ActionStatus = uninstall == true
            ? $"正在卸载 {ext.Name}…"
            : install == true
                ? $"正在安装 {ext.Name}…"
                : $"正在更新 {ext.Name}…";

        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            var result = await _shell.Api
                .SetExtensionStateAsync(ext.PkgName, install: install, uninstall: uninstall, update: update)
                .ConfigureAwait(true);

            if (result is null)
            {
                ext.Error = "服务端未返回结果";
                ActionStatus = $"{ext.Name} 操作未生效";
            }
            else
            {
                ext.Installed = result.IsInstalled;
                ext.Updatable = result.HasUpdate;
                if (!string.IsNullOrWhiteSpace(result.VersionName))
                {
                    ext.Version = result.VersionName;
                }

                ActionStatus = uninstall == true
                    ? $"{ext.Name} 已卸载"
                    : install == true
                        ? $"{ext.Name} 已安装"
                        : $"{ext.Name} 已更新到 v{result.VersionName}";
            }
        }
        catch (Exception ex)
        {
            ext.Error = ex.Message;
            ActionStatus = $"{ext.Name} 操作失败：{ex.Message}";
        }
        finally
        {
            ext.IsBusy = false;
            RecalculateSummary();
        }
    }

    [RelayCommand]
    private Task InstallAsync(ExtensionInfo? ext) =>
        ext is null ? Task.CompletedTask : RunExtensionActionAsync(ext, install: true, uninstall: null, update: null);

    [RelayCommand]
    private Task UninstallAsync(ExtensionInfo? ext) =>
        ext is null ? Task.CompletedTask : RunExtensionActionAsync(ext, install: null, uninstall: true, update: null);

    [RelayCommand]
    private Task UpdateAsync(ExtensionInfo? ext) =>
        ext is null ? Task.CompletedTask : RunExtensionActionAsync(ext, install: null, uninstall: null, update: true);

    [RelayCommand]
    private async Task UpdateAllAsync()
    {
        var pending = Items.Where(e => e.HasUpdate).Select(e => e.PkgName).ToArray();
        if (pending.Length == 0)
        {
            ActionStatus = "所有扩展都已是新版本";
            return;
        }

        IsActionRunning = true;
        ActionStatus = $"正在更新 {pending.Length} 个扩展…";

        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            await _shell.Api.UpdateExtensionsAsync(pending).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
            ActionStatus = "全部更新完成";
        }
        catch (Exception ex)
        {
            ActionStatus = $"批量更新失败：{ex.Message}";
        }
        finally
        {
            IsActionRunning = false;
        }
    }

    [RelayCommand]
    private async Task RefreshRepoAsync()
    {
        IsActionRunning = true;

        // 刷新仓库只在结束时提示结果，中间不挂「正在请求」的常驻提示。
        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            await _shell.Api.FetchExtensionsAsync().ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
            ActionStatus = $"仓库已刷新 · {Items.Count} 个扩展";
        }
        catch (Exception ex)
        {
            ActionStatus = $"刷新仓库失败：{ex.Message}";
        }
        finally
        {
            IsActionRunning = false;
        }
    }

    private async Task ReloadAsync()
    {
        Items.Clear();
        IsLoaded = false;
        await LoadAsync().ConfigureAwait(true);
    }

    /// <summary>刷新按钮的旋转动画至少转这么久，否则本地命中缓存时一闪而过。</summary>
    private const int MinRefreshSpinMs = 700;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        IsRefreshing = true;
        var started = Environment.TickCount64;
        try
        {
            await ReloadAsync().ConfigureAwait(true);
        }
        finally
        {
            var left = MinRefreshSpinMs - (Environment.TickCount64 - started);
            if (left > 0)
            {
                await Task.Delay((int)left).ConfigureAwait(true);
            }

            IsRefreshing = false;
            IsBusy = false;
        }
    }
}

public partial class SettingsViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;

    public SettingsViewModel(MainWindowViewModel shell)
    {
        _shell = shell;
        Load();
    }

    [ObservableProperty]
    private string _serverUrl = "http://localhost:4567";

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _targetLanguage = "简体中文";

    [ObservableProperty]
    private string _sourceLanguage = "auto";

    [ObservableProperty]
    private bool _autoTranslateOnOpen;

    /// <summary>为空表示“预加载整话”（存为 0）。</summary>
    [ObservableProperty]
    private string _preloadCountText = "20";

    [ObservableProperty]
    private double _bubbleOpacity = 0.94;

    [ObservableProperty]
    private double _fontScale = 1.0;

    [ObservableProperty]
    private string _extraPrompt = string.Empty;

    /// <summary>翻译黑名单：每行一个词条，原文包含任意一条就跳过不翻。</summary>
    [ObservableProperty]
    private string _translationBlacklist = string.Empty;

    [ObservableProperty]
    private bool _useLocalOcr = true;

    /// <summary>阅读时是否对页面做 2x 超分（AnimeJaNaiSharp）。阅读器工具栏的挡位按钮只在它打开时出现。</summary>
    [ObservableProperty]
    private bool _superResolutionEnabled;

    /// <summary>
    /// 拨一下开关就此生效：不用再点「保存并应用」，阅读器里立刻出现/收起超分按钮。
    /// 设置页保存时本来也会写回，这里只是把「开关 = 立即生效」的直觉补齐。
    /// </summary>
    partial void OnSuperResolutionEnabledChanged(bool value)
    {
        var reader = _shell.Settings.Reader;
        reader.SuperResolution = value;
        if (value && string.IsNullOrWhiteSpace(reader.SuperResolutionTier))
        {
            reader.SuperResolutionTier = SuperResolution.TierAuto;
        }

        SettingsStore.Save(_shell.Settings);
        SuperResolution.Enabled = value;
        if (value)
        {
            SuperResolution.Tier = string.IsNullOrWhiteSpace(reader.SuperResolutionTier)
                ? SuperResolution.TierAuto
                : reader.SuperResolutionTier;
        }

        _shell.RefreshOpenReader();
    }

    /// <summary>默认图片宽度百分比（条漫列宽，100 = 920pt 基准）。阅读时 Ctrl+滚轮是临时值，不写回这里。</summary>
    [ObservableProperty]
    private double _imageWidthPercent = 100;

    partial void OnImageWidthPercentChanged(double value)
    {
        var clamped = Math.Clamp(value, 20, 150);
        if (Math.Abs(clamped - value) > 0.01)
        {
            ImageWidthPercent = clamped;
            return;
        }

        var reader = _shell.Settings.Reader;
        if (Math.Abs(reader.ImageWidthPercent - clamped) > 0.01)
        {
            reader.ImageWidthPercent = clamped;
            SettingsStore.Save(_shell.Settings);
        }
    }

    [ObservableProperty]
    private string _ocrLanguage = "auto";

    /// <summary>「auto 时先用」的中文标签：韩文 / 中英日。存盘时映射成模型代号 ko / zh。</summary>
    [ObservableProperty]
    private string _autoOcrFirst = "韩文";

    /// <summary>OCR 最大并发数（1 = 逐页串行）。用文本框而不是数字框，解析规则和预加载页数保持一致。</summary>
    [ObservableProperty]
    private string _ocrConcurrencyText = "1";

    [ObservableProperty]
    private bool _acrylicWindow = true;

    [ObservableProperty]
    private bool _animations = true;

    [ObservableProperty]
    private double _auroraIntensity = 1.0;

    /// <summary>
    /// 低内存渲染：改用软件渲染，省下约 120MB 的 GPU 合成离屏表面。平台选项在启动时定死，
    /// 所以保存后要重启应用才生效（界面上的说明文字也是这个意思）。
    /// </summary>
    [ObservableProperty]
    private bool _lowMemoryRendering;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isTesting;

    /// <summary>服务器账号（用户名 / 密码）默认收起，点标题行才展开。</summary>
    [ObservableProperty]
    private bool _isServerAuthExpanded;

    public string StoragePath => SettingsStore.FilePath;

    public string TranslateStoragePath => Services.Ai.TranslationStore.Directory;

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    /// <summary>「AI 漫画翻译」卡片里显示的当前模型摘要（模型本身在「模型」页管理）。</summary>
    public string CurrentModelSummary
    {
        get
        {
            var ai = _shell.Settings.Ai;
            if (!ai.IsConfigured)
            {
                return ai.IsBaidu
                    ? "尚未配置翻译模型：百度翻译需要 AppID 与密钥，请到「模型」页填写。"
                    : "尚未配置翻译模型：请在「模型」页填写地址、模型名称与 API Key。";
            }

            var name = ProviderPreset.For(ai.Provider).Name;
            return string.IsNullOrWhiteSpace(ai.Model)
                ? $"当前使用：{name} · 已配置"
                : $"当前使用：{name} · {ai.Model}";
        }
    }

    [RelayCommand]
    private void OpenModels() => _shell.OpenModels();

    /// <summary>模型配置在别处被改动后，刷新卡片上的当前模型摘要。</summary>
    public void RefreshModelSummary() => OnPropertyChanged(nameof(CurrentModelSummary));

    public bool IsNotTesting => !IsTesting;

    /// <summary>已经填过账号或密码时，收起状态下给个「已填写」提示。</summary>
    public bool HasServerAuth => !string.IsNullOrWhiteSpace(Username) || !string.IsNullOrWhiteSpace(Password);

    [RelayCommand]
    private void ToggleServerAuth() => IsServerAuthExpanded = !IsServerAuthExpanded;

    partial void OnUsernameChanged(string value) => OnPropertyChanged(nameof(HasServerAuth));

    partial void OnPasswordChanged(string value) => OnPropertyChanged(nameof(HasServerAuth));

    partial void OnStatusMessageChanged(string value)
    {
        // 头部提示条已换成 Toast：进度消息原位驻留，结果消息替换同一条。
        Services.ToastNotifier.ShowStatus(value, "settings-status");
        OnPropertyChanged(nameof(HasStatus));
    }

    partial void OnIsTestingChanged(bool value) => OnPropertyChanged(nameof(IsNotTesting));

    public IReadOnlyList<string> Languages { get; } = Models.AiSettings.TargetLanguages;

    public IReadOnlyList<string> SourceLanguages { get; } =
        ["auto", "日语", "英语", "韩语", "中文"];

    // 内置两套模型：PP-OCRv6（中英日，覆盖汉字、假名与拉丁字母）和 PP-OCRv5 韩文识别；
    // auto 时先用哪一套，由下面的「auto 时先用」决定，读不出它的招牌字符再换另一套兜底。
    public IReadOnlyList<string> OcrLanguages { get; } = ["auto", "zh", "ko"];

    /// <summary>OCR 语言与原文语言都选 auto 时，先用哪套本地模型猜。</summary>
    public IReadOnlyList<string> AutoOcrLanguages { get; } = ["韩文", "中英日"];

    public string OcrStatus => Services.Ocr.LocalOcr.IsAvailable
        ? $"可用 · {Services.Ocr.LocalOcr.AvailabilityLabel}"
        : "OCR 模型加载失败，将直接使用视觉模型";

    private void Load()
    {
        var s = _shell.Settings;

        ServerUrl = s.ServerUrl;
        Username = s.Username;
        Password = s.Password;

        // 模型配置（提供方 / 地址 / 密钥 / 模型名 / 温度 / 上限）已移到「翻译模型」页面单独管理。
        TargetLanguage = s.Ai.TargetLanguage;
        SourceLanguage = s.Ai.SourceLanguage;
        PreloadCountText = s.Reader.PreloadCount <= 0 ? string.Empty : s.Reader.PreloadCount.ToString(CultureInfo.InvariantCulture);
        SuperResolutionEnabled = s.Reader.SuperResolution;
        ImageWidthPercent = s.Reader.ImageWidthPercent;
        UseLocalOcr = s.Ai.UseLocalOcr;
        OcrLanguage = string.IsNullOrWhiteSpace(s.Ai.OcrLanguage) ? "auto" : s.Ai.OcrLanguage;
        AutoOcrFirst = string.Equals(s.Ai.AutoOcrLanguage, "zh", StringComparison.OrdinalIgnoreCase) ? "中英日" : "韩文";
        OcrConcurrencyText = Math.Clamp(s.Ai.OcrMaxConcurrency, 1, 4).ToString(CultureInfo.InvariantCulture);
        BubbleOpacity = s.Ai.BubbleOpacity;
        FontScale = s.Ai.FontScale;
        ExtraPrompt = s.Ai.ExtraPrompt;
        TranslationBlacklist = s.Ai.TranslationBlacklist;

        AcrylicWindow = s.Appearance.AcrylicWindow;
        Animations = s.Appearance.Animations;
        AuroraIntensity = s.Appearance.AuroraIntensity;
        LowMemoryRendering = s.Appearance.LowMemoryRendering;

        StatusMessage = string.Empty;
    }

    private int ParsePreloadCount()
    {
        var raw = PreloadCountText?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            // 留空 = 一开始就解码整话。
            return 0;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 20;
    }

    private int ParseOcrConcurrency()
    {
        var raw = OcrConcurrencyText?.Trim();
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 1, 4)
            : 1;
    }

    private AppSettings Build()
    {
        var s = _shell.Settings.Clone();

        s.ServerUrl = string.IsNullOrWhiteSpace(ServerUrl) ? "http://localhost:4567" : ServerUrl.Trim();
        s.Username = Username.Trim();
        s.Password = Password;
        // 设置页已移除演示模式开关，保存后一律按服务端配置运行。
        s.UseDemoLibrary = false;

        // 模型配置由「翻译模型」页面写回 s.Ai，这里不再覆盖。
        s.Ai.TargetLanguage = TargetLanguage;
        s.Ai.SourceLanguage = SourceLanguage;
        s.Reader.PreloadCount = ParsePreloadCount();
        s.Reader.SuperResolution = SuperResolutionEnabled;
        s.Reader.ImageWidthPercent = ImageWidthPercent;
        s.Ai.UseLocalOcr = UseLocalOcr;
        s.Ai.OcrLanguage = string.IsNullOrWhiteSpace(OcrLanguage) ? "auto" : OcrLanguage;
        s.Ai.AutoOcrLanguage = AutoOcrFirst == "中英日" ? "zh" : "ko";
        s.Ai.OcrMaxConcurrency = ParseOcrConcurrency();
        s.Ai.BubbleOpacity = Math.Round(BubbleOpacity, 2);
        s.Ai.FontScale = Math.Round(FontScale, 2);
        s.Ai.ExtraPrompt = ExtraPrompt;
        s.Ai.TranslationBlacklist = TranslationBlacklist;

        s.Appearance.AcrylicWindow = AcrylicWindow;
        s.Appearance.Animations = Animations;
        s.Appearance.AuroraIntensity = AuroraIntensity;
        s.Appearance.LowMemoryRendering = LowMemoryRendering;

        return s;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        // 渲染后端只在 Avalonia 初始化前能选，改了这一项必须重启，提示里要说清楚。
        var restartHint = LowMemoryRendering == Program.LowMemoryRenderingActive
            ? null
            : "低内存渲染需重启应用后生效";

        _shell.ApplySettings(Build());
        StatusMessage = restartHint ?? "设置已保存，正在按新配置重新加载…";

        try
        {
            await _shell.Library.LoadAsync(force: true).ConfigureAwait(true);
            await _shell.ProbeServerAsync().ConfigureAwait(true);
            StatusMessage = restartHint is null
                ? "设置已保存 · " + _shell.ServerStatus
                : "设置已保存 · " + restartHint;
        }
        catch (Exception ex)
        {
            StatusMessage = restartHint is null
                ? $"设置已保存，但重新加载失败：{ex.Message}"
                : $"设置已保存，但重新加载失败：{ex.Message}（{restartHint}）";
        }
    }

    [RelayCommand]
    private async Task TestServerAsync()
    {
        IsTesting = true;
        StatusMessage = "正在连接 Suwayomi 服务…";

        try
        {
            var api = new SuwayomiApi();
            api.Configure(ServerUrl, Username, Password);
            var info = await api.TestConnectionAsync().ConfigureAwait(true);
            StatusMessage = $"连接成功 · {info.Name} v{info.Version}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"连接失败：{ex.Message}";
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void ClearImageCache()
    {
        ImageCache.ClearMemory();
        ImageCache.ClearDiskCache();
        StatusMessage = "图片缓存已清空";
    }

    [RelayCommand]
    private void ClearTranslations()
    {
        Services.Ai.TranslationStore.ClearAll();
        Services.Ai.ShotOverlayStore.ClearAll();
        StatusMessage = "已清除全部翻译缓存";
    }

    [RelayCommand]
    private void Reload()
    {
        Load();
        StatusMessage = "已还原为当前设置";
    }
}