using System.Net;
using System.Text.Json;
using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>真实 McpBusHost 的 HTTP 端点：/api/* 信封、token 401、/mcp（JSON-RPC、通知 202、batch）、内嵌 bds 端点。</summary>
public sealed class ServerHttpTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task ApiHealth_is_open_and_reports_version()
    {
        using var doc = await _host.GetJsonAsync("/api/health", _host.Client(withToken: false));
        var root = doc.RootElement;

        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal("mcpbus", root.GetProperty("server").GetString());
        Assert.Equal("0.1.0", root.GetProperty("version").GetString());
    }

    [Fact]
    public async Task ApiStatus_requires_token_and_returns_envelope()
    {
        var anonymous = _host.Client(withToken: false);
        var unauthorized = await anonymous.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using (var doc = JsonDocument.Parse(await unauthorized.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(ErrorCodes.Unauthorized, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        using var ok = await _host.GetJsonAsync("/api/status");
        var root = ok.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(_host.DataDir, root.GetProperty("data").GetProperty("dataDir").GetString());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("data").GetProperty("workspaces").ValueKind);
    }

    [Fact]
    public async Task ApiWorkspaces_post_then_get_and_status_lists_stats()
    {
        var added = await _host.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        Assert.True(added.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(_host.WorkDir, added.RootElement.GetProperty("data").GetProperty("path").GetString());

        using var list = await _host.GetJsonAsync("/api/workspaces");
        Assert.Equal(_host.WorkDir, list.RootElement.GetProperty("data")[0].GetProperty("path").GetString());

        using var status = await _host.GetJsonAsync("/api/status");
        Assert.Equal(_host.WorkDir, status.RootElement.GetProperty("data").GetProperty("stats")[0].GetProperty("path").GetString());

        var bad = await _host.PostJsonAsync("/api/workspaces", new { path = "" });
        Assert.False(bad.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.InvalidArgument, bad.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ApiIssues_flow_next_test_close_with_gate()
    {
        await _host.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        var created = await _host.PostJsonAsync("/api/issues/create", new { workspacePath = _host.WorkDir, title = "HTTP 流程任务", priority = 1 });
        var issueId = created.RootElement.GetProperty("data").GetProperty("issue").GetProperty("id").GetString()!;

        var next = await _host.PostJsonAsync("/api/issues/next", new { workspacePath = _host.WorkDir });
        Assert.Equal(issueId, next.RootElement.GetProperty("data").GetProperty("issue").GetProperty("id").GetString());

        var comment = await _host.PostJsonAsync("/api/issues/comment", new { workspacePath = _host.WorkDir, issueId, text = "进度评论" });
        Assert.True(comment.RootElement.GetProperty("data").GetProperty("ok").GetBoolean());

        var earlyClose = await _host.PostJsonAsync("/api/issues/close", new { workspacePath = _host.WorkDir, issueId, summary = "没测就关" });
        Assert.True(earlyClose.RootElement.GetProperty("data").GetProperty("rejected").GetBoolean());

        var qa = await _host.PostJsonAsync("/api/qa/test", new { workspacePath = _host.WorkDir, featureSummary = "HTTP 流程" });
        var qaData = qa.RootElement.GetProperty("data");
        Assert.True(qaData.GetProperty("success").GetBoolean());
        Assert.Equal("passed", qaData.GetProperty("status").GetString());
        var jobId = qaData.GetProperty("qaJobId").GetInt64();

        using var report = await _host.Client().GetAsync($"/api/qa/jobs/{jobId}/report");
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        Assert.Contains("STUB QA", await report.Content.ReadAsStringAsync());

        using var missing = await _host.Client().GetAsync("/api/qa/jobs/999999/report");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var close = await _host.PostJsonAsync("/api/issues/close", new { workspacePath = _host.WorkDir, issueId, summary = "完成并通过" });
        var closeData = close.RootElement.GetProperty("data");
        Assert.True(closeData.GetProperty("closed").GetBoolean());
        Assert.False(closeData.GetProperty("rejected").GetBoolean());
        Assert.StartsWith("完成并通过| QA:", closeData.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ApiIssues_next_without_ready_returns_NO_READY_TASK()
    {
        await _host.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });

        var next = await _host.PostJsonAsync("/api/issues/next", new { workspacePath = _host.WorkDir });

        Assert.False(next.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.NoReadyTask, next.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Mcp_requires_token()
    {
        var (status, body) = await _host.PostRawAsync("/mcp", """{"jsonrpc":"2.0","id":1,"method":"ping"}""", _host.Client(withToken: false));

        Assert.Equal(401, status);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(ErrorCodes.Unauthorized, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Mcp_initialize_and_tools_list_and_notification_202()
    {
        var initialize = await _host.PostRawAsync("/mcp", """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");
        using (var doc = JsonDocument.Parse(initialize.Body))
        {
            Assert.Equal("mcpbus", doc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        }

        var list = await _host.PostRawAsync("/mcp", """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        using (var doc = JsonDocument.Parse(list.Body))
        {
            Assert.Equal(7, doc.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());
        }

        var notification = await _host.PostRawAsync("/mcp", """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Assert.Equal(202, notification.Status);
        Assert.Equal("", notification.Body);
    }

    [Fact]
    public async Task Mcp_batch_returns_responses_for_each_call()
    {
        var body = """
            [
              {"jsonrpc":"2.0","id":1,"method":"ping"},
              {"jsonrpc":"2.0","method":"notifications/initialized"},
              {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            ]
            """;

        var (status, raw) = await _host.PostRawAsync("/mcp", body);

        Assert.Equal(200, status);
        using var doc = JsonDocument.Parse(raw);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal(7, doc.RootElement[1].GetProperty("result").GetProperty("tools").GetArrayLength());
    }

    [Fact]
    public async Task Mcp_tools_call_get_next_task_through_http()
    {
        await _host.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        await _host.PostJsonAsync("/api/issues/create", new { workspacePath = _host.WorkDir, title = "MCP 领取" });

        var (_, raw) = await _host.PostRawAsync("/mcp",
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 9, method = "tools/call",
                @params = new { name = "beads_get_next_task", arguments = new { workspacePath = _host.WorkDir } }
            }));

        using var doc = JsonDocument.Parse(raw);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        using var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        Assert.Equal("MCP 领取", payload.RootElement.GetProperty("issue").GetProperty("title").GetString());
    }

    [Fact]
    public async Task Embedded_bds_endpoints_are_mounted()
    {
        using var client = _host.Client(withToken: false);

        var health = await client.GetStringAsync("/health");
        Assert.Equal("ok", health);

        using var context = await _host.GetJsonAsync("/v1/context", client);
        Assert.Equal("bds-server", context.RootElement.GetProperty("server").GetString());
        Assert.Equal("open", context.RootElement.GetProperty("auth").GetString());

        using var projects = await _host.GetJsonAsync("/v1/projects", client);
        Assert.Equal(JsonValueKind.Object, projects.RootElement.ValueKind);

        var (rpcStatus, rpcBody) = await _host.PostRawAsync("/v1/rpc", """{"op":"unknown_op","args":{}}""", client);
        Assert.Equal(200, rpcStatus);
        using var rpc = JsonDocument.Parse(rpcBody);
        Assert.False(rpc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("unknown_op", rpc.RootElement.GetProperty("code").GetString());

        var ui = await client.GetAsync("/ui");
        Assert.NotEqual(HttpStatusCode.NotFound, ui.StatusCode);
    }

    [Fact]
    public async Task McpConfig_points_at_proxy_exe()
    {
        using var doc = await _host.GetJsonAsync("/api/mcp-config", _host.Client(withToken: false));
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("mcpbus");

        Assert.EndsWith("McpBus.Proxy.exe", server.GetProperty("command").GetString());
        Assert.Equal(_host.BaseUrl, server.GetProperty("args")[1].GetString());
    }

    [Fact]
    public async Task ApiRuns_supports_state_filter_pagination_and_detail_with_qa_jobs_and_verdicts()
    {
        await _host.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        await _host.PostJsonAsync("/api/issues/create", new { workspacePath = _host.WorkDir, title = "Runs 查询任务", priority = 1 });
        var next = await _host.PostJsonAsync("/api/issues/next", new { workspacePath = _host.WorkDir });
        var runId = next.RootElement.GetProperty("data").GetProperty("runId").GetString()!.Split(':')[1];
        await _host.PostJsonAsync("/api/qa/test", new { workspacePath = _host.WorkDir, featureSummary = "Runs 详情" });

        using var list = await _host.GetJsonAsync("/api/runs?workspace=" + Uri.EscapeDataString(_host.WorkDir) + "&state=QA_PASSED&limit=1&offset=0");
        var listData = list.RootElement.GetProperty("data");
        Assert.True(list.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(1, listData.GetProperty("total").GetInt32());
        Assert.Equal(1, listData.GetProperty("limit").GetInt32());
        Assert.Equal(1, listData.GetProperty("runs").GetArrayLength());
        Assert.Equal("QA_PASSED", listData.GetProperty("runs")[0].GetProperty("state").GetString());

        using var paged = await _host.GetJsonAsync("/api/runs?state=QA_PASSED&limit=1&offset=1");
        Assert.Equal(0, paged.RootElement.GetProperty("data").GetProperty("runs").GetArrayLength());
        Assert.Equal(1, paged.RootElement.GetProperty("data").GetProperty("total").GetInt32());

        using var detail = await _host.GetJsonAsync($"/api/runs/{runId}");
        var detailData = detail.RootElement.GetProperty("data");
        Assert.Equal("QA_PASSED", detailData.GetProperty("run").GetProperty("state").GetString());
        Assert.True(detailData.GetProperty("events").GetArrayLength() >= 3);
        Assert.Equal(1, detailData.GetProperty("qaJobs").GetArrayLength());
        Assert.Equal(1, detailData.GetProperty("verdicts").GetArrayLength());
        Assert.Equal("passed", detailData.GetProperty("verdicts")[0].GetProperty("status").GetString());

        using var missing = await _host.GetJsonAsync("/api/runs/999999");
        Assert.Equal(ErrorCodes.InvalidArgument, missing.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ApiOrchestrate_assign_advance_pause_resume_and_auth()
    {
        await _host.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        var created = await _host.PostJsonAsync("/api/issues/create", new { workspacePath = _host.WorkDir, title = "编排指派任务", priority = 1 });
        var issueId = created.RootElement.GetProperty("data").GetProperty("issue").GetProperty("id").GetString()!;

        var anonymous = _host.Client(withToken: false);
        var (status, body) = await _host.PostRawAsync("/api/orchestrate/assign",
            JsonSerializer.Serialize(new { workspacePath = _host.WorkDir, issueId }), anonymous);
        Assert.Equal(401, status);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(ErrorCodes.Unauthorized, doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        }

        var assigned = await _host.PostJsonAsync("/api/orchestrate/assign",
            new { workspacePath = _host.WorkDir, issueId, instancePid = 1234, conversationId = "conv-assign" });
        Assert.True(assigned.RootElement.GetProperty("ok").GetBoolean());
        var run = assigned.RootElement.GetProperty("data");
        Assert.Equal("CLAIMED", run.GetProperty("state").GetString());
        Assert.Equal("conv-assign", run.GetProperty("conversationId").GetString());

        // 重复指派同一 issue/会话被拒（不变式 3）。
        var duplicate = await _host.PostJsonAsync("/api/orchestrate/assign",
            new { workspacePath = _host.WorkDir, issueId, conversationId = "conv-assign" });
        Assert.False(duplicate.RootElement.GetProperty("ok").GetBoolean());

        var paused = await _host.PostJsonAsync("/api/orchestrate/pause", new { workspacePath = _host.WorkDir });
        Assert.True(paused.RootElement.GetProperty("data").GetProperty("paused").GetBoolean());
        var tick = await _host.PostJsonAsync("/api/orchestrate/advance", new { workspacePath = _host.WorkDir });
        Assert.True(tick.RootElement.GetProperty("data").GetProperty("paused").GetBoolean());

        var resumed = await _host.PostJsonAsync("/api/orchestrate/resume", new { workspacePath = _host.WorkDir });
        Assert.False(resumed.RootElement.GetProperty("data").GetProperty("paused").GetBoolean());
        var tickAfter = await _host.PostJsonAsync("/api/orchestrate/advance", new { workspacePath = _host.WorkDir });
        Assert.False(tickAfter.RootElement.GetProperty("data").GetProperty("paused").GetBoolean());
    }

    [Fact]
    public async Task ServerToken_file_is_created_and_matches_running_token()
    {
        var tokenPath = Path.Combine(_host.DataDir, ServerToken.FileName);

        Assert.True(File.Exists(tokenPath));
        Assert.Equal(_host.Token, await File.ReadAllTextAsync(tokenPath) is { } content ? content.Trim() : "");
        Assert.True(_host.Token.Length >= 32);
    }
}
