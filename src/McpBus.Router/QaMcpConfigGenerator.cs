using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Shared;

namespace McpBus.Router;

/// <summary>
/// 按 §7.1 / §9.7 为每次 QA job 生成 <c>&lt;DataDir&gt;/jobs/&lt;jobId&gt;/qa-mcp.json</c>：
/// 只注入 <c>stage=qa</c> 生效规则允许的外部 MCP（占位符已解析），供 CodeBuddyHeadlessRunner
/// 以 <c>--mcp-config &lt;path&gt; --strict-mcp-config</c> 使用；不启动上游进程，不使用用户全局 MCP 配置。
/// </summary>
public sealed class QaMcpConfigGenerator(McpConfigStore config) : IQaMcpConfigProvider
{
    private readonly McpConfigStore _config = config;

    public QaMcpConfigResult Generate(string dataDir, string workspace, string jobId, string stage = "qa")
    {
        var root = Path.GetFullPath(dataDir);
        var jobDir = Path.Combine(root, "jobs", Sanitize(jobId));
        Directory.CreateDirectory(jobDir);
        var path = Path.Combine(jobDir, "qa-mcp.json");
        var ctx = new PlaceholderContext
        {
            WorkspacePath = workspace ?? "",
            DataDir = root,
            JobId = jobId ?? "",
            JobWorkDir = jobDir
        };

        var allowed = ResolveAllowedServers(workspace ?? "", stage, ctx);
        var serversNode = new JsonObject();
        foreach (var (name, resolved) in allowed)
        {
            serversNode[name] = ToIdeEntry(resolved);
        }
        var doc = new JsonObject { ["mcpServers"] = serversNode };
        WriteAtomic(path, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var names = allowed.Keys.ToList();
        var policy = names.Count == 0
            ? $"stage={stage}: 未配置允许的外部 MCP，生成空 mcpServers 并启用 --strict-mcp-config，防止 QA 继承用户全局 MCP"
            : $"stage={stage}: 仅注入规则允许的上游 [{string.Join(", ", names)}]，其余上游与用户全局 MCP 均被隔离";
        return new QaMcpConfigResult(path, names, policy);
    }

    private Dictionary<string, ServerConfigDto> ResolveAllowedServers(string workspace, string stage, PlaceholderContext ctx)
    {
        var activeNames = RuleRouter.ActiveRuleSetNames(new RouteRequest { Workspace = workspace, Stage = stage }, _config.Rules);
        var activeRules = activeNames
            .Where(n => _config.Rules.RuleSets.TryGetValue(n, out var set) && set is not null)
            .SelectMany(n => _config.Rules.RuleSets[n].Rules)
            .ToList();
        var all = _config.Servers.AllServers();
        var overrides = !string.IsNullOrWhiteSpace(workspace) &&
                        _config.Rules.WorkspaceOverrides.TryGetValue(workspace, out var ov) && ov is not null
            ? ov.ExtraServers.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var fallbackAllows = string.Equals(_config.Rules.Fallback, RuleRouter.ByPrefix, StringComparison.OrdinalIgnoreCase) &&
                             activeRules.Any(r => !r.Route.Deny &&
                                                  string.Equals(r.Route.Server, RuleRouter.ByPrefix, StringComparison.OrdinalIgnoreCase) &&
                                                  StageMatches(r.Match.Stage, stage));

        var result = new Dictionary<string, ServerConfigDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, source) in all)
        {
            if (source is null) continue;
            if (!HasExposedTools(source.Tools)) continue;
            if (IsDenied(activeRules, name, stage)) continue;

            var allowed = overrides.Contains(name) || fallbackAllows || IsExplicitlyAllowed(activeRules, name, stage);
            if (!allowed) continue;

            result[name] = _config.ResolveServer(name, ctx);
        }
        return result;
    }

    private static bool IsDenied(IReadOnlyList<RuleDto> rules, string server, string stage) =>
        rules.Any(r => r.Route.Deny && StageMatches(r.Match.Stage, stage) &&
                       (r.Match.Server.Count == 0 || r.Match.Server.Any(p => RuleRouter.GlobMatch(p, server))) &&
                       (r.Match.Tool.Count == 0 || r.Match.Tool.Any(p => MentionsServer(p, server))));

    private static bool IsExplicitlyAllowed(IReadOnlyList<RuleDto> rules, string server, string stage) =>
        rules.Any(r => !r.Route.Deny && StageMatches(r.Match.Stage, stage) &&
                       (string.Equals(r.Route.Server, server, StringComparison.OrdinalIgnoreCase) ||
                        (string.Equals(r.Route.Server, RuleRouter.ByPrefix, StringComparison.OrdinalIgnoreCase) &&
                         (r.Match.Server.Any(p => RuleRouter.GlobMatch(p, server)) ||
                          r.Match.Tool.Any(p => MentionsServer(p, server)))) ||
                        (r.Match.Server.Any(p => RuleRouter.GlobMatch(p, server)) &&
                         (r.Match.Tool.Count == 0 || r.Match.Tool.Any(p => MentionsServer(p, server)))) ||
                        r.Match.Tool.Any(p => MentionsServer(p, server))));

    private static bool StageMatches(IReadOnlyList<string> stages, string stage) =>
        stages.Count == 0 || stages.Any(s => string.Equals(s, "any", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(s, stage, StringComparison.OrdinalIgnoreCase));

    private static bool MentionsServer(string pattern, string server)
    {
        var p = pattern.Replace('\\', '/');
        return p.Contains($"mcp__{server}__", StringComparison.OrdinalIgnoreCase) ||
               p.Contains($"{server}__", StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(server + ".", StringComparison.OrdinalIgnoreCase) ||
               p.Contains($"[{server}]", StringComparison.OrdinalIgnoreCase) ||
               RuleRouter.GlobMatch(p, server);
    }

    private static bool HasExposedTools(ServerToolsDto tools) =>
        !string.Equals(tools.Mode, "allowlist", StringComparison.OrdinalIgnoreCase) || tools.Names.Count > 0;

    /// <summary>输出 IDE <c>mcp.json</c> / CodeBuddy <c>--mcp-config</c> 可直接消费的字段；不含内部调度参数。</summary>
    private static JsonObject ToIdeEntry(ServerConfigDto resolved)
    {
        var entry = new JsonObject();
        if (string.Equals(resolved.Type, "stdio", StringComparison.OrdinalIgnoreCase))
        {
            entry["type"] = "stdio";
            entry["command"] = resolved.Command;
            if (resolved.Args.Count > 0)
                entry["args"] = new JsonArray([.. resolved.Args.Select(a => (JsonNode?)a)]);
            if (resolved.Env.Count > 0)
            {
                var env = new JsonObject();
                foreach (var (k, v) in resolved.Env) env[k] = v;
                entry["env"] = env;
            }
            if (!string.IsNullOrWhiteSpace(resolved.Cwd)) entry["cwd"] = resolved.Cwd;
        }
        else
        {
            entry["type"] = "http";
            entry["url"] = resolved.Url ?? "";
            if (resolved.Headers.Count > 0)
            {
                var headers = new JsonObject();
                foreach (var (k, v) in resolved.Headers) headers[k] = v;
                entry["headers"] = headers;
            }
        }
        return entry;
    }

    private static string Sanitize(string raw)
    {
        var chars = (raw ?? "").Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        return new string(chars).Trim('_') is { Length: > 0 } clean ? clean : "job";
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
