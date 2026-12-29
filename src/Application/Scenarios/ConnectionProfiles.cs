using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Профиль подключения (сессии): id + отображаемое имя (схема ядра: profiles.list
/// {profiles:[{id,name}], config_rev, active_profile}). Отдельная сущность от
/// профиля маршрутизации (routing_profiles): создание — settings.patch полным
/// списком profiles, применение — profiles.apply.
/// </summary>
public sealed record ConnectionProfileEntry(string Id, string Name);

/// <summary>Значения режима подключения (mode) из контракта ядра.</summary>
public static class ConnectionModes
{
    public const string Blocked = "blocked";
    public const string All = "all";

    /// <summary>Подпись режима для UI (короткая, по ТЗ пакета C3).</summary>
    public static string Label(string mode) => mode switch
    {
        Blocked => "Блокирующий (по правилам: заблокированное через VPN, остальное напрямую)",
        All => "Весь трафик через VPN",
        _ => mode,
    };

    public static bool IsValid(string? mode) => mode is Blocked or All;
}

/// <summary>
/// Данные секции «Профиль подключения»: список из profiles.list, активный профиль,
/// ревизия, режим подключения (mode из settings.get; null — не задан) и признак
/// отложенного применения (pending_profile: profiles.apply при работающем сеансе).
/// </summary>
public sealed record ConnectionProfilesData(
    IReadOnlyList<ConnectionProfileEntry> Profiles,
    string ActiveProfile,
    long ConfigRev,
    string? Mode,
    bool Pending)
{
    public static ConnectionProfilesData Empty { get; } =
        new([], string.Empty, 0, null, false);

    /// <summary>Разбор ответа profiles.list: {profiles:[{id,name}], config_rev, active_profile, pending_profile?}.</summary>
    public static ConnectionProfilesData FromList(JsonNode? result)
    {
        var profiles = new List<ConnectionProfileEntry>();
        if (result?["profiles"] is JsonArray array)
        {
            foreach (var item in array.OfType<JsonObject>())
            {
                var id = JsonNodeHelpers.GetString(item["id"]);
                if (string.IsNullOrEmpty(id))
                    continue;
                profiles.Add(new ConnectionProfileEntry(id, JsonNodeHelpers.GetString(item["name"]) ?? id));
            }
        }
        var active = JsonNodeHelpers.GetString(result?["active_profile"]) ?? string.Empty;
        var rev = JsonNodeHelpers.TryGetInt64(result?["config_rev"], out var configRev) ? configRev : 0;
        var pending = result?["pending_profile"] is JsonValue pv && pv.TryGetValue(out bool isPending) && isPending;
        return new ConnectionProfilesData(profiles, active, rev, null, pending);
    }

    /// <summary>Режим подключения из settings.get: settings.mode (запасной путь — корень ответа).</summary>
    public static string? ModeFromSettings(JsonNode? settingsResult) =>
        JsonNodeHelpers.GetString((settingsResult?["settings"] as JsonObject)?["mode"])
        ?? JsonNodeHelpers.GetString(settingsResult?["mode"]);
}

/// <summary>Итог записи профиля подключения/режима (сообщение для UI; данные не меняются при ошибке).</summary>
public sealed record ConnectionProfilesOutcome(bool Success, string Message, bool Pending = false, bool Retried = false);

/// <summary>
/// Редактор профиля подключения и режима (пакет C3, пп.1–2): список — profiles.list;
/// создание — settings.patch полным списком profiles (текущие + новый) со свежим
/// expected_config_rev; применение — profiles.apply; режим — settings.patch {"mode": ...}.
/// STALE_REVISION → перечитать config_rev и повторить один раз (иначе текст ошибки);
/// INVALID_PARAMS → текст ядра. Своего хранилища нет: состояние перечитывается из ядра.
/// </summary>
public sealed class ConnectionProfilesEditor
{
    private readonly ICoreGateway _gateway;

    public ConnectionProfilesEditor(ICoreGateway gateway) => _gateway = gateway;

    /// <summary>Свежее чтение списка профилей (profiles.list): config_rev для записи.</summary>
    public async Task<ConnectionProfilesData> LoadAsync(CancellationToken cancellationToken)
    {
        var result = await _gateway.InvokeAsync("profiles.list", null, cancellationToken).ConfigureAwait(false);
        return ConnectionProfilesData.FromList(result);
    }

    /// <summary>
    /// «Создать профиль…»: id составляется из названия (транслит, латиница/цифры/дефис,
    /// уникальный), проверка по свежим данным; settings.patch полным списком profiles.
    /// </summary>
    public async Task<ConnectionProfilesOutcome> CreateProfileAsync(string name, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return new ConnectionProfilesOutcome(false, "Ядро не подключено.");
        var trimmed = name.Trim();
        // Ядро проверяет длину имени в БАЙТАХ UTF-8 (128): кириллица — 2 байта на символ.
        if (trimmed.Length == 0 || Encoding.UTF8.GetByteCount(trimmed) > 128)
            return new ConnectionProfilesOutcome(false,
                "Название профиля: непустая строка до 128 байтов UTF-8 (латиница — 128 символов, кириллица — 64).");

        ConnectionProfilesData fresh;
        try
        {
            fresh = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return new ConnectionProfilesOutcome(false, "Не удалось прочитать профили: " + ex.Error.Message);
        }

        var id = RoutingProfileIds.Generate(trimmed, fresh.Profiles.Select(p => p.Id));
        if (!IsValidConnectionProfileId(id))
            return new ConnectionProfilesOutcome(false,
                $"Не удалось составить идентификатор из названия «{trimmed}»: "
                + "латиница/цифры/дефис, первая буква — латинская/цифра, длина ≤ 64.");
        var sameName = fresh.Profiles.FirstOrDefault(p =>
            string.Equals(p.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null)
            return new ConnectionProfilesOutcome(false,
                $"Профиль с названием «{trimmed}» уже существует (id {sameName.Id}): "
                + "повторное создание не нужно — выберите существующий профиль или укажите другое название.");

        var patch = new JsonObject
        {
            ["profiles"] = ProfilesListJson(fresh.Profiles.Concat([new ConnectionProfileEntry(id, trimmed)])),
        };
        return await PatchWithRetryAsync(patch, $"Создан профиль подключения {id}", cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// «Применить»: profiles.apply {operation_id, profile_id, expected_config_rev};
    /// при работающем сеансе применение отложенное (pending_profile в ответе).
    /// </summary>
    public async Task<ConnectionProfilesOutcome> ApplyProfileAsync(string profileId, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return new ConnectionProfilesOutcome(false, "Ядро не подключено.");
        if (string.IsNullOrEmpty(profileId))
            return new ConnectionProfilesOutcome(false, "Выберите профиль в списке.");

        ConnectionProfilesData fresh;
        try
        {
            fresh = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return new ConnectionProfilesOutcome(false, "Не удалось прочитать профили: " + ex.Error.Message);
        }
        if (!fresh.Profiles.Any(p => p.Id == profileId))
            return new ConnectionProfilesOutcome(false, $"Профиль «{profileId}» не найден в списке профилей подключения.");

        var pending = false;
        try
        {
            pending = await SendApplyAsync(profileId, fresh.ConfigRev, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex) when (ex.Error.Category == CoreErrorCategory.StaleRevision)
        {
            // STALE_REVISION: перечитать config_rev и повторить один раз (новый operation_id).
            try
            {
                var after = await LoadAsync(cancellationToken).ConfigureAwait(false);
                pending = await SendApplyAsync(profileId, after.ConfigRev, cancellationToken).ConfigureAwait(false);
            }
            catch (CoreCallException retryEx) when (retryEx.Error.Category == CoreErrorCategory.StaleRevision)
            {
                return new ConnectionProfilesOutcome(false,
                    "Ревизия устарела: повтор не удался. " + retryEx.Error.Message, Retried: true);
            }
            catch (CoreCallException retryEx)
            {
                return new ConnectionProfilesOutcome(false,
                    "Ядро отклонило повтор: " + retryEx.Error.Message, Retried: true);
            }
        }
        catch (CoreCallException ex)
        {
            return new ConnectionProfilesOutcome(false, "Ядро отклонило применение: " + ex.Error.Message);
        }

        var message = $"Профиль «{profileId}» применён.";
        if (pending)
            message += " При работающем сеансе применение отложенное: профиль будет применён после остановки/перезапуска сеанса.";
        return new ConnectionProfilesOutcome(true, message, Pending: pending);
    }

    /// <summary>
    /// «Сохранить» режим подключения: settings.patch {"mode": blocked|all}
    /// со свежим expected_config_rev; перечитать состояние — после успеха.
    /// </summary>
    public async Task<ConnectionProfilesOutcome> SaveModeAsync(string mode, CancellationToken cancellationToken)
    {
        if (!_gateway.IsConnected)
            return new ConnectionProfilesOutcome(false, "Ядро не подключено.");
        if (!ConnectionModes.IsValid(mode))
            return new ConnectionProfilesOutcome(false,
                "Режим подключения: допустимы blocked (блокирующий) или all (весь трафик через VPN).");

        // PatchWithRetryAsync читает свежий config_rev непосредственно перед патчем.
        var patch = new JsonObject { ["mode"] = mode };
        return await PatchWithRetryAsync(patch, $"Режим подключения: {mode}", cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SendApplyAsync(string profileId, long expectedConfigRev, CancellationToken cancellationToken)
    {
        var result = await _gateway.InvokeAsync("profiles.apply", new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["profile_id"] = profileId,
            ["expected_config_rev"] = expectedConfigRev,
        }, cancellationToken).ConfigureAwait(false);
        return result?["pending_profile"] is JsonValue pv && pv.TryGetValue(out bool isPending) && isPending;
    }

    /// <summary>
    /// settings.patch {operation_id, patch, expected_config_rev}; STALE_REVISION →
    /// перечитать config_rev и повторить один раз; INVALID_PARAMS → текст ядра.
    /// </summary>
    private async Task<ConnectionProfilesOutcome> PatchWithRetryAsync(
        JsonObject patch, string description, CancellationToken cancellationToken)
    {
        ConnectionProfilesData fresh;
        try
        {
            fresh = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex)
        {
            return new ConnectionProfilesOutcome(false, "Не удалось прочитать настройки: " + ex.Error.Message);
        }

        try
        {
            await SendPatchAsync(patch, fresh.ConfigRev, cancellationToken).ConfigureAwait(false);
        }
        catch (CoreCallException ex) when (ex.Error.Category == CoreErrorCategory.StaleRevision)
        {
            try
            {
                var after = await LoadAsync(cancellationToken).ConfigureAwait(false);
                await SendPatchAsync(patch, after.ConfigRev, cancellationToken).ConfigureAwait(false);
            }
            catch (CoreCallException retryEx) when (retryEx.Error.Category == CoreErrorCategory.StaleRevision)
            {
                return new ConnectionProfilesOutcome(false,
                    "Ревизия устарела: повтор не удался. " + retryEx.Error.Message, Retried: true);
            }
            catch (CoreCallException retryEx)
            {
                return new ConnectionProfilesOutcome(false,
                    "Ядро отклонило повтор: " + retryEx.Error.Message, Retried: true);
            }
        }
        catch (CoreCallException ex)
        {
            return new ConnectionProfilesOutcome(false, "Ядро отклонило запись: " + ex.Error.Message);
        }

        return new ConnectionProfilesOutcome(true, description + ": записано.");
    }

    // Патч клонируется на каждый вызов: после первой отправки узел имеет родителя,
    // повтор (STALE_REVISION) с тем же экземпляром ядро приняло бы некорректно.
    private Task<JsonNode?> SendPatchAsync(JsonObject patch, long expectedConfigRev, CancellationToken cancellationToken) =>
        _gateway.InvokeAsync("settings.patch", new JsonObject
        {
            ["operation_id"] = OperationIds.New(),
            ["expected_config_rev"] = expectedConfigRev,
            ["patch"] = (JsonObject)patch.DeepClone(),
        }, cancellationToken);

    /// <summary>Полный список profiles для патча: [{id, name}, ...] (порядок сохраняется).</summary>
    private static JsonArray ProfilesListJson(IEnumerable<ConnectionProfileEntry> profiles) =>
        new([.. profiles.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Name })]);

    /// <summary>Идентификатор профиля подключения: латиница/цифры/дефис, ≤ 64, начинается с буквы/цифры.</summary>
    public static bool IsValidConnectionProfileId(string id) =>
        id.Length is > 0 and <= 64
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-')
        && char.IsAsciiLetterOrDigit(id[0]);
}

/// <summary>
/// Цель кнопки «Настроить» (пакет C3, п.3): при нехватке mode/active_profile клиент
/// ведёт к недостающей настройке — каталог узлов пуст, настройка узлов нужна
/// («Узлы VPN»); иначе — экран «Профили» (секция профиля подключения).
/// </summary>
public static class ConfigureNavigation
{
    public static ScreenId TargetScreenId(bool nodesCatalogEmpty) =>
        nodesCatalogEmpty ? ScreenId.VpnNodes : ScreenId.Profiles;
}