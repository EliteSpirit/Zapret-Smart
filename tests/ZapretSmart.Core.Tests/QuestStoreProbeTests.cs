using System.Collections.Concurrent;
using System.Net;
using System.Text;
using ZapretSmart.Core.Search;

namespace ZapretSmart.Core.Tests;

public class QuestStoreProbeTests
{
    private const string Css = "https://static.xx.fbcdn.net/rsrc.php/v5/style.css";
    private const string Js = "https://static.xx.fbcdn.net/rsrc.php/v4/code.js";
    private const string Html = $"""
        <html><head><title>Meta Quest | Meta Store</title>
        <link href='{Css}' rel='stylesheet'>
        <script defer src="{Js}?v=2&amp;lang=en"></script>
        </head><body></body></html>
        """;

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public ConcurrentBag<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private static HttpResponseMessage Response(string text, string type, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, type) };

    private static HttpResponseMessage Normal(Uri uri) => uri.AbsolutePath switch
    {
        "/experiences/" => Response(Html, "text/html"),
        "/rsrc.php/v5/style.css" => Response("body { color: black }", "text/css"),
        "/rsrc.php/v4/code.js" => Response("function start() {}", "application/x-javascript"),
        _ => throw new InvalidOperationException("Unexpected request to " + uri),
    };

    private static Task<ProbeResult> Probe(Handler handler, CancellationToken ct = default) =>
        new QuestStoreProbe(() => handler, TimeSpan.FromSeconds(5)).ProbeAsync(ct);

    [Fact]
    public async Task ValidPageLoadsActualStylesheetAndScriptFromTheDocument()
    {
        var handler = new Handler(Normal);
        var result = await Probe(handler);
        Assert.True(result.Ok, result.Error);
        Assert.True(result.Bytes > Encoding.UTF8.GetByteCount(Html));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains(handler.Requests, u => u.AbsoluteUri == Js + "?v=2&lang=en");
    }

    [Theory]
    [InlineData("")]
    [InlineData("<title>Meta Quest</title>")]
    [InlineData("<html><title>Meta Quest</title><body></body></html>")]
    [InlineData("<html><title>Access denied</title><body>Unavailable</body></html>")]
    public async Task Status200WithoutStoreContentIsNotSuccess(string page)
    {
        var handler = new Handler(_ => Response(page, "text/html"));
        var result = await Probe(handler);
        Assert.False(result.Ok);
        Assert.Equal(200, result.HttpStatus);
        Assert.Contains("Витрина", result.Error);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("https://static.xx.fbcdn.net.example.org/rsrc.php/code.js")]
    [InlineData("http://static.xx.fbcdn.net/rsrc.php/code.js")]
    [InlineData("https://static.xx.fbcdn.net:8443/rsrc.php/code.js")]
    [InlineData("https://static.xx.fbcdn.net/other/code.js")]
    [InlineData("https://example.org@static.xx.fbcdn.net/rsrc.php/code.js")]
    public async Task DoesNotFetchArbitraryLinksFromThePage(string address)
    {
        var handler = new Handler(_ => Response(Html.Replace(Js, address), "text/html"));
        var result = await Probe(handler);
        Assert.False(result.Ok);
        Assert.Contains("JavaScript", result.Error);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("script", "text/html", "<html>error</html>", 200)]
    [InlineData("script", "application/javascript", "  <html>error</html>", 200)]
    [InlineData("script", "application/javascript", "", 200)]
    [InlineData("script", "application/javascript", "broken", 404)]
    [InlineData("style", "text/css", " ", 200)]
    [InlineData("style", "text/css", "body", 206)]
    [InlineData("style", "text/css", "body", 302)]
    public async Task AssetFailureIsAttributedToTheRightFile(string kind, string mime, string body, int code)
    {
        var handler = new Handler(uri => uri.AbsolutePath.EndsWith(kind == "script" ? ".js" : ".css", StringComparison.Ordinal)
            ? Response(body, mime, (HttpStatusCode)code) : Normal(uri));
        var result = await Probe(handler);
        Assert.False(result.Ok);
        Assert.Contains(kind == "script" ? "JavaScript" : "CSS", result.Error);
        Assert.Contains(MetaQuest.StaticHost, result.Error);
    }

    [Fact]
    public async Task InterruptedScriptFailsEvenAfterMoreThan64KiB()
    {
        var handler = new Handler(uri =>
        {
            if (!uri.AbsolutePath.EndsWith(".js", StringComparison.Ordinal)) return Normal(uri);
            var file = Response(new string('x', 80_000), "text/javascript");
            file.Content.Headers.ContentLength = 100_000;
            return file;
        });
        var result = await Probe(handler);
        Assert.False(result.Ok);
        Assert.Contains("оборвалась", result.Error);
    }

    [Fact]
    public async Task RefusalStopsRequestsAndDoesNotTriggerMoreAttempts()
    {
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var failure = await Assert.ThrowsAsync<SearchAbortedException>(() => Probe(handler));
        Assert.Contains("403", failure.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ConnectTimeoutBeforeStoreDeadlineIsAFailedProbe()
    {
        // Истекает именно ConnectTimeout HttpClient. Сеть и сервер не нужны.
        var store = new QuestStoreProbe(() => new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(100),
            ConnectCallback = async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException();
            },
        }, TimeSpan.FromSeconds(15));

        var result = await store.ProbeAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Ok);
        Assert.Contains("Витрина", result.Error);
        Assert.Contains("таймаут", result.Error);
    }

    [Theory]
    [InlineData(".css", "CSS")]
    [InlineData(".js", "JavaScript")]
    public async Task AssetTimeoutKeepsTheFileNameAndOtherDownloads(string suffix, string label)
    {
        var handler = new Handler(uri => uri.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)
            ? throw new TaskCanceledException("ConnectTimeout", new TimeoutException()) : Normal(uri));
        var result = await Probe(handler);
        Assert.False(result.Ok);
        Assert.Contains(label, result.Error);
        Assert.Contains("таймаут", result.Error);
        Assert.True(result.Bytes > Encoding.UTF8.GetByteCount(Html));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task CallerCanStopSearchDuringAssetDownload()
    {
        using var stop = new CancellationTokenSource();
        var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath.EndsWith(".js", StringComparison.Ordinal)) stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return Normal(uri);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Probe(handler, stop.Token));
    }

    [Fact]
    public async Task CancellationIsNotAProbeFailure()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Probe(new Handler(Normal), new CancellationToken(true)));
    }
}
