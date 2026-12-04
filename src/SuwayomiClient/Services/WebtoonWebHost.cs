using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.Services;

/// <summary>网页渲染里的一页：原始图片地址与（尽量）已知的宽高比。</summary>
public sealed record WebtoonWebPage(string Source, double Aspect);

/// <summary>一次渲染的完整文档：当前话的全部页面，以及页面底色。</summary>
public sealed record WebtoonWebDocument(IReadOnlyList<WebtoonWebPage> Pages, string Background);

/// <summary>
/// 网页里一个翻译气泡的最小表示：归一化矩形（0..1，原点在页面左上角）、原文、译文、类型。
/// 用单字母属性名＋驼峰序列化，几百个气泡塞进 HTML 时体积小得多。
/// </summary>
public sealed record WebtoonWebBlock(double X, double Y, double W, double H, string O, string T, string K, int I = -1);

/// <summary>
/// 给内嵌 WebView 用的极简 HTTP 服务：只监听回环地址，
/// 提供图片列表页面与逐页图片字节。
///
/// 为什么不用 HttpListener：它需要预先注册 URL 前缀（Windows 上要管理员权限或 netsh 授权），
/// 而 TcpListener 监听回环上的随机端口没有任何权限要求。WebView 只认 http(s) 地址，
/// 内联 HTML 或 file:// 都拿不到我们的图片，因此这个小服务是必要的中转。
/// </summary>
public sealed class WebtoonWebHost : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private WebtoonWebDocument? _document;
    private string? _html;

    // 每次换文档自增：图片地址 /p/{i} 本身不含章节信息，浏览器会把 10 分钟内的
    // 上一话第 i 页当成这一话的第 i 页直接从缓存里拿出来，切章后画面就停在旧话。
    // 把这个代号加进图片 URL 的查询串，换章即换缓存键。
    private long _generation;
    private Task? _loop;
    private int _port;

    /// <summary>
    /// 按文档索引存的气泡表。网页窗口只会保留视口附近的十几页节点，滚过去再滚回来
    /// 时页面会被重建，所以译文不能只写在节点上：这里存一份，建节点时再贴回去。
    /// 数组按需增长，只有 UI 线程写、HTTP 线程读，单个槽位是引用赋值，读到的总是完整的一页。
    /// </summary>
    private volatile WebtoonWebBlock[][] _translations = Array.Empty<WebtoonWebBlock[]>();

    /// <summary>翻译层外观：开关、原文、气泡不透明度与字号倍率。首次排版时直接写进 HTML。</summary>
    private bool _translationVisible = true;
    private bool _translationOriginal;
    private double _translationOpacity = 0.94;
    private double _translationScale = 1.0;

    /// <summary>浅色主题：轨道与浮动按钮组的取色要跟着翻过来，<c>body</c> 上挂 dark/light 类。</summary>
    private bool _dark = true;

    /// <summary>底部进度条与右下角按钮组的状态：当前页、总页数、哪些页已缓存、导航按钮可用性。</summary>
    private int _trackIndex;
    private int _trackCount;
    private IReadOnlyList<bool> _trackCached = Array.Empty<bool>();
    private bool _trackCanPrev;
    private bool _trackCanNext;

    /// <summary>当前要在网页底部显示的状态提示；空串表示不显示。</summary>
    private volatile string _statusText = string.Empty;

    // 收藏状态由宿主推来：网页只负责画那一颗心，点下去只把动作发回宿主。
    private bool _favoriteOn;
    private bool _favoriteVisible = true;

    // 超分开关与挡位：网页模式拿不到原生那组浮动按钮，改由页面自绘第三组、把点击发回宿主。
    private bool _superResolution;
    private string _superResolutionTier = SuperResolution.TierAuto;
    private double _imageWidthPercent = 100;
    private volatile bool _statusSpinner;

    /// <summary>右键菜单「重新翻译 → 用其他模型重译」的候选：只存 Id 与显示名，动作回宿主再解析配置。</summary>
    private IReadOnlyList<(string Id, string Name)> _modelChoices = Array.Empty<(string, string)>();

    /// <summary>当前使用的模型配置 Id：网页据此把当前模型从候选里滤掉。</summary>
    private string _activeModelId = string.Empty;

    public WebtoonWebHost()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
    }

    /// <summary>服务已经起来（端口已分配）。</summary>
    public bool IsRunning => _loop is not null;

    /// <summary>根地址，带结尾斜杠，后面可以接 <c>#p=索引</c> 直接定位到某一页。</summary>
    public string BaseUrl => $"http://127.0.0.1:{_port}/";
    /// <summary>换一份文档（切章、重新取图之后调用）。下一次请求就会用新的页面列表。</summary>
    public void SetDocument(WebtoonWebDocument document)
    {
        _document = document;
        _html = null;
        _generation++;

        // 换文档就是换一批页：旧文档的气泡绝不能按索引贴到新文档的页上。
        _translations = Array.Empty<WebtoonWebBlock[]>();
    }

    /// <summary>
    /// 当前文档代号：每次换文档自增。网页脚本把它带在每条消息里，宿主据此丢弃
    /// 切换瞬间旧文档排队的滚动回报——那些索引属于上一份页表，套到新条带上
    /// 会被 clamp 到末尾，底部轨道的高亮就跳到最后一格。
    /// </summary>
    public long DocumentGeneration => _generation;

    /// <summary>当前文档里的页数：网页渲染据此判断条带里还有没有未接到末尾的页面。</summary>
    public int DocumentPageCount => _document?.Pages.Count ?? 0;

    /// <summary>
    /// 记下某一页的气泡，供 HTML 排版时直接使用。网页已经打开时由宿主脚本把这一页
    /// 推过去；之后节点被重建，这份表仍是它的来源。
    /// </summary>
    /// <summary>记下翻译层的开关与外观，网页下次排版时按它初始化；已打开的网页由宿主脚本立即改。</summary>
    public void SetTranslationOptions(bool visible, bool showOriginal, double opacity, double scale)
    {
        _translationVisible = visible;
        _translationOriginal = showOriginal;
        _translationOpacity = Math.Clamp(opacity, 0.2, 1.0);
        _translationScale = Math.Clamp(scale, 0.5, 2.5);
    }

    /// <summary>
    /// 记下「重新翻译 → 用其他模型重译」的候选清单，网页下次排版时写进 HTML。
    /// 多个模型才列出来——只剩当前这一个的话，翻出来和直接重译没区别。
    /// </summary>
    public void SetModelChoices(IReadOnlyList<Models.AiModelProfile> models, string? activeId)
    {
        var choices = new List<(string Id, string Name)>(models.Count);
        foreach (var model in models)
        {
            choices.Add((model.Id, model.DisplayName));
        }

        _modelChoices = choices;
        _activeModelId = activeId ?? string.Empty;
    }

    /// <summary>记下底部状态提示（翻译进度/结果）。网页自己是独立表面，宿主画在它上面会被盖住。</summary>
    public void SetStatus(string? text, bool spinner)
    {
        _statusText = string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim();
        _statusSpinner = spinner;
    }

    /// <summary>记下作品是否已在书架、以及这个按钮要不要显示（演示书库没有服务端可写）。</summary>
    public void SetFavorite(bool on, bool visible)
    {
        _favoriteOn = on;
        _favoriteVisible = visible;
    }

    /// <summary>记下超分开关与挡位：网页右下角那组「自动/均衡/低分」据此决定显不显示、点亮哪一枚。</summary>
    public void SetSuperResolution(bool on, string? tier)
    {
        _superResolution = on;
        _superResolutionTier = string.IsNullOrWhiteSpace(tier)
            ? SuperResolution.TierAuto
            : tier;
    }

    /// <summary>记下页面列宽的百分比（30–150），下次排版时直接按它出文档。</summary>
    public void SetImageWidth(double percent)
    {
        _imageWidthPercent = Math.Clamp(percent, 30, 150);
    }

    /// <summary>
    /// 记下底部进度条与右下角按钮组的状态：这一话的页数、当前是第几页、
    /// 哪些页已经缓存、以及章节导航按钮是否可用。网页下一次排版直接用它画。
    /// </summary>
    public void SetTrack(bool dark, int currentIndex, int pageCount, IReadOnlyList<bool> cached, bool canPrev, bool canNext)
    {
        _dark = dark;
        _trackIndex = currentIndex;
        _trackCount = pageCount;
        _trackCached = cached;
        _trackCanPrev = canPrev;
        _trackCanNext = canNext;
    }

    public void SetPageTranslation(int index, IReadOnlyList<WebtoonWebBlock>? blocks)
    {
        var count = DocumentPageCount;
        if (index < 0 || (count > 0 && index >= count))
        {
            return;
        }

        var table = _translations;
        if (index >= table.Length)
        {
            var grown = new WebtoonWebBlock[table.Length + 64][];
            Array.Copy(table, grown, table.Length);
            table = grown;
            _translations = table;
        }

        if (blocks is { Count: > 0 })
        {
            var copy = new WebtoonWebBlock[blocks.Count];
            for (var i = 0; i < blocks.Count; i++)
            {
                copy[i] = blocks[i];
            }

            table[index] = copy;
        }
        else
        {
            // 空槽用空数组表示「这一页没有译文」，省掉可空数组的麻烦。
            table[index] = Array.Empty<WebtoonWebBlock>();
        }
    }

    /// <summary>
    /// 把新的一话页面接到文档末尾。索引继续往后排，已经显示出来的页面位置不变，
    /// 所以读者滚到底部时画面不会被顶走。
    /// </summary>
    public void AppendPages(IReadOnlyList<WebtoonWebPage> pages)
    {
        if (_document is null || pages.Count == 0)
        {
            return;
        }

        var all = new List<WebtoonWebPage>(_document.Pages.Count + pages.Count);
        all.AddRange(_document.Pages);
        all.AddRange(pages);
        _document = _document with { Pages = all };
        _html = null;
    }

    /// <summary>
    /// 某一页的图片字节已经交给浏览器（索引为文档索引＝条带索引）。
    /// 第二个参数是请求发出时所属的文档代号：换文档之后才到的旧请求不能被算成
    /// 新文档的「已加载」，否则底部轨道会把新一话的格子提前点亮。
    /// </summary>
    public event Action<int, long, string>? PageServed;

    public Task StartAsync()
    {
        if (_loop is not null)
        {
            return Task.CompletedTask;
        }

        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var owned = client;
        try
        {
            using var stream = owned.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);

            var requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(requestLine))
            {
                return;
            }

            var parts = requestLine.Split(' ');
            if (parts.Length < 2)
            {
                return;
            }

            var path = parts[1];
            var query = string.Empty;
            var mark = path.IndexOf('?');
            if (mark >= 0)
            {
                query = path[(mark + 1)..];
                path = path[..mark];
            }

            if (path is "/" or "/index.html")
            {
                var html = _html ??= BuildHtml();
                await WriteResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), "no-store", ct)
                    .ConfigureAwait(false);
                return;
            }

            if (path == "/favicon.ico")
            {
                await WriteResponseAsync(stream, 204, "No Content", "text/plain", Array.Empty<byte>(), "no-store", ct)
                    .ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/p/", StringComparison.Ordinal)
                && int.TryParse(path[3..], out var index)
                && _document is { } document
                && index >= 0
                && index < document.Pages.Count)
            {
                // 图片地址里带着生成时的文档代号：换文档之后才到的旧请求必须丢掉，
                // 否则它会被当成新文档的同一索引，把那一格提前点亮（图片却根本没取）。
                var requestGeneration = ParseGeneration(query);
                if (requestGeneration is { } staleGeneration && staleGeneration != _generation)
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain", Array.Empty<byte>(), "no-store", ct)
                        .ConfigureAwait(false);
                    return;
                }

                var servedGeneration = _generation;
                var page = document.Pages[index];

                // 网页里的「重试」带一个变化的查询参数：这时先丢掉磁盘缓存再取，
                // 否则拿到的还是上次那份坏文件。
                if (query.Contains("r=", StringComparison.Ordinal))
                {
                    ImageCache.InvalidateCache(page.Source);
                }

                // 这条连接不能无限期吊着浏览器：上游一直不响应时，<img> 既不会触发 error
                // 也没有自己的超时，读者只能对着一片空白等满 HttpClient 的 45 秒。
                // 这里给一个更短的期限，超时或抛错都当作「这一页取不到」，回 502 让网页的
                // 重试状态按时出现。
                byte[]? bytes = null;
                try
                {
                    bytes = await ImageCache.ReadCachedBytesAsync(page.Source, ct)
                        .WaitAsync(TimeSpan.FromSeconds(12), ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // 网络失败、超时、坏字节都走下面统一回 502 的分支。
                }

                if (bytes is null || bytes.Length == 0)
                {
                    await WriteResponseAsync(stream, 502, "Bad Gateway", "text/plain", Array.Empty<byte>(), "no-store", ct)
                        .ConfigureAwait(false);
                    return;
                }

                // 开了超分就把 2x 结果当响应交出去：网页自己拿不到推理能力，
                // 由宿主在 /p/ 这里代劳，<img> 看到的仍是普通 PNG。
                if (SuperResolution.Enabled)
                {
                    var upgraded = await SuperResolution.GetUpgradedBytesAsync(page.Source, ct)
                        .ConfigureAwait(false);
                    if (upgraded is { Length: > 0 })
                    {
                        bytes = upgraded;
                    }
                }

                await WriteResponseAsync(stream, 200, "OK", ContentTypeOf(bytes), bytes, "max-age=600", ct)
                    .ConfigureAwait(false);

                // 字节已经交到浏览器手里：告诉宿主要把底部轨道这一格点亮成「已加载」。
                // 连页面地址一起交出去：换话/重建条带之后，文档索引会指向别的页，
                // 宿主只能按地址找回真正的那一格，否则会把新一话的格子点亮成已加载。
                PageServed?.Invoke(index, servedGeneration, page.Source);
                return;
            }

            await WriteResponseAsync(stream, 404, "Not Found", "text/plain", Array.Empty<byte>(), "no-store", ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception)
        {
            // 单次请求失败不能把服务带下去：浏览器会重试或显示占位。
        }
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int status,
        string reason,
        string contentType,
        byte[] body,
        string cacheControl,
        CancellationToken ct)
    {
        var header = new StringBuilder();
        header.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        header.Append("Content-Type: ").Append(contentType).Append("\r\n");
        header.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        header.Append("Cache-Control: ").Append(cacheControl).Append("\r\n");
        header.Append("Connection: close\r\n\r\n");

        var head = Encoding.ASCII.GetBytes(header.ToString());
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private string BuildHtml()
    {
        var document = _document ?? new WebtoonWebDocument(Array.Empty<WebtoonWebPage>(), "#111111");
        var builder = new StringBuilder(document.Pages.Count * 160 + 4096);

        builder.Append("<!DOCTYPE html>\n<html lang=\"zh-CN\">\n<head>\n<meta charset=\"utf-8\">\n");
        builder.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        builder.Append("<title>reader</title>\n<style>\n");
        // 底色取阅读区主题色：CSS 只认 #RRGGBB / rgba()，不能直接把 Avalonia 的 #AARRGGBB 塞进来，
        // 否则八位十六进制会被当成 #RRGGBBAA 解析，最后变成几乎全透明。
        builder.Append("html,body{margin:0;padding:0;background:").Append(document.Background).Append(";}\n");
        // 关掉浏览器的滚动锚定：文档里的页是随时增删的，浏览器自己按锚点补偿会和
        // 我们写的占位块高度打架，把跳页/补页后的位置顶到别处去。
        builder.Append("html{overflow-anchor:none;}\n");
        builder.Append("body{display:flex;flex-direction:column;align-items:center;}\n");
        // 虚拟加载：文档里只放视口附近的几页，其余高度用上下两个占位块顶住。
        builder.Append("#top,#bot{flex:none;width:100%;}\n");
        builder.Append("#view{flex:none;width:100%;max-width:calc(920px * var(--wk,1));}\n");
        builder.Append(".pg{position:relative;width:100%;}\n");
        // 宽度一律铺满（相邻页左右对齐）；缩放一律交给 contain，绝不拉伸画面。
        // 占位比例写成「auto <seed>」：图片还没解码时按 seed 撑出预留高度（不抖动），
        // 解码完成浏览器自己改用图片自身的比例，容器比例=图比例，contain 恰好铺满。
        // 关键在 auto：不能只靠 learnSize 去改，回调晚到或漏掉的页会一直窄一条、
        // 两侧留出底色（长条页 seed 0.695 对真比例 0.09，内容只有 1/8 宽）。
        builder.Append(".pg img{display:block;width:100%;height:auto;object-fit:contain;}\n");
        builder.Append(".pg.failed img{visibility:hidden;}\n");
        builder.Append(".pg .retry{position:absolute;inset:0;display:none;align-items:center;justify-content:center;}\n");
        builder.Append(".pg.failed .retry{display:flex;}\n");
        builder.Append(".pg.waiting .retry{display:flex;}\n");
        // 骨架屏：与原生阅读器同一处（ReaderView.axaml 里的 arc:Skeleton Lines="6" IsAvatarVisible）
        // 保持同样的样子—圆头像位 + 一列灰条：第一条略高略宽（16px / 48%），其后四条通栏 12px，
        // 最后一条 72%，圆角 4、行距 12、两侧留 32，圆与第一条顶对齐。原生那组是静态的，这里也不做扫光。
        builder.Append(".pg .sk{position:absolute;inset:0;display:flex;flex-direction:column;");
        builder.Append("align-items:stretch;justify-content:center;padding:32px;box-sizing:border-box;pointer-events:none;");
        builder.Append("background:var(--skBg);opacity:0;}\n");
        builder.Append(".pg .sk .skr{display:flex;align-items:flex-start;width:100%;}\n");
        builder.Append(".pg.loading .sk{animation:skShow 0.12s linear 0.1s forwards;}\n");
        builder.Append(".pg:not(.loading) .sk,.pg.failed .sk{opacity:0;visibility:hidden;}\n");
        builder.Append("@keyframes skShow{from{opacity:0}to{opacity:1}}\n");
        // 原生那组骨架带 IsAvatarVisible：左边一个圆头像位，右边一列灰条，圆与第一条顶对齐。
        builder.Append(".pg .sk .av{flex:none;width:44px;height:44px;border-radius:50%;background:var(--skLine);}\n");
        builder.Append(".pg .sk .ln{flex:1;min-width:0;margin-left:20px;display:flex;flex-direction:column;}\n");
        builder.Append(".pg .sk i{display:block;border-radius:4px;background:var(--skLine);margin-bottom:12px;}\n");
        builder.Append(".pg .sk i:first-child{height:16px;width:48%;background:var(--skLineHi);}\n");
        builder.Append(".pg .sk i:nth-child(2),.pg .sk i:nth-child(3),.pg .sk i:nth-child(4),.pg .sk i:nth-child(5){height:12px;width:100%;}\n");
        builder.Append(".pg .sk i:nth-child(6){height:12px;width:72%;margin-bottom:0;}\n");
        // 翻译气泡层：气泡按归一化矩形绝对定位在页面上，观感对齐原生浮层（TranslationOverlay）。
        // 整层不吃鼠标，只有气泡本身可点：点一下在译文与原文之间来回切换。
        builder.Append(".pg .tr{position:absolute;inset:0;overflow:hidden;pointer-events:none;}\n");
        builder.Append(".pg .bub{position:absolute;display:flex;align-items:center;justify-content:center;box-sizing:border-box;");
        builder.Append("padding:4px 6px;border-radius:8px;pointer-events:auto;cursor:pointer;overflow:hidden;");
        builder.Append("text-align:center;color:#fff;word-break:break-word;overflow-wrap:anywhere;font-weight:600;line-height:1.15;");
        builder.Append("background:rgba(11,13,19,var(--a,0.94));border:1px solid rgba(255,255,255,0.27);");
        builder.Append("box-shadow:inset 0 1px 0 rgba(255,255,255,0.19);}\n");
        builder.Append(".pg .bub.k-narration{background:rgba(16,18,27,var(--a,0.94));border-color:rgba(74,222,192,0.59);}\n");
        builder.Append(".pg .bub.k-sfx{background:rgba(24,18,26,var(--a,0.94));border-color:rgba(255,111,165,0.59);}\n");
        builder.Append(".pg .bub.k-note{background:rgba(18,20,26,var(--a,0.94));}\n");
        builder.Append(".pg .bub.orig{color:#c4cbdc;font-weight:400;font-style:italic;}\n");
        // 截图翻译：框选蒙版与遮罩都画在网页里。网页是独立原生表面，
        // 宿主那一层框选与浮层压不到它上面，只能由页面自己画。
        builder.Append("#shotmask{position:fixed;inset:0;z-index:40;display:none;cursor:crosshair;background:rgba(0,0,0,0.42);");
        builder.Append("pointer-events:auto;}\n");
        builder.Append("#shotmask .hint{position:absolute;left:50%;top:18px;transform:translateX(-50%);");
        builder.Append("padding:8px 14px;border-radius:10px;background:rgba(20,22,30,0.92);color:#c9cede;");
        builder.Append("border:1px solid rgba(255,255,255,0.14);font:500 12.5px/1.2 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;}\n");
        builder.Append("#shotmask .box{position:absolute;display:none;border:1.5px solid #7c6bff;background:rgba(255,255,255,0.10);}\n");
        // 截图遮罩层：整层不吃鼠标，气泡自己可点，右键叫出「删除/关闭」。
        builder.Append(".pg .shot{position:absolute;inset:0;overflow:hidden;pointer-events:none;}\n");
        builder.Append(".pg .shot .sb{position:absolute;display:flex;align-items:center;justify-content:center;box-sizing:border-box;");
        builder.Append("padding:4px 6px;border-radius:8px;pointer-events:auto;cursor:pointer;overflow:hidden;");
        builder.Append("text-align:center;color:#fff;word-break:break-word;overflow-wrap:anywhere;font-weight:600;line-height:1.15;");
        // 一次框选只出一块遮罩，里面是整段译文：换行要保留，不能collapsed成一行。
        builder.Append("white-space:pre-wrap;");
        builder.Append("background:rgba(11,13,19,var(--a,0.94));border:1px solid rgba(124,107,255,0.72);");
        builder.Append("box-shadow:inset 0 1px 0 rgba(255,255,255,0.19);}\n");
        // 识别中的占位：还没有译文，别用气泡的实色底，免得读者以为已经译好了。
        builder.Append(".pg .shot .sb.busy{border-style:dashed;background:rgba(20,22,30,0.72);");
        builder.Append("color:#c9cede;font-weight:500;animation:shotpulse 1.4s ease-in-out infinite;}\n");
        builder.Append("@keyframes shotpulse{0%,100%{opacity:0.62;}50%{opacity:1;}}\n");
        // 翻译状态胶囊画在网页里：内嵌网页是一块独立的原生表面，Avalonia 的浮层压不到它上面，
        // 状态提示只能由页面自己画，否则会被整块盖住。
        builder.Append("#status{position:fixed;left:50%;bottom:44px;transform:translateX(-50%);display:none;align-items:center;");
        builder.Append("gap:9px;max-width:520px;padding:9px 14px;border-radius:12px;background:rgba(20,22,30,0.92);");
        builder.Append("border:1px solid rgba(255,255,255,0.14);color:#c9cede;z-index:9;pointer-events:none;");
        builder.Append("box-shadow:0 10px 30px rgba(0,0,0,0.45);");
        builder.Append("font:500 12.5px/1.35 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;}\n");
        builder.Append("#status.on{display:flex;}\n");
        builder.Append("#status .sp{flex:none;width:12px;height:12px;border-radius:50%;border:2px solid rgba(124,107,255,0.35);");
        builder.Append("border-top-color:#7c6bff;animation:spin 0.9s linear infinite;}\n");
        builder.Append("@keyframes spin{to{transform:rotate(360deg);}}\n");
        // 终止按钮：胶囊本身 pointer-events:none，只有这枚按钮接鼠标。
        builder.Append("#status .tx{flex:none;}\n");
        builder.Append("#status .stop{pointer-events:auto;flex:none;height:20px;padding:0 9px;border-radius:999px;");
        builder.Append("border:1px solid rgba(255,255,255,0.22);background:rgba(255,255,255,0.09);color:#e6e9f2;");
        builder.Append("font-family:inherit;font-size:11.5px;font-weight:600;line-height:1;cursor:pointer;}\n");
        builder.Append("#status .stop:hover{background:rgba(255,255,255,0.18);}\n");
        // 结果提示（成功/失败）也必须画在网页里：宿主右下角的 Arc Toast 落在网页区域上方，
        // 会被这块独立的原生表面整块盖住，读者只听见操作完成却看不见任何提示。
        builder.Append("#toast{position:fixed;left:50%;top:50%;transform:translate(-50%,-50%);display:none;");
        builder.Append("box-sizing:border-box;max-width:min(560px,82vw);padding:10px 16px;border-radius:12px;");
        builder.Append("background:rgba(20,22,30,0.96);border:1px solid rgba(124,107,255,0.5);color:#e6e9f2;z-index:44;");
        builder.Append("text-align:center;pointer-events:none;box-shadow:0 12px 30px rgba(0,0,0,0.5);");
        builder.Append("font:500 12.5px/1.45 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;}\n");
        builder.Append("#toast.on{display:block;}\n");
        // 换话遮罩：内嵌网页是独立原生表面，宿主的跳页遮罩压不到它上面，加载态只能由页面自己画。
        // 新文档刚建好时先空等 140ms 再立起来：命中缓存时图片几乎立刻就到，不能让读者闪一下黑幕。
        builder.Append("#load{position:fixed;inset:0;z-index:46;display:none;align-items:center;justify-content:center;");
        builder.Append("flex-direction:column;gap:12px;background:rgba(9,10,15,0.78);color:#c9cede;");
        builder.Append("font:500 12.5px/1.4 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;}\n");
        builder.Append("#load.on{display:flex;}\n");
        builder.Append("#load .sp{width:24px;height:24px;border-radius:50%;border:2.5px solid rgba(124,107,255,0.28);");
        builder.Append("border-top-color:#7c6bff;animation:spin 0.9s linear infinite;}\n");
        builder.Append("#load .tx{color:#c9cede;}\n");
        builder.Append("#toast.err{border-color:rgba(255,107,129,0.65);color:#ffd7dd;}\n");
        // 翻译气泡的右键菜单：网页是独立的原生表面，Avalonia 的 MenuSurface 会整块被它盖住，
        // 所以菜单这一层也由页面自己画，选中后再把动作发回宿主。
        builder.Append("#menu,#menusub{position:fixed;z-index:30;display:none;min-width:168px;padding:6px;border-radius:12px;");
        // 不透明：半透明会把气泡的文字透上来，和菜单行叠在一起看不清。
        builder.Append("background:#1d1f28;border:1px solid rgba(255,255,255,0.14);");
        builder.Append("box-shadow:0 16px 40px rgba(0,0,0,0.55);color:#e8ebf3;");
        builder.Append("font:500 13px/1.2 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;}\n");
        builder.Append("#menu .mi,#menusub .mi{padding:8px 10px;border-radius:8px;white-space:nowrap;cursor:default;}\n");
        builder.Append("#menu .mi:hover,#menusub .mi:hover{background:rgba(255,255,255,0.09);}\n");
        builder.Append("#menu .sep,#menusub .sep{height:1px;margin:4px 6px;background:rgba(255,255,255,0.12);}\n");
        builder.Append("#menu .danger{color:#ff9a9a;}\n");
        builder.Append("#menu .sub::after{content:\"\\203A\";float:right;margin-left:18px;opacity:0.6;}\n");
        builder.Append(".pg .retry button{display:flex;align-items:center;gap:8px;padding:9px 16px;border-radius:999px;");
        builder.Append("border:1px solid rgba(255,255,255,0.25);background:rgba(0,0,0,0.55);color:#f2f2f2;");
        builder.Append("font:500 13px/1 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;cursor:pointer;}\n");
        builder.Append(".pg .retry button:hover{background:rgba(0,0,0,0.72);}\n");
        builder.Append(".pg .retry button[disabled]{opacity:0.72;cursor:default;}\n");
        builder.Append(".pg .retry button[disabled]:hover{background:rgba(0,0,0,0.55);}\n");
        // 滚动条跟 Arc 的胶囊滑块对齐：细、半透明、无轨道底色，浅色深色底都能看清。
        builder.Append("::-webkit-scrollbar{width:6px;height:6px;}\n");
        builder.Append("::-webkit-scrollbar-track{background:transparent;}\n");
        builder.Append("::-webkit-scrollbar-thumb{background:rgba(128,128,140,0.55);border-radius:3px;}\n");
        builder.Append("::-webkit-scrollbar-thumb:hover{background:rgba(128,128,140,0.8);}\n");
        // 条带滚到底后底部留一条空白，免得最后一页被自绘的进度条与按钮组压住。
        builder.Append("#bot{margin-bottom:56px;}\n");
        // 底部进度条与右下角按钮组：内嵌网页是一块独立的原生表面，Avalonia 画在这里的
        // 浮动控件会被整块盖住，看不见也点不到。所以这两样改由页面自己画，
        // 宿主只把页码、轨道格子与按钮可用状态推过来（window.__track）。
        builder.Append("#track{position:fixed;left:0;right:0;bottom:0;height:22px;z-index:20;");
        builder.Append("display:flex;align-items:flex-end;gap:3px;padding:0 24px 10px;box-sizing:border-box;}\n");
        builder.Append("#track .c{flex:1 1 0;height:6px;min-width:1px;border-radius:2.5px;");
        builder.Append("background:var(--cell);transition:height 0.14s ease-out,background-color 0.12s;cursor:default;}\n");
        builder.Append("#track .c.on{background:var(--cellOn);}\n");
        builder.Append("#track .c.cur{background:var(--cur);}\n");
        builder.Append("#track .c.hov{background:var(--hov);}\n");
        builder.Append("#track:hover .c{height:10px;}\n");
        builder.Append("#nav{position:fixed;right:22px;bottom:32px;z-index:21;display:flex;flex-direction:column;");
        builder.Append("align-items:center;gap:8px;filter:drop-shadow(0 6px 14px rgba(0,0,0,0.22));}\n");
        builder.Append("#nav .grp{display:flex;flex-direction:column;align-items:center;width:40px;padding:3px;");
        builder.Append("box-sizing:border-box;border-radius:15px;background:var(--grpBg);border:1px solid var(--grpBd);}\n");
        builder.Append("#nav .it{display:flex;align-items:center;justify-content:center;width:34px;height:30px;");
        builder.Append("box-sizing:border-box;border:0;border-radius:11px;background:transparent;color:var(--navFg);");
        builder.Append("font:600 11.5px/1 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;padding:0;");
        builder.Append("appearance:none;-webkit-appearance:none;cursor:default;}\n");
        builder.Append("#nav .tot{color:var(--navFgDim);font-weight:500;}\n");
        builder.Append("#nav .btn:hover{background:var(--navHover);}\n");
        builder.Append("#nav .btn:disabled{opacity:0.34;background:transparent;}\n");
        builder.Append("#nav .sp{width:22px;height:1px;background:var(--navSep);margin:2px 0;flex:none;}\n");
        builder.Append("#nav .it[data-tip]{position:relative;}\n");
        builder.Append("#nav .it[data-tip]::after{content:attr(data-tip);position:absolute;right:calc(100% + 8px);top:50%;");
        builder.Append("transform:translateY(-50%);white-space:nowrap;padding:3px 7px;border-radius:6px;");
        builder.Append("background:rgba(18,20,26,0.92);color:#fff;font-size:11px;font-weight:500;line-height:1.3;");
        builder.Append("opacity:0;pointer-events:none;transition:opacity .12s ease;}\n");
        builder.Append("#nav .it[data-tip]:hover::after{opacity:1;}\n");
        // 收藏按钮的选中态：和原生 FloatingButtonGroup 的 IsChecked 一样只用主题色说话。
        builder.Append("#nav .fav.on{color:#ff5c8a;}\n");
        builder.Append("#nav .fav.on svg{fill:#ff5c8a;stroke:#ff5c8a;}\n");
        // 超分挡位：常驻一颗图标按钮，鼠标悬浮展开「关闭 / 自动 / 均衡 / 低分」，
        // 当前挡位只写在右侧 tooltip 里（和原生那颗 Sparkles 图标按钮一致）。
        // 菜单向上、向左弹出，避开底部进度条与窗口边缘，也不会被 #nav 的布局挤到。
        builder.Append("#nav .srtrig{width:34px;height:30px;color:var(--navFgDim);border-radius:9px;}\n");
        builder.Append("#nav .srtrig:hover,#nav .srtrig.open{background:var(--navHover);color:var(--navFg);}\n");
        builder.Append("#nav .srtrig[data-tip]::after{right:auto;left:50%;top:calc(100% + 6px);bottom:auto;");
builder.Append("transform:translateX(-50%);white-space:nowrap;}\n");
        builder.Append("#nav{overflow:visible;}\n");
        builder.Append("#nav .grp.sr{position:relative;}\n");
        builder.Append("#navSrMenu{position:absolute;right:calc(100% + 10px);bottom:-4px;z-index:31;display:none;");
        builder.Append("flex-direction:column;gap:2px;min-width:150px;padding:5px;box-sizing:border-box;");
        builder.Append("border-radius:12px;background:var(--grpBg);border:1px solid var(--grpBd);");
        builder.Append("box-shadow:0 16px 40px rgba(0,0,0,0.34);backdrop-filter:blur(16px);");
        builder.Append("-webkit-backdrop-filter:blur(16px);}\n");
        builder.Append("#navSrMenu.on{display:flex;}\n");
        builder.Append("#navSrMenu .m{display:flex;align-items:center;gap:8px;width:100%;height:30px;padding:0 9px;");
        builder.Append("box-sizing:border-box;border:0;border-radius:8px;background:transparent;color:var(--navFg);");
        builder.Append("font:500 12px/1 -apple-system,\"Segoe UI\",\"Microsoft YaHei\",sans-serif;text-align:left;");
        builder.Append("appearance:none;-webkit-appearance:none;cursor:default;}\n");
        builder.Append("#navSrMenu .m:hover{background:var(--navHover);}\n");
        builder.Append("#navSrMenu .m.on{background:var(--pickCur);}\n");
        builder.Append("#navSrMenu .m .ck{width:12px;height:12px;flex:none;opacity:0;}\n");
        builder.Append("#navSrMenu .m.on .ck{opacity:1;}\n");
        builder.Append("#navSrMenu .sep{height:1px;background:var(--navSep);margin:3px 4px;}\n");
        builder.Append("#navSrMenu .m.danger{color:#ff6b6b;}\n");
        builder.Append("#navSrMenu .m.danger:hover{background:rgba(255,107,107,0.14);}\n");
        // 图标跟原生 FloatingButtonGroup 一致：ArcIcons 就是 Lucide 24×24、1.75 stroke 的描边图。
        builder.Append("#nav svg{width:16px;height:16px;display:block;fill:none;stroke:currentColor;");
        builder.Append("stroke-width:1.75;stroke-linecap:round;stroke-linejoin:round;}\n");
        // 浅色主题下轨道与按钮改用深色系，跟原生 PageTrack / FloatingButtonGroup 的取色一致。
        builder.Append("body.dark{--cell:rgba(255,255,255,0.12);--cellOn:rgba(255,255,255,0.55);");
        builder.Append("--cur:#8b7bff;--hov:#a89cff;--grpBg:rgba(20,22,30,0.78);");
        builder.Append("--grpBd:rgba(255,255,255,0.10);--navFg:#e6e9f2;--navFgDim:#8b93a6;");
        builder.Append("--navHover:rgba(255,255,255,0.10);--navSep:rgba(255,255,255,0.12);");
        builder.Append("--pickBg:rgba(20,22,30,0.88);--pickBd:rgba(255,255,255,0.12);--pickFg:#e6e9f2;");
        builder.Append("--pickDim:#8b93a6;--pickHover:rgba(255,255,255,0.08);--pickCur:rgba(139,123,255,0.20);");
        builder.Append("--pickInput:rgba(255,255,255,0.06);--pickNoBg:rgba(255,255,255,0.08);");
        builder.Append("--skBg:#0b0d13;--skLine:rgba(255,255,255,0.10);--skLineHi:rgba(255,255,255,0.13);}\n");
        builder.Append("body.light{--cell:rgba(27,32,48,0.13);--cellOn:rgba(59,66,88,0.70);");
        builder.Append("--cur:#6b5cff;--hov:#8b7bff;--grpBg:rgba(255,255,255,0.88);");
        builder.Append("--grpBd:rgba(20,24,38,0.10);--navFg:#2b3142;--navFgDim:#7b8398;");
        builder.Append("--navHover:rgba(20,24,38,0.07);--navSep:rgba(20,24,38,0.10);");
        builder.Append("--pickBg:rgba(255,255,255,0.93);--pickBd:rgba(20,24,38,0.12);--pickFg:#2b3142;");
        builder.Append("--pickDim:#7b8398;--pickHover:rgba(20,24,38,0.06);--pickCur:rgba(107,92,255,0.14);");
        builder.Append("--pickInput:rgba(20,24,38,0.05);--pickNoBg:rgba(20,24,38,0.07);");
        builder.Append("--skBg:#ffffff;--skLine:#e9e9e9;--skLineHi:#ebebeb;}\n");
        // 章节选择弹层：网页是独立原生表面，原生浮层压不到它上面，网页模式下由页面自己画一份。
        // 整份章节清单与当前项由宿主调 window.__picker(json) 推来，点一条把原始索引送回宿主。
        builder.Append("#picker{position:fixed;inset:0;z-index:38;visibility:hidden;opacity:0;");
        builder.Append("transition:opacity .16s ease,visibility 0s linear .16s;}\n");
        builder.Append("#picker.on{visibility:visible;opacity:1;");
        builder.Append("transition:opacity .16s ease,visibility 0s;}\n");
        builder.Append("#picker .veil{position:absolute;inset:0;background:rgba(0,0,0,0.30);}\n");
        builder.Append("#picker .sheet{position:absolute;right:22px;bottom:232px;width:440px;max-height:min(600px,70vh);");
        builder.Append("display:flex;flex-direction:column;overflow:hidden;border-radius:16px;");
        builder.Append("background:var(--pickBg);border:1px solid var(--pickBd);box-shadow:0 24px 60px rgba(0,0,0,0.34);");
        builder.Append("backdrop-filter:blur(18px);-webkit-backdrop-filter:blur(18px);");
        builder.Append("transform-origin:right bottom;transform:translateY(10px) scale(.94);");
        builder.Append("transition:transform .2s cubic-bezier(.2,.9,.3,1);}\n");
        builder.Append("#picker.on .sheet{transform:none;}\n");
        builder.Append("#picker .hd{display:flex;align-items:center;gap:10px;padding:13px 10px 8px 16px;}\n");
        builder.Append("#picker .hd .tt{flex:1;min-width:0;}\n");
        builder.Append("#picker .hd .t1{font-size:13.5px;font-weight:600;line-height:1.2;color:var(--pickFg);}\n");
        builder.Append("#picker .hd .t2{margin-top:3px;font-size:11px;font-weight:500;line-height:1.2;color:var(--pickDim);}\n");
        builder.Append("#picker .hd .x{flex:none;position:relative;width:30px;height:30px;display:flex;align-items:center;justify-content:center;");
        builder.Append("padding:0;border:0;border-radius:9px;background:transparent;color:var(--pickDim);cursor:default;}\n");
        builder.Append("#picker .hd .x:hover{background:var(--pickHover);color:var(--pickFg);}\n");
        builder.Append("#picker .hd .x svg{width:14px;height:14px;fill:none;stroke:currentColor;");
        builder.Append("stroke-width:1.75;stroke-linecap:round;stroke-linejoin:round;}\n");
        builder.Append("#picker .hd .x[data-tip]::after{content:attr(data-tip);position:absolute;top:calc(100% + 6px);right:0;");
        builder.Append("white-space:nowrap;padding:3px 7px;border-radius:6px;background:rgba(18,20,26,0.92);color:#fff;");
        builder.Append("font-size:11px;font-weight:500;line-height:1.3;opacity:0;pointer-events:none;transition:opacity .12s ease;}\n");
        builder.Append("#picker .hd .x[data-tip]:hover::after{opacity:1;}\n");
        builder.Append("#picker .sr{display:flex;padding:0 12px 10px 16px;}\n");
        builder.Append("#picker .sr input{flex:1;min-width:0;width:100%;height:32px;box-sizing:border-box;border-radius:9px;");
        builder.Append("border:1px solid var(--pickBd);background:var(--pickInput);color:var(--pickFg);");
        builder.Append("padding:0 10px;font-size:12px;outline:none;}\n");
        builder.Append("#picker .sr input::placeholder{color:var(--pickDim);}\n");
        builder.Append("#picker .sr input:focus{border-color:var(--cur);}\n");
        builder.Append("#picker .ls{flex:1;overflow-y:auto;padding:2px 8px 10px;}\n");
        builder.Append("#picker .it2{display:flex;align-items:center;gap:9px;height:34px;padding:0 8px;border-radius:10px;cursor:default;}\n");
        builder.Append("#picker .it2:hover{background:var(--pickHover);}\n");
        builder.Append("#picker .it2.cur{background:var(--pickCur);}\n");
        builder.Append("#picker .it2 .no{flex:none;min-width:58px;box-sizing:border-box;padding:2px 7px;border-radius:7px;");
        builder.Append("background:var(--pickNoBg);color:var(--pickDim);font-size:10.5px;font-weight:600;");
        builder.Append("text-align:center;white-space:nowrap;}\n");
        builder.Append("#picker .it2.cur .no{color:var(--pickFg);}\n");
        builder.Append("#picker .it2 .tx{flex:1;min-width:0;font-size:12px;color:var(--pickFg);white-space:nowrap;");
        builder.Append("overflow:hidden;text-overflow:ellipsis;}\n");
        builder.Append("#picker .it2 .now{flex:none;font-size:10px;font-weight:600;color:var(--cur);}\n");
        builder.Append("#picker .empty{padding:20px 10px;text-align:center;font-size:12px;color:var(--pickDim);}\n");
        builder.Append("#picker.grid .m-list{display:block;}\n");
        builder.Append("#picker.list .m-grid{display:block;}\n");
        builder.Append("#picker .m-grid,#picker .m-list{display:none;}\n");
        builder.Append("#picker .ls.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(52px,1fr));");
        builder.Append("gap:6px;align-content:start;}\n");
        builder.Append("#picker .sq{height:38px;line-height:38px;padding:0 4px;text-align:center;border-radius:10px;");
        builder.Append("background:var(--pickNoBg);color:var(--pickFg);font-size:11.5px;font-weight:600;cursor:default;");
        builder.Append("white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}\n");
        builder.Append("#picker .sq:hover{background:var(--pickHover);}\n");
        builder.Append("#picker .sq.cur{background:var(--pickCur);color:var(--cur);}\n");
        builder.Append("#picker .sq.read{color:var(--pickDim);}\n");
        builder.Append("#picker .grid .empty{grid-column:1/-1;}\n");
        // 方块格的提示：格子密集，tooltip 不能挂在格子里（会被滚动容器的 overflow 裁掉），
        // 用一只固定的浮层，按悬停格子的位置现算坐标。
        builder.Append("#pickTip{position:fixed;z-index:44;max-width:280px;padding:4px 8px;border-radius:6px;");
        builder.Append("background:rgba(18,20,26,0.92);color:#fff;font-size:11px;font-weight:500;line-height:1.4;");
        builder.Append("white-space:pre-line;pointer-events:none;opacity:0;transition:opacity .12s ease;");
        builder.Append("box-shadow:0 6px 18px rgba(0,0,0,0.28);}\n");
        builder.Append("#pickTip.on{opacity:1;}\n");
        builder.Append("</style>\n</head>\n<body class=\"").Append(_dark ? "dark" : "light").Append("\">\n");

        builder.Append("<div id=\"top\"></div>\n<div id=\"view\"></div>\n<div id=\"bot\"></div>\n");
        builder.Append("<div id=\"load\"><span class=\"sp\"></span><span class=\"tx\">正在载入章节…</span></div>\n");
        // 底部进度条与右下角按钮组的空壳：内容由脚本按宿主推来的状态填。
        builder.Append("<div id=\"track\"></div>\n");
        builder.Append("<div id=\"nav\">");
        builder.Append("<div class=\"grp\"><span class=\"it\" id=\"navCur\">1</span>");
        builder.Append("<span class=\"sp\"></span><span class=\"it tot\" id=\"navTot\">1</span></div>");
        // 收藏和原生模式一样放在章节组的第一项，位置与样式保持一致。
        builder.Append("<div class=\"grp\"><button class=\"it btn fav\" id=\"navFav\" type=\"button\" data-tip=\"收藏（F）\">");
        builder.Append("<svg viewBox=\"0 0 24 24\"><path d=\"M19 14c1.49-1.46 3-3.21 3-5.5A5.5 5.5 0 0 0 16.5 3c-1.76 0-3 .5-4.5 2-1.5-1.5-2.74-2-4.5-2A5.5 5.5 0 0 0 2 8.5c0 2.3 1.5 4.05 3 5.5l7 7Z\"/></svg></button>");
        builder.Append("<span class=\"sp\"></span>");
        builder.Append("<button class=\"it btn\" id=\"navPick\" type=\"button\" data-tip=\"选择章节（L）\">");
        builder.Append("<svg viewBox=\"0 0 24 24\"><path d=\"M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01\"/></svg></button>");
        builder.Append("<span class=\"sp\"></span>");
        builder.Append("<button class=\"it btn\" id=\"navPrev\" type=\"button\" data-tip=\"上一话（[）\">");
        builder.Append("<svg viewBox=\"0 0 24 24\"><path d=\"m15 18-6-6 6-6\"/></svg></button>");
        builder.Append("<button class=\"it btn\" id=\"navNext\" type=\"button\" data-tip=\"下一话（]）\">");
        builder.Append("<svg viewBox=\"0 0 24 24\"><path d=\"m9 18 6-6-6-6\"/></svg></button>");
        // 第三组是超分挡位：网页模式下原生那组浮动按钮会被 WebView 盖住，改由页面自己画。
        // 常驻一个下拉按钮显示当前挡位（关闭时显示「关」），点开四项里点一下只把挡位发回宿主，
        // 真正的排队、存盘与推理仍在 ViewModel 里。
        builder.Append("<div class=\"grp sr\" id=\"navSr\">");
        builder.Append("<button class=\"it btn srtrig\" id=\"navSrTrig\" type=\"button\" data-tip=\"超分：自动\">");
        builder.Append("<svg viewBox=\"0 0 24 24\"><path d=\"M12 2.2 14.3 9.7 21.8 12 14.3 14.3 12 21.8 9.7 14.3 2.2 12 9.7 9.7Z\"/></svg></button>");
        builder.Append("<div id=\"navSrMenu\">");
        builder.Append("<div class=\"sep\"></div>");
        builder.Append("<button class=\"m\" type=\"button\" data-tier=\"auto\"><svg class=\"ck\" viewBox=\"0 0 24 24\"><path d=\"m20 6-11 11-5-5\"/></svg>自动</button>");
        builder.Append("<button class=\"m\" type=\"button\" data-tier=\"balanced\"><svg class=\"ck\" viewBox=\"0 0 24 24\"><path d=\"m20 6-11 11-5-5\"/></svg>均衡</button>");
        builder.Append("<button class=\"m\" type=\"button\" data-tier=\"low\"><svg class=\"ck\" viewBox=\"0 0 24 24\"><path d=\"m20 6-11 11-5-5\"/></svg>低分</button>");
        builder.Append("<div class=\"sep\"></div>");
        builder.Append("<button class=\"m danger\" type=\"button\" data-tier=\"off\"><svg class=\"ck\" viewBox=\"0 0 24 24\"><path d=\"m20 6-11 11-5-5\"/></svg>关闭超分</button>");
        builder.Append("</div></div></div></div>\n");
        // 章节选择弹层的空壳：清单和当前项由宿主推来，脚本按数据填内容。
        builder.Append("<div id=\"picker\"><div class=\"veil\"></div><div class=\"sheet\">");
        builder.Append("<div class=\"hd\"><div class=\"tt\"><div class=\"t1\">选择章节</div>");
        builder.Append("<div class=\"t2\" id=\"pickSum\"></div></div>");
        builder.Append("<button class=\"x\" id=\"pickMode\" type=\"button\" data-tip=\"切换方块 / 列表\">");
        builder.Append("<svg class=\"m-list\" viewBox=\"0 0 24 24\"><path d=\"M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01\"/></svg>");
        builder.Append("<svg class=\"m-grid\" viewBox=\"0 0 24 24\"><rect width=\"7\" height=\"7\" x=\"3\" y=\"3\" rx=\"1\"/>");
        builder.Append("<rect width=\"7\" height=\"7\" x=\"14\" y=\"3\" rx=\"1\"/><rect width=\"7\" height=\"7\" x=\"14\" y=\"14\" rx=\"1\"/>");
        builder.Append("<rect width=\"7\" height=\"7\" x=\"3\" y=\"14\" rx=\"1\"/></svg></button>");
        builder.Append("<button class=\"x\" id=\"pickClose\" type=\"button\" data-tip=\"关闭（Esc）\">");
        builder.Append("<svg viewBox=\"0 0 24 24\"><path d=\"M18 6 6 18M6 6l12 12\"/></svg></button></div>");
        builder.Append("<div class=\"sr\"><input id=\"pickSearch\" type=\"search\" ");
        builder.Append("placeholder=\"搜索章节…\" autocomplete=\"off\"></div>");
        builder.Append("<div class=\"ls\" id=\"pickList\"></div></div></div>\n");
        builder.Append("<div id=\"pickTip\"></div>\n");
        // 状态胶囊的初始内容直接写进 HTML：翻译可能在上一次导航就已经开始了，
        // 重新排版时不能让它先白一下再出现。
        var status = _statusText;
        builder.Append("<div id=\"status\"");
        if (!string.IsNullOrEmpty(status))
        {
            builder.Append(" class=\"on\"");
        }

        builder.Append("><div class=\"sp\"");
        if (!_statusSpinner)
        {
            builder.Append(" style=\"display:none\"");
        }

        builder.Append("></div><span class=\"tx\">").Append(System.Net.WebUtility.HtmlEncode(status)).Append("</span>");
        // 翻译中才显示「停止」：整话翻译时读者能自己掐掉。
        builder.Append("<button class=\"stop\" type=\"button\" title=\"停止翻译\"");
        if (!_statusSpinner)
        {
            builder.Append(" style=\"display:none\"");
        }

        builder.Append(">停止</button></div>\n");

        // 结果提示的空壳：文本由宿主调 __toast 填，几秒后自己收起。
        builder.Append("<div id=\"toast\"></div>\n");

        // 气泡右键菜单的承载层：菜单与它的子菜单各一块，位置由脚本按指针坐标给出。
        builder.Append("<div id=\"menu\"></div>\n<div id=\"menusub\"></div>\n");

        // 截图翻译的框选蒙版：平时 display:none，按下「截图翻译」时由宿主叫出来。
        builder.Append("<div id=\"shotmask\"><div class=\"hint\">拖动框选要翻译的区域 · 右键或 Esc 取消</div>");
        builder.Append("<div class=\"box\"></div></div>\n");

        // 重译子菜单列的是原文语言（不是译文语言），与设置页共用同一份清单。
        builder.Append("<script>window.__slangs=")
            .Append(JsonText.Serialize(Models.AiSettings.RetranslateSourceLanguages))
            .Append(";</script>\n");

        // 「重新翻译 → 用其他模型重译」的候选清单：与语言清单一起进页面，动作回宿主再解析。
        builder.Append("<script>window.__models=[");
        for (var i = 0; i < _modelChoices.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            var choice = _modelChoices[i];
            builder.Append("{\"id\":").Append(JsonText.Str(choice.Id))
                .Append(",\"name\":").Append(JsonText.Str(choice.Name))
                .Append('}');
        }

        builder.Append("];window.__actmodel=")
            .Append(JsonText.Str(_activeModelId))
            .Append(";</script>\n");

        // 翻译层开关与外观：三层开关跟原生浮层一一对应，首次排版就按当前设置画。
        builder.Append("<script>window.__trOn=").Append(_translationVisible ? "true" : "false")
            .Append(";window.__trOrig=").Append(_translationOriginal ? "true" : "false")
            .Append(";window.__trOpacity=").Append(Num(_translationOpacity))
            .Append(";window.__trScale=").Append(Num(_translationScale))
            .Append(";</script>\n");

        // 文档代号：换章即变，图片地址带上它就不会命中上一话的浏览器缓存。
        builder.Append("<script>window.__gen=").Append(_generation).Append(";</script>\n");

        // 页表交给脚本：只带宽高比，图片地址就是文档索引 /p/{i}。
        builder.Append("<script>window.__pages=[");
        for (var i = 0; i < document.Pages.Count; i++)
        {
            var aspect = document.Pages[i].Aspect > 0.01 ? document.Pages[i].Aspect : 0.695;
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("{\"a\":").Append(aspect.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)).Append('}');
        }

        builder.Append("];</script>\n");

        // 宽度种子：脚本取走后先按这个百分比把列宽定下来，之后走 window.__imgW。
        builder.Append("<script>window.__imgWSeed=")
            .Append(_imageWidthPercent.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture))
            .Append(";</script>\n");

        // 底部进度条与右下角按钮组的种子状态：页码、总页数、缓存标记、导航可用性。
        // 脚本末尾会取走这份种子画第一次，之后宿主用 window.__track(...) 覆盖式更新。
        builder.Append("<script>window.__trackSeed={\"d\":").Append(_dark ? "true" : "false")
            .Append(",\"i\":").Append(Math.Max(0, _trackIndex))
            .Append(",\"n\":").Append(Math.Max(0, _trackCount))
            .Append(",\"p\":").Append(_trackCanPrev ? "true" : "false")
            .Append(",\"x\":").Append(_trackCanNext ? "true" : "false")
            .Append(",\"c\":[");
        var seedCached = _trackCached;
        for (var i = 0; i < seedCached.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(seedCached[i] ? '1' : '0');
        }

        builder.Append("]};</script>\n");

        // 收藏按钮的种子状态：脚本取走后先画一次，之后宿主用 window.__fav(...) 更新。
        builder.Append("<script>window.__favSeed={on:").Append(_favoriteOn ? "true" : "false")
            .Append(",can:").Append(_favoriteVisible ? "true" : "false").Append("};</script>\n");
        // 超分下拉的种子状态：一进来就按开关/挡位画按钮上的字与菜单选中项。
        builder.Append("<script>window.__srSeed={on:").Append(_superResolution ? "true" : "false")
            .Append(",tier:'").Append(_superResolutionTier).Append("'};</script>\n");

        // 气泡表同样先交给脚本：网页要重建节点（滚出去再滚回来）时从这里取。
        var table = _translations;
        builder.Append("<script>window.__tr=[");
        for (var i = 0; i < table.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(BlocksJson(table[i]));
        }

        builder.Append("];</script>\n");

        builder.Append(HtmlScript);
        builder.Append("</body>\n</html>\n");
        return builder.ToString();
    }

    private const string HtmlScript = """
<script>
(function () {
  var MAXW = 920;
  var list = [];            // 每页 {a: 宽高比}
  var cum = [0];            // cum[i] = 前 i 页的累计高度
  var W = 0;                // 页面宽度（px）
  var winStart = 0, winEnd = -1;   // 文档里当前放着哪一段页
  var MAXNODES = 16;        // 文档里最多留多少页的节点
  var last = -1, lastFrac = -1;
  var raf = 0, endAt = 0, lastRender = 0;

  // 翻译层：TR[i] 是第 i 页的气泡表（来自 window.__tr），窗口里的节点重建时从这里恢复。
  var GEN = window.__gen || 0;
  window.__gen = null;

  // 换话/跳页时的加载遮罩：宿主会在 IsJumping 变 true 时调 __load(true)，
  // 新文档自己则在「第一张图画出来之前」立起来，图片一到就撤。
  var loadEl = document.getElementById('load');
  var loadDone = false;
  // forced 是宿主按下的遮罩（换话期间旧文档也要盖住）：它只由宿主撤，
  // 页面里图片陆续到达不能把它关掉，否则旧文档一亮一暗，看起来像加载失败。
  var loadForced = false;
  var loadGuard = 0;
  window.__load = function (on, text) {
    if (!loadEl) { return; }
    loadForced = !!on;
    // 兜底：图源卡死时不能让遮罩一直盖着，20 秒后无论如何交给页面自己收。
    clearTimeout(loadGuard);
    if (on) {
      loadGuard = setTimeout(function () { loadForced = false; window.__load(false); }, 12000);
    }
    if (text) { var tx = loadEl.querySelector('.tx'); if (tx) { tx.textContent = text; } }
    if (on) { loadEl.classList.add('on'); } else { loadEl.classList.remove('on'); }
  };
  // 页面自己的遮罩：新文档在第一张图到达时撤掉，宿主按下的时候不动。
  // 宿主那边「这一章已经落地」时强制收回遮罩：换章后如果一张图都没触发 load
  // （全命中缓存、或者图源一直没回），__loadDone 的「forced 优先」会让遮罩一直挂着。
  window.__loadOff = function () {
    loadForced = false;
    clearTimeout(loadGuard);
    if (loadEl) { loadEl.classList.remove('on'); }
  };

  window.__loadDone = function () {
    if (loadForced) { return; }
    window.__load(false);
  };
  setTimeout(function () { if (!loadDone) { window.__load(true, '正在载入章节…'); } }, 140);

  var TR = window.__tr || [];
  window.__tr = null;
  var trOn = window.__trOn !== false;
  window.__trOn = null;
  var trOrig = window.__trOrig === true;
  window.__trOrig = null;
  var trOpacity = typeof window.__trOpacity === 'number' ? window.__trOpacity : 0.94;
  window.__trOpacity = null;
  var trScale = typeof window.__trScale === 'number' ? window.__trScale : 1;
  window.__trScale = null;

  var topEl = document.getElementById('top');
  var botEl = document.getElementById('bot');
  var viewEl = document.getElementById('view');
  var rootEl = document.scrollingElement || document.documentElement;

  function send(p) {
    try {
      // 每条消息都带上文档代号：换章瞬间旧文档还在排队的滚动回调会晚到，
      // 宿主靠它区分「这是上一份页表的索引」并直接丢掉。
      p.g = GEN;
      if (typeof invokeCSharpAction === 'function') { invokeCSharpAction(JSON.stringify(p)); }
    } catch (e) { }
  }

  function ratio(i) { return list[i].a > 0.01 ? list[i].a : 0.695; }
  function heightOf(i) { return W / ratio(i); }
  function totalHeight() { return cum[list.length] || 0; }

  function recompute() {
    cum = new Array(list.length + 1);
    cum[0] = 0;
    for (var i = 0; i < list.length; i++) { cum[i + 1] = cum[i] + heightOf(i); }
  }

  // 二分找「视口顶部落在哪一页」。
  function indexAt(y) {
    if (!list.length) { return 0; }
    var lo = 0, hi = list.length - 1, ans = 0;
    while (lo <= hi) {
      var mid = (lo + hi) >> 1;
      if (cum[mid] <= y + 1) { ans = mid; lo = mid + 1; } else { hi = mid - 1; }
    }
    return Math.min(ans, list.length - 1);
  }

  // 取图地址：n 每次请求都换一个，浏览器就不会把上一次的响应（包括一次 200 但其实不是
  // 图片的坏字节）留给下一次；r 只有「重试」时才带，宿主看到它才作废磁盘缓存重新下载。
  var urlSeq = 0;
  function pageUrl(k, force) {
    return '/p/' + k + '?g=' + GEN + '&n=' + (++urlSeq) + (force ? '&r=' + Date.now() : '');
  }

  // 每页固定一条地址：脱离文档的预取图片与页面节点用同一个 URL，
  // 后者上屏时浏览器直接命中缓存，不必再走一次网络。
  var stableUrl = {};
  function pageSrc(k) {
    if (!stableUrl[k]) { stableUrl[k] = pageUrl(k); }
    return stableUrl[k];
  }

  // 视口外再往前预取一截：预取用的 Image 脱离文档，窗口把页面节点裁掉也不会中断它。
  // 这是「滚得比取图快」时不再看到空白的兜底（宿主那边还会把磁盘缓存一起预热）。
  var PRE_AHEAD = 16;
  // 预取要限流：浏览器对同一个源只给 6 条连接，预取把连接占满，视口里正在等的
  // 那几页反而排在后面——表现就是「滚动时空白，多滚一点才出来」。留出大半给视口。
  var PRE_CONCURRENCY = 4;
  var preInFlight = 0;
  var preQueue = [];
  var preImg = {};
  function pumpPrefetch() {
    while (preInFlight < PRE_CONCURRENCY && preQueue.length) {
      var k = preQueue.shift();
      if (preImg[k]) { continue; }
      var im = new Image();
      // 预取让路给视口：浏览器会优先服务 high 的那几页。
      im.fetchPriority = 'low';
      preInFlight++;
      im.onload = im.onerror = function () { preInFlight--; pumpPrefetch(); };
      im.src = pageSrc(k);
      preImg[k] = im;
    }
  }
  // 预取窗口顶到文档末尾时，说明「下一页就是下一话」——早点让宿主把下一话接进来，
  // 等读者真滚到底再取就来不及了（这正是「滚到末尾空一屏」的来源）。
  var moreAskedFor = -1;
  function maybeAskMore(horizon) {
    if (horizon < list.length - 2) { return; }
    if (moreAskedFor === list.length) { return; }
    moreAskedFor = list.length;
    send({ t: 'end' });
  }

  function prefetchAhead(from, to) {
    var last = Math.min(to, list.length - 1);
    for (var k = Math.max(0, from); k <= last; k++) {
      if (preImg[k] || preQueue.indexOf(k) >= 0) { continue; }
      preQueue.push(k);
    }
    maybeAskMore(to);
    pumpPrefetch();
  }

  function dropPrefetch(below) {
    for (var key in preImg) {
      if (Number(key) < below) { delete preImg[key]; }
    }
    preQueue = preQueue.filter(function (k) { return k >= below; });
  }

  function makePage(k) {
    var box = document.createElement('div');
    box.className = 'pg';
    box.dataset.i = String(k);

    var img = document.createElement('img');
    img.loading = 'eager';
    img.fetchPriority = 'high';
    img.decoding = 'async';
    // 只用比例、不写 auto：盒子高度由比例算，图片用 object-fit:contain 铺进去。
    // 写 auto 的话解码后浏览器会用图片真比例换掉盒子高度，读者正好在这一屏就会看到跳。
    img.style.aspectRatio = String(ratio(k));
    var firstUrl = pageSrc(k);
    img.setAttribute('data-src', firstUrl);
    img.src = firstUrl;
    img.alt = '第 ' + (k + 1) + ' 页';

    // 骨架屏：图还没到位时这一层铺满 shimmer（见 .pg .sk），与原生模式的
    // arc:Skeleton 对齐。节点在 img 之后插入，所以画面、次层一定压在它上面。
    var sk = document.createElement('div');
    sk.className = 'sk';
    var skRow = document.createElement('div');
    skRow.className = 'skr';
    var skAv = document.createElement('span');
    skAv.className = 'av';
    var skLn = document.createElement('div');
    skLn.className = 'ln';
    for (var s = 0; s < 6; s++) { skLn.appendChild(document.createElement('i')); }
    skRow.appendChild(skAv);
    skRow.appendChild(skLn);
    sk.appendChild(skRow);
    bootLoading();

    // 每一页的补试状态放在页节点上：节点被窗口裁掉时一起丢掉，重建时从零开始。
    // MAXTRY 是自动补试次数，之后每次重新滚回视口再补一次（见 armRevisit）。
    var MAXTRY = 3;
    box.__tries = 0;
    box.__revisit = true;

    function load(v) {
      var nextUrl = pageUrl(k, v);
      stableUrl[k] = nextUrl;
      img.src = nextUrl;
    }

    function bootLoading() {
      box.classList.remove('failed');
      box.classList.add('loading');
    }

    // 失败要立刻看得见。以前是五次退避全跑完（约 11 秒）才挂按钮，上游要是卡住，
    // 宿主那边还要再等满 45 秒超时，读者面对的就是一片空白，会以为「没有重试按钮」。
    // 现在第一张图报错就挂出「正在重试…」（点不动），补试几次仍不成就换成可点的
    // 「重新加载这一页」；这中间只要 load 过一次，两个状态都会被清掉。
    function markWaiting() {
      loadDone = true;
      window.__loadDone();
      box.classList.add('waiting');
      button.textContent = '正在重试…';
      button.disabled = true;
    }

    function markFailed() {
      box.classList.remove('waiting');
      box.classList.remove('loading');
      box.classList.add('failed');
      button.textContent = '重新加载这一页';
      button.disabled = false;
      send({ t: 'fail', i: k });
    }

    img.addEventListener('error', function () {
      if (box.__tries < MAXTRY) {
        // 自动补试：读者看到的是「正在重试」，不是「坏了，得我自己点一下」。
        var wait = [400, 1200, 2400][Math.min(box.__tries, 2)];
        box.__tries++;
        markWaiting();
        setTimeout(function () { load(true); }, wait);
        return;
      }
      markFailed();
    });

    img.addEventListener('load', function () {
      box.__tries = 0;
      box.__revisit = true;
      box.classList.remove('waiting');
      box.classList.remove('failed');
      box.classList.remove('loading');
      button.textContent = '重新加载这一页';
      button.disabled = false;
      learnSize(k, img);
      // 画面已经有了，撤掉换话遮罩（新文档首图到达也就意味着这一话真的能看了）。
      loadDone = true;
      window.__loadDone();
      // 补试成功之后要把宿主的失败标记撤掉：否则重试按钮和底部轨道会一直挂着
      // 「这一页坏了」，而画面上其实已经好了。
      send({ t: 'ok', i: k });
    });

    var retry = document.createElement('div');
    retry.className = 'retry';
    var button = document.createElement('button');
    button.type = 'button';
    button.textContent = '重新加载这一页';
    button.addEventListener('click', function () {
      box.classList.remove('waiting');
      box.__tries = 0;
      box.__revisit = true;
      bootLoading();
      load(true);
      send({ t: 'retry', i: k });
    });
    retry.appendChild(button);

    box.appendChild(img);
    box.appendChild(sk);
    box.appendChild(retry);
    box.appendChild(makeTr(k));
    box.appendChild(makeShot(k));
    return box;
  }

  // 失败过的页重新进入视口时再补一次：读者滚走又滚回来，源站那次抖动多半过去了。
  // 每个页面每次可见期间只补一次（__revisit 在成功后重置），停在同一屏不会反复重发。
  function armRevisit(s, e) {
    for (var k = Math.max(0, s); k <= e; k++) {
      var box = viewEl.children[k - winStart];
      if (!box || !box.classList || !box.classList.contains('failed')) { continue; }
      if (!box.__revisit) { continue; }
      box.__revisit = false;
      box.classList.add('loading');
      var img = box.querySelector('img');
      if (img) { img.src = pageUrl(k, true); }
    }
  }

  // 视口里当前真正看得见的那几页：失败页回到这里就补一次。
  function revisitViewport() {
    if (!list.length) { return; }
    var top = indexAt(rootEl.scrollTop);
    var bottom = indexAt(rootEl.scrollTop + rootEl.clientHeight);
    armRevisit(top, Math.min(bottom, list.length - 1));
  }

  // 一页的翻译气泡层：气泡按归一化矩形定位，字号随气泡高度自适应。
  function makeTr(k) {
    var layer = document.createElement('div');
    layer.className = 'tr';
    if (!trOn) { layer.style.display = 'none'; }
    var blocks = TR[k];
    if (blocks && blocks.length) {
      for (var b = 0; b < blocks.length; b++) {
        layer.appendChild(makeBubble(blocks[b], b, k));
      }
    }
    return layer;
  }

  // 一个气泡：位置用百分比，所以页面一变高变矮，气泡跟着图一起缩放，不必重算。
  // 点一下在译文与原文之间切换；'alt' 是这一枚自己翻过来的状态，'orig' 只负责斜体样式。
  // 右键弹出菜单（重新翻译为某语言 / 删除这一页遮罩），动作发回宿主执行。
  function makeBubble(blk, index, k) {
    var el = document.createElement('div');
    el.className = 'bub' + (blk.k && blk.k !== 'speech' ? ' k-' + blk.k : '');
    el.dataset.o = blk.o || '';
    el.dataset.t = blk.t || '';
    el.dataset.idx = String(index);
    // 删除遮罩时要用宿主译文里的真实下标：气泡数组可能因为空文本被筛过，不能拿显示序号顶替。
    el.dataset.bi = String(blk.i === undefined ? index : blk.i);

    el.style.left = (blk.x * 100) + '%';
    el.style.top = (blk.y * 100) + '%';
    el.style.width = Math.max(2, blk.w * 100) + '%';
    el.style.height = Math.max(2, blk.h * 100) + '%';
    el.style.setProperty('--a', String(trOpacity));

    paintBubble(el);
    el.addEventListener('click', function (e) {
      el.classList.toggle('alt');
      paintBubble(el);
      e.stopPropagation();
    });
    el.addEventListener('contextmenu', function (e) {
      e.preventDefault();
      e.stopPropagation();
      openMenu(k, e.clientX, e.clientY, Number(el.dataset.bi));
    });
    return el;
  }

  // ── 截图翻译 ────────────────────────────────────────────────
  // 框选与气泡都由网页自己画：内嵌网页是独立原生表面，宿主的框选层与浮层会被整块盖住。
  // 框选完成的矩形发回宿主裁图送 OCR，宿主译好后调 __shotSet 把气泡推回来。
  var SHOT = window.__shot || [];
  // 每块遮罩落在哪一页、页面内的归一化矩形：框选时算一次，之后只等宿主把译文推回来。
  var SHOTMAP = {};
  var shotKey = 0;
  var shotMask = document.getElementById('shotmask');
  var shotBox = shotMask ? shotMask.querySelector('.box') : null;
  var shotFrom = null;

  window.__shotStart = function () {
    if (!shotMask) { return; }
    shotFrom = null;
    if (shotBox) { shotBox.style.display = 'none'; }
    shotMask.style.display = 'block';
  };

  function shotEnd() {
    if (shotMask) { shotMask.style.display = 'none'; }
    shotFrom = null;
    if (shotBox) { shotBox.style.display = 'none'; }
  }
  window.__shotCancel = shotEnd;

  // 宿主把译文推回来：只带编号与气泡，位置是框选时网页自己记下的那一块。
  // 气泡在原图里的归一化矩形 = 框选矩形 + 块在框内的相对位置。
  // 还没译好的那些块先摆一个「正在识别文字…」的占位，别让读者对着空页面等。
  window.__shotSet = function (arr) {
    SHOT = [];
    var pending = [];
    var items = arr || [];
    for (var n = 0; n < items.length; n++) {
      var item = items[n];
      var where = SHOTMAP[item.id];
      if (!where) { continue; }
      var blocks = item.b || [];
      if (!blocks.length) { pending.push(item.id); continue; }
      // 一次框选只出一块遮罩：块只用来拼整段文字，位置统一用框选矩形。
      var translated = [];
      var original = [];
      for (var m = 0; m < blocks.length; m++) {
        var b = blocks[m];
        var t = (b.t || b.o || '').trim();
        var o = (b.o || '').trim();
        if (t) { translated.push(t); }
        if (o) { original.push(o); }
      }
      SHOT.push({
        id: item.id,
        page: where.page,
        x: where.x,
        y: where.y,
        w: where.w,
        h: where.h,
        o: original.join(String.fromCharCode(10)),
        t: translated.join(String.fromCharCode(10))
      });
    }
    var pages = viewEl.querySelectorAll('.pg');
    for (var i = 0; i < pages.length; i++) {
      var k = Number(pages[i].dataset.i);
      var old = pages[i].querySelector('.shot');
      if (old) { pages[i].removeChild(old); }
      pages[i].appendChild(makeShot(k));
    }
    for (var p = 0; p < pending.length; p++) { showShotPlaceholder(pending[p]); }
    fitShotBubbles();
  };

  // 换文档之后重新灌入上一话留下的框选位置。宿主从磁盘记录里恢复遮罩时
  // 只有页面内归一化矩形，网页这边先认下这些编号，__shotSet 才不会把它们当孤儿丢掉。
  window.__shotMap = function (arr) {
    SHOTMAP = {};
    var items = arr || [];
    for (var n = 0; n < items.length; n++) {
      var it = items[n];
      SHOTMAP[it.id] = {
        page: it.page,
        x: it.x,
        y: it.y,
        w: it.w,
        h: it.h
      };
      if (it.id > shotKey) { shotKey = it.id; }
    }
  };

  window.__shotDrop = function (id) {
    delete SHOTMAP[id];
    SHOT = SHOT.filter(function (s) { return s.id !== id; });
    var pages = viewEl.querySelectorAll('.pg');
    for (var i = 0; i < pages.length; i++) {
      var k = Number(pages[i].dataset.i);
      var old = pages[i].querySelector('.shot');
      if (old) { pages[i].removeChild(old); }
      pages[i].appendChild(makeShot(k));
    }
    fitShotBubbles();
  };

  // 视口坐标 → 所在页 + 页面内归一化矩形。跨页的框按顶边所在的那一页算。
  function shotPageOf(x, y) {
    var pg = viewEl.querySelectorAll('.pg');
    for (var n = 0; n < pg.length; n++) {
      var r = pg[n].getBoundingClientRect();
      if (y >= r.top && y <= r.bottom && r.width > 1 && r.height > 1) {
        return {
          page: Number(pg[n].dataset.i),
          box: r
        };
      }
    }
    return null;
  }

  // 框完立刻在这一块上放个「识别中」的占位，别让读者对着空页面等：
  // 宿主那边的 OCR 与翻译要几百毫秒到几秒，没有占位就看不出框选生效了。
  function showShotPlaceholder(id) {
    var where = SHOTMAP[id];
    if (!where) { return; }
    var page = viewEl.querySelector('.pg[data-i="' + where.page + '"]');
    if (!page) { return; }
    var layer = page.querySelector('.shot');
    if (!layer) {
      layer = document.createElement('div');
      layer.className = 'shot';
      page.appendChild(layer);
    }
    var el = document.createElement('div');
    el.className = 'sb busy';
    el.dataset.id = String(id);
    el.style.left = (where.x * 100) + '%';
    el.style.top = (where.y * 100) + '%';
    el.style.width = Math.max(2, where.w * 100) + '%';
    el.style.height = Math.max(2, where.h * 100) + '%';
    el.textContent = '正在识别文字…';
    layer.appendChild(el);
    fitShotBubbles();
  }

  // 一页的截图遮罩层：与翻译层同构，只是区块来自截图 OCR 的归一化坐标。
  function makeShot(k) {
    var layer = document.createElement('div');
    layer.className = 'shot';
    for (var n = 0; n < SHOT.length; n++) {
      var item = SHOT[n];
      if (!item || item.page !== k) { continue; }
      layer.appendChild(makeShotBubble(item));
    }
    return layer;
  }

  function makeShotBubble(item) {
    var el = document.createElement('div');
    el.className = 'sb';
    el.dataset.id = String(item.id);
    el.dataset.o = item.o || '';
    el.dataset.t = item.t || '';
    el.style.left = (item.x * 100) + '%';
    el.style.top = (item.y * 100) + '%';
    el.style.width = Math.max(2, item.w * 100) + '%';
    el.style.height = Math.max(2, item.h * 100) + '%';
    el.style.setProperty('--a', String(trOpacity));
    el.textContent = item.t || item.o || '';
    el.addEventListener('click', function (e) {
      el.classList.toggle('alt');
      var alt = trOrig || el.classList.contains('alt');
      el.textContent = alt ? (el.dataset.o || el.dataset.t) : (el.dataset.t || el.dataset.o);
      e.stopPropagation();
    });
    el.addEventListener('contextmenu', function (e) {
      e.preventDefault();
      e.stopPropagation();
      openShotMenu(Number(el.dataset.id), e.clientX, e.clientY);
    });
    return el;
  }

  function fitShotBubbles() {
    var bubbles = viewEl.querySelectorAll('.sb');
    for (var n = 0; n < bubbles.length; n++) {
      var el = bubbles[n];
      var h = el.clientHeight;
      var w = el.clientWidth;
      if (h < 4 || w < 4) { continue; }
      var size = Math.min(Math.max(h * 0.36, 9), 30) * trScale;
      size = Math.min(size, w * 0.42);
      el.style.fontSize = size + 'px';
    }
  }

  function openShotMenu(id, x, y) {
    if (!menuEl || !subEl) { return; }
    menuPage = -1;
    menuEl.textContent = '';
    subEl.textContent = '';

    // 与页面遮罩的右键菜单保持完全一致：重新翻译（选源语言）+ 删除这个遮罩。
    // 两套菜单长得一样是刻意的——读者不该因为遮罩来源不同而记两套操作。
    var re = menuRow('重新翻译', 'sub');
    re.addEventListener('mouseenter', function () {
      var r = re.getBoundingClientRect();
      subEl.style.left = (r.right + 4) + 'px';
      subEl.style.top = r.top + 'px';
      subEl.style.display = 'block';
      // 子菜单伸出右侧时改到左边，免得跑出视口。
      var sw = subEl.offsetWidth;
      if (r.right + 4 + sw > window.innerWidth - 8) {
        subEl.style.left = Math.max(8, r.left - sw - 4) + 'px';
      }
      subEl.style.top = Math.max(8, Math.min(r.top, window.innerHeight - subEl.offsetHeight - 8)) + 'px';
    });
    menuEl.appendChild(re);

    var langs = window.__slangs || [];
    for (var n = 0; n < langs.length; n++) {
      var row = menuRow(langs[n]);
      row.addEventListener('click', (function (lang) {
        return function (e) {
          e.stopPropagation();
          hideMenu();
          send({ t: 'shotAction', a: 'lang:' + lang, id: id });
        };
      })(langs[n]));
      subEl.appendChild(row);
    }

    appendModelRows(subEl, function (a) { send({ t: 'shotAction', a: a, id: id }); });

    var sep = document.createElement('div');
    sep.className = 'sep';
    menuEl.appendChild(sep);

    var del = menuRow('删除这个遮罩', 'danger');
    del.addEventListener('click', function (e) {
      e.stopPropagation();
      hideMenu();
      send({ t: 'shotAction', a: 'delete', id: id });
    });
    menuEl.appendChild(del);

    subEl.style.display = 'none';
    placeMenu(menuEl, x, y);
  }

  if (shotMask) {
    // 拖拽框选：蒙版盖住整个视口，拖出的矩形按视口 DIP 报回宿主。
    shotMask.addEventListener('pointerdown', function (e) {
      if (e.button !== 0) { return; }
      shotFrom = { x: e.clientX, y: e.clientY };
      if (shotBox) {
        shotBox.style.display = 'block';
        shotBox.style.left = e.clientX + 'px';
        shotBox.style.top = e.clientY + 'px';
        shotBox.style.width = '0px';
        shotBox.style.height = '0px';
      }
      e.preventDefault();
      e.stopPropagation();
    });
    shotMask.addEventListener('pointermove', function (e) {
      if (!shotFrom || !shotBox) { return; }
      var x = Math.min(shotFrom.x, e.clientX);
      var y = Math.min(shotFrom.y, e.clientY);
      shotBox.style.left = x + 'px';
      shotBox.style.top = y + 'px';
      shotBox.style.width = Math.abs(e.clientX - shotFrom.x) + 'px';
      shotBox.style.height = Math.abs(e.clientY - shotFrom.y) + 'px';
    });
    shotMask.addEventListener('pointerup', function (e) {
      if (!shotFrom) { return; }
      var x = Math.min(shotFrom.x, e.clientX);
      var y = Math.min(shotFrom.y, e.clientY);
      var w = Math.abs(e.clientX - shotFrom.x);
      var h = Math.abs(e.clientY - shotFrom.y);
      var started = !!shotFrom;
      shotFrom = null;
      if (shotBox) { shotBox.style.display = 'none'; }
      if (!started || w < 12 || h < 12) { return; }
      shotMask.style.display = 'none';
      // clientX/Y 是相对视口的 CSS 像素，正是宿主需要的阅读区 DIP 坐标。
      var where = shotPageOf(x + w / 2, y + h / 2);
      var key = where ? (++shotKey) : 0;
      if (where) {
        // 记下这一块属于哪一页、在页面里是哪个归一化矩形：之后宿主只推译文，
        // 位置由网页自己按页面坐标画，自然跟着网页一起滚。
        SHOTMAP[key] = {
          page: where.page,
          x: (x - where.box.left) / where.box.width,
          y: (y - where.box.top) / where.box.height,
          w: w / where.box.width,
          h: h / where.box.height
        };
        showShotPlaceholder(key);
      }
      // nx/ny/nw/nh 是页面内归一化矩形：宿主存盘再恢复时要靠它把气泡摆回原处。
      send({
        t: 'shot', x: x, y: y, w: w, h: h, id: key,
        page: where ? where.page : -1,
        nx: where ? where.x : 0, ny: where ? where.y : 0,
        nw: where ? where.w : 0, nh: where ? where.h : 0
      });

      // 蒙版只是框选用的：框完立刻撤掉，译文气泡稍后由宿主推回来。
      shotEnd();
    });
    // 右键或 Esc 取消这一轮框选，之前译好的遮罩继续留着。
    shotMask.addEventListener('contextmenu', function (e) {
      e.preventDefault();
      e.stopPropagation();
      shotEnd();
      send({ t: 'shotCancel' });
    });
    document.addEventListener('keydown', function (e) {
      if (shotMask.style.display === 'block') {
        if (e.key === 'Escape') {
          e.stopPropagation();
          shotEnd();
          send({ t: 'shotCancel' });
        }
        return;
      }
    }, true);
  }

  // 气泡右键菜单 ─────────────────────────────────────────────
  // 内嵌网页是一块独立的原生表面，Avalonia 的菜单压不到它上面，所以菜单由页面自绘；
  // 选中「重新翻译为…」或「删除这一页遮罩」后把动作连同页号发回宿主。
  var menuEl = document.getElementById('menu');
  var subEl = document.getElementById('menusub');
  var menuPage = -1;

  function hideMenu() {
    if (menuEl) { menuEl.style.display = 'none'; }
    if (subEl) { subEl.style.display = 'none'; }
    menuPage = -1;
  }

  function menuRow(text, extra) {
    var row = document.createElement('div');
    row.className = 'mi' + (extra ? ' ' + extra : '');
    row.textContent = text;
    return row;
  }

  // 「重新翻译」子菜单里的模型选择：当前使用的那份不列，选中后这次重译临时换模型。
  function appendModelRows(subEl, sendAction) {
    var models = window.__models || [];
    var active = window.__actmodel || '';
    var shown = 0;
    for (var n = 0; n < models.length; n++) {
      var m = models[n];
      if (!m || m.id === active) { continue; }
      if (shown === 0) {
        var sep = document.createElement('div');
        sep.className = 'sep';
        subEl.appendChild(sep);
      }
      var row = menuRow('用「' + m.name + '」重译');
      row.addEventListener('click', (function (id) {
        return function (e) {
          e.stopPropagation();
          hideMenu();
          sendAction('model:' + id);
        };
      })(m.id));
      subEl.appendChild(row);
      shown++;
    }
  }

  // 页号在绑定时就记下来：window 上的捕获监听先一步收起菜单并把 menuPage 清掉，
  // 等到行自己的 click 执行时再去读就已经是 -1 了。
  function bindAction(row, action, k, bi) {
    row.addEventListener('click', function (e) {
      e.stopPropagation();
      hideMenu();
      send({ t: 'action', i: k, b: bi, a: action });
    });
  }

  function placeMenu(el, x, y) {
    el.style.display = 'block';
    var w = el.offsetWidth;
    var h = el.offsetHeight;
    el.style.left = Math.max(8, Math.min(x, window.innerWidth - w - 8)) + 'px';
    el.style.top = Math.max(8, Math.min(y, window.innerHeight - h - 8)) + 'px';
  }

  function openMenu(k, x, y, bi) {
    if (!menuEl || !subEl) { return; }
    menuPage = k;
    menuEl.textContent = '';
    subEl.textContent = '';

    var re = menuRow('重新翻译', 'sub');
    re.addEventListener('mouseenter', function () {
      var r = re.getBoundingClientRect();
      subEl.style.left = (r.right + 4) + 'px';
      subEl.style.top = r.top + 'px';
      subEl.style.display = 'block';
      // 子菜单伸出右侧时改到左边，免得跑出视口。
      var sw = subEl.offsetWidth;
      if (r.right + 4 + sw > window.innerWidth - 8) {
        subEl.style.left = Math.max(8, r.left - sw - 4) + 'px';
      }
      subEl.style.top = Math.max(8, Math.min(r.top, window.innerHeight - subEl.offsetHeight - 8)) + 'px';
    });
    menuEl.appendChild(re);

    var langs = window.__slangs || [];
    for (var n = 0; n < langs.length; n++) {
      var row = menuRow(langs[n]);
      bindAction(row, 'lang:' + langs[n], k, bi);
      subEl.appendChild(row);
    }

    appendModelRows(subEl, function (a) { send({ t: 'action', i: k, b: bi, a: a }); });

    var sep = document.createElement('div');
    sep.className = 'sep';
    menuEl.appendChild(sep);

    var del = menuRow('删除这个遮罩', 'danger');
    bindAction(del, 'delete', k, bi);
    menuEl.appendChild(del);

    subEl.style.display = 'none';
    placeMenu(menuEl, x, y);
  }

  // 点别处、滚动、缩放、按 Esc 都收起菜单，避免它留在画面上挡字。
  window.addEventListener('click', hideMenu, true);
  window.addEventListener('scroll', hideMenu, true);
  window.addEventListener('resize', hideMenu);
  document.addEventListener('keydown', function (e) {
    if (e.key === 'Escape') { hideMenu(); }
  });

  // 按当前开关画出气泡里的文字：全局「显示原文」或这一枚自己翻过，就显示原文。
  function paintBubble(el) {
    var alt = trOrig || el.classList.contains('alt');
    var text = alt ? (el.dataset.o || el.dataset.t) : (el.dataset.t || el.dataset.o);
    el.textContent = text;
    if (alt) { el.classList.add('orig'); } else { el.classList.remove('orig'); }
  }

  // 气泡字号：按气泡高度取一个与原生浮层接近的比例，再受宽度约束，
  // 宁可小一点也不让它溢出到气泡外面。
  function fitBubbles() {
    var bubbles = viewEl.querySelectorAll('.bub');
    for (var n = 0; n < bubbles.length; n++) {
      var el = bubbles[n];
      var h = el.clientHeight;
      var w = el.clientWidth;
      if (h < 4 || w < 4) { continue; }
      var size = Math.min(Math.max(h * 0.36, 9), 30) * trScale;
      size = Math.min(size, w * 0.42);
      el.style.fontSize = size + 'px';
    }
  }

  // 改某一页的比例。视口上方的高度变化补进滚动位置，别把读者正在看的那一屏顶走。
  // 量的是改动前后的真实盒子高度，所以重复调用时差值自然为 0，不会叠加。
  function applyAspect(k, a) {
    var box = viewEl.querySelector('.pg[data-i="' + k + '"]');
    var img = box ? box.querySelector('img') : null;
    var h0 = box ? box.offsetHeight : 0;
    var c0 = cum[winStart] || 0;
    var y0 = rootEl.scrollTop;
    list[k].a = a;
    recompute();
    // 盒子高度由比例决定：比例一改，页面在文档里也不会等解码再变一次大小。
    if (img) { img.style.aspectRatio = String(a); }
    updateSpacers();
    var c1 = cum[winStart] || 0;
    if (box) {
      var h1 = box.offsetHeight;
      // 盒子顶边压在视口上方时，它变高变矮会把下面的内容顶走，按差值补回来。
      if (h0 !== h1 && box.getBoundingClientRect().top <= 0.5) {
        rootEl.scrollTop = y0 + (h1 - h0);
      }
    } else if (k < winStart && c1 !== c0) {
      // 页不在文档里、又在视口上方：高度变化只体现在顶部占空块上。
      rootEl.scrollTop = y0 + (c1 - c0);
    }
  }

  // 图片落地：比例和预留的不一致时改正这一页。这里只改样式不动 DOM，避免重建节点造成闪烁。
  function learnSize(k, img) {
    if (!img.naturalWidth || !img.naturalHeight) { return; }
    var a = img.naturalWidth / img.naturalHeight;
    if (a > 0.01 && Math.abs(a - ratio(k)) > 0.002) {
      applyAspect(k, a);
    }
    send({ t: 'size', i: k, w: img.naturalWidth, h: img.naturalHeight });
    queue();
  }

  // 宿主预加载时从文件头量出的真实比例：先替这一页把高度撑对，
  // 读者滚过来时解码就不会再改一次盒子高度，条带也就不会为它跳动。
  window.__aspect = function (k, a) {
    if (!(k >= 0) || k >= list.length || !(a > 0.01)) { return; }
    if (Math.abs(a - ratio(k)) <= 0.002) { return; }
    applyAspect(k, Number(a));
  };

  function updateSpacers() {
    if (!list.length) {
      topEl.style.height = '0px';
      botEl.style.height = '0px';
      return;
    }
    topEl.style.height = (cum[winStart] || 0) + 'px';
    botEl.style.height = Math.max(0, totalHeight() - cum[winEnd + 1]) + 'px';
  }

  // 整段换掉文档里的页：跳页、换文档、尺寸变化时用。
  function resetWindow(s, e) {
    var keepY = rootEl.scrollTop;
    viewEl.textContent = '';
    winStart = s;
    winEnd = e;
    var frag = document.createDocumentFragment();
    for (var k = s; k <= e; k++) { frag.appendChild(makePage(k)); }
    viewEl.appendChild(frag);
    updateSpacers();
    // 换节点的这段时间文档总高会短暂变矮，浏览器会把滚动位置夹小；改完立刻放回去。
    if (rootEl.scrollTop !== keepY) { rootEl.scrollTop = keepY; }
    lastRender = Date.now();
    fitBubbles();
  }

  // 只把视口附近的页放进文档，其余高度交给上下两个占位块顶住。
  function render(force) {
    if (!list.length) {
      viewEl.textContent = '';
      winStart = 0;
      winEnd = -1;
      updateSpacers();
      return;
    }

    var i = indexAt(rootEl.scrollTop);
    var lo = Math.max(0, i - 6);
    var hi = Math.min(list.length - 1, i + 12);

    // 先给「马上要看到」的页排上脱离文档的预取，再决定窗口。
    prefetchAhead(i + 1, i + PRE_AHEAD);
    dropPrefetch(lo - 12);

    if (!force && winEnd >= winStart && i >= winStart && i <= winEnd) {
      // 视口所在的页还在文档里：只有贴近窗口边缘时才补页，否则什么都不做。
      if (i > winStart + 1 && i < winEnd - 1) { return; }
      if (lo === winStart && hi === winEnd) { return; }
      extend(lo, hi);
      return;
    }

    resetWindow(lo, hi);
  }

  // 往两端补页、把离视口太远的一侧裁掉。占位块同一次改完，总高度不变，滚动位置就不会跳。
  function extend(lo, hi) {
    // 窗口已经就是这段：什么都不用做。以前这里照样走一遍，结果停在文档末尾时
    // 每帧都在重设占位块，lastRender 被一直刷新，checkEnd 因此永远不敢发「到底了」。
    if (lo === winStart && hi === winEnd) { return; }
    var keepY = rootEl.scrollTop;
    while (lo < winStart) {
      winStart--;
      viewEl.insertBefore(makePage(winStart), viewEl.firstChild);
    }
    while (hi > winEnd) {
      winEnd++;
      viewEl.appendChild(makePage(winEnd));
    }

    var i = indexAt(rootEl.scrollTop);
    while (winEnd - winStart > MAXNODES) {
      if (i - winStart > winEnd - i) {
        if (viewEl.firstChild) { viewEl.removeChild(viewEl.firstChild); }
        winStart++;
      } else {
        if (viewEl.lastChild) { viewEl.removeChild(viewEl.lastChild); }
        winEnd--;
      }
    }

    updateSpacers();
    if (rootEl.scrollTop !== keepY) { rootEl.scrollTop = keepY; }
    lastRender = Date.now();
    fitBubbles();
  }

  function report() {
    if (!list.length) { return; }
    var y = rootEl.scrollTop;
    var i = indexAt(y);
    // 文档滚到底时最后一页往往只露出一条边，按「顶边所在页」算就永远停在
    // 倒数第二页，页码和轨道差一格到顶。到底了直接报最后一页。
    if (atEnd()) { i = list.length - 1; }
    var h = heightOf(i);
    var f = h > 0 ? Math.min(1, Math.max(0, (y - cum[i]) / h)) : 0;
    if (i !== last || Math.abs(f - lastFrac) > 0.02) {
      last = i;
      lastFrac = f;
      send({ t: 'pos', i: i, f: f });
    }
  }

  function queue() {
    if (raf) { return; }
    raf = requestAnimationFrame(function () { raf = 0; report(); render(false); revisitViewport(); });
  }

  function atEnd() {
    return rootEl.scrollTop + rootEl.clientHeight >= rootEl.scrollHeight - 6;
  }

  function checkEnd() {
    var now = Date.now();
    // 刚增删过文档节点或刚跳过页时不算：那时布局还在变，容易误判成到底。
    if (now - lastRender < 600) { return; }
    if (!atEnd()) { return; }
    if (now - endAt < 800) { return; }
    endAt = now;
    send({ t: 'end' });
  }

  // 跳页：先把目标页附近放进文档，再落滚动位置，否则占位块还没改好就被夹回原处。
  window.__go = function (index) {
    if (!list.length) { return; }
    var i = Math.min(Math.max(index, 0), list.length - 1);
    resetWindow(Math.max(0, i - 4), Math.min(list.length - 1, i + 8));
    prefetchAhead(i + 1, i + PRE_AHEAD);
    rootEl.scrollTop = cum[i] + 2;
    render(false);
    queue();
  };

  // 宿主推送一页的气泡：翻译完成时调用。已经显示着的节点就地补上，不必重建文档。
  // 接上下一话时，那些页的气泡跟着一次性补进来。
  window.__trAdd = function (start, arr) {
    if (!arr || !arr.length) { return; }
    for (var n = 0; n < arr.length; n++) {
      TR[start + n] = arr[n] && arr[n].length ? arr[n] : null;
    }
    fitBubbles();
  };

  window.__trSet = function (index, blocks) {
    if (typeof index !== 'number' || index < 0) { return; }
    TR[index] = blocks && blocks.length ? blocks : null;
    var box = viewEl.querySelector('.pg[data-i="' + index + '"]');
    if (!box) { return; }
    var old = box.querySelector('.tr');
    if (old) { box.removeChild(old); }
    box.appendChild(makeTr(index));
    fitBubbles();
  };

  // 翻译层开关、原文开关与外观：和原生浮层的三个开关一一对应。
  window.__trToggle = function (on) {
    trOn = !!on;
    var layers = viewEl.querySelectorAll('.tr');
    for (var n = 0; n < layers.length; n++) {
      layers[n].style.display = trOn ? '' : 'none';
    }
  };

  window.__trOpts = function (opts) {
    if (!opts) { return; }
    if (typeof opts.o === 'boolean') { trOrig = opts.o; }
    if (typeof opts.a === 'number') { trOpacity = opts.a; }
    if (typeof opts.s === 'number') { trScale = opts.s; }
    var bubbles = viewEl.querySelectorAll('.bub');
    for (var n = 0; n < bubbles.length; n++) {
      var el = bubbles[n];
      el.style.setProperty('--a', String(trOpacity));
      paintBubble(el);
    }
    fitBubbles();
  };

  // 翻译状态胶囊：网页是独立的原生表面，宿主画在它上面会被盖住，只能由页面自己画。
  var statusEl = document.getElementById('status');
  var statusText = statusEl ? statusEl.querySelector('.tx') : null;
  var statusSpin = statusEl ? statusEl.querySelector('.sp') : null;
  var statusStop = statusEl ? statusEl.querySelector('.stop') : null;
  if (statusStop) {
    // 网页里的终止按钮：把点击转回宿主，由 ReaderViewModel 取消同一个 CancellationTokenSource。
    statusStop.addEventListener('click', function (ev) {
      ev.preventDefault();
      ev.stopPropagation();
      send({ t: 'cancel' });
    });
  }
  window.__status = function (text, spin) {
    if (!statusEl) { return; }
    var msg = String(text || '');
    if (!msg) { statusEl.classList.remove('on'); return; }
    statusEl.classList.add('on');
    if (statusText) { statusText.textContent = msg; }
    if (statusSpin) { statusSpin.style.display = spin ? '' : 'none'; }
    if (statusStop) { statusStop.style.display = spin ? '' : 'none'; }
  };

  // 结果提示同样由页面画：宿主右下角的 Toast 会被网页这块原生表面整块盖住。
  var toastEl = document.getElementById('toast');
  var toastTimer = 0;
  window.__toast = function (text, err) {
    if (!toastEl) { return; }
    var msg = String(text || '');
    if (!msg) { toastEl.classList.remove('on'); return; }
    toastEl.textContent = msg;
    toastEl.classList.toggle('err', !!err);
    toastEl.classList.add('on');
    if (toastTimer) { clearTimeout(toastTimer); }
    toastTimer = setTimeout(function () { toastEl.classList.remove('on'); toastTimer = 0; }, 4500);
  };

  // 底部进度条与右下角按钮组：画在网页里，宿主只推状态（页码 / 格子缓存标记 / 导航可用性）。
  var trackEl = document.getElementById('track');
  var navCurEl = document.getElementById('navCur');
  var navTotEl = document.getElementById('navTot');
  var navPrevEl = document.getElementById('navPrev');
  var navNextEl = document.getElementById('navNext');
  var navPickEl = document.getElementById('navPick');
  var trackCells = [];

  function layoutTrack(n) {
    if (!trackEl) { return; }
    // 格子间隔随页数自适应：页少时留得开一点，页多时收窄，免得格子被挤成一条连续的线。
    trackEl.style.gap = (n > 0 && n > 160 ? 1.5 : n > 80 ? 2 : 3) + 'px';
    while (trackCells.length > n) { trackEl.removeChild(trackCells.pop()); }
    while (trackCells.length < n) {
      var cell = document.createElement('div');
      cell.className = 'c';
      cell.setAttribute('data-i', String(trackCells.length));
      trackEl.appendChild(cell);
      trackCells.push(cell);
    }
  }

  function paintTrack(st) {
    if (!trackEl) { return; }
    var n = st.n | 0;
    if (n < 0) { n = 0; }
    layoutTrack(n);
    var cur = st.i | 0;
    var cached = st.c || [];
    for (var k = 0; k < trackCells.length; k++) {
      var cell = trackCells[k];
      cell.classList.toggle('cur', k === cur);
      cell.classList.toggle('on', k !== cur && !!cached[k]);
    }
    if (navCurEl) { navCurEl.textContent = String(n > 0 ? Math.min(cur + 1, n) : 0); }
    if (navTotEl) { navTotEl.textContent = String(n); }
    if (navPrevEl) { navPrevEl.disabled = !st.p; }
    if (navNextEl) { navNextEl.disabled = !st.x; }
  }

  // 宿主的推送入口：整块状态覆盖式更新，格子数量变化时重建。
  window.__track = function (st) {
    if (!st) { return; }
    // 明暗跟着宿主切：两套 CSS 变量挂在 body 的 class 上。
    if (typeof st.d === 'boolean') {
      document.body.classList.toggle('dark', st.d);
      document.body.classList.toggle('light', !st.d);
    }
    window.__trackState = { i: st.i | 0, n: st.n | 0, p: !!st.p, x: !!st.x, c: st.c || [] };
    paintTrack(window.__trackState);
  };

  // 进度条格子的悬停提示：格子只有几像素宽，tooltip 只能另起一只 fixed 浮层，按悬停位置现算坐标。
  function showTrackTip(cell, text) {
    var tip = document.getElementById('pickTip');
    if (!tip) { return; }
    tip.textContent = text;
    tip.classList.add('on');
    var r = cell.getBoundingClientRect();
    var w = tip.offsetWidth;
    var h = tip.offsetHeight;
    var x = r.left + r.width / 2 - w / 2;
    x = Math.max(4, Math.min(innerWidth - w - 4, x));
    tip.style.left = Math.round(x) + 'px';
    tip.style.top = Math.round(Math.max(4, r.top - h - 6)) + 'px';
  }

  function hideTrackTip() {
    var tip = document.getElementById('pickTip');
    if (tip) { tip.classList.remove('on'); }
  }

  if (trackEl) {
    trackEl.addEventListener('pointerover', function (ev) {
      var cell = ev.target && ev.target.classList && ev.target.classList.contains('c') ? ev.target : null;
      if (!cell) { return; }
      cell.classList.add('hov');
      // 只在格子上浮出页码提示；右下角的页码表示「现在读到第几页」，不随悬停改变。
      var i = Number(cell.getAttribute('data-i'));
      var n = (window.__trackState && (window.__trackState.n | 0)) || 0;
      showTrackTip(cell, n > 0 ? ('第 ' + (i + 1) + ' / ' + n + ' 页') : ('第 ' + (i + 1) + ' 页'));
    });
    trackEl.addEventListener('pointerout', function (ev) {
      var cell = ev.target && ev.target.classList && ev.target.classList.contains('c') ? ev.target : null;
      if (!cell) { return; }
      // 只在格子之间移动时清掉高亮，提示本身等整条轨道离开再收，
      // 否则相邻格子之间会闪一下。
      cell.classList.remove('hov');
    });
    trackEl.addEventListener('pointerleave', hideTrackTip);
    trackEl.addEventListener('click', function (ev) {
      var cell = ev.target && ev.target.classList && ev.target.classList.contains('c') ? ev.target : null;
      if (!cell) { return; }
      send({ t: 'nav', i: Number(cell.getAttribute('data-i')) });
    });
  }

  var navFavEl = document.getElementById('navFav');
  window.__fav = function (on, can) {
    if (!navFavEl) { return; }
    navFavEl.classList.toggle('on', !!on);
    navFavEl.setAttribute('aria-pressed', on ? 'true' : 'false');
    navFavEl.setAttribute('data-tip', on ? '取消收藏（F）' : '收藏（F）');
    if (typeof can === 'boolean') { navFavEl.style.display = can ? '' : 'none'; }
  };
  if (navFavEl) { navFavEl.addEventListener('click', function () { send({ t: 'key', k: 'fav' }); }); }

  // 超分挡位：常驻下拉按钮，按钮上写当前挡位（关掉时写「关」），菜单里点亮对应项。
  var navSrEl = document.getElementById('navSr');
  var navSrTrigEl = document.getElementById('navSrTrig');
  var navSrMenuEl = document.getElementById('navSrMenu');
  var srLabel = { off: '关', auto: '自动', balanced: '均衡', low: '低分' };
  window.__srState = function (on, tier) {
    if (!navSrEl) { return; }
    var cur = on ? (tier || 'auto') : 'off';
    if (navSrTrigEl) {
      navSrTrigEl.setAttribute('data-tip', on ? '超分：' + (srLabel[cur] || '自动') : '超分：关');
    }
    if (navSrMenuEl) {
      var items = navSrMenuEl.querySelectorAll('.m');
      for (var i = 0; i < items.length; i++) {
        items[i].classList.toggle('on', items[i].getAttribute('data-tier') === cur);
      }
    }
  };
  var srCloseMenu = function () {
    if (navSrMenuEl) { navSrMenuEl.classList.remove('on'); }
    if (navSrTrigEl) { navSrTrigEl.classList.remove('open'); }
  };
  // 悬浮展开：指针在按钮或菜单上时保持打开，离开后稍等一下再收，
  // 这样从按钮挪到菜单的这段空隙不会把菜单关掉。
  var srHoverTimer = 0;
  var srOpenTimer = 0;
  var srOpenMenu = function () {
    clearTimeout(srHoverTimer);
    if (!navSrMenuEl || !navSrTrigEl) { return; }
    navSrMenuEl.classList.add('on');
    navSrTrigEl.classList.add('open');
  };
  var srScheduleClose = function () {
    clearTimeout(srHoverTimer);
    srHoverTimer = setTimeout(srCloseMenu, 220);
  };
  // 先让下置提示停留片刻，再展开菜单（点一下仍然立刻开）。
  var srOpenSoon = function () {
    clearTimeout(srOpenTimer);
    srOpenTimer = setTimeout(srOpenMenu, 500);
  };

  // 超分挡位切换：把已挂上的页面重拉一遍，宿主按开关/挡位在 /p/ 里回原图或 2x。
  window.__sr = function (on, tier) {
    window.__srState(on, tier);
    var stamp = Date.now();
    var imgs = document.querySelectorAll('.pg img');
    for (var i = 0; i < imgs.length; i++) {
      var s = imgs[i].getAttribute('src');
      if (!s) { continue; }
      s = s.replace(/&sr=[^&]*/g, '').replace(/&n=\d+/g, '');
      imgs[i].setAttribute('src', s + '&sr=' + (on ? tier : 'off') + '&n=' + stamp);
    }
  };
  if (window.__favSeed) { window.__fav(window.__favSeed.on, window.__favSeed.can); }
  // 超分下拉：按钮开合菜单，菜单项只把挡位发回宿主，点空白处关掉菜单。
  if (navSrTrigEl && navSrMenuEl) {
    navSrTrigEl.addEventListener('click', function (ev) {
      ev.stopPropagation();
      if (navSrMenuEl.classList.contains('on')) {
        srCloseMenu();
      } else {
        srOpenMenu();
      }
    });
    navSrTrigEl.addEventListener('mouseenter', srOpenSoon);
    navSrTrigEl.addEventListener('mouseleave', function () {
      clearTimeout(srOpenTimer);
      srScheduleClose();
    });
    navSrMenuEl.addEventListener('mouseenter', function () { clearTimeout(srHoverTimer); });
    navSrMenuEl.addEventListener('mouseleave', srScheduleClose);
    navSrMenuEl.addEventListener('click', function (ev) { ev.stopPropagation(); });
    document.addEventListener('click', function () { srCloseMenu(); });
    var srItems = navSrMenuEl.querySelectorAll('.m');
    for (var si = 0; si < srItems.length; si++) {
      srItems[si].addEventListener('click', function () {
        srCloseMenu();
        var tier = this.getAttribute('data-tier');
        if (window.__toast) {
          window.__toast(tier === 'off' ? '超分：关闭' : '超分：' + (srLabel[tier] || '自动'), false);
        }
        send({ t: 'sr', v: tier });
      });
    }
  }
  if (window.__srSeed) { window.__srState(window.__srSeed.on, window.__srSeed.tier); }
  if (navPickEl) { navPickEl.addEventListener('click', function () { send({ t: 'picker' }); }); }
  if (navPrevEl) { navPrevEl.addEventListener('click', function () { send({ t: 'key', k: 'prevchapter' }); }); }
  if (navNextEl) { navNextEl.addEventListener('click', function () { send({ t: 'key', k: 'nextchapter' }); }); }

  // 章节选择弹层：清单与当前项由宿主推来（window.__picker），页面自己画。
  // 读者点一条就把原始章节索引送回宿主，由宿主决定怎么换话。
  var pickerEl = document.getElementById('picker');
  var pickListEl = document.getElementById('pickList');
  var pickSumEl = document.getElementById('pickSum');
  var pickSearchEl = document.getElementById('pickSearch');
  var pickerData = null;
  var pickerMode = 0; // 0 = 方块，1 = 列表；与原生弹层的视图切换对应

  var pickTipEl = document.getElementById('pickTip');

  // 方块格的提示：格子自己带 overflow 裁剪，tooltip 只能另起一只 fixed 浮层，按悬停位置现算坐标。
  function pickerTip(node, text) {
    if (!pickTipEl || !text) { return; }
    node.addEventListener('mouseenter', function () {
      pickTipEl.textContent = text;
      pickTipEl.classList.add('on');
      var r = node.getBoundingClientRect();
      var w = pickTipEl.offsetWidth;
      var h = pickTipEl.offsetHeight;
      var x = r.left + r.width / 2 - w / 2;
      x = Math.max(4, Math.min(innerWidth - w - 4, x));
      var y = r.top - h - 6;
      if (y < 4) { y = r.bottom + 6; }
      pickTipEl.style.left = Math.round(x) + 'px';
      pickTipEl.style.top = Math.round(y) + 'px';
    });
    node.addEventListener('mouseleave', function () { pickTipEl.classList.remove('on'); });
  }

  function pickerRow(it) {
    var row = document.createElement('div');
    row.className = 'it2' + (it.c ? ' cur' : '');
    row.setAttribute('data-i', String(it.i));
    var no = document.createElement('span');
    no.className = 'no';
    no.textContent = it.n;
    var tx = document.createElement('span');
    tx.className = 'tx';
    tx.textContent = it.t;
    row.appendChild(no);
    row.appendChild(tx);
    if (it.c) {
      var now = document.createElement('span');
      now.className = 'now';
      now.textContent = '当前';
      row.appendChild(now);
    }
    row.addEventListener('click', function () {
      var index = Number(row.getAttribute('data-i'));
      pickerClose();
      send({ t: 'chapter', i: index });
    });
    return row;
  }

  // 方块视图：和原生 chaptersquare 一样只显示短号，已读的弱化一点。
  function pickerSquare(it) {
    var sq = document.createElement('div');
    sq.className = 'sq' + (it.c ? ' cur' : '') + (it.r ? ' read' : '');
    sq.setAttribute('data-i', String(it.i));
    sq.textContent = it.s || it.n;
    pickerTip(sq, it.h || it.t);
    sq.addEventListener('click', function () {
      var index = Number(sq.getAttribute('data-i'));
      pickerClose();
      send({ t: 'chapter', i: index });
    });
    return sq;
  }

  function pickerRender() {
    if (!pickListEl) { return null; }
    var q = pickSearchEl ? pickSearchEl.value.trim().toLowerCase() : '';
    pickListEl.textContent = '';
    if (pickTipEl) { pickTipEl.classList.remove('on'); }
    pickListEl.className = pickerMode === 1 ? 'ls' : 'ls grid';
    var items = pickerData && pickerData.list ? pickerData.list : [];
    var shown = 0;
    var current = null;
    for (var k = 0; k < items.length; k++) {
      var it = items[k];
      var label = String(it.n) + ' ' + String(it.t);
      if (q && label.toLowerCase().indexOf(q) < 0) { continue; }
      var row = pickerMode === 1 ? pickerRow(it) : pickerSquare(it);
      pickListEl.appendChild(row);
      if (it.c) { current = row; }
      shown++;
    }
    if (!shown) {
      var empty = document.createElement('div');
      empty.className = 'empty';
      empty.textContent = '没有匹配的章节';
      pickListEl.appendChild(empty);
    }
    if (pickSumEl) { pickSumEl.textContent = pickerData && pickerData.s ? pickerData.s : ''; }
    return current;
  }

  // 弹层底边贴着右下角按钮组的顶边：按钮组的高度随页码位数和按钮内容变化，硬编码间距对不准。
  function pickerPlace() {
    if (!pickerEl) { return; }
    var sheet = pickerEl.querySelector('.sheet');
    var nav = document.getElementById('nav');
    if (!sheet) { return; }
    var gap = 10;
    var navTop = nav ? nav.getBoundingClientRect().top : innerHeight - 232;
    var bottom = Math.max(24, innerHeight - navTop + gap);
    sheet.style.bottom = Math.round(bottom) + 'px';
    sheet.style.maxHeight = Math.max(200, Math.min(600, innerHeight * 0.7, innerHeight - bottom - 12)) + 'px';
  }

  function pickerClose() {
    if (!pickerEl) { return; }
    pickerEl.classList.remove('on');
    if (pickTipEl) { pickTipEl.classList.remove('on'); }
  }

  window.__picker = function (data) {
    if (!pickerEl) { return; }
    pickerData = data || null;
    pickerMode = data && data.g === 0 ? 1 : 0;
    pickerEl.classList.toggle('grid', pickerMode === 0);
    pickerEl.classList.toggle('list', pickerMode === 1);
    if (pickSearchEl) { pickSearchEl.value = ''; }
    var current = pickerRender();
    pickerPlace();
    pickerEl.classList.add('on');
    if (current) { current.scrollIntoView({ block: 'center' }); }
    if (pickSearchEl) { setTimeout(function () { pickSearchEl.focus(); }, 30); }
  };

  window.__pickerClose = pickerClose;

  if (pickerEl) {
    var pickVeil = pickerEl.querySelector('.veil');
    if (pickVeil) { pickVeil.addEventListener('click', pickerClose); }
    var pickCloseEl = document.getElementById('pickClose');
    if (pickCloseEl) { pickCloseEl.addEventListener('click', pickerClose); }
    var pickModeEl = document.getElementById('pickMode');
    if (pickModeEl) {
      pickModeEl.addEventListener('click', function () {
        pickerMode = pickerMode === 1 ? 0 : 1;
        pickerEl.classList.toggle('grid', pickerMode === 0);
        pickerEl.classList.toggle('list', pickerMode === 1);
        var cur = pickerRender();
        if (cur) { cur.scrollIntoView({ block: 'center' }); }
        send({ t: 'pickmode', g: pickerMode === 0 ? 1 : 0 });
      });
    }
    if (pickSearchEl) { pickSearchEl.addEventListener('input', pickerRender); }
    window.addEventListener('resize', function () {
      if (pickerEl.classList.contains('on')) { pickerPlace(); }
    });
  }

  window.__append = function (items) {
    if (!items || !items.length) { return; }
    for (var k = 0; k < items.length; k++) {
      list.push({ a: items[k].a > 0.01 ? items[k].a : 0.695 });
    }
    recompute();
    updateSpacers();
    queue();
  };

  // 图片宽度：缩放整话的页面列。--wk 同时改 #view 的 max-width，W 重新量出来，
  // 滚动位置按「当前页 + 页内比例」落回去，不会因为缩放跳页。
  function applyImageWidth(pct) {
    var p = Math.max(30, Math.min(150, Number(pct) || 100));
    document.documentElement.style.setProperty('--wk', (p / 100).toFixed(3));
    var txt = document.getElementById('widTxt');
    if (txt) { txt.textContent = '图片宽度 ' + Math.round(p) + '%'; }
    var rng = document.getElementById('widRng');
    if (rng && Math.abs(parseFloat(rng.value) - p) > 0.5) { rng.value = String(p); }
    var top = rootEl.scrollTop;
    var i = list.length ? indexAt(top) : 0;
    var f = list.length ? (top - cum[i]) / (heightOf(i) || 1) : 0;
    measure();
    updateSpacers();
    if (list.length) { rootEl.scrollTop = cum[i] + f * heightOf(i); }
    queue();
  }
  window.__imgW = applyImageWidth;

  // Ctrl+滚轮：临时缩放列宽，并把新百分比报回宿主（宿主只当临时值用）。
  document.addEventListener('wheel', function (e) {
    if (!e.ctrlKey) { return; }
    e.preventDefault();
    var pct = Math.max(20, Math.min(150, Math.round(__imgWPercent()) + (e.deltaY < 0 ? 5 : -5)));
    applyImageWidth(pct);
    send({ t: 'imgw', v: pct });
  }, { passive: false });

  function __imgWPercent() {
    var v = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--wk'));
    return isFinite(v) && v > 0 ? v * 100 : 100;
  }

  function measure() {
    // 列宽的 920px 上限已经写进 #view 的 max-width（随 --wk 缩放），这里只量实际宽度。
    W = viewEl.clientWidth || document.body.clientWidth || MAXW;
    if (W <= 0) { W = MAXW; }
    recompute();
  }

  var rz = 0;
  window.addEventListener('resize', function () {
    clearTimeout(rz);
    rz = setTimeout(function () {
      var i = list.length ? indexAt(rootEl.scrollTop) : 0;
      var f = list.length ? (rootEl.scrollTop - cum[i]) / (heightOf(i) || 1) : 0;
      measure();
      render(true);
      if (list.length) { rootEl.scrollTop = cum[i] + f * heightOf(i); }
      queue();
    }, 120);
  });

  window.addEventListener('scroll', function () {
    // 滚动当下就把前面一截排进预取队列：raf 里的 render 要等一帧，快速滚动时
    // 那一帧往往已经错过好几页，图片就来不及落地（看到空白，再滚一点才出现）。
    var now = indexAt(rootEl.scrollTop);
    prefetchAhead(now + 1, now + PRE_AHEAD);
    queue();
    checkEnd();
  }, { passive: true });

  // 键盘焦点在网页里时，按键由浏览器处理：这里把阅读器自己的快捷键送回宿主。
  document.addEventListener('keydown', function (e) {
    // 章节弹层开着时它是模态的：只认 Esc，别的键不往下传，免得误触发换话或翻页。
    if (pickerEl && pickerEl.classList.contains('on')) {
      if (e.key === 'Escape') {
        e.preventDefault();
        pickerClose();
      }
      return;
    }
    if (e.ctrlKey || e.altKey || e.metaKey) { return; }
    var keys = { 'Escape': 'escape', '[': 'prevchapter', ']': 'nextchapter', 'c': 'chrome', 'l': 'picker', 't': 'translate' };
    var name = keys[e.key];
    if (name === 'picker') { send({ t: 'picker' }); return; }
    if (name) { send({ t: 'key', k: name }); }
  });

  if (window.__imgWSeed) { applyImageWidth(window.__imgWSeed); }
  window.__imgWSeed = null;

  var seed = window.__pages || [];
  window.__pages = null;
  for (var n = 0; n < seed.length; n++) { list.push({ a: seed[n].a > 0.01 ? seed[n].a : 0.695 }); }
  measure();

  // 进度条与按钮组先按宿主给的种子画一次，之后的更新都走 window.__track。
  if (window.__track) { window.__track(window.__trackSeed || null); }
  window.__trackSeed = null;
  render(true);

  var match = /^#p=(\d+)/.exec(window.location.hash || '');
  if (match) { window.__go(Number(match[1])); }

  queue();
  send({t:'ready'});
})();
</script>
""";

    /// <summary>
    /// 把一页的气泡序列化给网页。属性名用单字母，几百个气泡塞进 HTML 时体积明显小；
    /// 没有气泡的页写 null，脚本按假值跳过。
    /// </summary>
    public static string BlocksJson(IReadOnlyList<WebtoonWebBlock>? blocks)
    {
        if (blocks is not { Count: > 0 })
        {
            return "null";
        }

        var builder = new StringBuilder(blocks.Count * 96);
        builder.Append('[');
        for (var i = 0; i < blocks.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            var block = blocks[i];
            builder.Append("{\"x\":").Append(Num(block.X))
                .Append(",\"y\":").Append(Num(block.Y))
                .Append(",\"w\":").Append(Num(block.W))
                .Append(",\"h\":").Append(Num(block.H))
                .Append(",\"o\":").Append(JsonText.Str(block.O ?? string.Empty))
                .Append(",\"t\":").Append(JsonText.Str(block.T ?? string.Empty))
                .Append(",\"k\":").Append(JsonText.Str(block.K ?? "speech"))
                .Append(",\"i\":").Append(block.I)
                .Append('}');
        }

        builder.Append(']');
        return builder.ToString();
    }

    private static string Num(double value)
    {
        return value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>从取图查询串里取出文档代号（<c>g=</c>），没有就返回 null。</summary>
    private static long? ParseGeneration(string query)
    {
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (pair.StartsWith("g=", StringComparison.Ordinal)
                && long.TryParse(pair[2..], out var generation))
            {
                return generation;
            }
        }

        return null;
    }

    private static string ContentTypeOf(byte[] bytes)
    {
        if (bytes.Length > 12 && bytes[0] == 0x89 && bytes[1] == 0x50)
        {
            return "image/png";
        }

        if (bytes.Length > 12 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            return "image/jpeg";
        }

        if (bytes.Length > 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F')
        {
            return "image/webp";
        }

        if (bytes.Length > 12 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
        {
            return "image/gif";
        }

        return "application/octet-stream";
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _cts.Cancel();
            _listener.Stop();
        }
        catch
        {
            // 关闭失败不影响退出。
        }

        if (_loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch
            {
                // 同上。
            }
        }

        _cts.Dispose();
    }
}
