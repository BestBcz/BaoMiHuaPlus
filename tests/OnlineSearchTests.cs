using System.Net;
using System.Text.Json;
using BaoMiHuaPlus.Services;

internal static partial class Program
{
    // Every request goes to the in-process handler, including timeout and error cases.
    private sealed class OnlineTestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            reply(request, ct);
    }

    private static async Task OnlineSearchTests()
    {
        const string token = "eyJ-local-request-test";
        const string key = "test-key";
        static Task<HttpResponseMessage> Json(string value, HttpStatusCode code = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(value) });
        static async Task<SearchBatch> Query(SearchQuery query,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply,
            string credential = key, CancellationToken ct = default)
        {
            using var client = new HttpClient(new OnlineTestHandler(reply));
            return await OnlineSearch.FindAsync(credential, query, ct, client);
        }
        static Task<HttpResponseMessage> NoRequest(HttpRequestMessage _, CancellationToken __) =>
            throw new NotSupportedException("Unexpected online request");
        static async Task<SearchBatch> Page(SearchQuery query, int page,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        {
            using var client = new HttpClient(new OnlineTestHandler(reply));
            return await OnlineSearch.FindPageAsync(key, query, page, default, client);
        }
        static async Task<string> Probe(string credential,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply, CancellationToken ct = default)
        {
            using var client = new HttpClient(new OnlineTestHandler(reply));
            return await OnlineSearch.TestConnectionAsync(credential, ct, client);
        }
        static Task<HttpResponseMessage> Limit(HttpRequestMessage _, CancellationToken __)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(token) };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(17));
            return Task.FromResult(response);
        }
        var movie = new SearchQuery("星际穿越");
        Check((await Query(movie, NoRequest, "")).Status.Length > 0 &&
            (await Query(new(" "), NoRequest)).Items.Length == 0 &&
            (await Query(movie with { Type = 1 }, NoRequest)).Items.Length == 0 &&
            (await Query(movie, NoRequest, "bad\r\nkey")).Items.Length == 0,
            "no TMDB traffic for absent credentials, invalid headers, blank text or file-only filters");
        foreach (var local in new[] { movie with { Actor = "安妮" }, movie with { Director = "诺兰" },
            movie with { Favorite = false }, movie with { Quality = "4K" }, movie with { Year = "0999" },
            movie with { Year = "202x" }, movie with { Field = (SearchField)99 } })
            Check((await Page(local, 2, NoRequest)) is { Items.Length: 0, NextPage: 0, Status.Length: > 0 },
                "local-only and invalid filters never reach an online continuation");
        Check((await Page(movie, 0, NoRequest)).NextPage == 0 && (await Page(movie, 6, NoRequest)).NextPage == 0,
            "out-of-range TMDB pages do not trigger requests");
        var title = await Query(new("星际穿越 &?", SearchField.Title, 2, "2014"), (request, _) =>
        {
            var uri = request.RequestUri!;
            Check(uri.GetLeftPart(UriPartial.Path) == "https://api.themoviedb.org/3/search/movie" &&
                uri.Query.Contains("query=" + Uri.EscapeDataString("星际穿越 &?")) && uri.Query.Contains("language=zh-CN") &&
                uri.Query.Contains("primary_release_year=2014") && uri.Query.Contains("api_key=" + key) &&
                uri.Query.Contains("page=1") && request.Headers.Authorization == null,
                "TMDB title request uses the first page, escaped terms, type, year and v3 key");
            return Json("""
                {"results":[null,{},{"id":157336,"title":"星际穿越","original_title":"Interstellar",
                 "release_date":"2014-11-05","poster_path":"//invalid.example/img","vote_average":null},
                 {"id":27205,"title":"盗梦空间","release_date":"2010-07-16"}]}
                """);
        });
        Check(title.Items is [{ Source: SearchSource.Online, Type: 2, Title: "星际穿越", Original: "Interstellar",
                Id: "157336", Year: "2014", Poster: "", Entry: null }] && !title.Partial,
            "movie type inferred from endpoint, no untrusted poster host or fabricated library link");
        var series = await Query(new("地球脉动", SearchField.Title, 3, "2006"), (request, _) =>
        {
            Check(request.RequestUri!.AbsolutePath == "/3/search/tv" &&
                request.RequestUri.Query.Contains("first_air_date_year=2006"), "TV title request uses first air year");
            return Json("""{"results":[{"id":1044,"original_name":"Planet Earth","first_air_date":"2006-03-05"}]}""");
        });
        Check(series.Items is [{ Type: 3, Title: "Planet Earth", Year: "2006" }], "TV title falls back to original name");

        int calls = 0;
        var combined = await Query(new("诺兰"), (request, _) =>
        {
            calls++;
            Check(request.Headers.Authorization is { Scheme: "Bearer", Parameter: token } &&
                !request.RequestUri!.Query.Contains(token) && !request.RequestUri.Query.Contains("api_key="),
                "TMDB read token stays in per-request bearer header");
            return request.RequestUri!.AbsolutePath switch
            {
                "/3/search/multi" => Json("""
                    {"results":[{"media_type":"movie","id":157336,"title":"星际穿越"},
                    {"media_type":"person","id":525,"name":"克里斯托弗·诺兰"},
                    {"media_type":"person","id":525,"name":"Christopher Nolan"},
                    {"media_type":"movie","id":0,"title":"Rejected"}]}
                    """),
                "/3/person/525/combined_credits" => Json("""
                    {"crew":[{"media_type":"movie","id":157336,"title":"星际穿越","job":"Director"},
                     {"media_type":"movie","id":27205,"title":"盗梦空间","job":"Director"},
                     {"media_type":"movie","id":49521,"title":"超人：钢铁之躯","job":"Producer"}],"cast":[]}
                    """),
                _ => throw new InvalidOperationException("Unexpected person query")
            };
        }, token);
        Check(calls == 2 && !combined.Partial && combined.Items.Length == 2 &&
            combined.Items.All(h => h.Directors is ["克里斯托弗·诺兰"] && h.Actors == null) &&
            combined.Items.Select(h => h.Id).SequenceEqual(["157336", "27205"]),
            "matched people and duplicate works merge once using director credits only");

        var actor = await Query(new("马修", SearchField.Actor), (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/person"
                ? Json("""{"results":[{"id":10297,"name":"马修·麦康纳"}]}""")
                : Json("""
                    {"cast":[{"media_type":"movie","id":157336,"title":"星际穿越"},
                    {"media_type":"tv","id":46648,"name":"真探"}]}
                    """));
        Check(actor.Items.Length == 2 && actor.Items.All(h => h.Actors is ["马修·麦康纳"] && h.Directors == null),
            "actor search maps both TV and movie credits to actual cast");
        var director = await Query(new("诺兰", SearchField.Director), (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/person"
                ? Json("""{"results":[{"id":525,"name":"克里斯托弗·诺兰"}]}""")
                : Json("""
                  {"crew":[{"media_type":"movie","id":27205,"title":"盗梦空间","job":"Director"}],
                  "cast":[{"id":1,"media_type":"movie","title":"Ignored"}]}
                  """));
        Check(director.Items is [{ Id: "27205", Directors: ["克里斯托弗·诺兰"] }], "director filter excludes cast credits");

        calls = 0;
        var partial = await Query(movie, (request, _) =>
        {
            calls++;
            return request.RequestUri!.AbsolutePath == "/3/search/multi"
                ? Json("""
                   {"results":[{"media_type":"movie","id":343611,"title":"Jack Reacher: Never Go Back",
                   "poster_path":"/IfB9hy4JH1eH6HEfIgIGORXi5h.jpg"},
                   {"media_type":"person","id":525,"name":"Christopher Nolan"},
                   {"media_type":"person","id":10297,"name":"Matthew McConaughey"},
                   {"media_type":"person","id":1813,"name":"Anne Hathaway"}]}
                   """)
                : Json("{}", HttpStatusCode.NotFound);
        });
        Check(calls == 3 && partial.Partial &&
            partial.Items is [{ Poster: "https://image.tmdb.org/t/p/w342/IfB9hy4JH1eH6HEfIgIGORXi5h.jpg" }],
            "credit requests are bounded and failed credits preserve direct matches");
        // Synthetic IDs exercise the upper bound only, never shipped as catalog data.
        var capped = await Query(movie, (_, _) => Json(JsonSerializer.Serialize(new
        {
            results = Enumerable.Range(1, 80).Select(id => new { id, title = "Fixture", media_type = "movie" })
        })));
        Check(capped.Partial && capped.Items.Length == 60, "online source caps result count and reports truncation");

        calls = 0;
        var first = await Query(movie, (_, _) =>
        {
            calls++;
            return Json("""{"page":1,"total_pages":3,"results":[{"id":157336,"media_type":"movie","title":"星际穿越"}]}""");
        });
        Check(first is { NextPage: 2, Partial: false, Items.Length: 1 } && calls == 1,
            "next page follows total_pages without prefetching or marking valid pages as failures");
        var second = await Page(movie with { Year = "2014", Type = 2 }, 2, (request, _) =>
        {
            calls++;
            Check(request.RequestUri!.Query.Contains("page=2") && request.RequestUri.AbsolutePath == "/3/search/multi",
                "explicit continuation requests the exact requested page");
            return Json("""
                {"page":2,"total_pages":3,"results":[
                {"id":46648,"media_type":"tv","name":"真探","first_air_date":"2014-01-12"},
                {"id":27205,"media_type":"movie","title":"盗梦空间","release_date":"2010-07-16"},
                {"id":157336,"media_type":"movie","title":"星际穿越","release_date":"2014-99-99"}]}
                """);
        });
        var last = await Page(movie, 3, (_, _) => Json("""{"page":3,"total_pages":3,"results":[]}"""));
        var fifth = await Page(movie, 5, (_, _) => Json("""{"page":5,"total_pages":12,"results":[]}"""));
        Check(calls == 2 && second is { Items.Length: 0, NextPage: 3, Partial: false } &&
            last is { NextPage: 0, Partial: false } && fifth is { NextPage: 0, Partial: true } &&
            fifth.Status.Contains("5") && title.NextPage == 0,
            "type and valid-year filters can empty a page without losing its continuation, bounded by the fifth page");
        var wrongPage = await Page(movie, 2, (_, _) => Json("""{"page":1,"total_pages":4,"results":[]}"""));
        var invalidCount = await Page(movie, 2, (_, _) => Json("""{"page":2,"total_pages":"3","results":[]}"""));
        var unavailable = await Page(movie, 2, (_, _) => throw new HttpRequestException(token));
        var throttled = await Page(movie, 2, Limit);
        Check(new[] { wrongPage, invalidCount, unavailable, throttled }.All(x => x is { Partial: true, NextPage: 2,
                Items.Length: 0 } && !x.Status.Contains(token)) && throttled.Status.Contains("17 秒"),
            "unread pages stay retryable without skipping pages or exposing server text, including Retry-After");
        var priority = await Page(movie, 2, (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/multi" ? Json("""
                {"page":2,"total_pages":3,"results":[{"id":525,"media_type":"person","name":"克里斯托弗·诺兰"},
                {"id":157336,"media_type":"movie","title":"星际穿越"}]}
                """) : Json(JsonSerializer.Serialize(new
                {
                    crew = Enumerable.Range(1, 80).Select(id => new { id, title = "Fixture", media_type = "movie", job = "Director" }),
                    cast = System.Array.Empty<object>()
                })));
        Check(priority is { NextPage: 3, Partial: true, Items.Length: 60 } && priority.Items[0].Id == "157336",
            "a long filmography cannot displace direct title hits or hide the next page");
        var failedCredit = await Page(movie, 2, (request, ct) =>
            request.RequestUri!.AbsolutePath == "/3/search/multi" ? Json("""
                {"page":2,"total_pages":3,"results":[{"id":525,"media_type":"person","name":"克里斯托弗·诺兰"},
                {"id":157336,"media_type":"movie","title":"星际穿越"}]}
                """) : Limit(request, ct));
        Check(failedCredit is { Partial: true, NextPage: 3, Items.Length: 1 } && failedCredit.Status.Contains("17 秒"),
            "credit throttling preserves the successfully read page and direct hits");

        var actorQuery = new SearchQuery("马修", SearchField.Actor, Type: 3);
        const string personPage = """{"page":2,"total_pages":3,"results":[{"id":10297,"name":"马修·麦康纳"}]}""";
        var blocked = await Page(actorQuery, 2, (request, ct) =>
            request.RequestUri!.AbsolutePath == "/3/search/person" ? Json(personPage) : Limit(request, ct));
        Check(blocked is { Partial: true, Items.Length: 0, NextPage: 2 } && blocked.Status.Contains("17 秒"),
            "a throttled person-only continuation retries the same page instead of skipping the actor's works");
        var noCredits = await Page(actorQuery, 2, (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/person" ? Json(personPage) : Json("""{"cast":[]}"""));
        var excludedCredits = await Page(actorQuery, 2, (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/person" ? Json(personPage) :
                Json("""{"cast":[{"media_type":"movie","id":157336,"title":"星际穿越"}]}"""));
        Check(noCredits is { Partial: false, Items.Length: 0, NextPage: 3 } &&
            excludedCredits is { Partial: false, Items.Length: 0, NextPage: 3 },
            "empty and fully filtered valid credit lists both permit the next page");
        var directorQuery = new SearchQuery("诺兰", SearchField.Director);
        var badFirst = await Query(directorQuery, (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/person"
                ? Json("""{"page":1,"total_pages":5,"results":[{"id":525,"name":"克里斯托弗·诺兰"}]}""")
                : throw new TaskCanceledException(token));
        var badLast = await Page(directorQuery, 5, (request, _) =>
            request.RequestUri!.AbsolutePath == "/3/search/person"
                ? Json("""{"page":5,"total_pages":5,"results":[{"id":525,"name":"克里斯托弗·诺兰"}]}""")
                : Json("{}", HttpStatusCode.NotFound));
        Check(badFirst is { Partial: true, Items.Length: 0, NextPage: 0 } && badFirst.Status.Contains("超时") &&
            badLast is { Partial: true, Items.Length: 0, NextPage: 5 } && badLast.Status.Length > 0,
            "an unread first credit page restarts normally and an unread final page remains retryable");

        var denied = await Query(movie, (_, _) => Json(key, HttpStatusCode.Unauthorized));
        var limited = await Query(movie, (_, _) => Json(token, HttpStatusCode.TooManyRequests), token);
        var broken = await Query(movie, (_, _) => throw new HttpRequestException(key));
        var malformed = await Query(movie, (_, _) => Json("""{"results":null}"""));
        Check(new[] { denied, limited, broken, malformed }.All(s => s.Partial && s.Status.Length > 0 &&
            s.Items.Length == 0 && !s.Status.Contains(token) && !s.Status.Contains(key)),
            "TMDB failures never expose credentials, transport messages or response bodies");

        using var cts = new CancellationTokenSource();
        bool cancelled = false;
        try
        {
            await Query(movie, (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Json("{}");
            }, ct: cts.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "caller cancellation reaches the TMDB HTTP handler and propagates");

        const string authUrl = "https://api.themoviedb.org/3/authentication";
        const string deniedBody = """{"success":false,"status_code":7,"status_message":"test-key"}""";
        Check(OnlineSearch.NormalizeKey(null) == "" && OnlineSearch.NormalizeKey("  bEaReR   " + token + " ") == token &&
            OnlineSearch.NormalizeKey(" " + key) == key && OnlineSearch.NormalizeKey("Bearer ") == "" &&
            (await Probe("bad\r\nkey", NoRequest)).Contains("格式") && (await Probe("Bearer ", NoRequest)).Contains("格式"),
            "credentials are normalized once and malformed headers are rejected before connection tests");
        var anonymous = await Probe(" ", (request, _) =>
        {
            Check(request.Method == HttpMethod.Get && request.RequestUri!.AbsoluteUri == authUrl &&
                request.Headers.Authorization == null && request.Content == null,
                "only the explicit anonymous test contacts authentication without sending any search terms");
            return Json(deniedBody, HttpStatusCode.Unauthorized);
        });
        var authorized = await Probe("  bEaReR  " + key + " ", (request, _) =>
        {
            Check(request.RequestUri!.AbsoluteUri == authUrl && request.Headers.Authorization is { Scheme: "Bearer", Parameter: key },
                "connection check keeps even a short explicitly prefixed token out of the URL");
            return Json("""{"success":true,"status_code":1}""");
        });
        var rejected = await Probe(key, (request, _) =>
        {
            Check(request.RequestUri!.AbsoluteUri == authUrl + "?api_key=" + key && request.Headers.Authorization == null,
                "v3 API key test sends no unrelated query parameters or bearer credentials");
            return Json(deniedBody, HttpStatusCode.Unauthorized);
        });
        var missing = await Probe("", (_, _) => Json("""{"status_code":7}""", HttpStatusCode.Unauthorized));
        var negative = await Probe(token, (_, _) => Json(deniedBody));
        var unknown = await Probe(token, (_, _) => Json("""{"success":"true"}"""));
        var html = await Probe("", (_, _) => Json("<html>test-key</html>", HttpStatusCode.Unauthorized));
        var portal = await Probe(key, (_, _) => Json("<html>test-key</html>"));
        var noNetwork = await Probe("", (_, _) => throw new HttpRequestException(token));
        var timeout = await Probe(key, (_, _) => throw new TaskCanceledException(token));
        var rate = await Probe(token, Limit);
        Check(anonymous.Contains("已响应") && anonymous.Contains("未配置") && missing == anonymous &&
            authorized.Contains("授权通过") && rejected.Contains("授权失败") && negative == rejected &&
            unknown.Contains("代理") && html == unknown && portal == unknown && noNetwork.Contains("无法连接") &&
            timeout.Contains("超时") && rate.Contains("17 秒"),
            "authentication checks distinguish provider responses, absent credentials, proxy HTML, offline and throttling");
        Check(new[] { anonymous, authorized, rejected, missing, negative, unknown, html, portal, noNetwork, timeout, rate }
            .All(message => !message.Contains(token) && !message.Contains(key) && !message.Contains("https://")),
            "connection messages exclude response bodies, private credentials, exception text and URLs");
        using var stop = new CancellationTokenSource();
        cancelled = false;
        try
        {
            await Probe(token, (_, ct) =>
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Json("{}");
            }, stop.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "explicitly cancelling a manual check is not misreported as a timeout");

        // Exercise the two actor-dialog requests without touching the live actor
        // index, saved credentials, client transport or account.
        static async Task<string?> Credits(string credential, string? id,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
        {
            using var client = new HttpClient(new OnlineTestHandler(reply));
            var result = await OnlineSearch.ActorCreditsAsync(credential, id, "克里斯托弗·诺兰", client);
            using var doc = result.Credits;
            Check((doc != null) == (result.Error == null), "actor transport returns either a document or a safe error");
            return result.Error;
        }
        Check(OnlineSearch.CredentialError("", allowEmpty: true) == null &&
            OnlineSearch.CredentialError("Bearer", allowEmpty: true) != null &&
            await Credits("Bearer", null, NoRequest) is { Length: > 0 } &&
            await Credits("bad\r\nkey", "525", NoRequest) is { Length: > 0 } &&
            await Credits("", "525", NoRequest) is { Length: > 0 },
            "clearing credentials is separate from an invalid saved key and never initiates an actor lookup");
        calls = 0;
        var actorOk = await Credits(" bEaReR " + key, null, (request, _) =>
        {
            calls++;
            var uri = request.RequestUri!;
            Check(request.Headers.Authorization is { Scheme: "Bearer", Parameter: key } &&
                !uri.Query.Contains(key) && !uri.Query.Contains("api_key=") && uri.Query.Contains("language=zh-CN"),
                "the actor lookup honors an explicit short bearer token without adding it to either URL");
            return uri.AbsolutePath switch
            {
                "/3/search/person" => Json("""{"results":[{"id":525}]}"""),
                "/3/person/525/combined_credits" => Json("""{"crew":[],"cast":[]}"""),
                _ => throw new NotSupportedException("Unexpected actor request")
            };
        });
        Check(calls == 2 && actorOk == null, "actor lookup retrieves the chosen person's actual credits endpoint");
        var noMatch = await Credits(key, null, (_, _) => Json("""{"results":[]}"""));
        Check(noMatch?.Contains("未能匹配") == true, "a successful empty actor lookup reports no matching person");
        foreach (var id in new string?[] { null, "525" })
        {
            var access = await Credits(key, id, (_, _) => Json(deniedBody, HttpStatusCode.Unauthorized));
            var busy = await Credits(key, id, Limit);
            var offline = await Credits(key, id, (_, _) => Json(token, HttpStatusCode.ServiceUnavailable));
            var unexpected = await Credits(key, id, (_, _) => Json("{}"));
            Check(access == rejected && busy == rate && offline?.Contains("503") == true && unexpected == unknown &&
                !offline.Contains(token) && !offline.Contains(key),
                "both actor endpoints distinguish invalid authorization, throttling, unavailable service and malformed data");
        }
    }
}
