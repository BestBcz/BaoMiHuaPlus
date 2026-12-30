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
            throw new InvalidOperationException("Unexpected online request");
        var movie = new SearchQuery("星际穿越");
        Check((await Query(movie, NoRequest, "")).Status.Length > 0 &&
            (await Query(new(" "), NoRequest)).Items.Length == 0 &&
            (await Query(movie with { Type = 1 }, NoRequest)).Items.Length == 0 &&
            (await Query(movie, NoRequest, "bad\r\nkey")).Items.Length == 0,
            "no TMDB traffic for absent credentials, invalid headers, blank text or file-only filters");
        var title = await Query(new("星际穿越 &?", SearchField.Title, 2, "2014"), (request, _) =>
        {
            var uri = request.RequestUri!;
            Check(uri.GetLeftPart(UriPartial.Path) == "https://api.themoviedb.org/3/search/movie" &&
                uri.Query.Contains("query=" + Uri.EscapeDataString("星际穿越 &?")) && uri.Query.Contains("language=zh-CN") &&
                uri.Query.Contains("primary_release_year=2014") && uri.Query.Contains("api_key=" + key) &&
                request.Headers.Authorization == null, "TMDB title request uses escaped terms, type, year and v3 key");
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
    }
}
