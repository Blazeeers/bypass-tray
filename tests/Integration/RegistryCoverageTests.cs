using System.Text.Json;
using BypassTray.Application.Contract;
using Xunit;

namespace BypassTray.Integration;

/// <summary>
/// Сверка каталога приложения с реальным реестром ядра на этой машине.
/// Если каталог ядра недоступен, тест не считается упавшим (проверка откладывает отчёт SyncContract).
/// </summary>
public class RegistryCoverageTests
{
    private const string CoreDir = @"C:\Users\Egor Egorov\bypass-manager-deepseek";

    [Fact]
    public void Catalog_CoversEveryRegistryMethod()
    {
        var registryPath = Path.Combine(CoreDir, @"contracts\ipc\v1\registry.json");
        if (!File.Exists(registryPath)) return;

        using var doc = JsonDocument.Parse(File.ReadAllText(registryPath));
        var registryMethods = doc.RootElement.GetProperty("methods").EnumerateObject()
            .Select(p => p.Name).ToHashSet();

        var planned = ContractCatalog.Planned.Select(m => m.Name).ToHashSet();
        Assert.Empty(registryMethods.Except(planned));
        Assert.Empty(planned.Except(registryMethods));
    }
}