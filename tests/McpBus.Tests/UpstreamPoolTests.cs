using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Router;
using Xunit;

namespace McpBus.Tests;

/// <summary>M4 上游客户端池（设计 §9.2 / §9.3 / §9.4）：initialize/list/call、懒启动、eager、
/// idleTimeoutSec 回收、callTimeoutMs 超时、tools.mode 裁剪、SQLite 目录缓存、崩溃熔断与
/// /api/mcp/upstreams 不泄露密钥。</summary>
public sealed class UpstreamPoolTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private string McpDir => Path.Combine(_ws.DataDir, "mcp");
    private string ServersPath => Path.Combine(McpDir, "servers.json");
    private string DbPath => Path.Combine(_ws.DataDir, "mcpbus.db");

    private void WriteConfig(string serversJson)
    {
        Directory.CreateDirectory(McpDir);
        File.WriteAllText(ServersPath, serversJson, Encoding.UTF8);
        File.WriteAllText(Path.Combine(McpDir, "rules.json"), "{}", Encoding.UTF8);
    }

    private static PlaceholderContext Ctx(TestWorkspace ws) => new()
    {
        WorkspacePath = ws.Root,
        DataDir = ws.DataDir
    };

    private static JsonNode? StandardHandler(string method)
    {
        if (method == "notifications/initialized") return null;
        if (method == "initialize")
            return JsonNode.Parse("""{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"fake","version":"1.0"}}""");
        if (method == "tools/list")
            return JsonNode.Parse("""
                {"tools":[
                  {"name":"run_tests","description":"run tests","inputSchema":{"type":"object"}},
                  {"name":"dangerous_tool","description":"danger","inputSchema":{"type":"object"}}
                ]}
                """);
        if (method == "tools/call") return JsonNode.Parse("""{"content":[{"type":"text","text":"ok"}],"isError":false}""");
        return new JsonObject();
    }

    private static FakeTransport Fake(Func<string, JsonNode?, CancellationToken, Task<JsonNode?>>? handler = null)
        => new((method, _, ct) => handler is null ? Task.FromResult(StandardHandler(method)) : handler(method, null, ct));

    [Fact]
    public async Task Lazy_upstream_starts_on_first_call_and_filters_tools_by_mode()
    {
        WriteConfig("""
            {
              "servers": {
                "runner": {
                  "type": "stdio", "command": "fake", "startup": "lazy",
                  "tools": { "mode": "allowlist", "names": ["run_tests"] }
                }
              }
            }
            """);
        var factory = new FakeTransportFactory((_, _, _) => Fake());
        using var pool = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), factory, startIdleTimer: false);

        Assert.Equal(0, factory.CreateCount);
        Assert.Equal("stopped", pool.GetUpstreams()[0].State);

        var result = await pool.CallToolAsync("runner", "run_tests", new JsonObject { ["case"] = "a" });

        Assert.Equal(1, factory.CreateCount);
        Assert.Equal("ok", result!["content"]![0]!["text"]!.GetValue<string>());
        var calls = factory.Transports[0].Calls;
        Assert.Equal(["initialize", "notifications/initialized", "tools/list", "tools/call"], calls);
        var view = pool.GetUpstreams()[0];
        Assert.Equal("running", view.State);
        Assert.True(view.Healthy);
        Assert.Equal(1, view.ToolCount);
        Assert.Single(pool.GetCatalog());
        Assert.Equal("run_tests", pool.GetCatalog()[0].Name);
    }

    [Fact]
    public async Task Regex_tools_mode_filters_catalog()
    {
        WriteConfig("""
            {"servers":{"x":{"type":"stdio","command":"fake","tools":{"mode":"regex","pattern":"^run_"}}}}
            """);
        var factory = new FakeTransportFactory((_, _, _) => Fake());
        using var pool = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), factory, startIdleTimer: false);

        await pool.RefreshAsync();

        Assert.Equal(["run_tests"], pool.GetCatalog().Select(t => t.Name).ToArray());
    }

    [Fact]
    public async Task Eager_startup_pulls_catalog_at_start()
    {
        WriteConfig("""
            {"servers":{"x":{"type":"stdio","command":"fake","startup":"eager"}}}
            """);
        var factory = new FakeTransportFactory((_, _, _) => Fake());
        using var pool = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), factory, startIdleTimer: false);

        await pool.StartEagerAsync();

        Assert.Equal(1, factory.CreateCount);
        Assert.Equal(2, pool.GetCatalog().Count);
    }

    [Fact]
    public async Task Idle_timeout_reaps_transport_and_keeps_sqlite_catalog()
    {
        WriteConfig("""
            {"servers":{"x":{"type":"stdio","command":"fake","idleTimeoutSec":1}}}
            """);
        var factory = new FakeTransportFactory((_, _, _) => Fake());
        using var pool = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), factory, startIdleTimer: false);

        await pool.CallToolAsync("x", "run_tests");
        Assert.Equal("running", pool.GetUpstreams()[0].State);

        await Task.Delay(1100);
        pool.SweepIdle();
        Assert.Equal("cached", pool.GetUpstreams()[0].State);
        Assert.False(factory.Transports[0].IsAlive);
        Assert.Equal(2, pool.GetCatalog().Count);

        // SQLite 目录缓存跨重启可用
        using var reloaded = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), factory, startIdleTimer: false);
        Assert.Equal(2, reloaded.GetCatalog().Count);

        await pool.CallToolAsync("x", "run_tests");
        Assert.Equal(2, factory.CreateCount);
    }

    [Fact]
    public async Task Call_timeout_and_circuit_breaker_open_then_half_open_on_refresh()
    {
        WriteConfig("""
            {"servers":{"x":{"type":"stdio","command":"fake","callTimeoutMs":80}}}
            """);
        var factory = new FakeTransportFactory((_, _, _) => Fake(async (method, _, ct) =>
        {
            if (method == "tools/call")
            {
                await Task.Delay(5000, ct);
                return new JsonObject();
            }
            return StandardHandler(method);
        }));
        using var pool = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), factory,
            startIdleTimer: false, circuitCooldown: TimeSpan.FromMilliseconds(150));

        // 先拿到目录缓存
        await pool.RefreshAsync();
        Assert.Equal(2, pool.GetCatalog().Count);

        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => pool.CallToolAsync("x", "run_tests"));
        }
        var view = pool.GetUpstreams()[0];
        Assert.Equal("circuit-open", view.State);
        Assert.False(view.Healthy);
        Assert.Equal(2, view.ToolCount); // 沿用上次缓存

        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.CallToolAsync("x", "run_tests"));
        Assert.Contains("熔断中", blocked.Message);

        await Task.Delay(200);
        pool.SweepIdle();
        Assert.True(pool.GetUpstreams()[0].Healthy); // 冷却后半开

        // 再次触发熔断后 refresh 立即恢复
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => pool.CallToolAsync("x", "run_tests"));
        }
        Assert.Equal("circuit-open", pool.GetUpstreams()[0].State);
        var refresh = await pool.RefreshAsync();
        Assert.True(refresh[0].Ok);
        Assert.Equal("running", pool.GetUpstreams()[0].State);
    }

    [Fact]
    public async Task Http_upstream_rpc_and_upstreams_view_never_exposes_secrets()
    {
        const string secret = "Bearer sk-upstream-secret";
        var port = FreePort();
        string? seenAuth = null;
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        await using var fakeServer = builder.Build();
        fakeServer.MapPost("/mcp", async (HttpContext ctx) =>
        {
            seenAuth = ctx.Request.Headers.Authorization.ToString();
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString() ?? "";
            var result = StandardHandler(method);
            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = root.TryGetProperty("id", out var id) ? JsonNode.Parse(id.GetRawText()) : null,
                ["result"] = result
            };
            return Results.Text(response.ToJsonString(), "application/json");
        });
        await fakeServer.StartAsync();

        try
        {
            WriteConfig(JsonSerializer.Serialize(new
            {
                servers = new Dictionary<string, object>
                {
                    ["docs"] = new
                    {
                        type = "http",
                        url = $"http://127.0.0.1:{port}/mcp",
                        headers = new Dictionary<string, string> { ["Authorization"] = secret },
                        env = new Dictionary<string, string> { ["API_KEY"] = "sk-env-secret" }
                    }
                }
            }));
            await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
            using var client = host.Client();

            var call = await host.Host.Upstreams.CallToolAsync("docs", "run_tests");
            Assert.Equal("ok", call!["content"]![0]!["text"]!.GetValue<string>());
            Assert.Equal(secret, seenAuth);

            using var upstreams = await host.GetJsonAsync("/api/mcp/upstreams", client);
            var text = upstreams.RootElement.GetProperty("data").GetRawText();
            Assert.DoesNotContain("sk-upstream-secret", text);
            Assert.DoesNotContain("sk-env-secret", text);
            Assert.True(upstreams.RootElement.GetProperty("data")[0].GetProperty("hasHeaders").GetBoolean());
            Assert.Equal(2, upstreams.RootElement.GetProperty("data")[0].GetProperty("toolCount").GetInt32());

            using var catalog = await host.GetJsonAsync("/api/mcp/catalog", client);
            Assert.Equal(2, catalog.RootElement.GetProperty("data").GetArrayLength());

            using var refresh = await host.PostJsonAsync("/api/mcp/refresh", new { }, client);
            Assert.True(refresh.RootElement.GetProperty("ok").GetBoolean());
        }
        finally
        {
            await fakeServer.StopAsync();
        }
    }

    [Fact]
    public async Task Stdio_upstream_uses_json_rpc_over_stdin_stdout_and_env_whitelist()
    {
        if (!OperatingSystem.IsWindows()) return;
        var old = Environment.GetEnvironmentVariable("MCPBUS_STDIO_SENTINEL");
        Environment.SetEnvironmentVariable("MCPBUS_STDIO_SENTINEL", "sk-should-not-leak");
        try
        {
            var script = Path.Combine(_ws.DataDir, "fake-upstream.ps1");
            File.WriteAllText(script, """
                while (($line = [Console]::In.ReadLine()) -ne $null) {
                  if ([string]::IsNullOrWhiteSpace($line)) { continue }
                  $req = $line | ConvertFrom-Json
                  $method = $req.method
                  if ($method -eq 'notifications/initialized') { continue }
                  $result = $null
                  if ($method -eq 'initialize') {
                    $result = @{ protocolVersion='2025-03-26'; capabilities=@{}; serverInfo=@{ name='fake-stdio'; version='1.0' } }
                  } elseif ($method -eq 'tools/list') {
                    $result = @{ tools=@(@{ name='stdio_tool'; description='from stdio'; inputSchema=@{ type='object' } }) }
                  } elseif ($method -eq 'tools/call') {
                    $result = @{ content=@(@{ type='text'; text=('env=' + $env:MCPBUS_FAKE_ENV) }); isError=$false }
                  }
                  $resp = @{ jsonrpc='2.0'; id=$req.id; result=$result } | ConvertTo-Json -Depth 10 -Compress
                  [Console]::Out.WriteLine($resp)
                  [Console]::Out.Flush()
                }
                """, Encoding.UTF8);

            WriteConfig(JsonSerializer.Serialize(new
            {
                servers = new Dictionary<string, object>
                {
                    ["local"] = new
                    {
                        type = "stdio",
                        command = "powershell.exe",
                        args = new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "${dataDir}/fake-upstream.ps1" },
                        env = new Dictionary<string, string> { ["MCPBUS_FAKE_ENV"] = "from-config" },
                        cwd = "${workspace}"
                    }
                }
            }));
            using var pool = new UpstreamPool(McpConfigStore.Load(_ws.DataDir), DbPath, Ctx(_ws), startIdleTimer: false);

            var result = await pool.CallToolAsync("local", "stdio_tool");

            Assert.Equal("env=from-config", result!["content"]![0]!["text"]!.GetValue<string>());
            Assert.DoesNotContain("sk-should-not-leak", result.ToJsonString());
            Assert.Equal("stdio_tool", Assert.Single(pool.GetCatalog()).Name);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MCPBUS_STDIO_SENTINEL", old);
        }
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private class FakeTransport : IUpstreamTransport
    {
        private readonly Func<string, JsonNode?, CancellationToken, Task<JsonNode?>> _handler;
        private readonly List<string> _calls = new();
        public FakeTransport(Func<string, JsonNode?, CancellationToken, Task<JsonNode?>> handler) => _handler = handler;
        public virtual bool IsAlive { get; private set; } = true;
        public virtual IReadOnlyList<string> Calls { get { lock (_calls) return _calls.ToList(); } }
        public virtual Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
        {
            lock (_calls) _calls.Add(method);
            return _handler(method, parameters, cancellationToken);
        }
        public virtual void Dispose() => IsAlive = false;
    }

    private sealed class TimeoutFakeTransport : FakeTransport
    {
        private readonly FakeTransport _inner;
        private readonly TimeSpan _timeout;
        public TimeoutFakeTransport(FakeTransport inner, TimeSpan timeout)
            : base((_, _, _) => Task.FromResult<JsonNode?>(null))
        {
            _inner = inner;
            _timeout = timeout;
        }
        public override bool IsAlive => _inner.IsAlive;
        public override IReadOnlyList<string> Calls => _inner.Calls;
        public override Task<JsonNode?> SendAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
            => _inner.SendAsync(method, parameters, cancellationToken).WaitAsync(_timeout);
        public override void Dispose() => _inner.Dispose();
    }

    private sealed class FakeTransportFactory : IUpstreamTransportFactory
    {
        private readonly Func<string, ServerConfigDto, TimeSpan, IUpstreamTransport> _create;
        public int CreateCount;
        public readonly List<FakeTransport> Transports = new();
        public FakeTransportFactory(Func<string, ServerConfigDto, TimeSpan, IUpstreamTransport> create) => _create = create;
        public IUpstreamTransport Create(string name, ServerConfigDto resolved, TimeSpan callTimeout)
        {
            Interlocked.Increment(ref CreateCount);
            var inner = (FakeTransport)_create(name, resolved, callTimeout);
            var transport = new TimeoutFakeTransport(inner, callTimeout);
            lock (Transports) Transports.Add(transport);
            return transport;
        }
    }
}
