using System.Diagnostics;

namespace ZapretSmart.Core.Engine;

public sealed class EngineRunner(string executablePath) : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;

    /// <summary>Одно задание на всё приложение: дескриптор живёт до конца процесса и закрывается ОС при его смерти.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static readonly Lazy<KillOnCloseJob> SharedJob = new(() => new KillOnCloseJob());

    public event Action<string>? Output;

    /// <summary>Только stderr, дополнительно к Output. Туда движок пишет причину отказа, а stdout он сбрасывает при выходе, и та строка тонет в хвосте.</summary>
    public event Action<string>? ErrorOutput;
    public event Action<int>? Exited;

    public string ExecutablePath { get; } = executablePath;

    public bool IsRunning
    {
        get { lock (_gate) return _process is { HasExited: false }; }
    }

    public void Start(IReadOnlyList<string> argv)
    {
        lock (_gate)
        {
            if (_process is { HasExited: false })
                throw new InvalidOperationException("Движок уже запущен");
            if (!File.Exists(ExecutablePath))
                throw new FileNotFoundException("Не найден исполняемый файл движка", ExecutablePath);

            var psi = new ProcessStartInfo(ExecutablePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(ExecutablePath)!,
            };
            foreach (var a in argv) psi.ArgumentList.Add(a);

            var ownDriver = Path.Combine(Path.GetDirectoryName(ExecutablePath)!, WinDivertDoctor.DriverFile);
            if (WinDivertDoctor.RepairStaleService(ownDriver) is { } repaired) Output?.Invoke("! " + repaired);

            _process?.Dispose();
            _process = null;
            var p = new Process { StartInfo = psi };
            var openFailed = false;
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) Output?.Invoke(e.Data); };
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                if (e.Data.Contains(WinDivertDoctor.OpenFailedMarker, StringComparison.Ordinal)) openFailed = true;
                ErrorOutput?.Invoke(e.Data);
                Output?.Invoke(e.Data);
            };
            p.Exited += (_, _) =>
            {
                int code;
                try
                {
                    // Exited приходит раньше, чем дочитан перенаправленный вывод. WaitForExit() без таймаута
                    // ждёт конца потоков: иначе последняя строка движка (причина падения) терялась бы.
                    p.WaitForExit();
                    code = p.ExitCode;
                }
                catch (InvalidOperationException)
                {
                    // Dispose уже освободил процесс; исключение в пуле потоков уронило бы приложение.
                    return;
                }
                // Код выхода winws после отказа WinDivert: это код ошибки Windows, объясняем его по-человечески.
                if (openFailed && WinDivertDoctor.Explain(code, File.Exists(ownDriver)) is { } hint)
                {
                    ErrorOutput?.Invoke("! " + hint);
                    Output?.Invoke("! " + hint);
                }
                Exited?.Invoke(code);
            };

            try
            {
                p.Start();
                _process = p;
                BindToAppLifetime(p);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                // Даже при мгновенном выходе обработчик должен дождаться обоих каналов вывода.
                p.EnableRaisingEvents = true;
            }
            catch
            {
                if (_process is null) p.Dispose();
                else Dispose();
                throw;
            }
        }
    }

    private void BindToAppLifetime(Process p)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            SharedJob.Value.Assign(p);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            // Движок работает и без этого, но при падении приложения останется в фоне: предупреждаем, а не падаем.
            Output?.Invoke("! Движок не привязан к приложению (" + e.Message + "): при аварийном закрытии его придётся завершить вручную");
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Process? p;
        lock (_gate) p = _process;
        if (p is null || p.HasExited) return;

        // WinDivert-хэндл закрывается вместе с процессом, поэтому жёсткое завершение безопасно для сети.
        p.Kill(entireProcessTree: true);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
            _process?.Dispose();
            _process = null;
        }
    }
}
