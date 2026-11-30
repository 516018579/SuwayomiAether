using System.Collections.Concurrent;
using System.Text;
using TinyPinyin;

namespace Suwayomi.Client.Services;

/// <summary>
/// 图源名称的拼音检索，让中文标题的图源也能用拉丁字母打出来找到——比如打「mhg」或「manhua」
/// 找到「漫画柜」。只能输中文的过滤框在拉丁键盘上毫无用处，而这个服务器的图源大多是中文的。
///
/// 这里合并两个来源，因为单靠任何一个都不正确：
///  * TinyPinyin 认识繁体字（嗶哩漫畫 → BLMH）和完整音节，但它总只取一种读音，
///    于是「漫画柜」出来的是 MHJ（柜子）而不是 MHG。
///  * 下面的 GB2312 表按字符收录时所处的读音排序，能得到「漫画柜」→ MHG，
///    但它只覆盖 3755 个简体一级字。
/// 只要关键词命中任意一套，名称就算匹配，因此两种拼法都能找到该图源。
/// </summary>
public static class Pinyin
{
    // GB2312 一级字按拼音排序：A..Z，但不含 I、U、V。
    private const string Letters = "ABCDEFGHJKLMNOPQRSTWXYZ";

    /// <summary>每个字母区间首字在 GB2312 一级字中的下标。</summary>
    private static readonly int[] Starts =
    [
        1, 42, 220, 453, 637, 659, 784, 939, 1120, 1415, 1515, 1763,
        1914, 1995, 2003, 2125, 2282, 2341, 2627, 2783, 2903, 3126, 3432,
    ];

    private static readonly ConcurrentDictionary<string, string> InitialsCache = new();

    private static readonly ConcurrentDictionary<string, string> SyllablesCache = new();

    private static readonly Encoding Gb = CreateEncoding();

    private static Encoding CreateEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936);
    }

    /// <summary>
    /// <paramref name="text"/> 的所有拉丁拼写，用 '|' 连接：包括 TinyPinyin 的
    /// 首字母和完整音节，再加上 GB2312 首字母。纯拉丁文本时返回空字符串。
    /// </summary>
    private static string FormsOf(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var initials = InitialsCache.GetOrAdd(text, static value =>
        {
            var tiny = SafeInitials(value);
            var gb = Gb2312Initials(value);
            if (tiny.Length == 0)
            {
                return gb;
            }

            return gb.Length == 0 || string.Equals(tiny, gb, StringComparison.Ordinal)
                ? tiny
                : tiny + "|" + gb;
        });

        var syllables = SyllablesCache.GetOrAdd(text, static value => SafeSyllables(value));

        if (syllables.Length == 0)
        {
            return initials;
        }

        return initials.Length == 0 ? syllables : initials + "|" + syllables;
    }

    private static string SafeInitials(string text)
    {
        try
        {
            return PinyinHelper.GetPinyinInitials(text);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string SafeSyllables(string text)
    {
        try
        {
            return PinyinHelper.GetPinyin(text, string.Empty);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>当关键词是一段拉丁字母、且拼出了 <paramref name="text"/> 的一部分时为 true。</summary>
    public static bool Matches(string text, string needle)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle))
        {
            return false;
        }

        foreach (var c in needle)
        {
            if (!char.IsAsciiLetter(c) && !char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        var forms = FormsOf(text);
        if (forms.Length == 0)
        {
            return false;
        }

        foreach (var form in forms.Split('|'))
        {
            if (form.Length != 0 && form.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><paramref name="text"/> 中汉字的拉丁首字母，尽力而为。</summary>
    public static string InitialsOf(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var forms = FormsOf(text);
        if (forms.Length == 0)
        {
            return string.Empty;
        }

        var first = forms.Split('|')[0];
        return first;
    }

    // ---------------------------------------------------------------- GB2312 回退方案

    private static string Gb2312Initials(string text)
    {
        var buffer = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var initial = Gb2312Initial(c);
            if (initial != '\0')
            {
                buffer.Append(initial);
            }
        }

        return buffer.ToString();
    }

    private static char Gb2312Initial(char c)
    {
        if (c < 0x4E00 || c > 0x9FA5)
        {
            return '\0';
        }

        int index;
        try
        {
            var bytes = Gb.GetBytes([c]);
            if (bytes.Length != 2)
            {
                return '\0';
            }

            index = ((bytes[0] - 0xB0) * 94) + (bytes[1] - 0xA1);
        }
        catch (Exception)
        {
            return '\0';
        }

        // 只用一级字；二级字按部首排序，不含任何拼音信息。
        if (index < 0 || index >= 3755)
        {
            return '\0';
        }

        var lo = 0;
        var hi = Starts.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Starts[mid] <= index)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return Letters[lo];
    }
}
