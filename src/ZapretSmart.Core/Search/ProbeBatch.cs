using System.Diagnostics;

namespace ZapretSmart.Core.Search;

internal static class ProbeBatch
{
    public static async Task<ProbeResult[]> ProbeAllAsync(this IProber prober, IReadOnlyList<string> targets, CancellationToken ct)
    {
        // У каждого запроса отдельное соединение. Ограничиваем нагрузку для длинных списков.
        var results = new ProbeResult[targets.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct };
        await Parallel.ForEachAsync(Enumerable.Range(0, targets.Count), options, async (i, token) =>
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                results[i] = await prober.ProbeAsync(targets[i], token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested && (e is OperationCanceledException or TimeoutException))
            {
                // Локальный таймаут одной цели не должен останавливать соседние проверки.
                results[i] = new ProbeResult(targets[i], false, Stopwatch.GetElapsedTime(start), 0, "таймаут");
            }
        }).ConfigureAwait(false);
        return results;
    }
}
