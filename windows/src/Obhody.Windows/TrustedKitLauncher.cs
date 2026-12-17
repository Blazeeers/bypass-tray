using System.Diagnostics;

namespace Obhody.Windows;

/// <summary>
/// UAC-брокер: единая точка повышения прав. Интерфейс работает без
/// постоянного повышения; повышение требуется только для запуска
/// доверенного комплекта и создания задачи планировщика.
/// </summary>
public static class UacBroker
{
    /// <summary>Запуск с запросом повышения (verb runas). Аргументы не проходят через оболочку.</summary>
    public static Process? RunElevated(string executable, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? "",
            UseShellExecute = true,
            Verb = "runas",
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo);
    }
}

/// <summary>
/// Запуск доверенного комплекта: разовая задача планировщика с наивысшими
/// правами, запуск, удаление задачи. Имя и аргументы проверяются до запуска;
/// путь комплекта задаётся владельцем установки.
/// </summary>
public static class TrustedKitLauncher
{
    private const string TaskName = "Obhody.TrustedKit";

    /// <summary>Символы, недопустимые в аргументах комплекта (оболочка не используется,
    /// но schtasks трактует /TR как строку командной строки).</summary>
    private static readonly char[] ForbiddenArgumentChars = ['&', '|', '<', '>', '^', '%', '"'];

    public static LaunchResult Launch(string kitExe, IReadOnlyList<string> arguments)
    {
        if (!File.Exists(kitExe))
        {
            return new LaunchResult(false, "Комплект не найден: " + kitExe);
        }

        foreach (var argument in arguments)
        {
            if (argument.Any(c => ForbiddenArgumentChars.Contains(c)))
            {
                return new LaunchResult(false, "Недопустимый символ в аргументе комплекта");
            }
        }

        // Имя задачи фиксировано; командная строка комплекта — одной строкой /TR.
        // Планировщик не кавычит путь с пробелами сам — кавычки ставим явно.
        // /SC ONCE требует /ST — задаём текущее время; запуск выполняется
        // сразу командой /Run, время старта роли не играет.
        var quotedExe = kitExe.Contains(' ') ? '"' + kitExe + '"' : kitExe;
        var commandLine = arguments.Count == 0
            ? quotedExe
            : quotedExe + " " + string.Join(" ", arguments.Select(a => a.Contains(' ') ? '"' + a + '"' : a));
        var createArgs = new List<string>
        {
            "/Create", "/TN", TaskName, "/TR", commandLine,
            "/SC", "ONCE", "/ST", DateTime.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            "/RL", "HIGHEST", "/F",
        };

        var create = RunSchtasks(createArgs);
        if (!create.Success)
        {
            return new LaunchResult(false, "Не удалось создать задачу: " + create.Output);
        }

        try
        {
            var run = RunSchtasks(["/Run", "/TN", TaskName]);
            return run.Success
                ? new LaunchResult(true, null)
                : new LaunchResult(false, "Задача не запустилась: " + run.Output);
        }
        finally
        {
            RunSchtasks(["/Delete", "/TN", TaskName, "/F"]);
        }
    }

    private static (bool Success, string Output) RunSchtasks(IReadOnlyList<string> arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo("schtasks.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return (false, "schtasks не запустился");
            }

            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit(10_000);
            return (process.ExitCode == 0, output.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public sealed record LaunchResult(bool Success, string? Error);
}