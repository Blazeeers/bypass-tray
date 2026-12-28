using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Полоса ошибки в подвале окна: видимость только при наличии ошибки (HasError),
/// уведомление PropertyChanged(nameof(HasError)) при смене LastError,
/// в разметке — привязка Visibility к HasError вместо пустой строки с FallbackValue.
/// </summary>
public class ErrorStripTests
{
    [Fact]
    public void HasError_FalseInitially_TrueAfterError_WithNotification_FalseAfterClear()
    {
        var gateway = new FakeGateway();
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");
        Assert.False(vm.HasError);

        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        vm.ReportUnhandledError("тестовая ошибка");
        Assert.True(vm.HasError);
        Assert.Contains(nameof(MainViewModel.HasError), notified);

        // Снимок ядра без ошибки — LastError = null, полоса скрывается.
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.False(vm.HasError);
        Assert.Contains(nameof(MainViewModel.HasError), notified);
    }

    [Fact]
    public void ErrorStrip_Xaml_VisibilityBoundToHasError()
    {
        var xaml = File.ReadAllText(FindRepoFile(@"src\App\MainWindow.xaml"));
        var start = xaml.IndexOf("<!-- Низ:", StringComparison.Ordinal);
        Assert.True(start >= 0, "подвал не найден");
        var end = xaml.IndexOf("</Border>", start, StringComparison.Ordinal);
        Assert.True(end > start, "подвал не найден");
        var footer = xaml[start..end];

        // Значок ⚠, текст ошибки и кнопки обёрнуты в StackPanel с Visibility по HasError.
        Assert.Contains("Visibility=\"{Binding HasError, Converter={StaticResource BoolToVisibility}}\"", footer);
        var stackStart = footer.IndexOf("<StackPanel", StringComparison.Ordinal);
        var stackEnd = footer.IndexOf("</StackPanel>", stackStart, StringComparison.Ordinal);
        Assert.True(stackStart >= 0 && stackEnd > stackStart, "StackPanel с Visibility не найден");
        var inside = footer[stackStart..stackEnd];
        Assert.Contains("&#x26A0;", inside);
        Assert.Contains("Копировать", inside);
        Assert.Contains("Открыть объект", inside);

        // Пустая полоса с FallbackValue не должна вернуться; «Обновлено» — вне StackPanel, видно всегда.
        Assert.DoesNotContain("FallbackValue", footer);
        Assert.Contains("Обновлено", footer[(stackEnd + "</StackPanel>".Length)..]);
    }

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