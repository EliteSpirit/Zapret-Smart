using ZapretSmart.Core.Engine;
using ZapretSmart.Core.Strategies;

namespace ZapretSmart.Core.Search;

/// <summary>Dispose синхронно убивает все запущенные хостом движки: при выходе из приложения асинхронная отмена не успевает.</summary>
public sealed class WinwsEngineHost(string executablePath, EngineLayout layout, TimeSpan readyTimeout, EngineScope scope = EngineScope.Pc) : IEngineHost, IDisposable
{
    public const string ReadyMarker = "capture is started";

    private readonly Dictionary<EngineRunner, TaskCompletionSource> _live = [];
    private bool _disposed;

    public async Task<IEngineSession> StartAsync(Strategy strategy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var argv = EngineCommandBuilder.Build(strategy, layout, scope).Argv;
        var runner = new EngineRunner(executablePath);
        var output = new Queue<string>();
        var errors = new Queue<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Remember(Queue<string> lines, string line, int limit)
        {
            if (ready.Task.IsCompleted || string.IsNullOrWhiteSpace(line)) return;
            lock (output)
            {
                if (lines.Count == limit) lines.Dequeue();
                lines.Enqueue(line);
            }
        }

        string Tail()
        {
            lock (output)
            {
                var rest = output.Where(l => !errors.Contains(l)).TakeLast(5 - errors.Count);
                return string.Join(" | ", errors.Concat(rest));
            }
        }

        runner.Output += line =>
        {
            if (line.Trim() is ReadyMarker or "windivert initialized. capture is started.") ready.TrySetResult();
            else Remember(output, line, 8);
        };
        runner.ErrorOutput += line => Remember(errors, line, 3);
        runner.Exited += code =>
        {
            if (!ready.Task.IsCompleted)
                ready.TrySetException(new EngineStartException($"движок завершился с кодом {code}: {Tail()}"));
        };

        try
        {
            lock (_live)
            {
                ct.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed, this);
                _live.Add(runner, ready);
                runner.Start(argv);
            }
            await ready.Task.WaitAsync(readyTimeout, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            // Антивирус заблокировал запуск, файл занят или нет прав.
            Release(runner);
            throw new EngineStartException("не удалось запустить движок: " + e.Message);
        }
        catch (TimeoutException)
        {
            Release(runner);
            throw new EngineStartException($"движок не начал перехват за {readyTimeout.TotalSeconds:0} с: {Tail()}");
        }
        catch
        {
            Release(runner);
            throw;
        }
        return new Session(this, runner);
    }

    private bool Remove(EngineRunner runner)
    {
        lock (_live) return _live.Remove(runner);
    }

    private void Release(EngineRunner runner)
    {
        if (Remove(runner)) runner.Dispose();
    }

    public void Dispose()
    {
        lock (_live)
        {
            _disposed = true;
            foreach (var (runner, ready) in _live)
            {
                ready.TrySetCanceled();
                runner.Dispose();
            }
            _live.Clear();
        }
    }

    private sealed class Session(WinwsEngineHost host, EngineRunner runner) : IEngineSession
    {
        public bool IsRunning => runner.IsRunning;

        public async ValueTask DisposeAsync()
        {
            if (!host.Remove(runner)) return;
            using (runner) await runner.StopAsync().ConfigureAwait(false);
        }
    }
}
