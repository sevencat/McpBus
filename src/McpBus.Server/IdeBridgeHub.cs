using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace McpBus.Server;

/// <summary>本机 IDE 实例描述（来自 .codebuddy/ide-acp/&lt;pid&gt;.json，经 Proxy --ide-bridge 上报）。</summary>
public sealed record IdeBridgeInstance(
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("socket")] string Socket,
    [property: JsonPropertyName("cwd")] string? Cwd,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("alive")] bool Alive);

/// <summary>IDE 会话摘要。</summary>
public sealed record IdeBridgeConversation(
    [property: JsonPropertyName("instancePid")] int InstancePid,
    [property: JsonPropertyName("conversationId")] string ConversationId,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("activity")] string? Activity,
    [property: JsonPropertyName("state")] JsonNode? State);

/// <summary>IDE 上报事件（上行）。</summary>
public sealed record IdeBridgeEvent(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("instancePid")] int InstancePid,
    [property: JsonPropertyName("conversationId")] string ConversationId,
    [property: JsonPropertyName("payload")] JsonNode? Payload,
    [property: JsonPropertyName("ts")] string Ts);

/// <summary>Server 下发给 Proxy 转交本机 IDE 的请求。</summary>
public sealed record IdeBridgeRequest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("instancePid")] int InstancePid,
    [property: JsonPropertyName("method")] string Method,
    [property: JsonPropertyName("params")] JsonObject Params,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt);

/// <summary>桥接异常：统一携带可供 REST 信封使用的错误码。</summary>
public sealed class IdeBridgeException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = code is "IDE_BRIDGE_OFFLINE" or "IDE_REQUEST_TIMEOUT";
}

internal sealed record IdeBridgePending(
    string Id, int InstancePid, string Method, JsonObject Params, DateTimeOffset CreatedAt,
    TaskCompletionSource<JsonNode?> Completion);

/// <summary>
/// M6 远程形态的 IDE 事件中枢（设计 §4.3 / §8.1 / §8.6）：
/// Server 不直接连本机命名管道，只接收 Proxy --ide-bridge 上报的 IDE 状态/事件，
/// 并把 prompt/cancel/permission/question 请求放进待取队列，由 Proxy 轮询取回落到本机 IDE 后回传结果。
/// </summary>
public sealed class IdeBridgeHub
{
    private const int MaxEvents = 200;

    private readonly object _gate = new();
    private readonly Dictionary<int, IdeBridgeInstance> _instances = new();
    private readonly Dictionary<string, IdeBridgeConversation> _conversations = new();
    private readonly Queue<IdeBridgeEvent> _events = new();
    private readonly Dictionary<string, IdeBridgePending> _pending = new();
    private long _seq;

    public bool Connected { get; private set; }
    public string? BridgeId { get; private set; }
    public DateTimeOffset? LastSeen { get; private set; }

    /// <summary>Proxy 心跳/上报时登记桥接在线。</summary>
    public void Heartbeat(string? bridgeId)
    {
        lock (_gate)
        {
            Connected = true;
            BridgeId = bridgeId;
            LastSeen = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>桥接断开时把所有等待中的请求以 IDE_BRIDGE_OFFLINE 结束，避免 HTTP 调用挂到超时。</summary>
    public void Disconnect()
    {
        List<IdeBridgePending> pending;
        lock (_gate)
        {
            Connected = false;
            BridgeId = null;
            pending = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var item in pending)
            item.Completion.TrySetException(new IdeBridgeException("IDE_BRIDGE_OFFLINE", "本机 IDE 桥接已断开，请检查 McpBus.Proxy --ide-bridge"));
    }

    /// <summary>处理一批上行事件，返回入库数。instances / conversations 为全量快照语义。</summary>
    public int PushEvents(IReadOnlyList<IdeBridgeEvent> events)
    {
        if (events.Count == 0) return 0;
        lock (_gate)
        {
            Connected = true;
            LastSeen = DateTimeOffset.UtcNow;
            foreach (var evt in events)
            {
                if (string.Equals(evt.Kind, "instances", StringComparison.OrdinalIgnoreCase))
                    ApplyInstanceSnapshot(evt.Payload);
                else if (string.Equals(evt.Kind, "conversations", StringComparison.OrdinalIgnoreCase))
                    ApplyConversationSnapshot(evt.InstancePid, evt.Payload);
                else
                {
                    _events.Enqueue(evt);
                    while (_events.Count > MaxEvents) _events.Dequeue();
                }
            }
            return events.Count;
        }
    }

    private void ApplyInstanceSnapshot(JsonNode? payload)
    {
        if (payload is not JsonObject obj || obj["instances"] is not JsonArray items) return;
        var seen = new HashSet<int>();
        foreach (var item in items)
        {
            if (item is not JsonObject o) continue;
            int.TryParse(o["pid"]?.ToString(), out var pid);
            if (pid <= 0) continue;
            seen.Add(pid);
            _instances[pid] = new IdeBridgeInstance(
                pid,
                o["socket"]?.GetValue<string>() ?? "",
                o["cwd"]?.GetValue<string>(),
                DateTimeOffset.TryParse(o["updatedAt"]?.ToString(), out var ts) ? ts : DateTimeOffset.UtcNow,
                o["alive"] is JsonValue v && v.TryGetValue<bool>(out var alive) ? alive : true);
        }
        foreach (var pid in _instances.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            _instances.Remove(pid);
            foreach (var key in _conversations.Keys.Where(k => k.StartsWith(pid + "\u0000", StringComparison.Ordinal)).ToArray())
                _conversations.Remove(key);
        }
    }

    private void ApplyConversationSnapshot(int instancePid, JsonNode? payload)
    {
        if (payload is not JsonObject obj || obj["conversations"] is not JsonArray items) return;
        foreach (var key in _conversations.Keys.Where(k => k.StartsWith(instancePid + "\u0000", StringComparison.Ordinal)).ToArray())
            _conversations.Remove(key);
        foreach (var item in items)
        {
            if (item is not JsonObject o) continue;
            var id = o["conversationId"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id)) continue;
            _conversations[Key(instancePid, id)] = new IdeBridgeConversation(
                instancePid, id,
                o["title"]?.GetValue<string>(),
                o["activity"]?.GetValue<string>(),
                o["state"]?.DeepClone());
        }
    }

    public List<IdeBridgeInstance> Instances()
    {
        lock (_gate) return [.. _instances.Values.OrderByDescending(i => i.UpdatedAt)];
    }

    public List<IdeBridgeConversation> Conversations(int? instancePid)
    {
        lock (_gate) return [.. _conversations.Values
            .Where(c => instancePid is null || c.InstancePid == instancePid.Value)
            .OrderBy(c => c.InstancePid).ThenBy(c => c.ConversationId)];
    }

    public List<IdeBridgeEvent> Events(int? instancePid, int limit)
    {
        lock (_gate) return [.. _events
            .Where(e => instancePid is null || e.InstancePid == instancePid.Value)
            .TakeLast(Math.Clamp(limit, 1, MaxEvents))];
    }

    /// <summary>Proxy 轮询待下发的请求。</summary>
    public List<IdeBridgeRequest> PollRequests(int? instancePid)
    {
        lock (_gate) return [.. _pending.Values
            .Where(p => instancePid is null || p.InstancePid == instancePid.Value)
            .OrderBy(p => p.CreatedAt)
            .Select(p => new IdeBridgeRequest(p.Id, p.InstancePid, p.Method, (JsonObject)p.Params.DeepClone(), p.CreatedAt))];
    }

    /// <summary>Proxy 回传执行结果；返回 false 表示请求已超时/被移除。</summary>
    public bool Respond(string requestId, bool ok, JsonNode? result, string? error)
    {
        IdeBridgePending? pending;
        lock (_gate)
        {
            if (!_pending.Remove(requestId, out pending)) return false;
            LastSeen = DateTimeOffset.UtcNow;
        }
        if (ok) pending.Completion.TrySetResult(result);
        else pending.Completion.TrySetException(new IdeBridgeException("IDE_REQUEST_FAILED", error ?? "IDE 请求执行失败"));
        return true;
    }

    /// <summary>Server 发起一次上行请求（prompt / cancel / permission / question），等待 Proxy 回传。</summary>
    public async Task<JsonNode?> SendAsync(int instancePid, string method, JsonObject parameters,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        IdeBridgePending pending;
        lock (_gate)
        {
            if (!Connected)
                throw new IdeBridgeException("IDE_BRIDGE_OFFLINE", "本机未连接 McpBus.Proxy --ide-bridge，无法访问 IDE 实例");
            if (_instances.TryGetValue(instancePid, out var instance) && !instance.Alive)
                throw new IdeBridgeException("IDE_INSTANCE_OFFLINE", $"IDE 实例 {instancePid} 已退出");

            var id = $"req-{Interlocked.Increment(ref _seq)}";
            pending = new IdeBridgePending(id, instancePid, method, (JsonObject)parameters.DeepClone(),
                DateTimeOffset.UtcNow, new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously));
            _pending[id] = pending;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        try
        {
            return await pending.Completion.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate) _pending.Remove(pending.Id);
            throw new IdeBridgeException("IDE_REQUEST_TIMEOUT", $"IDE 请求 {method} 等待 Proxy 回传超时");
        }
    }

    private static string Key(int pid, string conversationId) => pid + "\u0000" + conversationId;
}
