namespace BypassTray.Application.Core;

/// <summary>
/// Подготовка плоского каталога компонентов для ядра (-components): ядро читает
/// nodes.json и движки (xray.exe, sing-box.exe) из одного каталога
/// (internal/component/network.go, internal/component/process.go), а приложение
/// ставит движки в подпапки &lt;components&gt;\&lt;name&gt;\&lt;name&gt;.exe,
/// и nodes.json оператор кладёт в data-dir. Сборка — &lt;data&gt;\core-components.
/// </summary>
public static class CoreComponentsStage
{
    private static readonly string[] EngineNames = ["xray", "sing-box"];

    /// <summary>
    /// Собирает каталог &lt;data&gt;\core-components и всегда возвращает его путь;
    /// null — если dataDir или componentsDir пустой. Отсутствие исходника — не ошибка;
    /// ошибка ввода-вывода на одном файле не роняет метод (файл пропускается).
    /// </summary>
    public static string? Prepare(string dataDir, string componentsDir)
    {
        if (string.IsNullOrEmpty(dataDir) || string.IsNullOrEmpty(componentsDir))
            return null;

        var stage = Path.Combine(dataDir, "core-components");
        Directory.CreateDirectory(stage);

        foreach (var name in EngineNames)
            CopyFresh(Path.Combine(componentsDir, name, name + ".exe"), Path.Combine(stage, name + ".exe"));
        CopyFresh(Path.Combine(dataDir, "nodes.json"), Path.Combine(stage, "nodes.json"));

        return stage;
    }

    /// <summary>Копирует, если исходник есть, а копии нет либо отличаются длиной или временем записи.</summary>
    private static void CopyFresh(string source, string destination)
    {
        try
        {
            if (!File.Exists(source))
                return; // нет движка или nodes.json — ядро само сообщит о нехватке
            var sourceInfo = new FileInfo(source);
            if (File.Exists(destination))
            {
                var destInfo = new FileInfo(destination);
                if (destInfo.Length == sourceInfo.Length && destInfo.LastWriteTimeUtc == sourceInfo.LastWriteTimeUtc)
                    return; // копия уже свежая
            }
            File.Copy(source, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ошибка ввода-вывода на одном файле — пропускаем, сборку не роняем.
        }
    }
}