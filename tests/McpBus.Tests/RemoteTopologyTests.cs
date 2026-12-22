using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpBus.Issues;
using McpBus.Proxy;
using McpBus.Server;
using Xunit;

namespace McpBus.Tests;

/// <summary>M6 远程拓扑端到端（设计 §13.1）：本机只跑 Proxy，Server 在独立地址；
/// 验证 MCP 透传、SSE 进度与 IDE 旁路全流程。</summary>
public sealed class RemoteTopologyTests
{
    private static string ServerDll => Path.Combine(AppContext.BaseDirectory, "McpBus.Server.dll");
    private static string DotnetExe => Environment.ProcessPath?.Contains("dotnet", StringComparison.OrdinalIgnoreCase) == true
        ? Environment.ProcessPath : "dotnet";

    [Fact]
    public async Task Remote_topology_forwards_mcp_and_ide_bridge_to_independent_headless_server()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "mcpbus-remote-" + Guid.NewGuid().ToString("N")[..8]);
        var serverData = Path.Combine(baseDir, "server-data");
        var localAcp = Path.Combine(baseDir, "local-ide-acp");
        var localWs = Path.Combine(baseDir, "local-ws");
        Directory.CreateDirectory(serverData);
        Directory.CreateDirectory(localAcp);
        Directory.CreateDirectory(localWs);
        var port = FreePort();
        const string token = "remote-topology-token";
        var url = $"http://127.0.0.1:{port}";
        var pid = Environment.ProcessId;
        File.WriteAllText(Path.Combine(localAcp, pid + ".json"), $$"""
            {"pid":{{pid}},"socket":"\\\\.\\pipe\\remote-topology-{{pid}}","token":"local-ide-secret","cwd":"D:\\local","updatedAt":1700000000000}
            """);

        var psi = new ProcessStartInfo
        {
            FileName = DotnetExe,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(ServerDll);
        foreach (var arg in new[]
        {
            "--headless", "--host", "127.0.0.1", "--port", port.ToString(),
            "--data-dir", serverData, "--workspace", localWs, "--auth", "token", "--token", token
        }) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动远程 McpBus.Server");
        var stderr = new StringBuilder();
        var drain = Task.Run(async () =>
        {
            var buffer = new char[256];
            while (true)
            {
                var read = await process.StandardError.ReadAsync(buffer);
                if (read == 0) break;
                stderr.Append(buffer, 0, read);
            }
        });
        _ = process.StandardOutput.ReadToEndAsync();

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.TryAddWithoutValidation(ServerToken.HeaderName, token);
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            var up = false;
            for (var i = 0; i < 40; i++)
            {
                if (process.HasExited) throw new InvalidOperationException($"远程 Server 提前退出: {stderr}");
                try
                {
                    using var health = await http.GetAsync("/api/health");
                    if (health.IsSuccessStatusCode) { up = true; break; }
                }
                catch { }
                await Task.Delay(150);
            }
            Assert.True(up, $"远程 Server 未就绪: {stderr}");

            // 登记工作区（远程 Server 的 SQLite 里尚无该工作区）
            using (var add = await http.PostAsync("/api/workspaces", new StringContent(
                JsonSerializer.Serialize(new { path = localWs, displayName = "remote-topology" }), Encoding.UTF8, "application/json")))
            {
                Assert.Equal(HttpStatusCode.OK, add.StatusCode);
            }

            // 1) MCP 透传：initialize / tools/list / tools/call 端到端经本机 Proxy 送达远程 Server
            var proxy = new McpProxy(http, url, workspace: localWs, token: token, ideBridge: true, stderr: TextWriter.Null);
            using (var init = JsonDocument.Parse((await proxy.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}"""))!))
            {
                Assert.Equal("mcpbus", init.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            }
            using (var list = JsonDocument.Parse((await proxy.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""))!))
            {
                Assert.True(list.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() >= 7);
            }
            using (var call = JsonDocument.Parse((await proxy.HandleLineAsync(
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"mcpbus_status","arguments":{}}}"""))!))
            {
                var text = call.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                Assert.False(call.RootElement.GetProperty("result").GetProperty("isError").GetBoolean(), text);
                Assert.Contains("\"workspace\"", text);
            }

            // 2) IDE 旁路：本机 .codebuddy/ide-acp 事件上行 + Server 请求下行落到本机 IDE
            var factory = new FakePipeFactory();
            await using var bridge = new IdeBridge(new IdeBridgeOptions
            {
                Server = url, Token = token, AcpRoot = localAcp, BridgeId = "remote-topology",
                HttpClient = http, SessionFactory = factory, ScanInterval = TimeSpan.Zero, Stderr = TextWriter.Null
            });
            var cycle = await bridge.ExecuteCycleAsync();
            Assert.Equal(1, cycle.AliveInstances);
            Assert.True(cycle.PushedEvents >= 2);
            Assert.Equal("local-ide-secret", factory.LastInstance?.Token);

            using (var instances = JsonDocument.Parse(await http.GetStringAsync("/api/ide/instances")))
            {
                Assert.Equal(pid, instances.RootElement.GetProperty("data")[0].GetProperty("pid").GetInt32());
            }

            var promptCall = Task.Run(() => http.PostAsync("/api/ide/prompt", new StringContent(JsonSerializer.Serialize(new
            {
                instancePid = pid, conversationId = "conv-1", text = "远程推消息"
            }), Encoding.UTF8, "application/json")));
            for (var i = 0; i < 40; i++)
            {
                using var pending = JsonDocument.Parse(await http.GetStringAsync("/api/ide/bridge/requests"));
                if (pending.RootElement.GetProperty("data").GetArrayLength() > 0) break;
                await Task.Delay(50);
            }
            var dispatch = await bridge.ExecuteCycleAsync();
            Assert.Equal(1, dispatch.HandledRequests);
            using (var promptResp = await promptCall)
            {
                Assert.Equal(HttpStatusCode.OK, promptResp.StatusCode);
                Assert.Contains("\"ok\":true", await promptResp.Content.ReadAsStringAsync());
            }
            Assert.Contains(factory.Session!.Calls, c => c.Method == "prompt/submit" && c.Params["prompt"]?.GetValue<string>() == "远程推消息");
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await Task.WhenAny(drain, Task.Delay(1000));
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Proxy_converts_server_sse_events_to_mcp_progress_notifications()
    {
        await using var host = await TestHost.StartAsync();
        using var http = host.Client();
        var notifications = new List<string>();
        var proxy = new McpProxy(http, host.BaseUrl, "", host.Token, stderr: TextWriter.Null)
        {
            OnNotification = text => { lock (notifications) notifications.Add(text); }
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sse = Task.Run(() => proxy.RunSseProgressAsync(cts.Token), cts.Token);
        // 等 SSE 订阅建立（/api/events 的订阅者注册在请求到达后）
        await Task.Delay(300);

        host.Host.Bus.Alerts.Publish("qa.started", new { run = "run-1", job = 7 });

        for (var i = 0; i < 40; i++)
        {
            lock (notifications)
            {
                if (notifications.Any(n => n.Contains("qa.started", StringComparison.Ordinal))) break;
            }
            await Task.Delay(50);
        }

        cts.Cancel();
        await Task.WhenAny(sse, Task.Delay(1000));

        string matched;
        lock (notifications)
        {
            Assert.NotEmpty(notifications);
            matched = notifications.First(n => n.Contains("qa.started", StringComparison.Ordinal));
        }
        using var doc = JsonDocument.Parse(matched);
        Assert.Equal("notifications/progress", doc.RootElement.GetProperty("method").GetString());
        Assert.Equal("mcpbus-events", doc.RootElement.GetProperty("params").GetProperty("progressToken").GetString());
        Assert.Contains("run-1", doc.RootElement.GetProperty("params").GetProperty("message").GetString());
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class FakePipeFactory : IIdePipeSessionFactory
    {
        public FakePipeSession? Session { get; private set; }
        public IdeInstanceInfo? LastInstance { get; private set; }

        public Task<IIdePipeSession> ConnectAsync(IdeInstanceInfo instance, CancellationToken ct)
        {
            LastInstance = instance;
            Session = new FakePipeSession();
            return Task.FromResult<IIdePipeSession>(Session);
        }
    }

    private sealed class FakePipeSession : IIdePipeSession
    {
        private readonly Channel<JsonObject> _notifications = Channel.CreateUnbounded<JsonObject>();
        public List<(string Method, JsonObject Params)> Calls { get; } = [];

        public Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken ct)
        {
            lock (Calls) Calls.Add((method, (JsonObject)parameters.DeepClone()));
            JsonNode? result = method switch
            {
                "bridge/initialize" => JsonNode.Parse("""{"protocolVersion":1}"""),
                "conversation/list" => JsonNode.Parse("""{"conversations":[{"conversationId":"conv-1"}]}"""),
                _ => JsonNode.Parse("""{"accepted":true}""")
            };
            return Task.FromResult(result);
        }

        public IAsyncEnumerable<JsonObject> ReadNotificationsAsync(CancellationToken ct) =>
            _notifications.Reader.ReadAllAsync(ct);

        public ValueTask DisposeAsync()
        {
            _notifications.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
