using System.Diagnostics;
using System.Text;
using BypassTray.Ipc.Endpoint;

namespace BypassTray.Application.Core;

/// <summary>Предложение запуска EXE ядра: путь + аргументы (для ProcessStartInfo.ArgumentList).</summary>
public sealed record DaemonLaunchProposal(string ExePath, IReadOnlyList<string> Arguments)
{
    public string DisplayArguments => string.Join(' ', Arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
}

/// <summary>Результат запуска демона: процесс + накопленный stderr (для текста раннего отказа).</summary>
public sealed record DaemonLaunch(Process Process, StringBuilder StdErr);

/// <summary>
/// Поиск/запуск демона: endpoint есть и отвечает → подключиться; иначе предложение
/// запуска EXE (serve -data-dir) и ожидание нового endpoint.json с таймаутом.
/// Блокировку профиля (daemon.lock) не удаляем: ядро держит её через LockFileEx,
/// и после смерти процесса ОС освобождает блокировку сама (internal/transport/lock_windows.go).
/// </summary>
public static class DaemonLauncher
{
    public const string ExeFileName = "bypass-manager.exe";
    private const int MaxStdErrChars = 4096;

    /// <summary>
    /// Строит предложение запуска; exePath=null — путь неизвестен (предложение без EXE).
    /// componentsDir (каталог ядра -components) добавляется, если не пустой.
    /// </summary>
    public static DaemonLaunchProposal? BuildProposal(string? exePath, string dataDir, string? componentsDir = null)
    {
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return null;
        var arguments = new List<string> { "serve", "-data-dir", dataDir };
        if (!string.IsNullOrEmpty(componentsDir))
        {
            arguments.Add("-components");
            arguments.Add(componentsDir);
        }
        return new DaemonLaunchProposal(exePath, arguments);
    }

    /// <summary>
    /// Запускает демон. Только ArgumentList — путь с пробелом не склеивается строкой.
    /// stderr читается в фон (с запасом по объёму): текст раннего отказа демона
    /// (например «другой экземпляр демона уже работает с этим профилем») нужен лаунчеру.
    /// </summary>
    public static DaemonLaunch Launch(DaemonLaunchProposal proposal)
    {
        var psi = new ProcessStartInfo
        {
            FileName = proposal.ExePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in proposal.Arguments)
            psi.ArgumentList.Add(argument);
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить демон ядра.");

        var stderr = new StringBuilder();
        _ = Task.Run(() => ReadStdErrAsync(process, stderr));
        return new DaemonLaunch(process, stderr);
    }

    private static async Task ReadStdErrAsync(Process process, StringBuilder stderr)
    {
        try
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                lock (stderr)
                    if (stderr.Length < MaxStdErrChars)
                        stderr.AppendLine(line);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // Чтение stderr прекращается вместе с процессом (канал закрыт) — это не ошибка запуска.
        }
    }

    /// <summary>
    /// Ждёт новый рабочий endpoint.json (появление или смена по сравнению с previous)
    /// до таймаута; null — таймаут или ранний выход процесса (watch.HasExited).
    /// Токен в возвращаемом значении есть, в логах не используется.
    /// </summary>
    public static async Task<EndpointInfo?> WaitForEndpointAsync(
        string dataDir, EndpointInfo? previous, TimeSpan timeout, CancellationToken cancellationToken,
        Process? watch = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var info = EndpointFile.TryRead(dataDir, out _);
                if (info is not null && (previous is null || !SameEndpoint(info, previous)))
                    return info;
                if (watch is { HasExited: true })
                    break; // демон завершился на старте (например, профиль занят) — endpoint не появится
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Таймаут: возвращаем endpoint только если он новый (отличается от previous).
            var final = EndpointFile.TryRead(dataDir, out _);
            return final is not null && (previous is null || !SameEndpoint(final, previous)) ? final : null;
        }
        return null;
    }

    private static bool SameEndpoint(EndpointInfo a, EndpointInfo b) =>
        a.Host == b.Host && a.Port == b.Port && a.Token == b.Token;
}