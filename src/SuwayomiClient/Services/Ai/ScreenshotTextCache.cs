using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Suwayomi.Client.Services.Ai;

/// <summary>
/// 截图翻译的文本级缓存：键是「源语言 + 目标语言 + 原文」，值是译文。
///
/// 只按原文记账，所以同一句台词在另一页、另一次框选里再出现时都不会重复请求模型；
/// 截图的几何形状、页面都不参与键，换一张图但句子相同照样命中。
/// </summary>
public static class ScreenshotTextCache
{
    private const int MaxEntries = 4000;
    private const char Separator = '\u001f';

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Entries = new(StringComparer.Ordinal);
    private static bool _loaded;

    public static string FilePath => Path.Combine(AppPaths.DataRoot, "screenshot-text-cache.json");

    private static string KeyFor(string source, string target, string text) =>
        string.Concat(source, Separator, target, Separator, text);

    /// <summary>查一条译文；命中返回 true。</summary>
    public static bool TryGet(string source, string target, string text, out string translated)
    {
        translated = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        lock (Gate)
        {
            LoadLocked();
            return Entries.TryGetValue(KeyFor(source, target, text), out translated!) && !string.IsNullOrWhiteSpace(translated);
        }
    }

    /// <summary>记下一条译文并立刻落盘；空译文不入库。</summary>
    public static void Put(string source, string target, string text, string translated)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(translated))
        {
            return;
        }

        lock (Gate)
        {
            LoadLocked();
            var key = KeyFor(source, target, text);
            if (Entries.TryGetValue(key, out var existing) && existing == translated)
            {
                return;
            }

            Entries[key] = translated;
            if (Entries.Count > MaxEntries)
            {
                // 简单的先进先出裁掉最旧的：Dictionary 保插入顺序，直接丢前面的键。
                foreach (var stale in Entries.Keys.Take(Entries.Count - MaxEntries).ToList())
                {
                    Entries.Remove(stale);
                }
            }

            SaveLocked();
        }
    }

    private static void LoadLocked()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        try
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            var loaded = JsonSerializer.Deserialize(
                File.ReadAllText(FilePath), TranslationJsonContext.Default.DictionaryStringString);
            if (loaded is null)
            {
                return;
            }

            foreach (var pair in loaded)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    Entries[pair.Key] = pair.Value;
                }
            }
        }
        catch
        {
            // 缓存坏了就当空库，重新积累
        }
    }

    private static void SaveLocked()
    {
        try
        {
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Entries, TranslationJsonContext.Default.DictionaryStringString));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // 缓存尽力而为
        }
    }
}
