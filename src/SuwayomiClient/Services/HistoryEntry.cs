using System;
using System.Text.Json.Serialization;

namespace Suwayomi.Client.Services;

/// <summary>一条「我读过这一话」的记录，按最新在前排列。只作为服务端历史的数据载体，不再落盘。</summary>
public sealed class HistoryEntry
{
    public int MangaId { get; set; }

    /// <summary>服务端那一话的章节 id：换话时优先按它定位，章节编号在同一个漫画里会重复（例如分季重编）。</summary>
    public int ChapterId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Cover { get; set; }
    public double ChapterNumber { get; set; }
    public string ChapterName { get; set; } = string.Empty;
    public int Page { get; set; }
    public int PageCount { get; set; }
    public string? Source { get; set; }
    public DateTimeOffset ReadAt { get; set; }

    /// <summary>同一条记录（同一作品+同一话+同一时间）的判重键，用于合并多页历史。
    /// </summary>
    [JsonIgnore]
    public string RecordKey => $"{MangaId}|{ChapterId}|{ChapterNumber:0.###}|{ChapterName}|{ReadAt:O}";
    [JsonIgnore]
    public string ChapterLabel
    {
        get
        {
            var number = ChapterNumber > 0 ? $"第 {ChapterNumber:0.##} 话" : string.Empty;
            if (string.IsNullOrWhiteSpace(ChapterName))
            {
                return number;
            }

            // 服务器给出的章节名常常已经是「第52话 BOSS现身」这种形式。
            if (ChapterName.StartsWith("第", StringComparison.Ordinal) ||
                ChapterName == number)
            {
                return ChapterName;
            }

            return number.Length == 0 ? ChapterName : $"{number} · {ChapterName}";
        }
    }

    [JsonIgnore]
    public string ProgressLabel
    {
        get
        {
            if (PageCount <= 0)
            {
                return "刚开始阅读";
            }

            // Page 是服务器存储的 0 基下标，所以用户看到的页码要 +1。
            var page = Math.Clamp(Page + 1, 1, PageCount);
            return page >= PageCount ? $"已读完 · {PageCount} 页" : $"读到第 {page} / {PageCount} 页";
        }
    }

    [JsonIgnore]
    public string TimeLabel
    {
        get
        {
            var now = DateTimeOffset.Now;
            var span = now - ReadAt.ToLocalTime();
            if (span.TotalMinutes < 1)
            {
                return "刚刚";
            }

            if (span.TotalHours < 1)
            {
                return $"{(int)span.TotalMinutes} 分钟前";
            }

            if (ReadAt.ToLocalTime().Date == now.Date)
            {
                return $"今天 {(int)span.TotalHours} 小时前";
            }

            if (ReadAt.ToLocalTime().Date == now.Date.AddDays(-1))
            {
                return "昨天";
            }

            if (span.TotalDays < 7)
            {
                return $"{(int)span.TotalDays} 天前";
            }

            return ReadAt.ToLocalTime().ToString("yyyy-MM-dd");
        }
    }
}
