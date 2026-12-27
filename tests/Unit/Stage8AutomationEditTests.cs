using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// P1-3: экран «Режим» (автоматика) сохраняет то, что показывает. Поля с уведомлением;
/// опрос не затирает правки пользователя (без правок — следует за ядром); чужое изменение
/// автоматики при правках показывает AutoConflictText; сохранение шлёт значения полей и
/// после успеха перечитывает экран, несмотря на IsBusy.
/// </summary>
public class Stage8AutomationEditTests
{
    private static MainViewModel NewVm(FakeGateway gateway) =>
        new(gateway, @"C:\data", @"C:\data", clientSettings: null);

    /// <summary>
    /// Управляемое ядро: settings.automation (preset/default_path/budget/capture/pool.max_ready),
    /// settings.patch запоминает патч и обновляет сохранённое, config_rev растёт с каждой записью
    /// и с каждой внешней правкой, управляемый отказ патча (не STALE).
    /// </summary>
    private sealed class Core
    {
        private string _preset;
        private string _defaultPath;
        private string _budget;
        private string _capture;
        private int _maxReady;
        private long _rev = 1;

        public Core(string preset = "manual", string defaultPath = "direct", string budget = "balanced",
            string capture = "existing", int maxReady = 2)
        {
            _preset = preset;
            _defaultPath = defaultPath;
            _budget = budget;
            _capture = capture;
            _maxReady = maxReady;
            Gateway.InvokeHandler = (method, parameters) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(Settings()),
                "settings.patch" => Patch(parameters),
                "routing.state" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["routing_active"] = "alpha",
                    ["profile_pending"] = false,
                }),
                "reachability.status" => Task.FromResult<JsonNode?>(new JsonObject { ["mode"] = "off" }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["nodes"] = new JsonArray() }),
                _ => Task.FromResult<JsonNode?>(new JsonObject()),
            };
        }

        public FakeGateway Gateway { get; } = new();

        public int Patches { get; private set; }

        /// <summary>Сколько следующих патчей отклонить отказом ядра (не STALE_REVISION).</summary>
        public int FailNextPatches { get; set; }

        public JsonObject? LastPatch { get; private set; }

        public JsonObject Settings() => new()
        {
            ["settings"] = new JsonObject
            {
                ["routing_profiles"] = new JsonObject
                {
                    ["alpha"] = new JsonObject
                    {
                        ["name"] = "Альфа",
                        ["rules"] = new JsonArray(),
                    },
                },
                ["routing_catalog"] = new JsonObject(),
                ["routing_active"] = "alpha",
                ["automation"] = new JsonObject
                {
                    ["version"] = 1,
                    ["preset"] = _preset,
                    ["default_path"] = _defaultPath,
                    ["budget"] = _budget,
                    ["capture"] = _capture,
                    ["pool"] = new JsonObject { ["max_ready"] = _maxReady },
                },
            },
            ["config_rev"] = _rev,
        };

        /// <summary>Внешнее изменение пресета автоматики другим клиентом.</summary>
        public void ExternalPresetChanged(string preset)
        {
            _preset = preset;
            _rev++;
        }

        private Task<JsonNode?> Patch(JsonObject? parameters)
        {
            Patches++;
            if (FailNextPatches > 0)
            {
                FailNextPatches--;
                throw new CoreCallException(new CoreErrorInfo(
                    -32602, "INVALID_PARAMS", "режим отклонён ядром", CoreErrorCategory.InvalidParams,
                    null, null, null));
            }
            LastPatch = parameters?["patch"] as JsonObject;
            if (LastPatch is null)
                throw new InvalidOperationException("патч без поля patch");
            if (LastPatch["automation"] is JsonObject automation)
            {
                if (automation["preset"] is JsonValue pv && pv.TryGetValue(out string? preset))
                    _preset = preset;
                if (automation["default_path"] is JsonValue dv && dv.TryGetValue(out string? defaultPath))
                    _defaultPath = defaultPath;
                if (automation["budget"] is JsonValue bv && bv.TryGetValue(out string? budget))
                    _budget = budget;
                if (automation["capture"] is JsonValue cv && cv.TryGetValue(out string? capture))
                    _capture = capture;
                if (automation["pool"]?["max_ready"] is JsonValue mv && mv.TryGetValue(out int maxReady))
                    _maxReady = maxReady;
            }
            _rev++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }
    }

    private static async Task<MainViewModel> LoadedVm(Core core)
    {
        var vm = NewVm(core.Gateway);
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.Profiles.Count == 1);
        return vm;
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

    // ================= 1. Загрузка: поля из ядра, уведомления приходят =================

    [Fact]
    public async Task Load_FillsFieldsFromCore_RaisesPropertyChanged()
    {
        var core = new Core(preset: "profile", defaultPath: "proxy", budget: "economy",
            capture: "system_proxy", maxReady: 3);
        var vm = NewVm(core.Gateway);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.AutoMaxReadyText == "3");

        Assert.Equal("profile", vm.AutoPreset);
        Assert.Equal("proxy", vm.AutoDefaultPath);
        Assert.Equal("economy", vm.AutoBudget);
        Assert.Equal("system_proxy", vm.AutoCapture);
        Assert.Equal("3", vm.AutoMaxReadyText);
        // Начальные значения полей отличны от ядра — уведомление должно прийти на каждое.
        Assert.Contains(nameof(vm.AutoPreset), changed);
        Assert.Contains(nameof(vm.AutoDefaultPath), changed);
        Assert.Contains(nameof(vm.AutoBudget), changed);
        Assert.Contains(nameof(vm.AutoCapture), changed);
        Assert.Contains(nameof(vm.AutoMaxReadyText), changed);
        Assert.False(vm.HasAutoEdits); // загрузка из ядра — не правка пользователя
    }

    // ================= 2. Опрос не затирает правки при неизменном ядре =================

    [Fact]
    public async Task UserEdit_CoreUnchanged_PollKeepsEdits()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.AutoPreset = "automatic";
        vm.AutoBudget = "economy";
        Assert.True(vm.HasAutoEdits);

        var reads = core.Gateway.InvokeCount("settings.get");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Gateway.InvokeCount("settings.get") > reads);

        // Ядро не менялось — опрос не перезаписывает выбор пользователя.
        Assert.Equal("automatic", vm.AutoPreset);
        Assert.Equal("economy", vm.AutoBudget);
        Assert.True(vm.HasAutoEdits);
        Assert.Equal(string.Empty, vm.AutoConflictText);
    }

    // ================= 3. Без правок ядро изменил другой клиент =================

    [Fact]
    public async Task NoEdits_ExternalPresetChange_PollUpdatesFieldsAndText()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        core.ExternalPresetChanged("profile");
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        var reads = core.Gateway.InvokeCount("settings.get");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Gateway.InvokeCount("settings.get") > reads);

        Assert.Equal("profile", vm.AutoPreset);
        Assert.False(vm.HasAutoEdits);
        Assert.Contains(nameof(vm.AutoPreset), changed); // уведомление пришло
        Assert.Contains("Режим автоматики: профиль", vm.AutomationText);
        Assert.Equal(string.Empty, vm.AutoConflictText); // правок нет — конфликта нет
    }

    // ================= 4. Правки + чужое изменение: конфликт, сохранение своих значений =================

    [Fact]
    public async Task UserEdit_ExternalChange_Conflict_SaveSendsUserValues_RefreshAfterSave()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.AutoPreset = "automatic";
        core.ExternalPresetChanged("profile");

        // Опрос: поля пользователя целы, конфликт показан.
        var reads = core.Gateway.InvokeCount("settings.get");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.AutoConflictText.Length > 0);
        Assert.Equal("automatic", vm.AutoPreset);
        Assert.True(vm.HasAutoEdits);
        Assert.Contains("изменён другим клиентом", vm.AutoConflictText);
        Assert.Contains("preset=profile", vm.AutoConflictText);

        // Конфликт переживает следующий опрос (уведомление не затирается).
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => core.Gateway.InvokeCount("settings.get") > reads + 1);
        Assert.Contains("изменён другим клиентом", vm.AutoConflictText);
        Assert.Equal("automatic", vm.AutoPreset);

        // Сохранение шлёт значения полей пользователя, а не ядра.
        vm.SaveAutomationCommand.Execute(null);
        // Успех: экран перечитан, несмотря на IsBusy — AutomationText обновлён.
        await WaitUntilAsync(() => vm.AutomationText.Contains("Режим автоматики: автоматический"));

        Assert.Equal(1, core.Patches);
        var automation = Assert.IsType<JsonObject>(core.LastPatch!["automation"]);
        Assert.Equal("automatic", automation["preset"]!.GetValue<string>());
        Assert.Equal(string.Empty, vm.AutoConflictText);
        Assert.False(vm.HasAutoEdits);
        Assert.Equal("automatic", vm.AutoPreset); // поля = сохранённое ядром
    }

    // ================= 5. Ошибка сохранения: правки целы =================

    [Fact]
    public async Task SaveFails_CoreRejects_EditsKept()
    {
        var core = new Core { FailNextPatches = 1 };
        var vm = await LoadedVm(core);
        vm.AutoPreset = "automatic";

        vm.SaveAutomationCommand.Execute(null);
        await WaitUntilAsync(() => vm.ProfilesStatusText.Contains("отклонён ядром"));

        Assert.Equal(1, core.Patches);
        Assert.True(vm.HasAutoEdits); // правки сохраняются
        Assert.Equal("automatic", vm.AutoPreset);
        Assert.Equal(string.Empty, vm.AutoConflictText);
    }

    // ================= 6. «Вернуть сохранённое» =================

    [Fact]
    public async Task DiscardAutoEdits_ResetsToKernelSaved_ClearsConflict()
    {
        var core = new Core();
        var vm = await LoadedVm(core);
        vm.AutoPreset = "automatic";
        vm.AutoMaxReadyText = "4";
        core.ExternalPresetChanged("profile");

        var reads = core.Gateway.InvokeCount("settings.get");
        vm.RefreshProfilesCommand.Execute(null);
        await WaitUntilAsync(() => vm.AutoConflictText.Length > 0);
        Assert.True(vm.DiscardAutoEditsCommand.CanExecute(null));

        vm.DiscardAutoEditsCommand.Execute(null);

        Assert.False(vm.HasAutoEdits);
        Assert.Equal(string.Empty, vm.AutoConflictText);
        // Поля = база (последнее известное состояние ядра: пресет изменён другим клиентом).
        Assert.Equal("profile", vm.AutoPreset);
        Assert.Equal("2", vm.AutoMaxReadyText);
        Assert.False(vm.DiscardAutoEditsCommand.CanExecute(null));
    }
}