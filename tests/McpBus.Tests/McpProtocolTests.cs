using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>最小 MCP 协议适配器：initialize / tools/list / tools/call 与错误码。</summary>
public sealed class McpProtocolTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly McpBusStore _store;
    private readonly BusService _bus;
    private readonly McpProtocol _protocol;

    public McpProtocolTests()
    {
        _store = new McpBusStore(Path.Combine(_ws.DataDir, "mcpbus.db"));
        var tasks = new FileTaskService();
        _bus = new BusService(tasks, _store, new StubQaRunner(), _ws.DataDir);
        _protocol = new McpProtocol(_bus);
    }

    public void Dispose()
    {
        _bus.Dispose();
        _store.Dispose();
        _ws.Dispose();
    }

    private JsonNode? Handle(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return _protocol.Handle(doc.RootElement);
    }

    private static string ToolText(JsonNode? response)
    {
        var result = response!["result"]!;
        return result["content"]![0]!["text"]!.GetValue<string>();
    }

    [Fact]
    public void Initialize_returns_protocol_and_server_info()
    {
        var response = Handle("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");

        Assert.Equal("2.0", response!["jsonrpc"]!.GetValue<string>());
        Assert.Equal(1, response["id"]!.GetValue<int>());
        var result = response["result"]!;
        Assert.Equal(McpProtocol.ProtocolVersion, result["protocolVersion"]!.GetValue<string>());
        Assert.Equal(McpProtocol.ServerName, result["serverInfo"]!["name"]!.GetValue<string>());
        Assert.Equal(McpProtocol.ServerVersion, result["serverInfo"]!["version"]!.GetValue<string>());
        Assert.NotNull(result["capabilities"]!["tools"]);
    }

    [Fact]
    public void Notifications_return_null()
    {
        Assert.Null(Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
    }

    [Fact]
    public void Ping_returns_empty_object_result()
    {
        var response = Handle("""{"jsonrpc":"2.0","id":"p1","method":"ping"}""");

        Assert.Equal("p1", response!["id"]!.GetValue<string>());
        Assert.NotNull(response["result"]);
        Assert.Empty(response["result"]!.AsObject());
    }

    [Fact]
    public void ToolsList_returns_all_seven_tools_with_schema()
    {
        var response = Handle("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var tools = response!["result"]!["tools"]!.AsArray();

        var names = tools.Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(7, names.Count);
        Assert.Equal(
            ["beads_get_next_task", "beads_show_task", "delegate_testing", "beads_close_task", "beads_create_task", "beads_add_comment", "mcpbus_status"],
            names);
        foreach (var tool in tools)
        {
            Assert.Equal("object", tool!["inputSchema"]!["type"]!.GetValue<string>());
            Assert.False(string.IsNullOrWhiteSpace(tool["description"]!.GetValue<string>()));
        }
    }

    [Fact]
    public void UnknownMethod_returns_32601()
    {
        var response = Handle("""{"jsonrpc":"2.0","id":3,"method":"resources/list"}""");

        Assert.Equal(-32601, response!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public void UnknownTool_returns_ROUTE_NO_MATCH_tool_error()
    {
        var response = Handle("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"ghost_tool","arguments":{}}}""");
        var result = response!["result"]!;

        Assert.True(result["isError"]!.GetValue<bool>());
        using var payload = JsonDocument.Parse(ToolText(response));
        Assert.False(payload.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.RouteNoMatch, payload.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void ToolsCall_without_name_returns_INVALID_ARGUMENT()
    {
        var response = Handle("""{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"arguments":{}}}""");

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        using var payload = JsonDocument.Parse(ToolText(response));
        Assert.Equal(ErrorCodes.InvalidArgument, payload.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void ToolsCall_unregistered_workspace_returns_WORKSPACE_UNKNOWN()
    {
        var response = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 6,
            method = "tools/call",
            @params = new { name = "beads_get_next_task", arguments = new { workspacePath = _ws.Root } }
        }));

        Assert.True(response!["result"]!["isError"]!.GetValue<bool>());
        using var payload = JsonDocument.Parse(ToolText(response));
        Assert.Equal(ErrorCodes.WorkspaceUnknown, payload.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public void Full_flow_via_tools_create_next_test_close()
    {
        Assert.True(_bus.AddWorkspace(_ws.Root).Ok);

        var create = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 10, method = "tools/call",
            @params = new { name = "beads_create_task", arguments = new { workspacePath = _ws.Root, title = "协议链路任务", priority = 1 } }
        }));
        Assert.False(create!["result"]!["isError"]!.GetValue<bool>());
        using var created = JsonDocument.Parse(ToolText(create));
        var issueId = created.RootElement.GetProperty("issue").GetProperty("id").GetString()!;

        var next = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 11, method = "tools/call",
            @params = new { name = "beads_get_next_task", arguments = new { workspacePath = _ws.Root } }
        }));
        using (var nextJson = JsonDocument.Parse(ToolText(next)))
        {
            Assert.Equal(issueId, nextJson.RootElement.GetProperty("issue").GetProperty("id").GetString());
        }

        // 未 QA 直接关单：工具本身成功，但业务结果 rejected。
        var early = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 12, method = "tools/call",
            @params = new { name = "beads_close_task", arguments = new { workspacePath = _ws.Root, issueId, summary = "提前关单" } }
        }));
        using (var earlyJson = JsonDocument.Parse(ToolText(early)))
        {
            Assert.False(earlyJson.RootElement.GetProperty("closed").GetBoolean());
            Assert.True(earlyJson.RootElement.GetProperty("rejected").GetBoolean());
        }

        var test = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 13, method = "tools/call",
            @params = new { name = "delegate_testing", arguments = new { workspacePath = _ws.Root, featureSummary = "协议链路" } }
        }));
        // 设计 §8：首行机器可解析结论行，其后为 JSON 报告。
        var testText = ToolText(test);
        var firstLine = testText.Split('\n', 2)[0];
        Assert.StartsWith("[MCPBUS-QA] status=PASSED job=", firstLine);
        Assert.Contains(" verdict=", firstLine);
        using (var testJson = JsonDocument.Parse(testText.Split('\n', 2)[1]))
        {
            Assert.True(testJson.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("passed", testJson.RootElement.GetProperty("status").GetString());
            Assert.Equal(firstLine, testJson.RootElement.GetProperty("conclusionLine").GetString());
        }

        var close = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 14, method = "tools/call",
            @params = new { name = "beads_close_task", arguments = new { workspacePath = _ws.Root, issueId, summary = "完成并通过测试" } }
        }));
        using (var closeJson = JsonDocument.Parse(ToolText(close)))
        {
            Assert.True(closeJson.RootElement.GetProperty("closed").GetBoolean());
            Assert.False(closeJson.RootElement.GetProperty("rejected").GetBoolean());
            Assert.Contains("完成并通过测试| QA: stub passed", closeJson.RootElement.GetProperty("reason").GetString());
        }

        var comment = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 15, method = "tools/call",
            @params = new { name = "beads_add_comment", arguments = new { workspacePath = _ws.Root, issueId, text = "验收记录" } }
        }));
        Assert.False(comment!["result"]!["isError"]!.GetValue<bool>());

        var show = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 16, method = "tools/call",
            @params = new { name = "beads_show_task", arguments = new { workspacePath = _ws.Root, issueId } }
        }));
        using (var showJson = JsonDocument.Parse(ToolText(show)))
        {
            var issue = showJson.RootElement.GetProperty("issue");
            Assert.Equal("closed", issue.GetProperty("status").GetString());
            Assert.Equal(1, showJson.RootElement.GetProperty("verdicts").GetArrayLength());
        }

        var status = Handle(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 17, method = "tools/call",
            @params = new { name = "mcpbus_status", arguments = new { workspacePath = _ws.Root } }
        }));
        using (var statusJson = JsonDocument.Parse(ToolText(status)))
        {
            Assert.Equal(_ws.Root, statusJson.RootElement.GetProperty("workspace").GetProperty("path").GetString()!.TrimEnd('\\'));
            Assert.Equal(0, statusJson.RootElement.GetProperty("readyCount").GetInt32());
        }
    }
}
