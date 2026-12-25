namespace BypassTray.Ipc.Dtos;

/// <summary>Тело запроса JSON-RPC 2.0.</summary>
public sealed record RpcRequest(long Id, string Method, System.Text.Json.Nodes.JsonObject? Params);

/// <summary>Тело ответа JSON-RPC 2.0.</summary>
public sealed record RpcResponse(long Id, System.Text.Json.Nodes.JsonObject? Result, RpcError? Error);

/// <summary>Ошибка JSON-RPC из ответа ядра.</summary>
public sealed record RpcError(string Code, string Message);