using System.Diagnostics;

namespace ZapretSmart.Core.Search;

public enum SearchPhase { Baseline, Explore, Refine, Verify, Done }

public sealed record CandidateScore(Candidate Candidate, IReadOnlyList<string> Failed, int Total, TimeSpan MedianLatency, string? Error)
{
    public int Passed => Total - Failed.Count;
    public bool IsFull => Total > 0 && Failed.Count == 0;
}

public sealed record SearchProgress(SearchPhase Phase, string Message, CandidateScore? Tested = null)
{
    public IReadOnlyList<ProbeResult>? Baseline { get; init; }
}

public sealed record SearchOptions
{
    public const string TargetsListId = "zs-search-targets";

    public required IReadOnlyList<string> Targets { get; init; }
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromMinutes(6);
    public int RefineSeeds { get; init; } = 2;
    public int VerifyRounds { get; init; } = 2;
    /// <summary>Проверять весь набор, включая доступные изначально адреса. Частичный успех не засчитывать.</summary>
    public bool RequireAllTargets { get; init; }
    /// <summary>Сетевые проверки на ПК не доказывают, что приложение на другом устройстве работает.</summary>
    public bool ContinueAfterSuccessfulBaseline { get; init; }
    /// <summary>Сколько подряд неудачных запусков движка считать поломкой, а не свойством кандидата.</summary>
    public int MaxEngineFailuresInRow { get; init; } = 3;
}

public sealed record SearchResult(
    IReadOnlyList<string> Blocked,
    IReadOnlyList<string> NotBlocked,
    IReadOnlyList<CandidateScore> Ranking,
    CandidateScore? Best,
    bool BudgetExhausted)
{
    public IReadOnlyList<ProbeResult> Baseline { get; init; } = [];
    public IReadOnlySet<SearchPhase> CompletedPhases { get; init; } = new HashSet<SearchPhase>();
    public string Message => Best is not null ? (Blocked.Count == 0 ? "Вариант для проверки: " : "Найдено: ") + Best.Candidate.Label
        : BudgetExhausted ? "Лимит времени исчерпан"
        : Blocked.Count == 0 && Ranking.Count == 0 ? "Все цели открываются без обхода" : "Рабочая стратегия не найдена";

    /// <summary>Цели, которые не открылись ни в одной завершённой проверке.</summary>
    public IReadOnlyList<string> Unreachable =>
        Ranking.Any(s => s.Error is null) ? Blocked.Where(t => Ranking.All(s => s.Failed.Contains(t))).ToList() : [];

    /// <summary>Цели, которые не открылись с лучшим кандидатом, хотя их открывал какой-то другой.</summary>
    public IReadOnlyList<string> MissedByBest => Best is null ? [] : Best.Failed.Except(Unreachable).ToList();
}

public sealed class SearchAbortedException(string message, bool engineError = false) : Exception(message)
{
    public bool EngineError { get; } = engineError;
}

public sealed class StrategySearch(IEngineHost engine, IProber prober, Func<TimeSpan>? clock = null)
{
    private readonly Func<TimeSpan> _clock = clock ?? StartStopwatch();

    private static Func<TimeSpan> StartStopwatch()
    {
        var sw = Stopwatch.StartNew();
        return () => sw.Elapsed;
    }

    public async Task<SearchResult> RunAsync(SearchOptions options, IProgress<SearchProgress>? progress, CancellationToken ct)
    {
        if (options.Targets.Count == 0)
            throw new ArgumentException("нужна хотя бы одна цель", nameof(options));

        ct.ThrowIfCancellationRequested();
        var deadline = _clock() + options.TimeBudget;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(options.TimeBudget);
        var token = budget.Token;
        var tested = new Dictionary<string, CandidateScore>();
        var engineFailures = 0;
        var longestRun = TimeSpan.Zero;
        var budgetLimited = false;
        List<string> blocked = [], notBlocked = [];
        ProbeResult[] baseline = [];
        var completed = new HashSet<SearchPhase>();
        CandidateScore? best = null;

        bool Eligible(CandidateScore score) => options.RequireAllTargets ? score.IsFull : score.Passed > 0;

        bool CanExplore()
        {
            token.ThrowIfCancellationRequested();
            var remaining = deadline - _clock();
            // Оставляем время на повторы, как только есть что подтверждать.
            if (remaining > TimeSpan.Zero && (options.VerifyRounds == 0 || !tested.Values.Any(Eligible)
                || remaining >= longestRun * (options.VerifyRounds + 1))) return true;
            budgetLimited = true;
            return false;
        }

        async Task<CandidateScore> MeasureAsync(Candidate candidate)
        {
            token.ThrowIfCancellationRequested();
            var start = _clock();
            var targets = options.RequireAllTargets || blocked.Count == 0 ? options.Targets : blocked;
            var score = await ScoreAsync(candidate, targets, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var elapsed = _clock() - start;
            if (elapsed > longestRun) longestRun = elapsed;
            engineFailures = score.Error is null ? 0 : engineFailures + 1;
            if (engineFailures >= options.MaxEngineFailuresInRow)
                throw new SearchAbortedException("Ошибка движка: " + score.Error, engineError: true);
            return score;
        }

        async Task TestAsync(Candidate c, SearchPhase phase)
        {
            if (tested.ContainsKey(c.Key)) return;
            progress?.Report(new SearchProgress(phase, c.Label));
            var score = await MeasureAsync(c).ConfigureAwait(false);
            tested[c.Key] = score;
            completed.Add(phase);
            progress?.Report(new SearchProgress(phase, c.Label, score));
        }

        async Task<bool> VerifyAsync(CandidateScore contender)
        {
            for (var round = 1; round <= options.VerifyRounds; round++)
            {
                if (_clock() >= deadline) return false;
                progress?.Report(new SearchProgress(SearchPhase.Verify,
                    $"{round}/{options.VerifyRounds} · {contender.Candidate.Label}"));
                var again = await MeasureAsync(contender.Candidate).ConfigureAwait(false);
                // Даже при том же счёте мог перестать открываться другой файл на том же домене.
                if (again.Error is not null || again.Failed.Except(contender.Failed).Any()) return false;
            }
            return true;
        }

        try
        {
            progress?.Report(new SearchProgress(SearchPhase.Baseline, "Проверка без обхода"));
            baseline = await prober.ProbeAllAsync(options.Targets, token).ConfigureAwait(false);
            completed.Add(SearchPhase.Baseline);
            blocked = baseline.Where(r => !r.Ok).Select(r => r.Domain).ToList();
            notBlocked = baseline.Where(r => r.Ok).Select(r => r.Domain).ToList();
            if (blocked.Count == 0 && !options.ContinueAfterSuccessfulBaseline)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new SearchProgress(SearchPhase.Done, "Все цели открываются без обхода"));
                return new SearchResult(blocked, notBlocked, [], null, false) { Baseline = baseline, CompletedPhases = completed };
            }
            progress?.Report(new SearchProgress(SearchPhase.Baseline, "Исходная проверка завершена") { Baseline = baseline });

            foreach (var c in CandidateGenerator.Explore())
            {
                if (tested.Values.Count(s => s.IsFull) >= options.RefineSeeds || !CanExplore()) break;
                await TestAsync(c, SearchPhase.Explore).ConfigureAwait(false);
            }

            var seeds = Rank(tested.Values).Where(s => s.Passed > 0).Take(options.RefineSeeds).ToList();
            foreach (var c in seeds.SelectMany(seed => CandidateGenerator.Refine(seed.Candidate)))
            {
                if (!CanExplore()) break;
                await TestAsync(c, SearchPhase.Refine).ConfigureAwait(false);
            }

            foreach (var contender in Rank(tested.Values).Where(Eligible).Take(3))
            {
                if (!await VerifyAsync(contender).ConfigureAwait(false)) continue;
                if (options.VerifyRounds > 0) completed.Add(SearchPhase.Verify);
                best = contender;
                break;
            }
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Таймер прерывает и запуск движка, и чтение ответа. Незавершённый замер не учитываем.
            budgetLimited = true;
        }

        ct.ThrowIfCancellationRequested();
        var result = new SearchResult(blocked, notBlocked, Rank(tested.Values).ToList(), best, budgetLimited || _clock() >= deadline)
            { Baseline = baseline, CompletedPhases = completed };
        progress?.Report(new SearchProgress(SearchPhase.Done, result.Message));
        return result;
    }

    public static IEnumerable<CandidateScore> Rank(IEnumerable<CandidateScore> scores) =>
        scores.OrderByDescending(s => s.Total == 0 ? 0 : (double)s.Passed / s.Total)
            .ThenBy(s => s.MedianLatency)
            .ThenBy(s => s.Candidate.Args.Count);

    private async Task<CandidateScore> ScoreAsync(Candidate c, IReadOnlyList<string> targets, CancellationToken ct)
    {
        IEngineSession session;
        try
        {
            session = await engine.StartAsync(CandidateGenerator.ToProbeStrategy(c, SearchOptions.TargetsListId), ct).ConfigureAwait(false);
        }
        catch (EngineStartException e)
        {
            return new CandidateScore(c, targets, targets.Count, TimeSpan.Zero, e.Message);
        }

        IReadOnlyList<ProbeResult> results;
        await using (session.ConfigureAwait(false))
        {
            results = await prober.ProbeAllAsync(targets, ct).ConfigureAwait(false);
            if (!session.IsRunning)
                return new CandidateScore(c, targets, targets.Count, TimeSpan.Zero, "движок завершился во время проверки");
        }

        var ok = results.Where(r => r.Ok).Select(r => r.Elapsed).Order().ToList();
        var failed = results.Where(r => !r.Ok).Select(r => r.Domain).ToList();
        var middle = ok.Count / 2;
        var median = ok.Count == 0 ? TimeSpan.Zero : ok.Count % 2 == 1 ? ok[middle]
            : ok[middle - 1] + (ok[middle] - ok[middle - 1]) / 2;
        return new CandidateScore(c, failed, targets.Count, median, null);
    }
}
