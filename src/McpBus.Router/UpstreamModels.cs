using System.Text.Json.Nodes;

namespace McpBus.Router;

/// <summary>上游 MCP 工具目录项（设计 §9.3）。</summary>
public sealed record UpstreamTool(
    string Server,
    string Name,
    string Description,
    string InputSchema,
    string Hash)
{
    public static string ComputeHash(string name, string description, string inputSchema)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(name + "\n" + description + "\n" + inputSchema);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16].ToLowerInvariant();
    }
}

/// <summary><c>GET /api/mcp/upstreams</c> 视图：只含状态与布尔标记，绝不返回 env/header 值（设计 §9.6）。</summary>
public sealed record UpstreamView(
    string Name,
    string Type,
    string ToolsMode,
    string Startup,
    bool Healthy,
    string State,
    int ToolCount,
    bool HasEnv,
    bool HasHeaders,
    string Error,
    string? CachedAt);

public sealed record RefreshResult(string Server, bool Ok, int ToolCount, string Error)
{
    public static RefreshResult FromException(string server, Exception ex) =>
        new(server, false, 0, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
}

public sealed record CatalogView(string Server, string Name, string Description, string InputSchema, string Hash);

/// <summary>单个上游的 JSON-RPC 传输（stdio 或 http）。</summary>
public interface IUpstreamTransport : IDisposable
{
    bool IsAlive { get; }
    /// <summary>发送请求；method 以 <c>notifications/</c> 开头时为通知，返回 null。</summary>
    Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken cancellationToken);
}

public interface IUpstreamTransportFactory
{
    IUpstreamTransport Create(string name, ServerConfigDto resolved, TimeSpan callTimeout);
}
