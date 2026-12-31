using System.Net;
using ZapretSmart.Core.Share;

namespace ZapretSmart.Core.Search;

/// <summary>Публичная витрина и доступность узлов Quest. Учётные данные шлема не нужны.</summary>
public static class MetaQuest
{
    public const string Store = "www.meta.com/experiences/";
    public const string SignIn = "auth.meta.com";
    public const string StaticHost = "static.xx.fbcdn.net";
    public static IReadOnlyList<string> Targets { get; } =
        [Store, SignIn, "graph.oculus.com", "securecdn.oculus.com"];
    public static IReadOnlyList<string> Hosts { get; } = [.. SearchTargets.Hosts(Targets), StaticHost];

    public static SearchOptions Options(TimeSpan budget) => new()
    {
        Targets = Targets, TimeBudget = budget, RequireAllTargets = true, ContinueAfterSuccessfulBaseline = true,
    };

    // Та же обработка CONNECT, что у раздачи. Временный порт доступен только на ПК.
    // Исходящие порты выбирает ОС, чтобы проверялся поисковый движок, а не активная раздача.
    public static ShareProxy CreateLocalProxy() => new(new ShareProxyOptions
    {
        BindAddress = IPAddress.Loopback, Port = 0, AllowClient = IPAddress.IsLoopback,
    });

    public static IProber CreateProber(ShareProxy proxy, TimeSpan timeout)
    {
        if (proxy.Port == 0) throw new InvalidOperationException("Прокси проверки ещё не запущен");
        return new QuestProber(new HttpsProber(timeout, localProxyPort: proxy.Port),
            new QuestStoreProbe(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                Proxy = new WebProxy("127.0.0.1", proxy.Port),
                ConnectTimeout = timeout,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            }, timeout + timeout));
    }

    internal sealed class QuestProber(IProber inner, QuestStoreProbe store) : IProber
    {
        public async Task<ProbeResult> ProbeAsync(string domain, CancellationToken ct)
        {
            if (domain == Store) return await store.ProbeAsync(ct).ConfigureAwait(false);
            var result = await inner.ProbeAsync(domain, ct).ConfigureAwait(false);
            if (!result.Ok) return result;

            // У корня API и CDN без авторизации и адреса файла возможен ответ 4xx.
            if (result.HttpStatus is 429 or 451 or >= 500 || domain == SignIn && result.HttpStatus is >= 400)
                throw new SearchAbortedException(
                    $"Meta Quest · {SearchTargets.Host(domain)} — HTTP {result.HttpStatus}. Сервер ответил, но проверку продолжить нельзя. Попробуйте позже.");
            return result;
        }
    }
}
