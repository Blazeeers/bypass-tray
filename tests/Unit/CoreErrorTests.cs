using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;
using Xunit;

namespace BypassTray.Unit;

public class CoreErrorTests
{
    private static RpcErrorInfo Error(int code, string kind, string message, JsonObject? data = null) =>
        new(code, message, data ?? new JsonObject { ["kind"] = kind });

    [Theory]
    [InlineData(-32002, "BUSY", CoreErrorCategory.Busy, "занят")]
    [InlineData(-32003, "STALE_REVISION", CoreErrorCategory.StaleRevision, "устарела")]
    [InlineData(-32004, "PERMISSION_DENIED", CoreErrorCategory.PermissionDenied, "прав")]
    [InlineData(-32007, "OUTCOME_UNKNOWN", CoreErrorCategory.OutcomeUnknown, "неизвестен")]
    [InlineData(-32011, "FEATURE_UNAVAILABLE", CoreErrorCategory.FeatureUnavailable, "недоступна")]
    [InlineData(-32001, "API_INCOMPATIBLE", CoreErrorCategory.ApiIncompatible, "версия API")]
    public void ErrorCode_MapsToRussianMessageAndCategory(int code, string kind, CoreErrorCategory category, string fragment)
    {
        var info = CoreErrorClassifier.Classify(Error(code, kind, "raw"));
        Assert.Equal(category, info.Category);
        Assert.Contains(fragment, info.Message);
    }

    [Fact]
    public void ApiIncompatible_ShowsSupportedVersions()
    {
        var data = new JsonObject
        {
            ["kind"] = "API_INCOMPATIBLE",
            ["detail"] = new JsonObject { ["supported_versions"] = new JsonArray(2, 3) },
        };
        var info = CoreErrorClassifier.Classify(new RpcErrorInfo(-32001, "Нет общей версии", data));
        Assert.Equal([2, 3], info.SupportedVersions);
        Assert.Contains("2, 3", info.Message);
    }

    [Fact]
    public void NestedData_ExtractsReasonCodeAndReason()
    {
        var data = new JsonObject
        {
            ["kind"] = "VERIFY_FAILED",
            ["detail"] = new JsonObject
            {
                ["reason_code"] = "bad_signature",
                ["reason"] = "подпись не совпадает",
                ["detail"] = "key_id mismatch",
            },
        };
        var info = CoreErrorClassifier.Classify(new RpcErrorInfo(-32010, "проверка", data));
        Assert.Equal("bad_signature", info.ReasonCode);
        Assert.Equal("подпись не совпадает", info.Reason);
        Assert.Equal("key_id mismatch", info.Detail);
        Assert.Contains("подпись не совпадает", info.Message);
    }

    [Fact]
    public void FeatureUnavailable_IsActionLimitationNotGeneralFailure()
    {
        var info = CoreErrorClassifier.Classify(Error(-32011, "FEATURE_UNAVAILABLE", "raw"));
        Assert.Contains("ограничение действия", info.Message);
        Assert.Equal(CoreErrorCategory.FeatureUnavailable, info.Category);
    }

    [Fact]
    public void UnknownCode_KeepsRawMessage()
    {
        var info = CoreErrorClassifier.Classify(new RpcErrorInfo(-99999, "странный сбой", null));
        Assert.Equal(CoreErrorCategory.Unknown, info.Category);
        Assert.Equal("странный сбой", info.Message);
    }

    [Fact]
    public void KindInData_TakesPrecedenceOverCode()
    {
        // код -32002, но kind в данных — STALE_REVISION: верим стабильному kind
        var info = CoreErrorClassifier.Classify(Error(-32002, "STALE_REVISION", "raw"));
        Assert.Equal(CoreErrorCategory.StaleRevision, info.Category);
    }
}

public class OperationIdTests
{
    [Fact]
    public void NewIds_AreUniqueGuids()
    {
        var ids = new HashSet<string>();
        for (var i = 0; i < 1000; i++)
        {
            var id = OperationIds.New();
            Assert.True(Guid.TryParse(id, out _));
            Assert.True(ids.Add(id), $"дубликат operation_id: {id}");
        }
    }
}

public class ReconnectPolicyTests
{
    [Theory]
    [InlineData(0.0)]
    [InlineData(0.5)]
    [InlineData(0.999)]
    public void Delay_StaysWithinHalfTo15Seconds(double random)
    {
        var policy = new ReconnectPolicy(() => random);
        for (var attempt = 0; attempt <= 20; attempt++)
        {
            var delay = policy.NextDelay(attempt);
            Assert.InRange(delay.TotalSeconds, ReconnectPolicy.MinDelaySeconds, ReconnectPolicy.MaxDelaySeconds);
        }
    }

    [Fact]
    public void Delay_GrowsExponentially_ThenSaturates()
    {
        var policy = new ReconnectPolicy(() => 0.0);
        // при random=0 задержка = 0.5 * (0.5 + 0) = 0.25 → clamp 0.5; растёт до потолка 15
        Assert.Equal(0.5, policy.NextDelay(0).TotalSeconds, 3);
        Assert.Equal(1.0, policy.NextDelay(2).TotalSeconds, 3); // 0.5*4*0.5 = 1.0
        // Потолок 15 с достигается при большой базовой задержке и верхнем разбросе.
        var saturated = new ReconnectPolicy(() => 0.999);
        Assert.Equal(15.0, saturated.NextDelay(10).TotalSeconds, 3);
    }

    [Fact]
    public void Delay_HasJitter()
    {
        var low = new ReconnectPolicy(() => 0.0);
        var high = new ReconnectPolicy(() => 0.999);
        Assert.NotEqual(low.NextDelay(3).TotalSeconds, high.NextDelay(3).TotalSeconds);
    }
}

public class EventStoreTests
{
    [Fact]
    public void SequentialEvents_Accepted()
    {
        var store = new EventStore();
        Assert.Equal(EventStoreOutcome.Accepted, store.Append("inst", 1));
        Assert.Equal(EventStoreOutcome.Accepted, store.Append("inst", 2));
        Assert.Equal(2, store.LastSeq);
        Assert.Equal(2, store.Count);
    }

    [Fact]
    public void Duplicate_NotReapplied()
    {
        var store = new EventStore();
        store.Append("inst", 5);
        Assert.Equal(EventStoreOutcome.Duplicate, store.Append("inst", 5));
        Assert.Equal(EventStoreOutcome.Duplicate, store.Append("inst", 4));
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public void Gap_Detected()
    {
        var store = new EventStore();
        store.Append("inst", 1);
        Assert.Equal(EventStoreOutcome.GapDetected, store.Append("inst", 3));
    }

    [Fact]
    public void InstanceChange_Detected()
    {
        var store = new EventStore();
        store.Append("inst-a", 1);
        Assert.Equal(EventStoreOutcome.InstanceChanged, store.Append("inst-b", 2));
    }

    [Fact]
    public void Reset_ClearsCursors()
    {
        var store = new EventStore();
        store.Append("inst", 7);
        store.Reset("inst", 100);
        Assert.Equal(100, store.LastSeq);
        Assert.Equal(EventStoreOutcome.Accepted, store.Append("inst", 101));
    }
}