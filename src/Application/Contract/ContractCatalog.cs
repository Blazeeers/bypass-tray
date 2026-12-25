namespace BypassTray.Application.Contract;

/// <summary>Метод контракта v1, который приложение намерено обрабатывать.</summary>
public sealed record MethodPlan(string Name, IReadOnlyList<string> RequiredParams);

/// <summary>
/// Каталог намерений приложения: какие методы контракта v1 оно собираются обрабатывать
/// и какие обязательные параметры каждого метода оно обязано передавать.
/// tools/SyncContract.ps1 сверяет этот каталог с contracts/ipc/v1/registry.json ядра.
/// Источник данных на этапе 0: реестр ядра 466daef (79 методов); при изменении контракта
/// каталог обновляется вручную, а расхождение ловится отчётом SyncContract.
/// </summary>
public static class ContractCatalog
{
    public static IReadOnlyList<MethodPlan> Planned { get; } =
    [
M("catalog.update", "operation_id", "expected_config_rev", "source"),
M("checks.run", "operation_id"),
M("connection.nodes"),
M("connection.restart", "operation_id", "expected_config_rev"),
M("connection.select", "operation_id", "expected_config_rev", "catalog_rev", "node_id"),
M("connection.start", "operation_id", "expected_config_rev"),
M("connection.stop", "operation_id", "expected_config_rev"),
M("connections.list"),
M("core.abort_update", "transaction_id"),
M("core.commit_update", "transaction_id"),
M("core.health"),
M("core.hello", "client", "client_version", "api_versions", "required", "channel"),
M("core.prepare_update", "transaction_id"),
M("droute.install", "operation_id"),
M("droute.uninstall", "operation_id"),
M("events.subscribe", "instance_id", "after_seq"),
M("guard.arm", "operation_id", "instance_id"),
M("health.get"),
M("health.run", "operation_id"),
M("jobs.cancel", "operation_id", "job_id"),
M("jobs.get", "job_id"),
M("jobs.list"),
M("migration.tray.apply", "operation_id", "expected_config_rev"),
M("migration.tray.plan"),
M("modules.credentials.get", "module_id"),
M("modules.disable", "operation_id", "module_id"),
M("modules.enable", "operation_id", "module_id"),
M("modules.get", "module_id"),
M("modules.list"),
M("modules.plan"),
M("modules.profiles.list", "module_id"),
M("modules.profiles.select", "operation_id", "module_id", "profile_id"),
M("modules.profiles.validate", "module_id", "profile_id"),
M("modules.runtime.restart", "operation_id", "module_id"),
M("modules.runtime.start", "operation_id", "module_id"),
M("modules.runtime.status"),
M("modules.runtime.stop", "operation_id", "module_id"),
M("modules.settings.get", "module_id"),
M("modules.settings.update", "operation_id", "module_id", "patch"),
M("networks.list"),
M("operations.get", "operation_id"),
M("panic.disable_all", "operation_id"),
M("panic.resume", "operation_id"),
M("profiles.apply", "operation_id", "profile_id", "expected_config_rev"),
M("profiles.list"),
M("quality.history"),
M("quality.nodes"),
M("quality.test", "operation_id", "action"),
M("reachability.explain", "host", "port", "transport"),
M("reachability.reset", "operation_id"),
M("reachability.status"),
M("routes.apply", "operation_id", "expected_config_rev"),
M("routes.audit", "operation_id"),
M("routes.list"),
M("routes.rollback", "operation_id"),
M("routing.respond", "operation_id", "action"),
M("routing.state"),
M("service_catalog.import", "operation_id"),
M("settings.get"),
M("settings.patch", "operation_id", "patch", "expected_config_rev"),
M("state.get"),
M("system.elevated", "operation", "name"),
M("tgws.restart", "operation_id"),
M("transfer.analyze", "path"),
M("transfer.export", "operation_id", "expected_config_rev", "path"),
M("transfer.import", "operation_id", "expected_config_rev", "path"),
M("transfer.restore", "operation_id", "expected_config_rev", "import_id"),
M("updater.check"),
M("updater.hello", "client", "client_version", "api_versions", "required", "channel"),
M("updater.install", "operation_id", "release_id", "expected_active_version", "kit_dir", "candidate_dir"),
M("updater.modules.apply", "operation_id", "module_id", "kit_dir"),
M("updater.modules.rollback", "operation_id", "module_id"),
M("updater.policy.get"),
M("updater.policy.set", "policy"),
M("updater.rollback", "operation_id", "kit_dir"),
M("updater.status"),
M("zapret.restart", "operation_id"),
M("zapret.set_strategy", "operation_id", "name"),
M("zapret.sweep", "operation_id"),
    ];

    private static MethodPlan M(string name, params string[] requiredParams) =>
        new(name, requiredParams);
}