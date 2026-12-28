using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Navigation;
using BypassTray.Application.Scenarios;
using BypassTray.Application.Settings;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 3А: конструктор главной. Миграция Enabled/Order → «Моя главная» (пустой Enabled — все восемь),
/// сохранённый пустой массив vs отсутствие настройки, резервная копия и повреждённый файл, неизвестные
/// типы без потери параметров, пресеты, удаление последнего/сброс выбранного/копия/переименование,
/// допустимые размеры и повторы, каталог действий (CanExecute, опасное — с подтверждением),
/// плитки профиля («Активен»/«Профиль недоступен»/незагруженный список), двойная запись,
/// отложенное применение при отключённом ядре, смена вида без сетевых команд.
/// </summary>
public class Stage3aTests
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

    /// <summary>settings.get с профилями: routing_profiles + routing_active.</summary>
    private static JsonObject ProfilesSettings(string active, params (string Id, string Name)[] profiles)
    {
        var obj = new JsonObject
        {
            ["routing_active"] = active,
            ["routing_profiles"] = new JsonObject(),
        };
        var profilesObj = (JsonObject)obj["routing_profiles"]!;
        foreach (var (id, name) in profiles)
            profilesObj[id] = new JsonObject { ["name"] = name, ["rules"] = new JsonArray() };
        return new JsonObject { ["settings"] = obj, ["config_rev"] = 1 };
    }

    // ================= Миграция Enabled/Order =================

    [Fact]
    public void Migrate_LegacyEnabledOrder_ExpandsToMyHome_WithActualVisibilityAndOrder()
    {
        var section = new DashboardSection();
        section.Enabled.AddRange(["events", "status"]);
        section.Order.AddRange(["events", "status"]);
        DashboardMigrator.Migrate(section);

        Assert.NotNull(section.Layouts);
        Assert.Single(section.Layouts!);
        var layout = section.Layouts![0];
        Assert.Equal(DashboardMigrator.MyHomeLayoutId, layout.Id);
        Assert.Equal("Моя главная", layout.Name);
        // Фактическая видимость и порядок прежнего Resolve: только включённые, в порядке Order.
        Assert.Equal(["events", "status"], layout.Items.Select(i => i.Kind));
        Assert.All(layout.Items, i => Assert.True(i.Visible));
        Assert.Equal(DashboardMigrator.MyHomeLayoutId, section.ActiveLayoutId);
        Assert.Equal(DashboardMigrator.CurrentSchemaVersion, section.SchemaVersion);
    }

    [Fact]
    public void Migrate_EmptyEnabled_MeansAllEight_NewTypesNotAdded()
    {
        var section = new DashboardSection(); // Enabled/Order пусты — старая семантика: все восемь
        DashboardMigrator.Migrate(section);
        var kinds = section.Layouts!.Single().Items.Select(i => i.Kind).ToList();
        Assert.Equal(DashboardLayout.Catalog.Select(w => w.Id), kinds);
        // Новые типы (profile/action/…) при миграции не добавляются молча.
        Assert.DoesNotContain(DashboardKindCatalog.ProfileKind, kinds);
        Assert.DoesNotContain(DashboardKindCatalog.ModulesKind, kinds);
    }

    [Fact]
    public void Migrate_Idempotent_ExistingLayoutsUntouched()
    {
        var section = new DashboardSection();
        DashboardMigrator.Migrate(section);
        var first = section.Layouts!;
        DashboardMigrator.Migrate(section);
        Assert.Same(first, section.Layouts);
        Assert.Single(section.Layouts!);
    }

    [Fact]
    public void Layouts_SavedEmptyArray_DiffersFromAbsent()
    {
        // Сохранённый пустой массив — настройка есть: миграция не нужна, активный вид пуст (шапка + ссылка).
        var saved = new DashboardSection { Layouts = [] };
        Assert.False(DashboardMigrator.NeedsMigration(saved));
        var emptyView = DashboardLayoutOps.ResolveActive(saved);
        Assert.Empty(emptyView.Items);

        // Настройка отсутствует — «Простой» (новая установка), миграция для существующего файла.
        var absent = new DashboardSection();
        Assert.True(DashboardMigrator.NeedsMigration(absent));
        Assert.Equal(DashboardPresets.SimpleId, DashboardLayoutOps.ResolveActive(absent).Id);
    }

    [Fact]
    public void Store_BackupBeforeMigration_PreservesOldFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTray3a", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new JsonClientSettingsStore(dir);
            var legacy = new ClientSettings();
            legacy.Dashboard.Enabled.AddRange(["status", "graph"]);
            legacy.Dashboard.Order.AddRange(["graph", "status"]);
            store.Save(legacy);
            var oldBytes = File.ReadAllBytes(store.FilePath);

            // Сценарий App: загрузка → резервная копия → миграция → запись.
            var loaded = store.Load();
            Assert.True(DashboardMigrator.NeedsMigration(loaded.Dashboard));
            var backup = store.Backup(".pre-layouts.bak");
            Assert.NotNull(backup);
            DashboardMigrator.Migrate(loaded.Dashboard);
            store.Save(loaded);

            Assert.Equal(oldBytes, File.ReadAllBytes(backup!)); // копия — прежний файл
            var reloaded = store.Load();
            Assert.NotNull(reloaded.Dashboard.Layouts);
            Assert.Equal(["graph", "status"], reloaded.Dashboard.Layouts!.Single().Items.Select(i => i.Kind));
            Assert.Equal(DashboardMigrator.MyHomeLayoutId, reloaded.Dashboard.ActiveLayoutId);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Store_CorruptedFile_NotOverwrittenSilently()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTray3a", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new JsonClientSettingsStore(dir);
            File.WriteAllText(store.FilePath, "{ повреждённый json");
            var loaded = store.Load();
            Assert.True(store.LastLoadCorrupted);
            Assert.Equal(1000, loaded.WindowWidth); // запуск с настройками по умолчанию

            store.Save(new ClientSettings());
            Assert.True(File.Exists(store.FilePath + ".corrupt"));
            Assert.Equal("{ повреждённый json", File.ReadAllText(store.FilePath + ".corrupt"));
            var reloaded = store.Load(); // следующий запуск читает валидный файл
            Assert.False(store.LastLoadCorrupted);
            Assert.Equal(1000, reloaded.WindowWidth);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Store_LegacyDashboardPresent_DistinguishesExistingInstall()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTray3a", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new JsonClientSettingsStore(dir);
            // Новый файл без секции Dashboard — новая установка: миграцию не запускаем («Простой»).
            File.WriteAllText(store.FilePath, "{\"WindowWidth\": 1100}");
            var fresh = store.Load();
            Assert.Equal(1100, fresh.WindowWidth);
            Assert.False(store.LegacyDashboardPresent);
            Assert.True(DashboardMigrator.NeedsMigration(fresh.Dashboard));

            // Файл старого клиента (секция Dashboard есть) — существующая установка: миграция.
            var legacy = new ClientSettings();
            legacy.Dashboard.Enabled.Add("status");
            store.Save(legacy);
            var reloaded = store.Load();
            Assert.True(store.LegacyDashboardPresent);
            Assert.True(DashboardMigrator.NeedsMigration(reloaded.Dashboard));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Store_UnknownKindAndOptions_SurviveRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTray3a", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new JsonClientSettingsStore(dir);
            var settings = new ClientSettings();
            var layout = new DashboardLayoutDef { Id = "l1", Name = "Вид" };
            layout.Items.Add(new DashboardItemDef
            {
                InstanceId = "i1",
                Kind = "future_widget", // неизвестный тип — сохраняется как есть
                Span = "half",
                Visible = true,
                Options = new JsonObject { ["custom"] = "значение", ["count"] = 3 },
            });
            settings.Dashboard.Layouts = [layout];
            settings.Dashboard.ActiveLayoutId = "l1";
            settings.Dashboard.SchemaVersion = DashboardMigrator.CurrentSchemaVersion;
            store.Save(settings);

            var reloaded = store.Load();
            var item = reloaded.Dashboard.Layouts!.Single().Items.Single();
            Assert.Equal("future_widget", item.Kind);
            Assert.Equal("half", item.Span);
            Assert.Equal("значение", DashboardOptions.GetString(item, "custom"));
            Assert.Equal(3, item.Options["count"]!.GetValue<int>());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    // ================= Пресеты и операции с видами =================

    [Fact]
    public void Presets_FourViews_Contents()
    {
        Assert.Equal(4, DashboardPresets.All.Count);
        Assert.Empty(DashboardPresets.Get(DashboardPresets.MinimumId).Items); // Минимум: только шапка
        Assert.Equal(["graph"], DashboardPresets.Get(DashboardPresets.SimpleId).Items.Select(i => i.Kind));
        Assert.Equal(
            [DashboardKindCatalog.ProfilesKind, "graph", "readiness"],
            DashboardPresets.Get(DashboardPresets.ProfilesId).Items.Select(i => i.Kind));
        Assert.Equal(
            ["graph", "nodes", DashboardKindCatalog.ModulesKind, "events"],
            DashboardPresets.Get(DashboardPresets.DiagnosticsId).Items.Select(i => i.Kind));
    }

    [Fact]
    public void DeleteLastLayout_ReturnsSimple()
    {
        var section = new DashboardSection { Layouts = [new() { Id = "a", Name = "A" }] };
        section.ActiveLayoutId = "a";
        DashboardLayoutOps.DeleteLayout(section, "a");
        Assert.Empty(section.Layouts!);
        Assert.Equal(DashboardPresets.SimpleId, section.ActiveLayoutId); // удаление последнего — «Простой»
        Assert.Equal(DashboardPresets.SimpleId, DashboardLayoutOps.ResolveActive(section).Id);
    }

    [Fact]
    public void ResetLayout_TouchesOnlySelected()
    {
        var section = new DashboardSection();
        var a = new DashboardLayoutDef { Id = "a", Name = "A" };
        var b = new DashboardLayoutDef { Id = "b", Name = "B" };
        a.Items.Add(new DashboardItemDef { InstanceId = "ia", Kind = "graph", Span = "full" });
        b.Items.Add(new DashboardItemDef { InstanceId = "ib", Kind = "events", Span = "full" });
        section.Layouts = [a, b];
        section.ActiveLayoutId = "a";

        DashboardLayoutOps.ResetLayout(section, "a");
        Assert.Empty(a.Items); // сброс — только выбранный вид
        Assert.Single(b.Items);
        Assert.Equal("ib", b.Items[0].InstanceId);
    }

    [Fact]
    public void CopyAndRenameLayout_KeepIdAndItemsSeparate()
    {
        var section = new DashboardSection();
        var source = new DashboardLayoutDef { Id = "src", Name = "Исходный" };
        source.Items.Add(new DashboardItemDef { InstanceId = "i1", Kind = "graph", Span = "full" });
        section.Layouts = [source];

        var copy = DashboardLayoutOps.CopyLayout(source, "copy", "Копия");
        section.Layouts.Add(copy);
        DashboardLayoutOps.RenameLayout(copy, "Моё имя");

        Assert.Equal("Моё имя", copy.Name);
        Assert.Equal("Исходный", source.Name); // переименование копии не тронуло оригинал
        Assert.Equal("src", source.Id);
        Assert.NotEqual(source.Items[0].InstanceId, copy.Items[0].InstanceId); // копия — новые instanceId
        Assert.Equal("graph", copy.Items[0].Kind);
    }

    [Fact]
    public void EnsureEditable_MaterializesPresetCopy()
    {
        var section = new DashboardSection { Layouts = [] };
        var editable = DashboardLayoutOps.EnsureEditable(section, DashboardPresets.SimpleId);
        Assert.NotEqual(DashboardPresets.SimpleId, editable.Id); // шаблон пресета не меняется
        Assert.Single(section.Layouts!);
        Assert.Equal(editable.Id, section.ActiveLayoutId);
        Assert.Equal(["graph"], editable.Items.Select(i => i.Kind));
    }

    // ================= Размеры и повторы =================

    [Fact]
    public void KindCatalog_AllowedSpans_Repeatable()
    {
        var profile = DashboardKindCatalog.Find(DashboardKindCatalog.ProfileKind)!;
        var action = DashboardKindCatalog.Find(DashboardKindCatalog.ActionKind)!;
        Assert.True(profile.Repeatable); // профиль не ограничен одним экземпляром
        Assert.True(action.Repeatable);
        Assert.Contains(DashboardSpan.Compact, profile.AllowedSpans);
        Assert.Equal([DashboardSpan.Compact], action.AllowedSpans);
        Assert.Equal([DashboardSpan.Full], DashboardKindCatalog.Find("graph")!.AllowedSpans);
        Assert.Equal(13, DashboardKindCatalog.All.Count); // 8 прежних + 5 новых
        Assert.Equal(8, DashboardKindCatalog.All.Count(k => k.IsLegacy));
    }

    [Fact]
    public void AddItem_DisallowedSpan_ThrowsWithExplanation()
    {
        var layout = new DashboardLayoutDef { Id = "l", Name = "L" };
        var ex = Assert.Throws<InvalidOperationException>(
            () => DashboardLayoutOps.AddItem(layout, DashboardKindCatalog.ActionKind, DashboardSpan.Full));
        Assert.Contains("не подходит", ex.Message, StringComparison.Ordinal);
        Assert.Empty(layout.Items);
    }

    [Fact]
    public void RowGrouping_NarrowSingleColumn_SavedSpansUntouched()
    {
        var spans = new[] { DashboardSpan.Compact, DashboardSpan.Compact, DashboardSpan.Half, DashboardSpan.Full };
        var rows = DashboardRowGrouping.Group(spans, narrow: false);
        Assert.Equal(2, rows.Count);
        Assert.Equal([0, 1, 2], rows[0]); // 1+1+2 колонки
        Assert.Equal([3], rows[1]);

        var narrow = DashboardRowGrouping.Group(spans, narrow: true);
        Assert.Equal(4, narrow.Count); // узкое окно — одна колонка
        Assert.All(narrow, r => Assert.Single(r));
        // Сохранённые размеры не перезаписаны:
        Assert.Equal("compact", DashboardSpanParsing.ToValue(spans[0]));
    }

    // ================= Каталог действий =================

    [Fact]
    public void ActionCatalog_FiltersByCanExecute_DangerousNeedsConfirm()
    {
        var sources = new[]
        {
            new DashboardActionSource("open-events", "Перейти к событиям", "Навигация", false, null, () => true, () => { }),
            new DashboardActionSource("run-check", "Запустить проверку", "Проверки", false, null, () => false, () => { }),
            new DashboardActionSource("panic", "Аварийное отключение", "Аварийное", true,
                "Подтверждение обязательно.", () => true, () => { }),
        };
        var catalog = DashboardActionCatalog.Build(sources);
        Assert.Equal(["open-events", "panic"], catalog.Select(a => a.Id)); // CanExecute=false — отфильтровано
        var panic = catalog.Single(a => a.Id == "panic");
        Assert.True(DashboardActionCatalog.RequiresConfirmation(panic));
        Assert.NotNull(panic.ConfirmText);

        // Опасное действие без текста подтверждения — ошибка сборки каталога.
        Assert.Throws<InvalidOperationException>(() => DashboardActionCatalog.Build(
            [new DashboardActionSource("x", "Подпись", "Категория", true, null, () => true, () => { })]));
    }

    [Fact]
    public void Vm_DangerousAction_WithoutConfirmation_NotExecuted()
    {
        var gateway = ScriptedGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "panic.disable_all" => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var vm = NewVm(gateway);
        var result = vm.RunDashboardAction("panic-disable", confirmed: false);
        Assert.Equal(DashboardActionResult.ConfirmationRequired, result);
        Assert.Equal(0, gateway.InvokeCount("panic.disable_all")); // без подтверждения — ноль вызовов

        var executed = vm.RunDashboardAction("panic-disable", confirmed: true);
        Assert.Equal(DashboardActionResult.Executed, executed);
        Assert.Equal(1, gateway.InvokeCount("panic.disable_all"));
    }

    [Fact]
    public void Vm_ActionCatalog_BuiltFromExistingCommands()
    {
        var vm = NewVm(ScriptedGateway());
        var actions = vm.DashboardActions;
        Assert.Contains(actions, a => a.Id == "open-servers");
        Assert.Contains(actions, a => a.Id == "open-events");
        Assert.Contains(actions, a => a.Id == "run-quality-check");
        Assert.Contains(actions, a => a.Id == "panic-disable" && a.IsDangerous);
        // Произвольные команды ОС и RPC в каталоге нет по построению: только существующие команды.
        Assert.All(actions, a => Assert.False(a.Id.StartsWith("os:", StringComparison.Ordinal)));
    }

    // ================= Плитки профиля =================

    [Fact]
    public void TileState_LoadingDiffersFromConfirmedAbsence()
    {
        var data = new RoutingProfilesData(
            new Dictionary<string, RoutingProfileEntry> { ["games"] = new("games", "Игры", []) },
            new Dictionary<string, IReadOnlyList<string>>(), "games", 1);

        // Ещё не загруженный список — не «профиль недоступен».
        Assert.Equal(DashboardProfileTileState.Loading,
            DashboardProfileTileModel.ResolveState(data, profilesLoaded: false, "games", "games"));
        Assert.Equal(DashboardProfileTileState.Active,
            DashboardProfileTileModel.ResolveState(data, true, "games", "games"));
        Assert.Equal(DashboardProfileTileState.Ok,
            DashboardProfileTileModel.ResolveState(data, true, "games", "other"));
        // Подтверждённое отсутствие (удалён/другая установка) — недоступен; одноимённый не подбирается.
        Assert.Equal(DashboardProfileTileState.Unavailable,
            DashboardProfileTileModel.ResolveState(data, true, "deleted", "other"));
    }

    [Fact]
    public void TileLabel_RenameUpdatesDefault_CustomKept()
    {
        var before = new RoutingProfilesData(
            new Dictionary<string, RoutingProfileEntry> { ["games"] = new("games", "Игры", []) },
            new Dictionary<string, IReadOnlyList<string>>(), "", 1);
        var after = new RoutingProfilesData(
            new Dictionary<string, RoutingProfileEntry> { ["games"] = new("games", "Игры 2027", []) },
            new Dictionary<string, IReadOnlyList<string>>(), "", 2);

        // Стандартная подпись следует за переименованием; собственная — сохраняется.
        Assert.Equal("Игры", DashboardProfileTileModel.ResolveLabel(before, true, "games", null));
        Assert.Equal("Игры 2027", DashboardProfileTileModel.ResolveLabel(after, true, "games", null));
        Assert.Equal("Моя подпись", DashboardProfileTileModel.ResolveLabel(after, true, "games", "Моя подпись"));
        // Пакет 4: конкретный текст — сущность (маршрутизации) и id.
        Assert.Equal("Профиль маршрутизации «gone» недоступен",
            DashboardProfileTileModel.ResolveLabel(after, true, "gone", null));
        // Список ещё не загружен — идентификатор, а не «недоступен».
        Assert.Equal("games", DashboardProfileTileModel.ResolveLabel(RoutingProfilesData.Empty, false, "games", null));
    }

    [Fact]
    public async Task Service_Apply_Success_ConfirmedByReread()
    {
        var gateway = ScriptedGateway();
        var patched = false;
        gateway.InvokeHandler = (method, _) =>
        {
            if (method == "settings.patch")
            {
                patched = true;
                return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
            }
            if (method == "settings.get")
                return Task.FromResult<JsonNode?>(ProfilesSettings(patched ? "games" : "", ("games", "Игры")));
            if (method == "routing.state")
                return Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = patched ? "games" : "" });
            return Task.FromResult<JsonNode?>(new JsonObject());
        };

        var service = new DashboardProfileService(gateway);
        var result = await service.ApplyAsync("games", CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(DashboardProfileApplyStatus.Applied, result.Status);
        Assert.Equal(1, gateway.InvokeCount("settings.patch")); // ровно одна запись
    }

    [Fact]
    public async Task Service_Apply_CoreOffline_NoDeferredWrite()
    {
        var gateway = ScriptedGateway();
        gateway.IsConnected = false;
        var service = new DashboardProfileService(gateway);
        var result = await service.ApplyAsync("games", CancellationToken.None);
        Assert.Equal(DashboardProfileApplyStatus.CoreOffline, result.Status);
        Assert.False(result.Success);
        Assert.Equal(0, gateway.InvokeCount("settings.patch")); // отложенное применение не посылается
    }

    [Fact]
    public async Task Service_Apply_DoubleWrite_Excluded()
    {
        var gateway = ScriptedGateway();
        var release = new TaskCompletionSource<JsonNode?>();
        var patched = false;
        gateway.InvokeHandler = (method, _) =>
        {
            if (method == "settings.patch")
            {
                patched = true;
                return (Task<JsonNode?>)release.Task; // запись «в полёте» до завершения теста
            }
            if (method == "settings.get")
                return Task.FromResult<JsonNode?>(ProfilesSettings(patched ? "games" : "", ("games", "Игры")));
            if (method == "routing.state")
                return Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = patched ? "games" : "" });
            return Task.FromResult<JsonNode?>(new JsonObject());
        };

        var service = new DashboardProfileService(gateway);
        var first = service.ApplyAsync("games", CancellationToken.None);
        await Task.Delay(50); // первая запись в полёте
        var second = await service.ApplyAsync("games", CancellationToken.None);
        Assert.Equal(DashboardProfileApplyStatus.Busy, second.Status); // двойная запись исключена
        release.SetResult(new JsonObject { ["ok"] = true });
        var firstResult = await first;
        Assert.True(firstResult.Success);
        Assert.Equal(1, gateway.InvokeCount("settings.patch"));
    }

    [Fact]
    public async Task Service_Apply_ProfileFromOtherInstall_NoWrite()
    {
        var gateway = ScriptedGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(ProfilesSettings("", ("other", "Другой"))),
            "settings.patch" => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var service = new DashboardProfileService(gateway);
        var result = await service.ApplyAsync("games", CancellationToken.None);
        Assert.Equal(DashboardProfileApplyStatus.ProfileMissing, result.Status);
        Assert.Equal(0, gateway.InvokeCount("settings.patch")); // id из другой установки не применяется
    }

    // ================= VM: вид, закрепление, смена вида =================

    [Fact]
    public void Vm_FirstRun_DefaultViewSimple()
    {
        var vm = NewVm(ScriptedGateway());
        Assert.Equal(DashboardPresets.SimpleId, vm.ActiveLayoutId);
        Assert.Equal("Простой", vm.ActiveLayoutName);
        Assert.Equal(["graph"], vm.DashboardTiles.Select(t => t.Kind));
    }

    [Fact]
    public void Vm_LegacyEnabled_MigratesInMemory_GraphVisibilityFollows()
    {
        var settings = new ClientSettings();
        settings.Dashboard.Enabled.Add("status"); // граф выключен старой настройкой
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway, settings);
        vm.IsWindowVisible = true;
        Assert.Equal(["status"], vm.DashboardTiles.Select(t => t.Kind));
        Assert.False(vm.TestGraphProvider.IsVisible); // главная без графа — не опрашиваем
    }

    [Fact]
    public void Vm_SwitchView_NoCoreCalls_ProfileUntouched()
    {
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway);
        var callsBefore = gateway.Calls.Count;
        vm.SetActiveLayout(DashboardPresets.DiagnosticsId); // смена вида — только локальный интерфейс
        Assert.Equal(DashboardPresets.DiagnosticsId, vm.ActiveLayoutId);
        Assert.Equal(
            ["graph", "nodes", DashboardKindCatalog.ModulesKind, "events"],
            vm.DashboardTiles.Select(t => t.Kind));
        Assert.Equal(callsBefore, gateway.Calls.Count); // ноль сетевых команд: ни сеанс, ни профиль
    }

    [Fact]
    public async Task Vm_PinProfile_AddsTile_ActiveMarkFromData()
    {
        var gateway = ScriptedGateway();
        gateway.InvokeHandler = (method, _) => method switch
        {
            "settings.get" => Task.FromResult<JsonNode?>(ProfilesSettings("games", ("games", "Игры"))),
            "routing.state" => Task.FromResult<JsonNode?>(new JsonObject { ["routing_active"] = "games" }),
            "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject()),
            "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
            _ => Task.FromResult<JsonNode?>(new JsonObject()),
        };
        var vm = NewVm(gateway);
        vm.SelectedProfile = new RoutingProfileView("games", "Игры", 0, true, "активный");
        vm.SelectedPinLayoutId = DashboardPresets.SimpleId;
        vm.PinProfileToHomeCommand.Execute(null);

        var pinned = vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null);
        Assert.NotNull(pinned);
        Assert.Equal("games", pinned!.ProfileId);
        Assert.Equal(DashboardProfileTileState.Loading, pinned.State); // список ещё не загружен
        Assert.Equal("games", pinned.Label); // до загрузки — идентификатор

        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.DashboardTiles.Any(t =>
            t.Profile is { State: not DashboardProfileTileState.Loading }));
        var refreshed = vm.DashboardTiles.Select(t => t.Profile).Single(t => t is not null)!;
        Assert.Equal("Игры", refreshed.Label); // подпись по умолчанию — из текущих данных
        Assert.Equal(DashboardProfileTileState.Active, refreshed.State); // активный — галочка и «Активен»
    }

    [Fact]
    public void LayoutRefs_DeletedProfileShownInReferencingViews()
    {
        // Удаление профиля через UI показывает, в каких видах есть ссылки (плитки → «Профиль недоступен»).
        var section = new DashboardSection
        {
            Layouts =
            [
                new DashboardLayoutDef
                {
                    Id = "l1",
                    Name = "Мой вид",
                    Items =
                    {
                        new DashboardItemDef
                        {
                            InstanceId = "i1",
                            Kind = DashboardKindCatalog.ProfileKind,
                            Span = "half",
                            Options = new JsonObject { ["profileId"] = "games" },
                        },
                    },
                },
            ],
        };
        var refs = DashboardLayoutOps.FindLayoutsReferencing(section, "games");
        Assert.Single(refs);
        Assert.Equal("Мой вид", refs[0].Name);
        Assert.Empty(DashboardLayoutOps.FindLayoutsReferencing(section, "other"));
    }

    [Fact]
    public void Vm_BuilderDraft_CancelKeepsView_SaveAppliesAtomically()
    {
        var gateway = ScriptedGateway();
        var vm = NewVm(gateway);
        var builder = new DashboardBuilderViewModel(vm);
        builder.SaveRequested += (layouts, activeId, draft) => vm.ApplyBuilderDraft(layouts, activeId, draft); // проводка окна (App.ShowDashboardBuilder)
        Assert.Equal(vm.DashboardTiles.Select(t => t.Kind), builder.Items.Select(i => i.Kind));

        builder.AddKind("events"); // правка черновика
        Assert.True(builder.IsDirty);
        Assert.Equal(["graph", "events"], builder.Items.Select(i => i.Kind));
        Assert.Equal(["graph"], vm.DashboardTiles.Select(t => t.Kind)); // «Отмена»: прежний вид не тронут

        builder.Undo(); // отмена последнего изменения
        Assert.Equal(["graph"], builder.Items.Select(i => i.Kind));

        builder.AddKind("events");
        builder.Done(); // «Готово» — атомарная замена элементов активной раскладки
        Assert.Equal(["graph", "events"], vm.DashboardTiles.Select(t => t.Kind));
        Assert.False(builder.IsDirty);
    }

    [Fact]
    public void Vm_LayoutRefs_FoundInPresetsAndUserLayouts()
    {
        var section = new DashboardSection();
        var layout = new DashboardLayoutDef
        {
            Id = "l1",
            Name = "Вид",
            Items =
            {
                new DashboardItemDef
                {
                    InstanceId = "i1",
                    Kind = DashboardKindCatalog.ProfilesKind,
                    Span = "full",
                    Options = new JsonObject
                    {
                        ["profileIds"] = new JsonArray("games", "video"),
                    },
                },
            },
        };
        section.Layouts = [layout];
        Assert.Single(DashboardLayoutOps.FindLayoutsReferencing(section, "games"));
        Assert.Single(DashboardLayoutOps.FindLayoutsReferencing(section, "video"));
        Assert.Empty(DashboardLayoutOps.FindLayoutsReferencing(section, "other"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > limit)
                Assert.Fail("условие не достигнуто за " + limit);
            await Task.Delay(50);
        }
    }
}