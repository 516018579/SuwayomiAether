using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Suwayomi.Client.Services.Ai;

/// <summary>
/// 持久化页面翻译结果，使同一话只需付费一次。
/// </summary>
public static class TranslationStore
{
    public static string Directory => AppPaths.TranslationsRoot;

    /// <summary>
    /// 整话现在是并发翻译的：多页同时 Upsert 会互相踩掉对方的读-改-写
    /// （轻则丢掉几页译文，重则写文件时撞上占用异常）。所有写操作都从这把锁过。
    /// </summary>
    private static readonly object WriteGate = new();

    /// <summary>
    /// 整话文件的解析结果。整话并发翻译时每页都会读一次翻译缓存，
    /// 每次都 <c>File.ReadAllText</c> + 反序列化整个章节文件，几十页下来光解析就能拖住进度；
    /// 这里只在第一次读盘，之后写操作顺手把内存里的那份也更新掉。
    /// </summary>
    private static readonly Dictionary<string, List<PageTranslation>> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static string PathFor(int mangaId, int chapterId) =>
        Path.Combine(Directory, $"{mangaId}-{chapterId}.json");

    private static string KeyFor(int mangaId, int chapterId) => $"{mangaId}-{chapterId}";

    /// <summary>读盘。调用方必须已经持有 <see cref="WriteGate"/>。</summary>
    private static List<PageTranslation> LoadFresh(int mangaId, int chapterId)
    {
        try
        {
            var path = PathFor(mangaId, chapterId);
            if (!File.Exists(path))
            {
                return [];
            }

            var batch = JsonSerializer.Deserialize(
                File.ReadAllText(path), TranslationJsonContext.Default.TranslationBatch);
            return batch?.Pages?.ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    /// <summary>取内存里的那一份，没有就先读盘。调用方必须已经持有 <see cref="WriteGate"/>。</summary>
    private static List<PageTranslation> LoadCore(int mangaId, int chapterId)
    {
        var key = KeyFor(mangaId, chapterId);
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var loaded = LoadFresh(mangaId, chapterId);
        Cache[key] = loaded;
        return loaded;
    }

    public static IReadOnlyList<PageTranslation> Load(int mangaId, int chapterId)
    {
        lock (WriteGate)
        {
            // 返回的是内存里那一份的视图：调用方只读，不能就地改。
            return LoadCore(mangaId, chapterId).ToArray();
        }
    }

    public static PageTranslation? GetPage(int mangaId, int chapterId, int pageIndex)
    {
        lock (WriteGate)
        {
            foreach (var page in LoadCore(mangaId, chapterId))
            {
                if (page.PageIndex == pageIndex)
                {
                    return page;
                }
            }

            return null;
        }
    }

    public static void Upsert(int mangaId, int chapterId, PageTranslation translation)
    {
        lock (WriteGate)
        {
            try
            {
                var pages = LoadCore(mangaId, chapterId);
                pages.RemoveAll(p => p.PageIndex == translation.PageIndex);
                pages.Add(translation);
                pages.Sort((a, b) => a.PageIndex.CompareTo(b.PageIndex));
                Cache[KeyFor(mangaId, chapterId)] = pages;

                System.IO.Directory.CreateDirectory(Directory);
                var batch = new TranslationBatch { MangaId = mangaId, ChapterId = chapterId, Pages = pages };
                File.WriteAllText(PathFor(mangaId, chapterId), JsonSerializer.Serialize(batch, TranslationJsonContext.Default.TranslationBatch));
            }
            catch
            {
                // 缓存尽力而为
            }
        }
    }

    /// <summary>只丢掉某一页的结果：右键菜单「删除遮罩」之后，下次翻译会重新请求这一页。</summary>
    public static void RemovePage(int mangaId, int chapterId, int pageIndex)
    {
        lock (WriteGate)
        {
            try
            {
                var pages = LoadCore(mangaId, chapterId);
                pages.RemoveAll(p => p.PageIndex == pageIndex);
                Cache[KeyFor(mangaId, chapterId)] = pages;

                var path = PathFor(mangaId, chapterId);
                if (pages.Count == 0)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                var batch = new TranslationBatch { MangaId = mangaId, ChapterId = chapterId, Pages = pages };
                File.WriteAllText(path, JsonSerializer.Serialize(batch, TranslationJsonContext.Default.TranslationBatch));
            }
            catch
            {
                // 缓存尽力而为
            }
        }
    }

    public static void ClearChapter(int mangaId, int chapterId)
    {
        lock (WriteGate)
        {
            try
            {
                Cache.Remove(KeyFor(mangaId, chapterId));
                var path = PathFor(mangaId, chapterId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // 忽略
            }
        }
    }

    public static int CountAll()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return 0;
            }

            return System.IO.Directory.GetFiles(Directory, "*.json").Length;
        }
        catch
        {
            return 0;
        }
    }

    public static void ClearAll()
    {
        lock (WriteGate)
        {
            Cache.Clear();
        }

        try
        {
            if (System.IO.Directory.Exists(Directory))
            {
                foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json"))
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // 忽略
        }
    }
}
