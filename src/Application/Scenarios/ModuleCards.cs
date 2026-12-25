using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>
/// Карточка модуля для экрана «Модули». Раздельные понятия:
/// установка (installed), разрешение (enabled), политика запуска (launch_policy/autostart),
/// фактическое состояние процесса (observed/process_status).
/// </summary>
public sealed record ModuleCard(
    string Id,
    string Version,
    string Kind,
    string Status,          // ready | disabled | incompatible | absent
    bool Installed,
    bool Enabled,           // разрешение (modules.enable/disable)
    string LaunchPolicy,    // off | on — политика автозапуска (настройки модуля)
    string Observed,        // stopped | starting | running | stopping | failed | degraded | blocked | unavailable | нет данных
    string ProcessStatus,   // unobserved | idle | running | нет данных
    string Readiness,       // ready | degraded | blocked | нет данных
    bool AdapterReady,      // рантайм-состояние есть = адаптер подключён
    string? Reason,
    string? LastTransition,
    string? LastError,
    int? Revision,
    bool RestartRequired,
    DateTimeOffset? LastCheckedAt)
{
    /// <summary>Запущен ли фактически (отдельно от «разрешён» и «политика запуска»).</summary>
    public bool IsRunning => Observed is "running" or "degraded";

    /// <summary>Раздельная строка: разрешён ≠ политика запуска ≠ запущен.</summary>
    public string StateSummary =>
        $"разрешён: {(Enabled ? "да" : "нет")} · политика запуска: {(LaunchPolicy.Length > 0 ? LaunchPolicy : "нет данных")} · фактически: {(IsRunning ? "запущен" : Observed)}";

    public string Display =>
        $"{Id} {Version} ({Kind}) — {(Status == "ready" ? "готов" : Status == "disabled" ? "отключён" : Status == "incompatible" ? "несовместим" : "нет в реестре")}";
}

/// <summary>Сборка карточек из modules.list + modules.runtime.status + settings по модулю.</summary>
public static class ModuleCardModel
{
    public const string NoData = "нет данных";

    public static IReadOnlyList<ModuleCard> Build(
        JsonNode? listResult,
        JsonNode? runtimeResult,
        IReadOnlyDictionary<string, JsonNode?> settingsByModule,
        DateTimeOffset checkedAt)
    {
        var modules = (listResult?["modules"] as JsonArray)?
            .OfType<JsonObject>().ToList() ?? [];

        var runtime = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in (runtimeResult?["modules"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var id = JsonNodeHelpers.GetString(item["module_id"]);
            if (id is not null)
                runtime[id] = item;
        }

        var cards = new List<ModuleCard>();
        foreach (var module in modules)
        {
            var id = JsonNodeHelpers.GetString(module["id"]) ?? "?";
            runtime.TryGetValue(id, out var rt);
            settingsByModule.TryGetValue(id, out var settings);
            cards.Add(FromModule(module, rt, settings, checkedAt));
        }
        return cards;
    }

    public static ModuleCard FromModule(
        JsonObject module, JsonObject? runtime, JsonNode? settings, DateTimeOffset checkedAt)
    {
        var id = JsonNodeHelpers.GetString(module["id"]) ?? "?";
        var enabled = module["enabled"] is JsonValue ev && ev.TryGetValue(out bool eb) && eb;
        // launch_policy лежит в settings.settings (формат modules.settings.get); запасной источник — autostart из runtime.
        var policy = JsonNodeHelpers.GetString(settings?["settings"]?["launch_policy"])
            ?? JsonNodeHelpers.GetString(runtime?["autostart"])
            ?? string.Empty;
        var observed = JsonNodeHelpers.GetString(runtime?["observed"]) ?? string.Empty;
        var readiness = JsonNodeHelpers.GetString(runtime?["readiness"]) ?? string.Empty;

        return new ModuleCard(
            id,
            JsonNodeHelpers.GetString(module["version"]) ?? NoData,
            JsonNodeHelpers.GetString(module["kind"]) ?? NoData,
            JsonNodeHelpers.GetString(module["status"]) ?? NoData,
            Installed: true, // модуль присутствует в modules.list
            Enabled: enabled,
            LaunchPolicy: policy,
            Observed: observed.Length > 0 ? observed : NoData,
            ProcessStatus: JsonNodeHelpers.GetString(module["process_status"]) ?? NoData,
            Readiness: readiness.Length > 0 ? readiness : NoData,
            AdapterReady: runtime is not null,
            Reason: JsonNodeHelpers.GetString(module["reason"]) ?? JsonNodeHelpers.GetString(runtime?["reason"]),
            LastTransition: JsonNodeHelpers.GetString(runtime?["last_transition"]),
            LastError: JsonNodeHelpers.GetString(runtime?["last_error"]),
            Revision: JsonNodeHelpers.TryGetInt32(module["revision"], out var rev) ? rev : null,
            RestartRequired: module["restart_required"] is JsonValue rr && rr.TryGetValue(out bool rrb) && rrb,
            LastCheckedAt: checkedAt);
    }

    /// <summary>Пустое состояние: модули не установлены.</summary>
    public static bool IsEmpty(JsonNode? listResult)
    {
        var modules = listResult?["modules"] as JsonArray;
        return modules is null || modules.Count == 0;
    }
}

/// <summary>Статус шага цикла «Проверить».</summary>
public enum ModuleCheckStepStatus
{
    Pending,
    Running,
    Ok,
    Failed,
    Cancelled,
    Skipped,
}

/// <summary>Шаг цикла «Проверить» с промежуточным статусом.</summary>
public sealed record ModuleCheckStep(
    int Index,
    string Name,
    ModuleCheckStepStatus Status,
    string Message,
    DateTimeOffset? At);

/// <summary>Итог цикла «Проверить».</summary>
public sealed record ModuleCheckOutcome(
    ModuleCheckStepStatus FinalStatus,
    IReadOnlyList<ModuleCheckStep> Steps,
    string Message);

/// <summary>Параметры цикла «Проверить» для одного модуля.</summary>
public sealed record ModuleCheckOptions(
    string? ProfileId,
    string? KitDir,
    Func<string, CancellationToken, Task<bool>> ConfirmEnable,
    Func<string, CancellationToken, Task<string>>? AppProbe);

/// <summary>
/// Цикл «Проверить» для модуля: modules.list → modules.get → modules.plan →
/// (updater.modules.apply — только при явном kit_dir) → modules.get →
/// modules.enable (с подтверждением) → modules.profiles.list → validate → select →
/// modules.runtime.start → modules.runtime.status → прикладная проба (или «наблюдение»).
/// Отмена — CancellationToken; ошибка шага останавливает цикл (остальные — skipped).
/// Настройки без действия пользователя не меняются.
/// </summary>
public sealed class ModuleCheckRunner(ICoreGateway gateway)
{
    private readonly List<ModuleCheckStep> _steps = [];
    private string? _probeResult;

    public IReadOnlyList<ModuleCheckStep> Steps => _steps;

    public async Task<ModuleCheckOutcome> RunAsync(
        string moduleId,
        ModuleCheckOptions options,
        IProgress<ModuleCheckStep>? onStep,
        CancellationToken cancellationToken)
    {
        _steps.Clear();
        var index = 0;
        var halted = false;
        string? haltReason = null;

        async Task<bool> StepAsync(string name, Func<Task> body)
        {
            if (halted)
            {
                Add(index++, name, ModuleCheckStepStatus.Skipped, "пропущено: " + haltReason);
                return false;
            }
            var step = Add(index++, name, ModuleCheckStepStatus.Running, "выполняется…");
            onStep?.Report(step);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await body();
                var ok = Add(index - 1, name, ModuleCheckStepStatus.Ok, "готово");
                onStep?.Report(ok);
                return true;
            }
            catch (OperationCanceledException)
            {
                var cancelled = Add(index - 1, name, ModuleCheckStepStatus.Cancelled, "отменено пользователем");
                onStep?.Report(cancelled);
                halted = true;
                haltReason = "отмена";
                throw;
            }
            catch (SkipStepException ex)
            {
                var skipped = Add(index - 1, name, ModuleCheckStepStatus.Skipped, ex.Reason);
                onStep?.Report(skipped);
                return false;
            }
            catch (CoreCallException ex)
            {
                var failed = Add(index - 1, name, ModuleCheckStepStatus.Failed,
                    ModuleErrorFormatter.Describe(moduleId, ex.Error));
                onStep?.Report(failed);
                halted = true;
                haltReason = ex.Error.Message;
                return false;
            }
            catch (Exception ex)
            {
                var failed = Add(index - 1, name, ModuleCheckStepStatus.Failed, ex.Message);
                onStep?.Report(failed);
                halted = true;
                haltReason = ex.Message;
                return false;
            }
        }

        try
        {
            // 1. Каталог модулей.
            await StepAsync("modules.list", async () =>
            {
                var list = await gateway.InvokeAsync("modules.list", null, cancellationToken);
                if (ModuleCardModel.IsEmpty(list))
                    throw new InvalidOperationException("модули не установлены: проверьте комплект (modules.list пуст)");
            });

            // 2. Карточка модуля.
            await StepAsync("modules.get", async () =>
            {
                var get = await gateway.InvokeAsync("modules.get",
                    new JsonObject { ["module_id"] = moduleId }, cancellationToken);
                if (get is null)
                    throw new InvalidOperationException("modules.get не вернул карточку модуля " + moduleId);
            });

            // 3. План (зависимости).
            await StepAsync("modules.plan (зависимости)", async () =>
            {
                await gateway.InvokeAsync("modules.plan",
                    new JsonObject { ["module_id"] = moduleId }, cancellationToken);
            });

            // 4. Обновление модуля — только при явном kit_dir от пользователя.
            await StepAsync("updater.modules.apply", async () =>
            {
                if (options.KitDir is null)
                    throw new SkipStepException("пропущено: модуль уже в реестре; обновление требует явного kit_dir (действия пользователя)");
                await gateway.InvokeAsync("updater.modules.apply", new JsonObject
                {
                    ["module_id"] = moduleId,
                    ["kit_dir"] = options.KitDir,
                }, cancellationToken);
            });

            // 5. Повторное чтение.
            await StepAsync("modules.get (перечитать)", async () =>
                await gateway.InvokeAsync("modules.get",
                    new JsonObject { ["module_id"] = moduleId }, cancellationToken));

            // 6. Включение — только с подтверждением пользователя.
            await StepAsync("modules.enable (при необходимости)", async () =>
            {
                var get = await gateway.InvokeAsync("modules.get",
                    new JsonObject { ["module_id"] = moduleId }, cancellationToken);
                var enabled = get?["enabled"] is JsonValue ev && ev.TryGetValue(out bool eb) && eb;
                if (enabled)
                    throw new SkipStepException("пропущено: модуль уже разрешён");
                if (!await options.ConfirmEnable(moduleId, cancellationToken))
                    throw new SkipStepException("пропущено: пользователь не подтвердил включение");
                await gateway.InvokeAsync("modules.enable", new JsonObject
                {
                    ["module_id"] = moduleId,
                }, cancellationToken);
            });

            // 7–9. Профиль: список → проверка → выбор.
            string? profileId = options.ProfileId;
            await StepAsync("modules.profiles.list", async () =>
            {
                var profiles = await gateway.InvokeAsync("modules.profiles.list",
                    new JsonObject { ["module_id"] = moduleId }, cancellationToken);
                var items = (profiles?["profiles"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
                if (items.Count == 0)
                    throw new SkipStepException("пропущено: у сервиса нет движковых профилей (локальный сервис)");
                profileId ??= JsonNodeHelpers.GetString(items[0]["id"]);
                if (profileId is null)
                    throw new SkipStepException("пропущено: каталог профилей пуст");
            });

            if (profileId is not null)
            {
                await StepAsync("modules.profiles.validate", async () =>
                {
                    var result = await gateway.InvokeAsync("modules.profiles.validate", new JsonObject
                    {
                        ["module_id"] = moduleId,
                        ["profile_id"] = profileId,
                    }, cancellationToken);
                    var valid = result?["valid"] is JsonValue vv && vv.TryGetValue(out bool vb) && vb;
                    if (!valid)
                        throw new InvalidOperationException("профиль не прошёл проверку: "
                            + (JsonNodeHelpers.GetString(result?["error"]) ?? "без причины"));
                });

                await StepAsync("modules.profiles.select", async () =>
                    await gateway.InvokeAsync("modules.profiles.select", new JsonObject
                    {
                        ["module_id"] = moduleId,
                        ["profile_id"] = profileId,
                    }, cancellationToken));
            }

            // 10. Запуск.
            await StepAsync("modules.runtime.start", async () =>
                await gateway.InvokeAsync("modules.runtime.start", new JsonObject
                {
                    ["module_id"] = moduleId,
                }, cancellationToken));

            // 11. Состояние после запуска.
            string observed = ModuleCardModel.NoData;
            await StepAsync("modules.runtime.status", async () =>
            {
                var status = await gateway.InvokeAsync("modules.runtime.status", new JsonObject
                {
                    ["module_id"] = moduleId,
                }, cancellationToken);
                observed = ((status?["modules"] as JsonArray)?.OfType<JsonObject>()
                    .FirstOrDefault(m => string.Equals(JsonNodeHelpers.GetString(m["module_id"]), moduleId, StringComparison.OrdinalIgnoreCase)))
                    is { } entry ? JsonNodeHelpers.GetString(entry["observed"]) ?? ModuleCardModel.NoData : ModuleCardModel.NoData;
            });

            // 12. Прикладная проба (только если есть подходящая, иначе «наблюдение»).
            if (options.AppProbe is not null)
            {
                await StepAsync("прикладная проба", async () =>
                {
                    var probeText = await options.AppProbe(moduleId, cancellationToken);
                    _probeResult = probeText;
                });
            }
            else
            {
                Add(index++, "прикладная проба", ModuleCheckStepStatus.Skipped,
                    $"наблюдение: состояние рантайма — {observed}; прикладной пробы для модуля нет в контракте");
            }
        }
        catch (OperationCanceledException)
        {
            return new ModuleCheckOutcome(ModuleCheckStepStatus.Cancelled, _steps, "Цикл отменён пользователем.");
        }

        var finalStatus = _steps.Any(s => s.Status == ModuleCheckStepStatus.Failed)
            ? ModuleCheckStepStatus.Failed
            : _steps.All(s => s.Status is ModuleCheckStepStatus.Ok or ModuleCheckStepStatus.Skipped)
                ? ModuleCheckStepStatus.Ok
                : ModuleCheckStepStatus.Cancelled;
        var message = finalStatus == ModuleCheckStepStatus.Ok
            ? "Цикл завершён; пропущенные шаги отмечены явно."
            : "Цикл остановлен: " + haltReason;
        if (_probeResult is not null)
            message += " Прикладная проба: " + _probeResult;
        return new ModuleCheckOutcome(finalStatus, _steps, message);
    }

    private ModuleCheckStep Add(int index, string name, ModuleCheckStepStatus status, string message)
    {
        var step = new ModuleCheckStep(index, name, status, message, DateTimeOffset.Now);
        if (index < _steps.Count)
            _steps[index] = step;
        else
            _steps.Add(step);
        return step;
    }

    /// <summary>Шаг, который не выполняется (пропуск с явной причиной).</summary>
    private sealed class SkipStepException(string reason) : InvalidOperationException(reason)
    {
        public string Reason { get; } = reason;
    }
}

/// <summary>
/// Ошибки модулей → понятные русские сообщения с кодом: конфликт владения (ownership),
/// устаревшее поколение (generation), занятый порт, недостающий файл, отказ прав.
/// Посторонний процесс не завершается — только сообщение.
/// </summary>
public static class ModuleErrorFormatter
{
    public static string Describe(string moduleId, CoreErrorInfo error)
    {
        var text = error.Message;
        var hint = error.Category switch
        {
            CoreErrorCategory.Busy when ContainsAny(text, "владение", "lease", "владелец", "ownership") =>
                "Конфликт владения: модуль принадлежит другому экземпляру/процессу. Чужой процесс не завершается — дождитесь освобождения или остановите владельца штатно.",
            CoreErrorCategory.Busy when ContainsAny(text, "поколение", "generation") =>
                "Устаревшее поколение модуля: состояние относится к другому поколению. Перечитайте modules.runtime.status.",
            CoreErrorCategory.Busy when ContainsAny(text, "порт", "port", "адрес") =>
                "Занятый порт/адрес: модуль не может занять порт. Освободите порт или измените настройки модуля.",
            CoreErrorCategory.Busy =>
                "Ядро занято другой операцией с модулем. Повторите позже.",
            CoreErrorCategory.VerifyFailed when ContainsAny(text, "файл", "точка входа", "отсутствует", "слот", "digest") =>
                "Недостающий файл: проверенный слот модуля неполон или повреждён. переустановите модуль через updater.",
            CoreErrorCategory.VerifyFailed =>
                "Проверка модуля не пройдена: " + text,
            CoreErrorCategory.PermissionDenied =>
                "Отказ прав: операция с модулем не разрешена (включите модуль через modules.enable или проверьте права).",
            CoreErrorCategory.FeatureUnavailable =>
                "Функция недоступна: адаптер сервиса не подключён или модуль не установлен.",
            CoreErrorCategory.StaleRevision =>
                "Ревизия модуля устарела: перечитайте modules.get и повторите.",
            CoreErrorCategory.OperationConflict =>
                "Конфликт операций: тот же operation_id с другими параметрами.",
            CoreErrorCategory.OutcomeUnknown =>
                "Результат неизвестен: проверьте состояние модуля (modules.runtime.status), повтор с новым ID запрещён.",
            CoreErrorCategory.InvalidParams =>
                "Неверные параметры: " + text,
            _ => text,
        };
        return $"[{error.Kind} ({error.Code})] {hint} Модуль: {moduleId}.";
    }

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));
}