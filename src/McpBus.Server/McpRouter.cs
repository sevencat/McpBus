using System.Text.Json.Nodes;
using McpBus.Router;
using McpBus.Shared;

namespace McpBus.Server;

/// <summary>
/// MCP 工具汇聚路由器（设计 §9.2 / §9.3）：把 <see cref="RuleRouter"/> 与 <see cref="UpstreamPool"/>
/// 接到 <see cref="McpProtocol"/>；负责 stage 推导、tools/list 合并、tools/call 转发与上游错误包装。
/// </summary>
public sealed class McpRouter : IMcpExternalRouter
{
    private const string HeaderWorkspace = "X-McpBus-Workspace";
    private const string HeaderConversation = "X-McpBus-ConversationId";
    private const string HeaderJob = "X-McpBus-JobId";
    private const string HeaderIssue = "X-McpBus-Issue";
    private const string HeaderInternal = "X-McpBus-Internal";
    private const string HeaderStage = "X-McpBus-Stage";

    private readonly McpConfigStore _config;
    private readonly UpstreamPool _upstreams;
    private readonly McpBusStore _store;
    private readonly AlertHub _alerts;

    public McpRouter(McpConfigStore config, UpstreamPool upstreams, McpBusStore store, AlertHub alerts)
    {
        _config = config;
        _upstreams = upstreams;
        _store = store;
        _alerts = alerts;
    }

    /// <summary>从 HTTP 头构造调用上下文；<c>_stage</c> 仅接受 Server 内部来源（凭 token + X-McpBus-Internal: 1）。</summary>
    public static McpCallContext FromHttp(HttpContext ctx)
    {
        string? Header(string name) => ctx.Request.Headers.TryGetValue(name, out var v) ? v.ToString() : null;
        var internalSource = string.Equals(Header(HeaderInternal), "1", StringComparison.Ordinal);
        return new McpCallContext(
            Header(HeaderWorkspace) ?? "",
            Header(HeaderConversation) ?? "",
            Header(HeaderJob) ?? "",
            Header(HeaderIssue) ?? "",
            internalSource ? Header(HeaderStage) ?? "" : "",
            internalSource);
    }

    public string ResolveStage(McpCallContext ctx)
    {
        if (ctx.InternalSource && IsStage(ctx.StageOverride)) return ctx.StageOverride.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(ctx.JobId) &&
            _store.UnfinishedQaJobs().Any(j => string.Equals(j.JobId, ctx.JobId, StringComparison.Ordinal)))
            return "qa";
        if (!string.IsNullOrWhiteSpace(ctx.ConversationId) &&
            _store.ListRuns(state: RunStates.QaRunning, limit: 200)
                .Any(r => string.Equals(r.ConversationId, ctx.ConversationId, StringComparison.Ordinal)))
            return "qa";
        return "coding";
    }

    public RouteRequest BuildRequest(McpCallContext ctx, string tool = "")
    {
        var stage = ResolveStage(ctx);
        return new RouteRequest
        {
            Workspace = ctx.Workspace,
            ConversationId = ctx.ConversationId,
            Stage = stage,
            Tool = tool,
            Issue = ctx.Issue,
            Server = ParsePrefixServer(tool)
        };
    }

    public RouteDecision TryRoute(McpCallContext ctx, string tool) =>
        RuleRouter.Resolve(BuildRequest(ctx, tool), _config.Rules, _config.Servers);

    public async Task<JsonObject> ToolsListAsync(McpCallContext context, CancellationToken cancellationToken = default)
    {
        // 首次需要时拉取 lazy 上游目录；已有缓存时不重复启动（设计 §9.3）。
        await _upstreams.EnsureCatalogsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var tools = new JsonArray();
        foreach (var (name, description, schema) in McpProtocol.ToolDefinitions)
        {
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = JsonNode.Parse(schema)!.AsObject()
            });
        }

        var (external, warnings) = RuleRouter.ExposedTools(_config.Rules, _config.Servers,
            _upstreams.GetTools(), McpProtocol.ToolDefinitions.Count, RuleRouter.DefaultMaxExposedTools);
        foreach (var tool in external)
        {
            JsonNode? schema = null;
            try { schema = JsonNode.Parse(tool.InputSchema); } catch { }
            tools.Add(new JsonObject
            {
                ["name"] = tool.ExposedName,
                ["description"] = $"[{tool.Server}] {tool.Description}",
                ["inputSchema"] = schema ?? new JsonObject { ["type"] = "object" }
            });
        }

        if (warnings.Count > 0)
            _alerts.Publish("mcp.tools.warning", new { warnings });
        return new JsonObject { ["tools"] = tools };
    }

    public async Task<JsonObject> CallToolAsync(string name, JsonNode? arguments,
        McpCallContext context, CancellationToken cancellationToken = default)
    {
        var req = BuildRequest(context, name);
        var decision = RuleRouter.Resolve(req, _config.Rules, _config.Servers);

        if (decision.Kind == "deny")
            return McpProtocol.ToolError("ROUTE_DENIED", $"工具被规则禁止: {name}（ruleSet={decision.RuleSet}）");
        if (decision.Kind == "no-match")
        {
            // 内置业务工具始终可用；ROUTE_NO_MATCH 只针对未命中规则的外部工具。
            if (McpProtocol.ToolDefinitions.Any(t => t.Name == name))
                return _builtinCaller(name, arguments);
            return McpProtocol.ToolError(ErrorCodes.RouteNoMatch, $"没有命中的路由规则: {name}");
        }
        if (decision.Kind == "builtin")
            return _builtinCaller(decision.Tool, arguments);

        try
        {
            var ctx = new PlaceholderContext
            {
                WorkspacePath = req.Workspace,
                DataDir = _config.DataDir,
                JobId = req.Stage == "qa" ? context.JobId : "",
                JobWorkDir = req.Stage == "qa" && !string.IsNullOrWhiteSpace(context.JobId)
                    ? Path.Combine(_config.DataDir, "jobs", context.JobId)
                    : ""
            };
            var result = await _upstreams.CallToolAsync(decision.Server, decision.Tool, arguments, ctx, cancellationToken)
                .ConfigureAwait(false);
            if (result is not JsonObject obj) return AsSuccess(new JsonObject());
            if (obj.TryGetPropertyValue("isError", out var isError) && isError is JsonNode n &&
                string.Equals(n.ToJsonString(), "true", StringComparison.OrdinalIgnoreCase))
                return AsError($"[{decision.Server}] {ExtractText(obj)}");
            return obj;
        }
        catch (Exception ex)
        {
            // 上游异常包装成 [<server>] 原文返回给模型，不抛到 MCP 层（设计 §9.3）。
            return AsError($"[{decision.Server}] {ex.Message}");
        }
    }

    // 由宿主在 McpProtocol 构造完成后注入，避免循环依赖。
    private Func<string, JsonNode?, JsonObject> _builtinCaller =
        (_, _) => McpProtocol.ToolError("INTERNAL_ERROR", "内置工具分发器未初始化");

    internal void SetBuiltinCaller(Func<string, JsonNode?, JsonObject> caller) => _builtinCaller = caller;

    private static JsonObject AsSuccess(JsonObject result) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.ToJsonString() }),
        ["isError"] = false
    };

    private static JsonObject AsError(string text) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = true
    };

    private static string ExtractText(JsonObject obj)
    {
        if (obj.TryGetPropertyValue("content", out var content) && content is JsonArray arr)
        {
            var texts = arr.OfType<JsonObject>()
                .Where(c => c.TryGetPropertyValue("type", out var t) && t?.GetValue<string>() == "text")
                .Select(c => c["text"]?.GetValue<string>() ?? "")
                .Where(s => s.Length > 0).ToList();
            if (texts.Count > 0) return string.Join("\n", texts);
        }
        return obj.ToJsonString();
    }

    private static bool IsStage(string? stage) =>
        stage is not null && (string.Equals(stage, "coding", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(stage, "qa", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(stage, "any", StringComparison.OrdinalIgnoreCase));

    private string ParsePrefixServer(string tool)
    {
        var names = _config.Servers.AllServers().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = tool.Split("__", 3);
        if (parts.Length == 3 && string.Equals(parts[0], "mcp", StringComparison.OrdinalIgnoreCase) &&
            names.Contains(parts[1])) return parts[1];
        if (parts.Length == 2 && names.Contains(parts[0])) return parts[0];
        var dot = tool.Split('.', 2);
        return dot.Length == 2 && names.Contains(dot[0]) ? dot[0] : "";
    }
}
