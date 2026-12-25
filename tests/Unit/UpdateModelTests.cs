using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using BypassTray.Application.Scenarios;
using BypassTray.Ipc.Endpoint;
using BypassTray.Ipc.Frames;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Сценарий экрана «Обновления»: апдейтер недоступен; policy.set; порядок
/// prepare/commit/abort ручной транзакции ядра; install без подписанного кандидата — пропуск;
/// VERIFY_FAILED с reason_code. Апдейтер — loopback TCP-сервер с кадрами протокола.
/// </summary>
public class UpdateModelTests : IDisposable
{
    private readonly FakeUpdaterServer _server = new();
    private readonly string _coreDir;

    public UpdateModelTests()
    {
        _coreDir = Path.Combine(Path.GetTempPath(), "BypassTrayUpd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_coreDir);
        _server.WriteEndpoint(Path.Combine(_coreDir, "updater"));
    }

    public void Dispose()
    {
        _server.Dispose();
        try
        {
            Directory.Delete(_coreDir, recursive: true);
        }
        catch (IOException)
        {
            // каталог может быть занят — не блокируем тест
        }
    }

    private UpdateModel CreateModel(FakeGateway? gateway = null) =>
        new(gateway ?? new FakeGateway(), new UpdaterClient(_coreDir, updaterExePath: null), new CallJournal());

    [Fact]
    public async Task UpdaterUnavailable_NoEndpointFile_ReportsNotRunning()
    {
        var emptyDir = Path.Combine(Path.GetTempPath(), "BypassTrayUpdEmpty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            var model = new UpdateModel(new FakeGateway(), new UpdaterClient(emptyDir, null), new CallJournal());
            var state = await model.ConnectAsync(CancellationToken.None);
            Assert.False(state.Connected);
            Assert.Contains("не запущен", state.Error);
            Assert.Null(state.LaunchProposal); // бинарь не указан — предложения запуска нет
        }
        finally
        {
            Directory.Delete(emptyDir, recursive: true);
        }
    }

    [Fact]
    public async Task PolicySet_SendsPolicyObject()
    {
        var model = CreateModel();
        var result = await model.SetPolicyAsync("auto", 12, true, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("mode=auto", result.Message);
        Assert.Equal("auto", _server.LastPolicySet?["mode"]?.GetValue<string>());
        Assert.Equal(12, _server.LastPolicySet?["interval_hours"]?.GetValue<int>());
        Assert.Equal(true, _server.LastPolicySet?["active_session_only"]?.GetValue<bool>());
    }

    [Fact]
    public async Task PolicySet_InvalidMode_RejectedLocally()
    {
        var model = CreateModel();
        var result = await model.SetPolicyAsync("weekly", 24, null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Null(_server.LastPolicySet);
    }

    [Fact]
    public async Task Check_ReturnsReleaseId()
    {
        var model = CreateModel();
        var result = await model.CheckAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("release_id: rel-1", result.Message);
    }

    [Fact]
    public async Task Install_NoReleaseId_RejectedLocally()
    {
        var model = CreateModel();
        var result = await model.InstallAsync("", "1.0.0", @"C:\kit", @"C:\cand", null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("release_id", result.Error);
        Assert.Null(_server.LastInstall); // без кандидата установка не отправляется
    }

    [Fact]
    public async Task Install_VerifyFailed_ReportsReasonCode()
    {
        _server.InstallError = (-32010, "VERIFY_FAILED", "подпись не совпала", "SIGNATURE_MISMATCH");
        var model = CreateModel();
        var result = await model.InstallAsync("rel-1", "1.0.0", @"C:\kit", @"C:\cand", null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("SIGNATURE_MISMATCH", result.Error);
    }

    [Fact]
    public async Task Rollback_SendsKitDir()
    {
        var model = CreateModel();
        var result = await model.RollbackAsync(@"C:\kit", "tx-1", CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(@"C:\kit", _server.LastRollback?["kit_dir"]?.GetValue<string>());
        Assert.Equal("tx-1", _server.LastRollback?["transaction_id"]?.GetValue<string>());
    }

    [Fact]
    public async Task CoreTransaction_PrepareCommitOrder()
    {
        var gateway = new FakeGateway();
        var model = CreateModel(gateway);
        var prepare = await model.PrepareUpdateAsync("tx-1", true, CancellationToken.None);
        var commit = await model.CommitUpdateAsync("tx-1", CancellationToken.None);
        Assert.True(prepare.Success);
        Assert.True(commit.Success);
        var methods = gateway.Calls.Select(c => c.Method).ToList();
        Assert.Equal(["core.prepare_update", "core.commit_update"], methods);
        Assert.Equal("tx-1", gateway.Calls[0].Parameters?["transaction_id"]?.GetValue<string>());
        Assert.Equal(true, gateway.Calls[0].Parameters?["allow_interrupt"]?.GetValue<bool>());
    }

    [Fact]
    public async Task CoreTransaction_Abort_WithoutPrepare_Reported()
    {
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, _) => method == "core.abort_update"
                ? Task.FromException<JsonNode?>(new BypassTray.Application.Core.CoreCallException(
                    new BypassTray.Application.Core.CoreErrorInfo(
                        -32007, "UPDATE_IN_PROGRESS", "нет подготовленной транзакции",
                        BypassTray.Application.Core.CoreErrorCategory.Unknown, null, null, null)))
                : Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
        };
        var model = CreateModel(gateway);
        var result = await model.AbortUpdateAsync("tx-x", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("UPDATE_IN_PROGRESS", result.Error);
    }

    [Fact]
    public async Task ModulesApply_SendsModuleAndKit()
    {
        var model = CreateModel();
        var result = await model.ModulesApplyAsync("zapret2", @"C:\kit", CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("zapret2", _server.LastModulesApply?["module_id"]?.GetValue<string>());
        Assert.Equal(@"C:\kit", _server.LastModulesApply?["kit_dir"]?.GetValue<string>());
    }
}

/// <summary>Мини-сервер апдейтера: TCP-loopback, кадры протокола, updater.* методы.</summary>
public sealed class FakeUpdaterServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public JsonObject? LastPolicySet { get; private set; }
    public JsonObject? LastInstall { get; private set; }
    public JsonObject? LastRollback { get; private set; }
    public JsonObject? LastModulesApply { get; private set; }
    public (int Code, string Kind, string Message, string ReasonCode)? InstallError { get; set; }

    public FakeUpdaterServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void WriteEndpoint(string updaterDir)
    {
        Directory.CreateDirectory(updaterDir);
        var info = new JsonObject
        {
            ["transport"] = "tcp",
            ["host"] = "127.0.0.1",
            ["port"] = Port,
            ["token"] = "upd-token",
        };
        File.WriteAllText(Path.Combine(updaterDir, EndpointFile.FileName), info.ToJsonString());
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var decoder = new FrameDecoder();
        var buffer = new byte[81920];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                if (read == 0)
                    return;
                foreach (var frame in decoder.Feed(buffer.AsSpan(0, read)))
                {
                    var id = frame.Body["id"]?.DeepClone();
                    var parameters = frame.Body["params"] as JsonObject;
                    var result = Handle(frame.Method, parameters);
                    if (result is null)
                    {
                        await WriteAsync(stream, new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["error"] = new JsonObject
                            {
                                ["code"] = InstallError?.Code ?? -32603,
                                ["message"] = InstallError?.Message ?? "ошибка",
                                ["data"] = new JsonObject
                                {
                                    ["kind"] = InstallError?.Kind ?? "INTERNAL_ERROR",
                                    ["detail"] = InstallError is { } err
                                        ? new JsonObject { ["reason_code"] = err.ReasonCode }
                                        : null,
                                },
                            },
                        });
                    }
                    else
                    {
                        await WriteAsync(stream, new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = result,
                        });
                    }
                }
            }
        }
        catch (Exception)
        {
            // тестовый сервер: обрыв — конец соединения
        }
        finally
        {
            client.Dispose();
        }
    }

    private JsonObject? Handle(string method, JsonObject? parameters) => method switch
    {
        "updater.hello" => new JsonObject
        {
            ["api_version"] = 1,
            ["core_version"] = "test-updater",
            ["mode"] = "ready",
        },
        "updater.policy.get" => new JsonObject
        {
            ["mode"] = "manual",
            ["interval_hours"] = 24,
            ["active_session_only"] = false,
        },
        "updater.policy.set" => HandlePolicySet(parameters),
        "updater.status" => new JsonObject
        {
            ["journal_empty"] = true,
            ["in_flight"] = false,
            ["last_check"] = null,
        },
        "updater.check" => new JsonObject
        {
            ["checked"] = true,
            ["version"] = "1.2.3",
            ["release_id"] = "rel-1",
        },
        "updater.install" => InstallError is null
            ? RecordInstall(parameters) ?? new JsonObject { ["installed"] = true, ["version"] = "1.2.3" }
            : null,
        "updater.rollback" => RecordRollback(parameters) ?? new JsonObject { ["rolled_back"] = true },
        "updater.modules.apply" => RecordModulesApply(parameters) ?? new JsonObject { ["applied"] = true, ["version"] = "1.0" },
        "updater.modules.rollback" => new JsonObject { ["rolled_back"] = true },
        _ => new JsonObject { ["ok"] = true },
    };

    private JsonObject? HandlePolicySet(JsonObject? parameters)
    {
        LastPolicySet = parameters?["policy"] as JsonObject;
        return new JsonObject
        {
            ["mode"] = LastPolicySet?["mode"]?.GetValue<string>() ?? "manual",
        };
    }

    private JsonObject? RecordInstall(JsonObject? parameters)
    {
        LastInstall = parameters;
        return new JsonObject { ["installed"] = true, ["version"] = "1.2.3" };
    }

    private JsonObject? RecordRollback(JsonObject? parameters)
    {
        LastRollback = parameters;
        return new JsonObject { ["rolled_back"] = true };
    }

    private JsonObject? RecordModulesApply(JsonObject? parameters)
    {
        LastModulesApply = parameters;
        return new JsonObject { ["applied"] = true, ["version"] = "1.0" };
    }

    private static async Task WriteAsync(NetworkStream stream, JsonObject frame)
    {
        try
        {
            await stream.WriteAsync(JsonRpcFrame.Serialize(frame));
        }
        catch (IOException)
        {
            // соединение закрыто
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}