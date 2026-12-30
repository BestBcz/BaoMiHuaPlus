using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BaoMiHuaPlus.Services;

internal static class OnlineSearch
{
    private const int ResultLimit = 60;
    private const int PersonLimit = 2;
    private const int PageLimit = 5;
    private const string MissingKey = "请先在插件设置中填写 TMDB API Key 或读取令牌。";
    private const string InvalidKey = "请检查 TMDB 凭据格式。";
    private const string AccessDenied = "TMDB 授权失败，请检查凭据及访问权限。";
    private const string InvalidResponse = "未收到可识别的 TMDB 数据，请检查网络或代理设置。";
    // Never forward credentials on redirects or store authorization on the shared client.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(6)
    }) { MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    internal static string NormalizeKey(string? input)
    {
        string key = input?.Trim() ?? "";
        if (key.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) return "";
        return HasBearerPrefix(key) ? key[7..].TrimStart() : key;
    }

    private static bool HasBearerPrefix(string key) =>
        key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

    internal static string? CredentialError(string? input, bool allowEmpty = false)
    {
        if (string.IsNullOrWhiteSpace(input)) return allowEmpty ? null : MissingKey;
        string key = NormalizeKey(input);
        return key.Length == 0 || key.Any(c => c <= ' ' || c >= 127) ? InvalidKey : null;
    }

    private static HttpRequestMessage Request(string path, string apiKey)
    {
        // Preserve explicit bearer authentication even for a short token. Only
        // a v3 API key may be placed in a query string.
        string key = NormalizeKey(apiKey);
        bool bearer = HasBearerPrefix(apiKey?.TrimStart() ?? "") || key.Length > 50 ||
            key.StartsWith("eyJ", StringComparison.Ordinal);
        string url = "https://api.themoviedb.org/3/" + path;
        if (key.Length > 0 && !bearer)
            url += (path.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(key);
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (key.Length > 0 && bearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private sealed class RateLimited(TimeSpan? delay) : Exception
    {
        internal string Hint => delay is { TotalSeconds: > 0 } wait
            ? $"TMDB 请求频繁，请在 {Math.Ceiling(wait.TotalSeconds):0} 秒后重试。"
            : "TMDB 请求频繁，请稍后重试。";
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken token,
        bool allowDenied = false)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            throw new RateLimited(retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow));
        }
        if (!allowDenied || response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    // Never expose a request URL, response text or exception message to the UI.
    private static string Failure(Exception ex) => ex switch
    {
        RateLimited limited => limited.Hint,
        OperationCanceledException or TimeoutException => "连接 TMDB 超时，请检查网络后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => AccessDenied,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => new RateLimited(null).Hint,
        HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } => "代理要求身份验证，请检查代理设置。",
        HttpRequestException { StatusCode: { } status } => $"TMDB 请求未成功（HTTP {(int)status}），请稍后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "无法解析 TMDB 地址，请检查网络或 DNS 设置。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "无法与 TMDB 建立安全连接，请检查系统时间和代理设置。",
        HttpRequestException or IOException => "无法连接 TMDB，请检查网络或代理设置。",
        FormatException => InvalidKey,
        _ => InvalidResponse
    };

    private static bool IsRequestError(Exception ex) => ex is RateLimited or HttpRequestException or
        OperationCanceledException or TimeoutException or IOException or JsonException or InvalidOperationException or FormatException;

    internal static Task<string> TestConnectionAsync(string apiKey, CancellationToken ct) =>
        TestConnectionAsync(apiKey, ct, Client);

    internal static async Task<string> TestConnectionAsync(string apiKey, CancellationToken ct, HttpClient client)
    {
        ct.ThrowIfCancellationRequested();
        if (CredentialError(apiKey, allowEmpty: true) is { } error) return error;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            // Only an explicit connection test may send a request without credentials.
            using var request = Request("authentication", apiKey);
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            using var document = await ReadAsync(response, timeout.Token, allowDenied: true).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return InvalidResponse;
            bool denied = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            bool hasFlag = root.TryGetProperty("success", out var success) &&
                success.ValueKind is JsonValueKind.True or JsonValueKind.False;
            // Some denial responses only carry a numeric TMDB status. A proxy
            // login page or an unrelated HTTP 200 must never look authenticated.
            if (!hasFlag && !(denied && root.TryGetProperty("status_code", out var status) &&
                status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out _))) return InvalidResponse;
            if (string.IsNullOrWhiteSpace(apiKey)) return "TMDB 服务已响应，尚未配置凭据。" + MissingKey;
            return response.StatusCode == HttpStatusCode.OK && success.GetBoolean()
                ? "TMDB 连接成功，授权通过。" : AccessDenied;
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            ct.ThrowIfCancellationRequested();
            return Failure(ex);
        }
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, string path, string apiKey,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = Request(path + (path.Contains('?') ? "&" : "?") + "language=zh-CN", apiKey);
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        return await ReadAsync(response, token).ConfigureAwait(false);
    }

    // The actor dialog still owns its library enrichment and local cache. Keep
    // the two API requests on the same transport and error path as search.
    internal static async Task<(JsonDocument? Credits, string? Error)> ActorCreditsAsync(
        string apiKey, string? personId, string actorName, HttpClient? client = null)
    {
        if (CredentialError(apiKey) is { } error) return (null, error);
        client ??= Client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            string id = personId?.Trim() ?? "";
            if (id.Length == 0 && !string.IsNullOrWhiteSpace(actorName))
            {
                using var search = await GetAsync(client,
                    $"search/person?query={Uri.EscapeDataString(actorName.Trim())}&include_adult=false",
                    apiKey, timeout.Token).ConfigureAwait(false);
                foreach (var person in Array(search.RootElement, "results"))
                {
                    if (Adult(person)) continue;
                    id = Id(person);
                    if (id.Length > 0) break;
                }
            }
            if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long number) || number <= 0)
                return (null, "未能匹配到该演员的 TMDB ID。");
            var credits = await GetAsync(client, $"person/{id}/combined_credits", apiKey, timeout.Token)
                .ConfigureAwait(false);
            var root = credits.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                (root.TryGetProperty("cast", out var cast) && cast.ValueKind == JsonValueKind.Array ||
                 root.TryGetProperty("crew", out var crew) && crew.ValueKind == JsonValueKind.Array))
                return (credits, null);
            credits.Dispose();
            return (null, InvalidResponse);
        }
        catch (Exception ex) when (IsRequestError(ex)) { return (null, Failure(ex)); }
    }

    internal static Task<SearchBatch> FindAsync(string apiKey, SearchQuery query, CancellationToken ct) =>
        FindPageAsync(apiKey, query, 1, ct, Client);

    internal static Task<SearchBatch> FindAsync(string apiKey, SearchQuery query, CancellationToken ct,
        HttpClient client) => FindPageAsync(apiKey, query, 1, ct, client);

    internal static Task<SearchBatch> FindPageAsync(string apiKey, SearchQuery query, int page, CancellationToken ct) =>
        FindPageAsync(apiKey, query, page, ct, Client);

    internal static async Task<SearchBatch> FindPageAsync(string apiKey, SearchQuery query, int page, CancellationToken ct,
        HttpClient client)
    {
        ct.ThrowIfCancellationRequested();
        if (page is < 1 or > PageLimit) return new([], $"TMDB 仅可查询第 1 至 {PageLimit} 页。");
        if (query.LocalOnly) return new([], "当前条件仅支持本地媒体库。");
        string text = query.Text.Trim();
        if (text.Length == 0) return new([], "输入片名或人名后查询 TMDB。");
        if (query.Type is not (0 or 2 or 3) || !Enum.IsDefined(query.Field))
            return new([], "TMDB 仅支持电影和剧集。");
        if (query.Year.Length != 0 && !ValidYear(query.Year)) return new([], "TMDB 年份请填写 1000 至 9999 的四位数字。");
        if (CredentialError(apiKey) is { } error) return new([], error);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;

        var hits = new Dictionary<(int, string), SearchHit>();
        var people = new Dictionary<string, string>();
        bool partial = false;
        bool pageRead = false;
        bool creditsRead = false;
        int nextPage = 0;
        string issue = "";
        void Add(JsonElement item, int hint, string? director = null, string? actor = null)
        {
            string id = Id(item);
            if (id.Length == 0 || Adult(item)) return;
            int type = Read(item, "media_type") switch { "movie" => 2, "tv" => 3, "" => hint, _ => 0 };
            if (type == 0 || query.Type != 0 && query.Type != type) return;
            string date = Read(item, type == 2 ? "release_date" : "first_air_date");
            string year = ValidYear(date) || DateOnly.TryParseExact(date, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? date[..4] : "";
            if (query.Year.Length != 0 && query.Year != year) return;
            var identity = (type, id);
            if (!hits.TryGetValue(identity, out var hit))
            {
                string name = Read(item, type == 2 ? "title" : "name");
                string original = Read(item, type == 2 ? "original_title" : "original_name");
                if (name.Length == 0) name = original;
                if (name.Length == 0) return;
                if (hits.Count >= ResultLimit) { partial = true; return; }
                string vote = item.TryGetProperty("vote_average", out var v) && v.ValueKind == JsonValueKind.Number &&
                    v.TryGetDouble(out double score) && score is > 0 and <= 10
                    ? score.ToString("F1", CultureInfo.InvariantCulture) : "";
                hit = new(SearchSource.Online, type, name, id, year, Poster(Read(item, "poster_path")), vote,
                    original, Read(item, "overview"));
            }
            if (director != null || actor != null)
            {
                hit = hit with
                {
                    Directors = Append(hit.Directors, director),
                    Actors = Append(hit.Actors, actor),
                    Match = hit.Match.Length > 0 ? hit.Match : director != null ? $"导演 · {director}" : $"演员 · {actor}"
                };
            }
            hits[identity] = hit;
        }

        try
        {
            bool byPerson = query.Field is SearchField.Director or SearchField.Actor;
            int hint = query.Field == SearchField.Title ? query.Type : 0;
            string category = byPerson ? "person" : hint == 2 ? "movie" : hint == 3 ? "tv" : "multi";
            string path = $"search/{category}?query={Uri.EscapeDataString(text)}&include_adult=false&page={page}";
            if (hint != 0 && query.Year.Length > 0)
                path += "&" + (hint == 2 ? "primary_release_year" : "first_air_date_year") +
                    "=" + Uri.EscapeDataString(query.Year);
            using var search = await GetAsync(client, path, apiKey, token).ConfigureAwait(false);
            var root = search.RootElement;
            var rows = Array(root, "results");
            if (root.TryGetProperty("page", out var current) && (current.ValueKind != JsonValueKind.Number ||
                !current.TryGetInt32(out var returned) || returned != page)) throw new JsonException();
            int pageCount = 0;
            if (root.TryGetProperty("total_pages", out var count) && (count.ValueKind != JsonValueKind.Number ||
                !count.TryGetInt32(out pageCount) || pageCount < 0)) throw new JsonException();
            // Reserve the first slots for direct title matches, even when people
            // appear earlier in the response and have very long credit lists.
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object || Adult(row)) continue;
                string kind = Read(row, "media_type");
                if (byPerson && kind is not ("" or "person")) continue;
                if (byPerson || kind == "person")
                {
                    if (query.Field == SearchField.Title) continue;
                    var id = Id(row);
                    var name = Read(row, "name");
                    if (id.Length == 0 || name.Length == 0 || people.ContainsKey(id)) continue;
                    if (people.Count == PersonLimit) { partial = true; continue; }
                    people.Add(id, name);
                }
                else Add(row, hint);
            }
            pageRead = true;
            if (pageCount > page)
            {
                if (page < PageLimit) nextPage = page + 1;
                else issue = $"已达到 TMDB 前 {PageLimit} 页上限，请缩小搜索范围。";
            }

            // Use actual credits to distinguish directing from writing and acting.
            // A failed credit fetch must not discard titles already returned.
            foreach (var (id, name) in people)
            {
                try
                {
                    using var credits = await GetAsync(client, $"person/{id}/combined_credits", apiKey, token)
                        .ConfigureAwait(false);
                    if (query.Field != SearchField.Actor)
                        foreach (var row in Array(credits.RootElement, "crew"))
                        {
                            token.ThrowIfCancellationRequested();
                            if (Read(row, "job") == "Director") Add(row, 0, director: name);
                        }
                    if (query.Field != SearchField.Director)
                        foreach (var row in Array(credits.RootElement, "cast"))
                        {
                            token.ThrowIfCancellationRequested();
                            Add(row, 0, actor: name);
                        }
                    // A valid credit list still counts when filters exclude every work.
                    creditsRead = true;
                }
                catch (Exception ex) when (ex is JsonException or HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                {
                    issue = "部分人物资料未返回。";
                }
            }
        }
        catch (Exception ex) when (IsRequestError(ex))
        {
            ct.ThrowIfCancellationRequested();
            issue = Failure(ex);
        }
        ct.ThrowIfCancellationRequested();
        // A person-only page is unread if none of its credits could be fetched.
        // Retry that page explicitly, or restart with the search button on page 1.
        if (!pageRead || (people.Count > 0 && !creditsRead && hits.Count == 0))
            return new([], issue, true, page > 1 ? page : 0);
        if (issue.Length == 0 && partial) issue = "仅展示本页部分 TMDB 结果，请缩小搜索范围。";
        return new(hits.Values.ToArray(), issue, issue.Length > 0, nextPage);
    }

    private static bool ValidYear(string year) =>
        year.Length == 4 && year[0] != '0' && year.All(char.IsAsciiDigit);

    private static string[]? Append(string[]? values, string? name) =>
        name == null || values?.Contains(name, StringComparer.OrdinalIgnoreCase) == true ? values : [.. values ?? [], name];

    private static JsonElement.ArrayEnumerator Array(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var list) ||
            list.ValueKind != JsonValueKind.Array) throw new JsonException();
        return list.EnumerateArray();
    }

    private static bool Adult(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("adult", out var value) &&
        value.ValueKind == JsonValueKind.True;

    private static string Id(JsonElement row) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty("id", out var id) &&
        id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long value) && value > 0
            ? value.ToString(CultureInfo.InvariantCulture) : "";

    private static string Read(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";

    private static string Poster(string path) =>
        path.Length is > 1 and < 256 && path[0] == '/' && !path.Contains("..", StringComparison.Ordinal) &&
        path.AsSpan(1).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-") < 0
            ? "https://image.tmdb.org/t/p/w342" + path : "";
}
