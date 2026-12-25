using BypassTray.Application.Abstractions;
using BypassTray.Application.Contract;
using BypassTray.Application.Navigation;

namespace BypassTray.Application.Scenarios;

/// <summary>Доступность метода в приложении (столбец таблицы «Контракт»).</summary>
public enum ContractAvailability
{
    /// <summary>Доступен: обработчик есть, capability не блокирует.</summary>
    Available,

    /// <summary>Ядро ответило/ответит FEATURE_UNAVAILABLE — ограничение с причиной.</summary>
    NoCapability,

    /// <summary>Не поддерживается ОС (например, guard.arm — только Linux).</summary>
    PlatformUnsupported,

    /// <summary>Обработчика в приложении нет.</summary>
    NoHandler,

    /// <summary>Служебный метод — вызывается внутри сценария.</summary>
    Service,
}

/// <summary>Строка таблицы «Контракт».</summary>
public sealed record ContractRow(
    string Method,
    string Service,
    ScreenId? Screen,
    ContractAvailability Availability,
    string BlockReason,
    string LastResult,
    string Test)
{
    /// <summary>Доступность по-русски (в таблице не показываем имена enum).</summary>
    public string AvailabilityText => Availability switch
    {
        ContractAvailability.Available => "доступен",
        ContractAvailability.NoCapability => "недоступно (ограничение ядра)",
        ContractAvailability.PlatformUnsupported => "не поддерживается системой",
        ContractAvailability.NoHandler => "нет обработчика",
        ContractAvailability.Service => "служебный",
        _ => Availability.ToString(),
    };
}

/// <summary>
/// Таблица всех 79 методов ContractCatalog: сторона (ядро/апдейтер), экран приложения,
/// доступность, причина блокировки, последний результат вызова (CallJournal), связанный тест.
/// Служебные методы помечаются «служебный — внутри сценария». Кнопки запуска методов нет.
/// </summary>
public sealed class ContractTable
{
    private static readonly HashSet<string> ServiceMethods =
    [
        "core.hello", "events.subscribe", "operations.get", "jobs.list", "jobs.get", "jobs.cancel", "state.get",
    ];

    private static readonly Dictionary<string, ScreenId> ScreenMap = new()
    {
        ["core.health"] = ScreenId.Session,
        ["connections.list"] = ScreenId.Session,
        ["connection.start"] = ScreenId.Session,
        ["connection.stop"] = ScreenId.Session,
        ["connection.restart"] = ScreenId.Session,
        ["panic.disable_all"] = ScreenId.Session,
        ["panic.resume"] = ScreenId.Session,
        ["routing.state"] = ScreenId.Session,
        ["settings.get"] = ScreenId.Session,
        ["settings.patch"] = ScreenId.Profiles,
        ["routing.respond"] = ScreenId.Profiles,
        ["profiles.list"] = ScreenId.Profiles,
        ["profiles.apply"] = ScreenId.Profiles,
        ["connection.nodes"] = ScreenId.VpnNodes,
        ["connection.select"] = ScreenId.VpnNodes,
        ["quality.nodes"] = ScreenId.VpnNodes,
        ["quality.history"] = ScreenId.VpnNodes,
        ["quality.test"] = ScreenId.VpnNodes,
        ["modules.list"] = ScreenId.Modules,
        ["modules.get"] = ScreenId.Modules,
        ["modules.plan"] = ScreenId.Modules,
        ["modules.enable"] = ScreenId.Modules,
        ["modules.disable"] = ScreenId.Modules,
        ["modules.profiles.list"] = ScreenId.Modules,
        ["modules.profiles.validate"] = ScreenId.Modules,
        ["modules.profiles.select"] = ScreenId.Modules,
        ["modules.runtime.status"] = ScreenId.Modules,
        ["modules.runtime.start"] = ScreenId.Modules,
        ["modules.runtime.stop"] = ScreenId.Modules,
        ["modules.runtime.restart"] = ScreenId.Modules,
        ["modules.settings.get"] = ScreenId.Modules,
        ["modules.settings.update"] = ScreenId.Modules,
        ["modules.credentials.get"] = ScreenId.Modules,
        ["zapret.restart"] = ScreenId.Modules,
        ["zapret.set_strategy"] = ScreenId.Modules,
        ["zapret.sweep"] = ScreenId.Modules,
        ["tgws.restart"] = ScreenId.Modules,
        ["checks.run"] = ScreenId.Checks,
        ["health.get"] = ScreenId.Checks,
        ["health.run"] = ScreenId.Checks,
        ["reachability.status"] = ScreenId.Checks,
        ["reachability.explain"] = ScreenId.Checks,
        ["reachability.reset"] = ScreenId.Checks,
        ["networks.list"] = ScreenId.Network,
        ["routes.list"] = ScreenId.Network,
        ["routes.audit"] = ScreenId.Network,
        ["routes.apply"] = ScreenId.Network,
        ["routes.rollback"] = ScreenId.Network,
        ["system.elevated"] = ScreenId.Network,
        ["droute.install"] = ScreenId.Network,
        ["droute.uninstall"] = ScreenId.Network,
        ["guard.arm"] = ScreenId.Network,
        ["migration.tray.plan"] = ScreenId.Transfer,
        ["migration.tray.apply"] = ScreenId.Transfer,
        ["transfer.analyze"] = ScreenId.Transfer,
        ["transfer.export"] = ScreenId.Transfer,
        ["transfer.import"] = ScreenId.Transfer,
        ["transfer.restore"] = ScreenId.Transfer,
        ["catalog.update"] = ScreenId.Updates,
        ["service_catalog.import"] = ScreenId.Catalog,
        ["updater.hello"] = ScreenId.Updates,
        ["updater.status"] = ScreenId.Updates,
        ["updater.check"] = ScreenId.Updates,
        ["updater.install"] = ScreenId.Updates,
        ["updater.rollback"] = ScreenId.Updates,
        ["updater.policy.get"] = ScreenId.Updates,
        ["updater.policy.set"] = ScreenId.Updates,
        ["updater.modules.apply"] = ScreenId.Updates,
        ["updater.modules.rollback"] = ScreenId.Updates,
        ["core.prepare_update"] = ScreenId.Updates,
        ["core.commit_update"] = ScreenId.Updates,
        ["core.abort_update"] = ScreenId.Updates,
        ["events.subscribe"] = ScreenId.Events,
    };

    /// <summary>Обработчики приложения (методы, которые приложение вызывает).</summary>
    private static readonly HashSet<string> HandledMethods =
    [
        "checks.run", "health.get", "health.run", "reachability.status", "reachability.explain", "reachability.reset",
        "networks.list", "routes.list", "routes.audit", "routes.apply", "routes.rollback",
        "system.elevated", "droute.install", "droute.uninstall", "guard.arm",
        "migration.tray.plan", "migration.tray.apply",
        "transfer.analyze", "transfer.export", "transfer.import", "transfer.restore",
        "updater.hello", "updater.status", "updater.check", "updater.install", "updater.rollback",
        "updater.policy.get", "updater.policy.set", "updater.modules.apply", "updater.modules.rollback",
        "core.prepare_update", "core.commit_update", "core.abort_update",
        "settings.get", "settings.patch", "core.health", "connections.list",
        "connection.nodes", "connection.select", "connection.start", "connection.stop", "connection.restart",
        "panic.disable_all", "panic.resume", "routing.state", "routing.respond",
        "quality.nodes", "quality.test", "quality.history",
        "modules.list", "modules.get", "modules.plan", "modules.enable", "modules.disable",
        "modules.profiles.list", "modules.profiles.validate", "modules.profiles.select",
        "modules.runtime.status", "modules.runtime.start", "modules.runtime.stop", "modules.runtime.restart",
        "modules.settings.get", "modules.settings.update", "modules.credentials.get",
        "service_catalog.import",
        "core.hello", "events.subscribe", "operations.get", "jobs.list", "jobs.get", "jobs.cancel", "state.get",
    ];

    private static readonly Dictionary<string, string> TestMap = new()
    {
        ["checks.run"] = "Unit:ChecksModelTests",
        ["health.get"] = "Unit:ChecksModelTests; Integration:RealDaemonStage7Tests",
        ["health.run"] = "Unit:ChecksModelTests",
        ["reachability.status"] = "Unit:ChecksModelTests; Integration:RealDaemonStage7Tests",
        ["reachability.explain"] = "Unit:ChecksModelTests",
        ["reachability.reset"] = "Unit:ChecksModelTests",
        ["networks.list"] = "Integration:RealDaemonStage7Tests",
        ["routes.list"] = "Integration:RealDaemonStage7Tests",
        ["routes.audit"] = "Unit:NetworkModelTests; Integration:RealDaemonStage7Tests",
        ["routes.apply"] = "Unit:NetworkModelTests",
        ["routes.rollback"] = "Unit:NetworkModelTests",
        ["system.elevated"] = "Unit:NetworkModelTests",
        ["droute.install"] = "Unit:NetworkModelTests",
        ["droute.uninstall"] = "Unit:NetworkModelTests",
        ["guard.arm"] = "Unit:NetworkModelTests",
        ["migration.tray.plan"] = "Unit:MigrationModelTests",
        ["migration.tray.apply"] = "Unit:MigrationModelTests",
        ["transfer.analyze"] = "Unit:MigrationModelTests",
        ["transfer.export"] = "Unit:MigrationModelTests",
        ["transfer.import"] = "Unit:MigrationModelTests",
        ["transfer.restore"] = "Unit:MigrationModelTests",
        ["updater.hello"] = "Unit:UpdateModelTests",
        ["updater.status"] = "Unit:UpdateModelTests",
        ["updater.check"] = "Unit:UpdateModelTests",
        ["updater.install"] = "Unit:UpdateModelTests",
        ["updater.rollback"] = "Unit:UpdateModelTests",
        ["updater.policy.get"] = "Unit:UpdateModelTests",
        ["updater.policy.set"] = "Unit:UpdateModelTests",
        ["updater.modules.apply"] = "Unit:UpdateModelTests",
        ["updater.modules.rollback"] = "Unit:UpdateModelTests",
        ["core.prepare_update"] = "Unit:UpdateModelTests",
        ["core.commit_update"] = "Unit:UpdateModelTests",
        ["core.abort_update"] = "Unit:UpdateModelTests",
        ["core.hello"] = "Unit:FakeCoreGatewayTests",
        ["events.subscribe"] = "Unit:FakeCoreGatewayTests",
        ["operations.get"] = "Unit:SessionControllerTests",
        ["jobs.list"] = "Unit:FakeCoreGatewayTests",
        ["jobs.get"] = "Unit:FakeCoreGatewayTests",
        ["jobs.cancel"] = "Unit:FakeCoreGatewayTests",
        ["state.get"] = "Unit:SessionControllerTests",
        ["settings.get"] = "Unit:RoutingProfilesTests",
        ["settings.patch"] = "Unit:RoutingProfilesTests",
        ["core.health"] = "Unit:ReadinessModelTests",
        ["connections.list"] = "Unit:GraphProviderTests",
        ["connection.nodes"] = "Unit:VpnNodesModelTests",
        ["connection.select"] = "Unit:VpnNodesModelTests",
        ["connection.start"] = "Unit:SessionStateMachineTests",
        ["connection.stop"] = "Unit:SessionStateMachineTests",
        ["connection.restart"] = "Unit:SessionStateMachineTests",
        ["panic.disable_all"] = "Unit:SessionControllerTests",
        ["panic.resume"] = "Unit:SessionControllerTests",
        ["routing.state"] = "Unit:RoutingActionRequiredTests",
        ["routing.respond"] = "Unit:RoutingActionRequiredTests",
        ["quality.nodes"] = "Unit:QualityTestControllerTests",
        ["quality.test"] = "Unit:QualityTestControllerTests",
        ["quality.history"] = "Unit:QualityTestControllerTests",
        ["modules.list"] = "Unit:ModuleCardsTests",
        ["modules.get"] = "Unit:ModuleCardsTests",
        ["modules.plan"] = "Unit:ModuleCheckRunnerTests",
        ["modules.enable"] = "Unit:ModuleCardsTests",
        ["modules.disable"] = "Unit:ModuleCardsTests",
        ["modules.profiles.list"] = "Unit:ModuleCardsTests",
        ["modules.profiles.validate"] = "Unit:ModuleCardsTests",
        ["modules.profiles.select"] = "Unit:ModuleCardsTests",
        ["modules.runtime.status"] = "Unit:ModuleCardsTests",
        ["modules.runtime.start"] = "Unit:ModuleCardsTests",
        ["modules.runtime.stop"] = "Unit:ModuleCardsTests",
        ["modules.runtime.restart"] = "Unit:ModuleCheckRunnerTests",
        ["modules.settings.get"] = "Unit:ModuleCheckRunnerTests",
        ["modules.settings.update"] = "Unit:ModuleCardsTests",
        ["modules.credentials.get"] = "Unit:TgwsTests",
        ["service_catalog.import"] = "Unit:ServiceCatalogTests",
    };

    private readonly CallJournal _journal;

    public ContractTable(CallJournal journal)
    {
        _journal = journal;
    }

    /// <summary>Сборка таблицы: ровно ContractCatalog.Planned.Count строк (79).</summary>
    public IReadOnlyList<ContractRow> Build(ICoreGateway? gateway)
    {
        var rows = new List<ContractRow>();
        foreach (var plan in ContractCatalog.Planned)
        {
            var service = plan.Name.StartsWith("updater.", StringComparison.Ordinal) ? "апдейтер" : "ядро";
            ScreenMap.TryGetValue(plan.Name, out var screen);

            var (availability, reason) = Classify(plan.Name, gateway);
            var last = FormatLastResult(_journal.LastFor(plan.Name));
            TestMap.TryGetValue(plan.Name, out var test);
            rows.Add(new ContractRow(plan.Name, service, screen, availability, reason, last, test ?? "—"));
        }
        return rows;
    }

    private static (ContractAvailability Availability, string Reason) Classify(string method, ICoreGateway? gateway)
    {
        if (ServiceMethods.Contains(method))
            return (ContractAvailability.Service, "служебный — внутри сценария");
        if (method == "guard.arm")
            return (ContractAvailability.PlatformUnsupported, "только Linux (платформенное ограничение)");
        if (gateway is not null && !gateway.CanCall(method).Allowed)
            return (ContractAvailability.NoCapability, "нет capability");
        if (!HandledMethods.Contains(method))
            return (ContractAvailability.NoHandler, "нет обработчика в приложении");
        return (ContractAvailability.Available, string.Empty);
    }

    private static string FormatLastResult(CallJournalEntry? entry) =>
        entry is null
            ? "—"
            : entry.Ok
                ? $"успех {entry.At:HH:mm:ss}"
                : $"ошибка {entry.ErrorCode ?? "?"} {entry.At:HH:mm:ss}";
}