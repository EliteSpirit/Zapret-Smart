using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZapretSmart.Core.Community;
using ZapretSmart.Core.Engine;
using ZapretSmart.Core.Lists;
using ZapretSmart.Core.Search;
using ZapretSmart.Core.Storage;
using ZapretSmart.Core.Strategies;

namespace ZapretSmart.App.ViewModels;

public sealed record ScoreRow(string Label, string Result, string Latency, bool IsFull, bool IsFailed = false)
{
    public bool IsZero => !IsFull && !IsFailed && Latency.Length == 0;

    public static ScoreRow From(CandidateScore s) => new(
        s.Candidate.Label,
        s.Error is not null ? "ошибка движка" : $"{s.Passed}/{s.Total}",
        s.Passed > 0 ? $"{s.MedianLatency.TotalMilliseconds:0} мс" : "",
        s.IsFull,
        s.Error is not null);
}

/// <summary>Шаг поиска. Пока поиск не запущен, шаги объясняют, что он будет делать; во время поиска показывают, где он сейчас.</summary>
public sealed partial class SearchStep(int number, string title, string hint, bool isLast) : ObservableObject
{
    public int Number { get; } = number;
    public string Title { get; } = title;
    public string Hint { get; } = hint;
    public bool IsLast { get; } = isLast;

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isDone;
}

public sealed partial class SearchViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan EngineReadyTimeout = TimeSpan.FromSeconds(8);

    private readonly MainWindowViewModel _main;
    private CancellationTokenSource? _cts;
    private WinwsEngineHost? _host;
    private IReadOnlyList<string> _blocked = [];
    private string? _tempDir;

    public SearchViewModel(MainWindowViewModel main)
    {
        _main = main;
        _targetsText = string.Join('\n', SearchTargets.Default);
        Groups = SearchTargets.Groups.Select(g => new TargetGroupOption(g, this)).ToList();
        SyncGroups();
    }

    public IReadOnlyList<int> Budgets { get; } = [3, 6, 10, 20];

    public IReadOnlyList<SearchStep> Steps { get; } =
    [
        new(1, "Без обхода", "Какие из сайтов на самом деле заблокированы", false),
        new(2, "Перебор", "Два десятка техник обхода по очереди", false),
        new(3, "Доводка", "Подбор параметров для двух лучших", false),
        new(4, "Проверка", "Победитель проверяется ещё дважды", true),
    ];

    /// <summary>0 — поиск не идёт и не завершён; 1..4 — текущий шаг; 5 — все шаги пройдены.</summary>
    public void SetStep(int current)
    {
        foreach (var step in Steps)
        {
            step.IsDone = step.Number < current;
            step.IsActive = step.Number == current;
        }
    }

    public ObservableCollection<ScoreRow> Tested { get; } = [];

    public bool IsWindows => OperatingSystem.IsWindows();

    [ObservableProperty] private string _targetsText;
    [ObservableProperty] private int _budgetMinutes = 6;
    [ObservableProperty] private string _phase = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _resultName = "Найденная стратегия";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveLabel))]
    [NotifyPropertyChangedFor(nameof(ShowUdpOptions))]
    private bool _isMetaMode;

    public string SaveLabel => IsMetaMode ? "Сохранить для раздачи" : "Сохранить стратегию";
    public bool ShowUdpOptions => Best is not null && !IsMetaMode;

    public string QuestHosts => string.Join(", ", MetaQuest.Hosts);
    public ShareViewModel Share => _main.Share;

    partial void OnIsMetaModeChanged(bool value)
    {
        // Обычный список пользователя остаётся в редакторе, результаты разных режимов не смешиваем.
        SetStep(0);
        Tested.Clear();
        Best = null;
        HasResult = false;
        Phase = Summary = "";
        ResultName = value ? "Meta Quest" : "Найденная стратегия";
    }

    /// <summary>Добавить к найденной стратегии QUIC (UDP 443): на нём Chrome грузит видео и Shorts YouTube.</summary>
    [ObservableProperty] private bool _addQuic = true;

    /// <summary>Добавить к найденной стратегии голос Discord (UDP): поиск его не проверяет и без этого не трогает.</summary>
    [ObservableProperty] private bool _addVoice = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveResultCommand))]
    private bool _isSearching;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveResultCommand))]
    [NotifyPropertyChangedFor(nameof(ShowUdpOptions))]
    private CandidateScore? _best;

    [ObservableProperty]
    private bool _hasResult;

    private IReadOnlyList<string> Targets =>
        TargetsText.Split('\n').Select(SearchTargets.Normalize).Where(t => t.Length > 0).Distinct().ToList();

    internal SearchOptions CurrentOptions()
    {
        var budget = TimeSpan.FromMinutes(BudgetMinutes);
        return IsMetaMode ? MetaQuest.Options(budget) : new SearchOptions { Targets = Targets, TimeBudget = budget };
    }

    /// <summary>Сервисы с CDN: галка добавляет в список все их цели или убирает их.</summary>
    public IReadOnlyList<TargetGroupOption> Groups { get; }

    private bool _syncingGroups;

    partial void OnTargetsTextChanged(string value) => SyncGroups();

    private void SyncGroups()
    {
        if (_syncingGroups || Groups is null) return;
        _syncingGroups = true;
        var selected = SearchTargets.SelectedGroups(Targets);
        foreach (var g in Groups) g.IsSelected = selected.Contains(g.Group.Id);
        _syncingGroups = false;
    }

    internal void SetGroup(TargetGroup group, bool on)
    {
        if (_syncingGroups) return;
        var targets = Targets.ToList();
        if (on) targets.AddRange(group.Targets.Where(t => !targets.Contains(t)));
        else targets.RemoveAll(group.Targets.Contains);
        TargetsText = string.Join('\n', targets);
    }

    private bool CanStart() => IsWindows && !IsSearching;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task Start()
    {
        var options = CurrentOptions();
        var targets = options.Targets;
        var invalid = targets.Where(t => !SearchTargets.IsValid(t)).ToList();
        if (targets.Count == 0 || invalid.Count > 0)
        {
            Summary = targets.Count == 0 ? "Укажите хотя бы один домен." : "Это не домены и не адреса файлов: " + string.Join(", ", invalid);
            return;
        }

        IsSearching = true;
        _main.IsSearching = true;
        SetStep(0);
        HasResult = false;
        Best = null;
        Tested.Clear();
        Summary = "";
        var run = _cts = new CancellationTokenSource();
        var bypassWasOn = _main.IsRunning;
        var runningId = _main.SelectedStrategy?.Strategy.Id;

        try
        {
            if (bypassWasOn)
            {
                _main.AppendLog("Поиск: основной обход остановлен на время поиска");
                await _main.StopEngineAsync();
            }

            _tempDir = Path.Combine(Path.GetTempPath(), "ZapretSmart-search-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(_tempDir);
            await File.WriteAllLinesAsync(Path.Combine(_tempDir, SearchOptions.TargetsListId + ".txt"),
                IsMetaMode ? MetaQuest.Hosts : SearchTargets.Hosts(targets), run.Token);

            var layout = _main.Paths.Layout with { ListsDir = _tempDir, IpsetsDir = _tempDir };
            _host = new WinwsEngineHost(_main.Paths.EngineExe, layout, EngineReadyTimeout);
            await using var proxy = IsMetaMode ? MetaQuest.CreateLocalProxy() : null;
            proxy?.Start();
            var prober = proxy is null ? new HttpsProber(ProbeTimeout) : MetaQuest.CreateProber(proxy, ProbeTimeout);
            var search = new StrategySearch(_host, prober);
            var progress = new Progress<SearchProgress>(p =>
            {
                if (_cts == run && !HasResult) OnProgress(p);
            });

            var result = await Task.Run(() => search.RunAsync(options, progress, run.Token));
            ApplyResult(result, targets);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            SetStep(0);
            Phase = "Поиск отменён";
        }
        catch (OperationCanceledException e)
        {
            SetStep(0);
            Phase = "Поиск прерван";
            Summary = "Проверка прервалась до завершения поиска. Подробности в журнале.";
            _main.AppendLog($"Поиск прерван · {e.GetBaseException().Message}");
        }
        catch (SearchAbortedException e)
        {
            SetStep(0);
            Phase = "Поиск прерван";
            // Отказ WinDivert движок уже объяснил строкой «! ...», общий совет поверх него только сбивал бы.
            Summary = !e.EngineError || e.Message.Contains("| ! ", StringComparison.Ordinal)
                ? e.Message
                : e.Message + ". Запущено ли приложение от имени администратора? Не мешает ли антивирус?";
        }
        catch (FileNotFoundException)
        {
            SetStep(0);
            Phase = "Поиск прерван";
            Summary = "Не найден движок: " + _main.Paths.EngineExe;
        }
        catch (Exception e) when (e is StrategyRejectedException or IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            SetStep(0);
            Phase = "Поиск прерван";
            Summary = e.Message;
        }
        finally
        {
            Cleanup();
            IsSearching = false;
            _main.IsSearching = false;
            if (bypassWasOn && _main.StartCommand.CanExecute(null))
            {
                _main.SelectedStrategy = _main.Strategies.FirstOrDefault(x => x.Strategy.Id == runningId) ?? _main.SelectedStrategy;
                _main.AppendLog("Поиск: основной обход включается обратно");
                _main.StartCommand.Execute(null);
            }
        }
    }

    private bool CanCancel() => IsSearching;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    private bool CanSaveResult() => !IsSearching && Best is not null && (!IsMetaMode || Best.IsFull);

    [RelayCommand(CanExecute = nameof(CanSaveResult))]
    private void SaveResult()
    {
        if (!CanSaveResult()) return;
        var name = string.IsNullOrWhiteSpace(ResultName) ? (IsMetaMode ? "Meta Quest" : "Найденная стратегия") : ResultName.Trim();
        var id = UserStrategyStore.NewId();
        var strategy = IsMetaMode
            ? CandidateGenerator.ToProbeStrategy(Best!.Candidate, id) with
            {
                Id = id, Name = name,
                Description = $"Meta Quest · HTTPS через прокси, {Best.Passed}/{Best.Total} проверок. {Best.Candidate.Label}. Проверено на ПК {DateTime.Now:dd.MM.yyyy}.",
            }
            : BuildRegularStrategy(id, name);
        try
        {
            _main.ListStore.WriteHostlist(id, IsMetaMode ? MetaQuest.Hosts : SearchTargets.Hosts(_blocked));
            _main.UserStrategies.Save(strategy);
        }
        catch (Exception e) when (e is StrategyRejectedException or IOException or UnauthorizedAccessException)
        {
            Summary += "\nНе сохранено: " + e.Message;
            return;
        }
        if (IsMetaMode)
        {
            _main.ReloadStrategies(_main.SelectedStrategy?.Strategy.Id);
            var saved = _main.Strategies.FirstOrDefault(item => item.Strategy.Id == id);
            if (saved is null)
            {
                Summary += "\nНе удалось загрузить сохранённую стратегию.";
                return;
            }
            _main.Share.Strategy = saved;
            Summary += $"\n«{name}» выбрана для раздачи. Стратегия браузера на ПК не изменилась.";
            return;
        }
        _main.ReloadStrategies(id);
        Summary += _main.IsRunning
            ? $"\nСохранено как «{name}». Сейчас работает другая стратегия: выключите обход и выберите новую на вкладке «Обход»."
            : $"\nСохранено как «{name}» и выбрано на вкладке «Обход».";
    }

    private Strategy BuildRegularStrategy(string id, string name)
    {
        // Сайты, на которых стратегию нашли, кладём в собственный список: в general и blocked их может не быть.
        string[] lists = [id, "general", Subscriptions.BlockedDomains.Id];
        var udp = (AddQuic, AddVoice) switch
        {
            (true, true) => " " + UdpProfiles.UdpNote,
            (true, false) => " UDP: QUIC (видео и Shorts YouTube), настройки из готовой стратегии, поиском не проверялся. Голос Discord не перехватывается.",
            (false, true) => " UDP: голос Discord, настройки из готовой стратегии, поиском не проверялся. QUIC не перехватывается.",
            _ => " QUIC и голос Discord не перехватываются.",
        };
        return UdpProfiles.Add(CandidateGenerator.ToStrategy(Best!.Candidate, id, name, lists, autoHostlist: true,
            $"Найдена поиском {DateTime.Now:dd.MM.yyyy}: {Best.Passed}/{Best.Total} целей, {Best.MedianLatency.TotalMilliseconds:0} мс. {Best.Candidate.Label}. Списки: сайты из поиска ({id}), general, blocked и автосписок." + udp),
            AddQuic, AddVoice, lists);
    }

    private void OnProgress(SearchProgress p)
    {
        if (p.Phase == SearchPhase.Done) return;
        foreach (var step in Steps)
        {
            var current = step.Number == (int)p.Phase + 1;
            if (step.IsActive && !current) step.IsDone = true;
            step.IsActive = current;
        }
        if (IsMetaMode && p.Baseline is not null) Summary = QuestBaseline(p.Baseline);
        Phase = p.Phase switch
        {
            SearchPhase.Baseline => "Проверка без обхода",
            SearchPhase.Explore => $"Перебор техник: {p.Message}",
            SearchPhase.Refine => $"Доводка: {p.Message}",
            SearchPhase.Verify => $"Повторная проверка: {p.Message}",
            _ => p.Message,
        };
        if (p.Tested is not null) Tested.Insert(0, ScoreRow.From(p.Tested));
    }

    private static string QuestBaseline(IReadOnlyList<ProbeResult> results)
    {
        var store = results.FirstOrDefault(r => r.Domain == MetaQuest.Store);
        if (store is null) return "";
        var page = store.Ok ? "HTML, CSS и JavaScript загружены" : store.Error ?? "ошибка загрузки";
        static string Status(ProbeResult r) => r.Ok ? $"HTTP {r.HttpStatus}"
            : r.Error == "таймаут" ? "таймаут" : "нет ответа";
        var other = results.Where(r => r.Domain != MetaQuest.Store)
            .Select(r => $"{SearchTargets.Host(r.Domain)} — {Status(r)}");
        return "До подбора · " + page + ".\n" + string.Join(", ", other)
            + (results.Any(r => r.Domain == "graph.oculus.com" && r.HttpStatus == 400)
                ? "\nAPI может отвечать 400 на проверку без параметров." : "");
    }

    public void ApplyResult(SearchResult r, IReadOnlyList<string> targets)
    {
        HasResult = true;
        Phase = r.Message;
        foreach (var step in Steps)
        {
            step.IsActive = false;
            step.IsDone = r.CompletedPhases.Contains((SearchPhase)(step.Number - 1));
        }
        Best = r.Best;
        _blocked = r.Blocked;
        var lines = new List<string>();
        if (IsMetaMode)
        {
            Phase = r.Best is not null ? "Вариант для проверки на Quest" : "Нет подтверждённого варианта для Quest";
            if (r.Baseline.Count > 0) lines.Add(QuestBaseline(r.Baseline));
            if (r.Blocked.Count == 0 && r.NotBlocked.Count > 0)
                lines.Add("Проверки на ПК прошли и без стратегии. Улучшение на шлеме не подтверждено.");
            if (r.Best is { IsFull: true } best)
                lines.Add($"{best.Candidate.Label} · {best.Passed}/{best.Total} проверок, {best.MedianLatency.TotalMilliseconds:0} мс. Два повтора прошли на ПК. После сохранения проверьте магазин в шлеме.");
            else
            {
                lines.Add("Подтвердить весь набор проверок не удалось. Частичный результат не сохраняется.");
                if (r.Unreachable.Count > 0)
                    lines.Add("Не прошли проверку ни разу: " + SearchTargets.DisplayList(r.Unreachable));
            }
            if (r.BudgetExhausted) lines.Add("Поиск ограничен по времени.");
            Summary = string.Join('\n', lines);
            return;
        }
        if (r.NotBlocked.Count > 0) lines.Add("Открываются и без обхода: " + SearchTargets.DisplayList(r.NotBlocked));
        if (r.Blocked.Count == 0 && r.BudgetExhausted)
        {
            lines.Add("Не хватило времени на исходную проверку сайтов.");
        }
        else if (r.Blocked.Count == 0)
        {
            lines.Add("Ни одна цель не заблокирована — искать нечего. Если сайты на самом деле не работают в браузере: проверьте, не включён ли VPN или другой обход (GoodbyeDPI, zapret) — тогда проверка идёт через них.");
        }
        else if (r.Best is null)
        {
            if (r.Ranking.Any(s => s.Passed > 0))
                lines.Add("Некоторые цели открывались, но подтвердить результат повторными проверками не удалось.");
            else if (r.Ranking.Any(s => s.Error is null))
                lines.Add("Ни одна из проверенных стратегий не открыла недоступные цели.");
            else
                lines.Add("Не удалось завершить проверку ни одной стратегии.");
        }
        else
        {
            lines.Add($"Лучшее: {r.Best.Candidate.Label}: {r.Best.Passed}/{r.Best.Total}, {r.Best.MedianLatency.TotalMilliseconds:0} мс, подтверждено повторными прогонами.");
            if (r.MissedByBest.Count > 0)
                lines.Add("С ней не открылись, хотя открывались другими вариантами (см. список ниже): " + SearchTargets.DisplayList(r.MissedByBest));
            if (r.Unreachable.Count > 0)
                lines.Add("Не открылись ни с одним из проверенных вариантов: " + SearchTargets.DisplayList(r.Unreachable));
        }
        if (r.BudgetExhausted) lines.Add("Поиск ограничен по времени. Для более полной проверки увеличьте лимит.");
        if (_main.CommunityEnabled && r.Best is not null)
        {
            lines.Add(!CommunityReports.IsStandardTargets(targets)
                ? "В базу сообщества ничего не отправлено: цели отличаются от стандартного набора."
                : "Сервер базы сообщества ещё не запущен — ничего не отправлено.");
        }
        Summary = string.Join('\n', lines);
    }

    private void Cleanup()
    {
        _host?.Dispose();
        _host = null;
        _cts?.Dispose();
        _cts = null;
        if (_tempDir is null) return;
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
        _tempDir = null;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _host?.Dispose();
    }
}

/// <summary>Галка сервиса на странице поиска.</summary>
public sealed partial class TargetGroupOption(TargetGroup group, SearchViewModel owner) : ObservableObject
{
    public TargetGroup Group { get; } = group;

    public string Title => $"{Group.Name}: {Group.Description}";

    [ObservableProperty] private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => owner.SetGroup(Group, value);
}
