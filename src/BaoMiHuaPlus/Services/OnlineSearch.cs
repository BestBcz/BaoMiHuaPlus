using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace BaoMiHuaPlus.Services;

internal static class OnlineSearch
{
    private const int ResultLimit = 60;
    private const int PersonLimit = 2;
    // Never forward credentials on redirects or store authorization on the shared client.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(6)
    }) { MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    internal static Task<SearchBatch> FindAsync(string apiKey, SearchQuery query, CancellationToken ct) =>
        FindAsync(apiKey, query, ct, Client);

    internal static async Task<SearchBatch> FindAsync(string apiKey, SearchQuery query, CancellationToken ct,
        HttpClient client)
    {
        ct.ThrowIfCancellationRequested();
        string text = query.Text.Trim();
        if (text.Length == 0) return new([], "输入片名或人名后查询 TMDB。");
        if (query.Type is not (0 or 2 or 3) || !Enum.IsDefined(query.Field))
            return new([], "TMDB 仅支持电影和剧集。");
        string key = apiKey?.Trim() ?? "";
        bool explicitBearer = key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        if (explicitBearer) key = key[7..].Trim();
        if (key.Length == 0) return new([], "请先在插件设置中填写 TMDB API Key 或读取令牌。");
        if (key.Any(c => c <= ' ' || c >= 127))
            return new([], "请检查 TMDB 凭据格式。");
        bool bearer = explicitBearer || key.Length > 50 || key.StartsWith("eyJ", StringComparison.Ordinal);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        async Task<JsonDocument> GetAsync(string path)
        {
            token.ThrowIfCancellationRequested();
            string url = "https://api.themoviedb.org/3/" + path + (path.Contains('?') ? "&" : "?") + "language=zh-CN";
            if (!bearer) url += "&api_key=" + Uri.EscapeDataString(key);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (bearer) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await client.SendAsync(req, token).ConfigureAwait(false);
            res.EnsureSuccessStatusCode();
            using var stream = await res.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        }

        var hits = new Dictionary<(int, string), SearchHit>();
        var people = new Dictionary<string, string>();
        bool partial = false;
        string issue = "";
        void Add(JsonElement item, int hint, string? director = null, string? actor = null)
        {
            string id = Id(item);
            if (id.Length == 0 || Adult(item)) return;
            int type = Read(item, "media_type") switch { "movie" => 2, "tv" => 3, "" => hint, _ => 0 };
            if (type == 0 || query.Type != 0 && query.Type != type) return;
            string date = Read(item, type == 2 ? "release_date" : "first_air_date");
            string year = date.Length >= 4 && date.AsSpan(0, 4).IndexOfAnyExceptInRange('0', '9') < 0
                ? date[..4] : "";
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
            string path = $"search/{category}?query={Uri.EscapeDataString(text)}&include_adult=false&page=1";
            if (hint != 0 && query.Year.Length > 0)
                path += "&" + (hint == 2 ? "primary_release_year" : "first_air_date_year") +
                    "=" + Uri.EscapeDataString(query.Year);
            using var search = await GetAsync(path).ConfigureAwait(false);
            var root = search.RootElement;
            foreach (var row in Array(root, "results"))
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object || Adult(row)) continue;
                if (byPerson || Read(row, "media_type") == "person")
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
            if (root.TryGetProperty("total_pages", out var pages) && pages.ValueKind == JsonValueKind.Number &&
                pages.TryGetInt32(out var count) && count > 1) partial = true;

            // Use actual credits to distinguish directing from writing and acting.
            // A failed credit fetch must not discard titles already returned.
            foreach (var (id, name) in people)
            {
                try
                {
                    using var credits = await GetAsync($"person/{id}/combined_credits").ConfigureAwait(false);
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
                }
                catch (Exception ex) when (ex is JsonException or HttpRequestException { StatusCode: HttpStatusCode.NotFound })
                {
                    issue = "部分人物资料未返回。";
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { issue = "TMDB 查询超时，请重试。"; }
        catch (HttpRequestException ex)
        {
            // Never expose exception text, request URLs, or server error bodies.
            issue = ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "请检查 TMDB 凭据及访问权限。",
                HttpStatusCode.TooManyRequests => "TMDB 请求频繁，请稍后重试。",
                _ => "TMDB 连接失败，请稍后重试。"
            };
        }
        catch (IOException) { issue = "无法读取 TMDB 响应。"; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // JsonElement can also reject malformed escaped Unicode while reading a string.
            issue = "TMDB 返回的数据格式异常。";
        }
        catch (FormatException) { issue = "请检查 TMDB 凭据格式。"; }
        ct.ThrowIfCancellationRequested();
        if (issue.Length > 0) return new(hits.Values.ToArray(), issue, true);
        return new(hits.Values.ToArray(), partial ? "仅展示部分 TMDB 结果，请缩小搜索范围。" : "", partial);
    }

    private static string[]? Append(string[]? values, string? name) =>
        name == null || values?.Contains(name) == true ? values : [.. values ?? [], name];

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
