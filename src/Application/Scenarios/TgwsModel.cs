using System.Text.Json.Nodes;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Кандидаты tg-ws-proxy: поиск по фактическим id из modules.list (имя не угадывается).</summary>
public static class TgwsModel
{
    /// <summary>
    /// Кандидаты среди установленных модулей: id содержит tg-ws/tgws (канонический id ядра —
    /// tg-ws-proxy, alias health-ключа — tgwsproxy). Несколько кандидатов показываются все.
    /// </summary>
    public static IReadOnlyList<JsonObject> FindCandidates(JsonNode? listResult)
    {
        var modules = (listResult?["modules"] as JsonArray)?
            .OfType<JsonObject>()
            .Where(m =>
            {
                var id = JsonNodeHelpers.GetString(m["id"]) ?? string.Empty;
                return id.Contains("tg-ws", StringComparison.OrdinalIgnoreCase)
                    || id.Contains("tgws", StringComparison.OrdinalIgnoreCase);
            })
            .ToList() ?? [];
        return modules;
    }

    /// <summary>Пояснение полей настроек (схема адаптера ядра: host, port, launch_policy).</summary>
    public const string SettingsHint =
        "Поля настроек (схема адаптера tg-ws-proxy): host — только loopback (127.0.0.1); "
        + "port — 1..65535 (локальный прокси-порт Telegram); launch_policy — off/on (автозапуск при старте демона). "
        + "Секретные значения схема не принимает.";

    /// <summary>Открытый порт — только слушатель, не доказательство работы Telegram.</summary>
    public const string PortNote =
        "Открытый локальный порт означает лишь то, что слушатель запущен; это НЕ доказательство работы Telegram. "
        + "Проверка статуса по API ядра — только наблюдение модуля.";

    /// <summary>HTTP через MTProto не подходит.</summary>
    public const string MtProtoNote =
        "HTTP-прокси через MTProto не подходит: Telegram в этом режиме использует собственный протокол MTProto "
        + "по локальному WebSocket-прокси (tg://proxy), а не HTTP CONNECT.";

    public const string TrustedClientWarning =
        "Ссылка tg://proxy — для доверенного клиента Telegram. Она содержит секрет прокси: "
        + "показывается один раз, не сохраняется в историю, журнал и настройки.";
}

/// <summary>Состояние подтверждения Telegram пользователем.</summary>
public enum TgwsVerification
{
    /// <summary>Без подтверждения — «Telegram не проверен».</summary>
    NotChecked,
    /// <summary>Пользователь подтвердил контрольное действие («Telegram ответил»).</summary>
    UserConfirmed,
}

/// <summary>Карточка tg-ws-proxy для экрана «Модули».</summary>
public sealed record TgwsCard(
    string ModuleId,
    string Host,
    string Port,
    string LaunchPolicy,
    bool PortOpen,
    string AdapterText,
    string RuntimeText,
    TgwsVerification Verification)
{
    /// <summary>Короткая строка карточки.</summary>
    public string Display => $"{ModuleId} — {Host}:{Port} (политика запуска: {LaunchPolicy})";

    /// <summary>Подсказки: порт ≠ доказательство, MTProto не через HTTP.</summary>
    public string Notes => TgwsModel.PortNote + "\n" + TgwsModel.MtProtoNote + "\n" + TgwsModel.SettingsHint;

    /// <summary>Статус Telegram: без подтверждения пользователя — «не проверен».</summary>
    public string TelegramStatus => Verification switch
    {
        TgwsVerification.UserConfirmed => "Telegram подтверждён пользователем (контрольное действие выполнено).",
        _ => "Telegram не проверен: наблюдение модуля не доказывает работу Telegram. "
            + "Выполните контрольное действие (обновите «Избранное» в Telegram) и отметьте «Telegram ответил».",
    };

    public string PortStatus => PortOpen
        ? "Порт открыт (слушатель запущен) — не доказательство работы Telegram."
        : "Порт закрыт (слушатель не подтверждён).";
}

/// <summary>
/// Одноразовая выдача tg:// ссылки (modules.credentials.get — только по явному действию).
/// Ссылка хранится только в памяти; ToString/журнал/настройки её не содержат.
/// </summary>
public sealed class TgwsLinkGuard
{
    private string? _link;
    private bool _revealed;

    /// <summary>Показать ссылку один раз (повторный вызов — без раскрытия).</summary>
    public string? RevealOnce(string? link)
    {
        if (_revealed)
            return null;
        _link = link;
        _revealed = link is not null;
        return _revealed ? link : null;
    }

    public bool IsRevealed => _revealed;

    /// <summary>Скрыть (например, при остановке модуля).</summary>
    public void Reset()
    {
        _link = null;
        _revealed = false;
    }

    /// <summary>Никогда не раскрывает ссылку.</summary>
    public override string ToString() => "tg-ws-proxy ссылка (скрыта)";

    public string? LinkForDisplay => _revealed ? _link : null;
}