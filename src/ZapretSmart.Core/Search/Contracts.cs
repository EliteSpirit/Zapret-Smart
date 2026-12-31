using ZapretSmart.Core.Strategies;

namespace ZapretSmart.Core.Search;

public sealed record ProbeResult(string Domain, bool Ok, TimeSpan Elapsed, long Bytes, string? Error)
{
    public int? HttpStatus { get; init; }
}

public interface IProber
{
    Task<ProbeResult> ProbeAsync(string domain, CancellationToken ct);
}

public interface IEngineSession : IAsyncDisposable
{
    /// <summary>Если процесс завершился до окончания проверки, её результат нельзя засчитывать.</summary>
    bool IsRunning { get; }
}

public interface IEngineHost
{
    /// <summary>Запускает движок и дожидается начала перехвата. Движок останавливается при DisposeAsync сессии.</summary>
    Task<IEngineSession> StartAsync(Strategy strategy, CancellationToken ct);
}

public sealed class EngineStartException(string message) : Exception(message);
