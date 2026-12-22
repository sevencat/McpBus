using System.Text.Json.Serialization;

namespace McpBus.Router;

/// <summary><c>&lt;DataDir&gt;/mcp/servers.json</c>：上游 MCP 进程定义（兼容 IDE <c>mcp.json</c> 的 <c>mcpServers</c> 键，设计 §9.2）。</summary>
public sealed class ServersConfig
{
    [JsonPropertyName("servers")] public Dictionary<string, ServerConfigDto> Servers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("mcpServers")] public Dictionary<string, ServerConfigDto>? McpServers { get; set; }

    /// <summary>合并两种键；<c>servers</c> 优先。</summary>
    public Dictionary<string, ServerConfigDto> AllServers()
    {
        var result = new Dictionary<string, ServerConfigDto>(StringComparer.OrdinalIgnoreCase);
        if (McpServers is not null)
        {
            foreach (var (name, cfg) in McpServers) result[name] = cfg;
        }
        foreach (var (name, cfg) in Servers) result[name] = cfg;
        return result;
    }
}

public sealed class ServerConfigDto
{
    [JsonPropertyName("type")] public string Type { get; set; } = "stdio";
    [JsonPropertyName("command")] public string Command { get; set; } = "";
    [JsonPropertyName("args")] public List<string> Args { get; set; } = new();
    [JsonPropertyName("env")] public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);
    [JsonPropertyName("cwd")] public string? Cwd { get; set; }
    [JsonPropertyName("tools")] public ServerToolsDto Tools { get; set; } = new();
    [JsonPropertyName("startup")] public string Startup { get; set; } = "lazy";
    [JsonPropertyName("idleTimeoutSec")] public int IdleTimeoutSec { get; set; } = 900;
    [JsonPropertyName("callTimeoutMs")] public int CallTimeoutMs { get; set; } = 120000;
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("headers")] public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ServerToolsDto
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "all";
    [JsonPropertyName("names")] public List<string> Names { get; set; } = new();
    [JsonPropertyName("pattern")] public string? Pattern { get; set; }
}

/// <summary><c>&lt;DataDir&gt;/mcp/rules.json</c>：路由规则（有序，先匹配先生效，设计 §9.2）。</summary>
public sealed class RulesConfig
{
    [JsonPropertyName("ruleSets")] public Dictionary<string, RuleSetDto> RuleSets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("workspaceOverrides")] public Dictionary<string, WorkspaceOverrideDto> WorkspaceOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("default")] public DefaultRulesDto Default { get; set; } = new();
    /// <summary>未命中任何规则时的回退；为空表示 <c>ROUTE_NO_MATCH</c>，可设为 <c>by-prefix</c>。</summary>
    [JsonPropertyName("fallback")] public string? Fallback { get; set; }
}

public sealed class RuleSetDto
{
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("rules")] public List<RuleDto> Rules { get; set; } = new();
}

public sealed class RuleDto
{
    [JsonPropertyName("match")] public MatchDto Match { get; set; } = new();
    [JsonPropertyName("route")] public RouteDto Route { get; set; } = new();
}

/// <summary>匹配六维度（全部为与关系，数组为或关系，支持 glob）。</summary>
public sealed class MatchDto
{
    [JsonPropertyName("workspace")] public List<string> Workspace { get; set; } = new();
    [JsonPropertyName("conversationId")] public List<string> ConversationId { get; set; } = new();
    [JsonPropertyName("stage")] public List<string> Stage { get; set; } = new();
    [JsonPropertyName("tool")] public List<string> Tool { get; set; } = new();
    [JsonPropertyName("server")] public List<string> Server { get; set; } = new();
    [JsonPropertyName("issue")] public List<string> Issue { get; set; } = new();
}

public sealed class RouteDto
{
    [JsonPropertyName("server")] public string? Server { get; set; }
    [JsonPropertyName("stripPrefix")] public bool StripPrefix { get; set; }
    [JsonPropertyName("builtin")] public string? Builtin { get; set; }
    [JsonPropertyName("deny")] public bool Deny { get; set; }
}

public sealed class WorkspaceOverrideDto
{
    [JsonPropertyName("enabledRuleSets")] public List<string> EnabledRuleSets { get; set; } = new();
    [JsonPropertyName("extraServers")] public List<string> ExtraServers { get; set; } = new();
}

public sealed class DefaultRulesDto
{
    [JsonPropertyName("stageRules")] public Dictionary<string, List<string>> StageRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary><c>GET /api/rules</c> 视图：当前生效版本、生效时间与规则内容（不含上游密钥）。</summary>
public sealed class RulesViewData
{
    [JsonPropertyName("effectiveVersion")] public string EffectiveVersion { get; set; } = "";
    [JsonPropertyName("effectiveAt")] public string EffectiveAt { get; set; } = "";
    [JsonPropertyName("savedVersion")] public string SavedVersion { get; set; } = "";
    [JsonPropertyName("restartRequired")] public bool RestartRequired { get; set; }
    [JsonPropertyName("ruleSets")] public Dictionary<string, RuleSetDto> RuleSets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("workspaceOverrides")] public Dictionary<string, WorkspaceOverrideDto> WorkspaceOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("default")] public DefaultRulesDto Default { get; set; } = new();
    [JsonPropertyName("fallback")] public string? Fallback { get; set; }
}

public sealed class ConfigSaveResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; } = true;
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("savedVersion")] public string SavedVersion { get; set; } = "";
    [JsonPropertyName("restartRequired")] public bool RestartRequired { get; set; } = true;
    [JsonPropertyName("message")] public string Message { get; set; } = "已保存，重启后生效";
}

[JsonSerializable(typeof(ServersConfig))]
[JsonSerializable(typeof(RulesConfig))]
[JsonSerializable(typeof(RuleSetDto))]
[JsonSerializable(typeof(RulesViewData))]
[JsonSerializable(typeof(ConfigSaveResult))]
[JsonSerializable(typeof(List<UpstreamView>))]
[JsonSerializable(typeof(List<RefreshResult>))]
[JsonSerializable(typeof(List<CatalogView>))]
[JsonSerializable(typeof(RouteDecision))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class RouterJsonContext : JsonSerializerContext
{
}
