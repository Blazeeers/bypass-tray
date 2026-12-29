using System.Text.Json.Nodes;
using BypassTray.Application.Core;
using BypassTray.Application.Scenarios;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Пакет C2 (п.6): импорт nodes.json через FakeGateway — копия в каталог данных
/// (резерв .bak), catalog.update с ожидаемыми параметрами (operation_id, expected_config_rev
/// из state.get, source — временный файл {rev: catalog.rev+1}), связка с PrepareResult,
/// STALE_REVISION — один повтор с новым config_rev; содержимое узлов не попадает в сообщения.
/// </summary>
public class VpnNodesImportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "BypassTrayImport-" + Guid.NewGuid().ToString("N"));

    public VpnNodesImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string DataDir()
    {
        var dir = Path.Combine(_root, "data");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string WriteSource(string content = """{"node-1": {"server": "10.0.0.1"}, "node-2": {"name": "Второй", "server": "10.0.0.2"}}""")
    {
        var path = Path.Combine(_root, "nodes.json");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task Import_CopiesWithBackup_UpdatesCatalogWithExpectedParams_PrepareLinked()
    {
        var dataDir = DataDir();
        File.WriteAllText(Path.Combine(dataDir, "nodes.json"), """{"old-node": {}}"""); // прежний файл → .bak
        var source = WriteSource();
        var componentsDir = Path.Combine(_root, "components");
        Directory.CreateDirectory(componentsDir);

        var updates = new List<JsonObject>();
        var tempCatalogContent = new List<string>();
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, parameters) => method switch
            {
                "state.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["data"] = new JsonObject { ["config_rev"] = 5 },
                }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["catalog_rev"] = 7 }),
                "catalog.update" => Task.FromResult<JsonNode?>(Record(parameters, updates, tempCatalogContent)),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };
        var prepares = new List<(string DataDir, string ComponentsDir)>();

        var result = await VpnNodesImport.ImportAsync(gateway, dataDir, componentsDir, source,
            (data, components) =>
            {
                prepares.Add((data, components));
                return new PreparedResult(Path.Combine(data, "core-components"), true, null);
            });

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.ImportedCount);

        // Копия в каталог данных + резерв прежнего файла.
        Assert.Equal("""{"node-1": {"server": "10.0.0.1"}, "node-2": {"name": "Второй", "server": "10.0.0.2"}}""",
            File.ReadAllText(Path.Combine(dataDir, "nodes.json")));
        Assert.Equal("""{"old-node": {}}""", File.ReadAllText(Path.Combine(dataDir, "nodes.json.bak")));

        // catalog.update: ровно один вызов с ожидаемыми параметрами.
        var update = Assert.Single(updates);
        Assert.True(Guid.TryParse(update["operation_id"]?.GetValue<string>(), out _));
        Assert.Equal(5, update["expected_config_rev"]?.GetValue<long>());
        var tempSource = update["source"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(tempSource));
        Assert.False(File.Exists(tempSource!), "временный файл каталога удалён после отправки");

        // Временный каталог: rev = catalog.rev + 1; имена = id (node-1) и имя из файла (Второй).
        var catalog = JsonNode.Parse(tempCatalogContent.Single())!.AsObject();
        Assert.Equal(8, catalog["rev"]?.GetValue<int>());
        var nodes = (catalog["nodes"] as JsonArray)!.OfType<JsonObject>().ToList();
        Assert.Equal(["node-1", "node-2"], nodes.Select(n => n["id"]!.GetValue<string>()));
        Assert.Equal("node-1", nodes[0]["name"]?.GetValue<string>()); // файл не даёт имени — имя = id
        Assert.Equal("Второй", nodes[1]["name"]?.GetValue<string>()); // файл даёт имя — используется

        // Перескладка core-components связана с импортом.
        var prepare = Assert.Single(prepares);
        Assert.Equal(dataDir, prepare.DataDir);
        Assert.Equal(componentsDir, prepare.ComponentsDir);

        // Содержимое узлов (ПД/секреты в outbound'ах) не попадает в сообщение.
        Assert.DoesNotContain("10.0.0.1", result.Message);
        Assert.Contains("Импортировано узлов: 2", result.Message);
    }

    [Fact]
    public async Task Import_StaleRevision_RetriesOnceWithFreshConfigRev()
    {
        var dataDir = DataDir();
        var source = WriteSource();
        var rev = 5L;
        var attempts = 0;
        var gateway = new FakeGateway
        {
            InvokeHandler = (method, parameters) => method switch
            {
                "state.get" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["data"] = new JsonObject { ["config_rev"] = rev },
                }),
                "connection.nodes" => Task.FromResult<JsonNode?>(new JsonObject { ["catalog_rev"] = 1 }),
                "catalog.update" => Task.FromResult<JsonNode?>(Update(parameters)),
                _ => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }),
            },
        };

        JsonNode Update(JsonObject? parameters)
        {
            Assert.NotNull(parameters);
            attempts++;
            var expected = parameters!["expected_config_rev"]!.GetValue<long>();
            if (attempts == 1)
            {
                rev = 6; // ядро успело продвинуть ревизию — первый вызов отклонён
                throw FakeGateway.StaleRevisionError();
            }
            Assert.Equal(6, expected); // повтор — с новым config_rev
            return new JsonObject { ["ok"] = true };
        }

        var result = await VpnNodesImport.ImportAsync(gateway, dataDir, null, source);

        Assert.True(result.Success, result.Message);
        // Ровно два вызова catalog.update: первый — STALE_REVISION, повтор — с новым config_rev.
        Assert.Equal(2, gateway.InvokeCount("catalog.update"));
        var expectedRevs = gateway.Calls
            .Where(c => c.Method == "catalog.update")
            .Select(c => c.Parameters!["expected_config_rev"]!.GetValue<long>())
            .ToList();
        Assert.Equal([5L, 6L], expectedRevs);
        Assert.Equal(2, gateway.InvokeCount("state.get")); // ревизия перечитана для повтора
    }

    [Fact]
    public async Task Import_InvalidFormat_HonestError_NoCopy()
    {
        var dataDir = DataDir();
        var source = WriteSource("[1, 2]"); // массив вместо объекта {id: {...}}
        var gateway = new FakeGateway();

        var result = await VpnNodesImport.ImportAsync(gateway, dataDir, null, source);

        Assert.False(result.Success);
        Assert.Contains("nodes.json", result.Message);
        Assert.Equal(0, gateway.InvokeCount("catalog.update"));
        Assert.False(File.Exists(Path.Combine(dataDir, "nodes.json"))); // каталог данных не тронут
    }

    [Fact]
    public async Task Import_EmptyObject_NoNodesError()
    {
        var dataDir = DataDir();
        var source = WriteSource("{}");
        var gateway = new FakeGateway();

        var result = await VpnNodesImport.ImportAsync(gateway, dataDir, null, source);

        Assert.False(result.Success);
        Assert.Contains("не содержит узлов", result.Message);
    }

    [Fact]
    public void ParseNodes_KeepsOrderAndNames()
    {
        var entries = VpnNodesImport.ParseNodes("""{"b": {}, "a": {"name": "Альфа"}}""");

        Assert.Equal(["b", "a"], entries.Select(e => e.Id)); // порядок ключей файла
        Assert.Equal("b", entries[0].Name); // нет имени — имя = id
        Assert.Equal("Альфа", entries[1].Name);
    }

    private static JsonNode Record(JsonObject? parameters, List<JsonObject> updates, List<string>? tempCatalogContent)
    {
        Assert.NotNull(parameters);
        updates.Add(parameters!);
        if (tempCatalogContent is not null)
            tempCatalogContent.Add(File.ReadAllText(parameters!["source"]!.GetValue<string>()));
        return new JsonObject { ["ok"] = true };
    }
}