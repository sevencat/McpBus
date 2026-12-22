namespace McpBus.Shared;

/// <summary>为单次 QA job 生成隔离的 <c>qa-mcp.json</c> 的结果（设计 §7.1 / §9.7）。</summary>
public sealed record QaMcpConfigResult(
    string Path,
    IReadOnlyList<string> Servers,
    string Policy);

/// <summary>
/// QA 阶段 MCP 配置提供者（由 McpBus.Router 基于生效的 servers.json / rules.json 实现）。
/// 未配置时 BusService 仍生成空 <c>mcpServers</c>，避免 QA 进程继承用户全局 MCP 配置。
/// </summary>
public interface IQaMcpConfigProvider
{
    QaMcpConfigResult Generate(string dataDir, string workspace, string jobId, string stage = "qa");
}
