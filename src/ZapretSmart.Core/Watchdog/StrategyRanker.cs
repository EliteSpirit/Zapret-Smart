using ZapretSmart.Core.Search;
using ZapretSmart.Core.Strategies;

namespace ZapretSmart.Core.Watchdog;

public sealed record StrategyScore(Strategy Strategy, int Passed, int Total, string? Error);

/// <summary>Прогоняет готовые стратегии (со своими списками) по проверочным сайтам, по очереди, через движок.</summary>
public sealed class StrategyRanker(IEngineHost engine, IProber prober)
{
    public async Task<IReadOnlyList<StrategyScore>> RankAsync(IReadOnlyList<Strategy> strategies, IReadOnlyList<string> targets, CancellationToken ct)
    {
        var scores = new List<StrategyScore>();
        foreach (var s in strategies)
        {
            ct.ThrowIfCancellationRequested();
            IEngineSession session;
            try
            {
                session = await engine.StartAsync(s, ct).ConfigureAwait(false);
            }
            catch (EngineStartException e)
            {
                scores.Add(new StrategyScore(s, 0, targets.Count, e.Message));
                continue;
            }

            await using (session.ConfigureAwait(false))
            {
                var passed = await CheckAsync(prober, targets, ct).ConfigureAwait(false);
                scores.Add(session.IsRunning
                    ? new StrategyScore(s, passed, targets.Count, null)
                    : new StrategyScore(s, 0, targets.Count, "движок завершился во время проверки"));
            }
        }
        // Стабильная сортировка: при равенстве выигрывает стоящая раньше (текущая стратегия идёт первой).
        return scores.OrderByDescending(x => x.Passed).ToList();
    }

    public static async Task<int> CheckAsync(IProber prober, IReadOnlyList<string> targets, CancellationToken ct) =>
        (await prober.ProbeAllAsync(targets, ct).ConfigureAwait(false)).Count(r => r.Ok);
}
