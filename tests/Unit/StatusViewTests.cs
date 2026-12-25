using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

public class StatusViewTests
{
    [Theory]
    [InlineData(StatusKind.Ok, "✓")]
    [InlineData(StatusKind.Warn, "!")]
    [InlineData(StatusKind.Error, "✕")]
    [InlineData(StatusKind.Unknown, "?")]
    [InlineData(StatusKind.Off, "—")]
    public void Symbol_DuplicatesColor(StatusKind kind, string expectedSymbol)
    {
        var badge = new StatusView("Ядро", "значение", kind);
        Assert.Equal(expectedSymbol, badge.Symbol);
    }

    [Fact]
    public void Color_IsDistinctPerKind()
    {
        var colors = new[] { StatusKind.Ok, StatusKind.Warn, StatusKind.Error }
            .Select(k => new StatusView("Ядро", "х", k).Color)
            .ToList();
        Assert.Equal(3, colors.Distinct().Count());
        Assert.All(colors, c => Assert.Matches("^#[0-9A-Fa-f]{6}$", c));
    }

    [Fact]
    public void Display_ContainsNameSymbolAndValue()
    {
        var badge = new StatusView("Захват", "нет данных", StatusKind.Unknown);
        Assert.Equal("Захват: ? нет данных", badge.Display);
    }
}