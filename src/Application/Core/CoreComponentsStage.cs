using System.Security.Cryptography;

namespace BypassTray.Application.Core;

/// <summary>
/// Результат подготовки набора компонентов: путь к каталогу, признак готовности
/// и причина ошибки (понятный текст, без стека). Ready=false — набор не использовать.
/// </summary>
public sealed record PreparedResult(string? StagePath, bool Ready, string? Error);

/// <summary>
/// Подготовка плоского каталога компонентов для ядра (-components): ядро читает
/// nodes.json и движки (xray.exe, sing-box.exe) из одного каталога
/// (internal/component/network.go, internal/component/process.go), а приложение
/// ставит движки в подпапки &lt;components&gt;\&lt;name&gt;\&lt;name&gt;.exe,
/// и nodes.json оператор кладёт в data-dir. Сборка — &lt;data&gt;\core-components.
/// Копии пишутся атомарно (временный файл в том же каталоге + File.Move с заменой);
/// при совпавших длине и времени содержимое всё равно сверяется по SHA-256.
/// Пропавший исходник удаляет устаревшую копию; ошибка ввода-вывода наблюдаема в Error.
/// </summary>
public static class CoreComponentsStage
{
    private static readonly string[] EngineNames = ["xray", "sing-box"];
    private static readonly object Gate = new(); // два одновременных Prepare не должны давать битый набор

    /// <summary>
    /// Собирает каталог &lt;data&gt;\core-components и возвращает его путь; null — если
    /// входные данные пустые или подготовка не удалась (причина — в <see cref="PrepareResult"/>).
    /// </summary>
    public static string? Prepare(string dataDir, string componentsDir)
    {
        var result = PrepareResult(dataDir, componentsDir);
        return result.Ready ? result.StagePath : null;
    }

    /// <summary>
    /// Собирает набор и сообщает готовность: StagePath — каталог (null при пустых входах),
    /// Ready — набор собран без ошибок, Error — причина первой ошибки (человекочитаемо).
    /// </summary>
    public static PreparedResult PrepareResult(string dataDir, string componentsDir)
    {
        if (string.IsNullOrEmpty(dataDir) || string.IsNullOrEmpty(componentsDir))
            return new PreparedResult(null, false, "Пустой каталог данных или каталог компонентов.");

        lock (Gate)
        {
            var stage = Path.Combine(dataDir, "core-components");
            Directory.CreateDirectory(stage);

            var errors = new List<string>();
            foreach (var name in EngineNames)
                SyncFile(Path.Combine(componentsDir, name, name + ".exe"), Path.Combine(stage, name + ".exe"), errors);
            SyncFile(Path.Combine(dataDir, "nodes.json"), Path.Combine(stage, "nodes.json"), errors);

            return errors.Count == 0
                ? new PreparedResult(stage, true, null)
                : new PreparedResult(stage, false, string.Join("; ", errors));
        }
    }

    /// <summary>
    /// Синхронизирует одну пару: нет исходника — удалить устаревшую копию (иначе ядро возьмёт старую);
    /// исходник есть — копировать атомарно, если копия нет либо содержимое отличается (SHA-256,
    /// длина/время — только быстрый фильтр). Ошибки ввода-вывода собираются как наблюдаемые ошибки.
    /// </summary>
    private static void SyncFile(string source, string destination, List<string> errors)
    {
        var label = Path.GetFileName(destination);
        try
        {
            if (!File.Exists(source))
            {
                if (File.Exists(destination))
                    File.Delete(destination); // устаревшая копия без источника — не выдаём ядру
                return; // отсутствие необязательного источника — не ошибка
            }
            var sourceInfo = new FileInfo(source);
            if (File.Exists(destination))
            {
                var destInfo = new FileInfo(destination);
                if (destInfo.Length == sourceInfo.Length
                    && destInfo.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc
                    && SameContent(source, destination))
                    return; // копия уже свежая (длина и время совпали — сверили содержимое)
            }
            CopyAtomically(source, destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Не удалось подготовить {label}: {ex.Message}");
        }
    }

    private static bool SameContent(string source, string destination)
    {
        using var sourceStream = File.OpenRead(source);
        using var destStream = File.OpenRead(destination);
        var sourceHash = SHA256.HashData(sourceStream);
        var destHash = SHA256.HashData(destStream);
        return CryptographicOperations.FixedTimeEquals(sourceHash, destHash);
    }

    /// <summary>Копия через временный файл в том же каталоге + атомарная замена; временный файл не оставляем.</summary>
    private static void CopyAtomically(string source, string destination)
    {
        var temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, temp, overwrite: false);
            File.Move(temp, destination, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (IOException)
            {
                // временный файл не удалось убрать — исходная ошибка важнее
            }
            throw;
        }
    }
}