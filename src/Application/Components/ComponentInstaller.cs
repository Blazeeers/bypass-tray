using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BypassTray.Application.Settings;

namespace BypassTray.Application.Components;

/// <summary>Ошибка установки компонента (сообщение по-русски, без стека).</summary>
public sealed class ComponentInstallException : Exception
{
    public ComponentInstallException(string message) : base(message) { }
}

/// <summary>Прогресс установки: этап, проценты (если известны), сообщение.</summary>
public sealed record ComponentInstallProgress(string ComponentId, string Stage, double? Percent, string Message);

/// <summary>
/// Установка компонентов: «взять найденный» (adopt — копирование в каталог компонентов
/// приложения с проверкой размера/хеша), «загрузить» (download — из настроенных источников
/// или известных публичных релизов, распаковка zip, проверка), «убрать» (только из каталога
/// приложения, чужие установки не затрагиваются). Запись — ClientSettings.Components.
/// </summary>
public sealed class ComponentInstaller
{
    private readonly string _componentsDirectory;
    private readonly HttpClient _http;

    public ComponentInstaller(string? componentsDirectory = null, HttpMessageHandler? handler = null)
    {
        _componentsDirectory = componentsDirectory ?? DefaultComponentsDirectory;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(5);
    }

    /// <summary>%LOCALAPPDATA%\BypassTray\components — каталог компонентов приложения.</summary>
    public static string DefaultComponentsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BypassTray", "components");

    public string ComponentsDirectory => _componentsDirectory;

    /// <summary>«Взять найденный»: копирование в каталог компонентов с проверкой размера/хеша.</summary>
    public async Task<ComponentRecord> AdoptAsync(
        ComponentHit hit,
        ClientSettings settings,
        IProgress<ComponentInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!hit.Found || string.IsNullOrEmpty(hit.Path))
            throw new ComponentInstallException("Компонент не найден — укажите файл вручную.");
        var spec = ComponentCatalog.ById(hit.ComponentId)
            ?? throw new ComponentInstallException($"Неизвестный компонент: {hit.ComponentId}");
        progress?.Report(new ComponentInstallProgress(spec.Id, "adopt", null, "Копирование в каталог компонентов…"));
        var targetDir = TargetDirectory(spec.Id);
        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, Path.GetFileName(hit.Path));
        await CopyWithCheckAsync(hit.Path, target, spec, settings, cancellationToken);
        var record = new ComponentRecord(spec.Id, target, hit.Version, hit.SourceText, DateTimeOffset.UtcNow);
        UpsertRecord(settings, record);
        progress?.Report(new ComponentInstallProgress(spec.Id, "done", 100, "Компонент добавлен в каталог компонентов."));
        return record;
    }

    /// <summary>«Загрузить»: из настроенных источников или известных публичных релизов; иначе — ошибка с подсказкой.</summary>
    public async Task<ComponentRecord> DownloadAsync(
        string componentId,
        ClientSettings settings,
        IProgress<ComponentInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var spec = ComponentCatalog.ById(componentId)
            ?? throw new ComponentInstallException($"Неизвестный компонент: {componentId}");
        var urls = ResolveSources(spec.Id, settings);
        if (urls.Count == 0)
            throw new ComponentInstallException(
                "Автозагрузка недоступна: укажите файл вручную (кнопка «Указать файл…»)." +
                ServiceModuleHint(spec));

        progress?.Report(new ComponentInstallProgress(spec.Id, "resolve", null, "Поиск источника загрузки…"));
        Exception? lastError = null;
        foreach (var url in urls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await DownloadFromAsync(spec, url, settings, progress, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }
        throw new ComponentInstallException(NetworkMessage(lastError) + ServiceModuleHint(spec));
    }

    /// <summary>«Убрать»: удаление только из каталога компонентов приложения.</summary>
    public void Remove(string componentId, ClientSettings settings)
    {
        var spec = ComponentCatalog.ById(componentId)
            ?? throw new ComponentInstallException($"Неизвестный компонент: {componentId}");
        var dir = TargetDirectory(spec.Id);
        var full = Path.GetFullPath(dir);
        var root = Path.GetFullPath(_componentsDirectory);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            throw new ComponentInstallException("Удаление возможно только из каталога компонентов приложения.");
        if (Directory.Exists(full))
            Directory.Delete(full, recursive: true);
        settings.Components.Installed.RemoveAll(r => r.Id == spec.Id);
    }

    /// <summary>Источники загрузки: настройки пользователя, затем известные публичные релизы.</summary>
    public static IReadOnlyList<string> ResolveSources(string componentId, ClientSettings settings)
    {
        if (settings.Components.Sources.TryGetValue(componentId, out var configured) && configured.Count > 0)
            return configured;
        return DefaultSourceUrls(componentId);
    }

    /// <summary>
    /// Известные публичные источники (generic-URL, не пути машины). tg-ws-proxy: проект не определён — пусто.
    /// Прямые URL архивов релизов — без лимита GitHub API (API отвечает 403 при исчерпании лимита);
    /// API-источник остаётся резервом. Sing-box: имя архива версионировано — прямого стабильного URL нет.
    /// </summary>
    public static IReadOnlyList<string> DefaultSourceUrls(string componentId) => componentId switch
    {
        ComponentCatalog.Xray =>
        [
            "https://github.com/XTLS/Xray-core/releases/latest/download/Xray-windows-64.zip",
            "https://api.github.com/repos/XTLS/Xray-core/releases/latest",
        ],
        ComponentCatalog.SingBox => ["https://api.github.com/repos/SagerNet/sing-box/releases/latest"],
        ComponentCatalog.Zapret2 =>
        [
            // Бандл Windows-бинарников zapret (winws.exe/winws2.exe): стабильный URL архива ветки, без API.
            "https://github.com/bol-van/zapret-win-bundle/archive/refs/heads/master.zip",
            "https://api.github.com/repos/bol-van/zapret/releases/latest",
        ],
        _ => [],
    };

    private async Task<ComponentRecord> DownloadFromAsync(
        ComponentSpec spec, string url, ClientSettings settings,
        IProgress<ComponentInstallProgress>? progress, CancellationToken cancellationToken)
    {
        var downloadUrl = await ResolveDownloadUrlAsync(url, spec.Id, cancellationToken);
        progress?.Report(new ComponentInstallProgress(spec.Id, "download", null, "Загрузка " + downloadUrl));
        var tempDir = Path.Combine(Path.GetTempPath(), "BypassTray-download", spec.Id, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tempFile = Path.Combine(tempDir, "package");
            await DownloadFileAsync(downloadUrl, tempFile, progress, cancellationToken);
            var payload = await UnpackAsync(spec, tempFile, tempDir, progress, cancellationToken);
            var targetDir = TargetDirectory(spec.Id);
            Directory.CreateDirectory(targetDir);
            var target = Path.Combine(targetDir, Path.GetFileName(payload));
            await VerifyAndMoveAsync(payload, target, settings, spec, cancellationToken);
            var record = new ComponentRecord(spec.Id, target, null, "загрузка: " + downloadUrl, DateTimeOffset.UtcNow);
            UpsertRecord(settings, record);
            progress?.Report(new ComponentInstallProgress(spec.Id, "done", 100, "Компонент загружен и проверен."));
            return record;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>URL прямой загрузки либо разбор GitHub API «latest release» (asset по имени).</summary>
    private async Task<string> ResolveDownloadUrlAsync(string url, string componentId, CancellationToken cancellationToken)
    {
        if (!url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            return url;
        using var response = await _http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!document.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new ComponentInstallException("Релиз без архивов — автозагрузка недоступна, укажите файл вручную.");
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            var download = asset.TryGetProperty("browser_download_url", out var d) ? d.GetString() : null;
            if (name is null || download is null)
                continue;
            if (AssetMatches(componentId, name))
                return download;
        }
        throw new ComponentInstallException(
            "В последнем релизе нет подходящего архива для Windows — автозагрузка недоступна, укажите файл вручную.");
    }

    private static bool AssetMatches(string componentId, string assetName) => componentId switch
    {
        ComponentCatalog.Xray => assetName.Equals("xray-windows-64.zip", StringComparison.OrdinalIgnoreCase),
        ComponentCatalog.SingBox => assetName.EndsWith("-windows-amd64.zip", StringComparison.OrdinalIgnoreCase),
        ComponentCatalog.Zapret2 => assetName.Contains("win", StringComparison.OrdinalIgnoreCase)
            && assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private async Task DownloadFileAsync(
        string url, string targetFile, IProgress<ComponentInstallProgress>? progress, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = File.Create(targetFile);
            var buffer = new byte[81920];
            long received = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                received += read;
                var percent = total is > 0 ? Math.Min(99, received * 100.0 / total.Value) : (double?)null;
                progress?.Report(new ComponentInstallProgress("", "download", percent,
                    $"Загрузка… {received / 1024.0 / 1024.0:F1} МиБ"));
            }
        }
        catch (HttpRequestException)
        {
            throw; // статус и текст — в NetworkMessage (403 — понятный текст, не сырой ответ сервера)
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ComponentInstallException("Ошибка сети: таймаут загрузки.");
        }
    }

    /// <summary>Распаковка zip/архива, если релиз архивом; иначе — файл как есть.</summary>
    private async Task<string> UnpackAsync(
        ComponentSpec spec, string tempFile, string tempDir,
        IProgress<ComponentInstallProgress>? progress, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(tempFile);
        if (!string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase) && !LooksLikeZip(tempFile))
            return tempFile;
        progress?.Report(new ComponentInstallProgress(spec.Id, "unpack", null, "Распаковка архива…"));
        var extractDir = Path.Combine(tempDir, "extract");
        Directory.CreateDirectory(extractDir);
        try
        {
            ZipFile.ExtractToDirectory(tempFile, extractDir);
        }
        catch (InvalidDataException)
        {
            throw new ComponentInstallException("Архив повреждён или не является zip — загрузка не принята.");
        }
        foreach (var file in Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ComponentCatalog.MatchesFileName(spec, Path.GetFileName(file)))
                return file;
        }
        throw new ComponentInstallException(
            "В архиве нет файла компонента (" + string.Join(", ", spec.FileNames) + ") — загрузка не принята.");
    }

    private static bool LooksLikeZip(string path)
    {
        try
        {
            var header = new byte[4];
            using var stream = File.OpenRead(path);
            return stream.Read(header, 0, 4) == 4 && header[0] == (byte)'P' && header[1] == (byte)'K';
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task VerifyAndMoveAsync(
        string source, string target, ClientSettings settings, ComponentSpec spec, CancellationToken cancellationToken)
    {
        var sourceInfo = new FileInfo(source);
        if (sourceInfo.Length == 0)
            throw new ComponentInstallException("Загруженный файл пуст — загрузка не принята.");
        if (settings.Components.Hashes.TryGetValue(spec.Id, out var expectedHash) && !string.IsNullOrWhiteSpace(expectedHash))
        {
            var actual = await Sha256Async(source, cancellationToken);
            if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new ComponentInstallException($"Хеш не совпал: ожидался {expectedHash}, получен {actual}.");
        }
        File.Move(source, target, overwrite: true);
    }

    private async Task CopyWithCheckAsync(
        string source, string target, ComponentSpec spec, ClientSettings settings, CancellationToken cancellationToken)
    {
        var sourceInfo = new FileInfo(source);
        if (!sourceInfo.Exists)
            throw new ComponentInstallException("Исходный файл не найден: " + Path.GetFileName(source));
        // Потоки закрываются до проверки размера/хеша (иначе файл занят).
        await using (var input = File.OpenRead(source))
        await using (var output = File.Create(target))
        {
            await input.CopyToAsync(output, cancellationToken);
        }
        var targetInfo = new FileInfo(target);
        if (targetInfo.Length != sourceInfo.Length)
        {
            File.Delete(target);
            throw new ComponentInstallException("Размер скопированного файла не совпал с исходным.");
        }
        if (settings.Components.Hashes.TryGetValue(spec.Id, out var expectedHash) && !string.IsNullOrWhiteSpace(expectedHash))
        {
            var actual = await Sha256Async(target, cancellationToken);
            if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(target);
                throw new ComponentInstallException($"Хеш не совпал: ожидался {expectedHash}, получен {actual}.");
            }
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    private static void UpsertRecord(ClientSettings settings, ComponentRecord record)
    {
        settings.Components.Installed.RemoveAll(r => r.Id == record.Id);
        settings.Components.Installed.Add(record);
    }

    private string TargetDirectory(string componentId) =>
        Path.Combine(_componentsDirectory, componentId);

    private static string NetworkMessage(Exception? error) => error switch
    {
        null => "Автозагрузка недоступна. Укажите файл вручную.",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } =>
            "Сервис загрузки отклонил запрос (HTTP 403: лимит или блокировка GitHub API). "
            + "Скачайте вручную и нажмите «Указать файл…».",
        HttpRequestException => "Ошибка сети при загрузке: " + error.Message + " Укажите файл вручную.",
        _ => "Не удалось загрузить автоматически: " + error.Message + " Укажите файл вручную.",
    };

    private static string ServiceModuleHint(ComponentSpec spec) =>
        spec.IsServiceModule
            ? " После установки компонент включается на экране «Модули» (сервисный модуль ядра)."
            : string.Empty;
}