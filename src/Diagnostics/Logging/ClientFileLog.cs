using System.Text;

namespace BypassTray.Diagnostics.Logging;

/// <summary>
/// Файловый журнал клиента (пакет C1): каталог логов, client-YYYYMMDD.log, UTF-8,
/// дозапись, ротация по размеру (файл >= maxBytes → .1, старая ротация затирается).
/// Секреты не пишутся: вызывающий не передаёт токены endpoint.json, ключи и payload
/// (аргументы запуска демона токена не содержат). Ошибка записи журнал не роняет.
/// </summary>
public sealed class ClientFileLog
{
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly object _gate = new();

    public ClientFileLog(string? directory = null, long maxBytes = 5L * 1024 * 1024)
    {
        _directory = directory ?? DefaultDirectory;
        _maxBytes = maxBytes > 0 ? maxBytes : 5L * 1024 * 1024;
    }

    /// <summary>%LOCALAPPDATA%\BypassTray\logs.</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BypassTray", "logs");

    public void Info(string message) => Write("INFO", message);

    public void Error(string message) => Write("ERROR", message);

    /// <summary>Обрезка длинного текста (stderr демона) для журнала.</summary>
    public static string Truncate(string text, int maxChars = 2000) =>
        text.Length <= maxChars ? text : text[..maxChars] + "…";

    private void Write(string level, string message)
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_directory);
                var path = Path.Combine(_directory, $"client-{DateTime.Now:yyyyMMdd}.log");
                RotateIfNeeded(path);
                File.AppendAllText(path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch (IOException)
        {
            // журнал не роняет приложение
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void RotateIfNeeded(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < _maxBytes)
            return;
        var rotated = path + ".1";
        File.Delete(rotated); // старая ротация затирается
        File.Move(path, rotated);
    }
}