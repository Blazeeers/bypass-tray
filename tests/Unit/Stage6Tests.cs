using System.Text.Json.Nodes;
using BypassTray.App.ViewModels;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Components;
using BypassTray.Application.Graph;
using BypassTray.Application.Navigation;
using BypassTray.Application.Onboarding;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 6 (финальная проверка Windows): статус-подпись карточки компонента согласована
/// с фактом «файлы» (до поиска — «нет данных», а не «не найден»); подписки поставщика
/// графа не растут при циклах «главная → настройки → трей»; опрос последователен
/// (один запрос в полёте, включая немедленное обновление при восстановлении видимости).
/// </summary>
public class Stage6Tests
{
    // ================= Карточка компонента: подпись согласована с фактом =================

    private static WizardComponentRow Row(bool found, bool installed = false) => new(
        ComponentCatalog.Xray, "Xray", found,
        found ? @"C:\app\xray.exe" : null, "PATH", null,
        false, true, installed);

    private static ComponentFacts Facts(bool found, bool searchPerformed) => new(
        ComponentFactsBuilder.BuildFiles(found, searchPerformed, found ? @"C:\app\xray.exe" : null, "PATH"),
        ComponentFactsBuilder.BuildProcess(null, false),
        ComponentFact.NoData("проверка доступности не выполнялась"));

    [Fact]
    public void ComponentCard_BeforeSearch_StateTextMatchesNoDataFact()
    {
        // До поиска факт «файлы» — «нет данных»; статус-подпись не говорит «не найден»
        // (расхождение этапа 5: легаси-подпись row.StateText противоречила факту).
        var card = MainViewModel.ComponentCardView.FromRow(Row(found: false), Facts(found: false, searchPerformed: false));
        Assert.Equal(FactState.NoData, card.Facts.Files.State);
        Assert.Equal("нет данных", card.StateText);
        Assert.Equal("Info", card.StateKind); // нейтральный: нет ни «да», ни «нет»
        Assert.Contains("поиск компонентов не выполнялся", card.DetailText);
    }

    [Fact]
    public void ComponentCard_AfterSearch_FoundInstalledMissing()
    {
        var found = MainViewModel.ComponentCardView.FromRow(Row(found: true), Facts(found: true, searchPerformed: true));
        Assert.Equal("найден", found.StateText);
        Assert.Equal("Warn", found.StateKind); // найден, но не установлен

        var installed = MainViewModel.ComponentCardView.FromRow(Row(found: true, installed: true), Facts(found: true, searchPerformed: true));
        Assert.Equal("установлен", installed.StateText);
        Assert.Equal("Ok", installed.StateKind);

        var missing = MainViewModel.ComponentCardView.FromRow(Row(found: false), Facts(found: false, searchPerformed: true));
        Assert.Equal("не найден", missing.StateText);
        Assert.Equal("Error", missing.StateKind);
        Assert.DoesNotContain("поиск компонентов не выполнялся", missing.DetailText);
    }

    // ================= Поставщик графа: подписки и опрос при циклах видимости =================

    private static JsonObject Connections() =>
        new()
        {
            ["connections"] = new JsonArray(
                (JsonNode)new JsonObject
                {
                    ["flow_id"] = "f1", ["target"] = "masked.example", ["port"] = 443,
                    ["protocol"] = "tcp", ["upstream"] = "direct", ["rx_bytes"] = 100,
                    ["tx_bytes"] = 50, ["age_ms"] = 1000, ["first_reply"] = true,
                }),
            ["next_cursor"] = "",
        };

    private static FakeGateway ScriptedGateway()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "connections.list" => Task.FromResult<JsonNode?>(Connections()),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject()),
            "state.get" => Task.FromResult<JsonNode?>(new JsonObject { ["data"] = new JsonObject() }),
            "quality.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        return gateway;
    }

    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    [Fact]
    public void GraphProvider_Subscriptions_StableAcrossTenVisibilityCycles()
    {
        // Десять циклов «виден → скрыт»: подписка на события ядра одна (конструктор),
        // отписок нет — счётчики не растут.
        var gateway = new FakeGateway();
        var provider = new GraphProvider(gateway, new SystemClock());
        for (var i = 0; i < 10; i++)
        {
            provider.SetVisible(true);
            provider.SetVisible(false);
        }
        Assert.Equal(1, gateway.CoreEventReceivedAdds);
        Assert.Equal(0, gateway.CoreEventReceivedRemoves);
    }

    [Fact]
    public void Vm_TenCycles_GraphSettingsTray_ProviderStableVisibilityGated()
    {
        // Живой цикл этапа 6: открыть граф (главная) → настройки → свернуть в трей, ×10.
        // Поставщик графа не пересоздаётся (подписки не растут), видимость опроса
        // включается окном и выключается трейом.
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway);
        var provider = vm.TestGraphProvider;
        for (var i = 0; i < 10; i++)
        {
            vm.IsWindowVisible = true;
            vm.Navigate(ScreenCatalog.ById(ScreenId.Dashboard)); // граф виден (вид «Простой»)
            Assert.True(vm.TestGraphProvider.IsVisible);
            vm.Navigate(ScreenCatalog.ById(ScreenId.Settings));
            vm.IsWindowVisible = false; // свернуть в трей
            Assert.False(vm.TestGraphProvider.IsVisible);
        }
        Assert.Same(provider, vm.TestGraphProvider); // один поставщик на окно
        // Две подписки на окно (журнал событий VM + GraphProvider), обе — в конструкторах;
        // за 10 циклов счётчик не растёт.
        Assert.Equal(2, gateway.CoreEventReceivedAdds);
        Assert.Equal(0, gateway.CoreEventReceivedRemoves);
    }

    [Fact]
    public void ProfileName_LengthCheckedInUtf8Bytes()
    {
        // Живая проверка этапа 6: имя из 87 кириллических символов клиент пропускал,
        // а ядро отклоняло (INVALID_PARAMS: лимит 128 БАЙТ). Проверка по байтам UTF-8.
        var vm = NewVm(ScriptedGateway());
        vm.NewProfileName = new string('я', 65); // 130 байт > 128
        vm.CreateProfileCommand.Execute(null);
        Assert.Contains("128 байтов", vm.ActionErrorText);
        Assert.False(vm.HasUnsavedChanges);

        vm.NewProfileName = new string('я', 64); // 128 байт — граница
        vm.CreateProfileCommand.Execute(null);
        Assert.Equal(string.Empty, vm.ActionErrorText);
        Assert.True(vm.HasUnsavedChanges); // черновик создан
    }

    [Fact]
    public void RailRadioButtons_HaveAutomationName()
    {
        // Живая проверка этапа 6: RadioButton рейла имеет составной контент (иконка + заголовок),
        // и UIA Name был пуст — экранный диктор не называл пункты навигации.
        // Исправление: AutomationProperties.Name="{Binding Title}" (MainWindow.xaml).
        var source = File.ReadAllText(FindRepoFile(@"src\App\MainWindow.xaml"));
        var radio = source.IndexOf("<RadioButton GroupName=\"Nav\"", StringComparison.Ordinal);
        Assert.True(radio >= 0, "RadioButton рейла не найден в MainWindow.xaml");
        var end = source.IndexOf('>', radio);
        var tag = source[radio..end];
        Assert.Contains("AutomationProperties.Name=\"{Binding Title}\"", tag);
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

    [Fact]
    public async Task GraphProvider_VisibleLoop_NoParallelPollingWithImmediateRefresh()
    {
        // Восстановление видимости запускает немедленное обновление; тик цикла опроса
        // (≥2 с) в полёте первого обновления отбрасывается воротами Interlocked —
        // один запрос в полёте, параллельного опроса нет.
        var gateway = ScriptedGateway();
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var inner = gateway.InvokeHandler!;
        gateway.InvokeHandler = async (method, parameters) =>
        {
            if (method == "connections.list")
            {
                started.SetResult();
                await release.Task;
            }
            return await inner(method, parameters);
        };

        var provider = new GraphProvider(gateway, new SystemClock());
        provider.SetVisible(true); // немедленное обновление (данные устарели) + запуск цикла
        await started.Task;
        await Task.Delay(TimeSpan.FromMilliseconds(2600)); // тик цикла (интервал ≥2 с) в полёте первого обновления
        release.SetResult();
        await Task.Delay(300);
        provider.SetVisible(false);

        // Первый запрос не отброшен (выполнен), тик в его полёте не добавил второй запрос.
        Assert.Equal(1, gateway.InvokeCount("connections.list"));
    }
}