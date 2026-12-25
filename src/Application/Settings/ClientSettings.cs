using System.Text.Json;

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

/// <summary>Виджеты главной: enabled — какие показывать (пусто — все), order — порядок.</summary>
public sealed class DashboardSection
{
    public List<string> Enabled { get; set; } = [];
    public List<string> Order { get; set; } = [];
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

    public ClientSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(FilePath)) ?? new ClientSettings();
        }
        catch (JsonException)
        {
            // Повреждённый файл не должен блокировать запуск: начинаем с настроек по умолчанию.
        }
        return new ClientSettings();
    }

    public void Save(ClientSettings settings)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, JsonOptions));
    }
}