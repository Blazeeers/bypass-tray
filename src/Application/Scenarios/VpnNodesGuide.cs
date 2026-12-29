namespace BypassTray.Application.Scenarios;

/// <summary>
/// Экран «Узлы VPN» (этап 5): публичный контракт не даёт метода записи узла —
/// <c>connection.nodes</c> только чтение, каталог готовится оператором локальным файлом
/// и обновляется <c>catalog.update</c> (source — путь к файлу). Вместо неработающей
/// кнопки «Добавить» экран показывает инструкцию: какой файл/каталог, что сделать,
/// как перечитать список.
/// </summary>
public static class VpnNodesGuide
{
    /// <summary>Имя файла каталога узлов в data-dir ядра (операторская локальная конфигурация).</summary>
    public const string CatalogFileName = "nodes.json";

    /// <summary>Почему нет кнопки «Добавить»: метод записи узла отсутствует в контракте.</summary>
    public const string NoWriteMethodNote =
        "Публичный контракт не даёт метода записи узла: connection.nodes — только чтение. "
        + "Каталог узлов готовится оператором локальным файлом и обновляется catalog.update.";

    /// <summary>
    /// Инструкция подготовки каталога: файл и каталог, формат, команда обновления, перечитывание.
    /// dataDir — каталог данных ядра (если известен); иначе — обобщённая формулировка.
    /// </summary>
    public static string CatalogInstructions(string? dataDir)
    {
        var where = string.IsNullOrWhiteSpace(dataDir)
            ? "каталоге данных ядра (data-dir)"
            : $"каталоге данных ядра: {dataDir}";
        return "Как подготовить каталог узлов:\n"
            + "0. Быстрый путь: кнопка «Импорт узлов…» — выбор файла nodes.json "
            + "(копия в каталог данных с резервом .bak, catalog.update, перескладка компонентов).\n"
            + $"1. Файл: {CatalogFileName} в {where}.\n"
            + "2. Формат: {\"rev\": <число>, \"nodes\": [{\"id\": \"...\", \"name\": \"...\", \"endpoint?\": \"host:port\"}]}; "
            + "поля probe/probe2/data_probe — опциональные контрольные цели (см. docs/api.md ядра).\n"
            + "3. Обновление: catalog.update (operation_id, expected_config_rev, source — путь к файлу); "
            + "или bypass-ctl catalog из каталога ядра. Дубликаты/пустой каталог/неизвестные поля отклоняются, "
            + "прежний каталог сохраняется.\n"
            + "4. Перечитать список: кнопка «Перечитать» (connection.nodes) — новый каталог появится после catalog.update.";
    }

    /// <summary>
    /// Пустое состояние «нет серверов»: объяснение и ссылка на инструкцию, без чтения JSON.
    /// </summary>
    public static string EmptyStateText(bool connected, string? dataDir) => connected
        ? "Серверов нет: каталог узлов пуст (connection.nodes вернул пустой список). "
            + "Каталог готовится локальным файлом — см. инструкцию ниже.\n\n"
            + CatalogInstructions(dataDir)
        : "Серверов нет: ядро не подключено, каталог узлов недоступен. "
            + "Подключитесь к ядру и подготовьте каталог узлов (см. инструкцию).";

    /// <summary>Есть ли у контракта метод записи узла (всегда false: каталог — локальный файл).</summary>
    public static bool HasNodeWriteMethod => false;
}