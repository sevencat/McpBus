using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using McpBus.Issues;

namespace McpBus.Proxy;

/// <summary>
/// stdio MCP &lt;-&gt; HTTP /mcp 透传核心（设计 §8.6）。一行 JSON-RPC 进、一行响应出。
/// 不依赖 ModelContextProtocol 包；仅当 Server 不可达时本地兜底（tools/list 空列表、tools/call 连接失败文本、initialize 最小结果）。
/// </summary>
public sealed class McpProxy
{
    public const string DefaultServer = "http://127.0.0.1:5188";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _http;
    private readonly string _server;
    private readonly string _workspace;
    private readonly string? _token;
    private readonly bool _ideBridge;
    private readonly bool _failOpen;
    private readonly TextWriter? _stderr;
    private long _progressSeq;

    /// <summary>收到 Server SSE 进度事件时回调，由宿主把 MCP 通知写到 stdout。</summary>
    public Action<string>? OnNotification { get; set; }

    public McpProxy(HttpClient http, string server, string? workspace, string? token,
        bool ideBridge = false, bool failOpen = false, TextWriter? stderr = null)
    {
        _http = http;
        _server = server.TrimEnd('/');
        _workspace = workspace ?? "";
        _token = token;
        _ideBridge = ideBridge;
        _failOpen = failOpen;
        _stderr = stderr;
    }

    /// <summary>把一行输入转为一行输出；通知（notifications/*）或 202 空体返回 null。</summary>
    public async Task<string?> HandleLineAsync(string line, CancellationToken ct = default)
    {
        string? method = null;
        var id = default(JsonElement);
        var hasId = false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String)
                {
                    method = m.GetString() ?? "";
                }
                if (doc.RootElement.TryGetProperty("id", out var idEl))
                {
                    id = idEl.Clone();
                    hasId = idEl.ValueKind != JsonValueKind.Null;
                }
            }
        }
        catch (JsonException ex)
        {
            return ErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        if (method is not null && method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            _ = BestEffortNotifyAsync(line, ct);
            return null;
        }

        try
        {
            using var request = BuildRequest(line);
            using var resp = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) return null;
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                return ErrorResponse(NodeFromId(id),
                    -32001, "McpBus.Server 拒绝请求（401）：token 不匹配，请检查 <DataDir>/server.token 或 --token");
            }
            return body;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return OfflineResponse(method, id, hasId, ex);
        }
    }

    /// <summary>
    /// 把 Server 的 /api/events SSE 事件转换成 MCP notifications/progress 写回 IDE（设计 §8.6，可选）。
    /// 连不上或中途断开只记日志，绝不影响 stdio 主流程。
    /// </summary>
    public async Task RunSseProgressAsync(CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_server}/api/events");
            AddAuth(request);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _stderr?.WriteLine($"[McpBus.Proxy] SSE 进度订阅失败: HTTP {(int)response.StatusCode}");
                return;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8, false, 8192, leaveOpen: true);
            string? currentKind = null;
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    currentKind = line["event: ".Length..].Trim();
                    continue;
                }
                if (!line.StartsWith("data: ", StringComparison.Ordinal) || OnNotification is null) continue;
                JsonNode? payload;
                try { payload = JsonNode.Parse(line["data: ".Length..]); }
                catch (JsonException) { continue; }
                if (payload is not JsonObject obj) continue;

                var kind = currentKind ?? obj["kind"]?.GetValue<string>() ?? "event";
                var seq = obj["seq"]?.GetValue<long>() ?? Interlocked.Increment(ref _progressSeq);
                var text = obj.ToJsonString(Relaxed);
                var notification = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "notifications/progress",
                    ["params"] = new JsonObject
                    {
                        ["progressToken"] = "mcpbus-events",
                        ["progress"] = seq,
                        ["message"] = $"{kind}: {text}"
                    }
                }.ToJsonString(Relaxed);
                OnNotification(notification);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _stderr?.WriteLine($"[McpBus.Proxy] SSE 进度订阅已停止: {ex.Message}");
        }
    }

    private HttpRequestMessage BuildRequest(string line)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{_server}/mcp");
        request.Content = new StringContent(line, Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("X-McpBus-Client", "McpBus.Proxy");
        if (!string.IsNullOrWhiteSpace(_workspace)) request.Headers.TryAddWithoutValidation("X-McpBus-Workspace", _workspace);
        if (_ideBridge) request.Headers.TryAddWithoutValidation("X-McpBus-IdeBridge", "1");
        AddAuth(request);
        return request;
    }

    private void AddAuth(HttpRequestMessage request)
    {
        if (!string.IsNullOrWhiteSpace(_token))
        {
            request.Headers.TryAddWithoutValidation(ServerToken.HeaderName, _token);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }
    }

    private async Task BestEffortNotifyAsync(string line, CancellationToken ct)
    {
        try
        {
            using var request = BuildRequest(line);
            using var _ = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch
        {
            if (_failOpen) _stderr?.WriteLine($"[McpBus.Proxy] 通知转发失败: {_server}/mcp");
        }
    }

    private string? OfflineResponse(string? method, JsonElement id, bool hasId, Exception ex)
    {
        if (!hasId) return null;
        var reason = ex is TaskCanceledException or OperationCanceledException ? "请求超时" : ex.Message;
        var message = $"[McpBus连接失败] 请确认 McpBus.Server 已在 {_server} 运行。错误: {reason}";

        if (method == "tools/call")
        {
            var payload = new JsonObject
            {
                ["ok"] = false,
                ["error"] = new JsonObject { ["code"] = "SERVER_UNREACHABLE", ["message"] = message, ["retryable"] = true }
            }.ToJsonString(Relaxed);
            var result = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload }),
                ["isError"] = true
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = NodeFromId(id), ["result"] = result }.ToJsonString(Relaxed);
        }

        if (method == "tools/list")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NodeFromId(id),
                ["result"] = new JsonObject { ["tools"] = new JsonArray() }
            }.ToJsonString(Relaxed);
        }

        if (method == "initialize")
        {
            var result = new JsonObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                ["serverInfo"] = new JsonObject { ["name"] = "mcpbus", ["version"] = "0.1.0" },
                ["instructions"] = message
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = NodeFromId(id), ["result"] = result }.ToJsonString(Relaxed);
        }

        if (method == "ping")
        {
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = NodeFromId(id), ["result"] = new JsonObject() }.ToJsonString(Relaxed);
        }

        return ErrorResponse(NodeFromId(id), -32002, message);
    }

    public static JsonNode? NodeFromId(JsonElement id) =>
        id.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(id.GetRawText());

    public static string ErrorResponse(JsonNode? id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        }.ToJsonString(Relaxed);
}
