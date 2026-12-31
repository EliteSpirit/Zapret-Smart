using System.Net;
using ZapretSmart.Core.Share;

namespace ZapretSmart.Core.Search;

/// <summary>Публичная витрина и доступность узлов Quest. Учётные данные шлема не нужны.</summary>
public static class MetaQuest
{
    public const string Store = "www.meta.com/experiences/";
    public const string SignIn = "auth.meta.com";
    public static IReadOnlyList<string> Targets { get; } =
        [Store, SignIn, "graph.oculus.com", "securecdn.oculus.com"];

    public static SearchOptions Options(TimeSpan budget) => new()
    {
        Targets = Targets, TimeBudget = budget, RequireAllTargets = true,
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
        return new QuestProber(new HttpsProber(timeout, localProxyPort: proxy.Port));
    }

    internal sealed class QuestProber(IProber inner) : IProber
    {
        public async Task<ProbeResult> ProbeAsync(string domain, CancellationToken ct)
        {
            var result = await inner.ProbeAsync(domain, ct).ConfigureAwait(false);
            if (!result.Ok) return result;

            // У корня API и CDN без авторизации и адреса файла возможен ответ 4xx.
            // Витрина должна вернуть страницу, а сервер входа может перенаправить на другой узел.
            if (result.HttpStatus is 429 or 451 or >= 500 ||
                domain == SignIn && result.HttpStatus is >= 400 ||
                domain == Store && (result.HttpStatus is not (>= 200 and < 300) || result.Bytes == 0))
            {
                var reason = result.Bytes == 0 && result.HttpStatus is >= 200 and < 300
                    ? "пустой ответ" : $"HTTP {result.HttpStatus}";
                throw new SearchAbortedException(
                    $"Meta Quest · {SearchTargets.Host(domain)} — {reason}. Сервер ответил, но проверку продолжить нельзя. Попробуйте позже.");
            }
            return result;
        }
    }
}
