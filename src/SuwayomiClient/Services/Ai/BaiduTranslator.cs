using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Suwayomi.Client.Models;

namespace Suwayomi.Client.Services.Ai;

/// <summary>
/// 百度翻译开放平台（通用文本翻译 API）。
///
/// 它和其余提供方不一样：只吃文本、不吃图片，所以必须配合本地 OCR——
/// 先把画面里的文字认出来，再把文字逐条交给它翻。签名走
/// MD5(appid + q + salt + 密钥)，请求体是表单而不是 JSON。
/// </summary>
public static class BaiduTranslator
{
    public const string DefaultEndpoint = "https://fanyi-api.baidu.com/api/trans/vip/translate";

    /// <summary>百度对单次请求的原文有 6000 字节上限，这里留一点余量。</summary>
    private const int MaxQueryBytes = 5600;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    /// <summary>
    /// 批量翻译。返回顺序与 <paramref name="texts"/> 一一对应，翻不出来的位置保留原文。
    /// </summary>
    public static async Task<IReadOnlyList<string>> TranslateTextsAsync(
        AiSettings settings,
        IReadOnlyList<string> texts,
        string? sourceLanguage,
        string? targetLanguage,
        CancellationToken ct = default)
    {
        if (texts.Count == 0)
        {
            return Array.Empty<string>();
        }

        var from = ToBaiduCode(sourceLanguage, "auto");
        var to = ToBaiduCode(targetLanguage, "zh");

        var result = new string[texts.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = texts[i];
        }

        foreach (var chunk in Chunk(texts))
        {
            ct.ThrowIfCancellationRequested();

            // 百度用换行分隔批量文本，所以句子里的换行要先压平，否则条数就对不上了。
            var lines = chunk
                .Select(index => Flatten(texts[index]))
                .ToList();

            var translated = await SendAsync(settings, string.Join("\n", lines), from, to, ct)
                .ConfigureAwait(false);

            if (translated.Count == lines.Count)
            {
                for (var k = 0; k < chunk.Count; k++)
                {
                    if (!string.IsNullOrWhiteSpace(translated[k]))
                    {
                        result[chunk[k]] = translated[k];
                    }
                }

                continue;
            }

            // 百度偶尔会把空行并掉，条数对不上就退回逐条请求，保证顺序不乱。
            for (var k = 0; k < chunk.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                var single = await SendAsync(settings, lines[k], from, to, ct).ConfigureAwait(false);
                if (single.Count > 0 && !string.IsNullOrWhiteSpace(single[0]))
                {
                    result[chunk[k]] = single[0];
                }
            }
        }

        return result;
    }

    /// <summary>设置页「测试模型连通性」用：翻一句最短的话确认 AppID / 密钥 / 签名都对。</summary>
    public static async Task<string> TestAsync(AiSettings settings, CancellationToken ct = default)
    {
        var target = string.IsNullOrWhiteSpace(settings.TargetLanguage) ? "简体中文" : settings.TargetLanguage;
        var probe = target is "English" or "英语" ? "你好" : "こんにちは";
        var to = ToBaiduCode(target, "zh");

        var started = DateTime.UtcNow;
        var result = await SendAsync(settings, probe, "auto", to, ct).ConfigureAwait(false);
        var elapsed = (int)(DateTime.UtcNow - started).TotalMilliseconds;

        if (result.Count == 0 || string.IsNullOrWhiteSpace(result[0]))
        {
            throw new AiTranslationException("连接成功，但百度翻译没有返回译文。请确认语言方向是否受支持。");
        }

        return $"连接成功 · 百度翻译 · {result[0]} · {elapsed} ms";
    }

    // ------------------------------------------------------------------ 传输层

    private static async Task<IReadOnlyList<string>> SendAsync(
        AiSettings settings,
        string query,
        string from,
        string to,
        CancellationToken ct)
    {
        var appId = (settings.AppId ?? string.Empty).Trim();
        var secret = (settings.ApiKey ?? string.Empty).Trim();
        if (appId.Length == 0 || secret.Length == 0)
        {
            throw new AiTranslationException("百度翻译需要 AppID 与密钥：请前往「设置 → AI 翻译」填写。");
        }

        var endpoint = string.IsNullOrWhiteSpace(settings.BaseUrl) ? DefaultEndpoint : settings.BaseUrl.Trim();
        var salt = Random.Shared.Next(100000, 999999).ToString(CultureInfo.InvariantCulture);
        var sign = Md5(appId + query + salt + secret);

        using var form = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("q", query),
            new KeyValuePair<string, string>("from", from),
            new KeyValuePair<string, string>("to", to),
            new KeyValuePair<string, string>("appid", appId),
            new KeyValuePair<string, string>("salt", salt),
            new KeyValuePair<string, string>("sign", sign)
        ]);

        HttpResponseMessage response;
        string text;
        try
        {
            response = await Http.PostAsync(endpoint, form, ct).ConfigureAwait(false);
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiTranslationException("请求百度翻译超时，请稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new AiTranslationException($"无法连接百度翻译：{ex.Message}");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new AiTranslationException($"百度翻译返回 HTTP {(int)response.StatusCode}。{Trim(text)}");
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text);
            }
            catch (JsonException)
            {
                throw new AiTranslationException($"百度翻译返回了无法解析的内容：{Trim(text)}");
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (root.TryGetProperty("error_code", out var code) &&
                    code.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(code.GetString()))
                {
                    var message = root.TryGetProperty("error_msg", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()
                        : null;
                    throw new AiTranslationException(DescribeError(code.GetString()!, message));
                }

                if (!root.TryGetProperty("trans_result", out var items) || items.ValueKind != JsonValueKind.Array)
                {
                    return Array.Empty<string>();
                }

                var list = new List<string>(items.GetArrayLength());
                foreach (var item in items.EnumerateArray())
                {
                    list.Add(item.TryGetProperty("dst", out var dst) && dst.ValueKind == JsonValueKind.String
                        ? dst.GetString() ?? string.Empty
                        : string.Empty);
                }

                return list;
            }
        }
    }

    private static string DescribeError(string code, string? message)
    {
        var head = code switch
        {
            "52001" => "请求超时，请重试",
            "52002" => "百度翻译系统错误，请重试",
            "52003" or "54003" => "未授权用户、或 AppID 与密钥不匹配",
            "54000" => "必填参数为空",
            "54001" => "签名错误：AppID 或密钥填写有误",
            "54004" => "账户余额不足",
            "54005" => "长文本请求过于频繁，请稍后再试",
            "58000" => "客户端 IP 非法：需要在百度控制台放行当前 IP",
            "58001" => "语言方向不受支持",
            "58002" => "服务当前已关闭",
            _ => "百度翻译返回错误"
        };

        var detail = string.IsNullOrWhiteSpace(message) ? string.Empty : $"（{message.Trim()}）";
        return $"{head} [错误码 {code}]{detail}";
    }

    /// <summary>把界面上的语言名换成百度认的代码。</summary>
    public static string ToBaiduCode(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        return value.Trim() switch
        {
            "auto" or "自动识别" => "auto",
            "简体中文" or "中文" or "zh" or "zh-Hans" => "zh",
            "繁體中文" or "繁体中文" or "cht" or "zh-Hant" => "cht",
            "English" or "英语" or "en" => "en",
            "日本語" or "日语" or "ja" or "jp" => "jp",
            "한국어" or "韩语" or "ko" or "kor" => "kor",
            var other => other
        };
    }

    private static IEnumerable<List<int>> Chunk(IReadOnlyList<string> texts)
    {
        var current = new List<int>();
        var bytes = 0;

        for (var i = 0; i < texts.Count; i++)
        {
            var size = Encoding.UTF8.GetByteCount(texts[i]) + 1;
            if (current.Count > 0 && bytes + size > MaxQueryBytes)
            {
                yield return current;
                current = new List<int>();
                bytes = 0;
            }

            current.Add(i);
            bytes += size;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }

    private static string Flatten(string text) =>
        text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string Md5(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Trim(string text)
    {
        var value = (text ?? string.Empty).Trim();
        return value.Length > 200 ? value[..200] : value;
    }
}
