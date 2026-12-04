using System.Collections.Generic;

namespace Suwayomi.Client.Models;

public enum MangaStatus
{
    Unknown,
    Ongoing,
    Completed,
    Licensed,
    PublishingFinished,
    Cancelled,
    OnHiatus
}

public static class MangaStatusExtensions
{
    public static MangaStatus Parse(string? raw) => raw?.ToUpperInvariant() switch
    {
        "ONGOING" => MangaStatus.Ongoing,
        "COMPLETED" => MangaStatus.Completed,
        "LICENSED" => MangaStatus.Licensed,
        "PUBLISHING_FINISHED" => MangaStatus.PublishingFinished,
        "CANCELLED" => MangaStatus.Cancelled,
        "ON_HIATUS" => MangaStatus.OnHiatus,
        _ => MangaStatus.Unknown
    };

    public static string ToDisplay(this MangaStatus status) => status switch
    {
        MangaStatus.Ongoing => "连载中",
        MangaStatus.Completed => "已完结",
        MangaStatus.Licensed => "已授权",
        MangaStatus.PublishingFinished => "连载完结",
        MangaStatus.Cancelled => "已腰斩",
        MangaStatus.OnHiatus => "休载中",
        _ => "未知"
    };
}

public sealed partial class Manga : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private Avalonia.Media.Imaging.Bitmap? _cover;
    private bool _coverRequested;

    /// <summary>长按移出后、正式提交前的等待状态：卡片变灰禁用，并显示撤回按钮。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _isRemovalPending;

    public int Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Author { get; init; }
    public string? Artist { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Genre { get; init; } = [];
    public MangaStatus Status { get; init; }
    public string? ThumbnailUrl { get; init; }
    /// <summary>是否在书架里。服务端返回后本地仍可写：详情页/阅读器切换收藏时回写，各处界面立即跟手。</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _inLibrary;
    public int UnreadCount { get; init; }
    public int ChapterCount { get; init; }
    public long InLibraryAt { get; init; }
    public string? SourceName { get; init; }

    /// <summary>该作品在图源网站上的完整地址（图源根地址 + 服务器给的相对路径）；未知时为空。</summary>
    public string? SourceUrl { get; init; }

    public Chapter? LatestChapter { get; init; }

    /// <summary>内置演示书库使用的绝对 avares:// 路径。</summary>
    public string? LocalCover { get; init; }

    /// <summary>在演示书库中的序号（从 1 开始），用于生成稳定的强调色。</summary>
    public int PaletteIndex { get; init; }

    public string AuthorLine =>
        string.IsNullOrWhiteSpace(Author) ? "佚名" : Author!;

    public string GenreLine => Genre.Count == 0 ? "未分类" : string.Join(" · ", Genre);

    /// <summary>封面下方的副行文字：已知题材时显示题材，否则显示作者。</summary>
    public string SubLine => Genre.Count > 0 ? string.Join(" · ", Genre) : AuthorLine;

    public string UnreadBadge => UnreadCount > 0 ? UnreadCount.ToString() : string.Empty;

    public bool HasUnread => UnreadCount > 0;

    public Avalonia.Media.Imaging.Bitmap? Cover
    {
        get => _cover;
        private set
        {
            if (SetProperty(ref _cover, value))
            {
                OnPropertyChanged(nameof(HasCover));
                OnPropertyChanged(nameof(NeedsCover));
            }
        }
    }

    /// <summary>封面已解码：界面据此在「骨架」和「图片」之间切换。</summary>
    public bool HasCover => _cover is not null;

    /// <summary>封面还没到位（含解码失败）：界面显示骨架而不是一块空底色。</summary>
    public bool NeedsCover => _cover is null;

    public string CoverSource => LocalCover ?? ThumbnailUrl ?? string.Empty;

    /// <summary>在 UI 线程之外加载一次封面。</summary>
    public async System.Threading.Tasks.Task EnsureCoverAsync()
    {
        if (_coverRequested || Cover is not null)
        {
            return;
        }

        // 书架卡片最大也就 164 逻辑像素宽（Retina 2x 约 328 物理像素），
        // 480 宽的解码多出来的像素只会被渲染器缩掉，却按 1.3MB/张常驻内存。
        _coverRequested = true;
        var bitmap = await Services.ImageCache.LoadAsync(CoverSource, 352);
        if (bitmap is not null)
        {
            Cover = bitmap;
        }
    }
}

public sealed class Chapter : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool _isRead;
    private bool _isCurrent;
    private int _lastPageRead;
    private int _pageCount;

    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public float ChapterNumber { get; init; }
    public string? Scanlator { get; init; }
    public long UploadDate { get; init; }
    public int SourceOrder { get; init; }
    public int MangaId { get; init; }
    public bool IsDownloaded { get; init; }

    public int PageCount
    {
        get => _pageCount;
        init => _pageCount = value;
    }

    /// <summary>标记阅读器当前正在显示的章节（供章节选择器使用）。</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public bool IsRead
    {
        get => _isRead;
        set
        {
            if (SetProperty(ref _isRead, value))
            {
                OnPropertyChanged(nameof(ProgressLabel));
                OnPropertyChanged(nameof(HasProgress));
            }
        }
    }

    public int LastPageRead
    {
        get => _lastPageRead;
        set
        {
            if (SetProperty(ref _lastPageRead, value))
            {
                OnPropertyChanged(nameof(ProgressLabel));
                OnPropertyChanged(nameof(HasProgress));
            }
        }
    }

    public bool HasProgress => !IsRead && LastPageRead > 0;

    public string NumberLabel =>
        ChapterNumber > 0 ? $"第 {ChapterNumber:0.##} 话" : (string.IsNullOrWhiteSpace(Name) ? "无标题" : Name);

    public string TitleLabel =>
        string.IsNullOrWhiteSpace(Name) || Name.StartsWith("Chapter", System.StringComparison.OrdinalIgnoreCase)
            ? NumberLabel
            : Name;

    /// <summary>当章节名本身已写出编号（如「第01话」「Chapter 12」）时为 false。</summary>
    public bool ShowNumberBadge
    {
        get
        {
            var name = Name?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                return true;
            }

            if (name.StartsWith("第", System.StringComparison.Ordinal)
                || name.Contains("话", System.StringComparison.Ordinal))
            {
                return false;
            }

            var lower = name.ToLowerInvariant();
            return !(lower.StartsWith("chapter")
                     || lower.StartsWith("ch.")
                     || lower.StartsWith("ch ")
                     || lower.StartsWith("episode")
                     || lower.StartsWith("ep.")
                     || lower.StartsWith("ep "));
        }
    }

    public string SubtitleLabel => string.IsNullOrWhiteSpace(Scanlator) ? string.Empty : Scanlator!;

    /// <summary>副标题是否有内容；为空时整行隐藏，否则空行会把上方标题顶得看起来偏上。</summary>
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Scanlator);

    /// <summary>
    /// 去掉多余编号前缀后的章节名——若名称只有「第01话」/「Chapter 12」这样的编号，则为空字符串，
    /// 因为选择器已经用独立的小标签显示了编号。
    /// </summary>
    public string ExtraTitle =>
        string.IsNullOrWhiteSpace(Name)
        || Name.StartsWith('第')
        || Name.StartsWith("Chapter", System.StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : Name;

    public bool HasExtraTitle => ExtraTitle.Length > 0;

    /// <summary>在所属作品章节列表里的序号（1 起）。阅读器打开时按列表顺序填好，
    /// 章节选择器用它做「1、2、3…」的连续编号——服务端的 chapterNumber 在分季作品里
    /// 会重复（如第二季每话都写 2），直接显示会得到一排相同的数字。</summary>
    public int SequenceNumber { get; set; }

    /// <summary>章节选择器方格里的编号：有列表序号时用序号，否则退回原始编号。</summary>
    public string PickerNumber => SequenceNumber > 0 ? SequenceNumber.ToString() : ShortNumber;

    /// <summary>章节选择器列表行里的编号，与方格保持一致。</summary>
    public string PickerNumberLabel => SequenceNumber > 0 ? $"第 {SequenceNumber} 话" : NumberLabel;

    /// <summary>仅编号本身，用于阅读器章节选择器的方格视图。</summary>
    public string ShortNumber => ChapterNumber > 0
        ? ChapterNumber.ToString("0.##")
        : (NumberLabel.StartsWith('第')
            ? NumberLabel.Replace("第", string.Empty).Replace("话", string.Empty).Trim()
            : NumberLabel);

    /// <summary>完整章节标题，用于方格视图的悬浮提示。</summary>
    public string FullTitle => string.IsNullOrWhiteSpace(Name) || Name == NumberLabel
        ? NumberLabel
        : $"{NumberLabel} · {Name}";

    /// <summary>方格视图的悬浮提示：完整标题加上阅读进度。</summary>
    public string FullTitleHint => HasProgress ? $"{FullTitle}\n{ProgressLabel}" : FullTitle;

    /// <summary>阅读器章节选择器使用的单行文本。</summary>
    public string PickerLine => HasExtraTitle ? $"{ExtraTitle} · {ProgressLabel}" : ProgressLabel;

    public string DateLabel => UploadDate > 0
        ? System.DateTimeOffset.FromUnixTimeMilliseconds(UploadDate).ToLocalTime().ToString("yyyy-MM-dd")
        : string.Empty;

    public string ProgressLabel => IsRead
        ? "已读"
        : LastPageRead > 0 ? $"读到第 {LastPageRead + 1} 页" : string.Empty;
}

public sealed class Category
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public int Order { get; init; }
    public int Count { get; init; }
}

public sealed class SourceInfo
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Lang { get; init; } = string.Empty;
    public string? IconUrl { get; init; }
    public bool SupportsLatest { get; init; }
    public bool IsNsfw { get; init; }
    public string Initials => string.IsNullOrEmpty(DisplayName) ? "?" : DisplayName[..1].ToUpperInvariant();
    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;

    /// <summary>伪图源：把一次查询分发到所有已安装的图源上。</summary>
    public bool IsAllSources => Id == 0;

    public static SourceInfo AllSources { get; } = new()
    {
        Id = 0,
        Name = "__all__",
        DisplayName = "全部图源",
        Lang = "all",
    };
}

public sealed partial class ExtensionInfo : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public string PkgName { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string VersionName { get; init; } = string.Empty;
    public string? IconUrl { get; init; }
    public string Lang { get; init; } = string.Empty;
    public bool IsInstalled { get; init; }
    public bool HasUpdate { get; init; }
    public bool IsNsfw { get; init; }
    public string Initials => string.IsNullOrEmpty(Name) ? "?" : Name[..1].ToUpperInvariant();

    // ---- 实时状态（服务器端操作可能会改变这些值） ----
    private bool _installed;
    private bool _hasUpdate;
    private string _versionName = string.Empty;
    private bool _isBusy;
    private string? _error;

    public bool Installed
    {
        get => _installed || IsInstalled;
        set
        {
            if (SetProperty(ref _installed, value))
            {
                OnPropertyChanged(nameof(CanInstall));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(StateLabel));
            }
        }
    }

    public bool Updatable
    {
        get => _hasUpdate || HasUpdate;
        set
        {
            if (SetProperty(ref _hasUpdate, value))
            {
                OnPropertyChanged(nameof(CanUpdate));
            }
        }
    }

    public string Version
    {
        get => string.IsNullOrEmpty(_versionName) ? VersionName : _versionName;
        set
        {
            if (SetProperty(ref _versionName, value))
            {
                OnPropertyChanged(nameof(VersionText));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanInstall));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(CanUpdate));
            }
        }
    }

    public string? Error
    {
        get => _error;
        set
        {
            if (SetProperty(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrEmpty(Error);

    public bool CanInstall => !Installed && !IsBusy;
    public bool CanUninstall => Installed && !IsBusy;
    public bool CanUpdate => Installed && Updatable && !IsBusy;

    public string VersionText => $"v{Version}";

    public string StateLabel => Installed ? "已安装" : "未安装";

    // ---- 图标 ----
    private Avalonia.Media.Imaging.Bitmap? _icon;

    public Avalonia.Media.Imaging.Bitmap? Icon
    {
        get => _icon;
        private set
        {
            if (SetProperty(ref _icon, value))
            {
                OnPropertyChanged(nameof(HasIcon));
            }
        }
    }

    public bool HasIcon => _icon is not null;

    public async Task EnsureIconAsync()
    {
        if (_icon is not null || string.IsNullOrWhiteSpace(IconUrl))
        {
            return;
        }

        var bmp = await Services.ImageCache.LoadAsync(IconUrl, 96).ConfigureAwait(true);
        if (bmp is not null)
        {
            Icon = bmp;
        }
    }
}

public sealed class ServerInfo
{
    public string Name { get; init; } = "Suwayomi";
    public string Version { get; init; } = string.Empty;
    public bool Reachable { get; init; }
}

public sealed class ChapterPage
{
    public int Index { get; init; }
    public string Url { get; init; } = string.Empty;
}
