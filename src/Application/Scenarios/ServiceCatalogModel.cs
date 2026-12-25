using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Представление каталога сервисов: routing_catalog, метаданные пакета, сценарии.</summary>
public sealed record ServiceCatalogView(string CatalogText, string MetaText, string ScenarioText);

/// <summary>
/// Каталог сервисов и доверенный импорт подписанного service_catalog
/// (service_catalog.import: пакет ≤ 256 КиБ, проверка ключа/подписи/версии;
/// отказы VERIFY_FAILED с reason_code переводятся в понятный русский текст).
/// Сценарии-таблица — справочный текст, не автоматические действия.
/// </summary>
public static class ServiceCatalogModel
{
    public const int MaxPackageBytes = 256 * 1024;

    public const string ScenarioText =
        "Сценарии (справка, не автоматические действия):\n"
        + "• Видео и Discord — zapret + резерв VPN.\n"
        + "• Telegram — tgws + локальный прокси.\n"
        + "• Строгий VPN — vpn без прямого резерва.\n"
        + "• Игра — auto с процессом/портом.\n"
        + "• Запрет — block.\n"
        + "• Личный профиль — видео → vpn.\n"
        + "В полном туннеле (capture_mode=tun_full) адаптивный прямой выход ограничен: "
        + "проверяйте effective_mode в reachability.status; переключение уже открытого потока "
        + "не обещается (только новые соединения). Сетевой резерв — только при поддержке "
        + "комбинации (docs/routing-profiles.md, docs/DEVELOPERS.md).";

    public static ServiceCatalogView Build(JsonNode? settingsResult)
    {
        var settings = settingsResult?["settings"] as JsonObject;

        var catalogText = new StringBuilder("routing_catalog (сервис → адреса):\n");
        if (settings?["routing_catalog"] is JsonObject catalog && catalog.Count > 0)
        {
            foreach (var (id, raw) in catalog)
            {
                var domains = (raw as JsonArray)?.OfType<JsonValue>()
                    .Select(d => d.TryGetValue(out string? s) ? s : string.Empty)
                    .Where(s => s.Length > 0).ToList() ?? [];
                catalogText.AppendLine($"  {id}: {string.Join(", ", domains)}");
            }
        }
        else
        {
            catalogText.AppendLine("  пусто (только встроенные сервисы: youtube, discord, telegram, proxy, audit, demo_media)");
        }

        var meta = settings?["service_catalog_meta"] as JsonObject;
        var effective = settings?["service_catalog"] as JsonObject;
        var metaText = new StringBuilder("service_catalog:\n");
        if (effective is not null)
        {
            metaText.AppendLine($"  версия: {effective["version"]?.ToString() ?? "нет данных"}; "
                + $"ревизия: {JsonNodeHelpers.GetString(effective["revision"]) ?? "нет данных"}; "
                + $"источник: {JsonNodeHelpers.GetString(effective["source"]) ?? "нет данных"}");
            if (effective["groups"] is JsonArray groups)
                metaText.AppendLine($"  групп: {groups.Count}");
        }
        else
        {
            metaText.AppendLine("  пользовательский слой не задан (встроенный каталог)");
        }
        if (meta is not null)
        {
            metaText.AppendLine($"  пакет: publisher={JsonNodeHelpers.GetString(meta["publisher"]) ?? "нет данных"}, "
                + $"key_id={JsonNodeHelpers.GetString(meta["key_id"]) ?? "нет данных"}, "
                + $"revision={JsonNodeHelpers.GetString(meta["revision"]) ?? "нет данных"}, "
                + $"catalog_version={meta["catalog_version"]?.ToString() ?? "нет данных"}, "
                + $"source={JsonNodeHelpers.GetString(meta["source"]) ?? "нет данных"}");
        }
        else
        {
            metaText.AppendLine("  метаданных пакета нет (каталог не импортировался)");
        }

        return new ServiceCatalogView(catalogText.ToString().TrimEnd(), metaText.ToString().TrimEnd(), ScenarioText);
    }

    /// <summary>Русский текст для VERIFY_FAILED / reason_code (docs/routing-profiles.md).</summary>
    public static string VerifyFailedText(string? reasonCode) => reasonCode switch
    {
        "too_large" => "Пакет слишком большой: лимит 256 КиБ (или >64 групп / >8192 матчеров). Состояние не изменено.",
        "bad_format" => "Пакет не разобран: неверный JSON, лишние/неизвестные поля, неподдерживаемый format_version "
            + "или некорректные publisher/revision/key_id. Состояние не изменено.",
        "version_conflict" => "Конфликт версий: catalog_version пакета ниже текущей (downgrade запрещён) "
            + "или версия равна, но содержимое другое. Состояние не изменено.",
        "digest_mismatch" => "Контрольная сумма не совпала: sha256 payload отличается от подписанного (payload подменён). "
            + "Состояние не изменено.",
        "no_trusted_key" => "Ключ подписи не доверен: файл доверенных ключей <data-dir>/service_catalog_keys.json "
            + "отсутствует или пуст. Добавьте публичный ключ издателя (key_id + 64 hex ed25519). Состояние не изменено.",
        "unknown_key" => "Ключ подписи не доверен: key_id пакета не найден среди доверенных ключей "
            + "(<data-dir>/service_catalog_keys.json). Состояние не изменено.",
        "bad_signature" => "Подпись ed25519 не прошла проверку доверенным ключом. Состояние не изменено.",
        "invalid_catalog" => "Подписанный каталог не прошёл валидацию (матчеры, пути, механизмы, версии). "
            + "Состояние не изменено.",
        "compile_failed" => "Каталог не лёг в правила Xray/sing-box (покрытие matchers не подтверждено). "
            + "Состояние не изменено.",
        null => "Проверка пакета не пройдена (причина не указана). Состояние не изменено.",
        _ => $"Проверка пакета не пройдена: {reasonCode}. Состояние не изменено.",
    };
}

/// <summary>
/// Импорт/откат подписанного service_catalog: файл выбирается диалогом и читается
/// как JSON-объект; до отправки проверяется размер (≤ 256 КиБ). После импорта
/// перечитываются settings/routing.state. Токены/ключи не печатаются.
/// </summary>
public sealed class ServiceCatalogImporter
{
    private readonly ICoreGateway _gateway;

    public ServiceCatalogImporter(ICoreGateway gateway) => _gateway = gateway;

    public async Task<RoutingWriteOutcome> ImportAsync(string filePath, long? expectedConfigRev, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return RoutingWriteOutcome.Fail("Ядро не подключено.");

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RoutingWriteOutcome.Fail("Не удалось прочитать файл пакета: " + ex.Message);
        }

        if (bytes.Length > ServiceCatalogModel.MaxPackageBytes)
            return RoutingWriteOutcome.Fail(ServiceCatalogModel.VerifyFailedText("too_large")
                + $" Размер файла: {bytes.Length / 1024.0:0.#} КиБ.");

        JsonNode? package;
        try
        {
            package = JsonNode.Parse(bytes);
        }
        catch (System.Text.Json.JsonException)
        {
            return RoutingWriteOutcome.Fail(ServiceCatalogModel.VerifyFailedText("bad_format"));
        }

        if (package is not JsonObject packageObj)
            return RoutingWriteOutcome.Fail(ServiceCatalogModel.VerifyFailedText("bad_format") + " Пакет — JSON-объект.");

        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["action"] = "import",
            ["package"] = packageObj,
        };
        if (expectedConfigRev is { } rev)
            parameters["expected_config_rev"] = rev;

        return await CallImportAsync("service_catalog.import", parameters, "Импорт каталога", cancellationToken).ConfigureAwait(false);
    }

    public async Task<RoutingWriteOutcome> RollbackAsync(CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return RoutingWriteOutcome.Fail("Ядро не подключено.");
        var parameters = new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["action"] = "rollback",
        };
        return await CallImportAsync("service_catalog.import", parameters, "Откат каталога", cancellationToken).ConfigureAwait(false);
    }

    private async Task<RoutingWriteOutcome> CallImportAsync(
        string method, JsonObject parameters, string description, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _gateway.InvokeAsync(method, parameters, cancellationToken).ConfigureAwait(false);
            var message = new StringBuilder($"{description}: выполнено.");
            var revision = JsonNodeHelpers.GetString(result?["revision"]);
            var catalogVersion = result?["catalog_version"]?.ToString();
            if (revision is not null || catalogVersion is not null)
                message.Append($" ревизия: {revision ?? "нет данных"}, catalog_version: {catalogVersion ?? "нет данных"}.");

            // После импорта — перечитать settings/routing.state.
            try
            {
                var routing = await _gateway.InvokeAsync("routing.state", null, cancellationToken).ConfigureAwait(false);
                var routingActive = JsonNodeHelpers.GetString(routing?["routing_active"]);
                if (routingActive is not null)
                    message.Append($" routing_active: {routingActive}.");
            }
            catch (CoreCallException)
            {
                // перечитывание не критично для итога
            }
            return new RoutingWriteOutcome(true, message.ToString());
        }
        catch (CoreCallException ex) when (ex.Error.Category == CoreErrorCategory.VerifyFailed)
        {
            return RoutingWriteOutcome.Fail(ServiceCatalogModel.VerifyFailedText(ex.Error.ReasonCode));
        }
        catch (CoreCallException ex)
        {
            return RoutingWriteOutcome.Fail($"{description}: ядро отклонило запрос. {ex.Error.Message}");
        }
    }
}