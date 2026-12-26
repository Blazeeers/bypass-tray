using System.Windows.Controls;
using BypassTray.App;
using BypassTray.Application.Navigation;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 2б: все 18 ScreenId отображаются на UserControl в src\App\Views\ (имя типа = ScreenId + "View"),
/// legacy-шаблон удалён из MainWindow.xaml, гистерезис узкого содержимого (ShellLayout.IsNarrowForWidth).
/// </summary>
public class Stage2bTests
{
    [Theory]
    [InlineData(ScreenId.Dashboard)]
    [InlineData(ScreenId.Session)]
    [InlineData(ScreenId.VpnNodes)]
    [InlineData(ScreenId.Profiles)]
    [InlineData(ScreenId.Automation)]
    [InlineData(ScreenId.Catalog)]
    [InlineData(ScreenId.Tests)]
    [InlineData(ScreenId.Events)]
    [InlineData(ScreenId.Markers)]
    [InlineData(ScreenId.Settings)]
    [InlineData(ScreenId.Components)]
    [InlineData(ScreenId.About)]
    [InlineData(ScreenId.Modules)]
    [InlineData(ScreenId.Checks)]
    [InlineData(ScreenId.Network)]
    [InlineData(ScreenId.Transfer)]
    [InlineData(ScreenId.Updates)]
    [InlineData(ScreenId.Contract)]
    public void ViewType_MatchesScreenId(ScreenId id)
    {
        var type = ScreenTemplateSelector.ViewTypeFor(id);
        Assert.NotNull(type);
        Assert.True(typeof(UserControl).IsAssignableFrom(type), $"{type!.Name} — не UserControl");
        Assert.Equal(id + "View", type!.Name);
        Assert.Equal("BypassTray.App.Views", type.Namespace);
    }

    [Fact]
    public void LegacyTemplate_Removed()
    {
        // Типа LegacyScreenTemplate в сборке App нет.
        Assert.Null(typeof(MainWindow).Assembly.GetType("BypassTray.App.LegacyScreenTemplate"));
        // MainWindow.xaml — только оболочка: legacy-шаблон не упоминается.
        var xaml = File.ReadAllText(FindRepoFile(@"src\App\MainWindow.xaml"));
        Assert.DoesNotContain("LegacyScreenTemplate", xaml);
    }

    [Theory]
    [InlineData(false, 899, true)]   // < 900 — узко
    [InlineData(false, 900, false)]
    [InlineData(false, 920, false)]
    [InlineData(true, 899, true)]    // гистерезис: в узком режиме остаётся
    [InlineData(true, 920, true)]    // выход только при ширине > 920
    [InlineData(true, 921, false)]
    public void IsNarrowForWidth_Hysteresis(bool currentlyNarrow, double width, bool expected) =>
        Assert.Equal(expected, ShellLayout.IsNarrowForWidth(currentlyNarrow, width));

    private static string FindRepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BypassTray.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var path = Path.Combine(dir!.FullName, relative);
        Assert.True(File.Exists(path), $"нет файла {path}");
        return path;
    }
}