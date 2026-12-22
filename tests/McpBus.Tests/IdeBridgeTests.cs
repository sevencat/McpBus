using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using McpBus.Proxy;
using McpBus.Server;
using Xunit;

namespace McpBus.Tests;

/// <summary>M6 Proxy --ide-bridge 本机 IDE 事件旁路（设计 §4.3 / §8.6）：
/// IDE 事件上行与 Server prompt/cancel/permission/question 请求下行，以及无 --ide-bridge 时行为不变。</summary>
public sealed class IdeBridgeTests
{
    [Fact]
    public void IdeAcpScanner_parses_instance_files_and_hides_token_in_server_payload()
    {
        var root = Path.Combine(Path.GetTempPath(), "mcpbus-acp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var pid = Environment.ProcessId;
            File.WriteAllText(Path.Combine(root, pid + ".json"), $$"""
                {"pid":{{pid}},"socket":"\\\\.\\pipe\\codebuddy-acp-{{pid}}","token":"secret-4242","cwd":"D:\\proj","updatedAt":1700000000000}
                """);
            File.WriteAllText(Path.Combine(root, "broken.json"), "{not json");

            var instances = IdeAcpScanner.ScanAlive(root);
            Assert.Single(instances);
            Assert.Equal(pid, instances[0].Pid);
            Assert.Equal("secret-4242", instances[0].Token);
            Assert.True(instances[0].Alive);

            var payload = instances[0].ToServerJson().ToJsonString();
            Assert.Contains(pid.ToString(), payload);
            Assert.DoesNotContain("secret-4242", payload);
            Assert.DoesNotContain("token", payload);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Server_ide_events_require_token_and_reflect_instances_and_conversations()
    {
        await using var host = await TestHost.StartAsync();
        using var anon = new HttpClient { BaseAddress = new Uri(host.BaseUrl) };
        var denied = await anon.PostAsync("/api/ide/events", new StringContent(
            """{"bridgeId":"b1","events":[{"kind":"instances","instancePid":0,"payload":{"instances":[]}}]}""",
            Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var client = host.Client();
        var (_, eventBody) = await host.PostRawAsync("/api/ide/events", """
            {"bridgeId":"b1","events":[
              {"kind":"instances","instancePid":0,"payload":{"instances":[{"pid":1234,"socket":"\\\\.\\pipe\\acp-1234","cwd":"D:\\p","alive":true}]}},
              {"kind":"conversations","instancePid":1234,"payload":{"conversations":[{"conversationId":"c1","activity":"idle"}]}},
              {"kind":"message","instancePid":1234,"conversationId":"c1","payload":{"text":"hello"}}
            ]}
            """, client);
        using (var doc = JsonDocument.Parse(eventBody))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(3, doc.RootElement.GetProperty("data").GetProperty("accepted").GetInt32());
        }

        using var instances = await host.GetJsonAsync("/api/ide/instances", client);
        var list = instances.RootElement.GetProperty("data");
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal(1234, list[0].GetProperty("pid").GetInt32());
        Assert.False(list[0].TryGetProperty("token", out _));

        using var conversations = await host.GetJsonAsync("/api/ide/conversations?instance=1234", client);
        var convs = conversations.RootElement.GetProperty("data");
        Assert.Equal(1, convs.GetArrayLength());
        Assert.Equal("c1", convs[0].GetProperty("conversationId").GetString());

        using var events = await host.GetJsonAsync("/api/ide/events?instance=1234", client);
        Assert.Equal(1, events.RootElement.GetProperty("data").GetArrayLength());
    }

    [Fact]
    public async Task Server_dispatch_returns_offline_error_without_bridge_and_succeeds_with_bridge()
    {
        await using var host = await TestHost.StartAsync();
        using var client = host.Client();

        using var offline = await host.PostJsonAsync("/api/ide/cancel", new
        {
            instancePid = 1234, conversationId = "c1"
        }, client);
        Assert.False(offline.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("IDE_BRIDGE_OFFLINE", offline.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(offline.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean());

        await host.PostRawAsync("/api/ide/events", """
            {"bridgeId":"b1","events":[{"kind":"instances","instancePid":0,"payload":{"instances":[{"pid":1234,"socket":"pipe","alive":true}]}}]}
            """, client);

        var pending = Task.Run(() => host.PostJsonAsync("/api/ide/permission/respond", new
        {
            instancePid = 1234, conversationId = "c1", requestId = "perm-1", optionId = "allow-once"
        }, client));
        Assert.True(await WaitUntilAsync(() => host.Host.IdeBridge.PollRequests(1234).Count > 0));

        var req = Assert.Single(host.Host.IdeBridge.PollRequests(1234));
        Assert.Equal("permission/respond", req.Method);
        Assert.Equal("perm-1", req.Params["requestId"]?.GetValue<string>());
        Assert.Equal("allow-once", req.Params["optionId"]?.GetValue<string>());
        Assert.True(host.Host.IdeBridge.Respond(req.Id, true, JsonNode.Parse("""{"accepted":true}"""), null));

        using var result = await pending;
        Assert.True(result.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("permission/respond", result.RootElement.GetProperty("data").GetProperty("method").GetString());
        Assert.True(result.RootElement.GetProperty("data").GetProperty("result").GetProperty("accepted").GetBoolean());
    }

    [Fact]
    public async Task IdeBridge_pushes_local_events_and_routes_server_requests_to_pipe()
    {
        await using var host = await TestHost.StartAsync();
        var acpRoot = Path.Combine(host.DataDir, "ide-acp");
        Directory.CreateDirectory(acpRoot);
        var pid = Environment.ProcessId;
        File.WriteAllText(Path.Combine(acpRoot, pid + ".json"), $$"""
            {"pid":{{pid}},"socket":"\\\\.\\pipe\\fake-{{pid}}","token":"local-token","cwd":"D:\\demo","updatedAt":1700000000000}
            """);

        var fakeFactory = new FakeSessionFactory();
        await using var bridge = new IdeBridge(new IdeBridgeOptions
        {
            Server = host.BaseUrl,
            Token = host.Token,
            AcpRoot = acpRoot,
            BridgeId = "test-bridge",
            HttpClient = host.Client(),
            SessionFactory = fakeFactory,
            ScanInterval = TimeSpan.Zero,
            Stderr = TextWriter.Null
        });

        var first = await bridge.ExecuteCycleAsync();
        Assert.Equal(1, first.AliveInstances);
        Assert.True(first.PushedEvents >= 2);
        Assert.Equal("local-token", fakeFactory.LastInstance?.Token);
        Assert.Equal("conversation/list", fakeFactory.Session!.Calls[0].Method);
        Assert.Equal("conversation/attach", fakeFactory.Session.Calls[1].Method);

        using var instances = await host.GetJsonAsync("/api/ide/instances");
        Assert.Equal(pid, instances.RootElement.GetProperty("data")[0].GetProperty("pid").GetInt32());
        Assert.False(instances.RootElement.GetProperty("data")[0].TryGetProperty("token", out _));

        // 管道通知上行：conversation/messages → /api/ide/events
        fakeFactory.Session.Push(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "conversation/messages",
            ["params"] = new JsonObject { ["conversationId"] = "conv-1", ["text"] = "from ide" }
        });

        foreach (var (method, body) in new (string, object)[]
        {
            ("/api/ide/prompt", new { instancePid = pid, conversationId = "conv-1", text = "继续" }),
            ("/api/ide/cancel", new { instancePid = pid, conversationId = "conv-1" }),
            ("/api/ide/permission/respond", new { instancePid = pid, conversationId = "conv-1", requestId = "p1", optionId = "allow" }),
            ("/api/ide/question/respond", new { instancePid = pid, conversationId = "conv-1", requestId = "q1", answers = new { q1 = "yes" } })
        })
        {
            var call = Task.Run(() => host.PostJsonAsync(method, body));
            Assert.True(await WaitUntilAsync(() => host.Host.IdeBridge.PollRequests(pid).Count > 0));
            var cycle = await bridge.ExecuteCycleAsync();
            Assert.Equal(1, cycle.HandledRequests);
            Assert.Equal(0, cycle.FailedRequests);
            using var resp = await call;
            Assert.True(resp.RootElement.GetProperty("ok").GetBoolean(), $"{method} 应成功");
        }

        var methods = fakeFactory.Session.Calls.Select(c => c.Method).ToArray();
        Assert.Contains("prompt/submit", methods);
        Assert.Contains("prompt/cancel", methods);
        Assert.Contains("permission/respond", methods);
        Assert.Contains("question/respond", methods);
        Assert.Equal("继续", fakeFactory.Session.Calls
            .First(c => c.Method == "prompt/submit").Params["prompt"]?.GetValue<string>());

        Assert.True(await WaitUntilAsync(async () =>
        {
            using var doc = await host.GetJsonAsync($"/api/ide/events?instance={pid}");
            return doc.RootElement.GetProperty("data").EnumerateArray()
                .Any(e => e.GetProperty("kind").GetString() == "message");
        }));
    }

    [Fact]
    public async Task Without_ide_bridge_proxy_header_is_not_added()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler);
        var proxy = new McpProxy(http, "http://127.0.0.1:5188", "", null, ideBridge: false, stderr: TextWriter.Null);
        await proxy.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
        Assert.Null(handler.IdeBridgeHeader);
        Assert.Equal("McpBus.Proxy", handler.ClientHeader);

        var bridged = new McpProxy(http, "http://127.0.0.1:5188", "", null, ideBridge: true, stderr: TextWriter.Null);
        await bridged.HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Equal("1", handler.IdeBridgeHeader);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int attempts = 40)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (predicate()) return true;
            await Task.Delay(50);
        }
        return false;
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> predicate, int attempts = 40)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (await predicate()) return true;
            await Task.Delay(50);
        }
        return false;
    }

    private sealed class FakeSessionFactory : IIdePipeSessionFactory
    {
        public FakeSession? Session { get; private set; }
        public IdeInstanceInfo? LastInstance { get; private set; }

        public Task<IIdePipeSession> ConnectAsync(IdeInstanceInfo instance, CancellationToken ct)
        {
            LastInstance = instance;
            Session = new FakeSession();
            return Task.FromResult<IIdePipeSession>(Session);
        }
    }

    private sealed class FakeSession : IIdePipeSession
    {
        private readonly Channel<JsonObject> _notifications = Channel.CreateUnbounded<JsonObject>();
        public List<(string Method, JsonObject Params)> Calls { get; } = [];

        public Task<JsonNode?> RequestAsync(string method, JsonObject parameters, TimeSpan timeout, CancellationToken ct)
        {
            lock (Calls) Calls.Add((method, (JsonObject)parameters.DeepClone()));
            JsonNode? result = method switch
            {
                "bridge/initialize" => JsonNode.Parse("""{"protocolVersion":1}"""),
                "conversation/list" => JsonNode.Parse("""{"conversations":[{"conversationId":"conv-1","title":"Demo"}]}"""),
                _ => JsonNode.Parse("""{"accepted":true}""")
            };
            return Task.FromResult(result);
        }

        public IAsyncEnumerable<JsonObject> ReadNotificationsAsync(CancellationToken ct) =>
            _notifications.Reader.ReadAllAsync(ct);

        public void Push(JsonObject frame) => _notifications.Writer.TryWrite(frame);

        public ValueTask DisposeAsync()
        {
            _notifications.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? IdeBridgeHeader { get; private set; }
        public string? ClientHeader { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            IdeBridgeHeader = request.Headers.TryGetValues("X-McpBus-IdeBridge", out var values) ? values.FirstOrDefault() : null;
            ClientHeader = request.Headers.TryGetValues("X-McpBus-Client", out var c) ? c.FirstOrDefault() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"result":{"tools":[]}}""", Encoding.UTF8, "application/json")
            });
        }
    }
}
