using BypassTray.Application.Navigation;
using BypassTray.Application.Settings;
using Xunit;

namespace BypassTray.Unit;

public class DashboardLayoutTests
{
    [Fact]
    public void Resolve_NoSettings_ShowsAllWidgetsInCatalogOrder()
    {
        var resolved = DashboardLayout.Resolve(null);
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), resolved.Select(w => w.Id));
        Assert.Equal(8, resolved.Count);
    }

    [Fact]
    public void Resolve_EmptySections_FallsBackToDefaults()
    {
        var resolved = DashboardLayout.Resolve(new DashboardSection());
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), resolved.Select(w => w.Id));
    }

    [Fact]
    public void Resolve_EnabledFiltersOrderSorts()
    {
        var section = new DashboardSection();
        section.Enabled.AddRange(["status", "events"]);
        section.Order.AddRange(["events", "status"]);
        var resolved = DashboardLayout.Resolve(section);
        Assert.Equal(["events", "status"], resolved.Select(w => w.Id));
    }

    [Fact]
    public void Resolve_UnknownIdsIgnored_NewWidgetsEnabledByDefault()
    {
        var section = new DashboardSection();
        section.Enabled.Add("unknown_widget");
        section.Order.Add("another_unknown");
        // Неизвестные идентификаторы не ломают разбор; каталожные виджеты видны.
        var resolved = DashboardLayout.Resolve(section);
        Assert.DoesNotContain("unknown_widget", resolved.Select(w => w.Id));
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), resolved.Select(w => w.Id));
    }

    [Fact]
    public void ResolveIds_MatchesResolve()
    {
        var section = new DashboardSection();
        section.Enabled.Add("graph");
        Assert.Equal(["graph"], DashboardLayout.ResolveIds(section));
    }

    [Fact]
    public void Catalog_IdsAreStableAndUnique()
    {
        var ids = DashboardLayout.Catalog.Select(w => w.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        // Этап 15b: «Статус и подключение» — первая крупная карточка, граф — рядом/ниже.
        Assert.Equal(
            ["status", "graph", "readiness", "capture", "nodes", "events", "panic", "automation"],
            ids);
    }
}

public class NavigationVisibilityTests
{
    [Fact]
    public void DashboardAndSettings_AreAlwaysVisible_EvenWhenHidden()
    {
        var section = new NavigationSection();
        section.Hidden.AddRange(["Dashboard", "Settings"]);
        Assert.True(NavigationVisibility.IsVisible(ScreenId.Dashboard, section));
        Assert.True(NavigationVisibility.IsVisible(ScreenId.Settings, section));
    }

    [Fact]
    public void Hidden_ScreensAreNotVisible_OthersAre()
    {
        var section = new NavigationSection();
        section.Hidden.Add("Transfer");
        Assert.False(NavigationVisibility.IsVisible(ScreenId.Transfer, section));
        Assert.True(NavigationVisibility.IsVisible(ScreenId.Session, section));
        Assert.True(NavigationVisibility.IsVisible(ScreenId.Dashboard, section));
    }

    [Fact]
    public void VisibleScreens_KeepsCatalogOrder()
    {
        var section = new NavigationSection();
        section.Hidden.Add("Updates");
        var visible = NavigationVisibility.VisibleScreens(section);
        Assert.DoesNotContain(visible, s => s.Id == ScreenId.Updates);
        Assert.Equal(ScreenCatalog.All.Where(s => s.Id != ScreenId.Updates), visible);
    }
}