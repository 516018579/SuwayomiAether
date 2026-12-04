using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using TKCode.Arc;

namespace Suwayomi.Client.ViewModels;

public partial class MangaDetailViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _shell;
    private readonly int _seedIndex;

    public MangaDetailViewModel(MainWindowViewModel shell, Manga manga)
    {
        _shell = shell;
        Manga = manga;
        Manga.PropertyChanged += OnMangaPropertyChanged;
        _seedIndex = Math.Max(0, manga.Id - 1001);
        SourcePageUrl = manga.SourceUrl;
    }

    public Manga Manga { get; }

    /// <summary>这一本是否在书架里。以 Manga.InLibrary 为准，切换后由它统一通知各处。</summary>
    public bool IsInLibrary => Manga.InLibrary;

    public string LibraryLabel => IsInLibrary ? "已收藏" : "收藏";

    /// <summary>演示书库没有服务端可写，收藏按钮直接藏起来（和阅读器一致）。</summary>
    public bool CanFavorite => !_shell.Settings.UseDemoLibrary;

    private void OnMangaPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Manga.InLibrary))
        {
            OnPropertyChanged(nameof(IsInLibrary));
            OnPropertyChanged(nameof(LibraryLabel));
        }
    }

    public ObservableCollection<Chapter> Chapters { get; } = [];

    [ObservableProperty]
    private bool _isLoaded;

    [ObservableProperty]
    private string _statusLabel = string.Empty;

    [ObservableProperty]
    private int _readCount;

    [ObservableProperty]
    private double _progress;

    public string ChapterCountLabel => $"共 {Chapters.Count} 话";

    /// <summary>加载已完成且图源完全没有返回内容时为 true。</summary>
    public bool HasNoChapters => IsLoaded && Chapters.Count == 0;

    /// <summary>章节列表初始为紧凑的方格网格；点击表头按钮可切换为列表行。</summary>
    [ObservableProperty]
    private bool _isChapterGridMode = true;

    public bool IsChapterListMode => !IsChapterGridMode;

    partial void OnIsChapterGridModeChanged(bool value) => OnPropertyChanged(nameof(IsChapterListMode));

    [RelayCommand]
    private void ToggleChapterViewMode() => IsChapterGridMode = !IsChapterGridMode;

    public string ProgressLabel => $"{ReadCount}/{Chapters.Count} 话已读";

    public string SourceLabel => Manga.SourceName ?? "未知图源";

    /// <summary>该作品在图源网站的地址；书架列表未必带回来，进详情页时再补一次。</summary>
    [ObservableProperty]
    private string? _sourcePageUrl;

    public bool HasSourceUrl => !string.IsNullOrWhiteSpace(SourcePageUrl);

    partial void OnSourcePageUrlChanged(string? value) => OnPropertyChanged(nameof(HasSourceUrl));

    /// <summary>用系统默认浏览器打开该作品在图源网站上的页面。</summary>
    [RelayCommand]
    private void OpenSourcePage()
    {
        if (!HasSourceUrl)
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SourcePageUrl!)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error = $"无法打开图源页面：{ex.Message}";
        }
    }

    public string StatusText => Manga.Status.ToDisplay();

    public bool HasStatus => Manga.Status != MangaStatus.Unknown;

    public bool HasDescription => !string.IsNullOrWhiteSpace(Manga.Description);

    partial void OnReadCountChanged(int value)
    {
        OnPropertyChanged(nameof(ProgressLabel));
        Progress = Chapters.Count == 0 ? 0 : (double)value / Chapters.Count * 100;
    }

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
            await EnsureSourceUrlAsync().ConfigureAwait(true);
            OnPropertyChanged(nameof(SourceLabel));

            // 只有演示书库才会凭空造出章节列表。真实漫画必须展示图源实际返回的内容——
            // 以前在这里显示演示章节，会让每个浏览到的作品看起来都有几十章编号章节。
            var chapters = _shell.Settings.UseDemoLibrary
                ? DemoLibrary.BuildChapters(Manga.Id, _seedIndex)
                : await LoadRemoteChaptersAsync().ConfigureAwait(true);

            Chapters.Clear();
            var sequence = 1;
            foreach (var chapter in chapters)
            {
                // 详情页与阅读器的章节按钮都按列表顺序编号（1、2、3…）：
                // 服务端的 chapterNumber 在分季作品里会重复，直接显示会得到一排相同的数字。
                chapter.SequenceNumber = sequence++;
                Chapters.Add(chapter);
            }

            ReadCount = Chapters.Count(c => c.IsRead);
            IsLoaded = true;
            OnPropertyChanged(nameof(ChapterCountLabel));

            _ = Manga.EnsureCoverAsync();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Chapters.Clear();
            IsLoaded = true;
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(ChapterCountLabel));
            OnPropertyChanged(nameof(ProgressLabel));
            OnPropertyChanged(nameof(HasNoChapters));
        }
    }

    /// <summary>
    /// 书架列表或图源搜索结果里可能没有带图源地址（老服务端、只有相对路径等），
    /// 进详情页时补一次；补不到只影响按钮是否可点，不算错误。
    /// </summary>
    private async Task EnsureSourceUrlAsync()
    {
        if (!string.IsNullOrWhiteSpace(SourcePageUrl) || _shell.Settings.UseDemoLibrary)
        {
            return;
        }

        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            var detail = await _shell.Api.GetMangaAsync(Manga.Id).ConfigureAwait(true);
            if (detail is not null)
            {
                SourcePageUrl = detail.SourceUrl;
            }
        }
        catch (Exception)
        {
            // 取不到地址时保持按钮禁用即可，不打扰读者。
        }
    }

    private async Task<System.Collections.Generic.IReadOnlyList<Chapter>> LoadRemoteChaptersAsync()
    {
        _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
        return await _shell.Api.GetChaptersAsync(Manga.Id).ConfigureAwait(true);
    }

    [RelayCommand]
    private void OpenChapter(Chapter? chapter)
    {
        if (chapter is null || Chapters.Count == 0)
        {
            return;
        }

        var index = Chapters.IndexOf(chapter);
        _shell.OpenReader(Manga, Chapters, Math.Max(0, index));
    }

    [RelayCommand]
    private void ContinueReading()
    {
        if (Chapters.Count == 0)
        {
            return;
        }

        // 章节按最新在前排序；最早未读的那一章就是自然的下一话。
        var next = Chapters.LastOrDefault(c => !c.IsRead) ?? Chapters[0];
        OpenChapter(next);
    }

    [RelayCommand]
    private async Task ToggleLibraryAsync()
    {
        if (!CanFavorite)
        {
            return;
        }

        var next = !Manga.InLibrary;
        try
        {
            _shell.Api.Configure(_shell.Settings.ServerUrl, _shell.Settings.Username, _shell.Settings.Password);
            await _shell.Api.SetMangaInLibraryAsync(Manga.Id, next).ConfigureAwait(true);
            Manga.InLibrary = next;
            ToastNotifier.Show(next ? "已加入书架" : "已移出书架");
            // 书架列表里这本书的去留跟着变，返回书架时不用手动刷新。
            _ = _shell.Library.LoadAsync(true);
        }
        catch (Exception ex)
        {
            ToastNotifier.Show($"收藏失败：{ex.Message}", ToastKind.Error);
        }
    }

    [RelayCommand]
    private async Task RefreshChaptersAsync()
    {
        IsLoaded = false;
        OnPropertyChanged(nameof(HasNoChapters));
        await LoadAsync().ConfigureAwait(true);
    }
}
