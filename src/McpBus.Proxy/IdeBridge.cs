using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpBus.Issues;

namespace McpBus.Proxy;

/// <summary>本机 CodeBuddy IDE 实例（来自 ~/.codebuddy/ide-acp/&lt;pid&gt;.json）。Token 仅本机使用，绝不上报 Server。</summary>
public sealed record IdeInstanceInfo(
    int Pid, string Socket, string Token, string? Cwd, DateTimeOffset UpdatedAt, bool Alive)
{
    public JsonObject ToServerJson() => new()
    {
        ["pid"] = Pid,
        ["socket"] = Socket,
        ["cwd"] = Cwd,
        ["updatedAt"] = UpdatedAt.ToUnixTimeMilliseconds(),
        ["alive"] = Alive
    };
}

/// <summary>扫描本机 .codebuddy/ide-acp/*.json（与 CodeBuddyDesk 约定一致）。</summary>
public static class IdeAcpScanner
{
    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codebuddy", "ide-acp");

    public static List<IdeInstanceInfo> Scan(string? root = null)
    {
        var dir = root ?? DefaultRoot;
        var found = new List<IdeInstanceInfo>();
        if (!Directory.Exists(dir)) return found;

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;
                var socket = GetString(r, "socket");
                var token = GetString(r, "token");
                if (string.IsNullOrWhiteSpace(socket) || string.IsNullOrWhiteSpace(token)) continue;
                int.TryParse(GetString(r, "pid") ?? Path.GetFileNameWithoutExtension(file), out var pid);
                if (pid <= 0) continue;
                var cwd = GetString(r, "cwd");
                var updated = r.TryGetProperty("updatedAt", out var u) && u.TryGetInt64(out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                    : File.GetLastWriteTimeUtc(file);
                found.Add(new IdeInstanceInfo(pid, socket, token, cwd, updated, IsAlive(pid)));
            }
            catch (Exception)
            {
                // 损坏或正在写的 JSON 跳过，不影响其他实例。
            }
        }
        return [.. found.OrderByDescending(i => i.UpdatedAt)];
    }

    /// <summary>同一工作区可能有旧进程残留，按 cwd 取存活的最新一个。</summary>
    public static List<IdeInstanceInfo> ScanAlive(string? root = null) =>
        [.. Scan(root).Where(i => i.Alive)
            .GroupBy(i => (i.Cwd ?? "").ToLowerInvariant())
            .Select(g => g.First())];

    public static bool IsAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>到单个 IDE 实例命名管道的会话抽象（便于以假管道做单元测试）。</summary>
public interface IIdePipeSession : IAsyncDisposable
{
    Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken ct);
    IAsyncEnumerable<JsonObject> ReadNotificationsAsync(CancellationToken ct);
}

public interface IIdePipeSessionFactory
{
    Task<IIdePipeSession> ConnectAsync(IdeInstanceInfo instance, CancellationToken ct);
}

/// <summary>真实命名管道实现：bridge/initialize → conversation/list → conversation/attach，读取 messages/state 通知。</summary>
public sealed class NamedPipeIdeSessionFactory : IIdePipeSessionFactory
{
    private const string PipePrefix = @"\\.\pipe\";
    private const int ProtocolVersion = 1;

    public async Task<IIdePipeSession> ConnectAsync(IdeInstanceInfo instance, CancellationToken ct)
    {
        var name = instance.Socket.StartsWith(PipePrefix, StringComparison.Ordinal)
            ? instance.Socket[PipePrefix.Length..]
            : instance.Socket;
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var connectLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectLimit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await pipe.ConnectAsync(connectLimit.Token).ConfigureAwait(false);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var session = new NamedPipeIdeSession(pipe);
        try
        {
            var init = await session.RequestAsync("bridge/initialize", new JsonObject
            {
                ["token"] = instance.Token,
                ["protocolVersion"] = ProtocolVersion,
                ["client"] = new JsonObject
                {
                    ["name"] = "McpBus.Proxy", ["version"] = "0.1.0", ["kind"] = "standalone"
                }
            }, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (init is null || init["protocolVersion"] is null)
                throw new IOException("bridge/initialize 未得到答复");
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class NamedPipeIdeSession : IIdePipeSession
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamWriter _writer;
        private readonly Channel<JsonObject> _notifications = Channel.CreateUnbounded<JsonObject>();
        private readonly Dictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _readLoop;
        private long _nextId;

        public NamedPipeIdeSession(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            _readLoop = Task.Run(() => ReadLoopAsync(_stop.Token), _stop.Token);
        }

        public async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _nextId);
            var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_pending) _pending[id] = completion;
            var frame = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters
            };
            await _writer.WriteAsync(frame.ToJsonString() + "\n").ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                return await completion.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_pending) _pending.Remove(id);
            }
        }

        public IAsyncEnumerable<JsonObject> ReadNotificationsAsync(CancellationToken ct) =>
            _notifications.Reader.ReadAllAsync(ct);

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            try
            {
                using var reader = new StreamReader(_pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true);
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JsonNode? frame;
                    try { frame = JsonNode.Parse(line); }
                    catch (JsonException) { continue; }
                    if (frame is not JsonObject obj) continue;

                    if (obj["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var id))
                    {
                        TaskCompletionSource<JsonNode?>? pending;
                        lock (_pending) _pending.TryGetValue(id, out pending);
                        pending?.TrySetResult(obj["result"]?.DeepClone());
                    }
                    else if (obj["method"] is JsonValue methodValue && methodValue.TryGetValue<string>(out var method) &&
                             method.StartsWith("conversation/", StringComparison.Ordinal))
                    {
                        _notifications.Writer.TryWrite(obj);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            finally
            {
                _notifications.Writer.TryComplete();
                lock (_pending)
                {
                    foreach (var p in _pending.Values) p.TrySetResult(null);
                    _pending.Clear();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _notifications.Writer.TryComplete();
            try { await _writer.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await _pipe.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await Task.WhenAny(_readLoop, Task.Delay(500)).ConfigureAwait(false); } catch { }
            _stop.Dispose();
        }
    }
}

public sealed class IdeBridgeOptions
{
    public string Server { get; set; } = McpProxy.DefaultServer;
    public string? Token { get; set; }
    public string AcpRoot { get; set; } = IdeAcpScanner.DefaultRoot;
    public string BridgeId { get; set; } = $"proxy-{Environment.ProcessId}";
    public HttpClient? HttpClient { get; set; }
    public IIdePipeSessionFactory? SessionFactory { get; set; }
    public TextWriter? Stderr { get; set; }
    public TimeSpan ScanInterval { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(20);
}

public sealed record IdeBridgeCycleResult(int AliveInstances, int PushedEvents, int HandledRequests, int FailedRequests);

/// <summary>
/// M6 Proxy --ide-bridge 本机旁路（设计 §4.3 / §8.6）：
/// 上行：扫描 .codebuddy/ide-acp/*.json 与管道事件，经 HTTP 推 /api/ide/events；
/// 下行：轮询 /api/ide/bridge/requests，把 prompt/cancel/permission/question 落到本机 IDE 后回传 /api/ide/bridge/respond。
/// </summary>
public sealed class IdeBridge : IAsyncDisposable
{
    private const int MaxAttachments = 8;

    private readonly IdeBridgeOptions _options;
    private readonly HttpClient _http;
    private readonly IIdePipeSessionFactory _factory;
    private readonly string _server;
    private readonly Dictionary<int, SessionEntry> _sessions = new();
    private DateTime _lastScan = DateTime.MinValue;
    private List<IdeInstanceInfo> _instances = [];

    public IdeBridge(IdeBridgeOptions options)
    {
        _options = options;
        _server = options.Server.TrimEnd('/');
        _http = options.HttpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(6) };
        _factory = options.SessionFactory ?? new NamedPipeIdeSessionFactory();
    }

    /// <summary>执行一轮扫描 + 事件上行 + 请求下行；返回计数便于测试与诊断。</summary>
    public async Task<IdeBridgeCycleResult> ExecuteCycleAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var scanned = now - _lastScan >= _options.ScanInterval;
        if (scanned)
        {
            _lastScan = now;
            _instances = IdeAcpScanner.ScanAlive(_options.AcpRoot);
        }

        var pushed = 0;
        if (scanned)
            pushed += await PostEventsAsync(BuildSnapshotEvents(), ct).ConfigureAwait(false);

        foreach (var instance in _instances)
        {
            if (!_sessions.TryGetValue(instance.Pid, out var entry))
            {
                try
                {
                    entry = await ConnectAsync(instance, ct).ConfigureAwait(false);
                    _sessions[instance.Pid] = entry;
                }
                catch (Exception ex)
                {
                    Log($"连接 IDE {instance.Pid} 失败: {ex.Message}");
                    continue;
                }
                pushed += await PostEventsAsync([BuildConversationEvent(entry)], ct).ConfigureAwait(false);
            }
            else
            {
                entry.Instance = instance;
                if (scanned)
                    pushed += await PostEventsAsync([BuildConversationEvent(entry)], ct).ConfigureAwait(false);
            }
        }

        foreach (var pid in _sessions.Keys.Where(k => _instances.All(i => i.Pid != k)).ToArray())
        {
            if (_sessions.Remove(pid, out var dead)) await dead.Session.DisposeAsync().ConfigureAwait(false);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{_server}/api/ide/bridge/requests?bridgeId={Uri.EscapeDataString(_options.BridgeId)}");
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        var requests = doc.RootElement.GetProperty("data").EnumerateArray().ToArray();

        var handled = 0;
        var failed = 0;
        foreach (var item in requests)
        {
            var requestId = GetStr(item, "id") ?? "";
            var pid = GetInt(item, "instancePid");
            var method = GetStr(item, "method") ?? "";
            var parameters = item.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(p.GetRawText()) as JsonObject ?? new JsonObject() : new JsonObject();

            JsonNode? result = null;
            var ok = false;
            string? error = null;
            try
            {
                if (!_sessions.TryGetValue(pid, out var entry))
                    throw new InvalidOperationException($"本机没有 IDE 实例 {pid} 的连接");
                result = await entry.Session.RequestAsync(method, parameters, _options.RequestTimeout, ct).ConfigureAwait(false);
                ok = true;
                handled++;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                failed++;
            }
            await PostRespondAsync(requestId, ok, result, error, ct).ConfigureAwait(false);
        }

        return new IdeBridgeCycleResult(_instances.Count, pushed, handled, failed);
    }

    /// <summary>常驻循环：持续扫描 IDE 并转发请求，直到取消。</summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ExecuteCycleAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"IDE 旁路轮询失败: {ex.Message}");
            }
            try { await Task.Delay(_options.PollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<SessionEntry> ConnectAsync(IdeInstanceInfo instance, CancellationToken ct)
    {
        var session = await _factory.ConnectAsync(instance, ct).ConfigureAwait(false);
        var entry = new SessionEntry(instance, session);
        try
        {
            var list = await session.RequestAsync("conversation/list", new JsonObject { ["limit"] = 20 },
                TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (list is JsonObject obj && obj["conversations"] is JsonArray items)
            {
                foreach (var conv in items.Take(MaxAttachments))
                {
                    var id = conv?["conversationId"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(id)) continue;
                    await session.RequestAsync("conversation/attach", new JsonObject { ["conversationId"] = id },
                        TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                    entry.Conversations.Add(id);
                }
            }
            entry.NotifyLoop = Task.Run(() => PumpNotificationsAsync(entry, ct), ct);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return entry;
    }

    private async Task PumpNotificationsAsync(SessionEntry entry, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in entry.Session.ReadNotificationsAsync(ct).ConfigureAwait(false))
            {
                var method = frame["method"]?.GetValue<string>() ?? "";
                var kind = method.Contains("messages", StringComparison.OrdinalIgnoreCase) ? "message" : "state";
                var payload = frame["params"]?.DeepClone();
                var evt = new JsonObject
                {
                    ["kind"] = kind,
                    ["instancePid"] = entry.Instance.Pid,
                    ["conversationId"] = payload?["conversationId"]?.GetValue<string>() ?? "",
                    ["payload"] = payload,
                    ["ts"] = DateTimeOffset.UtcNow.ToString("O")
                };
                try { await PostEventsAsync([evt], ct).ConfigureAwait(false); }
                catch (Exception ex) { Log($"上报 IDE 事件失败: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log($"IDE 通知循环结束: {ex.Message}"); }
    }

    private List<JsonObject> BuildSnapshotEvents()
    {
        var snapshot = new JsonObject { ["instances"] = new JsonArray([.. _instances.Select(i => (JsonNode?)i.ToServerJson())]) };
        return [new JsonObject
        {
            ["kind"] = "instances",
            ["instancePid"] = 0,
            ["conversationId"] = "",
            ["payload"] = snapshot,
            ["ts"] = DateTimeOffset.UtcNow.ToString("O")
        }];
    }

    private static JsonObject BuildConversationEvent(SessionEntry entry) => new()
    {
        ["kind"] = "conversations",
        ["instancePid"] = entry.Instance.Pid,
        ["conversationId"] = "",
        ["payload"] = new JsonObject
        {
            ["conversations"] = new JsonArray([.. entry.Conversations.Select(id => (JsonNode?)new JsonObject
            {
                ["conversationId"] = id, ["activity"] = "idle"
            })])
        },
        ["ts"] = DateTimeOffset.UtcNow.ToString("O")
    };

    private async Task<int> PostEventsAsync(IReadOnlyList<JsonObject> events, CancellationToken ct)
    {
        if (events.Count == 0) return 0;
        var body = new JsonObject
        {
            ["bridgeId"] = _options.BridgeId,
            ["events"] = new JsonArray([.. events.Select(e => (JsonNode?)e)])
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_server}/api/ide/events")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("accepted", out var a)
            ? a.GetInt32() : 0;
    }

    private async Task PostRespondAsync(string requestId, bool ok, JsonNode? result, string? error, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["requestId"] = requestId,
            ["ok"] = ok,
            ["result"] = result?.DeepClone(),
            ["error"] = error
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_server}/api/ide/bridge/respond")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        AddAuth(req);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) Log($"回传 IDE 结果失败: HTTP {(int)resp.StatusCode}");
    }

    private void AddAuth(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("X-McpBus-IdeBridge", "1");
        if (!string.IsNullOrWhiteSpace(_options.Token))
        {
            req.Headers.TryAddWithoutValidation(ServerToken.HeaderName, _options.Token);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _options.Token);
        }
    }

    private void Log(string message) => _options.Stderr?.WriteLine($"[McpBus.Proxy --ide-bridge] {message}");

    private static string? GetStr(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int GetInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;

    private sealed class SessionEntry(IdeInstanceInfo instance, IIdePipeSession session)
    {
        public IdeInstanceInfo Instance { get; set; } = instance;
        public IIdePipeSession Session { get; } = session;
        public List<string> Conversations { get; } = [];
        public Task? NotifyLoop { get; set; }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _sessions.Values)
        {
            try { entry.NotifyLoop?.Wait(TimeSpan.FromSeconds(1)); } catch { }
            await entry.Session.DisposeAsync().ConfigureAwait(false);
        }
        _sessions.Clear();
    }
}
