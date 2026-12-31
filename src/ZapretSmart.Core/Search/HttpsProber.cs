using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Authentication;

namespace ZapretSmart.Core.Search;

/// <summary>
/// Проверка доступности: TLS-рукопожатие, HTTP-ответ и чтение тела до конца или до MinBytes.
/// Порог в байтах ловит блокировки, которые пропускают рукопожатие, но замораживают поток после ~16 КБ.
/// Системный прокси по умолчанию не используется: через прокси (часто его ставят VPN-клиенты) проверялся бы
/// прокси, а не обход DPI, и любой кандидат выглядел бы рабочим.
/// </summary>
public sealed class HttpsProber(TimeSpan timeout, int minBytes = 64 * 1024, bool useProxy = false, int? localProxyPort = null) : IProber
{
    public const int MaxRedirects = 3;

    private static readonly ProductInfoHeaderValue UserAgent = new("Mozilla", "5.0");

    public async Task<ProbeResult> ProbeAsync(string domain, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long total = 0;
        using var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = timeout,
            AllowAutoRedirect = false,
            UseProxy = useProxy || localProxyPort.HasValue,
            Proxy = localProxyPort is int port ? new System.Net.WebProxy("127.0.0.1", port) : null,
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            // Цель: домен или домен с путём к файлу (см. SearchTargets). Редиректы — только в пределах домена цели.
            var host = SearchTargets.Host(domain);
            var url = UrlFor(domain);
            for (var hop = 0; ; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.Add(UserAgent);
                req.Headers.ConnectionClose = true;
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

                // Обход в движке включён только для доменов цели. Редирект на чужой домен (twitter.com -> x.com)
                // шёл бы без обхода и выглядел бы как провал кандидата, поэтому за пределы цели не ходим:
                // ответ от самой цели уже означает, что запрос прошёл через DPI.
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } location && hop < MaxRedirects)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (next.Scheme == Uri.UriSchemeHttps && IsSameSite(next.Host, host))
                    {
                        url = next;
                        continue;
                    }
                }

                await using var body = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                var buf = new byte[16 * 1024];
                int n;
                while (total < minBytes && (n = await body.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                    total += n;
                return new ProbeResult(domain, true, sw.Elapsed, total, null) { HttpStatus = (int)resp.StatusCode };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(domain, false, sw.Elapsed, total, total > 0 ? $"поток встал после {total} байт" : "таймаут");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or AuthenticationException)
        {
            return new ProbeResult(domain, false, sw.Elapsed, total, e.GetBaseException().Message);
        }
    }

    /// <summary>Адрес первой пробы цели: https, домен в нижнем регистре, путь как есть.</summary>
    public static Uri UrlFor(string target) => new($"https://{SearchTargets.Host(target)}{SearchTargets.PathOf(target)}");

    /// <summary>Тот же домен или его поддомен: такие имена покрывает hostlist цели.</summary>
    public static bool IsSameSite(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
