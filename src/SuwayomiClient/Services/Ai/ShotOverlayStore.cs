using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Suwayomi.Client.Services.Ai;

/// <summary>
/// 一块截图遮罩在磁盘上的样子。只记「框在哪、译出来什么」，
/// 不存框选时裁下来的像素：那几 KB 到几十 KB 的 PNG 只为了换语种重跑 OCR，
/// 没必要让每一话的遮罩文件膨胀到几 MB —— 重开阅读器后想换语种重译，
/// 走「把已有原文再翻一遍」这条路即可。
/// </summary>
public sealed class ShotOverlayRecord
{
    /// <summary>这一块的稳定编号。网页侧拿它当键，跨会话也得保持不变。</summary>
    public int Id { get; set; }

    /// <summary>网页渲染时这一块属于哪一页（条带索引）；-1 表示原生条带的屏幕坐标。</summary>
    public int PageIndex { get; set; } = -1;

    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    /// <summary>内容坐标系里的纵向位置：原生条带重开时要按当前滚动偏移重算落点。</summary>
    public double ContentTop { get; set; }

    /// <summary>网页路径专用的页面内归一化矩形（0..1）。网页重新加载后靠它把气泡摆回原处。</summary>
    public double? PageX { get; set; }
    public double? PageY { get; set; }
    public double? PageW { get; set; }
    public double? PageH { get; set; }

    /// <summary>这一块译文当初用的 OCR 模型标记（zh / ko）。</summary>
    public string OcrTag { get; set; } = string.Empty;

    public PageTranslation? Translation { get; set; }
}

public sealed class ShotOverlayBatch
{
    public int MangaId { get; set; }
    public int ChapterId { get; set; }
    public List<ShotOverlayRecord> Overlays { get; set; } = [];
}

/// <summary>
/// 按「漫画 + 章节」把截图翻译的遮罩存到磁盘，这样退出阅读器再进来时
/// 之前框出来的译文还在原地，而不是要读者重新框一遍。
///
/// 与 <see cref="TranslationStore"/> 分开放在自己的目录：两者的生命周期不同
/// （整页翻译是「一页一条」，截图遮罩是「一块框一条」，还会被整块删掉），
/// 混在一个文件里改一边就得重写另一边。
/// </summary>
public static class ShotOverlayStore
{
    public static string Directory => AppPaths.ShotOverlaysRoot;

    /// <summary>遮罩增删与条带滚动同步不在同一个线程上，读写都从这把锁过。</summary>
    private static readonly object Gate = new();

    private static string PathFor(int mangaId, int chapterId) =>
        Path.Combine(Directory, $"{mangaId}-{chapterId}.json");

    /// <summary>读出这一话存下的遮罩。文件不存在、或内容坏掉时返回空表。</summary>
    public static IReadOnlyList<ShotOverlayRecord> Load(int mangaId, int chapterId)
    {
        lock (Gate)
        {
            try
            {
                var path = PathFor(mangaId, chapterId);
                if (!File.Exists(path))
                {
                    return [];
                }

                var batch = JsonSerializer.Deserialize(
                    File.ReadAllText(path), TranslationJsonContext.Default.ShotOverlayBatch);
                return batch?.Overlays?.ToList() ?? [];
            }
            catch
            {
                return [];
            }
        }
    }

    /// <summary>整表覆盖写入。传空表等于删掉这一话的记录（读回来就是「没有遮罩」）。</summary>
    public static void Save(int mangaId, int chapterId, IReadOnlyList<ShotOverlayRecord> overlays)
    {
        lock (Gate)
        {
            try
            {
                var path = PathFor(mangaId, chapterId);
                if (overlays.Count == 0)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                System.IO.Directory.CreateDirectory(Directory);
                var batch = new ShotOverlayBatch
                {
                    MangaId = mangaId,
                    ChapterId = chapterId,
                    Overlays = overlays.ToList()
                };
                File.WriteAllText(path, JsonSerializer.Serialize(batch, TranslationJsonContext.Default.ShotOverlayBatch));
            }
            catch
            {
                // 缓存尽力而为：写不进去只是下次要重新框，不能影响阅读。
            }
        }
    }

    public static void ClearChapter(int mangaId, int chapterId)
    {
        lock (Gate)
        {
            try
            {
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
            return System.IO.Directory.Exists(Directory)
                ? System.IO.Directory.GetFiles(Directory, "*.json").Length
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    public static void ClearAll()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return;
            }

            foreach (var file in System.IO.Directory.GetFiles(Directory, "*.json"))
            {
                File.Delete(file);
            }
        }
        catch
        {
            // 忽略
        }
    }
}
