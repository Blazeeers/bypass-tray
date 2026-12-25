using BypassTray.Application.Navigation;
using Xunit;

namespace BypassTray.Unit;

public class ScreenCatalogTests
{
    [Fact]
    public void Screens_AreEighteenInGroupedOrder()
    {
        Assert.Equal(18, ScreenCatalog.All.Count);
        Assert.Equal(
            ["Главная", "Сеанс", "Узлы VPN", "Профили", "Автоматика", "Каталог", "Модули",
             "Проверки", "Испытания", "События", "Маркеры", "Контракт",
             "Сеть", "Перенос", "Обновления", "Компоненты", "Настройки", "О программе"],
            ScreenCatalog.All.Select(s => s.Title));
    }

    [Fact]
    public void ComponentsScreen_IsInSystemGroup()
    {
        var screen = ScreenCatalog.ById(ScreenId.Components);
        Assert.Equal("Компоненты", screen.Title);
        Assert.Equal("Система", screen.Group);
    }

    [Fact]
    public void Groups_AreOrderedAndMatchScreens()
    {
        Assert.Equal(["Главная", "Соединение", "Маршруты", "Модули", "Диагностика", "Система"], ScreenCatalog.Groups);
        Assert.All(ScreenCatalog.All, s => Assert.Contains(s.Group, ScreenCatalog.Groups));
        // Порядок экранов в Grouped совпадает с порядком каталога.
        var grouped = ScreenCatalog.Grouped.SelectMany(g => g.Screens).ToList();
        Assert.Equal(ScreenCatalog.All, grouped);
    }

    [Fact]
    public void EveryScreen_HasNextActionHint()
    {
        Assert.All(ScreenCatalog.All, s => Assert.False(string.IsNullOrWhiteSpace(s.NextAction)));
    }

    [Theory]
    [InlineData(1, ScreenId.Dashboard)]
    [InlineData(2, ScreenId.Session)]
    [InlineData(3, ScreenId.VpnNodes)]
    [InlineData(4, ScreenId.Profiles)]
    [InlineData(5, ScreenId.Automation)]
    [InlineData(6, ScreenId.Catalog)]
    [InlineData(7, ScreenId.Modules)]
    [InlineData(8, ScreenId.Checks)]
    [InlineData(9, ScreenId.Tests)]
    [InlineData(10, ScreenId.Events)]
    [InlineData(11, ScreenId.Markers)]
    [InlineData(12, ScreenId.Contract)]
    public void Keys_MapToScreens(int digit, ScreenId expected)
    {
        Assert.Equal(expected, ScreenCatalog.ByKey(digit)!.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    [InlineData(-1)]
    public void OutsideKeys_ReturnNull(int digit)
    {
        Assert.Null(ScreenCatalog.ByKey(digit));
    }

    [Fact]
    public void ById_RoundTripsWithCatalog()
    {
        foreach (var screen in ScreenCatalog.All)
            Assert.Same(screen, ScreenCatalog.ById(screen.Id));
    }

    [Fact]
    public void AlwaysVisible_ContainsDashboardAndSettings()
    {
        Assert.Contains(ScreenId.Dashboard, ScreenCatalog.AlwaysVisible);
        Assert.Contains(ScreenId.Settings, ScreenCatalog.AlwaysVisible);
    }

    [Fact]
    public void Cycle_MovesForwardAndBackward_WithWraparound()
    {
        var screens = ScreenCatalog.All;
        Assert.Equal(ScreenId.Session, ScreenCatalog.Cycle(screens, ScreenCatalog.ById(ScreenId.Dashboard), true).Id);
        Assert.Equal(ScreenId.Dashboard, ScreenCatalog.Cycle(screens, ScreenCatalog.ById(ScreenId.Session), false).Id);
        Assert.Equal(ScreenId.Dashboard, ScreenCatalog.Cycle(screens, ScreenCatalog.ById(ScreenId.About), true).Id);
        Assert.Equal(ScreenId.About, ScreenCatalog.Cycle(screens, ScreenCatalog.ById(ScreenId.Dashboard), false).Id);
        Assert.Equal(ScreenId.Dashboard, ScreenCatalog.Cycle([], ScreenCatalog.ById(ScreenId.Dashboard), true).Id);
    }
}