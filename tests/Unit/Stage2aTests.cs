using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BypassTray.App;
using BypassTray.App.Views;
using BypassTray.Application.Navigation;
using Screen = BypassTray.Application.Navigation.Screen;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 2а: оболочка — модель навигации (5 разделов поверх 18 ScreenId), адаптивные пороги,
/// приоритет Esc, предикат ввода, карта представлений (Dashboard/Session — Views).
/// </summary>
public class Stage2aTests
{
    // --- модель навигации ---

    [Fact]
    public void Sections_CoverAllScreensExactlyOnce()
    {
        Assert.True(ScreenSections.CoversAllScreens);
        var items = ScreenSections.Items.ToList();
        Assert.Equal(18, items.Count);
        foreach (var id in Enum.GetValues<ScreenId>())
            Assert.Equal(1, items.Count(i => i.Screen == id));
    }

    [Fact]
    public void Sections_FiveInOrder()
    {
        Assert.Equal(
            [NavSectionId.Home, NavSectionId.Routes, NavSectionId.Connections, NavSectionId.Diagnostics, NavSectionId.Settings],
            ScreenSections.All.Select(s => s.Id));
    }

    [Theory]
    [InlineData(ScreenId.Dashboard, NavSectionId.Home)]
    [InlineData(ScreenId.Session, NavSectionId.Home)]
    [InlineData(ScreenId.Profiles, NavSectionId.Routes)]
    [InlineData(ScreenId.Automation, NavSectionId.Routes)]
    [InlineData(ScreenId.Catalog, NavSectionId.Routes)]
    [InlineData(ScreenId.VpnNodes, NavSectionId.Connections)]
    [InlineData(ScreenId.Modules, NavSectionId.Connections)]
    [InlineData(ScreenId.Components, NavSectionId.Connections)]
    [InlineData(ScreenId.Checks, NavSectionId.Diagnostics)]
    [InlineData(ScreenId.Events, NavSectionId.Diagnostics)]
    [InlineData(ScreenId.Markers, NavSectionId.Diagnostics)]
    [InlineData(ScreenId.Tests, NavSectionId.Diagnostics)]
    [InlineData(ScreenId.Contract, NavSectionId.Diagnostics)]
    [InlineData(ScreenId.Settings, NavSectionId.Settings)]
    [InlineData(ScreenId.Network, NavSectionId.Settings)]
    [InlineData(ScreenId.Updates, NavSectionId.Settings)]
    [InlineData(ScreenId.Transfer, NavSectionId.Settings)]
    [InlineData(ScreenId.About, NavSectionId.Settings)]
    public void SectionOf_MapsEveryScreen(ScreenId id, NavSectionId section) =>
        Assert.Equal(section, ScreenSections.SectionOf(id)?.Id);

    [Theory]
    [InlineData(NavSectionId.Home, ScreenId.Dashboard)]
    [InlineData(NavSectionId.Routes, ScreenId.Profiles)]
    [InlineData(NavSectionId.Connections, ScreenId.VpnNodes)]
    [InlineData(NavSectionId.Diagnostics, ScreenId.Checks)]
    [InlineData(NavSectionId.Settings, ScreenId.Settings)]
    public void MainScreen_IsFirstItem(NavSectionId section, ScreenId expected) =>
        Assert.Equal(expected, ScreenSections.MainScreen(section));

    [Fact]
    public void ResolveSectionScreen_ReturnsLastInSection_OrMain()
    {
        // Последний выбранный в разделе запоминается (возврат к последнему).
        Assert.Equal(ScreenId.Network, ScreenSections.ResolveSectionScreen(NavSectionId.Settings, ScreenId.Network));
        // Экран из другого раздела — возврат к основному.
        Assert.Equal(ScreenId.Profiles, ScreenSections.ResolveSectionScreen(NavSectionId.Routes, ScreenId.Checks));
        Assert.Equal(ScreenId.Dashboard, ScreenSections.ResolveSectionScreen(NavSectionId.Home, null));
    }

    // --- адаптивность ---

    [Theory]
    [InlineData(1150, NavMode.Full)]
    [InlineData(1400, NavMode.Full)]
    [InlineData(1149, NavMode.Overlay)]
    [InlineData(900, NavMode.Overlay)]
    [InlineData(899, NavMode.Collapsed)]
    [InlineData(760, NavMode.Collapsed)]
    public void ModeForWidth_Thresholds(double width, NavMode expected) =>
        Assert.Equal(expected, ShellLayout.ModeForWidth(width));

    [Fact]
    public void ClampToWorkArea_NeverExceedsArea()
    {
        Assert.Equal((1920, 1040), ShellLayout.ClampToWorkArea(2560, 1440, 1920, 1040));
        Assert.Equal((1000, 680), ShellLayout.ClampToWorkArea(1000, 680, 1920, 1040));
        Assert.Equal((760, 480), ShellLayout.ClampToWorkArea(760, 480, 760, 480));
    }

    [Fact]
    public void ResolveEsc_Priority()
    {
        // Сначала закрывается раскрытая навигация, затем карточка, затем выбор.
        Assert.Equal(EscOutcome.CloseNav, ShellLayout.ResolveEsc(true, true, true));
        Assert.Equal(EscOutcome.CloseCard, ShellLayout.ResolveEsc(false, true, true));
        Assert.Equal(EscOutcome.Deselect, ShellLayout.ResolveEsc(false, false, true));
        Assert.Null(ShellLayout.ResolveEsc(false, false, false));
    }

    // --- Esc/горячие клавиши и фокус ---

    [Fact]
    public void IsTextInput_FieldsOnly()
    {
        // WPF-контролы создаются в STA-потоке (xunit по умолчанию MTA).
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert.True(MainWindow.IsTextInput(new TextBox()));
                Assert.True(MainWindow.IsTextInput(new PasswordBox()));
                Assert.True(MainWindow.IsTextInput(new ComboBox { IsEditable = true }));
                Assert.False(MainWindow.IsTextInput(new ComboBox()));
                Assert.False(MainWindow.IsTextInput(new Button()));
                Assert.False(MainWindow.IsTextInput(null));
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            Assert.Fail(error.ToString());
    }

    [Fact]
    public void ParseScreenNumber_UnchangedWithModifiers()
    {
        Assert.Equal(3, MainWindow.ParseScreenNumber(ModifierKeys.Control, Key.D3));
        Assert.Equal(12, MainWindow.ParseScreenNumber(ModifierKeys.Alt, Key.OemPlus));
        Assert.Null(MainWindow.ParseScreenNumber(ModifierKeys.None, Key.D3));
    }

    // --- карта представлений ---

    [Fact]
    public void ViewMap_CoversAllScreens_DashboardAndSessionAreViews()
    {
        foreach (var id in Enum.GetValues<ScreenId>())
        {
            var type = ScreenTemplateSelector.ViewTypeFor(id);
            if (id == ScreenId.Dashboard)
                Assert.Equal(typeof(DashboardView), type);
            else if (id == ScreenId.Session)
                Assert.Equal(typeof(SessionView), type);
            else
                Assert.Null(type); // остальные 16 — инлайн-шаблон (этап 2б)
        }
        // Views существуют в сборке App.
        Assert.NotNull(typeof(DashboardView).Assembly.GetType("BypassTray.App.Views.DashboardView"));
        Assert.NotNull(typeof(SessionView).Assembly.GetType("BypassTray.App.Views.SessionView"));
    }

    [Fact]
    public void SelectTemplate_OtherScreensUseLegacyTemplate()
    {
        var legacy = new DataTemplate();
        var selector = new ScreenTemplateSelector { LegacyTemplate = legacy };
        var screen = ScreenCatalog.ById(ScreenId.Profiles);
        Assert.Same(legacy, selector.SelectTemplate(screen, null!));
    }
}