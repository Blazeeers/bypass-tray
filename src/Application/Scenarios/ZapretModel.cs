using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Состояние секции zapret2: установка, профиль, стратегия, права, демон.</summary>
public sealed record ZapretSectionState(
    bool Installed,
    bool DaemonPresent,
    string? InactiveReason,
    string ModuleId,
    string? Version,
    string? PackageSource,
    string? ProfileId,
    string? Strategy,
    string? Permissions,
    bool Running,
    string? Readiness,
    string? Reason)
{
    public bool IsActive => Installed && DaemonPresent;

    public string Display => IsActive
        ? $"zapret2 {Version ?? "нет данных"}: профиль/стратегия — {Strategy ?? ProfileId ?? "не выбрана"}, "
            + $"состояние — {(Running ? "запущен" : "остановлен")}, готовность — {Readiness ?? "нет данных"}"
        : "Секция неактивна: " + (InactiveReason ?? "модуль не установлен");
}

/// <summary>Сборка состояния секции zapret2 из modules.get + modules.profiles.list + runtime.</summary>
public static class ZapretModel
{
    /// <summary>Канонический id пакета zapret2 в ядре (фактические данные — из modules.get).</summary>
    public const string PackageId = "zapret2";

    public static ZapretSectionState Build(
        JsonNode? getModuleResult,
        JsonNode? runtimeResult,
        JsonNode? settingsResult,
        JsonNode? profilesResult)
    {
        if (getModuleResult is null)
            return new ZapretSectionState(
                Installed: false, DaemonPresent: false,
                InactiveReason: "модуль zapret2 не установлен (modules.get вернул отказ) — секция неактивна",
                ModuleId: PackageId, Version: null, PackageSource: null, ProfileId: null, Strategy: null,
                Permissions: null, Running: false, Readiness: null, Reason: null);

        var id = JsonNodeHelpers.GetString(getModuleResult["id"]) ?? PackageId;
        var version = JsonNodeHelpers.GetString(getModuleResult["version"]);
        var source = JsonNodeHelpers.GetString(getModuleResult["source"]);
        var permissions = getModuleResult["permissions"] is JsonArray perms
            ? string.Join(", ", perms.OfType<JsonValue>().Select(p => p.GetValue<string>()))
            : null;

        string? observed = null;
        string? readiness = null;
        string? reason = null;
        foreach (var item in (runtimeResult?["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (!string.Equals(JsonNodeHelpers.GetString(item["module_id"]), id, StringComparison.OrdinalIgnoreCase))
                continue;
            observed = JsonNodeHelpers.GetString(item["observed"]);
            readiness = JsonNodeHelpers.GetString(item["readiness"]);
            reason = JsonNodeHelpers.GetString(item["reason"]);
        }

        var profileId = JsonNodeHelpers.GetString(settingsResult?["settings"]?["profile_id"])
            ?? JsonNodeHelpers.GetString(settingsResult?["profile_id"]);
        // Стратегия = выбранный профиль (managedDPI.Status берёт profile_id как Strategy).
        var strategy = profileId;

        var profilesCount = (profilesResult?["profiles"] as JsonArray)?.Count ?? 0;
        if (profilesCount == 0 && profileId is null)
            reason ??= "каталог профилей пуст: пакет не установлен или нет profiles.json";

        return new ZapretSectionState(
            Installed: true,
            DaemonPresent: true, // адаптер zapret2 подключён ядром (server.go Register)
            InactiveReason: null,
            ModuleId: id,
            Version: version,
            PackageSource: source,
            ProfileId: profileId,
            Strategy: strategy,
            Permissions: permissions,
            Running: observed is "running" or "degraded",
            Readiness: readiness,
            Reason: reason);
    }

    /// <summary>
    /// Путь zapret vs пакет zapret2: различать по фактическим данным modules.get
    /// (id/версия/source). Отдельного пути «zapret» в контракте нет — если модуль
    /// называется иначе, это другой пакет; клиент не выдумывает.
    /// </summary>
    public static string PackageVersusPathNote(ZapretSectionState state) =>
        $"Пакет: {state.ModuleId} (source: {state.PackageSource ?? "нет данных"}). "
        + "Путь zapret (отдельный механизм) в контракте не представлен: если в системе есть сторонний zapret, "
        + "ядро видит его как external-установку и блокирует второй запуск (владелец показывается).";
}

/// <summary>Итог одной пробы HTTPS-цели (замер фаз).</summary>
public sealed record ZapretProbeResult(
    bool Ok,
    int? DnsMs,
    int? TcpMs,
    int? TlsMs,
    int? HttpMs,
    int? TotalMs,
    int? StatusCode,
    string? Error);

/// <summary>Решение сравнения стратегий.</summary>
public enum ZapretCompareOutcome
{
    /// <summary>Нет целей — сравнение невозможно.</summary>
    NoTargets,
    /// <summary>VPN активен и его влияние не отключается профилем — сравнение неоднозначно.</summary>
    Ambiguous,
    /// <summary>Обе пробы успешны и разница мала — эффект стратегии не установлен.</summary>
    BothOkNoEffect,
    /// <summary>Есть разница — повторить пару и показать оба замера.</summary>
    Difference,
    /// <summary>Одна из проб не удалась — показать ошибку.</summary>
    Failed,
}

/// <summary>Чистая логика решения сравнения (для Unit-тестов).</summary>
public static class ZapretCompare
{
    /// <summary>Порог значимой разницы, мс.</summary>
    public const int DifferenceThresholdMs = 500;

    public static ZapretCompareOutcome Decide(
        ZapretProbeResult? off, ZapretProbeResult? on, bool vpnActive, IReadOnlyList<string> targets)
    {
        if (targets.Count == 0)
            return ZapretCompareOutcome.NoTargets;
        if (vpnActive)
            return ZapretCompareOutcome.Ambiguous;
        if (off is null || on is null)
            return ZapretCompareOutcome.Failed;
        if (!off.Ok || !on.Ok)
            return ZapretCompareOutcome.Failed;
        var diff = Math.Abs((on.TotalMs ?? 0) - (off.TotalMs ?? 0));
        return diff >= DifferenceThresholdMs
            ? ZapretCompareOutcome.Difference
            : ZapretCompareOutcome.BothOkNoEffect;
    }

    public static string Describe(ZapretCompareOutcome outcome) => outcome switch
    {
        ZapretCompareOutcome.NoTargets =>
            "Сравнение невозможно: нет целей. Укажите quality_test_targets в настройках ядра или введите цели вручную.",
        ZapretCompareOutcome.Ambiguous =>
            "Сравнение неоднозначно: VPN активен, его влияние отдельным профилем отключить нельзя. "
            + "Остановите VPN-сеанс для чистого сравнения.",
        ZapretCompareOutcome.BothOkNoEffect =>
            "Сайт доступен, эффект стратегии не установлен (обе пробы успешны, разница ниже порога "
            + $"{DifferenceThresholdMs} мс).",
        ZapretCompareOutcome.Difference =>
            "Есть разница между замерами: повторите пару и покажите оба замера (стратегия возвращена).",
        ZapretCompareOutcome.Failed =>
            "Проба не удалась: см. замеры ниже.",
        _ => outcome.ToString(),
    };
}

/// <summary>
/// Замер HTTPS-цели по фазам: DNS, TCP-подключение, TLS, ожидаемый HTTP-ответ, общее время.
/// GET/HEAD https://цель/ — одинаковый запрос для пробы с выключенной и включённой обработкой.
/// </summary>
public sealed class ZapretHttpProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public async Task<ZapretProbeResult> MeasureAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return new ZapretProbeResult(false, null, null, null, null, null, null, "цель должна быть http/https URL");

        var start = Stopwatch.GetTimestamp();
        try
        {
            // DNS
            var dnsStart = Stopwatch.GetTimestamp();
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, cancellationToken);
            var dnsMs = ElapsedMs(dnsStart);
            if (addresses.Length == 0)
                return new ZapretProbeResult(false, dnsMs, null, null, null, null, null, "DNS не вернул адреса");

            // TCP
            var tcpStart = Stopwatch.GetTimestamp();
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ReceiveTimeout = (int)Timeout.TotalMilliseconds,
                SendTimeout = (int)Timeout.TotalMilliseconds,
            };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(Timeout);
            try
            {
                await tcp.ConnectAsync(addresses, uri.Port, linked.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new ZapretProbeResult(false, dnsMs, ElapsedMs(tcpStart), null, null, null, null, "таймаут TCP-подключения");
            }
            var tcpMs = ElapsedMs(tcpStart);

            // TLS
            int? tlsMs = null;
            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                var tlsStart = Stopwatch.GetTimestamp();
                using var stream = new NetworkStream(tcp, ownsSocket: false);
                using var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                try
                {
                    await ssl.AuthenticateAsClientAsync(uri.Host);
                }
                catch (Exception ex)
                {
                    return new ZapretProbeResult(false, dnsMs, tcpMs, ElapsedMs(tlsStart), null, null, null,
                        "ошибка TLS: " + ex.Message);
                }
                tlsMs = ElapsedMs(tlsStart);
            }

            // HTTP: ожидаемый ответ (GET https://цель/)
            using var http = new HttpClient { Timeout = Timeout };
            var httpStart = Stopwatch.GetTimestamp();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var httpMs = ElapsedMs(httpStart);
            var totalMs = ElapsedMs(start);
            return new ZapretProbeResult(
                Ok: (int)response.StatusCode < 600,
                dnsMs, tcpMs, tlsMs, httpMs, totalMs, (int)response.StatusCode, null);
        }
        catch (OperationCanceledException)
        {
            return new ZapretProbeResult(false, null, null, null, null, null, null, "отменено");
        }
        catch (Exception ex)
        {
            return new ZapretProbeResult(false, null, null, null, null, null, null, ex.Message);
        }
    }

    private static int ElapsedMs(long start) =>
        (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    public static string Format(ZapretProbeResult result)
    {
        var sb = new StringBuilder();
        sb.Append(result.Ok ? "успех" : "отказ");
        if (result.StatusCode is { } code)
            sb.Append(", HTTP ").Append(code);
        sb.Append(": DNS ").Append(FormatMs(result.DnsMs))
          .Append(", TCP ").Append(FormatMs(result.TcpMs))
          .Append(", TLS ").Append(FormatMs(result.TlsMs))
          .Append(", HTTP ").Append(FormatMs(result.HttpMs))
          .Append(", всего ").Append(FormatMs(result.TotalMs));
        if (result.Error is not null)
            sb.Append("; ошибка: ").Append(result.Error);
        return sb.ToString();
    }

    private static string FormatMs(int? ms) => ms is { } v ? v + " мс" : "—";
}