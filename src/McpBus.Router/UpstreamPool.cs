using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace McpBus.Router;

/// <summary>
/// 上游 MCP 客户端池（设计 §9.2 / §9.3 / §9.4）：stdio/http 接入、lazy/eager 启动、
/// idleTimeoutSec 回收、callTimeoutMs 超时、initialize + tools/list 目录 SQLite 缓存、
/// tools.mode 裁剪、崩溃熔断（&gt;3 次/5 分钟降级，60s 后半开或 refresh）、可用视图不泄露密钥。
/// </summary>
public sealed class UpstreamPool : IDisposable
{
    private readonly McpConfigStore _config;
    private readonly McpToolCache _cache;
    private readonly IUpstreamTransportFactory _factory;
    private readonly PlaceholderContext _defaultContext;
    private readonly Dictionary<string, UpstreamClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer? _idleTimer;
    private bool _disposed;

    /// <summary>熔断半开冷却时长（设计 §9.3：默认 60s）。</summary>
    public TimeSpan CircuitCooldown { get; }

    public UpstreamPool(McpConfigStore config, string databasePath, PlaceholderContext? defaultContext = null,
        IUpstreamTransportFactory? factory = null, bool startIdleTimer = true, TimeSpan? circuitCooldown = null)
    {
        _config = config;
        _cache = new McpToolCache(databasePath);
        _factory = factory ?? new DefaultTransportFactory();
        CircuitCooldown = circuitCooldown ?? TimeSpan.FromSeconds(60);
        _defaultContext = defaultContext ?? new PlaceholderContext
        {
            WorkspacePath = config.DataDir,
            DataDir = config.DataDir
        };
        foreach (var name in config.Servers.AllServers().Keys)
        {
            var client = new UpstreamClient(this, name);
            client.LoadCachedTools();
            _clients[name] = client;
        }
        if (startIdleTimer) _idleTimer = new Timer(_ => SweepIdle(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    public List<UpstreamView> GetUpstreams()
    {
        lock (_gate)
            return _clients.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => c.View()).ToList();
    }

    public List<UpstreamTool> GetTools()
    {
        lock (_gate)
            return _clients.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .SelectMany(c => c.Tools).ToList();
    }

    public List<CatalogView> GetCatalog() => GetTools()
        .Select(t => new CatalogView(t.Server, t.Name, t.Description, t.InputSchema, t.Hash)).ToList();

    /// <summary>首次需要时懒启动并返回 tools/call 结果。</summary>
    public async Task<JsonNode?> CallToolAsync(string server, string tool, JsonNode? arguments = null,
        PlaceholderContext? context = null, CancellationToken cancellationToken = default)
    {
        var client = Find(server);
        try
        {
            await client.EnsureStartedAsync(context ?? _defaultContext, cancellationToken).ConfigureAwait(false);
            return await client.SendAsync("tools/call", new JsonObject
            {
                ["name"] = tool,
                ["arguments"] = arguments?.DeepClone() ?? new JsonObject()
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            client.RecordFailure(ex);
            throw;
        }
    }

    /// <summary>刷新全部或指定上游的工具目录；失败时沿用缓存并标红。</summary>
    public async Task<List<RefreshResult>> RefreshAsync(string? server = null,
        PlaceholderContext? context = null, CancellationToken cancellationToken = default)
    {
        List<UpstreamClient> targets;
        lock (_gate)
            targets = server is null
                ? _clients.Values.ToList()
                : _clients.TryGetValue(server, out var one) ? [one] : [];

        var results = new List<RefreshResult>();
        foreach (var client in targets)
        {
            try
            {
                var count = await client.RefreshAsync(context ?? _defaultContext, cancellationToken).ConfigureAwait(false);
                results.Add(new RefreshResult(client.Name, true, count, ""));
            }
            catch (Exception ex)
            {
                client.RecordFailure(ex);
                results.Add(RefreshResult.FromException(client.Name, ex));
            }
        }
        return results;
    }

    /// <summary>首次需要时（如 tools/list）为尚无目录的上游拉取 initialize + tools/list；已有缓存直接沿用。</summary>
    public async Task EnsureCatalogsAsync(PlaceholderContext? context = null, CancellationToken cancellationToken = default)
    {
        List<UpstreamClient> targets;
        lock (_gate)
            targets = _clients.Values.Where(c => c.ToolCount == 0).ToList();
        foreach (var client in targets)
        {
            if (cancellationToken.IsCancellationRequested) break;
            try { await client.RefreshAsync(context ?? _defaultContext, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { client.RecordFailure(ex); }
        }
    }

    /// <summary>启动时拉起 <c>startup: eager</c> 的上游；失败只记录健康状态，不阻断服务启动。</summary>
    public async Task StartEagerAsync(CancellationToken cancellationToken = default)
    {
        foreach (var client in EagerClients())
        {
            try { await client.EnsureStartedAsync(_defaultContext, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { client.RecordFailure(ex); }
        }
    }

    /// <summary>空闲回收与熔断半开检查；也由后台定时器每 10 秒调用。</summary>
    public void SweepIdle()
    {
        if (_disposed) return;
        lock (_gate)
        {
            foreach (var client in _clients.Values) client.SweepIdle();
        }
    }

    private List<UpstreamClient> EagerClients()
    {
        lock (_gate)
            return _clients.Values
                .Where(c => string.Equals(c.Config.Startup, "eager", StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    private UpstreamClient Find(string server)
    {
        lock (_gate)
            return _clients.TryGetValue(server, out var client)
                ? client
                : throw new InvalidOperationException($"上游不存在: {server}");
    }

    private readonly object _gate = new();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleTimer?.Dispose();
        lock (_gate)
        {
            foreach (var client in _clients.Values) client.Dispose();
        }
        _cache.Dispose();
    }

    private sealed class UpstreamClient
    {
        private readonly UpstreamPool _pool;
        private readonly SemaphoreSlim _startGate = new(1, 1);
        private readonly Queue<DateTimeOffset> _failures = new();
        private readonly object _stateGate = new();
        private IUpstreamTransport? _transport;
        private string? _resolvedKey;
        private List<UpstreamTool> _tools = [];
        private DateTimeOffset? _cachedAt;
        private DateTimeOffset _lastUsed = DateTimeOffset.MinValue;
        private DateTimeOffset? _circuitOpenUntil;
        private string _error = "";

        public UpstreamClient(UpstreamPool pool, string name)
        {
            _pool = pool;
            Name = name;
        }

        public string Name { get; }
        public ServerConfigDto Config => _pool._config.Servers.AllServers()[Name];
        public IReadOnlyList<UpstreamTool> Tools { get { lock (_stateGate) return _tools; } }
        public int ToolCount { get { lock (_stateGate) return _tools.Count; } }

        public void LoadCachedTools()
        {
            var cached = _pool._cache.Load(Name);
            lock (_stateGate)
            {
                if (cached.Count == 0) return;
                _tools = cached;
                _cachedAt = DateTimeOffset.UtcNow;
                _lastUsed = _cachedAt.Value;
            }
        }

        public async Task EnsureStartedAsync(PlaceholderContext ctx, CancellationToken ct)
        {
            await _startGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                CheckCircuit();
                var resolved = _pool._config.ResolveServer(Name, ctx);
                var key = ResolvedKey(resolved);
                lock (_stateGate)
                {
                    if (_transport is not null && _transport.IsAlive && _resolvedKey == key)
                    {
                        _lastUsed = DateTimeOffset.UtcNow;
                        return;
                    }
                }

                StopTransport();
                var transport = _pool._factory.Create(Name, resolved, TimeSpan.FromMilliseconds(resolved.CallTimeoutMs));
                try
                {
                    await InitializeAsync(transport, ct).ConfigureAwait(false);
                    var tools = await FetchToolsAsync(transport, resolved, Name, ct).ConfigureAwait(false);
                    var now = DateTimeOffset.UtcNow;
                    _pool._cache.Save(Name, tools);
                    lock (_stateGate)
                    {
                        _tools = tools;
                        _cachedAt = now;
                        _transport = transport;
                        _resolvedKey = key;
                        _error = "";
                        _lastUsed = now;
                    }
                }
                catch
                {
                    transport.Dispose();
                    throw;
                }
            }
            finally { _startGate.Release(); }
        }

        public async Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken ct)
        {
            IUpstreamTransport transport;
            lock (_stateGate)
            {
                transport = _transport ?? throw new InvalidOperationException($"上游 {Name} 未启动");
                _lastUsed = DateTimeOffset.UtcNow;
            }
            try
            {
                return await transport.SendAsync(method, parameters, ct).ConfigureAwait(false);
            }
            catch
            {
                StopTransport();
                throw;
            }
        }

        public async Task<int> RefreshAsync(PlaceholderContext ctx, CancellationToken ct)
        {
            await _startGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_stateGate)
                {
                    _circuitOpenUntil = null;
                    _failures.Clear();
                }
                StopTransport();
                var resolved = _pool._config.ResolveServer(Name, ctx);
                var transport = _pool._factory.Create(Name, resolved, TimeSpan.FromMilliseconds(resolved.CallTimeoutMs));
                try
                {
                    await InitializeAsync(transport, ct).ConfigureAwait(false);
                    var tools = await FetchToolsAsync(transport, resolved, Name, ct).ConfigureAwait(false);
                    var now = DateTimeOffset.UtcNow;
                    _pool._cache.Save(Name, tools);
                    lock (_stateGate)
                    {
                        _tools = tools;
                        _cachedAt = now;
                        _transport = transport;
                        _resolvedKey = ResolvedKey(resolved);
                        _error = "";
                        _lastUsed = now;
                    }
                    return tools.Count;
                }
                catch
                {
                    transport.Dispose();
                    throw;
                }
            }
            finally { _startGate.Release(); }
        }

        public void RecordFailure(Exception ex)
        {
            var now = DateTimeOffset.UtcNow;
            StopTransport();
            lock (_stateGate)
            {
                _failures.Enqueue(now);
                while (_failures.Count > 0 && now - _failures.Peek() > TimeSpan.FromMinutes(5)) _failures.Dequeue();
                if (_failures.Count > 3) _circuitOpenUntil = now + _pool.CircuitCooldown;
                _error = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
            }
        }

        public void SweepIdle()
        {
            var now = DateTimeOffset.UtcNow;
            lock (_stateGate)
            {
                if (_circuitOpenUntil is { } until && now >= until)
                {
                    _circuitOpenUntil = null;
                    _failures.Clear();
                    _error = "";
                }
                var idle = TimeSpan.FromSeconds(Config.IdleTimeoutSec > 0 ? Config.IdleTimeoutSec : 900);
                if (_transport is not null && now - _lastUsed >= idle)
                {
                    try { _transport.Dispose(); } catch { }
                    _transport = null;
                    _resolvedKey = null;
                }
                else if (_transport is not null && !_transport.IsAlive)
                {
                    try { _transport.Dispose(); } catch { }
                    _transport = null;
                    _resolvedKey = null;
                    _error = "上游进程已退出";
                }
            }
        }

        public UpstreamView View()
        {
            var now = DateTimeOffset.UtcNow;
            var cfg = Config;
            lock (_stateGate)
            {
                var circuitOpen = _circuitOpenUntil is { } until && now < until;
                var running = _transport is not null && _transport.IsAlive;
                var state = circuitOpen ? "circuit-open" : running ? "running" : _tools.Count > 0 ? "cached" : "stopped";
                return new UpstreamView(Name, cfg.Type, cfg.Tools.Mode, cfg.Startup,
                    !circuitOpen && _error.Length == 0,
                    state, _tools.Count, cfg.Env.Count > 0, cfg.Headers.Count > 0, _error,
                    _cachedAt?.ToString("O"));
            }
        }

        public void Dispose()
        {
            StopTransport();
            _startGate.Dispose();
        }

        private void CheckCircuit()
        {
            lock (_stateGate)
            {
                if (_circuitOpenUntil is not { } until) return;
                if (DateTimeOffset.UtcNow < until)
                    throw new InvalidOperationException($"上游 {Name} 熔断中（{Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds):0}s 后半开，或调用 refresh）");
                _circuitOpenUntil = null;
                _failures.Clear();
                _error = "";
            }
        }

        private void StopTransport()
        {
            IUpstreamTransport? transport;
            lock (_stateGate)
            {
                transport = _transport;
                _transport = null;
                _resolvedKey = null;
            }
            try { transport?.Dispose(); } catch { }
        }

        private static async Task InitializeAsync(IUpstreamTransport transport, CancellationToken ct)
        {
            await transport.SendAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "mcpbus", ["version"] = "0.1.0" }
            }, ct).ConfigureAwait(false);
            await transport.SendAsync("notifications/initialized", null, ct).ConfigureAwait(false);
        }

        private static async Task<List<UpstreamTool>> FetchToolsAsync(IUpstreamTransport transport,
            ServerConfigDto resolved, string serverName, CancellationToken ct)
        {
            var result = await transport.SendAsync("tools/list", null, ct).ConfigureAwait(false);
            var arr = result is JsonObject obj && obj.TryGetPropertyValue("tools", out var t) ? t as JsonArray : null;
            var tools = new List<UpstreamTool>();
            if (arr is null) return tools;
            foreach (var item in arr)
            {
                if (item is not JsonObject tool) continue;
                var name = tool["name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                var description = tool["description"]?.GetValue<string>() ?? "";
                var schema = tool["inputSchema"]?.ToJsonString() ?? "{}";
                if (!Allowed(name, resolved.Tools)) continue;
                tools.Add(new UpstreamTool(serverName, name, description, schema,
                    UpstreamTool.ComputeHash(name, description, schema)));
            }
            return tools;
        }

        private static bool Allowed(string name, ServerToolsDto tools) =>
            string.Equals(tools.Mode, "allowlist", StringComparison.OrdinalIgnoreCase)
                ? tools.Names.Contains(name, StringComparer.Ordinal)
                : !string.Equals(tools.Mode, "regex", StringComparison.OrdinalIgnoreCase) ||
                  (!string.IsNullOrWhiteSpace(tools.Pattern) && Regex.IsMatch(name, tools.Pattern));

        private static string ResolvedKey(ServerConfigDto r) => JsonSerializer.Serialize(new
        {
            r.Type, r.Command, r.Args, r.Env, r.Cwd, r.Url, r.Headers
        });
    }
}
