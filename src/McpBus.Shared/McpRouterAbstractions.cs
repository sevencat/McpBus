using System.Text.Json.Nodes;

namespace McpBus.Shared;

/// <summary>MCP 调用上下文（由 Server 从 HTTP 头与 JSON-RPC 参数推导，设计 §9.2）。</summary>
public sealed record McpCallContext(
    string Workspace = "",
    string ConversationId = "",
    string JobId = "",
    string Issue = "",
    string StageOverride = "",
    bool InternalSource = false);

/// <summary>MCP 外部工具汇聚路由器（M4 由 McpBus.Server 实现）。</summary>
public interface IMcpExternalRouter
{
    Task<JsonObject> ToolsListAsync(McpCallContext context, CancellationToken cancellationToken = default);
    Task<JsonObject> CallToolAsync(string name, JsonNode? arguments, McpCallContext context, CancellationToken cancellationToken = default);
}
