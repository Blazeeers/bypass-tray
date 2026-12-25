using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 15e: регресс «только чтение» после подключения к ядру. Причина — DrawEdge задавал
/// DashStyle замороженному Pen (Freeze до записи): WPF бросал InvalidOperationException
/// («не удалось задать свойство объекта ... только чтение») на каждом кадре отрисовки связей.
/// Гарантия: в DrawEdge запись в Pen идёт до Freeze, после Freeze — только чтение.
/// Поведенческий тест отрисовки невозможен без окна/рендер-поверхности (DrawingContext
/// вне окна не создаётся), поэтому воспроизводимая проверка живая: демон test01 + F2 +
/// отсутствие необработанных ошибок (см. PROGRESS.md, этап 15e).
/// </summary>
public class Stage15eTests
{
    [Fact]
    public void DrawEdge_Source_PenWritesBeforeFreeze()
    {
        var source = File.ReadAllText(FindRepoFile(@"src\App\GraphView\GraphCanvas.cs"));
        var body = MethodBody(source, "private void DrawEdge");

        var freeze = body.IndexOf("pen.Freeze()", StringComparison.Ordinal);
        Assert.True(freeze >= 0, "в DrawEdge нет pen.Freeze() — тест устарел, обнови выборку");

        var dash = body.IndexOf("pen.DashStyle", StringComparison.Ordinal);
        Assert.True(dash < freeze,
            "DashStyle задаётся после Freeze: замороженный Pen только чтение (регресс этапа 15e)");

        var afterFreeze = body[freeze..];
        Assert.False(System.Text.RegularExpressions.Regex.IsMatch(afterFreeze, @"pen\.\w+\s*=[^=]"),
            "после pen.Freeze() есть запись в Pen — замороженный объект только чтение (регресс этапа 15e)");
    }

    /// <summary>Тело метода по сигнатуре: от первой «{» после сигнатуры до парной «}».</summary>
    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"в исходнике нет «{signature}» — тест устарел");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source[(open + 1)..i];
            }
        }
        Assert.Fail("не найдена закрывающая «}» метода");
        return string.Empty;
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