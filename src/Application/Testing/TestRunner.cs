using BypassTray.Diagnostics.Masking;

namespace BypassTray.Application.Testing;

/// <summary>Результат восстановления (отдельное поле результата испытания).</summary>
public enum RestoreOutcome
{
    /// <summary>Восстановление не требуется (сценарий ничего не менял).</summary>
    NotRequired,
    Ok,
    Failed,
    TimedOut,
}

/// <summary>Этап сбоя испытания.</summary>
public enum TestRunStage
{
    Preconditions,
    Baseline,
    Action,
    Wait,
    Probe,
    Compare,
    Restore,
    Cleanup,
}

/// <summary>
/// Тело исполняемого сценария: делегаты структуры
/// «предусловия → исходный снимок → действие → ожидание с таймаутом → проба →
/// сравнение → восстановление → проверка очистки».
/// </summary>
public sealed record ScenarioRunRequest(
    ScenarioSpec Spec,
    Func<CancellationToken, Task> CheckPreconditions,
    Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>> CaptureBaseline,
    Func<CancellationToken, Task> Act,
    Func<CancellationToken, Task> WaitForCondition,
    Func<CancellationToken, Task<string>> Probe,
    Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>, (bool Equal, string Detail)> Compare,
    Func<CancellationToken, Task> Restore,
    Func<CancellationToken, Task> VerifyCleanup,
    TimeSpan? WaitTimeout = null,
    TimeSpan? RestoreTimeout = null,
    CancellationToken ExternalToken = default);

/// <summary>Результат прогона сценария.</summary>
public sealed record TestRunResult(
    string ScenarioId,
    TestRunStatus Status,
    TestRunStage? FailureStage,
    string? FailureDetail,
    IReadOnlyList<TestStepEntry> Steps,
    RestoreOutcome RestoreOutcome,
    string? RestoreDetail,
    IReadOnlyDictionary<string, string> Baseline,
    IReadOnlyDictionary<string, string> After,
    bool CleanupVerified,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt)
{
    public TimeSpan Duration => FinishedAt - StartedAt;
}

/// <summary>
/// Движок сценария «испытание»: предусловия → исходный снимок → действие →
/// ожидание с таймаутом → проба → сравнение → восстановление → проверка очистки.
/// Каждый шаг — запись журнала (имя, время, статус ok/fail/skip, безопасная деталь).
/// Восстановление выполняется ВСЕГДА (finally) с отдельным не отменяемым таймаутом,
/// даже если шаг действия упал; результат восстановления — отдельное поле.
/// Журнал незавершённой проверки пишется до изменений и помечается завершённым
/// после успешного восстановления; при сбое остаётся незавершённым (для сверки).
/// </summary>
public sealed class TestRunner
{
    private static readonly TimeSpan DefaultWaitTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultRestoreTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Прогнать сценарий. Исключение и отмена не пропускают восстановление.</summary>
    public async Task<TestRunResult> RunAsync(
        ScenarioRunRequest request,
        OperationRingBuffer? ring = null,
        RunJournalStore? journal = null)
    {
        var spec = request.Spec;
        var startedAt = DateTimeOffset.UtcNow;
        var steps = new List<TestStepEntry>();
        var index = 0;
        var baseline = new Dictionary<string, string>();
        var after = new Dictionary<string, string>();
        var runId = Guid.NewGuid().ToString("N");
        var journalStarted = false;

        TestRunStage? failureStage = null;
        string? failureDetail = null;
        var restoreOutcome = RestoreOutcome.NotRequired;
        string? restoreDetail = null;
        var cleanupVerified = false;

        void AddStep(string name, TestStepStatus status, string? detail)
        {
            var entry = new TestStepEntry(spec.Id, index++, name, DateTimeOffset.UtcNow, status, detail);
            steps.Add(entry);
            ring?.Add(entry);
        }

        async Task<bool> StepAsync(string name, TestRunStage stage, Func<Task> body)
        {
            try
            {
                await body();
                AddStep(name, TestStepStatus.Ok, null);
                return true;
            }
            catch (OperationCanceledException)
            {
                AddStep(name, TestStepStatus.Fail, "отменено");
                failureStage ??= stage;
                failureDetail ??= "отменено";
                return false;
            }
            catch (Exception ex)
            {
                AddStep(name, TestStepStatus.Fail, SecretMasker.Mask(ex.Message));
                failureStage ??= stage;
                failureDetail ??= SecretMasker.Mask(ex.Message);
                return false;
            }
        }

        TestRunResult BuildResult(TestRunStatus status)
        {
            var finalStatus = status;
            var finalStage = failureStage;
            var finalDetail = failureDetail;
            if (finalStatus == TestRunStatus.Passed &&
                (restoreOutcome is RestoreOutcome.Failed or RestoreOutcome.TimedOut || !cleanupVerified))
            {
                finalStatus = TestRunStatus.Failed;
                finalStage = restoreOutcome == RestoreOutcome.TimedOut ? TestRunStage.Restore
                    : restoreOutcome == RestoreOutcome.Failed ? TestRunStage.Restore
                    : TestRunStage.Cleanup;
                finalDetail = restoreOutcome is RestoreOutcome.Failed or RestoreOutcome.TimedOut
                    ? restoreDetail ?? finalDetail
                    : "очистка не подтверждена";
            }
            return new TestRunResult(
                spec.Id, finalStatus,
                finalStatus == TestRunStatus.Passed ? null : finalStage,
                finalStatus == TestRunStatus.Passed ? null : finalDetail,
                steps, restoreOutcome, restoreDetail, baseline, after, cleanupVerified,
                startedAt, DateTimeOffset.UtcNow);
        }

        // 1. Предусловия. Не выполнены — изменения не начинались.
        if (!await StepAsync("предусловия", TestRunStage.Preconditions,
                () => request.CheckPreconditions(CancellationToken.None)))
            return BuildResult(TestRunStatus.Skipped);

        // 2. Исходный снимок (безопасные маркеры).
        try
        {
            baseline = new Dictionary<string, string>(await request.CaptureBaseline(CancellationToken.None));
            AddStep("исходный снимок", TestStepStatus.Ok, null);
        }
        catch (Exception ex)
        {
            AddStep("исходный снимок", TestStepStatus.Fail, SecretMasker.Mask(ex.Message));
            failureStage = TestRunStage.Baseline;
            failureDetail = SecretMasker.Mask(ex.Message);
            return BuildResult(TestRunStatus.Failed);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(request.ExternalToken);

        // 3. Журнал незавершённой проверки — до изменений.
        journal?.Begin(runId, spec.Id, baseline);
        journalStarted = true;

        // 4. Действие.
        var proceed = await StepAsync("действие", TestRunStage.Action, () => request.Act(cts.Token));

        // 5. Ожидание с таймаутом.
        if (proceed)
        {
            var waitTimeout = request.WaitTimeout ?? DefaultWaitTimeout;
            proceed = await StepAsync("ожидание", TestRunStage.Wait, async () =>
            {
                using var timeoutCts = new CancellationTokenSource(waitTimeout);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeoutCts.Token);
                try
                {
                    await request.WaitForCondition(linked.Token);
                }
                catch (OperationCanceledException)
                    when (timeoutCts.IsCancellationRequested && !cts.Token.IsCancellationRequested)
                {
                    // Отменился таймаут ожидания, а не внешний токен — это таймаут, не отмена.
                    throw new TimeoutException($"ожидание: таймаут {waitTimeout.TotalSeconds:0.#} с");
                }
            });
        }

        // 6. Проба.
        if (proceed)
        {
            proceed = await StepAsync("проба", TestRunStage.Probe, async () =>
            {
                var probeText = await request.Probe(cts.Token);
                if (string.IsNullOrEmpty(probeText))
                    throw new InvalidOperationException("проба не вернула данных");
            });
        }

        // 7. Сравнение: снимок после действия и различия с исходным.
        if (proceed)
        {
            await StepAsync("сравнение", TestRunStage.Compare, async () =>
            {
                after = new Dictionary<string, string>(await request.CaptureBaseline(CancellationToken.None));
                var (equal, detail) = request.Compare(baseline, after);
                if (!equal)
                    throw new InvalidOperationException(detail);
            });
        }

        // 8. Восстановление — ВСЕГДА (finally), с отдельным не отменяемым таймаутом.
        try
        {
            restoreOutcome = await RunRestoreAsync(request);
            restoreDetail = restoreOutcome switch
            {
                RestoreOutcome.Ok => null,
                RestoreOutcome.TimedOut =>
                    $"восстановление: таймаут {(request.RestoreTimeout ?? DefaultRestoreTimeout).TotalSeconds:0.#} с",
                RestoreOutcome.Failed => restoreDetail,
                _ => null,
            };
            AddStep("восстановление",
                restoreOutcome is RestoreOutcome.Ok or RestoreOutcome.NotRequired ? TestStepStatus.Ok : TestStepStatus.Fail,
                restoreDetail);

            // 9. Проверка очистки.
            try
            {
                await request.VerifyCleanup(CancellationToken.None);
                cleanupVerified = true;
                AddStep("проверка очистки", TestStepStatus.Ok, null);
            }
            catch (Exception ex)
            {
                AddStep("проверка очистки", TestStepStatus.Fail, SecretMasker.Mask(ex.Message));
            }

            // Журнал завершается только при полном успехе; иначе остаётся незавершённым.
            if (journalStarted && cleanupVerified && failureStage is null &&
                restoreOutcome is RestoreOutcome.Ok or RestoreOutcome.NotRequired)
                journal?.Complete(runId);
        }
        finally
        {
            cts.Cancel();
            cts.Dispose();
        }

        return BuildResult(failureStage is null ? TestRunStatus.Passed : TestRunStatus.Failed);

        async Task<RestoreOutcome> RunRestoreAsync(ScenarioRunRequest req)
        {
            var restoreTimeout = req.RestoreTimeout ?? DefaultRestoreTimeout;
            try
            {
                // Таймаут восстановления НЕ отменяется внешним токеном (CancellationToken.None).
                var restoreTask = Task.Run(() => req.Restore(CancellationToken.None));
                var finished = await Task.WhenAny(restoreTask, Task.Delay(restoreTimeout));
                if (finished != restoreTask)
                    return RestoreOutcome.TimedOut;
                await restoreTask; // пробросить исключение восстановления
                return RestoreOutcome.Ok;
            }
            catch (Exception ex)
            {
                restoreDetail = SecretMasker.Mask(ex.Message);
                return RestoreOutcome.Failed;
            }
        }
    }
}