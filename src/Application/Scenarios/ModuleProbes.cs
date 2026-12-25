using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Прикладная проба модуля для цикла «Проверить»: только если есть подходящая проба.
/// tg-ws-proxy — локальный слушатель (порт открыт — НЕ доказательство Telegram);
/// zapret2 и движки — наблюдение (прикладной пробы в контракте нет).
/// </summary>
public static class ModuleAppProbe
{
    /// <summary>Шов тестов TCP-подключения (host, port) → успех.</summary>
    public static Func<string, int, CancellationToken, Task<bool>>? Dial { get; set; }

    public static async Task<string> ProbeAsync(ICoreGateway gateway, string moduleId, CancellationToken cancellationToken)
    {
        if (!IsTgws(moduleId))
            return "наблюдение: прикладной пробы для " + moduleId + " нет в контракте";

        var settings = await gateway.InvokeAsync("modules.settings.get",
            new JsonObject { ["module_id"] = moduleId }, cancellationToken);
        var host = JsonNodeHelpers.GetString(settings?["settings"]?["host"]) ?? "127.0.0.1";
        if (!int.TryParse(JsonNodeHelpers.GetString(settings?["settings"]?["port"]), out var port))
            return "наблюдение: порт tg-ws-proxy не настроен";

        var open = Dial is not null
            ? await Dial(host, port, cancellationToken)
            : await TcpDialAsync(host, port, cancellationToken);
        return open
            ? $"локальный слушатель {host}:{port} открыт (это не доказательство работы Telegram)"
            : $"слушатель {host}:{port} не подтверждён";
    }

    public static bool IsTgws(string moduleId) =>
        moduleId.Contains("tg-ws", StringComparison.OrdinalIgnoreCase)
        || moduleId.Contains("tgws", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> TcpDialAsync(string host, int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(host, port, linked.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// Сравнение стратегий zapret2: одинаковый HTTPS-запрос с выключенной и включённой обработкой;
/// замер DNS/TCP/TLS/HTTP; VPN-влияние (если активно — «сравнение неоднозначно»);
/// стратегия возвращается после пробы. Оба успешны → «эффект стратегии не установлен»;
/// есть разница → повтор пары и оба замера.
/// </summary>
public sealed class ZapretCompareController(ICoreGateway gateway)
{
    /// <summary>Шов HTTP-пробы (url) → результат замера.</summary>
    public Func<string, CancellationToken, Task<ZapretProbeResult>>? Probe { get; set; }

    /// <summary>Механизм последнего перезапуска (не вызывать два механизма подряд).</summary>
    private string? _lastRestartMechanism;

    public string? LastRestartMechanism => _lastRestartMechanism;

    public async Task<(ZapretCompareOutcome Outcome, string Text)> CompareAsync(
        IReadOnlyList<string> targets, bool vpnActive, string moduleId, CancellationToken cancellationToken)
    {
        if (targets.Count == 0)
            return (ZapretCompareOutcome.NoTargets, ZapretCompare.Describe(ZapretCompareOutcome.NoTargets));
        if (vpnActive)
            return (ZapretCompareOutcome.Ambiguous, ZapretCompare.Describe(ZapretCompareOutcome.Ambiguous));

        // Текущая стратегия — для возврата после пробы.
        var settings = await gateway.InvokeAsync("modules.settings.get",
            new JsonObject { ["module_id"] = moduleId }, cancellationToken);
        var previousStrategy = JsonNodeHelpers.GetString(settings?["settings"]?["profile_id"]);

        var lines = new List<string>();
        ZapretProbeResult? lastOff = null;
        ZapretProbeResult? lastOn = null;
        foreach (var target in targets)
        {
            // Выключенная обработка: модуль остановлен.
            var stopError = await StopModuleAsync(moduleId, cancellationToken);
            if (stopError is not null)
                lines.Add("остановка перед пробой: " + stopError);
            var off = await MeasureAsync(target, cancellationToken);
            lines.Add("выключенная обработка — " + target + ": " + ZapretHttpProbe.Format(off));

            // Включённая обработка: модуль запущен.
            await StartModuleAsync(moduleId, cancellationToken);
            var on = await MeasureAsync(target, cancellationToken);
            lines.Add("включённая обработка — " + target + ": " + ZapretHttpProbe.Format(on));
            lastOff = off;
            lastOn = on;

            var outcome = ZapretCompare.Decide(off, on, vpnActive, targets);
            if (outcome == ZapretCompareOutcome.Difference)
            {
                // Есть разница — повторить пару и показать оба замера.
                var repeatStop = await StopModuleAsync(moduleId, cancellationToken);
                if (repeatStop is not null)
                    lines.Add("остановка перед повтором: " + repeatStop);
                var off2 = await MeasureAsync(target, cancellationToken);
                await StartModuleAsync(moduleId, cancellationToken);
                var on2 = await MeasureAsync(target, cancellationToken);
                lines.Add("повтор пары — выключенная: " + ZapretHttpProbe.Format(off2));
                lines.Add("повтор пары — включённая: " + ZapretHttpProbe.Format(on2));
                lastOff = off2;
                lastOn = on2;
            }
        }

        // Стратегию вернуть после пробы.
        if (previousStrategy is not null)
        {
            try
            {
                await gateway.InvokeAsync("modules.profiles.select", new JsonObject
                {
                    ["module_id"] = moduleId,
                    ["profile_id"] = previousStrategy,
                }, cancellationToken);
                lines.Add("стратегия возвращена: " + previousStrategy);
            }
            catch (Exception ex)
            {
                lines.Add("возврат стратегии не удался: " + ex.Message);
            }
        }

        var finalOutcome = ZapretCompare.Decide(lastOff, lastOn, vpnActive, targets);
        lines.Add("Итог: " + ZapretCompare.Describe(finalOutcome));
        return (finalOutcome, string.Join("\n", lines));
    }

    private async Task<ZapretProbeResult> MeasureAsync(string target, CancellationToken cancellationToken)
    {
        if (Probe is not null)
            return await Probe(target, cancellationToken);
        return new ZapretProbeResult(false, null, null, null, null, null, null, "проба не настроена");
    }

    /// <summary>Останов модуля; null — успех, иначе текст ошибки (показывается, не подавляется).</summary>
    private async Task<string?> StopModuleAsync(string moduleId, CancellationToken cancellationToken)
    {
        try
        {
            await gateway.InvokeAsync("modules.runtime.stop",
                new JsonObject { ["module_id"] = moduleId }, cancellationToken);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private async Task StartModuleAsync(string moduleId, CancellationToken cancellationToken)
    {
        await gateway.InvokeAsync("modules.runtime.start",
            new JsonObject { ["module_id"] = moduleId }, cancellationToken);
        _lastRestartMechanism = "modules.runtime.start";
    }
}