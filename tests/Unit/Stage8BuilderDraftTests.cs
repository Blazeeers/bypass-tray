using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P1-5: конструктор главной работает с копией раздела — переключение вида, применение
/// готового вида, копия/переименование/удаление/сброс не трогают настройки приложения до
/// «Готово»; «Готово» применяет копию атомарно, ошибка записи — окно остаётся открытым
/// с текстом ошибки и повтором; «Отмена» не меняет ничего; при открытом окне конструктор один.
/// </summary>
public class Stage8BuilderDraftTests
{
    private static FakeGateway ScriptedGateway()
    {
        var gateway = new FakeGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject()),
            "state.get" => Task.FromResult<JsonNode?>(new JsonObject { ["data"] = new JsonObject() }),
            "quality.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        return gateway;
    }

    private static MainViewModel NewVm(FakeGateway gateway, ClientSettings? settings = null) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: settings);

    private static ClientSettings SettingsWithLayout()
    {
        var settings = new ClientSettings();
        var layout = new DashboardLayoutDef { Id = "l1", Name = "Мой вид" };
        layout.Items.Add(new DashboardItemDef { InstanceId = "i1", Kind = "graph", Span = "full" });
        settings.Dashboard.Layouts = [layout];
        settings.Dashboard.ActiveLayoutId = "l1";
        settings.Dashboard.SchemaVersion = DashboardMigrator.CurrentSchemaVersion;
        return settings;
    }

    [Fact]
    public void Builder_ViewSwitchAndApplyPreset_DoNotTouchSettings_UntilDone()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var saved = 0;
        vm.SettingsChanged += () => saved++;
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);

        builder.SelectedViewId = DashboardPresets.DiagnosticsId;
        builder.SwitchToSelectedViewCommand.Execute(null); // готовый вид — черновик заменяется пресетом
        Assert.True(builder.IsDirty);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));
        Assert.Equal(0, saved);

        builder.ApplyPresetCommand.Execute(null); // заменить активный вид готовым
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));
        Assert.Equal(0, saved);

        builder.Done();
        Assert.Equal(1, saved);
        var section = settings.Dashboard;
        Assert.NotNull(section.Layouts);
        Assert.Equal(2, section.Layouts!.Count); // l1 + материализованный «Диагностика»
        var active = section.Layouts.Single(l => l.Id == section.ActiveLayoutId);
        Assert.Equal("Диагностика", active.Name);
        Assert.Equal(["graph", "nodes", DashboardKindCatalog.ModulesKind, "events"], active.Items.Select(i => i.Kind));
        Assert.Equal(vm.ActiveLayoutId, section.ActiveLayoutId);
        Assert.Equal(["graph", "nodes", DashboardKindCatalog.ModulesKind, "events"], vm.DashboardTiles.Select(t => t.Kind));
    }

    [Fact]
    public void Builder_ViewOperations_DoNotTouchSettings_CancelKeepsEverything()
    {
        var settings = SettingsWithLayout();
        settings.Dashboard.Layouts!.Add(new DashboardLayoutDef { Id = "l2", Name = "Второй" });
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var saved = 0;
        vm.SettingsChanged += () => saved++;
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);

        builder.LayoutNameText = "Копия";
        builder.CopyActiveLayoutCommand.Execute(null);
        builder.LayoutNameText = "Новое имя";
        builder.RenameActiveLayoutCommand.Execute(null);
        builder.SelectedPresetId = DashboardPresets.ProfilesId;
        builder.LayoutNameText = "Свой набор";
        builder.SavePresetAsCommand.Execute(null);
        builder.ResetActiveLayoutCommand.Execute(null);
        builder.DeleteActiveLayoutCommand.Execute(null);

        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard));
        Assert.Equal(0, saved);
        // Список видов строится из копии: переименованный/скопированный видны до «Готово»
        Assert.Contains(builder.Views, v => v.Name == "Новое имя");
        Assert.DoesNotContain(builder.Views, v => v.Name == "Свой набор"); // удалён вместе с активным
        Assert.Equal("l1", builder.SelectedViewId); // активный после удаления — первый оставшийся

        builder.Cancel();
        Assert.True(builder.ClosingConfirmed);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // настройки ровно как были
        Assert.Equal(0, saved); // дашборд не перестраивался, SettingsChanged не вызывался
    }

    [Fact]
    public void Builder_Done_AppliesAllCopyChangesAtOnce()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var saved = 0;
        var closed = 0;
        vm.SettingsChanged += () => saved++;
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.CloseRequested += () => closed++;

        builder.LayoutNameText = "Новое имя";
        builder.RenameActiveLayoutCommand.Execute(null); // l1 → «Новое имя»
        builder.AddKind("events"); // плитка в l1
        builder.SelectedPresetId = DashboardPresets.ProfilesId;
        builder.LayoutNameText = "Мои профили";
        builder.SavePresetAsCommand.Execute(null); // новый вид, становится активным

        builder.Done();
        Assert.Equal(1, saved);
        Assert.Equal(1, closed); // окно закрылось
        var section = settings.Dashboard;
        Assert.Equal(2, section.Layouts!.Count);
        var renamed = section.Layouts.Single(l => l.Id == "l1");
        Assert.Equal("Новое имя", renamed.Name);
        Assert.Equal(["graph", "events"], renamed.Items.Select(i => i.Kind)); // правка не потеряна при переключении вида
        var active = section.Layouts.Single(l => l.Id == section.ActiveLayoutId);
        Assert.Equal("Мои профили", active.Name);
        Assert.Equal([DashboardKindCatalog.ProfilesKind, "graph", "readiness"], active.Items.Select(i => i.Kind));
    }

    [Fact]
    public void Builder_IsDirty_TracksCopy_UndoRestores_DoneWithoutChangesJustCloses()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var saved = 0;
        var closed = 0;
        vm.SettingsChanged += () => saved++;
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.CloseRequested += () => closed++;

        Assert.False(builder.IsDirty);
        builder.AddKind("events");
        Assert.True(builder.IsDirty);
        builder.Undo();
        Assert.False(builder.IsDirty); // возврат к снимку — снова «чисто»

        builder.Done();
        Assert.Equal(0, saved); // без изменений — применение не вызывается
        Assert.Equal(1, closed);
        Assert.True(builder.ClosingConfirmed);
    }

    [Fact]
    public void Builder_Done_SaveError_KeepsWindowOpen_RetryApplies()
    {
        var settings = SettingsWithLayout();
        var vm = NewVm(ScriptedGateway(), settings);
        var before = JsonSerializer.Serialize(settings.Dashboard);
        var closed = 0;
        var failSave = true;
        vm.SettingsChanged += () => { if (failSave) throw new IOException("диск полон"); };
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft);
        builder.CloseRequested += () => closed++;

        builder.AddKind("events");
        builder.Done();
        Assert.Equal(0, closed); // окно НЕ закрылось
        Assert.False(builder.ClosingConfirmed);
        Assert.Equal(before, JsonSerializer.Serialize(settings.Dashboard)); // секция не изменилась (откат)
        Assert.True(builder.IsDirty); // черновик цел
        Assert.NotEmpty(builder.ErrorText);

        failSave = false;
        builder.Done(); // повтор после устранения ошибки
        Assert.Equal(1, closed);
        Assert.True(builder.ClosingConfirmed);
        var section = settings.Dashboard;
        Assert.Equal(["graph", "events"], section.Layouts!.Single().Items.Select(i => i.Kind));
        Assert.Equal("l1", section.ActiveLayoutId);
    }

    [Fact]
    public void OpenDashboardBuilder_ReusesOpenBuilder_DraftNotReset()
    {
        var vm = NewVm(ScriptedGateway());
        var raised = 0;
        vm.OpenDashboardBuilderRequested += () => raised++;
        vm.OpenDashboardBuilderCommand.Execute(null);
        var first = vm.DashboardBuilder;
        Assert.NotNull(first);
        first!.AddKind("events");

        vm.OpenDashboardBuilderCommand.Execute(null); // повторный запрос при открытом конструкторе
        Assert.Same(first, vm.DashboardBuilder);
        Assert.True(first.IsDirty); // черновик не сброшен
        Assert.Equal(2, raised); // событие поднялось снова — App активирует окно

        vm.ResetDashboardBuilder(); // окно закрыто
        vm.OpenDashboardBuilderCommand.Execute(null);
        Assert.NotSame(first, vm.DashboardBuilder);
        Assert.False(vm.DashboardBuilder!.IsDirty);
        Assert.Equal(3, raised);
    }
}