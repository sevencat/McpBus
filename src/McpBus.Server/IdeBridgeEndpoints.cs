using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Shared;

namespace McpBus.Server;

/// <summary>
/// M6 IDE 事件旁路的 Server 侧端点（设计 §8.1 / §8.6）：
/// 上行 Proxy 推送 /api/ide/events 与心跳/待取请求/回传结果；
/// 下行 /api/ide/prompt、/cancel、/permission/respond、/question/respond 经 <see cref="IdeBridgeHub"/> 落到本机 IDE。
/// </summary>
public static class IdeBridgeEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static void Map(WebApplication app, IdeBridgeHub hub, Func<HttpContext, IResult?> authorize,
        BlockerService? blockers = null, McpBusStore? store = null, AutoAdvanceScheduler? autoAdvance = null)
    {
        // 上行：Proxy --ide-bridge 推送本机 IDE 实例/会话/消息事件
        app.MapPost("/api/ide/events", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            if (body.ValueKind != JsonValueKind.Object) return Fail("INVALID_PARAMS", "请求体必须是 JSON 对象");
            var bridgeId = Str(body, "bridgeId");
            var events = new List<IdeBridgeEvent>();

            if (body.TryGetProperty("events", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (TryParseEvent(item, out var evt)) events.Add(evt!);
            }
            else if (TryParseEvent(body, out var single))
            {
                events.Add(single!);
            }
            else
            {
                return Fail("INVALID_PARAMS", "缺少 events 数组或事件字段");
            }

            hub.Heartbeat(bridgeId);
            var accepted = hub.PushEvents(events);
            if (blockers is not null)
            {
                foreach (var evt in events.Where(e =>
                    string.Equals(e.Kind, "state", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.Kind, "message", StringComparison.OrdinalIgnoreCase)))
                {
                    await blockers.IngestStateAsync(evt.InstancePid, evt.ConversationId, evt.Payload).ConfigureAwait(false);
                }
            }
            // §6.5-5：用户手动发送消息时 Forget，重置该会话的冷却/重复计数。
            if (autoAdvance is not null)
            {
                foreach (var evt in events.Where(e => string.Equals(e.Kind, "message", StringComparison.OrdinalIgnoreCase)))
                {
                    if (IsUserMessage(evt.Payload))
                        autoAdvance.Forget(evt.InstancePid, evt.ConversationId);
                }
            }
            return Ok(new { accepted, connected = hub.Connected });
        });

        app.MapPost("/api/ide/bridge/heartbeat", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var bridgeId = Str(body, "bridgeId");
            hub.Heartbeat(bridgeId);
            return Ok(new { connected = true, bridgeId, lastSeen = hub.LastSeen });
        });

        app.MapGet("/api/ide/instances", (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            return Ok(hub.Instances());
        });

        app.MapGet("/api/ide/conversations", (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var instance = ParsePid(ctx.Request.Query["instance"].ToString());
            return Ok(hub.Conversations(instance));
        });

        app.MapGet("/api/ide/events", (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var instance = ParsePid(ctx.Request.Query["instance"].ToString());
            int.TryParse(ctx.Request.Query["limit"].ToString(), out var limit);
            return Ok(hub.Events(instance, limit <= 0 ? 50 : limit));
        });

        // 下行：Proxy 轮询 Server 待发请求，并把本机 IDE 的执行结果回传
        app.MapGet("/api/ide/bridge/requests", (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            hub.Heartbeat(StrJsonElement(ctx.Request.Query["bridgeId"].ToString()));
            var instance = ParsePid(ctx.Request.Query["instancePid"].ToString());
            return Ok(hub.PollRequests(instance));
        });

        app.MapPost("/api/ide/bridge/respond", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var requestId = Str(body, "requestId");
            if (string.IsNullOrEmpty(requestId)) return Fail("INVALID_PARAMS", "缺少 requestId");
            var ok = body.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var result = body.TryGetProperty("result", out var resEl) && resEl.ValueKind != JsonValueKind.Null
                ? JsonNode.Parse(resEl.GetRawText()) : null;
            var error = Str(body, "error");
            var accepted = hub.Respond(requestId, ok, result, error);
            return Ok(new { accepted });
        });

        app.MapPost("/api/ide/bridge/disconnect", (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            hub.Disconnect();
            return Ok(new { connected = false });
        });

        // 设计 §8.1：上行反控 IDE 的四个入口
        app.MapPost("/api/ide/prompt", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var pid = Int(body, "instancePid");
            var conversationId = Str(body, "conversationId") ?? "";
            var text = Str(body, "text") ?? "";
            if (pid <= 0 || string.IsNullOrEmpty(conversationId)) return Fail("INVALID_PARAMS", "需要 instancePid 与 conversationId");
            var (result, ok) = await Dispatch(ctx, hub, pid, "prompt/submit", new JsonObject
            {
                ["conversationId"] = conversationId,
                ["prompt"] = text
            }).ConfigureAwait(false);
            if (ok) autoAdvance?.Forget(pid, conversationId);
            return result;
        });

        app.MapPost("/api/ide/cancel", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var pid = Int(body, "instancePid");
            var conversationId = Str(body, "conversationId") ?? "";
            if (pid <= 0 || string.IsNullOrEmpty(conversationId)) return Fail("INVALID_PARAMS", "需要 instancePid 与 conversationId");
            var (result, _) = await Dispatch(ctx, hub, pid, "prompt/cancel", new JsonObject
            {
                ["conversationId"] = conversationId
            }).ConfigureAwait(false);
            return result;
        });

        app.MapPost("/api/ide/permission/respond", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var pid = Int(body, "instancePid");
            var conversationId = Str(body, "conversationId") ?? "";
            var requestId = Str(body, "requestId") ?? "";
            var optionId = Str(body, "optionId") ?? "";
            if (pid <= 0 || string.IsNullOrEmpty(conversationId) || string.IsNullOrEmpty(requestId) || string.IsNullOrEmpty(optionId))
                return Fail("INVALID_PARAMS", "需要 instancePid、conversationId、requestId 与 optionId");
            var (result, ok) = await Dispatch(ctx, hub, pid, "permission/respond", new JsonObject
            {
                ["conversationId"] = conversationId,
                ["requestId"] = requestId,
                ["optionId"] = optionId
            }).ConfigureAwait(false);
            if (ok) blockers?.Resolve(requestId, "permission/respond", optionId);
            return result;
        });

        app.MapPost("/api/ide/question/respond", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            var body = await ReadJson(ctx).ConfigureAwait(false);
            var pid = Int(body, "instancePid");
            var conversationId = Str(body, "conversationId") ?? "";
            var requestId = Str(body, "requestId") ?? "";
            var answers = body.TryGetProperty("answers", out var ans) && ans.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(ans.GetRawText()) as JsonObject ?? new JsonObject() : new JsonObject();
            if (pid <= 0 || string.IsNullOrEmpty(conversationId) || string.IsNullOrEmpty(requestId))
                return Fail("INVALID_PARAMS", "需要 instancePid、conversationId 与 requestId");
            var (result, ok) = await Dispatch(ctx, hub, pid, "question/respond", new JsonObject
            {
                ["conversationId"] = conversationId,
                ["requestId"] = requestId,
                ["answers"] = answers
            }).ConfigureAwait(false);
            if (ok) blockers?.Resolve(requestId, "question/respond");
            return result;
        });

        // M2 阻塞项与自动放行白名单（设计 §6.6）
        app.MapGet("/api/blockers", (HttpContext ctx, string? workspace, bool? includeResolved) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            return Ok(new
            {
                blockers = blockers?.Active(workspace, includeResolved: includeResolved == true) ?? new List<BlockerDto>(),
                autoApprove = blockers?.GetRules() ?? new AutoApproveRules()
            });
        });

        app.MapPut("/api/blockers/auto-approve", async (HttpContext ctx) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            if (blockers is null) return Fail("UNAVAILABLE", "阻塞项服务未启用");
            var body = await ReadJson(ctx).ConfigureAwait(false);
            if (body.ValueKind != JsonValueKind.Object) return Fail("INVALID_PARAMS", "请求体必须是 JSON 对象");
            var rules = new AutoApproveRules
            {
                Enabled = body.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.True,
                Commands = ReadStrings(body, "commands"),
                Tools = ReadStrings(body, "tools")
            };
            blockers.SetRules(rules);
            return Ok(new { rules, note = "已保存并立即生效；写操作始终需要人工审批" });
        });

        app.MapGet("/api/audit", (HttpContext ctx, int? limit) =>
        {
            if (authorize(ctx) is { } denied) return denied;
            return Ok(store?.ListAudit(limit ?? 100) ?? new List<InvocationAuditDto>());
        });
    }

    private static async Task<(IResult Result, bool Ok)> Dispatch(HttpContext ctx, IdeBridgeHub hub, int pid, string method, JsonObject parameters)
    {
        try
        {
            var result = await hub.SendAsync(pid, method, parameters, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return (Ok(new { ok = true, method, result }), true);
        }
        catch (IdeBridgeException ex)
        {
            return (Fail(ex.Code, ex.Message, ex.Retryable), false);
        }
    }

    private static bool IsUserMessage(JsonNode? payload)
    {
        if (payload is not JsonObject obj) return false;
        var role = obj["role"]?.GetValue<string>()
            ?? obj["message"]?["role"]?.GetValue<string>()
            ?? obj["data"]?["role"]?.GetValue<string>();
        return string.Equals(role, "user", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseEvent(JsonElement el, out IdeBridgeEvent? evt)
    {
        evt = null;
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("kind", out var kindEl) ||
            kindEl.ValueKind != JsonValueKind.String) return false;
        var kind = kindEl.GetString() ?? "";
        var pid = Int(el, "instancePid");
        var conversationId = Str(el, "conversationId") ?? "";
        JsonNode? payload = null;
        if (el.TryGetProperty("payload", out var p) && p.ValueKind != JsonValueKind.Null)
        {
            try { payload = JsonNode.Parse(p.GetRawText()); }
            catch (JsonException) { return false; }
        }
        var ts = Str(el, "ts") ?? DateTimeOffset.UtcNow.ToString("O");
        evt = new IdeBridgeEvent(kind, pid, conversationId, payload, ts);
        return true;
    }

    private static IResult Ok(object? data) =>
        Results.Text(JsonSerializer.Serialize(Envelope.Success(data), JsonOptions), "application/json; charset=utf-8");

    private static IResult Fail(string code, string message, bool retryable = false) =>
        Results.Text(JsonSerializer.Serialize(Envelope.Fail(code, message, retryable), JsonOptions),
            "application/json; charset=utf-8");

    private static async Task<JsonElement> ReadJson(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string? Str(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int Int(JsonElement body, string name)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        return int.TryParse(v.ToString(), out var parsed) ? parsed : 0;
    }

    private static List<string> ReadStrings(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return [];
        return [.. arr.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString() ?? "")
            .Where(x => !string.IsNullOrWhiteSpace(x))];
    }

    private static int? ParsePid(string raw) =>
        int.TryParse(raw, out var pid) && pid > 0 ? pid : null;

    private static string? StrJsonElement(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw;
}
