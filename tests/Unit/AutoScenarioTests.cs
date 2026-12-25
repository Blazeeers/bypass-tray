using BypassTray.Application.Testing;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Авто-сценарии испытаний T02..T07, T15, T16, T19 через TestRunner:
/// каждый сценарий проходит полный цикл и завершается Passed.
/// </summary>
public class AutoScenarioTests
{
    private static readonly TestRunner Runner = new();

    [Fact]
    public Task T02_FragmentedFrames_BadToken_IncompatibleApi() =>
        RunAndAssert(AutoScenarios.T02());

    [Fact]
    public Task T03_EventGap_AndInstanceRestart() =>
        RunAndAssert(AutoScenarios.T03());

    [Fact]
    public Task T04_DoubleStart_LostResponse() =>
        RunAndAssert(AutoScenarios.T04());

    [Fact]
    public Task T05_CreateAandB_ModifyA_Restart() =>
        RunAndAssert(AutoScenarios.T05());

    [Fact]
    public Task T06_ConcurrentEdit_StaleRevision() =>
        RunAndAssert(AutoScenarios.T06());

    [Fact]
    public Task T07_Manual_Profile_Automatic() =>
        RunAndAssert(AutoScenarios.T07());

    [Fact]
    public Task T15_BadSignature_DoesNotChangeWorkingData() =>
        RunAndAssert(AutoScenarios.T15());

    [Fact]
    public Task T16_CancelJob_NoBackgroundGraphPolling() =>
        RunAndAssert(AutoScenarios.T16());

    [Fact]
    public Task T19_200Calls_NoAccumulation() =>
        RunAndAssert(AutoScenarios.T19());

    private static async Task RunAndAssert(ScenarioRunRequest request)
    {
        var result = await Runner.RunAsync(request);
        Assert.True(
            result.Status == TestRunStatus.Passed,
            $"{request.Spec.Id}: {result.Status}, этап {result.FailureStage}, {result.FailureDetail}; шаги: "
            + string.Join("; ", result.Steps.Select(s => $"{s.Name}={s.Status}:{s.Detail}")));
        Assert.True(result.RestoreOutcome is RestoreOutcome.Ok or RestoreOutcome.NotRequired,
            $"восстановление: {result.RestoreOutcome} ({result.RestoreDetail})");
        Assert.True(result.CleanupVerified);
    }
}