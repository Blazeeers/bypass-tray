using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace BypassTray.Application.Settings;

/// <summary>Клиентские настройки: пути и размеры окна. Хранятся отдельно от data-dir ядра.</summary>
public sealed class ClientSettings
{
    public string? CoreDir { get; set; }
    public string? TestDir { get; set; }

    /// <summary>Путь к bypass-manager.exe для предложения запуска, если демон не отвечает.</summary>
    public string? CoreExePath { get; set; }

    /// <summary>Путь к bypass-updater.exe для экрана «Обновления» (serve -data-dir).</summary>
    public string? UpdaterExePath { get; set; }
    public int WindowWidth { get; set; } = 1000;
    public int WindowHeight { get; set; } = 680;

    /// <summary>Тема оформления: dark|light (по умолчанию тёмная).</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>Состав и порядок виджетов главной (модульная главная).</summary>
    public DashboardSection Dashboard { get; set; } = new();

    /// <summary>Видимость разделов рейла.</summary>
    public NavigationSection Navigation { get; set; } = new();

    /// <summary>«Закрыть окно → свернуть в трей» (если выключено — закрытие окна завершает приложение).</summary>
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>«Запускать свёрнутым в трей».</summary>
    public bool StartMinimizedToTray { get; set; }

    /// <summary>Мастер первого запуска пройден (для новых установок по умолчанию false).</summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>Компоненты обходов: установленные (adopt/download) и источники загрузки.</summary>
    public ComponentsSection Components { get; set; } = new();
}

/// <summary>Установленный компонент: путь в каталоге компонентов приложения, версия, источник.</summary>
public sealed record ComponentRecord(string Id, string Path, string? Version, string Source, DateTimeOffset InstalledUtc);

/// <summary>Секция компонентов: записи установленных, источники загрузки, ожидаемые хеши.</summary>
public sealed class ComponentsSection
{
    public List<ComponentRecord> Installed { get; set; } = [];

    /// <summary>Источники загрузки по идентификатору компонента (пусто — автозагрузка недоступна).</summary>
    public Dictionary<string, List<string>> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ожидаемый sha256 файла по идентификатору компонента (проверка после загрузки).</summary>
    public Dictionary<string, string> Hashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Виджеты главной: enabled — какие показывать (пусто — все), order — порядок (старая схема,
/// этап 12). Этап 3А: поверх — раскладки (<see cref="Layouts"/>); Enabled/Order остаются в файле
/// как есть и один раз разворачиваются в вид «Моя главная» при миграции.
/// </summary>
public sealed class DashboardSection
{
    public List<string> Enabled { get; set; } = [];
    public List<string> Order { get; set; } = [];

    /// <summary>Версия схемы раскладок (0 — старая схема Enabled/Order).</summary>
    public int SchemaVersion { get; set; }

    /// <summary>Активный вид главной: идентификатор раскладки пользователя или готового вида.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveLayoutId { get; set; }

    /// <summary>
    /// Раскладки главной. null — настройка отсутствует (старая схема: разворачивается из
    /// Enabled/Order); пустой список — сохранённый пустой набор (главная: шапка и ссылка настройки).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DashboardLayoutDef>? Layouts { get; set; }
}

/// <summary>Раскладка («вид») главной: идентификатор, имя, элементы. Порядок элементов задаёт массив.</summary>
public sealed class DashboardLayoutDef
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<DashboardItemDef> Items { get; set; } = [];

    /// <summary>Глубокая копия (черновик редактора не делит ссылки с сохранённой раскладкой).</summary>
    public DashboardLayoutDef Clone() => new()
    {
        Id = Id,
        Name = Name,
        Items = [.. Items.Select(i => i.Clone())],
    };
}

/// <summary>
/// Элемент раскладки: тип, размер, видимость и типизированные параметры (profileId, actionId,
/// label, icon, hideTitle и т.п.). Правила, ключи, секреты и снимки сети сюда не копируются;
/// неизвестный тип сохраняется как есть (параметры не теряются).
/// </summary>
public sealed class DashboardItemDef
{
    public string InstanceId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Span { get; set; } = DashboardSpanParsing.FullValue;
    public bool Visible { get; set; } = true;
    public JsonObject Options { get; set; } = new();

    public DashboardItemDef Clone() => new()
    {
        InstanceId = InstanceId,
        Kind = Kind,
        Span = Span,
        Visible = Visible,
        Options = (JsonObject)Options.DeepClone(),
    };
}

/// <summary>Чтение типизированных параметров элемента раскладки (неизвестные ключи не трогаем).</summary>
public static class DashboardOptions
{
    public static string? GetString(DashboardItemDef item, string key) =>
        item.Options[key] is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;

    public static bool GetBool(DashboardItemDef item, string key) =>
        item.Options[key] is JsonValue v && v.TryGetValue(out bool b) && b;

    public static IReadOnlyList<string> GetStringList(DashboardItemDef item, string key) =>
        item.Options[key] is JsonArray arr
            ? [.. arr.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : null).Where(s => s is { Length: > 0 })!]
            : [];

    /// <summary>Значение из вложенной карты (например, «sources»: actionId → каталог привязки).</summary>
    public static string? GetMapString(DashboardItemDef item, string key, string mapKey) =>
        item.Options[key] is JsonObject obj && obj[mapKey] is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;

    public static void SetMapString(DashboardItemDef item, string key, string mapKey, string? value)
    {
        if (item.Options[key] is not JsonObject obj)
        {
            obj = new JsonObject();
            item.Options[key] = obj;
        }
        if (string.IsNullOrEmpty(value))
            obj.Remove(mapKey);
        else
            obj[mapKey] = value;
        if (obj.Count == 0)
            item.Options.Remove(key); // пустая карта — ключ не храним
    }

    public static void SetString(DashboardItemDef item, string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
            item.Options.Remove(key);
        else
            item.Options[key] = value;
    }

    public static void SetBool(DashboardItemDef item, string key, bool value)
    {
        if (value)
            item.Options[key] = true;
        else
            item.Options.Remove(key);
    }
}

/// <summary>Скрытые разделы рейла (имена ScreenId); «Главная» и «Настройки» всегда видны.</summary>
public sealed class NavigationSection
{
    public List<string> Hidden { get; set; } = [];
}

/// <summary>Хранилище клиентских настроек (файл client-settings.json в отдельном каталоге).</summary>
public interface ISettingsStore
{
    ClientSettings Load();
    void Save(ClientSettings settings);
}

public sealed class JsonClientSettingsStore : ISettingsStore
{
    public const string FileName = "client-settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _directory;

    public JsonClientSettingsStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = directory;
    }

    /// <summary>%APPDATA%\BypassTray — вне data-dir ядра.</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BypassTray");

    public string FilePath => Path.Combine(_directory, FileName);

    /// <summary>Последняя загрузка встретила повреждённый файл (миграцию по такому файлу не запускаем).</summary>
    public bool LastLoadCorrupted { get; private set; }

    /// <summary>
    /// В файле есть секция Dashboard (старый клиент писал её при каждом сохранении): признак
    /// существующей установки для миграции Enabled/Order. Новая установка (секции нет) — «Простой».
    /// </summary>
    public bool LegacyDashboardPresent { get; private set; }

    public ClientSettings Load()
    {
        LastLoadCorrupted = false;
        LegacyDashboardPresent = false;
        try
        {
            if (File.Exists(FilePath))
            {
                var text = File.ReadAllText(FilePath);
                LegacyDashboardPresent = HasDashboardSection(text);
                return JsonSerializer.Deserialize<ClientSettings>(text) ?? new ClientSettings();
            }
        }
        catch (JsonException)
        {
            // Повреждённый файл не должен блокировать запуск: начинаем с настроек по умолчанию.
            LastLoadCorrupted = true;
        }
        return new ClientSettings();
    }

    private static bool HasDashboardSection(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Dashboard", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Резервная копия текущего файла (перед миграцией). Возвращает путь копии или null.</summary>
    public string? Backup(string suffix)
    {
        if (!File.Exists(FilePath))
            return null;
        var target = FilePath + suffix;
        File.Copy(FilePath, target, overwrite: true);
        return target;
    }

    public void Save(ClientSettings settings)
    {
        Directory.CreateDirectory(_directory);
        // Повреждённый файл не затираем молча: байты повреждённой версии сохраняются в .corrupt.
        if (File.Exists(FilePath) && !CanParseExisting())
        {
            try { File.Copy(FilePath, FilePath + ".corrupt", overwrite: true); }
            catch (IOException) { }
        }
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
    }

    private bool CanParseExisting()
    {
        try
        {
            JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(FilePath));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}