using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Suwayomi.Client.Models;

namespace Suwayomi.Client.Services.Ai;

/// <summary>
/// 通过兼容 OpenAI 的、支持视觉的对话接口翻译单页漫画。
/// 要求模型返回严格的 JSON 文本块布局（含归一化包围盒），
/// 阅读器再把它渲染成可交互的浮层。
/// </summary>
public sealed class AiTranslator
{
    private const string SystemPrompt = """
        你是一名专业的漫画本地化译者，同时是版面分析引擎。用户会给你一张漫画页面图片。
        你的任务：
        1. 定位页面中所有需要翻译的文字区域：对话气泡、旁白框、拟声词、手写标注。
        2. 把每一处原文翻译成目标语言，译文要自然、口语化，符合角色语气，不要逐字直译。

        只输出一个 JSON 对象，不要输出任何解释、前后缀或 Markdown 代码块。格式：
        {"blocks":[{"box":[x,y,w,h],"original":"原文","translated":"译文","kind":"speech","vertical":true,"confidence":0.95}]}

        字段规则：
        - box：归一化坐标，取值 0~1，原点在图片左上角；[x,y,w,h] 依次为 左、上、宽、高。box 只框住文字所在的对话框或文字块，不要框住整个分镜。
        - original：原文照抄，保留原本语言与换行（用 \n 表示换行）。
        - translated：只写译文本身，不要加引号、括号、说话人姓名或“翻译：”之类的前缀。
        - kind：speech（对话气泡）/ narration（旁白、说明框）/ sfx（拟声、拟态词）/ note（其他标注）。
        - vertical：原文为竖排（从上到下、列从右到左）时为 true。
        - confidence：0~1 的置信度。
        - 按阅读顺序排列：竖排日漫为从右到左、从上到下。
        - 已经是目标语言的文字、纯装饰性符号、页码、水印、版权信息都不要输出。
        - 页面无文字时返回 {"blocks":[]}。
        """;

    private readonly AiSettings _settings;
    private HttpClient _http = NewClient();

    public AiTranslator(AiSettings settings)
    {
        _settings = settings;
    }

    public AiSettings Settings => _settings;

    public string ModelLabel => _settings.IsBaidu
        ? "百度翻译"
        : string.IsNullOrWhiteSpace(_settings.Model) ? "未配置模型" : _settings.Model;

    private static HttpClient NewClient() => new()
    {
        Timeout = TimeSpan.FromSeconds(150)
    };

    public void UpdateSettings(AiSettings settings)
    {
        _settings.Provider = settings.Provider;
        _settings.BaseUrl = settings.BaseUrl;
        _settings.ApiKey = settings.ApiKey;
        _settings.AppId = settings.AppId;
        _settings.Model = settings.Model;
        _settings.TargetLanguage = settings.TargetLanguage;
        _settings.SourceLanguage = settings.SourceLanguage;
        _settings.Temperature = settings.Temperature;
        _settings.MaxTokens = settings.MaxTokens;
        _settings.ExtraPrompt = settings.ExtraPrompt;

        var old = Interlocked.Exchange(ref _http, NewClient());
        try
        {
            old.Dispose();
        }
        catch
        {
            // 忽略
        }
    }

    private string Endpoint
    {
        get
        {
            var baseUrl = (_settings.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (baseUrl.Length == 0)
            {
                throw new AiTranslationException("尚未填写 API 地址，请前往「设置 → AI 翻译」配置。");
            }

            return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/chat/completions";
        }
    }

    // ------------------------------------------------------------------ 公开 API

    /// <summary>设置页使用的轻量校验。</summary>
    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        if (_settings.IsBaidu)
        {
            return await BaiduTranslator.TestAsync(_settings, ct).ConfigureAwait(false);
        }

        var body = new Dictionary<string, object?>
        {
            ["model"] = RequireModel(),
            // 24 个 token 对推理模型不够：思维链一占就把额度吃光，content 会是空的。
            ["max_tokens"] = 256,
            ["temperature"] = 0,
            ["messages"] = new object[]
            {
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = "只回复两个字：可用" }
            }
        };

        var sw = Stopwatch.StartNew();
        // 连通性测试只要一句话，绝不能开 JSON 模式：DeepSeek 这类接口要求开了
        // json_object 时提示词里必须出现 "json" 字样，否则直接 400，拿一句寒暄去测
        // 就会把「配置正确」误判成「连接失败」。
        var json = await SendAsync(body, ct, jsonMode: false).ConfigureAwait(false);
        sw.Stop();
        var text = ExtractContent(json);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new AiTranslationException("连接成功，但模型没有返回内容。请确认模型名称是否正确。");
        }

        return $"连接成功 · {_settings.Model} · {sw.ElapsedMilliseconds} ms";
    }

    /// <summary>
    /// 单页视觉翻译。<paramref name="targetLanguage"/> 用于右键菜单「重新翻译为…」：
    /// 只覆盖这一次请求的目标语言，不改动用户保存的设置。
    /// </summary>
    public async Task<PageTranslation> TranslateAsync(
        byte[] imageBytes,
        int pageIndex,
        int width = 0,
        int height = 0,
        CancellationToken ct = default,
        string? targetLanguage = null,
        string? sourceLanguage = null)
    {
        // 百度翻译只吃文本、读不了图：没有本地 OCR 就没有原文可翻，直接说清楚，
        // 免得用户以为是网络或密钥的问题。
        if (_settings.IsBaidu)
        {
            throw new AiTranslationException(
                "百度翻译不能读图。请先在「设置 → AI 翻译」勾选「本地 OCR 预识别」，让本地模型先认出文字再交给百度翻译。");
        }

        var target = ResolveTarget(targetLanguage);
        if (imageBytes is null || imageBytes.Length == 0)
        {
            throw new AiTranslationException("页面图片为空，无法翻译。");
        }

        var model = RequireModel();
        var mime = SniffMime(imageBytes);
        var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(imageBytes)}";

        var userText = new StringBuilder();
        userText.Append("目标语言：").Append(target).Append("。\n");
        var source = ResolveSource(sourceLanguage);
        userText.Append("原文语言：")
            .Append(string.IsNullOrWhiteSpace(source) || source == "auto" ? "自动识别" : source)
            .Append("。\n");
        if (width > 0 && height > 0)
        {
            userText.Append("图片尺寸：").Append(width).Append(" × ").Append(height).Append(" 像素。\n");
        }

        if (!string.IsNullOrWhiteSpace(_settings.ExtraPrompt))
        {
            userText.Append("额外要求：").Append(_settings.ExtraPrompt.Trim()).Append('\n');
        }

        userText.Append("请分析这张漫画页面并按约定格式返回 JSON。");

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["temperature"] = _settings.Temperature,
            ["max_tokens"] = _settings.MaxTokens <= 0 ? 3000 : _settings.MaxTokens,
            ["messages"] = new object[]
            {
                new Dictionary<string, object?> { ["role"] = "system", ["content"] = SystemPrompt },
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = new object[]
                    {
                        new Dictionary<string, object?> { ["type"] = "text", ["text"] = userText.ToString() },
                        new Dictionary<string, object?>
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new Dictionary<string, object?> { ["url"] = dataUrl }
                        }
                    }
                }
            }
        };

        var sw = Stopwatch.StartNew();
        var json = await SendAsync(body, ct).ConfigureAwait(false);
        sw.Stop();

        var content = ExtractContent(json);
        var translation = ParseBlocks(content);
        translation.PageIndex = pageIndex;
        translation.Model = model;
        translation.SourceLanguage = string.IsNullOrWhiteSpace(source) ? "auto" : source;
        translation.TargetLanguage = target;
        translation.ElapsedMs = sw.ElapsedMilliseconds;
        return translation;
    }

    /// <summary>当次请求认定的原文语言：调用方指定的优先，否则用设置里的。</summary>
    private string ResolveSource(string? sourceLanguage)
    {
        var value = string.IsNullOrWhiteSpace(sourceLanguage) ? _settings.SourceLanguage : sourceLanguage;
        // 菜单里的「自动识别」是一个给人看的标签，走到这里要变成模型能理解的 auto。
        return string.IsNullOrWhiteSpace(value) || value == "自动识别" ? "auto" : value;
    }

    /// <summary>当次请求要用哪个目标语言：调用方指定的优先，否则用设置里的。</summary>
    private string ResolveTarget(string? targetLanguage) =>
        string.IsNullOrWhiteSpace(targetLanguage)
            ? (string.IsNullOrWhiteSpace(_settings.TargetLanguage) ? "简体中文" : _settings.TargetLanguage)
            : targetLanguage;

    private const string TextPrompt = """
        你是一名专业的漫画本地化译者。用户会给你一个 JSON 数组，元素是按阅读顺序排列的
        漫画对白原文（来自离线 OCR 识别，可能带少量识别误差，请结合上下文合理修正）。
        请把它们逐条翻译成目标语言：自然、口语化、符合角色语气，不要逐字直译。

        只输出一个 JSON 对象，不要输出解释或 Markdown 代码块。格式：
        {"items":[{"i":0,"t":"译文"}]}

        规则：
        - items 的数量必须与输入数组完全一致，i 就是输入下标。
        - t 只写译文本身，不要加引号、括号、说话人姓名或“翻译：”之类的前缀。
        - 遇到纯拟声词或无法理解的噪声，照原文语气给出简短译法。
        - 已经是目标语言的条目原样返回。
        """;

    /// <summary>逐条并发翻译时同时在跑的请求数上限。</summary>
    private const int MaxConcurrentTextRequests = 4;

    /// <summary>
    /// 一次调用翻译多行 OCR 文本。保持输入顺序，方便调用方把结果映射回识别出的文本框。
    /// </summary>
    public async Task<IReadOnlyList<string>> TranslateTextsAsync(
        IReadOnlyList<string> texts,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken ct = default)
    {
        if (texts.Count == 0)
        {
            return Array.Empty<string>();
        }

        // 逐条并发：每行单独发一次请求。整页数组有时会漏行、错行，逐条更稳；
        // 并发上限放小，避免一口气打满接口的速率限制。
        if (_settings.ConcurrentTextTranslation)
        {
            var results = new string[texts.Count];
            using var gate = new SemaphoreSlim(MaxConcurrentTextRequests);
            var tasks = new Task[texts.Count];
            for (var i = 0; i < texts.Count; i++)
            {
                tasks[i] = TranslateOneAsync(i);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return results;

            async Task TranslateOneAsync(int index)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // 百度是表单一句话协议，按它自己的批量接口发一条；其余模型走最朴素的
                    // 「一条 user 消息 + 只要译文」格式，单条请求不需要 JSON 包裹，模型也更听话。
                    results[index] = _settings.IsBaidu
                        ? (await TranslateBatchAsync([texts[index]], sourceLanguage, targetLanguage, ct)
                            .ConfigureAwait(false))[0]
                        : await TranslateSingleAsync(texts[index], targetLanguage, ct).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }
        }

        return await TranslateBatchAsync(texts, sourceLanguage, targetLanguage, ct).ConfigureAwait(false);
    }

    /// <summary>一次请求翻整组文本（单请求模式，也是并发模式每次调用真正干活的地方）。</summary>
    private async Task<IReadOnlyList<string>> TranslateBatchAsync(
        IReadOnlyList<string> texts,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken ct)
    {
        // 百度翻译走自己的表单 + MD5 签名协议，和 OpenAI 兼容接口不是一回事。
        if (_settings.IsBaidu)
        {
            return await BaiduTranslator
                .TranslateTextsAsync(_settings, texts, sourceLanguage, targetLanguage, ct)
                .ConfigureAwait(false);
        }

        var model = RequireModel();

        var userText = new StringBuilder();
        userText.Append("目标语言：").Append(string.IsNullOrWhiteSpace(targetLanguage) ? "简体中文" : targetLanguage).Append("。\n");
        //userText.Append("原文语言：")
        //    .Append(string.IsNullOrWhiteSpace(sourceLanguage) || sourceLanguage == "auto" ? "自动识别" : sourceLanguage)
        //    .Append("。\n");
        if (!string.IsNullOrWhiteSpace(_settings.ExtraPrompt))
        {
            userText.Append("额外要求：").Append(_settings.ExtraPrompt.Trim()).Append('\n');
        }

        userText.Append("待翻译数组（共 ").Append(texts.Count).Append(" 条）：\n");
        userText.Append(JsonSerializer.Serialize(texts, TranslationJson.Options));

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                // 这段系统提示必须带上：它既说明怎么翻，也含 "JSON" 字样——
                // 少了它 DeepSeek 这类接口会因为 response_format=json_object 直接 400。
                new Dictionary<string, object?> { ["role"] = "system", ["content"] = TextPrompt },
                new Dictionary<string, object?> { ["role"] = "user", ["content"] = userText.ToString() }
            }
        };

        var json = await SendAsync(body, ct).ConfigureAwait(false);
        return ParseItems(ExtractContent(json), texts);
    }

    /// <summary>
    /// 并发逐条模式下的一次单句翻译：只发一条 user 消息，要模型直接吐译文
    /// （不发 JSON 数组、不带 system 提示），和整页批量那句 prompt 是两条路。
    /// </summary>
    private async Task<string> TranslateSingleAsync(string text, string targetLanguage, CancellationToken ct)
    {
        var model = RequireModel();
        var target = string.IsNullOrWhiteSpace(targetLanguage) ? "简体中文" : targetLanguage.Trim();

        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = $"将以下文本翻译为{target}，注意只需要输出翻译后的结果，不要额外解释： \n\n{text}"
                }
            }
        };

        // 单句请求不需要 response_format=json_object，模型只回一段纯文本。
        var json = await SendAsync(body, ct, jsonMode: false).ConfigureAwait(false);
        var reply = ExtractContent(json).Trim();
        return reply.Length == 0 ? text : reply;
    }

    private static IReadOnlyList<string> ParseItems(string content, IReadOnlyList<string> originals)
    {
        var result = new string[originals.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = originals[i];
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            return result;
        }

        var text = content.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstBreak = text.IndexOf('\n');
            if (firstBreak >= 0)
            {
                text = text[(firstBreak + 1)..];
            }

            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence > 0)
            {
                text = text[..lastFence];
            }
        }

        var start = text.IndexOf('{');
        var arrayStart = text.IndexOf('[');
        if (start < 0 || (arrayStart >= 0 && arrayStart < start))
        {
            return ParseItemArray(text, result);
        }

        var end = text.LastIndexOf('}');
        if (end <= start)
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var index = item.TryGetProperty("i", out var iEl) && iEl.TryGetInt32(out var parsed)
                    ? parsed
                    : -1;
                var translated = item.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;
                if (index >= 0 && index < result.Length && !string.IsNullOrWhiteSpace(translated))
                {
                    result[index] = translated.Trim();
                }
            }
        }
        catch (JsonException)
        {
            return ParseItemArray(text, result);
        }

        return result;
    }

    private static IReadOnlyList<string> ParseItemArray(string text, string[] result)
    {
        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start < 0 || end <= start)
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            var i = 0;
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (i >= result.Length)
                {
                    break;
                }

                if (element.ValueKind == JsonValueKind.String)
                {
                    var value = element.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        result[i] = value.Trim();
                    }
                }

                i++;
            }
        }
        catch (JsonException)
        {
            // 忽略：保留原文
        }

        return result;
    }

    private string RequireModel()
    {
        if (string.IsNullOrWhiteSpace(_settings.Model))
        {
            throw new AiTranslationException("尚未选择模型，请前往「设置 → AI 翻译」配置。");
        }

        return _settings.Model.Trim();
    }

    // ------------------------------------------------------------------ 传输层

    private async Task<string> SendAsync(Dictionary<string, object?> body, CancellationToken ct, bool jsonMode = true)
    {
        var url = Endpoint;
        var payload = JsonSerializer.Serialize(body);
        var attempt = 0;
        var useJsonMode = jsonMode;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var outgoing = body;
            if (useJsonMode)
            {
                outgoing = new Dictionary<string, object?>(body)
                {
                    ["response_format"] = new Dictionary<string, object?> { ["type"] = "json_object" }
                };
                payload = JsonSerializer.Serialize(outgoing);
            }

            HttpResponseMessage response;
            string text;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                if (!string.IsNullOrWhiteSpace(_settings.ApiKey))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey.Trim());
                }

                response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false);
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AiTranslationException("请求超时。视觉模型的响应通常需要 10–40 秒，请稍后重试或更换模型。");
            }
            catch (HttpRequestException ex)
            {
                throw new AiTranslationException($"无法连接 AI 服务：{ex.Message}");
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    return text;
                }

                var status = (int)response.StatusCode;

                // 有些网关不认识 response_format：去掉它再重试一次。
                if (status == 400 && useJsonMode &&
                    (text.Contains("response_format", StringComparison.OrdinalIgnoreCase) ||
                     text.Contains("json_object", StringComparison.OrdinalIgnoreCase)))
                {
                    useJsonMode = false;
                    continue;
                }

                if ((response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500) && attempt < 2)
                {
                    attempt++;
                    await Task.Delay(TimeSpan.FromSeconds(1.5 * attempt), ct).ConfigureAwait(false);
                    continue;
                }

                throw new AiTranslationException(DescribeError(status, text));
            }
        }
    }

    private static string DescribeError(int status, string body)
    {
        var detail = TryReadError(body);
        return status switch
        {
            401 or 403 => $"API Key 无效或没有权限（{status}）。{detail}",
            404 => $"接口地址或模型不存在（404）。请检查 Base URL 是否需要带 /v1，以及模型名是否正确。{detail}",
            413 => $"图片太大（413）。请降低页面分辨率后重试。{detail}",
            429 => $"请求过于频繁或额度不足（429）。{detail}",
            400 => $"请求被拒绝（400）。常见原因：该模型不支持图像输入，或参数不被接受。{detail}",
            _ when status >= 500 => $"AI 服务暂时不可用（{status}）。{detail}",
            _ => $"AI 服务返回错误（{status}）。{detail}"
        };
    }

    private static string TryReadError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString() ?? string.Empty;
                }

                if (error.TryGetProperty("message", out var message))
                {
                    var text = message.GetString() ?? string.Empty;
                    return text.Length > 300 ? text[..300] : text;
                }
            }
        }
        catch
        {
            // 继续往下走
        }

        var trimmed = body.Trim();
        return trimmed.Length > 200 ? trimmed[..200] : trimmed;
    }

    private static string ExtractContent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new AiTranslationException("AI 返回结果缺少 choices 字段。");
        }

        var choice = choices[0];
        if (!choice.TryGetProperty("message", out var message))
        {
            throw new AiTranslationException("AI 返回结果缺少 message 字段。");
        }

        if (!message.TryGetProperty("content", out var content) ||
            (content.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(content.GetString())))
        {
            // 推理模型（deepseek-reasoner 之类）在思维链还没写完时 content 是空的，
            // 真正的输出在 reasoning_content 里。连通性测试只要确认模型活着，
            // 这里退一步认它也算成功，否则会把正确的配置误判成失败。
            if (message.TryGetProperty("reasoning_content", out var reasoning) &&
                reasoning.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(reasoning.GetString()))
            {
                return reasoning.GetString()!;
            }

            throw new AiTranslationException("AI 没有返回任何文本内容。");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
        }

        if (content.ValueKind == JsonValueKind.Array)
        {
            var builder = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    builder.Append(t.GetString());
                }
            }

            return builder.ToString();
        }

        return string.Empty;
    }

    // ------------------------------------------------------------------ 解析

    private static PageTranslation ParseBlocks(string content)
    {
        var result = new PageTranslation();
        if (string.IsNullOrWhiteSpace(content))
        {
            return result;
        }

        var json = ExtractJsonPayload(content);
        if (json is null)
        {
            throw new AiTranslationException("AI 的回复不是有效的 JSON，无法解析版面数据。可尝试重试或更换模型。");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new AiTranslationException("AI 返回的 JSON 结构有误，无法解析。");
        }

        using (doc)
        {
            JsonElement blocks;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                blocks = doc.RootElement;
            }
            else if (doc.RootElement.TryGetProperty("blocks", out var b) && b.ValueKind == JsonValueKind.Array)
            {
                blocks = b;
            }
            else
            {
                return result;
            }

            foreach (var item in blocks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var translated = ReadString(item, "translated") ?? ReadString(item, "translation") ?? ReadString(item, "text");
                if (string.IsNullOrWhiteSpace(translated))
                {
                    continue;
                }

                var (x, y, w, h) = ReadBox(item);
                result.Blocks.Add(new TranslationBlock
                {
                    X = x,
                    Y = y,
                    W = w,
                    H = h,
                    Original = (ReadString(item, "original") ?? string.Empty).Replace("\\n", "\n"),
                    Translated = translated.Replace("\\n", "\n"),
                    Kind = NormalizeKind(ReadString(item, "kind")),
                    Vertical = ReadBool(item, "vertical"),
                    Confidence = ReadDouble(item, "confidence", 0.9)
                });
            }
        }

        result.Blocks.Sort((a, b) => a.Y != b.Y && Math.Abs(a.Y - b.Y) > 0.03 ? a.Y.CompareTo(b.Y) : b.X.CompareTo(a.X));
        return result;
    }

    private static string NormalizeKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "speech" or "dialogue" or "bubble" or "对话" => "speech",
        "narration" or "caption" or "旁白" => "narration",
        "sfx" or "sound" or "onomatopoeia" or "拟声" => "sfx",
        "note" or "annotation" or "标注" => "note",
        _ => "speech"
    };

    private static (double X, double Y, double W, double H) ReadBox(JsonElement item)
    {
        double x = 0, y = 0, w = 0, h = 0;
        var found = false;

        if (item.TryGetProperty("box", out var box))
        {
            if (box.ValueKind == JsonValueKind.Array && box.GetArrayLength() >= 4)
            {
                var values = box.EnumerateArray().Select(ToDouble).ToArray();
                x = values[0];
                y = values[1];
                w = values[2];
                h = values[3];
                found = true;
            }
            else if (box.ValueKind == JsonValueKind.Object)
            {
                x = ReadDouble(box, "x", 0);
                y = ReadDouble(box, "y", 0);
                w = ReadDouble(box, "w", ReadDouble(box, "width", 0));
                h = ReadDouble(box, "h", ReadDouble(box, "height", 0));
                found = true;
            }
        }

        if (!found)
        {
            x = ReadDouble(item, "x", 0);
            y = ReadDouble(item, "y", 0);
            w = ReadDouble(item, "w", ReadDouble(item, "width", 0));
            h = ReadDouble(item, "h", ReadDouble(item, "height", 0));
        }

        // 模型偶尔会用像素或 0-1000 的刻度作答；这里做防御性归一化。
        var max = Math.Max(Math.Max(x, y), Math.Max(x + w, y + h));
        if (max > 1.05)
        {
            var scale = max > 2 ? 1000.0 : 1.0;
            x /= scale;
            y /= scale;
            w /= scale;
            h /= scale;
        }

        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        w = Math.Clamp(w, 0.01, 1 - x);
        h = Math.Clamp(h, 0.01, 1 - y);
        return (x, y, w, h);
    }

    private static double ToDouble(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number => element.GetDouble(),
        JsonValueKind.String when double.TryParse(element.GetString(), out var d) => d,
        _ => 0
    };

    private static double ReadDouble(JsonElement node, string name, double fallback)
    {
        if (!node.TryGetProperty(name, out var value))
        {
            return fallback;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), out var d) => d,
            _ => fallback
        };
    }

    private static bool ReadBool(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ReadString(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ExtractJsonPayload(string content)
    {
        var text = content.Trim();

        // 去掉 ```json 围栏。
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0)
            {
                text = text[(firstNewline + 1)..];
            }

            var fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0)
            {
                text = text[..fence];
            }

            text = text.Trim();
        }

        var start = text.IndexOfAny(['{', '[']);
        if (start < 0)
        {
            return null;
        }

        var end = text.LastIndexOfAny(['}', ']']);
        if (end <= start)
        {
            return null;
        }

        return text[start..(end + 1)];
    }

    private static string SniffMime(byte[] bytes)
    {
        if (bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50)
        {
            return "image/png";
        }

        if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            return "image/jpeg";
        }

        if (bytes.Length > 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[8] == 0x57 && bytes[9] == 0x45)
        {
            return "image/webp";
        }

        return "image/jpeg";
    }
}

public sealed class AiTranslationException : Exception
{
    public AiTranslationException(string message) : base(message)
    {
    }
}
