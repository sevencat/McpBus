using System.Text.RegularExpressions;

namespace McpBus.Router;

public sealed record RouteRequest
{
    public string Workspace { get; init; } = "";
    public string ConversationId { get; init; } = "";
    public string Stage { get; init; } = "coding";
    public string Tool { get; init; } = "";
    public string Server { get; init; } = "";
    public string Issue { get; init; } = "";
}

public sealed record RouteDecision
{
    public string Kind { get; init; } = "no-match"; // upstream | builtin | deny | no-match
    public string Server { get; init; } = "";
    public string Tool { get; init; } = "";
    public string RuleSet { get; init; } = "";
    public string Reason { get; init; } = "";
    public bool IsUpstream => Kind == "upstream";

    public static RouteDecision NoMatch(string reason = "ROUTE_NO_MATCH") => new() { Reason = reason };
}

public sealed record ExposedTool(string ExposedName, string Server, string OriginalName,
    string Description, string InputSchema, string Hash);

/// <summary>
/// 规则匹配与路由解析（设计 §9.2 / §9.3）：六维 glob 匹配（全部与、数组或）、
/// 优先级 deny &gt; 显式 server/builtin &gt; by-prefix &gt; 回退，以及 tools/list 合并与截断告警。
/// </summary>
public static class RuleRouter
{
    public const string ByPrefix = ConfigValidator.ByPrefix;
    public const int DefaultMaxExposedTools = 40;

    public static RouteDecision Resolve(RouteRequest req, RulesConfig rules, ServersConfig servers)
    {
        RouteDecision? deny = null;
        RouteDecision? explicitTarget = null;
        RouteDecision? prefixTarget = null;
        var serverNames = servers.AllServers().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var setName in ActiveRuleSets(req, rules))
        {
            if (!rules.RuleSets.TryGetValue(setName, out var set) || set is null) continue;
            foreach (var rule in set.Rules)
            {
                if (!Matches(rule.Match, req)) continue;
                var route = rule.Route;
                if (route.Deny)
                {
                    deny ??= new RouteDecision { Kind = "deny", RuleSet = setName, Reason = "规则明确拒绝" };
                }
                else if (!string.IsNullOrWhiteSpace(route.Server))
                {
                    if (string.Equals(route.Server, ByPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        prefixTarget ??= ResolveByPrefix(req.Tool, serverNames) ??
                                         new RouteDecision { Kind = "no-match", RuleSet = setName, Reason = "by-prefix 未匹配到上游" };
                    }
                    else if (serverNames.Contains(route.Server))
                    {
                        explicitTarget ??= new RouteDecision
                        {
                            Kind = "upstream",
                            Server = route.Server,
                            Tool = route.StripPrefix ? StripPrefix(req.Tool, route.Server) : req.Tool,
                            RuleSet = setName
                        };
                    }
                }
                else if (!string.IsNullOrWhiteSpace(route.Builtin))
                {
                    explicitTarget ??= new RouteDecision
                    {
                        Kind = "builtin",
                        Tool = route.Builtin,
                        RuleSet = setName
                    };
                }
            }
        }

        if (deny is not null) return deny;
        if (explicitTarget is not null) return explicitTarget;
        if (prefixTarget is not null && prefixTarget.Kind == "upstream") return prefixTarget;
        if (string.Equals(rules.Fallback, ByPrefix, StringComparison.OrdinalIgnoreCase))
            return ResolveByPrefix(req.Tool, serverNames) ?? RouteDecision.NoMatch();
        return RouteDecision.NoMatch();
    }

    /// <summary>tools/list 合并：内置业务工具 + 规则可能命中的外部工具（不按当前 stage 过滤），
    /// 名称前缀 <c>[server]</c>，去重、冲突告警、超出上限按规则顺序截断并告警。</summary>
    public static (List<ExposedTool> Tools, List<string> Warnings) ExposedTools(
        RulesConfig rules, ServersConfig servers, IReadOnlyList<UpstreamTool> catalog,
        int builtinCount, int maxExposedTools = DefaultMaxExposedTools)
    {
        var warnings = new List<string>();
        var result = new List<ExposedTool>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var budget = Math.Max(0, maxExposedTools - builtinCount);
        var truncated = false;

        foreach (var (setName, set) in rules.RuleSets)
        {
            if (set is null) continue;
            foreach (var rule in set.Rules)
            {
                var matchTool = rule.Match.Tool;
                if (matchTool.Count == 0) continue;
                foreach (var tool in catalog)
                {
                    if (result.Count >= budget) { truncated = true; break; }
                    if (!ToolMatchesAny(matchTool, tool)) continue;
                    if (rule.Match.Server.Count > 0 &&
                        !rule.Match.Server.Any(p => GlobMatch(p, tool.Server))) continue;

                    var exposedName = $"[{tool.Server}] {tool.Name}";
                    if (!seen.Add(exposedName))
                    {
                        warnings.Add($"同名工具冲突: {exposedName}（保留首次出现，来自 ruleSet={setName}）");
                        continue;
                    }
                    result.Add(new ExposedTool(exposedName, tool.Server, tool.Name,
                        tool.Description, tool.InputSchema, tool.Hash));
                }
                if (result.Count >= budget) { truncated = true; break; }
            }
            if (result.Count >= budget) { truncated = true; break; }
        }

        if (truncated) warnings.Add($"外部工具数量超过 maxExposedTools={maxExposedTools}，已按规则顺序截断");
        return (result, warnings);
    }

    /// <summary>给定工作区与阶段时生效的 ruleSet 列表（供 tools/list、路由与 qa-mcp.json 生成共用）。</summary>
    public static IReadOnlyList<string> ActiveRuleSetNames(RouteRequest req, RulesConfig rules)
    {
        if (!string.IsNullOrWhiteSpace(req.Workspace) &&
            rules.WorkspaceOverrides.TryGetValue(req.Workspace, out var ov) && ov is not null)
            return ov.EnabledRuleSets;

        var stage = req.Stage.ToLowerInvariant();
        var result = new List<string>();
        if (rules.Default.StageRules.TryGetValue(stage, out var names)) result.AddRange(names);
        if (stage != "any" && rules.Default.StageRules.TryGetValue("any", out var anyNames)) result.AddRange(anyNames);
        return result;
    }

    private static IEnumerable<string> ActiveRuleSets(RouteRequest req, RulesConfig rules) =>
        ActiveRuleSetNames(req, rules);

    private static bool Matches(MatchDto m, RouteRequest req)
    {
        if (m.Workspace.Count > 0 &&
            !(req.Workspace.Length > 0 && m.Workspace.Any(p => GlobMatch(p, req.Workspace)))) return false;
        if (m.ConversationId.Count > 0 &&
            !(req.ConversationId.Length > 0 && m.ConversationId.Any(p => GlobMatch(p, req.ConversationId)))) return false;
        if (m.Stage.Count > 0 &&
            !m.Stage.Any(s => string.Equals(s, "any", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(s, req.Stage, StringComparison.OrdinalIgnoreCase))) return false;
        if (m.Tool.Count > 0 && !m.Tool.Any(p => GlobMatch(p, req.Tool))) return false;
        if (m.Server.Count > 0 &&
            !(req.Server.Length > 0 && m.Server.Any(p => GlobMatch(p, req.Server)))) return false;
        // issue 无上下文时为空，不参与匹配（设计 §9.2）。
        if (m.Issue.Count > 0 && req.Issue.Length > 0 &&
            !m.Issue.Any(p => GlobMatch(p, req.Issue))) return false;
        return true;
    }

    private static bool ToolMatchesAny(List<string> patterns, UpstreamTool tool)
        => patterns.Any(p => GlobMatch(p, tool.Name) ||
                             GlobMatch(p, $"{tool.Server}__{tool.Name}") ||
                             GlobMatch(p, $"mcp__{tool.Server}__{tool.Name}") ||
                             GlobMatch(p, $"[{tool.Server}] {tool.Name}"));

    private static RouteDecision? ResolveByPrefix(string tool, HashSet<string> serverNames)
    {
        var parts = tool.Split("__", 3);
        if (parts.Length == 3 && string.Equals(parts[0], "mcp", StringComparison.OrdinalIgnoreCase) &&
            serverNames.Contains(parts[1]))
            return new RouteDecision { Kind = "upstream", Server = parts[1], Tool = parts[2], Reason = "by-prefix" };
        if (parts.Length == 2 && serverNames.Contains(parts[0]))
            return new RouteDecision { Kind = "upstream", Server = parts[0], Tool = parts[1], Reason = "by-prefix" };
        var dot = tool.Split('.', 2);
        if (dot.Length == 2 && serverNames.Contains(dot[0]))
            return new RouteDecision { Kind = "upstream", Server = dot[0], Tool = dot[1], Reason = "by-prefix" };
        return null;
    }

    private static string StripPrefix(string tool, string server)
    {
        var mcpPrefix = $"mcp__{server}__";
        if (tool.StartsWith(mcpPrefix, StringComparison.OrdinalIgnoreCase)) return tool[mcpPrefix.Length..];
        var prefix = $"{server}__";
        if (tool.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return tool[prefix.Length..];
        var dotPrefix = server + ".";
        if (tool.StartsWith(dotPrefix, StringComparison.OrdinalIgnoreCase)) return tool[dotPrefix.Length..];
        return tool;
    }

    internal static bool GlobMatch(string pattern, string value)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        var normalizedPattern = pattern.Replace('\\', '/');
        var normalizedValue = value.Replace('\\', '/');
        var regex = "^" + Regex.Escape(normalizedPattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(normalizedValue, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline);
    }
}
