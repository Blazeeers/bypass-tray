using System.Diagnostics;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using BypassTray.Application.State;
using Xunit;

namespace BypassTray.Unit;

/// <summary>Сценарии шлюза на фейковом сервере: отказы рукопожатия, обрыв на start, resync.</summary>
public class FakeCoreGatewayTests
{
    private static CoreGateway CreateGateway(FakeCoreServer server) =>
        new(new SystemClock(), new ReconnectPolicy(() => 0.0), coreExePath: null);

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(50);
        Assert.True(condition(), $"условие не выполнено за {timeoutMs} мс");
    }

    [Fact]
    public async Task WrongToken_HandshakeFails_PermissionDenied()
    {
        using var server = new FakeCoreServer { RejectToken = true };
        var gateway = CreateGateway(server);
        var ex = await Assert.ThrowsAsync<CoreCallException>(
            () => gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None));
        Assert.Equal(CoreErrorCategory.PermissionDenied, ex.Error.Category);
        Assert.Contains("прав", ex.Error.Message);
        // Секрет (токен) не попадает в сообщение об ошибке.
        Assert.DoesNotContain(server.Token, ex.Error.Message);
    }

    [Fact]
    public async Task ApiIncompatible_ShowsSupportedVersions()
    {
        using var server = new FakeCoreServer { IncompatibleApi = true };
        var gateway = CreateGateway(server);
        var ex = await Assert.ThrowsAsync<CoreCallException>(
            () => gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None));
        Assert.Equal(CoreErrorCategory.ApiIncompatible, ex.Error.Category);
        Assert.Equal([2], ex.Error.SupportedVersions);
        Assert.Contains("2", ex.Error.Message);
    }

    [Fact]
    public async Task DaemonNotRunning_ThrowsWithProposalNull_WhenNoExe()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), "BypassTrayEmpty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            var gateway = CreateGateway(new FakeCoreServer()); // endpoint не пишем в emptyDir
            var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
                () => gateway.ConnectAsync(emptyDir, emptyDir, CancellationToken.None));
            Assert.Null(ex.Proposal);
        }
        finally
        {
            Directory.Delete(emptyDir, true);
        }
    }

    [Fact]
    public async Task HappyPath_Connects_SnapshotAndInvoke()
    {
        using var server = new FakeCoreServer();
        var gateway = CreateGateway(server);
        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);

        Assert.True(gateway.IsConnected);
        var snapshot = gateway.CurrentSnapshot;
        Assert.Equal("inst-1", snapshot.InstanceId);
        Assert.Equal(5L, snapshot.EventSeq);
        Assert.Equal(1L, snapshot.Revision);
        Assert.NotEmpty(snapshot.Capabilities);
        Assert.False(snapshot.IsStale);

        // Изменяющий вызов: operation_id генерируется до отправки.
        var result = await gateway.InvokeAsync("connection.start",
            new JsonObject { ["expected_config_rev"] = 1 }, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(1, server.StartCalls);
        var sentOperationId = Assert.Single(server.StartOperationIds);
        Assert.True(Guid.TryParse(sentOperationId, out _), "operation_id — GUID");

        await gateway.DisconnectAsync(CancellationToken.None);
        Assert.False(gateway.IsConnected);
    }

    [Fact]
    public async Task DisconnectOnStart_NoRepeatWithNewOperationId()
    {
        using var server = new FakeCoreServer { DropConnectionStart = true };
        var gateway = CreateGateway(server);
        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);

        // Вызов рвётся: соединение закрывается в момент start.
        await Assert.ThrowsAsync<CoreCallException>(async () =>
            await gateway.InvokeAsync("connection.start",
                new JsonObject { ["expected_config_rev"] = 1 }, CancellationToken.None));

        // Снимок помечен устаревшим, шлюз переподключается сам.
        await WaitForAsync(() => gateway.State == CoreConnectionState.Connected);
        Assert.True(gateway.IsConnected);

        // Повторной команды connection.start с новым operation_id НЕ было.
        Assert.Equal(1, server.StartCalls);
        Assert.Single(server.StartOperationIds);

        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ResyncRequired_RefreshesSnapshotAndResubscribes()
    {
        using var server = new FakeCoreServer { ResyncFirstSubscribe = true };
        var gateway = CreateGateway(server);
        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);

        Assert.True(gateway.IsConnected);
        Assert.Equal(2, server.SubscribeCalls); // первая — RESYNC_REQUIRED, вторая — успех
        Assert.Equal(2, server.StateGetCalls); // переснимок после RESYNC_REQUIRED

        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task InstanceChange_TriggersResync()
    {
        using var server = new FakeCoreServer();
        var gateway = CreateGateway(server);
        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);
        Assert.Equal("inst-1", gateway.CurrentSnapshot.InstanceId);

        // Событие в порядке: seq 6 после event_seq 5 — принято.
        server.SendEvent("inst-1", 6);
        await WaitForAsync(() => gateway.CurrentSnapshot.EventSeq == 6L);

        // Событие с другим instance_id — смена процесса демона: переснимок и переподписка.
        server.InstanceId = "inst-2";
        server.SendEvent("inst-2", 7);
        await WaitForAsync(() => gateway.CurrentSnapshot.InstanceId == "inst-2");
        Assert.True(gateway.IsConnected);

        await gateway.DisconnectAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ConnectAsync_LiveCore_DoesNotTouchComponentsDirectory()
    {
        using var server = new FakeCoreServer();
        var componentsDir = Path.Combine(Path.GetTempPath(), "BypassTrayComp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(componentsDir, "xray"));
        Directory.CreateDirectory(Path.Combine(componentsDir, "sing-box"));
        File.WriteAllText(Path.Combine(componentsDir, "xray", "xray.exe"), "new-xray");
        File.WriteAllText(Path.Combine(componentsDir, "sing-box", "sing-box.exe"), "new-singbox");
        File.WriteAllText(Path.Combine(server.DataDir, "nodes.json"), "{\"new\":true}");
        try
        {
            // В рабочем каталоге компонентов лежат старые копии: подключение к живому
            // демону не должно переписывать файлы и не должно ничего там создавать.
            var stage = Path.Combine(server.DataDir, "core-components");
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, "xray.exe"), "old-xray");
            File.WriteAllText(Path.Combine(stage, "sing-box.exe"), "old-singbox");
            File.WriteAllText(Path.Combine(stage, "nodes.json"), "{\"old\":true}");

            var gateway = CreateGateway(server);
            await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None, componentsDir);

            Assert.True(gateway.IsConnected);
            Assert.Equal("old-xray", File.ReadAllText(Path.Combine(stage, "xray.exe")));
            Assert.Equal("old-singbox", File.ReadAllText(Path.Combine(stage, "sing-box.exe")));
            Assert.Equal("{\"old\":true}", File.ReadAllText(Path.Combine(stage, "nodes.json")));
            Assert.Equal(3, Directory.GetFiles(stage).Length);
            await gateway.DisconnectAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(componentsDir, true);
        }
    }

    [Fact]
    public async Task RelaunchDaemon_LockedComponents_FailsWithReason_NoLaunch()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTrayRelaunch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, DaemonLauncher.ExeFileName);
        File.WriteAllText(exe, "stub");
        var componentsDir = Path.Combine(dir, "components");
        Directory.CreateDirectory(Path.Combine(componentsDir, "xray"));
        Directory.CreateDirectory(Path.Combine(componentsDir, "sing-box"));
        var xraySrc = Path.Combine(componentsDir, "xray", "xray.exe");
        File.WriteAllText(xraySrc, "xray-content");
        File.WriteAllText(Path.Combine(componentsDir, "sing-box", "sing-box.exe"), "singbox-content");
        try
        {
            var gateway = new CoreGateway(new SystemClock(), coreExePath: exe);
            // ConnectAsync фиксирует каталоги и падает (endpoint.json нет) — штатно.
            await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
                () => gateway.ConnectAsync(dir, dir, CancellationToken.None, componentsDir));

            using var lockStream = new FileStream(xraySrc, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
                () => gateway.RelaunchDaemonAsync(CancellationToken.None));

            // Причина наблюдаема и понятна; запуск не начинается, -components не передаётся.
            Assert.Contains("xray.exe", ex.Message);
            Assert.Null(ex.Proposal);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ConnectAsync_DaemonNotRunning_ProposalShowsRealComponentsCommand()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTrayProposal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, DaemonLauncher.ExeFileName);
        File.WriteAllText(exe, "stub");
        var componentsDir = Path.Combine(dir, "components");
        Directory.CreateDirectory(Path.Combine(componentsDir, "xray"));
        Directory.CreateDirectory(Path.Combine(componentsDir, "sing-box"));
        File.WriteAllText(Path.Combine(componentsDir, "xray", "xray.exe"), "xray-content");
        File.WriteAllText(Path.Combine(componentsDir, "sing-box", "sing-box.exe"), "singbox-content");
        try
        {
            var gateway = new CoreGateway(new SystemClock(), coreExePath: exe);
            var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
                () => gateway.ConnectAsync(dir, dir, CancellationToken.None, componentsDir));

            // Диалог показывает настоящую команду: -components и путь будущего набора.
            Assert.NotNull(ex.Proposal);
            var display = ex.Proposal!.DisplayArguments;
            Assert.Contains("-components", display);
            Assert.Contains(Path.Combine(dir, "core-components"), display);

            // Предложение не готовит файлы: каталог набора не создан, источники не скопированы.
            Assert.False(Directory.Exists(Path.Combine(dir, "core-components")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task ConnectAsync_DaemonNotRunning_NoComponentsArg_WhenComponentsDirectoryEmpty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "BypassTrayProposalEmpty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, DaemonLauncher.ExeFileName);
        File.WriteAllText(exe, "stub");
        try
        {
            var gateway = new CoreGateway(new SystemClock(), coreExePath: exe);
            var ex = await Assert.ThrowsAsync<CoreDaemonNotRunningException>(
                () => gateway.ConnectAsync(dir, dir, CancellationToken.None));

            Assert.NotNull(ex.Proposal);
            Assert.DoesNotContain("-components", ex.Proposal!.DisplayArguments);
            Assert.False(Directory.Exists(Path.Combine(dir, "core-components")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task StaleSnapshot_BlocksMutatingCalls()
    {
        using var server = new FakeCoreServer { DropConnectionStart = true };
        var gateway = CreateGateway(server);
        await gateway.ConnectAsync(server.DataDir, server.DataDir, CancellationToken.None);

        await Assert.ThrowsAsync<CoreCallException>(async () =>
            await gateway.InvokeAsync("connection.start",
                new JsonObject { ["expected_config_rev"] = 1 }, CancellationToken.None));

        // Пока идёт переподключение, изменяющие действия запрещены (снимок устарел).
        if (gateway.State == CoreConnectionState.Stale)
        {
            Assert.True(gateway.CurrentSnapshot.IsStale);
            await Assert.ThrowsAsync<CoreNotConnectedException>(async () =>
                await gateway.InvokeAsync("connection.start",
                    new JsonObject { ["expected_config_rev"] = 1 }, CancellationToken.None));
        }

        await gateway.DisconnectAsync(CancellationToken.None);
    }
}