using System.Text.Json;
using System.Text.Json.Nodes;
using BypassTray.Application.Abstractions;
using BypassTray.Application.Core;
using BypassTray.Ipc.Transport;

namespace BypassTray.Application.Scenarios;

/// <summary>Узел из файла nodes.json: id и имя (имя = id, если файл не даёт имени).</summary>
public sealed record VpnNodeEntry(string Id, string Name);

/// <summary>Итог импорта nodes.json: успех, сообщение для UI (без содержимого узлов), число узлов.</summary>
public sealed record VpnNodesImportResult(bool Success, string Message, int ImportedCount);

/// <summary>
/// Импорт nodes.json в каталог ядра (пакет C2, п.6): файл вида {id: {...}} →
/// копия в data-dir (резервная nodes.json.bak, если прежний файл есть) →
/// временный каталог {rev: catalog.rev+1, nodes:[{id, name}]} → catalog.update
/// (operation_id, expected_config_rev из state.get, source — путь временного файла) →
/// перескладка core-components (PrepareResult). «Перечитать» (connection.nodes) — на вызывающем слое.
/// STALE_REVISION — один повтор с новым config_rev (новый operation_id); INVALID_PARAMS — честная ошибка.
/// Содержимое узлов (outbound'ы, ПД/секреты) не логируется и не попадает в сообщения — только число.
/// </summary>
public static class VpnNodesImport
{
    public const string CatalogFileName = "nodes.json";
    public const string BackupFileName = "nodes.json.bak";

    public static async Task<VpnNodesImportResult> ImportAsync(
        ICoreGateway gateway, string dataDir, string? componentsDir, string sourceFile,
        Func<string, string, PreparedResult>? prepare = null, CancellationToken cancellationToken = default)
    {
        if (!gateway.IsConnected)
            return new VpnNodesImportResult(false, "Ядро не подключено — импорт узлов недоступен.", 0);
        if (string.IsNullOrWhiteSpace(dataDir))
            return new VpnNodesImportResult(false, "Каталог данных не задан — импорт узлов недоступен.", 0);
        if (string.IsNullOrWhiteSpace(sourceFile) || !File.Exists(sourceFile))
            return new VpnNodesImportResult(false, "Файл nodes.json не найден.", 0);

        IReadOnlyList<VpnNodeEntry> entries;
        try
        {
            entries = ParseNodes(await File.ReadAllTextAsync(sourceFile, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return new VpnNodesImportResult(false,
                "Файл не разобран как nodes.json (ожидается объект {\"id\": {...}}): " + ex.Message, 0);
        }
        if (entries.Count == 0)
            return new VpnNodesImportResult(false, "Файл nodes.json не содержит узлов.", 0);

        try
        {
            // 1. Копия в каталог данных; прежний файл — резервной копией (nodes.json.bak).
            Directory.CreateDirectory(dataDir);
            var target = Path.Combine(dataDir, CatalogFileName);
            if (File.Exists(target))
                File.Copy(target, Path.Combine(dataDir, BackupFileName), overwrite: true);
            File.Copy(sourceFile, target, overwrite: true);

            // 2. Ревизии: expected_config_rev — из state.get; catalog.rev — из connection.nodes.
            var expectedRev = await ReadConfigRevAsync(gateway, cancellationToken).ConfigureAwait(false);
            var catalogRev = await ReadCatalogRevAsync(gateway, cancellationToken).ConfigureAwait(false);

            // 3. Временный каталог + catalog.update (STALE_REVISION — один повтор с новым config_rev).
            var update = await UpdateCatalogAsync(gateway, entries, expectedRev, catalogRev, cancellationToken)
                .ConfigureAwait(false);
            if (!update.Success)
                return update;

            // 4. Перескладка core-components: nodes.json и движки актуальны до старта сеанса.
            var note = string.Empty;
            if (!string.IsNullOrWhiteSpace(componentsDir))
            {
                var prepared = (prepare ?? CoreComponentsStage.PrepareResult)(dataDir, componentsDir);
                note = prepared.Ready
                    ? " Компоненты пересложены (core-components)."
                    : " Компоненты не пересложены: " + prepared.Error;
            }
            return new VpnNodesImportResult(true,
                $"Импортировано узлов: {entries.Count}. Каталог обновлён (catalog.update, rev {catalogRev + 1})." + note,
                entries.Count);
        }
        catch (IOException ex)
        {
            return new VpnNodesImportResult(false, "Не удалось записать каталог данных: " + ex.Message, 0);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new VpnNodesImportResult(false, "Нет доступа к каталогу данных: " + ex.Message, 0);
        }
    }

    /// <summary>
    /// Разбор {id: {...}}: порядок ключей сохраняется; имя узла — value.name (если строка), иначе id.
    /// Значения (outbound'ы) не читаются дальше id/name — содержимое не попадает в сообщения.
    /// </summary>
    public static IReadOnlyList<VpnNodeEntry> ParseNodes(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject
            ?? throw new FormatException("ожидался JSON-объект {\"id\": {...}}");
        var entries = new List<VpnNodeEntry>();
        foreach (var (id, value) in root)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new FormatException("в файле есть узел с пустым id");
            var name = (value as JsonObject)?["name"] is JsonValue nameValue && nameValue.TryGetValue(out string? nameText)
                && !string.IsNullOrWhiteSpace(nameText)
                ? nameText
                : id;
            entries.Add(new VpnNodeEntry(id, name));
        }
        return entries;
    }

    /// <summary>Временный файл каталога: {rev, nodes:[{id, name}]} (имена = id, если файл не даёт имён).</summary>
    public static string BuildCatalogJson(int rev, IReadOnlyList<VpnNodeEntry> entries)
    {
        var nodes = new JsonArray();
        foreach (var entry in entries)
            nodes.Add(new JsonObject { ["id"] = entry.Id, ["name"] = entry.Name });
        return new JsonObject { ["rev"] = rev, ["nodes"] = nodes }.ToJsonString();
    }

    private static async Task<VpnNodesImportResult> UpdateCatalogAsync(
        ICoreGateway gateway, IReadOnlyList<VpnNodeEntry> entries, long expectedRev, int catalogRev,
        CancellationToken cancellationToken)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), "bypasstray-catalog-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(tempFile, BuildCatalogJson(catalogRev + 1, entries));
            var (success, error) = await SendUpdateAsync(gateway, tempFile, expectedRev, cancellationToken)
                .ConfigureAwait(false);
            if (!success && error?.Category == CoreErrorCategory.StaleRevision)
            {
                // STALE_REVISION: один повтор с новым config_rev; operation_id новый —
                // тот же id с другими параметрами ядро считает конфликтом (OPERATION_CONFLICT).
                var freshRev = await ReadConfigRevAsync(gateway, cancellationToken).ConfigureAwait(false);
                var (retrySuccess, retryError) = await SendUpdateAsync(gateway, tempFile, freshRev, cancellationToken)
                    .ConfigureAwait(false);
                return retrySuccess
                    ? new VpnNodesImportResult(true, string.Empty, 0)
                    : new VpnNodesImportResult(false, "catalog.update отклонён: " + retryError?.Message, 0);
            }
            return success
                ? new VpnNodesImportResult(true, string.Empty, 0)
                : new VpnNodesImportResult(false, "catalog.update отклонён: " + error?.Message, 0);
        }
        finally
        {
            try { File.Delete(tempFile); } catch (IOException) { /* временный файл не критичен */ }
        }
    }

    private static async Task<(bool Success, CoreErrorInfo? Error)> SendUpdateAsync(
        ICoreGateway gateway, string sourceFile, long expectedRev, CancellationToken cancellationToken)
    {
        try
        {
            await gateway.InvokeAsync("catalog.update", new JsonObject
            {
                ["operation_id"] = OperationIds.New(),
                ["expected_config_rev"] = expectedRev,
                ["source"] = sourceFile,
            }, cancellationToken).ConfigureAwait(false);
            return (true, null);
        }
        catch (CoreCallException ex)
        {
            return (false, ex.Error);
        }
    }

    /// <summary>config_rev из state.get (data.config_rev, затем верхний уровень); запасной — снимок шлюза.</summary>
    private static async Task<long> ReadConfigRevAsync(ICoreGateway gateway, CancellationToken cancellationToken)
    {
        try
        {
            var result = await gateway.InvokeAsync("state.get", null, cancellationToken).ConfigureAwait(false);
            if (JsonNodeHelpers.TryGetInt64(result?["data"]?["config_rev"], out var rev))
                return rev;
            if (JsonNodeHelpers.TryGetInt64(result?["config_rev"], out var topRev))
                return topRev;
        }
        catch (CoreCallException)
        {
            // state.get недоступен — берём ревизию из снимка шлюза.
        }
        return gateway.CurrentSnapshot.Revision ?? 0;
    }

    /// <summary>catalog.rev из connection.nodes; 0 — каталог ещё не читался.</summary>
    private static async Task<int> ReadCatalogRevAsync(ICoreGateway gateway, CancellationToken cancellationToken)
    {
        try
        {
            var result = await gateway.InvokeAsync("connection.nodes", null, cancellationToken).ConfigureAwait(false);
            if (JsonNodeHelpers.TryGetInt32(result?["catalog_rev"], out var rev))
                return rev;
        }
        catch (CoreCallException)
        {
            // каталог ещё не читался — rev 0 (временный каталог получит rev 1).
        }
        return 0;
    }
}