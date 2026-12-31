using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ZapretSmart.Core.Search;

/// <summary>Проверяет документ витрины и по одному файлу CSS и JS из него. Скрипты не исполняются.</summary>
internal sealed class QuestStoreProbe(Func<HttpMessageHandler> createHandler, TimeSpan timeout)
{
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const int MaxAssetBytes = 8 * 1024 * 1024;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Tags = new(@"<(script|link)\b[^>]*>", Options);
    private static readonly Regex Attributes = new("""\s(href|src|rel)\s*=\s*(?:"([^"]*)"|'([^']*)')""", Options);
    private static readonly Regex QuestTitle = new(@"<title\b[^>]*>[^<]*\bQuest\b[^<]*</title\s*>", Options);

    public async Task<ProbeResult> ProbeAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var client = new HttpClient(createHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");

        var page = await ReadAsync(client, HttpsProber.UrlFor(MetaQuest.Store), Part.Page, limit.Token).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        ProbeResult Failed(string error) => new(MetaQuest.Store, false, clock.Elapsed, page.Bytes, error) { HttpStatus = page.Status };
        if (page.Error is not null) return Failed(page.Error);

        var html = page.Html!;
        if (!QuestTitle.IsMatch(html) || !html.Contains("</html>", StringComparison.OrdinalIgnoreCase))
            return Failed("Витрина · нет полной страницы Quest");
        var (css, js) = FindAssets(html);
        if (css is null || js is null)
            return Failed("Витрина · не найдены ссылки на " + (css is null ? "CSS" : "JavaScript"));

        var assets = await Task.WhenAll(
            ReadAsync(client, css, Part.Style, limit.Token),
            ReadAsync(client, js, Part.Script, limit.Token)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var errors = assets.Where(a => a.Error is not null).Select(a => a.Error).ToList();
        return new ProbeResult(MetaQuest.Store, errors.Count == 0, clock.Elapsed, page.Bytes + assets.Sum(a => a.Bytes),
            errors.Count == 0 ? null : string.Join(", ", errors)) { HttpStatus = page.Status };
    }

    private static (Uri? Css, Uri? Js) FindAssets(string html)
    {
        Uri? css = null, js = null;
        foreach (Match tag in Tags.Matches(html))
        {
            var script = tag.Groups[1].Value.Equals("script", StringComparison.OrdinalIgnoreCase);
            if (script ? js is not null : css is not null) continue;
            string? address = null;
            var stylesheet = false;
            foreach (Match attr in Attributes.Matches(tag.Value))
            {
                var key = attr.Groups[1].Value;
                var value = attr.Groups[2].Success ? attr.Groups[2].Value : attr.Groups[3].Value;
                if (key.Equals(script ? "src" : "href", StringComparison.OrdinalIgnoreCase))
                    address = WebUtility.HtmlDecode(value);
                if (key.Equals("rel", StringComparison.OrdinalIgnoreCase))
                    stylesheet = value.Equals("stylesheet", StringComparison.OrdinalIgnoreCase);
            }
            // Из документа разрешены только обычные статические файлы на известном CDN.
            if ((!script && !stylesheet) || !Uri.TryCreate(address, UriKind.Absolute, out var url)
                || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0
                || url.IdnHost != MetaQuest.StaticHost || !url.AbsolutePath.StartsWith("/rsrc.php/", StringComparison.Ordinal)
                || !url.AbsolutePath.EndsWith(script ? ".js" : ".css", StringComparison.OrdinalIgnoreCase)) continue;
            if (script) js = url;
            else css = url;
            if (css is not null && js is not null) break;
        }
        return (css, js);
    }

    private enum Part { Page, Style, Script }
    private sealed record Download(long Bytes, int? Status, string? Error, string? Html = null);

    private static async Task<Download> ReadAsync(HttpClient client, Uri url, Part part, CancellationToken ct)
    {
        var label = part switch
        {
            Part.Page => "Витрина",
            Part.Style => "CSS · " + MetaQuest.StaticHost,
            _ => "JavaScript · " + MetaQuest.StaticHost,
        };
        long size = 0;
        int? status = null;
        Download Failed(string reason) => new(size, status, $"{label} — {reason}");
        try
        {
            for (var hop = 0; ; hop++)
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                status = (int)response.StatusCode;
                if (part == Part.Page && status is >= 300 and < 400 && hop < HttpsProber.MaxRedirects
                    && response.Headers.Location is { } location && Uri.TryCreate(url, location, out var next)
                    && next.Scheme == Uri.UriSchemeHttps && next.IsDefaultPort && next.UserInfo.Length == 0
                    && next.IdnHost == url.IdnHost)
                {
                    url = next;
                    continue;
                }
                if (status is 429 or 451 || part == Part.Page && status is 401 or 403)
                    throw new SearchAbortedException($"Meta Quest · {label} — HTTP {status}. Сервер ограничил доступ. Поиск остановлен.");
                if (status != 200) return Failed($"HTTP {status}");

                var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                var expected = part switch
                {
                    Part.Page => mime is "text/html" or "application/xhtml+xml",
                    Part.Style => mime == "text/css",
                    _ => mime is "application/javascript" or "application/x-javascript" or "text/javascript",
                };
                if (!expected) return Failed("неожиданный тип ответа");

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var document = part == Part.Page ? new MemoryStream() : null;
                var buffer = new byte[32 * 1024];
                var hasContent = false;
                int count;
                while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    size += count;
                    if (size > (part == Part.Page ? MaxPageBytes : MaxAssetBytes)) return Failed("превышен размер файла");
                    if (!hasContent)
                    {
                        for (var i = 0; i < count; i++)
                        {
                            if (char.IsWhiteSpace((char)buffer[i])) continue;
                            if (part != Part.Page && buffer[i] == '<') return Failed("вместо файла пришла страница");
                            hasContent = true;
                            break;
                        }
                    }
                    document?.Write(buffer, 0, count);
                }
                if (!hasContent) return Failed("пустой ответ");
                if (response.Content.Headers.ContentLength is long length && length != size)
                    return Failed("загрузка оборвалась");
                return new Download(size, status, null, document is null ? null : Encoding.UTF8.GetString(document.GetBuffer(), 0, (int)size));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        {
            // ConnectTimeout срабатывает независимо от общего таймера витрины.
            // Отмену всего поиска ProbeAsync проверяет после каждой группы загрузок.
            return Failed(size == 0 ? "таймаут при ожидании ответа" : $"таймаут после {size} байт");
        }
        catch (Exception e) when (e is IOException or HttpRequestException)
        {
            return Failed($"ошибка загрузки после {size} байт");
        }
    }
}
