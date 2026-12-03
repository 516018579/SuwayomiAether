using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Suwayomi.Client.Models;

namespace Suwayomi.Client.Services;

public sealed class SuwayomiException : Exception
{
    public SuwayomiException(string message) : base(message)
    {
    }
}

/// <summary>
/// Suwayomi（Tachidesk）服务器的 GraphQL 客户端。
/// 解析器刻意写得宽容：较新的服务器返回 *NodeList 容器
/// （{ nodes, totalCount }），较旧的服务器则返回普通数组。
/// </summary>
public sealed class SuwayomiApi
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HttpClient _http = CreateClient();
    private string _baseUrl = "http://localhost:4567";
    private string? _auth;

    public string BaseUrl => _baseUrl;

    public bool Configured { get; private set; }

    private static HttpClient CreateClient() => new()
    {
        // 超时是在 PostAsync 里按请求设置的：在冷门扩展上，图源拉取可能耗时数分钟，
        // 因此共享客户端不能把请求掐断。
        Timeout = System.Threading.Timeout.InfiniteTimeSpan
    };

    public void Configure(string baseUrl, string? username = null, string? password = null)
    {
        var normalized = NormalizeBase(baseUrl);
        var auth = string.IsNullOrEmpty(username) ? null : username + ":" + password;

        // 几乎每次操作前都会调用 Configure。以前每次都重建客户端，
        // 会把并发请求仍在使用的 HttpClient 释放掉，表现为请求被取消、
        // 阅读器空白。只在确有变化时才重建。
        if (Configured && normalized == _baseUrl && auth == _auth)
        {
            return;
        }

        _auth = auth;
        _baseUrl = normalized;
        var client = CreateClient();
        if (!string.IsNullOrEmpty(username))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        }

        var old = Interlocked.Exchange(ref _http, client);
        try
        {
            old.Dispose();
        }
        catch
        {
            // 忽略
        }

        Configured = true;
    }

    public static string NormalizeBase(string? url)
    {
        var value = (url ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(value))
        {
            return "http://localhost:4567";
        }

        if (!value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            value = "http://" + value;
        }

        return value.TrimEnd('/');
    }

    public string AbsoluteUrl(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative))
        {
            return string.Empty;
        }

        if (relative.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return relative;
        }

        return relative.StartsWith('/') ? _baseUrl + relative : _baseUrl + "/" + relative;
    }

    // ------------------------------------------------------------------ 传输

    /// <summary>普通查询的默认预算；图源拉取会要求大得多的预算。</summary>
    private const int DefaultTimeoutSeconds = 35;

    private async Task<JsonElement> PostAsync(
        string query,
        Dictionary<string, object?>? variables,
        CancellationToken ct,
        int timeoutSeconds = DefaultTimeoutSeconds)
    {
        // 冷启动的图源拉取（fetchMangaAndChapters / fetchChapterPages）确实要花上几分钟，
        // 所以预算按请求设置，而不是放在共享的 HttpClient 上。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutSeconds > 0)
        {
            budget.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        }

        var token = budget.Token;
        // 变量树由匿名对象拼成，源生成上下文表达不了这种形态；这里用 JsonText 手写，
        // 既有和 STJ 一样的转义，又不会落到 NativeAOT 下被裁掉的反射序列化上。
        var payload = JsonText.Serialize(new Dictionary<string, object?>
        {
            ["query"] = query,
            ["variables"] = variables
        });

        HttpResponseMessage response;
        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            response = await _http.PostAsync(_baseUrl + "/api/graphql", content, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SuwayomiException($"服务器响应超时（{timeoutSeconds} 秒），请稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            throw new SuwayomiException($"无法连接 Suwayomi 服务器：{ex.Message}");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new SuwayomiException($"服务器返回 {(int)response.StatusCode}：{Truncate(body)}");
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                throw new SuwayomiException("服务器返回了无法解析的响应。");
            }

            using (doc)
            {
                var root = doc.RootElement.Clone();
                if (root.TryGetProperty("errors", out var errors) &&
                    errors.ValueKind == JsonValueKind.Array &&
                    errors.GetArrayLength() > 0)
                {
                    var first = errors[0];
                    var message = first.TryGetProperty("message", out var m) ? m.GetString() : null;
                    throw new SuwayomiException($"GraphQL 错误：{message ?? "未知错误"}");
                }

                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    throw new SuwayomiException("服务器响应缺少 data 字段。");
                }

                return data.Clone();
            }
        }
    }

    private static string Truncate(string value) =>
        value.Length <= 200 ? value : value[..200] + "…";

    // ------------------------------------------------------------------ 查询

    public async Task<ServerInfo> TestConnectionAsync(CancellationToken ct = default)
    {
        // __typename 在每个 GraphQL 服务器上都合法，因此这是最稳妥的探测手段。
        var data = await PostAsync("query { __typename }", null, ct).ConfigureAwait(false);
        _ = data;

        var version = string.Empty;
        var name = "Suwayomi";
        try
        {
            var about = await PostAsync("query { aboutServer { name version } }", null, ct).ConfigureAwait(false);
            if (about.TryGetProperty("aboutServer", out var a))
            {
                if (a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    name = n.GetString() ?? name;
                }

                if (a.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                {
                    version = v.GetString() ?? string.Empty;
                }
            }
        }
        catch
        {
            // aboutServer 只是可选信息。
        }

        return new ServerInfo { Name = name, Version = version, Reachable = true };
    }

    public async Task<IReadOnlyList<Manga>> GetLibraryAsync(CancellationToken ct = default)
    {
        const string primary = """
            query Library {
              mangas(condition: { inLibrary: true }) {
                totalCount
                nodes {
                  id title url thumbnailUrl author artist description genre status inLibrary unreadCount
                  latestUploadedChapter { id name chapterNumber uploadDate }
                  source { id displayName baseUrl }
                }
              }
            }
            """;

        const string fallback = """
            query Library {
              mangas(condition: { inLibrary: true }) {
                totalCount
                nodes {
                  id title thumbnailUrl author artist description genre status inLibrary unreadCount
                  latestUploadedChapter { id name chapterNumber uploadDate }
                }
              }
            }
            """;

        var data = await QueryWithFallbackAsync(primary, fallback, null, ct).ConfigureAwait(false);
        if (!data.TryGetProperty("mangas", out var container))
        {
            return [];
        }

        var list = new List<Manga>();
        foreach (var node in EnumerateNodes(container))
        {
            list.Add(ReadManga(node));
        }

        return list;
    }

    public async Task<Manga?> GetMangaAsync(int id, CancellationToken ct = default)
    {
        const string query = """
            query Manga($id: Int!) {
              manga(id: $id) {
                id title url thumbnailUrl author artist description genre status inLibrary unreadCount
                latestUploadedChapter { id name chapterNumber uploadDate }
                source { id displayName baseUrl }
              }
            }
            """;

        var data = await PostAsync(query, JsonText.Obj(("id", id)), ct).ConfigureAwait(false);
        return data.TryGetProperty("manga", out var node) && node.ValueKind == JsonValueKind.Object
            ? ReadManga(node)
            : null;
    }

    /// <summary>服务器记录为已读的一个章节。</summary>
    public sealed record ChapterHistoryItem(
        int ChapterId,
        string ChapterName,
        double ChapterNumber,
        int PageCount,
        int MangaId,
        string MangaTitle,
        string? ThumbnailUrl,
        string? SourceName,
        int LastPageRead,
        System.DateTimeOffset ReadAt);

    /// <summary>
    /// 直接取自服务器的阅读历史：lastReadAt 非零的章节，最新的在前。
    /// 服务器不接受 filter / order 参数时返回空列表。
    /// </summary>
    public async Task<IReadOnlyList<ChapterHistoryItem>> GetHistoryAsync(int limit = 60, int offset = 0, CancellationToken ct = default)
    {
        const string primary = """
            query History($limit: Int!, $offset: Int!) {
              chapters(
                filter: { lastReadAt: { greaterThan: "0" } }
                order: [{ by: LAST_READ_AT, byType: DESC }]
                first: $limit
                offset: $offset
              ) {
                nodes {
                  id name chapterNumber pageCount mangaId lastPageRead lastReadAt
                  manga { id title thumbnailUrl source { displayName } }
                }
              }
            }
            """;

        const string fallback = """
            query History($limit: Int!, $offset: Int!) {
              chapters(filter: { lastReadAt: { greaterThan: "0" } }, first: $limit, offset: $offset) {
                nodes {
                  id name chapterNumber pageCount mangaId lastPageRead lastReadAt
                  manga { id title thumbnailUrl source { displayName } }
                }
              }
            }
            """;

        List<JsonElement> nodes;
        try
        {
            var data = await PostAsync(primary, JsonText.Obj(("limit", limit), ("offset", offset)), ct).ConfigureAwait(false);
            nodes = data.TryGetProperty("chapters", out var box)
                ? EnumerateNodes(box).ToList()
                : [];
        }
        catch (SuwayomiException)
        {
            try
            {
                var data = await PostAsync(fallback, JsonText.Obj(("limit", limit), ("offset", offset)), ct).ConfigureAwait(false);
                nodes = data.TryGetProperty("chapters", out var box)
                    ? EnumerateNodes(box).ToList()
                    : [];
            }
            catch (SuwayomiException)
            {
                return [];
            }
        }

        var items = new List<ChapterHistoryItem>(nodes.Count);
        foreach (var node in nodes)
        {
            var readAt = ReadLong(node, "lastReadAt");
            if (readAt <= 0)
            {
                continue;
            }

            var title = string.Empty;
            string? thumb = null;
            string? sourceName = null;
            if (node.TryGetProperty("manga", out var manga) && manga.ValueKind == JsonValueKind.Object)
            {
                title = ReadString(manga, "title") ?? string.Empty;
                thumb = AbsoluteUrl(ReadString(manga, "thumbnailUrl"));
                if (manga.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object)
                {
                    sourceName = ReadString(src, "displayName");
                }
            }

            items.Add(new ChapterHistoryItem(
                (int)ReadLong(node, "id"),
                ReadString(node, "name") ?? string.Empty,
                ReadLong(node, "chapterNumber"),
                (int)ReadLong(node, "pageCount"),
                (int)ReadLong(node, "mangaId"),
                title,
                thumb,
                sourceName,
                (int)ReadLong(node, "lastPageRead"),
                System.DateTimeOffset.FromUnixTimeSeconds(readAt)));
        }

        return items.OrderByDescending(i => i.ReadAt).ToList();
    }

    /// <summary>
    /// 某部漫画的章节列表。仅因图源搜索而被发现的漫画，服务器上还没有章节——
    /// 客户端必须请服务器去抓取，否则每个浏览过的标题在详情页上都会是空列表。
    /// </summary>
    public async Task<IReadOnlyList<Chapter>> GetChaptersAsync(int mangaId, CancellationToken ct = default)
    {
        var chapters = await QueryChaptersAsync(mangaId, ct).ConfigureAwait(false);
        if (chapters.Count > 0)
        {
            return chapters;
        }

        try
        {
            var fetched = await FetchMangaChaptersAsync(mangaId, ct).ConfigureAwait(false);
            if (fetched.Count > 0)
            {
                return fetched;
            }
        }
        catch (SuwayomiException)
        {
            // 图源可能不可达；退下去再试一次读取。
        }

        return await QueryChaptersAsync(mangaId, ct).ConfigureAwait(false);
    }

    /// <summary>请服务器从其图源拉取该漫画（含章节列表）。</summary>
    public async Task<IReadOnlyList<Chapter>> FetchMangaChaptersAsync(int mangaId, CancellationToken ct = default)
    {
        const string mutation = """
            mutation Fetch($id: Int!) {
              fetchMangaAndChapters(input: { id: $id, fetchManga: true, fetchChapters: true }) {
                chapters { id name chapterNumber scanlator uploadDate sourceOrder pageCount
                           isRead lastPageRead isDownloaded mangaId }
              }
            }
            """;

        // 在冷门扩展上，从图源拉取漫画的章节列表很慢。
        var data = await PostAsync(mutation, JsonText.Obj(("id", mangaId)), ct, 180).ConfigureAwait(false);
        if (!data.TryGetProperty("fetchMangaAndChapters", out var payload) ||
            !payload.TryGetProperty("chapters", out var arr))
        {
            return [];
        }

        return EnumerateNodes(arr).Select(ReadChapter).Where(c => c is not null).Select(c => c!).ToList();
    }

    private async Task<IReadOnlyList<Chapter>> QueryChaptersAsync(int mangaId, CancellationToken ct)
    {
        const string primary = """
            query Chapters($mangaId: Int!) {
              chapters(condition: { mangaId: $mangaId }) {
                totalCount
                nodes {
                  id name chapterNumber scanlator uploadDate sourceOrder pageCount
                  isRead lastPageRead isDownloaded mangaId
                }
              }
            }
            """;

        const string fallback = """
            query Chapters($mangaId: Int!) {
              manga(id: $mangaId) {
                chapters {
                  nodes {
                    id name chapterNumber scanlator uploadDate sourceOrder pageCount
                    isRead lastPageRead isDownloaded mangaId
                  }
                }
              }
            }
            """;

        JsonElement data;
        IReadOnlyList<JsonElement> nodes;
        try
        {
            data = await PostAsync(primary, JsonText.Obj(("mangaId", mangaId)), ct).ConfigureAwait(false);
            nodes = data.TryGetProperty("chapters", out var container)
                ? EnumerateNodes(container).ToList()
                : [];
        }
        catch (SuwayomiException)
        {
            data = await PostAsync(fallback, JsonText.Obj(("mangaId", mangaId)), ct).ConfigureAwait(false);
            nodes = data.TryGetProperty("manga", out var manga) &&
                    manga.TryGetProperty("chapters", out var container)
                ? EnumerateNodes(container).ToList()
                : [];
        }

        return nodes.Select(ReadChapter).Where(c => c is not null).Select(c => c!).ToList();
    }

    public async Task<IReadOnlyList<Category>> GetCategoriesAsync(CancellationToken ct = default)
    {
        try
        {
            var data = await PostAsync("query { categories { id name order } }", null, ct).ConfigureAwait(false);
            if (!data.TryGetProperty("categories", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            return arr.EnumerateArray().Select(c => new Category
            {
                Id = c.TryGetProperty("id", out var i) ? i.GetInt32() : 0,
                Name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                Order = c.TryGetProperty("order", out var o) ? o.GetInt32() : 0
            }).OrderBy(c => c.Order).ToList();
        }
        catch (SuwayomiException)
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<SourceInfo>> GetSourcesAsync(CancellationToken ct = default)
    {
        // 在当前服务器上 Sources 是 NodeList（{ nodes }），在旧服务器上是普通数组。
        const string primary = """
            query { sources { nodes { id name displayName lang iconUrl supportsLatest isNsfw } } }
            """;

        const string fallback = """
            query { sources { nodes { id name lang } } }
            """;

        try
        {
            var data = await QueryWithFallbackAsync(primary, fallback, null, ct).ConfigureAwait(false);
            if (!data.TryGetProperty("sources", out var container))
            {
                return [];
            }

            return EnumerateNodes(container).Select(s => new SourceInfo
            {
                Id = ReadLong(s, "id"),
                Name = ReadString(s, "name") ?? "",
                DisplayName = ReadString(s, "displayName") ?? ReadString(s, "name") ?? "",
                Lang = ReadString(s, "lang") ?? "",
                IconUrl = ReadString(s, "iconUrl"),
                SupportsLatest = ReadBool(s, "supportsLatest"),
                IsNsfw = ReadBool(s, "isNsfw")
            }).OrderBy(s => LangRank(s.Lang)).ThenBy(s => s.IsNsfw).ThenBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (SuwayomiException)
        {
            return [];
        }
    }

    /// <summary>按实用程度给图源语言排序：中文、英文、日文优先。</summary>
    private static int LangRank(string? lang)
    {
        var value = (lang ?? "").ToLowerInvariant();
        return value switch
        {
            "zh" or "zh-hans" or "zh_cn" or "zh-cn" => 0,
            "zh-hant" or "zh-tw" or "zh_hk" => 1,
            "en" => 2,
            "ja" => 3,
            "" or "localsourcelang" or "all" => 4,
            _ => 5
        };
    }

    public async Task<IReadOnlyList<ExtensionInfo>> GetExtensionsAsync(CancellationToken ct = default)
    {
        // 较新的服务器把 extensions 暴露为 NodeList（{ nodes }）；较旧的则是普通数组。
        const string primary = """
            query {
              extensions {
                nodes { pkgName name versionName lang isInstalled hasUpdate isNsfw iconUrl }
              }
            }
            """;

        const string fallback = """
            query {
              extensions {
                pkgName name versionName lang isInstalled hasUpdate isNsfw iconUrl
              }
            }
            """;

        try
        {
            var data = await QueryWithFallbackAsync(primary, fallback, null, ct).ConfigureAwait(false);
            if (!data.TryGetProperty("extensions", out var container))
            {
                return [];
            }

            return EnumerateNodes(container).Select(e => new ExtensionInfo
            {
                PkgName = ReadString(e, "pkgName") ?? "",
                Name = ReadString(e, "name") ?? "",
                VersionName = ReadString(e, "versionName") ?? "",
                Lang = ReadString(e, "lang") ?? "",
                IconUrl = AbsoluteUrl(ReadString(e, "iconUrl")),
                IsInstalled = ReadBool(e, "isInstalled"),
                HasUpdate = ReadBool(e, "hasUpdate"),
                IsNsfw = ReadBool(e, "isNsfw")
            }).OrderByDescending(e => e.HasUpdate).ThenByDescending(e => e.IsInstalled).ThenBy(e => e.Name).ToList();
        }
        catch (SuwayomiException)
        {
            return [];
        }
    }

    /// <summary>
    /// 安装、卸载或更新单个扩展。服务器把这三件事都通过
    /// <c>updateExtension(input: {id, patch})</c> 暴露，其中 patch 携带布尔标志。
    /// </summary>
    public async Task<ExtensionInfo?> SetExtensionStateAsync(
        string pkgName,
        bool? install = null,
        bool? uninstall = null,
        bool? update = null,
        CancellationToken ct = default)
    {
        const string mutation = """
            mutation Change($input: UpdateExtensionInput!) {
              updateExtension(input: $input) {
                extension { pkgName name versionName lang isInstalled hasUpdate isNsfw iconUrl }
              }
            }
            """;

        var patch = new Dictionary<string, object?>();
        if (install is { } i) patch["install"] = i;
        if (uninstall is { } u) patch["uninstall"] = u;
        if (update is { } up) patch["update"] = up;

        var variables = JsonText.Obj(("input", JsonText.Obj(("id", pkgName), ("patch", patch))));
        var data = await PostAsync(mutation, variables, ct).ConfigureAwait(false);
        if (!data.TryGetProperty("updateExtension", out var payload)
            || !payload.TryGetProperty("extension", out var ext)
            || ext.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new ExtensionInfo
        {
            PkgName = ReadString(ext, "pkgName") ?? pkgName,
            Name = ReadString(ext, "name") ?? "",
            VersionName = ReadString(ext, "versionName") ?? "",
            Lang = ReadString(ext, "lang") ?? "",
            IconUrl = AbsoluteUrl(ReadString(ext, "iconUrl")),
            IsInstalled = ReadBool(ext, "isInstalled"),
            HasUpdate = ReadBool(ext, "hasUpdate"),
            IsNsfw = ReadBool(ext, "isNsfw")
        };
    }

    /// <summary>批量更新：对所有有更新的扩展只发一次 mutation。</summary>
    public async Task UpdateExtensionsAsync(IEnumerable<string> pkgNames, CancellationToken ct = default)
    {
        const string mutation = """
            mutation Bulk($input: UpdateExtensionsInput!) {
              updateExtensions(input: $input) { clientMutationId }
            }
            """;

        var variables = JsonText.Obj(("input", JsonText.Obj(
            ("ids", pkgNames.ToArray()),
            ("patch", JsonText.Obj(("update", true))))));
        await PostAsync(mutation, variables, ct).ConfigureAwait(false);
    }

    /// <summary>请服务器刷新其扩展仓库索引。</summary>
    public async Task FetchExtensionsAsync(CancellationToken ct = default)
    {
        const string mutation = """
            mutation Refresh { fetchExtensions(input: {}) { clientMutationId } }
            """;

        try
        {
            await PostAsync(mutation, null, ct).ConfigureAwait(false);
        }
        catch (SuwayomiException)
        {
            // 较旧的服务器可能拒绝空 input；无需处理。
        }
    }

    public async Task<IReadOnlyList<Manga>> SearchSourceAsync(
        long sourceId,
        string query,
        int page = 1,
        CancellationToken ct = default)
    {
        // 较新的服务器把输入字段从 sourceId 改名为 source。
        const string primary = """
            mutation Search($source: LongString!, $query: String!, $page: Int!, $type: FetchSourceMangaType!) {
              fetchSourceManga(input: { source: $source, query: $query, page: $page, type: $type }) {
                mangas { id title thumbnailUrl author artist description genre status inLibrary }
                hasNextPage
              }
            }
            """;

        const string fallback = """
            mutation Search($sourceId: LongString!, $query: String!, $page: Int!, $type: FetchSourceMangaType!) {
              fetchSourceManga(input: { sourceId: $sourceId, query: $query, page: $page, type: $type }) {
                mangas { id title thumbnailUrl author artist description genre status inLibrary }
                hasNextPage
              }
            }
            """;

        var variables = JsonText.Obj(
            ("sourceId", sourceId.ToString()),
            ("source", sourceId.ToString()),
            ("query", query),
            ("page", page),
            ("type", string.IsNullOrWhiteSpace(query) ? "POPULAR" : "SEARCH"));

        // 搜索会打到图源自己的站点，可能卡住。
        var data = await QueryWithFallbackAsync(primary, fallback, variables, ct, 90).ConfigureAwait(false);

        if (!data.TryGetProperty("fetchSourceManga", out var payload) ||
            !payload.TryGetProperty("mangas", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return arr.EnumerateArray().Select(ReadManga).ToList();
    }

    public async Task<IReadOnlyList<string>> FetchChapterPagesAsync(
        int chapterId,
        CancellationToken ct = default)
    {
        const string mutation = """
            mutation Pages($chapterId: Int!) {
              fetchChapterPages(input: { chapterId: $chapterId }) {
                pages
                chapter { id pageCount }
              }
            }
            """;

        // 服务器可能得先从图源抓取该章节：留出几分钟。
        var data = await PostAsync(mutation, JsonText.Obj(("chapterId", chapterId)), ct, 180).ConfigureAwait(false);
        if (!data.TryGetProperty("fetchChapterPages", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            throw new SuwayomiException("无法获取章节页面，服务器未返回页面列表。");
        }

        if (!payload.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return pages.EnumerateArray()
            .Where(p => p.ValueKind == JsonValueKind.String)
            .Select(p => AbsoluteUrl(p.GetString()))
            .ToList();
    }

    public async Task SetChapterReadAsync(int chapterId, bool isRead, CancellationToken ct = default)
    {
        const string mutation = """
            mutation SetRead($id: Int!, $isRead: Boolean!) {
              updateChapter(input: { id: $id, patch: { isRead: $isRead } }) {
                chapter { id isRead }
              }
            }
            """;

        await PostAsync(mutation, JsonText.Obj(("id", chapterId), ("isRead", isRead)), ct).ConfigureAwait(false);
    }

    public async Task SetChapterProgressAsync(int chapterId, int lastPageRead, CancellationToken ct = default)
    {
        const string mutation = """
            mutation Progress($id: Int!, $page: Int!) {
              updateChapter(input: { id: $id, patch: { lastPageRead: $page } }) {
                chapter { id lastPageRead }
              }
            }
            """;

        try
        {
            await PostAsync(mutation, JsonText.Obj(("id", chapterId), ("page", lastPageRead)), ct).ConfigureAwait(false);
        }
        catch (SuwayomiException)
        {
            // 进度同步尽力而为
        }
    }

    public async Task SetMangaInLibraryAsync(int mangaId, bool inLibrary, CancellationToken ct = default)
    {
        const string mutation = """
            mutation UpdateManga($id: Int!, $inLibrary: Boolean!) {
              updateManga(input: { id: $id, patch: { inLibrary: $inLibrary } }) {
                manga { id inLibrary }
              }
            }
            """;

        await PostAsync(mutation, JsonText.Obj(("id", mangaId), ("inLibrary", inLibrary)), ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 解析

    private async Task<JsonElement> QueryWithFallbackAsync(
        string primary,
        string fallback,
        Dictionary<string, object?>? variables,
        CancellationToken ct,
        int timeoutSeconds = DefaultTimeoutSeconds)
    {
        try
        {
            return await PostAsync(primary, variables, ct, timeoutSeconds).ConfigureAwait(false);
        }
        catch (SuwayomiException)
        {
            return await PostAsync(fallback, variables, ct, timeoutSeconds).ConfigureAwait(false);
        }
    }

    private static IEnumerable<JsonElement> EnumerateNodes(JsonElement container)
    {
        if (container.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in container.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (container.ValueKind == JsonValueKind.Object &&
            container.TryGetProperty("nodes", out var nodes) &&
            nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in nodes.EnumerateArray())
            {
                yield return item;
            }
        }
    }

    private Manga ReadManga(JsonElement node)
    {
        var genres = new List<string>();
        if (node.TryGetProperty("genre", out var genre) && genre.ValueKind == JsonValueKind.Array)
        {
            foreach (var g in genre.EnumerateArray())
            {
                if (g.ValueKind == JsonValueKind.String)
                {
                    genres.Add(g.GetString() ?? "");
                }
            }
        }

        Chapter? latest = null;
        if (node.TryGetProperty("latestUploadedChapter", out var lc) && lc.ValueKind == JsonValueKind.Object)
        {
            latest = ReadChapter(lc);
        }

        string? sourceName = null;
        string? sourceUrl = null;
        if (node.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object)
        {
            sourceName = ReadString(src, "displayName") ?? ReadString(src, "name");
            sourceUrl = CombineSourceUrl(ReadString(src, "baseUrl"), ReadString(node, "url"));
        }

        return new Manga
        {
            Id = node.TryGetProperty("id", out var id) ? id.GetInt32() : 0,
            Title = ReadString(node, "title") ?? "未命名",
            Author = ReadString(node, "author"),
            Artist = ReadString(node, "artist"),
            Description = ReadString(node, "description"),
            Genre = genres
                .SelectMany(g => g.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Status = MangaStatusExtensions.Parse(ReadString(node, "status")),
            ThumbnailUrl = AbsoluteUrl(ReadString(node, "thumbnailUrl")),
            InLibrary = ReadBool(node, "inLibrary"),
            UnreadCount = node.TryGetProperty("unreadCount", out var uc) && uc.ValueKind == JsonValueKind.Number
                ? uc.GetInt32()
                : 0,
            LatestChapter = latest,
            SourceName = sourceName,
            SourceUrl = sourceUrl,
            InLibraryAt = ReadLong(node, "inLibraryAt")
        };
    }

    private static Chapter? ReadChapter(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("id", out var id))
        {
            return null;
        }

        return new Chapter
        {
            Id = id.GetInt32(),
            Name = ReadString(node, "name") ?? "",
            ChapterNumber = node.TryGetProperty("chapterNumber", out var cn) && cn.ValueKind == JsonValueKind.Number
                ? (float)cn.GetDouble()
                : 0f,
            Scanlator = ReadString(node, "scanlator"),
            UploadDate = ReadLong(node, "uploadDate"),
            SourceOrder = node.TryGetProperty("sourceOrder", out var so) && so.ValueKind == JsonValueKind.Number
                ? so.GetInt32()
                : 0,
            PageCount = node.TryGetProperty("pageCount", out var pc) && pc.ValueKind == JsonValueKind.Number
                ? pc.GetInt32()
                : 0,
            IsRead = ReadBool(node, "isRead"),
            LastPageRead = node.TryGetProperty("lastPageRead", out var lp) && lp.ValueKind == JsonValueKind.Number
                ? lp.GetInt32()
                : 0,
            IsDownloaded = ReadBool(node, "isDownloaded"),
            MangaId = node.TryGetProperty("mangaId", out var mi) && mi.ValueKind == JsonValueKind.Number
                ? mi.GetInt32()
                : 0
        };
    }

    private static string? ReadString(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// 图源根地址与服务器给的相对路径拼成完整网址：相对路径按根地址补全，
    /// 已经是绝对地址的直接采用，两者缺一就返回能拿到的那个。
    /// </summary>
    private static string? CombineSourceUrl(string? baseUrl, string? path)
    {
        var hasBase = !string.IsNullOrWhiteSpace(baseUrl);
        var hasPath = !string.IsNullOrWhiteSpace(path);

        if (hasPath && (path!.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return path;
        }

        if (!hasBase)
        {
            return null;
        }

        return hasPath
            ? baseUrl!.TrimEnd('/') + "/" + path!.TrimStart('/')
            : baseUrl!.TrimEnd('/');
    }

    private static bool ReadBool(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static long ReadLong(JsonElement node, string name)
    {
        if (!node.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => (long)value.GetDouble(),
            JsonValueKind.String when long.TryParse(value.GetString(), out var parsed) => parsed,
            _ => 0
        };
    }
}
