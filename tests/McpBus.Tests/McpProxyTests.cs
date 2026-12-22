using System.Text.Json;
using McpBus.Proxy;
using Xunit;

namespace McpBus.Tests;

/// <summary>Proxy 透传与离线兜底（设计 §8.6）：不启动 Server 时也能给 IDE 返回可读结果。</summary>
public sealed class McpProxyTests
{
    private const string DeadServer = "http://127.0.0.1:1";

    private static McpProxy OfflineProxy() =>
        new(new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, DeadServer, workspace: "", token: null, stderr: TextWriter.Null);

    [Fact]
    public async Task Offline_tools_call_returns_SERVER_UNREACHABLE_with_connection_message()
    {
        var proxy = OfflineProxy();

        var line = await proxy.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"beads_get_next_task","arguments":{}}}""");

        Assert.NotNull(line);
        using var doc = JsonDocument.Parse(line!);
        var result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("[McpBus连接失败]", text);
        using var payload = JsonDocument.Parse(text);
        Assert.Equal("SERVER_UNREACHABLE", payload.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(payload.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task Offline_tools_list_returns_empty_tools()
    {
        var line = await OfflineProxy().HandleLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");

        using var doc = JsonDocument.Parse(line!);
        Assert.Equal(0, doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
    }

    [Fact]
    public async Task Offline_initialize_returns_minimal_result_with_hint()
    {
        var line = await OfflineProxy().HandleLineAsync("""{"jsonrpc":"2.0","id":3,"method":"initialize","params":{}}""");

        using var doc = JsonDocument.Parse(line!);
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal("2025-03-26", result.GetProperty("protocolVersion").GetString());
        Assert.Equal("mcpbus", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Contains("[McpBus连接失败]", result.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task Offline_ping_returns_empty_result()
    {
        var line = await OfflineProxy().HandleLineAsync("""{"jsonrpc":"2.0","id":4,"method":"ping"}""");

        using var doc = JsonDocument.Parse(line!);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.GetProperty("result").ValueKind);
        Assert.Empty(doc.RootElement.GetProperty("result").EnumerateObject());
    }

    [Fact]
    public async Task Offline_unknown_method_returns_32002()
    {
        var line = await OfflineProxy().HandleLineAsync("""{"jsonrpc":"2.0","id":5,"method":"resources/list"}""");

        using var doc = JsonDocument.Parse(line!);
        Assert.Equal(-32002, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Invalid_json_returns_parse_error_and_notification_returns_null()
    {
        var proxy = OfflineProxy();

        var parse = await proxy.HandleLineAsync("{not json");
        var notification = await proxy.HandleLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        Assert.Contains("-32700", parse);
        Assert.Null(notification);
    }

    [Fact]
    public async Task Forwarding_through_proxy_reaches_server_and_maps_401()
    {
        await using var host = await TestHost.StartAsync();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var good = new McpProxy(http, host.BaseUrl, host.WorkDir, host.Token);
        var line = await good.HandleLineAsync("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""");
        using (var doc = JsonDocument.Parse(line!))
        {
            Assert.Equal(7, doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
        }

        var bad = new McpProxy(http, host.BaseUrl, host.WorkDir, "wrong-token");
        var denied = await bad.HandleLineAsync("""{"jsonrpc":"2.0","id":8,"method":"tools/list"}""");
        using (var doc = JsonDocument.Parse(denied!))
        {
            Assert.Equal(-32001, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Contains("401", doc.RootElement.GetProperty("error").GetProperty("message").GetString());
        }
    }
}
