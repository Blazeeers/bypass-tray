using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Экран «Контракт»: в таблице ровно 79 строк (ContractCatalog), служебные методы помечены,
/// платформенные ограничения и отсутствие обработчика видны, переход по экрану есть.
/// </summary>
public class ContractTableTests
{
    private static ContractTable Create() => new(new CallJournal());

    [Fact]
    public void Table_HasExactly79Rows()
    {
        var rows = Create().Build(null);
        Assert.Equal(79, rows.Count);
        Assert.Equal(79, rows.Select(r => r.Method).Distinct().Count());
    }

    [Fact]
    public void ServiceMethods_MarkedAsService()
    {
        var rows = Create().Build(null);
        foreach (var method in new[] { "core.hello", "events.subscribe", "operations.get", "jobs.list", "jobs.get", "jobs.cancel", "state.get" })
        {
            var row = rows.Single(r => r.Method == method);
            Assert.Equal(ContractAvailability.Service, row.Availability);
            Assert.Contains("служебный", row.BlockReason);
        }
    }

    [Fact]
    public void GuardArm_MarkedPlatformUnsupported()
    {
        var row = Create().Build(null).Single(r => r.Method == "guard.arm");
        Assert.Equal(ContractAvailability.PlatformUnsupported, row.Availability);
        Assert.Contains("Linux", row.BlockReason);
    }

    [Fact]
    public void MethodsWithoutHandler_MarkedNoHandler()
    {
        var rows = Create().Build(null);
        // Без обработчика в приложении: catalog.update, zapret.*, tgws.restart (этап 7 их не покрывает).
        foreach (var method in new[] { "catalog.update", "zapret.restart", "zapret.set_strategy", "zapret.sweep", "tgws.restart" })
        {
            var row = rows.Single(r => r.Method == method);
            Assert.Equal(ContractAvailability.NoHandler, row.Availability);
        }
    }

    [Fact]
    public void Stage7Methods_HaveScreenAndHandler()
    {
        var rows = Create().Build(null);
        var stage7 = new[]
        {
            "checks.run", "health.get", "health.run", "reachability.status", "reachability.explain", "reachability.reset",
            "networks.list", "routes.list", "routes.audit", "routes.apply", "routes.rollback",
            "system.elevated", "droute.install", "droute.uninstall", "guard.arm",
            "migration.tray.plan", "migration.tray.apply",
            "transfer.analyze", "transfer.export", "transfer.import", "transfer.restore",
            "updater.hello", "updater.status", "updater.check", "updater.install", "updater.rollback",
            "updater.policy.get", "updater.policy.set", "updater.modules.apply", "updater.modules.rollback",
            "core.prepare_update", "core.commit_update", "core.abort_update",
        };
        foreach (var method in stage7)
        {
            var row = rows.Single(r => r.Method == method);
            Assert.NotNull(row.Screen);
            Assert.NotEqual(ContractAvailability.NoHandler, row.Availability);
            Assert.False(string.IsNullOrEmpty(row.Test)); // связанный тест указан
        }
    }

    [Fact]
    public void UpdaterMethods_SideIsUpdater()
    {
        var rows = Create().Build(null);
        Assert.All(rows.Where(r => r.Method.StartsWith("updater.", StringComparison.Ordinal)),
            r => Assert.Equal("апдейтер", r.Service));
        Assert.All(rows.Where(r => !r.Method.StartsWith("updater.", StringComparison.Ordinal)),
            r => Assert.Equal("ядро", r.Service));
    }

    [Fact]
    public void JournalFeed_LastResultShown()
    {
        var journal = new CallJournal();
        journal.Record("checks.run", true);
        journal.Record("routes.apply", false, "BUSY");
        var rows = new ContractTable(journal).Build(null);
        Assert.Contains("успех", rows.Single(r => r.Method == "checks.run").LastResult);
        Assert.Contains("BUSY", rows.Single(r => r.Method == "routes.apply").LastResult);
        Assert.Equal("—", rows.Single(r => r.Method == "networks.list").LastResult);
    }
}