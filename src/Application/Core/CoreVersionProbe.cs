using System.Diagnostics;
using System.Text.RegularExpressions;

namespace BypassTray.Application.Core;

/// <summary>Результат пробы версии ядра: версия (null — не определена) и причина отказа (честный текст).</summary>
public sealed record CoreVersionProbeResult(string? Version, string? Error);

/// <summary>
/// Честная проба версии ядра (пакет C2, п.1): запуск «&lt;exe&gt; version»
/// (и «bypass-ctl version», если он лежит рядом) с разбором вывода.
/// FileVersionInfo может дать пусто — тогда раньше появлялось «нет данных» без причины;
/// здесь причина видна: «exe ответил ошибкой: …». Проба процессов — шов конструктора
/// (тесты подставляют фейковый раннер); реальный раннер не показывает окно (CreateNoWindow).
/// </summary>
public sealed class CoreVersionProbe
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private const int MaxErrorChars = 200;
    private static readonly Regex VersionRegex = new(@"\d+(?:\.\d+)+", RegexOptions.CultureInvariant);

    private readonly Func<string, IReadOnlyList<string>, Task<(string StdOut, string StdErr, bool ExitedOk)>> _runner;

    public CoreVersionProbe(
        Func<string, IReadOnlyList<string>, Task<(string StdOut, string StdErr, bool ExitedOk)>>? runner = null)
        => _runner = runner ?? RunProcessAsync;

    /// <summary>
    /// Проба версии: сначала сам EXE («version»), затем bypass-ctl.exe рядом (если есть).
    /// Версия ищется в stdout, затем в stderr; если версии нет ни там, ни там —
    /// Version=null и причина отказа в Error (stderr/исключение, усечённо).
    /// </summary>
    public async Task<CoreVersionProbeResult> ProbeAsync(string exePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new CoreVersionProbeResult(null, "путь к EXE не задан или файл не найден");

        var candidates = new List<(string Exe, IReadOnlyList<string> Args)> { (exePath, ["version"]) };
        var ctl = Path.Combine(Path.GetDirectoryName(exePath) ?? string.Empty, "bypass-ctl.exe");
        if (File.Exists(ctl))
            candidates.Add((ctl, ["version"]));

        string? lastError = null;
        foreach (var (exe, args) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var (stdout, stderr, exitedOk) = await _runner(exe, args).ConfigureAwait(false);
                var version = ParseVersion(stdout) ?? ParseVersion(stderr);
                if (version is not null)
                    return new CoreVersionProbeResult(version, null);
                lastError = Truncate(FirstNonEmpty(stderr, stdout) ?? "exe не вернул версию");
                if (exitedOk && candidates.Count == 1)
                    break; // exe ответил штатно, но версии в выводе нет — пробовать нечего
            }
            catch (Exception ex)
            {
                lastError = Truncate(ex.Message);
            }
        }
        return new CoreVersionProbeResult(null, lastError ?? "нет ответа");
    }

    /// <summary>Версия из вывода: первый токен вида N.N[.N…]; null — в выводе версии нет.</summary>
    public static string? ParseVersion(string? output)
    {
        var match = VersionRegex.Match(output ?? string.Empty);
        return match.Success ? match.Value : null;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string Truncate(string text) =>
        text.Length <= MaxErrorChars ? text : text[..MaxErrorChars] + "…";

    private static async Task<(string StdOut, string StdErr, bool ExitedOk)> RunProcessAsync(
        string exe, IReadOnlyList<string> args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (var argument in args)
            process.StartInfo.ArgumentList.Add(argument);
        process.Start();

        using var timeout = new CancellationTokenSource(ProbeTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { /* процесс уже мёртв */ }
            throw new TimeoutException($"exe не ответил за {ProbeTimeout.TotalSeconds:0} с");
        }

        var stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        var stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
        return (stdout, stderr, process.ExitCode == 0);
    }
}