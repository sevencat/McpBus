using System.Text.RegularExpressions;

namespace McpBus.Router;

/// <summary>配置解析/校验失败（启动时 fail fast，不静默降级）。消息中不含 env/header 密钥值。</summary>
public sealed class ConfigValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public ConfigValidationException(string message, IReadOnlyList<string>? errors = null) : base(message)
        => Errors = errors ?? [message];
}

public static class ConfigValidator
{
    public const string ByPrefix = "by-prefix";

    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase) { "stdio", "http" };
    private static readonly HashSet<string> Startups = new(StringComparer.OrdinalIgnoreCase) { "lazy", "eager" };
    private static readonly HashSet<string> ToolModes = new(StringComparer.OrdinalIgnoreCase) { "all", "allowlist", "regex" };
    private static readonly HashSet<string> Stages = new(StringComparer.OrdinalIgnoreCase) { "coding", "qa", "any" };

    public static void Validate(ServersConfig config, string source = "servers.json")
    {
        var errors = new List<string>();
        foreach (var (name, srv) in config.AllServers())
        {
            var prefix = $"{source}: servers.{name}";
            if (string.IsNullOrWhiteSpace(name)) errors.Add($"{source}: 上游名称不能为空");
            if (srv is null) { errors.Add($"{prefix}: 配置不能为 null"); continue; }

            if (!Types.Contains(srv.Type)) errors.Add($"{prefix}.type 必须是 stdio 或 http");
            if (!Startups.Contains(srv.Startup)) errors.Add($"{prefix}.startup 必须是 lazy 或 eager");
            if (srv.IdleTimeoutSec <= 0) errors.Add($"{prefix}.idleTimeoutSec 必须 > 0");
            if (srv.CallTimeoutMs <= 0) errors.Add($"{prefix}.callTimeoutMs 必须 > 0");

            if (string.Equals(srv.Type, "stdio", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(srv.Command)) errors.Add($"{prefix}.command 不能为空");
                if (srv.Url is not null) errors.Add($"{prefix}: stdio 上游不应配置 url");
            }
            else if (string.Equals(srv.Type, "http", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(srv.Url)) errors.Add($"{prefix}.url 不能为空");
                else if (!srv.Url.Contains("${") && !IsHttpUrl(srv.Url))
                    errors.Add($"{prefix}.url 必须是 http(s) 绝对地址");
                if (!string.IsNullOrWhiteSpace(srv.Command)) errors.Add($"{prefix}: http 上游不应配置 command");
            }

            ValidateTools(srv.Tools, prefix, errors);
        }
        ThrowIfErrors("servers.json 校验失败", errors);
    }

    public static void Validate(RulesConfig config, ServersConfig servers, string source = "rules.json")
    {
        var errors = new List<string>();
        var serverNames = servers.AllServers().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ruleSetNames = config.RuleSets.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (setName, set) in config.RuleSets)
        {
            var setPrefix = $"{source}: ruleSets.{setName}";
            if (string.IsNullOrWhiteSpace(setName)) errors.Add($"{source}: ruleSet 名称不能为空");
            if (set is null) { errors.Add($"{setPrefix}: 配置不能为 null"); continue; }
            for (var i = 0; i < set.Rules.Count; i++)
            {
                var prefix = $"{setPrefix}.rules[{i}]";
                var match = set.Rules[i].Match;
                ValidateGlobs(match.Workspace, prefix + ".match.workspace", errors);
                ValidateGlobs(match.ConversationId, prefix + ".match.conversationId", errors);
                ValidateGlobs(match.Tool, prefix + ".match.tool", errors);
                ValidateGlobs(match.Server, prefix + ".match.server", errors);
                ValidateGlobs(match.Issue, prefix + ".match.issue", errors);
                foreach (var stage in match.Stage)
                {
                    if (!Stages.Contains(stage)) errors.Add($"{prefix}.match.stage 非法值（仅 coding/qa/any）");
                }

                var route = set.Rules[i].Route;
                var targets = (route.Deny ? 1 : 0) +
                              (string.IsNullOrWhiteSpace(route.Server) ? 0 : 1) +
                              (string.IsNullOrWhiteSpace(route.Builtin) ? 0 : 1);
                if (targets != 1)
                    errors.Add($"{prefix}.route 必须且只能指定 deny、server、builtin 之一");
                if (!string.IsNullOrWhiteSpace(route.Server) &&
                    !string.Equals(route.Server, ByPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !serverNames.Contains(route.Server))
                    errors.Add($"{prefix}.route.server 引用了不存在的上游: {route.Server}");
            }
        }

        foreach (var (workspace, ov) in config.WorkspaceOverrides)
        {
            var prefix = $"{source}: workspaceOverrides[{workspace}]";
            if (string.IsNullOrWhiteSpace(workspace)) errors.Add($"{source}: workspaceOverrides 的键不能为空");
            foreach (var name in ov.EnabledRuleSets)
            {
                if (!ruleSetNames.Contains(name)) errors.Add($"{prefix}.enabledRuleSets 引用了不存在的 ruleSet: {name}");
            }
            foreach (var name in ov.ExtraServers)
            {
                if (!serverNames.Contains(name)) errors.Add($"{prefix}.extraServers 引用了不存在的上游: {name}");
            }
        }

        foreach (var (stage, names) in config.Default.StageRules)
        {
            if (!Stages.Contains(stage)) errors.Add($"{source}: default.stageRules 非法阶段: {stage}");
            foreach (var name in names)
            {
                if (!ruleSetNames.Contains(name)) errors.Add($"{source}: default.stageRules[{stage}] 引用了不存在的 ruleSet: {name}");
            }
        }

        if (!string.IsNullOrWhiteSpace(config.Fallback) &&
            !string.Equals(config.Fallback, ByPrefix, StringComparison.OrdinalIgnoreCase))
            errors.Add($"{source}: fallback 仅支持空（ROUTE_NO_MATCH）或 by-prefix");

        ThrowIfErrors("rules.json 校验失败", errors);
    }

    public static void ValidateResolved(ServerConfigDto resolved, string name)
    {
        var errors = new List<string>();
        var prefix = $"servers.{name}";
        if (string.Equals(resolved.Type, "stdio", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(resolved.Command))
            errors.Add($"{prefix}.command 占位符替换后为空");
        if (string.Equals(resolved.Type, "http", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(resolved.Url) || !IsHttpUrl(resolved.Url)))
            errors.Add($"{prefix}.url 占位符替换后不是合法的 http(s) 地址");
        ThrowIfErrors("上游配置占位符替换后校验失败", errors);
    }

    private static void ValidateTools(ServerToolsDto tools, string prefix, List<string> errors)
    {
        if (!ToolModes.Contains(tools.Mode))
        {
            errors.Add($"{prefix}.tools.mode 必须是 all、allowlist 或 regex");
            return;
        }
        if (string.Equals(tools.Mode, "allowlist", StringComparison.OrdinalIgnoreCase) && tools.Names.Count == 0)
            errors.Add($"{prefix}.tools.names 在 allowlist 模式下不能为空");
        if (string.Equals(tools.Mode, "regex", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(tools.Pattern)) errors.Add($"{prefix}.tools.pattern 在 regex 模式下不能为空");
            else
            {
                try { _ = new Regex(tools.Pattern); }
                catch (ArgumentException) { errors.Add($"{prefix}.tools.pattern 不是合法正则表达式"); }
            }
        }
    }

    private static void ValidateGlobs(List<string> values, string field, List<string> errors)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) errors.Add($"{field} 不能包含空白模式");
        }
    }

    private static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static void ThrowIfErrors(string title, List<string> errors)
    {
        if (errors.Count == 0) return;
        throw new ConfigValidationException($"{title}: {string.Join("; ", errors)}", errors);
    }
}
