using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace McpBus.Shared;

/// <summary>
/// 最小 MCP 协议适配器：JSON-RPC 2.0 的 <c>initialize</c> / <c>tools/list</c> / <c>tools/call</c>。
/// 业务工具来自设计 §8；Server 的 <c>/mcp</c> 与 Proxy 透传共用这一份清单定义。
/// </summary>
public sealed class McpProtocol
{
    public const string ServerName = "mcpbus";
    public const string ServerVersion = "0.1.0";
    public const string ProtocolVersion = "2025-03-26";

    private readonly BusService _bus;
    private readonly IMcpExternalRouter? _router;

    public McpProtocol(BusService bus, IMcpExternalRouter? router = null)
    {
        _bus = bus;
        _router = router;
    }

    public JsonNode? Handle(JsonElement message) => HandleAsync(message).GetAwaiter().GetResult();

    public async Task<JsonNode?> HandleAsync(JsonElement message, McpCallContext? context = null,
        CancellationToken cancellationToken = default)
    {
        var method = message.TryGetProperty("method", out var m) ? m.GetString() ?? "" : "";
        var isNotification = method.StartsWith("notifications/", StringComparison.Ordinal);
        var id = message.TryGetProperty("id", out var idEl) ? JsonNode.Parse(idEl.GetRawText()) : null;
        JsonElement? parameters = message.TryGetProperty("params", out var p) ? p : null;
        var effectiveContext = context ?? new McpCallContext();
        // _stage 显式覆盖只接受 Server 内部来源（设计 §9.2）；模型经 Proxy 调用不可伪造。
        if (effectiveContext.InternalSource && parameters is { } ps && ps.ValueKind == JsonValueKind.Object &&
            ps.TryGetProperty("_stage", out var stageEl) && stageEl.ValueKind == JsonValueKind.String)
        {
            effectiveContext = effectiveContext with { StageOverride = stageEl.GetString() ?? "" };
        }

        if (isNotification) return null;

        try
        {
            JsonNode? result = method switch
            {
                "initialize" => InitializeResult(),
                "ping" => new JsonObject(),
                "tools/list" => _router is not null
                    ? await _router.ToolsListAsync(effectiveContext, cancellationToken).ConfigureAwait(false)
                    : new JsonObject { ["tools"] = ToolsArray() },
                "tools/call" => await CallToolAsync(parameters, effectiveContext, cancellationToken).ConfigureAwait(false),
                _ => null
            };

            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
            if (result is null)
                response["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" };
            else
                response["result"] = result;
            return response;
        }
        catch (Exception ex)
        {
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
            response["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
            return response;
        }
    }

    private static JsonObject InitializeResult() => new()
    {
        ["protocolVersion"] = ProtocolVersion,
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
        ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
        ["instructions"] = "McpBus 任务编排工具：先 beads_get_next_task 领取任务；编码完成后用 delegate_testing 委托 QA；QA 通过后用 beads_close_task 关单。"
    };

    private static JsonArray ToolsArray()
    {
        var tools = new JsonArray();
        foreach (var (name, description, schema) in ToolDefinitions)
        {
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["inputSchema"] = JsonNode.Parse(schema)!.AsObject()
            });
        }
        return tools;
    }

    /// <summary>工具名 / 描述 / inputSchema（设计 §8）。</summary>
    public static readonly IReadOnlyList<(string Name, string Description, string Schema)> ToolDefinitions =
    [
        ("beads_get_next_task",
            "领取当前工作区最高优先级、无阻塞的任务并 claim（status=in_progress）。返回 {issue, runId} 或 issue:null+blocked。",
            """
            {"type":"object","properties":{"workspacePath":{"type":"string","description":"工作区根目录（.bdsharp 所在目录或其子目录）"},"conversationId":{"type":"string","description":"可选：IDE 会话 id"}},"required":["workspacePath"]}
            """),
        ("beads_show_task",
            "只读查看任务详情与该任务的历史 QA verdict。",
            """
            {"type":"object","properties":{"issueId":{"type":"string"},"workspacePath":{"type":"string"}},"required":["issueId"]}
            """),
        ("delegate_testing",
            "委托 QA 执行器验证当前改动（必须先有活动任务；通过后才能 beads_close_task）。返回文本首行是机器可解析的结论行 [MCPBUS-QA] status=… job=… verdict=…，其后是 JSON 报告（status/report/qaJobId/verdictId/runId/runState/retryCount…）。",
            """
            {"type":"object","properties":{"workspacePath":{"type":"string"},"featureSummary":{"type":"string","description":"本次改动的功能摘要"},"changedFiles":{"type":"array","items":{"type":"string"}},"conversationId":{"type":"string"},"issueId":{"type":"string","description":"可选：显式指定任务 id，缺省取当前活动中任务"}},"required":["workspacePath","featureSummary"]}
            """),
        ("beads_close_task",
            "关单（受 QA 门禁保护）。最近一次 QA verdict 非 passed 时返回 closed:false, rejected:true, reason。",
            """
            {"type":"object","properties":{"workspacePath":{"type":"string"},"issueId":{"type":"string"},"summary":{"type":"string","description":"完成内容摘要（写入 close_reason）"},"conversationId":{"type":"string"}},"required":["workspacePath","issueId","summary"]}
            """),
        ("beads_create_task",
            "新建任务（可选 parentId 归属史诗、dependsOn 声明依赖）。",
            """
            {"type":"object","properties":{"workspacePath":{"type":"string"},"title":{"type":"string"},"description":{"type":"string"},"priority":{"type":"integer","minimum":0,"maximum":4},"type":{"type":"string"},"parentId":{"type":"string"},"dependsOn":{"type":"array","items":{"type":"string"}}},"required":["workspacePath","title"]}
            """),
        ("beads_add_comment",
            "给任务追加评论（记录 QA 结论/失败原因）。",
            """
            {"type":"object","properties":{"workspacePath":{"type":"string"},"issueId":{"type":"string"},"text":{"type":"string"}},"required":["workspacePath","issueId","text"]}
            """),
        ("mcpbus_status",
            "查看当前 Run 状态、最近 QA 结论与阻塞项数量（用于自检当前任务是否已验证）。",
            """
            {"type":"object","properties":{"workspacePath":{"type":"string"}}}
            """)
    ];

    private async Task<JsonObject> CallToolAsync(JsonElement? parameters, McpCallContext? context, CancellationToken ct)
    {
        if (parameters is null || !parameters.Value.TryGetProperty("name", out var nameEl))
            return ToolError("INVALID_ARGUMENT", "缺少工具名");

        var name = nameEl.GetString() ?? "";
        JsonElement? arguments = parameters.Value.TryGetProperty("arguments", out var a) ? a : null;
        if (_router is not null)
            return await _router.CallToolAsync(name,
                arguments is { } el ? JsonNode.Parse(el.GetRawText()) : null,
                context ?? new McpCallContext(), ct).ConfigureAwait(false);
        return CallToolCore(name, arguments);
    }

    /// <summary>供 route.builtin 别名调用内置业务工具。</summary>
    public JsonObject CallBuiltin(string name, JsonNode? arguments)
        => CallToolCore(name, arguments is null ? null : JsonDocument.Parse(arguments.ToJsonString()).RootElement.Clone());

    private JsonObject CallToolCore(string name, JsonElement? arguments)
    {
        if (name == "delegate_testing")
        {
            // 设计 §8：delegate_testing 返回文本以机器可解析的结论行开头（[MCPBUS-QA] status=… job=… verdict=…），
            // 其后是 JSON 报告（status/report/qaJobId/verdictId/runId/runState…）。
            var (envelope, report) = _bus.DelegateTestingAsync(Arg.Delegate(arguments)).GetAwaiter().GetResult();
            return ToMcpResult(envelope, report);
        }

        var toolEnvelope = name switch
        {
            "beads_get_next_task" => _bus.GetNextTask(Arg.NextTask(arguments).WorkspacePath, Arg.NextTask(arguments).ConversationId),
            "beads_show_task" => _bus.ShowTask(Arg.ShowTask(arguments).WorkspacePath, Arg.ShowTask(arguments).IssueId),
            "beads_close_task" => _bus.CloseTask(Arg.Close(arguments).WorkspacePath, Arg.Close(arguments).IssueId, Arg.Close(arguments).Summary, Arg.Close(arguments).ConversationId),
            "beads_create_task" => CreateTool(arguments),
            "beads_add_comment" => _bus.AddComment(Arg.Comment(arguments).WorkspacePath, Arg.Comment(arguments).IssueId, Arg.Comment(arguments).Text),
            "mcpbus_status" => _bus.McpBusStatus(Arg.Status(arguments).WorkspacePath),
            _ => Envelope.Fail(ErrorCodes.RouteNoMatch, $"未知工具: {name}（一期未启用外部 MCP 汇聚路由）")
        };

        return ToMcpResult(toolEnvelope);
    }

    private Envelope CreateTool(JsonElement? arguments)
    {
        var a = Arg.Create(arguments);
        return _bus.CreateTask(a.WorkspacePath, a.Title, a.Description, a.Priority, a.Type, a.ParentId, a.DependsOn);
    }

    /// <summary>把统一信封转为 MCP tools/call 结果：成功为 content 文本，失败为 isError+JSON。</summary>
    public static JsonObject ToMcpResult(Envelope envelope)
    {
        if (envelope.Ok)
        {
            var text = envelope.Data is null ? "{}" : Serialize(envelope.Data);
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                ["isError"] = false
            };
        }

        var payload = new JsonObject
        {
            ["ok"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = envelope.Error?.Code,
                ["message"] = envelope.Error?.Message,
                ["retryable"] = envelope.Error?.Retryable ?? false
            }
        };
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString() }),
            ["isError"] = true
        };
    }

    /// <summary>
    /// delegate_testing 专用结果（设计 §8）：首行 <c>[MCPBUS-QA] status=… job=… verdict=…</c>，
    /// 第二行起是 JSON 报告，失败时为 <c>{ok:false,error:{…},report:{…}}</c>（仍带结论行，模型/脚本都能解析）。
    /// </summary>
    public static JsonObject ToMcpResult(Envelope envelope, DelegateTestingResultData? report)
    {
        if (report is null) return ToMcpResult(envelope);
        var conclusion = string.IsNullOrEmpty(report.ConclusionLine)
            ? DelegateTestingResultData.BuildConclusionLine(report.Status, report.QaJobId, report.VerdictId)
            : report.ConclusionLine;
        string body;
        var isError = !envelope.Ok;
        if (envelope.Ok)
        {
            body = Serialize(report);
        }
        else
        {
            var error = new JsonObject
            {
                ["code"] = envelope.Error?.Code,
                ["message"] = envelope.Error?.Message,
                ["retryable"] = envelope.Error?.Retryable ?? false
            };
            var payload = new JsonObject
            {
                ["ok"] = false,
                ["error"] = error,
                ["report"] = JsonNode.Parse(Serialize(report))
            };
            body = payload.ToJsonString();
        }
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = conclusion + "\n" + body }),
            ["isError"] = isError
        };
    }

    public static string Serialize(object value)
    {
        var info = McpBusJsonContext.Default.GetTypeInfo(value.GetType()) as JsonTypeInfo;
        if (info is not null) return JsonSerializer.Serialize(value, info);
        return JsonSerializer.Serialize(value, value.GetType(), new JsonSerializerOptions { WriteIndented = false });
    }

    public static JsonObject ToolError(string code, string message)
    {
        var payload = new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["retryable"] = false } };
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString() }),
            ["isError"] = true
        };
    }
}
