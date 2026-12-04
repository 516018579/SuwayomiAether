using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Services;

namespace Suwayomi.Client.ViewModels;

/// <summary>历史列表中的一行：存储的记录加上解码后的封面。</summary>
public partial class HistoryRow : ObservableObject
{
    public HistoryRow(HistoryEntry entry)
    {
        Entry = entry;
    }

    public HistoryEntry Entry { get; }

    public string Title => Entry.Title;

    public string ChapterLabel => Entry.ChapterLabel;

    public string ProgressLabel => Entry.ProgressLabel;

    public string TimeLabel => Entry.TimeLabel;

    public string Subtitle => Entry.Source is { Length: > 0 } source
        ? $"{ProgressLabel} · {TimeLabel} · {source}"
        : $"{ProgressLabel} · {TimeLabel}";

    [ObservableProperty]
    private Bitmap? _cover;

    public bool HasCover => Cover is not null;

    partial void OnCoverChanged(Bitmap? value) => OnPropertyChanged(nameof(HasCover));

    /// <summary>该行细进度条的 0..100 进度值（未知时为 0）。</summary>
    public double Percent => Entry.PageCount <= 0
        ? 0
        : Math.Clamp(Entry.Page + 1, 1, Entry.PageCount) * 100.0 / Entry.PageCount;
}

/// <summary>历史列表中的一部漫画：只保留最近读过的那一条记录。</summary>
public partial class HistoryMangaRow : ObservableObject
{
    public HistoryMangaRow(HistoryRow latest)
    {
        _latest = latest;
        Merge(latest);
    }

    private HistoryRow _latest;

    /// <summary>这部漫画最近的一话，也是它在列表里唯一显示的一条记录。</summary>
    public HistoryRow Latest => _latest;

    /// <summary>
    /// 刷新时如果这部作品还在，只更新记录内容、不换行对象——列表项因此不会被拆掉重装，
    /// 悬停状态与滚动位置都能保住。
    /// </summary>
    public void UpdateLatest(HistoryRow latest)
    {
        _latest = latest;
        Merge(latest);
        OnPropertyChanged(nameof(ChapterLabel));
        OnPropertyChanged(nameof(TimeLabel));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Percent));
    }

    /// <summary>这部作品在已加载记录里出现过的每一条（最新在前），展开弹窗里逐条列出。</summary>
    public ObservableCollection<HistoryRow> Records { get; } = [];

    private readonly HashSet<string> _recordKeys = new(StringComparer.Ordinal);

    /// <summary>把一条记录并进这部作品；重复记录（翻页时同一话又出现）返回 false。</summary>
    public bool Merge(HistoryRow row)
    {
        if (!_recordKeys.Add(row.Entry.RecordKey))
        {
            return false;
        }

        // 服务端按最新在前返回，这里也按时间倒序插，弹窗里就是「最近读的在上」。
        var index = 0;
        while (index < Records.Count && Records[index].Entry.ReadAt >= row.Entry.ReadAt)
        {
            index++;
        }

        Records.Insert(index, row);
        OnPropertyChanged(nameof(RecordCount));
        OnPropertyChanged(nameof(RecordCountLabel));
        return true;
    }

    public int RecordCount => Records.Count;

    public string RecordCountLabel => RecordCount <= 1 ? "1 条记录" : $"{RecordCount} 条记录";
    public string Title => Latest.Title;

    public string ChapterLabel => Latest.ChapterLabel;

    public string TimeLabel => Latest.TimeLabel;

    public string Subtitle => Latest.Subtitle;

    public double Percent => Latest.Percent;

    [ObservableProperty]
    private Bitmap? _cover;

    public bool HasCover => Cover is not null;

    partial void OnCoverChanged(Bitmap? value) => OnPropertyChanged(nameof(HasCover));

    private bool _coverRequested;

    /// <summary>
    /// 卡片被虚拟化面板实例化时调用，因此只会去抓取并解码屏幕上真正可见的封面。
    /// 因而只在屏幕上真正可见的封面才会被抓取并解码。
    /// </summary>
    public async Task EnsureCoverAsync()
    {
        if (_coverRequested)
        {
            return;
        }

        _coverRequested = true;

        var source = Latest.Entry.Cover;
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var bitmap = await ImageCache.LoadAsync(source, 180).ConfigureAwait(true);
        if (bitmap is not null)
        {
            Cover = bitmap;
        }
    }
}

/// <summary>阅读历史：数据只来自服务端 lastReadAt，本机不再保存任何记录。</summary>
public partial class HistoryViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;

    public HistoryViewModel(MainWindowViewModel shell)
    {
        _shell = shell;
    }

    /// <summary>目前加载到的全部内容；<see cref="Items"/> 是它的过滤视图。</summary>
    private readonly List<HistoryMangaRow> _allRows = [];

    public ObservableCollection<HistoryMangaRow> Items { get; } = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    private CancellationTokenSource? _searchDebounce;

    partial void OnSearchTextChanged(string value)
    {
        _searchDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _searchDebounce = cts;

        // 轻量的防抖，避免每敲一个键就重建整张列表。
        _ = DebouncedFilterAsync(cts);
    }

    private async Task DebouncedFilterAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(160, cts.Token).ConfigureAwait(true);
            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>关键字把已加载的所有行都藏起来时为 true。</summary>
    public bool HasNoMatch => _allRows.Count > 0 && Items.Count == 0;

    public bool IsFiltering => !string.IsNullOrWhiteSpace(SearchText);

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    /// <summary>由视图的 TextChanged 推入，这样过滤不必等输入框失焦。</summary>
    public void UpdateSearch(string? text)
    {
        if (text != SearchText)
        {
            SearchText = text ?? string.Empty;
        }
    }

    [ObservableProperty]
    private string _summary = "正在读取阅读记录…";

    /// <summary>「这条作品的全部记录」弹窗是否打开。</summary>
    [ObservableProperty]
    private bool _isRecordsOpen;

    [ObservableProperty]
    private HistoryMangaRow? _recordsRow;

    [ObservableProperty]
    private string _recordsTitle = string.Empty;

    [RelayCommand]
    private void OpenRecords(HistoryMangaRow? row)
    {
        if (row is null)
        {
            return;
        }

        RecordsRow = row;
        RecordsTitle = row.Title;
        IsRecordsOpen = true;
    }

    [RelayCommand]
    private void CloseRecords() => IsRecordsOpen = false;

    private int _offset;

    [ObservableProperty]
    private bool _isServerSource;

    public bool IsEmpty => Items.Count == 0;

    public bool HasItems => Items.Count > 0;

    /// <summary>服务端没有返回任何记录（或暂时连不上）时清空列表并显示空状态。</summary>
    private void ShowEmpty()
    {
        IsServerSource = false;
        HasMore = false;
        _offset = 0;
        Fill([]);
    }

    private bool _isLoading;

    /// <summary>首页数据到达后为 true，因此再次进入该页面是瞬时的。</summary>
    [ObservableProperty]
    private bool _isLoaded;

    partial void OnIsLoadedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsInitialLoading));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    /// <summary>
    /// 首次进入页面、首页数据或首帧还没准备好时为 true：显示加载动画，
    /// 而不是先闪一下「还没有阅读记录」的空状态。
    /// </summary>
    public bool IsInitialLoading => !IsLoaded;

    /// <summary>数据已经取回、且一条记录都没有时才显示空状态。</summary>
    public bool ShowEmptyState => IsLoaded && IsEmpty;

    public async Task LoadAsync(bool force = false)
    {
        // 加锁保护，避免在侧边栏快速来回切换时，服务器往返请求叠在页面转场之上。
        if (_isLoading || (IsLoaded && !force))
        {
            return;
        }

        _isLoading = true;
        IsBusy = true;
        try
        {
            await LoadCoreAsync().ConfigureAwait(true);
        }
        finally
        {
            // 失败也要结束加载态，否则页面会永远停在加载动画上。
            IsLoaded = true;
            IsBusy = false;
            _isLoading = false;
        }
    }

    private async Task LoadCoreAsync()
    {
        if (_shell.Settings.UseDemoLibrary)
        {
            ShowEmpty();
            return;
        }

        IReadOnlyList<SuwayomiApi.ChapterHistoryItem> serverRows;
        try
        {
            serverRows = await _shell.Api.GetHistoryAsync(PageSize).ConfigureAwait(true);
        }
        catch (SuwayomiException)
        {
            serverRows = [];
        }
        catch (Exception)
        {
            serverRows = [];
        }

        if (serverRows.Count == 0)
        {
            ShowEmpty();
            return;
        }

        var entries = new List<HistoryEntry>(serverRows.Count);
        foreach (var row in serverRows)
        {
            entries.Add(new HistoryEntry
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
            });
        }

        IsServerSource = true;
        _offset = serverRows.Count;
        HasMore = serverRows.Count >= PageSize;
        Fill(entries);
    }

    private const int PageSize = 40;

    [ObservableProperty]
    private bool _isLoadingMore;

    /// <summary>手动刷新期间为 true，供刷新按钮的图标旋转动画使用（比一次网络往返更久）。</summary>
    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _hasMore;

    /// <summary>追加完一页服务器数据后触发，视图可据此补到能滚动为止。</summary>
    public event Action? PageLoaded;

    /// <summary>取下一页并折叠进现有行里；返回这一页真正新增的作品行数。</summary>
    public async Task<int> LoadMoreAsync()
    {
        if (IsLoadingMore || !HasMore || !IsServerSource)
        {
            return 0;
        }

        IsLoadingMore = true;
        try
        {
            IReadOnlyList<SuwayomiApi.ChapterHistoryItem> page;
            try
            {
                page = await _shell.Api.GetHistoryAsync(PageSize, _offset).ConfigureAwait(true);
            }
            catch (Exception)
            {
                HasMore = false;
                return 0;
            }

            _offset += page.Count;
            HasMore = page.Count >= PageSize;

            var byTitle = new Dictionary<string, HistoryMangaRow>(_allRows.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var existingRow in _allRows)
            {
                byTitle[existingRow.Title.Trim()] = existingRow;
            }

            var added = 0;
            foreach (var item in page)
            {
                var entry = new HistoryEntry
                {
                    MangaId = item.MangaId,
                    ChapterId = item.ChapterId,
                    Title = item.MangaTitle,
                    Cover = item.ThumbnailUrl,
                    ChapterNumber = item.ChapterNumber,
                    ChapterName = item.ChapterName,
                    Page = item.LastPageRead,
                    PageCount = item.PageCount,
                    Source = item.SourceName,
                    ReadAt = item.ReadAt
                };

                var key = entry.Title.Trim();

                // 同一部作品已经有一行（更近的记录）：旧记录不再单独成行，只并进它的记录弹窗。
                if (byTitle.TryGetValue(key, out var known))
                {
                    known.Merge(new HistoryRow(entry));
                    continue;
                }

                var row = new HistoryMangaRow(new HistoryRow(entry));
                byTitle[key] = row;
                _allRows.Add(row);

                // 只追加、不清空重建：清空会让所有卡片被拆掉重装——正在悬停的卡片要重新
                // 进入鼠标状态（高亮闪一下），列表高度也会瞬间塌回视口把滚动位置带跑。
                if (!IsFiltering || Matches(row, SearchText?.Trim() ?? string.Empty))
                {
                    Items.Add(row);
                }

                added++;
            }

            if (added > 0)
            {
                Recalculate();
            }

            PageLoaded?.Invoke();
            return added;
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private void Fill(IReadOnlyList<HistoryEntry> entries)
    {
        // 刷新时按标题复用已有行：行对象不变，列表项就不会被拆掉重装（不闪、不跳），
        // 封面也不用重新解码。
        var existing = new Dictionary<string, HistoryMangaRow>(_allRows.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var row in _allRows)
        {
            existing[row.Title.Trim()] = row;
        }

        // 条目按最新在前到达；同一部作品在列表里只占一行，其余记录并进它的「全部记录」弹窗。
        var wanted = new List<HistoryMangaRow>(entries.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byTitle = new Dictionary<string, HistoryMangaRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var key = entry.Title.Trim();
            if (!seen.Add(key))
            {
                if (byTitle.TryGetValue(key, out var same))
                {
                    same.Merge(new HistoryRow(entry));
                }

                continue;
            }

            var row = existing.TryGetValue(key, out var reused)
                ? reused
                : new HistoryMangaRow(new HistoryRow(entry));
            row.UpdateLatest(new HistoryRow(entry));
            byTitle[key] = row;
            wanted.Add(row);
        }

        var sameList = wanted.Count == _allRows.Count;
        if (sameList)
        {
            for (var i = 0; i < wanted.Count; i++)
            {
                if (!ReferenceEquals(wanted[i], _allRows[i]))
                {
                    sameList = false;
                    break;
                }
            }
        }

        _allRows.Clear();
        _allRows.AddRange(wanted);

        if (sameList)
        {
            // 记录内容可能变了（进度/时间），但行的身份与顺序都没变：不重建 Items。
            Recalculate();
            PageLoaded?.Invoke();
            return;
        }

        ApplyFilter(keepPageEvent: false);
        PageLoaded?.Invoke();
    }

    /// <summary>按当前关键字从主列表重建 <see cref="Items"/>。</summary>
    private void ApplyFilter(bool keepPageEvent = true)
    {
        var query = SearchText?.Trim();

        Items.Clear();
        foreach (var row in _allRows)
        {
            if (string.IsNullOrEmpty(query) || Matches(row, query))
            {
                Items.Add(row);
            }
        }

        Recalculate();

        if (keepPageEvent)
        {
            PageLoaded?.Invoke();
        }
    }

    /// <summary>除作品名外也匹配最新章节名，所以搜「第21话」也能找到它。</summary>
    private static bool Matches(HistoryMangaRow row, string query)
    {
        if (row.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return row.Latest.ChapterLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               row.Latest.Entry.ChapterName.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>刷新按钮的旋转动画至少转这么久，否则本地命中缓存时一闪而过。</summary>
    private const int MinRefreshSpinMs = 700;

    [RelayCommand]
    private async Task ReloadList()
    {
        IsRefreshing = true;
        var started = Environment.TickCount64;
        try
        {
            await LoadAsync(force: true).ConfigureAwait(true);
        }
        finally
        {
            var left = MinRefreshSpinMs - (Environment.TickCount64 - started);
            if (left > 0)
            {
                await Task.Delay((int)left).ConfigureAwait(true);
            }

            IsRefreshing = false;
        }
    }

    private void Recalculate()
    {
        if (IsFiltering)
        {
            Summary = $"{Items.Count} / {_allRows.Count} 部作品 · 搜索「{SearchText.Trim()}」";
        }
        else
        {
            Summary = _allRows.Count == 0
                ? "服务端没有阅读记录，或暂时连不上服务端"
                : $"{_allRows.Count} 部作品 · 最近一次阅读 · 来自服务端";
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(HasNoMatch));
        OnPropertyChanged(nameof(IsFiltering));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(IsInitialLoading));
    }

    [RelayCommand]
    private async Task OpenAsync(HistoryMangaRow? row)
    {
        if (row is null)
        {
            return;
        }

        await _shell.OpenHistoryAsync(row.Latest.Entry).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task OpenChapterAsync(HistoryRow? row)
    {
        if (row is null)
        {
            return;
        }

        // 从「全部记录」弹窗里点进来时顺手关掉弹窗，返回时列表留在原处。
        IsRecordsOpen = false;

        await _shell.OpenHistoryAsync(row.Entry).ConfigureAwait(true);
    }

}
