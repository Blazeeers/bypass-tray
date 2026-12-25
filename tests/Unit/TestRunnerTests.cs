using BypassTray.Application.Testing;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Механика движка испытаний: восстановление в finally (при исключении и отмене),
/// отдельный таймаут восстановления, журнал незавершённой проверки, предложение сверки,
/// кольцевой буфер, записи шагов.
/// </summary>
public class TestRunnerTests
{
    private static ScenarioSpec Spec(string id = "T99") =>
        new(id, "Тестовый сценарий", "предусловия", "действие", "ожидание", "проба", "сравнение", "восстановление", "очистка",
            TestMode.AutoNoNetwork, [], null);

    private static ScenarioRunRequest Request(
        ScenarioSpec? spec = null,
        Func<CancellationToken, Task>? act = null,
        Func<CancellationToken, Task>? wait = null,
        Func<CancellationToken, Task>? restore = null,
        Func<CancellationToken, Task>? cleanup = null,
        Func<CancellationToken, Task>? preconditions = null,
        TimeSpan? waitTimeout = null,
        TimeSpan? restoreTimeout = null,
        CancellationToken external = default) =>
        new(
            spec ?? Spec(),
            preconditions ?? (_ => Task.CompletedTask),
            _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["state"] = "before" }),
            act ?? (_ => Task.CompletedTask),
            wait ?? (_ => Task.CompletedTask),
            _ => Task.FromResult("проба: ok"),
            (before, after) => (before["state"] == after["state"], "совпадает"),
            restore ?? (_ => Task.CompletedTask),
            cleanup ?? (_ => Task.CompletedTask),
            waitTimeout,
            restoreTimeout,
            external);

    [Fact]
    public async Task HappyPath_AllStepsOk_JournalCompleted()
    {
        var dir = TempDir();
        try
        {
            var journal = new RunJournalStore(dir);
            var result = await new TestRunner().RunAsync(Request(), journal: journal);

            Assert.Equal(TestRunStatus.Passed, result.Status);
            Assert.Equal(RestoreOutcome.Ok, result.RestoreOutcome);
            Assert.True(result.CleanupVerified);
            Assert.Null(result.FailureStage);
            Assert.Equal(
                ["предусловия", "исходный снимок", "действие", "ожидание", "проба", "сравнение", "восстановление", "проверка очистки"],
                result.Steps.Select(s => s.Name));
            Assert.All(result.Steps, s => Assert.Equal(TestStepStatus.Ok, s.Status));
            Assert.All(result.Steps, s => Assert.True(s.At != default));
            Assert.Empty(journal.FindIncomplete());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ActionThrows_RestoreRunsInFinally_SeparateRestoreField()
    {
        var restoreCalled = false;
        var result = await new TestRunner().RunAsync(Request(
            act: _ => throw new InvalidOperationException("действие упало"),
            restore: _ => { restoreCalled = true; return Task.CompletedTask; }));

        Assert.True(restoreCalled, "восстановление выполнено при исключении действия");
        Assert.Equal(TestRunStatus.Failed, result.Status);
        Assert.Equal(TestRunStage.Action, result.FailureStage);
        Assert.Equal(RestoreOutcome.Ok, result.RestoreOutcome); // отдельное поле
        Assert.Contains(result.Steps, s => s.Name == "восстановление" && s.Status == TestStepStatus.Ok);
        Assert.Contains("действие упало", result.FailureDetail);
    }

    [Fact]
    public async Task CancelledDuringAction_RestoreRuns_WithNonCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        var restoreTokenCancelled = true;
        var result = await new TestRunner().RunAsync(Request(
            act: async ct =>
            {
                await cts.CancelAsync();
                await Task.Delay(50, ct); // шаг действия отменяется
            },
            restore: ct =>
            {
                restoreTokenCancelled = ct.IsCancellationRequested;
                return Task.CompletedTask;
            },
            external: cts.Token));

        Assert.False(restoreTokenCancelled, "восстановление получает не отменяемый токен");
        Assert.Equal(TestRunStatus.Failed, result.Status);
        Assert.Equal(TestRunStage.Action, result.FailureStage);
        Assert.Contains("отменено", result.FailureDetail);
        Assert.Equal(RestoreOutcome.Ok, result.RestoreOutcome);
    }

    [Fact]
    public async Task RestoreHangs_SeparateTimeout_TimedOut()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await new TestRunner().RunAsync(Request(
            act: _ => throw new InvalidOperationException("упало"),
            restore: _ => Task.Delay(TimeSpan.FromSeconds(30)), // зависает
            restoreTimeout: TimeSpan.FromMilliseconds(300)));
        sw.Stop();

        Assert.Equal(RestoreOutcome.TimedOut, result.RestoreOutcome);
        Assert.Equal(TestRunStatus.Failed, result.Status);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "прогон не ждёт восстановления вечно");
        Assert.Contains("таймаут", result.RestoreDetail);
    }

    [Fact]
    public async Task RestoreThrows_FailedOutcome_SeparateField()
    {
        var result = await new TestRunner().RunAsync(Request(
            restore: _ => throw new InvalidOperationException("восстановление упало")));

        Assert.Equal(RestoreOutcome.Failed, result.RestoreOutcome);
        Assert.Contains("восстановление упало", result.RestoreDetail);
        // Основной шаг прошёл, но восстановление упало → провал с этапом Restore.
        Assert.Equal(TestRunStatus.Failed, result.Status);
        Assert.Equal(TestRunStage.Restore, result.FailureStage);
    }

    [Fact]
    public async Task WaitTimeout_StepFails_RestoreStillRuns()
    {
        var restoreCalled = false;
        var result = await new TestRunner().RunAsync(Request(
            wait: ct => Task.Delay(TimeSpan.FromSeconds(30), ct),
            waitTimeout: TimeSpan.FromMilliseconds(300),
            restore: _ => { restoreCalled = true; return Task.CompletedTask; }));

        Assert.True(restoreCalled);
        Assert.Equal(TestRunStatus.Failed, result.Status);
        Assert.Equal(TestRunStage.Wait, result.FailureStage);
        Assert.Contains("таймаут", result.FailureDetail);
    }

    [Fact]
    public async Task PreconditionsFail_Skipped_NoChanges_NoRestore()
    {
        var restoreCalled = false;
        var dir = TempDir();
        try
        {
            var journal = new RunJournalStore(dir);
            var result = await new TestRunner().RunAsync(Request(
                preconditions: _ => throw new InvalidOperationException("нет условия"),
                restore: _ => { restoreCalled = true; return Task.CompletedTask; }),
                journal: journal);

            Assert.False(restoreCalled, "изменений не было — восстановление не требуется");
            Assert.Equal(TestRunStatus.Skipped, result.Status);
            Assert.Equal(RestoreOutcome.NotRequired, result.RestoreOutcome);
            Assert.Empty(journal.FindIncomplete()); // журнал не создавался
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task FailedRun_LeavesIncompleteJournal_ProposalShowsDiff()
    {
        var dir = TempDir();
        try
        {
            var journal = new RunJournalStore(dir);
            var result = await new TestRunner().RunAsync(Request(
                act: _ => throw new InvalidOperationException("упало")),
                journal: journal);
            Assert.Equal(TestRunStatus.Failed, result.Status);

            var incomplete = journal.FindIncomplete();
            var record = Assert.Single(incomplete);
            Assert.Equal("T99", record.ScenarioId);
            Assert.Equal("before", record.Baseline["state"]);

            // Предложение сверки при следующем старте: различия видны, журнал не перезаписан.
            var proposal = RunJournalStore.Propose(record,
                new Dictionary<string, string> { ["state"] = "after", ["new"] = "x" });
            Assert.Contains(proposal.Changed, c => c.Contains("state"));
            Assert.Contains(proposal.Added, a => a == "new");
            Assert.Contains("не перезаписываются", proposal.Text);
            Assert.Single(journal.FindIncomplete()); // журнал остался незавершённым
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task SuccessfulRun_JournalMarkedCompleted()
    {
        var dir = TempDir();
        try
        {
            var journal = new RunJournalStore(dir);
            await new TestRunner().RunAsync(Request(), journal: journal);
            Assert.Empty(journal.FindIncomplete());
            var files = Directory.GetFiles(dir, "*.json");
            Assert.Single(files);
            Assert.Contains("\"completed\"", File.ReadAllText(files[0]));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RingBuffer_CapsAt500_EvictsOldest()
    {
        var ring = new OperationRingBuffer();
        for (var i = 0; i < OperationRingBuffer.Capacity + 100; i++)
            ring.Add(new TestStepEntry("T99", i, $"шаг-{i}", DateTimeOffset.UtcNow, TestStepStatus.Ok, null));

        Assert.Equal(OperationRingBuffer.Capacity, ring.Count);
        var entries = ring.Entries;
        Assert.Equal("шаг-100", entries[0].Name); // старые вытеснены
        Assert.Equal("шаг-599", entries[^1].Name);
    }

    [Fact]
    public async Task StepDetail_Masked_SecretNotInJournal()
    {
        var result = await new TestRunner().RunAsync(Request(
            act: _ => throw new InvalidOperationException("не удалось подключиться token=Sup3rSecretValue123456789")));

        var detail = result.Steps.First(s => s.Name == "действие").Detail;
        Assert.NotNull(detail);
        Assert.DoesNotContain("Sup3rSecretValue123456789", detail);
    }

    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "BypassTrayRunner-" + Guid.NewGuid().ToString("N"));
}