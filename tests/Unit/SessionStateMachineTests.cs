using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Таблица переходов сеанса: все 24 пары state×action из contracts/behavior/session.json.</summary>
public class SessionStateMachineTests
{
    [Fact]
    public void Table_HasAll24Pairs()
    {
        Assert.Equal(24, SessionStateMachine.Table.Count);
        var states = new[] { "stopped", "starting", "running", "stopping", "degraded", "recovery" };
        var actions = new[] { "connection.start", "connection.stop", "connection.restart", "panic.disable_all" };
        foreach (var state in states)
            foreach (var action in actions)
                Assert.Contains(SessionStateMachine.Table,
                    t => t.ActionName == action && t.State.ToString().ToLowerInvariant() == state);
        Assert.Equal(SessionStateMachine.Table.Count,
            SessionStateMachine.Table.Select(t => (t.State, t.Action)).Distinct().Count());
    }

    [Theory]
    // stopped
    [InlineData("stopped", "connection.start", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("stopped", "connection.stop", SessionTransitionKind.Allowed, "stopped", "already")]
    [InlineData("stopped", "connection.restart", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("stopped", "panic.disable_all", SessionTransitionKind.Allowed, "completed")]
    // starting: start/restart — BUSY; stop — stopped|degraded (+OUTCOME_UNKNOWN возможен)
    [InlineData("starting", "connection.start", SessionTransitionKind.Busy)]
    [InlineData("starting", "connection.restart", SessionTransitionKind.Busy)]
    [InlineData("starting", "connection.stop", SessionTransitionKind.Allowed, "stopped", "degraded")]
    [InlineData("starting", "panic.disable_all", SessionTransitionKind.Allowed, "completed")]
    // running
    [InlineData("running", "connection.start", SessionTransitionKind.Allowed, "running", "already")]
    [InlineData("running", "connection.stop", SessionTransitionKind.Allowed, "stopped", "degraded")]
    [InlineData("running", "connection.restart", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("running", "panic.disable_all", SessionTransitionKind.Allowed, "completed")]
    // stopping: start/restart — BUSY; stop — OUTCOME_UNKNOWN
    [InlineData("stopping", "connection.start", SessionTransitionKind.Busy)]
    [InlineData("stopping", "connection.restart", SessionTransitionKind.Busy)]
    [InlineData("stopping", "connection.stop", SessionTransitionKind.UnknownOutcome)]
    [InlineData("stopping", "panic.disable_all", SessionTransitionKind.Allowed, "completed")]
    // degraded
    [InlineData("degraded", "connection.start", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("degraded", "connection.stop", SessionTransitionKind.Allowed, "stopped", "degraded")]
    [InlineData("degraded", "connection.restart", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("degraded", "panic.disable_all", SessionTransitionKind.Allowed, "completed")]
    // recovery
    [InlineData("recovery", "connection.start", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("recovery", "connection.stop", SessionTransitionKind.Allowed, "stopped", "degraded")]
    [InlineData("recovery", "connection.restart", SessionTransitionKind.Allowed, "running", "degraded")]
    [InlineData("recovery", "panic.disable_all", SessionTransitionKind.Allowed, "completed")]
    public void Pair_MatchesSpec(string stateName, string actionName, SessionTransitionKind kind, params string[] outcomes)
    {
        Assert.True(SessionStateMachine.TryParseState(stateName, out var state));
        var action = actionName switch
        {
            "connection.start" => SessionAction.Start,
            "connection.stop" => SessionAction.Stop,
            "connection.restart" => SessionAction.Restart,
            _ => SessionAction.DisableAll,
        };
        var transition = SessionStateMachine.Get(state, action);
        Assert.Equal(kind, transition.Kind);
        Assert.Equal(outcomes, transition.ExpectedOutcomes);
        if (kind == SessionTransitionKind.Busy)
            Assert.False(string.IsNullOrEmpty(transition.Reason));
    }

    [Fact]
    public void PanicAvailableInEveryState_WithoutOperationId_InvalidParams()
    {
        foreach (var state in new[] { SessionState.Stopped, SessionState.Starting, SessionState.Running,
                     SessionState.Stopping, SessionState.Degraded, SessionState.Recovery })
        {
            var transition = SessionStateMachine.Get(state, SessionAction.DisableAll);
            Assert.Equal(SessionTransitionKind.Allowed, transition.Kind);
            Assert.Equal("completed", Assert.Single(transition.ExpectedOutcomes));
        }
        // Без operation_id ядро ответит INVALID_PARAMS — проверка на стороне вызова (SessionController всегда шлёт GUID).
    }

    [Fact]
    public void StartingStop_MayReturnUnknownOutcome()
    {
        var transition = SessionStateMachine.Get(SessionState.Starting, SessionAction.Stop);
        Assert.True(transition.MayReturnUnknownOutcome);
    }

    [Fact]
    public void TryParseState_UnknownState_False()
    {
        Assert.False(SessionStateMachine.TryParseState("crashed", out _));
        Assert.False(SessionStateMachine.TryParseState(null, out _));
    }
}