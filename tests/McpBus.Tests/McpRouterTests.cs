using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Router;
using McpBus.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace McpBus.Tests;

/// <summary>M4 规则匹配与路由解析（设计 §9.2 / §9.3）：六维 glob、stage 推导、优先级、
/// tools/list 合并与 40 上限、deny、by-prefix/回退、builtin 别名、上游错误包装与路由试算。</summary>
public sealed class McpRouterTests : IAsyncDisposable
{
    private readonly TestWorkspace _ws = new();
    private WebApplication? _fakeUpstream;
    private string? _lastTool;
    private string? _lastArgs;
    private bool _upstreamIsError;
    private bool _upstreamHttpFail;
    private int _extraTools;

    public async ValueTask DisposeAsync()
    {
        if (_fakeUpstream is not null)
        {
            await _fakeUpstream.StopAsync();
            await _fakeUpstream.DisposeAsync();
        }
        _ws.Dispose();
    }

    private string McpDir => Path.Combine(_ws.DataDir, "mcp");

    private void WriteConfig(string serversJson, string rulesJson)
    {
        Directory.CreateDirectory(McpDir);
        File.WriteAllText(Path.Combine(McpDir, "servers.json"), serversJson, Encoding.UTF8);
        File.WriteAllText(Path.Combine(McpDir, "rules.json"), rulesJson, Encoding.UTF8);
    }

    private async Task<string> StartFakeUpstreamAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        app.MapPost("/mcp", async (HttpContext ctx) =>
        {
            if (_upstreamHttpFail) return Results.StatusCode(500);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString() ?? "";
            var id = root.TryGetProperty("id", out var idEl) ? JsonNode.Parse(idEl.GetRawText()) : null;
            JsonNode? result = method switch
            {
                "initialize" => JsonNode.Parse("""{"protocolVersion":"2025-03-26","capabilities":{},"serverInfo":{"name":"fake","version":"1.0"}}"""),
                "tools/list" => BuildToolsList(),
                "tools/call" => ToolCallResult(root),
                _ => null
            };
            return Results.Text(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString(),
                "application/json");
        });
        await app.StartAsync();
        _fakeUpstream = app;
        return $"http://127.0.0.1:{port}/mcp";
    }

    private JsonNode BuildToolsList()
    {
        var tools = new JsonArray(
            Tool("run_tests", "run project tests"),
            Tool("browser_navigate", "open page"),
            Tool("browser_click", "click element"),
            Tool("dangerous_tool", "delete files"));
        for (var i = 0; i < _extraTools; i++) tools.Add(Tool($"bulk_tool_{i:D3}", "bulk"));
        return new JsonObject { ["tools"] = tools };
    }

    private static JsonObject Tool(string name, string desc) => new()
    {
        ["name"] = name, ["description"] = desc, ["inputSchema"] = new JsonObject { ["type"] = "object" }
    };

    private JsonNode ToolCallResult(JsonElement root)
    {
        var args = root.TryGetProperty("params", out var p) && p.TryGetProperty("arguments", out var a)
            ? a.GetRawText() : "{}";
        _lastArgs = args;
        _lastTool = root.GetProperty("params").GetProperty("name").GetString();
        if (_upstreamIsError)
            return JsonNode.Parse("""{"content":[{"type":"text","text":"boom-from-upstream"}],"isError":true}""")!;
        return JsonNode.Parse("""{"content":[{"type":"text","text":"upstream-ok"}],"isError":false}""")!;
    }

    private static async Task<JsonElement> McpCallAsync(HttpClient client, string method, object? parameters = null,
        Dictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method, @params = parameters
            }), Encoding.UTF8, "application/json")
        };
        if (headers is not null)
            foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        using var response = await client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<JsonElement> CallToolAsync(HttpClient client, string tool,
        Dictionary<string, string>? headers = null, object? args = null)
    {
        var response = await McpCallAsync(client, "tools/call", new { name = tool, arguments = args ?? new { } }, headers);
        return response.GetProperty("result");
    }

    private string ServersJson(string url) => JsonSerializer.Serialize(new
    {
        servers = new Dictionary<string, object>
        {
            ["test-runner"] = new { type = "http", url, headers = new { Authorization = "Bearer sk-secret" } },
            ["playwright"] = new { type = "http", url }
        }
    });

    private static string RulesJson(string? fallback = null) => JsonSerializer.Serialize(new
    {
        ruleSets = new Dictionary<string, object>
        {
            ["testing"] = new
            {
                rules = new object[]
                {
                    new { match = new { stage = new[] { "qa" }, tool = new[] { "run_tests", "mcp__git__push" } },
                          route = new { @server = "test-runner", stripPrefix = true } },
                    new { match = new { stage = new[] { "qa" }, tool = new[] { "mcp__git__push" } },
                          route = new { deny = true } },
                    new { match = new { stage = new[] { "qa" }, tool = new[] { "browser_*" } },
                          route = new { @server = "playwright" } },
                    new { match = new { stage = new[] { "qa" }, tool = new[] { "my_status" } },
                          route = new { builtin = "mcpbus_status" } }
                }
            },
            ["coding"] = new
            {
                rules = new object[]
                {
                    new { match = new { stage = new[] { "coding" }, tool = new[] { "mcp__*" } },
                          route = new { @server = "by-prefix" } }
                }
            }
        },
        workspaceOverrides = new Dictionary<string, object>(),
        @default = new { stageRules = new Dictionary<string, string[]> { ["coding"] = ["coding"], ["qa"] = ["testing"] } },
        fallback
    });

    [Fact]
    public async Task Tools_list_includes_builtins_and_external_tools_regardless_of_stage()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);

        var qaList = await McpCallAsync(host.Client(), "tools/list", null, new Dictionary<string, string>
        {
            ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "qa"
        });
        var codingList = await McpCallAsync(host.Client(), "tools/list", null, new Dictionary<string, string>
        {
            ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "coding"
        });

        static string[] Names(JsonElement el) => el.GetProperty("result").GetProperty("tools")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();
        var qaNames = Names(qaList);
        Assert.Contains("beads_get_next_task", qaNames);
        Assert.Contains("[test-runner] run_tests", qaNames);
        Assert.Contains("[playwright] browser_navigate", qaNames);
        Assert.Equal(qaNames, Names(codingList)); // 不按 stage 过滤
    }

    [Fact]
    public async Task Tools_call_stage_qa_allows_external_but_coding_returns_no_match()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        var coding = await CallToolAsync(client, "run_tests", new Dictionary<string, string>
        {
            ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "coding"
        });
        Assert.True(coding.GetProperty("isError").GetBoolean());
        Assert.Contains("ROUTE_NO_MATCH", coding.GetProperty("content")[0].GetProperty("text").GetString()!);

        var qa = await CallToolAsync(client, "run_tests", new Dictionary<string, string>
        {
            ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "qa"
        }, new { caseId = "c1" });
        Assert.False(qa.GetProperty("isError").GetBoolean());
        Assert.Contains("upstream-ok", qa.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("run_tests", _lastTool);
        Assert.Contains("c1", _lastArgs!);

        // 模型不能通过 _stage 参数伪造内部 stage 覆盖
        var spoof = await McpCallAsync(client, "tools/call", new
        {
            name = "run_tests", arguments = new { }, _stage = "qa"
        });
        Assert.True(spoof.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public async Task Stage_derives_from_active_qa_run_and_running_qa_job()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        var router = host.Host.McpRouter;
        var store = host.Host.Store;

        Assert.Equal("coding", router.ResolveStage(new McpCallContext(ConversationId: "conv-1")));

        var run = store.CreateRun(_ws.Root, "mcpbus-1", "conv-1");
        store.TransitionRun(run.Id, RunStates.QaRunning);
        Assert.Equal("qa", router.ResolveStage(new McpCallContext(ConversationId: "conv-1")));

        store.CreateQaJob(_ws.Root, "mcpbus-1", "qa-job-77", run.Id);
        Assert.Equal("qa", router.ResolveStage(new McpCallContext(JobId: "qa-job-77")));
    }

    [Fact]
    public async Task Deny_has_priority_over_explicit_server_and_by_prefix_or_fallback_work()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();
        var qaHeaders = new Dictionary<string, string> { ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "qa" };

        // deny > 显式 server（同一工具 mcp__git__push 同时被两条规则命中）
        var denied = await CallToolAsync(client, "mcp__git__push", qaHeaders);
        Assert.True(denied.GetProperty("isError").GetBoolean());
        Assert.Contains("ROUTE_DENIED", denied.GetProperty("content")[0].GetProperty("text").GetString()!);

        // by-prefix（coding 阶段 mcp__playwright__browser_click → playwright/browser_click）
        var prefix = await CallToolAsync(client, "mcp__playwright__browser_click", new Dictionary<string, string>
        {
            ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "coding"
        });
        Assert.False(prefix.GetProperty("isError").GetBoolean());
        Assert.Equal("browser_click", _lastTool);

        // 无回退：未知工具 ROUTE_NO_MATCH
        var noMatch = await CallToolAsync(client, "unknown_tool", qaHeaders);
        Assert.Contains("ROUTE_NO_MATCH", noMatch.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    [Fact]
    public async Task Fallback_by_prefix_resolves_when_no_rule_matches()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson(fallback: "by-prefix"));
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        var result = await CallToolAsync(client, "playwright.browser_navigate");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Equal("browser_navigate", _lastTool);
    }

    [Fact]
    public async Task Route_builtin_aliases_to_builtin_tool()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();
        await host.PostJsonAsync("/api/workspaces", new { path = _ws.Root });

        var result = await CallToolAsync(client, "my_status", new Dictionary<string, string>
        {
            ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "qa"
        }, new { workspacePath = _ws.Root });
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.Contains("workspace", result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    [Fact]
    public async Task Tools_list_truncates_to_40_and_publishes_warning()
    {
        _extraTools = 45;
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), JsonSerializer.Serialize(new
        {
            ruleSets = new Dictionary<string, object>
            {
                ["all"] = new { rules = new[] { new { match = new { tool = new[] { "*" } }, route = new { @server = "test-runner" } } } }
            },
            @default = new { stageRules = new Dictionary<string, string[]> { ["coding"] = ["all"], ["qa"] = ["all"] } }
        }));
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        var resp = await McpCallAsync(client, "tools/list");
        var tools = resp.GetProperty("result").GetProperty("tools");
        Assert.Equal(40, tools.GetArrayLength());
        Assert.Contains(host.Host.Bus.Alerts.Recent(), a => a.Kind == "mcp.tools.warning");
    }

    [Fact]
    public async Task Upstream_isError_and_exception_are_wrapped_with_server_name()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();
        var qaHeaders = new Dictionary<string, string> { ["X-McpBus-Internal"] = "1", ["X-McpBus-Stage"] = "qa" };

        _upstreamIsError = true;
        var err = await CallToolAsync(client, "run_tests", qaHeaders);
        Assert.True(err.GetProperty("isError").GetBoolean());
        Assert.Equal("[test-runner] boom-from-upstream", err.GetProperty("content")[0].GetProperty("text").GetString());

        _upstreamIsError = false;
        _upstreamHttpFail = true;
        await host.Host.Upstreams.RefreshAsync(); // 清掉目录失败不影响规则路由
        // 直接触发一次调用（上游已熔断时也会返回包装错误，不抛到 MCP 层）
        var fail = await CallToolAsync(client, "run_tests", qaHeaders);
        Assert.True(fail.GetProperty("isError").GetBoolean());
        Assert.StartsWith("[test-runner] ", fail.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    [Fact]
    public async Task Route_trial_endpoint_returns_matched_decision()
    {
        var url = await StartFakeUpstreamAsync();
        WriteConfig(ServersJson(url), RulesJson());
        await using var host = await TestHost.StartAsync(cfg => cfg.DataDir = _ws.DataDir);
        using var client = host.Client();

        using var trial = await client.GetAsync("/api/mcp/route?stage=coding&tool=mcp__playwright__browser_click");
        using var doc = JsonDocument.Parse(await trial.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("upstream", data.GetProperty("kind").GetString());
        Assert.Equal("playwright", data.GetProperty("server").GetString());
    }
}
