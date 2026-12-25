using BypassTray.Diagnostics.Masking;
using Xunit;

namespace BypassTray.Unit;

public class ErrorMaskerTests
{
    [Fact]
    public void WindowsPath_IsMasked()
    {
        var result = ErrorMasker.Mask(@"Не удалось открыть C:\Users\test\config.json");
        Assert.DoesNotContain(@"C:\Users", result);
        Assert.Contains("[путь]", result);
    }

    [Fact]
    public void Domain_IsMasked()
    {
        var result = ErrorMasker.Mask("Соединение с example.com не установлено");
        Assert.DoesNotContain("example.com", result);
        Assert.Contains("[домен]", result);
    }

    [Fact]
    public void Token_IsMasked()
    {
        var result = ErrorMasker.Mask("Ошибка авторизации: token=abc123def456ghi789jkl012mno345");
        Assert.DoesNotContain("abc123def456", result);
        Assert.Contains("[секрет]", result);
    }

    [Fact]
    public void SafeText_IsPreserved()
    {
        const string text = "Сервис недоступен, повторите попытку";
        Assert.Equal(text, ErrorMasker.Mask(text));
    }

    [Fact]
    public void NullAndEmpty_AreSafe()
    {
        Assert.Equal(string.Empty, ErrorMasker.Mask(null));
        Assert.Equal(string.Empty, ErrorMasker.Mask(""));
    }
}