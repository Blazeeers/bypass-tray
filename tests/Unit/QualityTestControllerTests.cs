using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Сценарий quality.test: цели, подтверждение расхода, опрос до терминального состояния, отмена.</summary>
public class QualityTestControllerTests
{
    private static QualityTestController Create(FakeGateway gateway) =>
        new(gateway, new SystemClock());

    [Fact]
    public async Task TargetsEmpty_NotConfigured_NoTestSent()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "settings.get"
                ? Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["settings"] = new JsonObject { ["quality_test_targets"] = new JsonArray() },
                })
                : Task.FromResult<JsonNode?>(new JsonObject { ["state"] = "running" }),
        };
        var controller = Create(gateway);

        var result = await controller.StartAsync(null, "small", null, CancellationToken.None);
        Assert.Equal(QualityTestOutcome.NotConfigured, result.Outcome);
        Assert.Contains("quality_test_targets", result.Message);
        Assert.Equal(0, gateway.InvokeCount("quality.test")); // тест не запущен
    }

    [Fact]
    public async Task Start_Running_PollUntilDone()
    {
        var statusCalls = 0;
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["settings"] = new JsonObject
                    {
                        ["quality_test_targets"] = new JsonArray("https://example.com/probe"),
                    },
                }),
                "quality.test" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    // 1-й вызов (start) и 2-й (status) — running; 3-й — done.
                    ["state"] = Interlocked.Increment(ref statusCalls) >= 3 ? "done" : "running",
                    ["steady_bps"] = 2048.0,
                    ["ttfb_ms"] = 120,
                    ["bytes_charged"] = 4096,
                    ["confidence"] = "high",
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var controller = Create(gateway);

        var start = await controller.StartAsync(null, "small", null, CancellationToken.None);
        Assert.Equal(QualityTestOutcome.Running, start.Outcome);

        var finish = await controller.WaitForTerminalAsync(CancellationToken.None);
        Assert.Equal(QualityTestOutcome.Completed, finish.Outcome);
        Assert.Contains("steady: 2 КБ/с", finish.Message);
        Assert.Contains("достоверность: high", finish.Message);
    }

    [Fact]
    public async Task Cancel_StopsTest()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, parameters) => method switch
            {
                "settings.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["settings"] = new JsonObject
                    {
                        ["quality_test_targets"] = new JsonArray("https://example.com/probe"),
                    },
                }),
                "quality.test" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["state"] = parameters?["action"]?.GetValue<string>() == "cancel" ? "cancelled" : "running",
                }),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var controller = Create(gateway);

        var start = await controller.StartAsync(null, "small", null, CancellationToken.None);
        Assert.Equal(QualityTestOutcome.Running, start.Outcome);

        var cancel = await controller.CancelAsync(CancellationToken.None);
        Assert.Equal(QualityTestOutcome.Cancelled, cancel.Outcome);
        Assert.Contains("отменён", cancel.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_TwoConcurrentCalls_SecondRejected()
    {
        using var gate = new SemaphoreSlim(0, 1);
        var gateway = new FakeGateway
        {
            InvokeHandler = async (method, _) =>
            {
                if (method == "settings.get")
                    return new JsonObject
                    {
                        ["settings"] = new JsonObject
                        {
                            ["quality_test_targets"] = new JsonArray("https://example.com/probe"),
                        },
                    };
                if (method == "quality.test")
                {
                    await gate.WaitAsync();
                    return new JsonObject { ["state"] = "running" };
                }
                return new JsonObject { ["ok"] = true };
            },
        };
        var controller = Create(gateway);

        var first = controller.StartAsync(null, "small", null, CancellationToken.None);
        await WaitForAsync(() => gateway.InvokeCount("quality.test") == 1);
        var second = await controller.StartAsync(null, "small", null, CancellationToken.None);
        Assert.Equal(QualityTestOutcome.Error, second.Outcome);
        Assert.Contains("уже выполняется", second.Message);

        gate.Release();
        await first;
        Assert.Equal(1, gateway.InvokeCount("quality.test"));
    }

    [Fact]
    public void EstimateText_Modes()
    {
        Assert.Contains("64 КиБ", QualityTestController.EstimateText("small", null));
        Assert.Contains("2 МиБ", QualityTestController.EstimateText("extended", null));
        Assert.Contains("20 МиБ", QualityTestController.EstimateText("full", 1048576));
        Assert.Contains("2×лимит", QualityTestController.EstimateText("small", null));
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(10);
        Assert.True(condition(), $"условие не выполнено за {timeoutMs} мс");
    }
}