using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Avalonia.Platform;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.Services;

/// <summary>
/// 内置的离线示例书库。无需运行 Suwayomi 服务器即可演示整套界面（以及 AI 浮层）。
/// </summary>
public static class DemoLibrary
{
    public const string TranslationTarget = "简体中文";

    private static readonly (string Title, string Author, string Genre, string Volume, string Desc)[] Seeds =
    [
        ("星海列车", "夜行抄", "奇幻 · 冒险", "少年与少女", "一列只在午夜出现的列车，载着尚未说完的告别。"),
        ("霓虹残响", "白鸟 澪", "赛博 · 悬疑", "最后一通电话", "城市在雨里发光，而真相藏在信号的缝隙里。"),
        ("春日备忘录", "川上 葵", "日常 · 治愈", "四月的风", "把每一个平凡的下午，都折进笔记本里。"),
        ("深渊观测者", "九条 岚", "黑暗 · 战斗", "第七层", "看得见深渊的人，也在被深渊凝视。"),
        ("纸上王国", "林 砚", "架空 · 政治", "绘师与王", "一支笔能画出国境，也能抹去一整个王朝。"),
        ("夏日尽头", "雨宫 透", "青春 · 恋爱", "蝉鸣之前", "那年夏天，我们把时间留在了海堤上。"),
        ("机械之心", "K. 雷诺", "科幻 · 机甲", "齿轮与雪", "当机器学会做梦，人类还剩下什么。"),
        ("青叶食堂", "阿部 里奈", "美食 · 生活", "深夜菜单", "一碗热汤，足以抵挡整座城市的寒冷。"),
        ("无光之城", "陈 隐", "武侠 · 江湖", "刀与月", "没有月亮的夜里，刀光就是唯一的光。"),
        ("怪物图鉴", "宫下 遥", "奇谈 · 单元", "第 001 号", "记录那些不该被记录的生物。"),
        ("回声少年", "李 迟", "成长 · 家庭", "父亲的磁带", "他在旧磁带里，找回了十二岁的声音。"),
        ("极昼之地", "北川 结", "末日 · 公路", "公路尽头", "太阳再也不会落下，所以我们一直往前走。")
    ];

    private static readonly Dictionary<int, PageTranslation> TranslationCache = new();
    private static readonly object Sync = new();

    public static IReadOnlyList<Manga> Mangas { get; } = BuildMangas();

    public static int PageCountForChapter(int chapterId) => 3;

    private static IReadOnlyList<Manga> BuildMangas()
    {
        var list = new List<Manga>(Seeds.Length);
        for (var i = 0; i < Seeds.Length; i++)
        {
            var seed = Seeds[i];
            var id = 1001 + i;
            var genres = seed.Genre.Split('·', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var chapter = BuildChapters(id, i).FirstOrDefault();
            list.Add(new Manga
            {
                Id = id,
                Title = seed.Title,
                Author = seed.Author,
                Artist = seed.Author,
                Description = seed.Desc + "\n\n" + BuildLongDescription(seed.Title),
                Genre = genres,
                Status = i % 4 == 2 ? MangaStatus.Completed : MangaStatus.Ongoing,
                InLibrary = true,
                UnreadCount = (i * 3) % 7 + (i % 3),
                ChapterCount = 12 + i * 2,
                SourceName = i % 3 == 0 ? "MangaDex (DEMO)" : i % 3 == 1 ? "Bato.to (DEMO)" : "本地示例源",
                LocalCover = $"avares://SuwayomiClient/Assets/Covers/cover{i + 1:00}.png",
                ThumbnailUrl = $"avares://SuwayomiClient/Assets/Covers/cover{i + 1:00}.png",
                PaletteIndex = i,
                LatestChapter = chapter,
                InLibraryAt = DateTimeOffset.Now.AddDays(-(i * 5 + 3)).ToUnixTimeMilliseconds()
            });
        }

        return list;
    }

    private static string BuildLongDescription(string title) =>
        $"《{title}》以细腻的分镜与克制的对白，讲述了一个关于记忆与选择的故事。\n\n" +
        "作者的线条干净利落，画面构图大量留白，情绪张力藏在人物沉默的间隙里。" +
        "本作在连载期间长期占据同类作品口碑前列，被读者评价为「安静但后劲很足」。";

    public static IReadOnlyList<Chapter> BuildChapters(int mangaId, int seedIndex)
    {
        var count = 12 + seedIndex * 2;
        var chapters = new List<Chapter>(count);
        var baseDate = DateTimeOffset.Now.AddDays(-(count * 6));

        for (var n = count; n >= 1; n--)
        {
            var upload = baseDate.AddDays((count - n) * 6).AddHours(seedIndex);
            var read = n <= count - 4 - (seedIndex % 3);
            chapters.Add(new Chapter
            {
                Id = mangaId * 100 + n,
                Name = ChapterTitle(n, seedIndex),
                ChapterNumber = n,
                Scanlator = seedIndex % 3 == 0 ? "星屑汉化组" : seedIndex % 3 == 1 ? "Ocean Scans" : "个人汉化",
                UploadDate = upload.ToUnixTimeMilliseconds(),
                SourceOrder = count - n,
                MangaId = mangaId,
                PageCount = 3,
                IsRead = false,
                LastPageRead = 0,
                IsDownloaded = n <= 3
            });
        }

        // 最新在前。
        chapters.Reverse();
        return chapters;
    }

    private static string ChapterTitle(int n, int seed)
    {
        string[] pool =
        [
            "夜行的车票", "旧站台", "无人的车厢", "隧道尽头", "第八节", "雨与信号",
            "重逢", "分歧点", "零点整", "空白的一天", "最后一个座位", "归站"
        ];
        return pool[(n + seed) % pool.Length];
    }

    public static string PageAsset(int pageIndex)
    {
        var index = pageIndex % 3 + 1;
        return $"avares://SuwayomiClient/Assets/Demo/page{index:00}.png";
    }

    /// <summary>未连接 Suwayomi 服务器时显示的占位图源。</summary>
    public static IReadOnlyList<SourceInfo> DemoSources { get; } =
    [
        new SourceInfo { Id = 1, Name = "MangaDex", DisplayName = "MangaDex", Lang = "en", SupportsLatest = true },
        new SourceInfo { Id = 2, Name = "Bato.to", DisplayName = "Bato.to", Lang = "en", SupportsLatest = true },
        new SourceInfo { Id = 3, Name = "拷贝漫画", DisplayName = "拷贝漫画", Lang = "zh", SupportsLatest = true },
        new SourceInfo { Id = 4, Name = "MangaBall", DisplayName = "MangaBall", Lang = "ja", SupportsLatest = false },
        new SourceInfo { Id = 5, Name = "NHentai", DisplayName = "NHentai", Lang = "en", IsNsfw = true },
        new SourceInfo { Id = 6, Name = "Webtoon", DisplayName = "Webtoon", Lang = "ko", SupportsLatest = true }
    ];

    /// <summary>演示配置档使用的占位扩展目录。</summary>
    public static IReadOnlyList<ExtensionInfo> DemoExtensions { get; } =
    [
        new ExtensionInfo { PkgName = "eu.kanade.tachiyomi.extension.en.mangadex", Name = "MangaDex", VersionName = "1.4.32", Lang = "en", IsInstalled = true },
        new ExtensionInfo { PkgName = "eu.kanade.tachiyomi.extension.en.batoto", Name = "Bato.to", VersionName = "1.4.8", Lang = "en", IsInstalled = true },
        new ExtensionInfo { PkgName = "eu.kanade.tachiyomi.extension.zh.copy", Name = "拷贝漫画", VersionName = "2.1.0", Lang = "zh", IsInstalled = true },
        new ExtensionInfo { PkgName = "eu.kanade.tachiyomi.extension.ja.mangaball", Name = "MangaBall", VersionName = "1.2.5", Lang = "ja", IsInstalled = false },
        new ExtensionInfo { PkgName = "eu.kanade.tachiyomi.extension.en.webtoon", Name = "Webtoon", VersionName = "1.0.9", Lang = "en", IsInstalled = false, HasUpdate = true },
        new ExtensionInfo { PkgName = "eu.kanade.tachiyomi.extension.zh.dmzj", Name = "动漫之家", VersionName = "1.8.1", Lang = "zh", IsInstalled = false }
    ];
}
