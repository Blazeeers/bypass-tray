using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Разбор core.health и сравнение capture_mode с platform.resources.</summary>
public class ReadinessModelTests
{
    /// <summary>Структура core.health как в docs/lab-status.txt (реальный вывод демона).</summary>
    private static JsonObject LabHealth() => JsonNode.Parse("""
    {
      "status": "ok",
      "version": "dev",
      "instance_id": "10fe589a0bab5c47",
      "config_missing": ["mode", "active_profile", "catalog"],
      "executor": { "generation": 0, "path": "unknown", "path_measured_at": "", "path_stale": true, "probe_cycles": 0, "ready": false },
      "platform": {
        "available": true,
        "resources": [
          { "enabled": true, "owner": "foreign", "resource": "system_proxy" },
          { "enabled": false, "resource": "autostart" },
          { "enabled": false, "error": "operation not permitted", "resource": "tun" }
        ]
      },
      "readiness": { "api": true, "config": false, "diagnostics_worker": true, "executor": false, "http_path": false, "session": false, "storage": true, "worker": true },
      "session": { "generation": 0, "observation": "state", "state": "stopped" }
    }
    """)!.AsObject();

    [Fact]
    public void Health_SeparateStatusViews_EachValueOwnView()
    {
        var report = ReadinessReport.TryBuild(LabHealth());
        Assert.NotNull(report);

        // Каждое значение — свой StatusView (подпись + символ + цвет).
        Assert.Equal(6, report!.Items.Count);
        Assert.Equal("Демон", report.Items[0].Name);
        Assert.Equal(StatusKind.Ok, report.Items[0].Kind);
        Assert.Equal("Хранилище", report.Items[1].Name);
        Assert.Equal(StatusKind.Ok, report.Items[1].Kind);
        Assert.Equal("Worker", report.Items[2].Name);
        Assert.Equal(StatusKind.Ok, report.Items[2].Kind);
        Assert.Equal("Конфигурация", report.Items[3].Name);
        Assert.Equal(StatusKind.Warn, report.Items[3].Kind);
        Assert.Contains("mode, active_profile, catalog", report.Items[3].Value);
        Assert.Equal("Исполнитель", report.Items[4].Name);
        Assert.Equal(StatusKind.Unknown, report.Items[4].Kind);
        Assert.Contains("устарело", report.Items[4].Value); // path_stale=true, срок 15 с
        Assert.Equal("Сеанс (готовность)", report.Items[5].Name);
        Assert.Equal(StatusKind.Off, report.Items[5].Kind); // stopped

        Assert.Equal("dev", report.Version);
        Assert.Equal("10fe589a0bab5c47", report.InstanceId);
        Assert.Contains("generation: 0", report.SessionDetail);
        Assert.Contains("observation: state", report.SessionDetail);
        Assert.Contains("http_path", report.ExecutorDetail);
    }

    [Fact]
    public void Health_Null_ReturnsNull() => Assert.Null(ReadinessReport.TryBuild(null));

    [Fact]
    public void Capture_TunUnavailable_TunSplitSelected_Warning()
    {
        var comparison = CaptureComparison.Build("tun_split", LabHealth());
        Assert.NotNull(comparison.Warning);
        Assert.Contains("Выбран capture_mode=tun_split", comparison.Warning);
        Assert.Contains("TUN недоступен", comparison.Warning);
        Assert.Contains("operation not permitted", comparison.Warning);
        Assert.Contains("часть через VPN, часть напрямую", comparison.TrafficText);
    }

    [Fact]
    public void Capture_TunFullSelected_TunUnavailable_Warning()
    {
        var comparison = CaptureComparison.Build("tun_full", LabHealth());
        Assert.NotNull(comparison.Warning);
        Assert.Contains("tun_full", comparison.Warning);
        Assert.Contains("прямой выход запрещён", comparison.TrafficText);
    }

    [Fact]
    public void Capture_ExistingProxy_NoTunWarning_ForeignOwnerIsLimitation()
    {
        var comparison = CaptureComparison.Build("existing_proxy", LabHealth());
        Assert.Null(comparison.Warning); // TUN не выбран — предупреждения нет
        Assert.NotNull(comparison.ProxyNote);
        Assert.Contains("занят другим владельцем", comparison.ProxyNote);
        Assert.Contains("ограничение платформы, не ошибка клиента", comparison.ProxyNote);
        Assert.Contains("только трафик приложений, использующих системный/локальный прокси", comparison.TrafficText);
    }

    [Fact]
    public void Capture_UnknownMode_NotSupported()
    {
        Assert.False(CaptureModes.IsSupported("wireguard"));
        Assert.False(CaptureModes.IsSupported(null));
        Assert.True(CaptureModes.IsSupported("existing_proxy"));
        Assert.True(CaptureModes.IsSupported("tun_split"));
        Assert.True(CaptureModes.IsSupported("tun_full"));
    }

    [Fact]
    public void Capture_TunEnabled_NoWarning()
    {
        var health = JsonNode.Parse("""
        { "platform": { "available": true, "resources": [ { "enabled": true, "resource": "tun" } ] } }
        """)!.AsObject();
        var comparison = CaptureComparison.Build("tun_split", health);
        Assert.Null(comparison.Warning);
    }
}