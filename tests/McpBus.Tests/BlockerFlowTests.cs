using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Server;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>M2 审批/权限流转（设计 §6.6 / §10.3）：
/// 默认人工审批、白名单只读自动放行并留审计、写操作不放行、阻塞期间自动推进不触发。</summary>
public sealed class BlockerFlowTests
{
    private static string StateEvent(string conversationId, JsonObject state, int pid) =>
        JsonSerializer.Serialize(new
        {
            bridgeId = "blocker-test",
            events = new[]
            {
                new { kind = "state", instancePid = pid, conversationId, payload = state, ts = DateTimeOffset.UtcNow.ToString("O") }
            }
        });

    private static JsonObject PermissionCard(string requestId, string detail, string optionId = "allow") => new()
    {
        ["pendingPermissions"] = new JsonArray(new JsonObject
        {
            ["requestId"] = requestId,
            ["title"] = detail,
            ["detail"] = detail,
            ["options"] = new JsonArray(
                new JsonObject { ["id"] = optionId, ["label"] = "允许" },
                new JsonObject { ["id"] = "deny", ["label"] = "拒绝" })
        })
    };

    private static async Task RegisterBridgeAsync(TestHost host, int pid)
    {
        await host.PostRawAsync("/api/ide/events", JsonSerializer.Serialize(new
        {
            bridgeId = "blocker-test",
            events = new[]
            {
                new
                {
                    kind = "instances", instancePid = 0, conversationId = "",
                    payload = new { instances = new[] { new { pid, socket = "pipe", cwd = host.WorkDir, alive = true } } }
                }
            }
        }));
    }

    [Fact]
    public async Task Pending_permission_defaults_to_manual_and_blocks_auto_advance_until_responded()
    {
        await using var host = await TestHost.StartAsync();
        await host.PostJsonAsync("/api/workspaces", new { path = host.WorkDir });
        var pid = Environment.ProcessId;
        await RegisterBridgeAsync(host, pid);

        await host.PostRawAsync("/api/ide/events", StateEvent("c1", PermissionCard("perm-1", "git status"), pid));

        using (var blockers = await host.GetJsonAsync("/api/blockers"))
        {
            var data = blockers.RootElement.GetProperty("data");
            Assert.False(data.GetProperty("autoApprove").GetProperty("enabled").GetBoolean());
            var list = data.GetProperty("blockers");
            Assert.Equal(1, list.GetArrayLength());
            Assert.Equal("permission", list[0].GetProperty("kind").GetString());
            Assert.Equal("perm-1", list[0].GetProperty("requestId").GetString());
            Assert.Equal("pending", list[0].GetProperty("status").GetString());
        }
        using (var status = await host.GetJsonAsync("/api/status"))
        {
            Assert.True(status.RootElement.GetProperty("data").GetProperty("blockerCount").GetInt32() >= 1);
        }
        using (var advance = await host.PostJsonAsync("/api/orchestrate/advance", new { }))
        {
            var data = advance.RootElement.GetProperty("data");
            Assert.True(data.GetProperty("paused").GetBoolean());
            Assert.Contains("BLOCKER_PENDING", data.GetProperty("note").GetString());
        }

        // 人工审批：经 /api/ide/permission/respond 送达 IDE 后清除阻塞项
        var respond = Task.Run(() => host.PostJsonAsync("/api/ide/permission/respond", new
        {
            instancePid = pid, conversationId = "c1", requestId = "perm-1", optionId = "allow"
        }));
        for (var i = 0; i < 40; i++)
        {
            if (host.Host.IdeBridge.PollRequests(pid).Count > 0) break;
            await Task.Delay(50);
        }
        var req = Assert.Single(host.Host.IdeBridge.PollRequests(pid));
        Assert.Equal("permission/respond", req.Method);
        Assert.True(host.Host.IdeBridge.Respond(req.Id, true, JsonNode.Parse("{}"), null));
        using (var resp = await respond) Assert.True(resp.RootElement.GetProperty("ok").GetBoolean());

        using (var blockers = await host.GetJsonAsync("/api/blockers"))
        {
            Assert.Equal(0, blockers.RootElement.GetProperty("data").GetProperty("blockers").GetArrayLength());
        }
        using (var advance = await host.PostJsonAsync("/api/orchestrate/advance", new { }))
        {
            Assert.False(advance.RootElement.GetProperty("data").GetProperty("paused").GetBoolean());
        }
    }

    [Fact]
    public async Task Whitelisted_readonly_command_is_auto_approved_with_audit()
    {
        await using var host = await TestHost.StartAsync();
        var pid = Environment.ProcessId;
        await RegisterBridgeAsync(host, pid);
        await host.PutJsonAsync("/api/blockers/auto-approve", new
        {
            enabled = true, commands = new[] { "dotnet test" }, tools = new[] { "mcpbus_status" }
        });

        // 模拟 Proxy 轮询并应答自动放行请求
        var delivered = new List<IdeBridgeRequest>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pump = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                foreach (var req in host.Host.IdeBridge.PollRequests(pid))
                {
                    if (req.Method != "permission/respond") continue;
                    lock (delivered) delivered.Add(req);
                    host.Host.IdeBridge.Respond(req.Id, true, JsonNode.Parse("{}"), null);
                }
                await Task.Delay(50, cts.Token);
            }
        }, cts.Token);

        await host.PostRawAsync("/api/ide/events", StateEvent("c2", PermissionCard("perm-auto", "dotnet test McpBus.Tests.csproj"), pid));
        for (var i = 0; i < 40; i++)
        {
            lock (delivered) { if (delivered.Count > 0) break; }
            await Task.Delay(50);
        }
        cts.Cancel();
        await Task.WhenAny(pump, Task.Delay(1000));

        Assert.Single(delivered);
        Assert.Equal("allow", delivered[0].Params["optionId"]?.GetValue<string>());
        Assert.Equal("perm-auto", delivered[0].Params["requestId"]?.GetValue<string>());

        using (var blockers = await host.GetJsonAsync("/api/blockers"))
        {
            Assert.Equal(0, blockers.RootElement.GetProperty("data").GetProperty("blockers").GetArrayLength());
        }
        using (var all = await host.GetJsonAsync("/api/blockers?includeResolved=true"))
        {
            var list = all.RootElement.GetProperty("data").GetProperty("blockers");
            Assert.Equal(1, list.GetArrayLength());
            Assert.Equal("auto_approved", list[0].GetProperty("status").GetString());
            Assert.Equal("auto_approve", list[0].GetProperty("resolution").GetString());
        }
        using (var audit = await host.GetJsonAsync("/api/audit"))
        {
            var rows = audit.RootElement.GetProperty("data");
            Assert.Contains(rows.EnumerateArray(), r =>
                r.GetProperty("tool").GetString()!.StartsWith("permission:auto_approve:command") &&
                r.GetProperty("ok").GetBoolean());
        }
        using (var advance = await host.PostJsonAsync("/api/orchestrate/advance", new { }))
        {
            Assert.False(advance.RootElement.GetProperty("data").GetProperty("paused").GetBoolean());
        }
    }

    [Theory]
    [InlineData("dotnet test McpBus.Tests.csproj", "command", "allow", true)]
    [InlineData("git status --short", "command", "allow", true)]
    [InlineData("git commit -m x", "command", "allow", false)]
    [InlineData("git push origin main", "command", "allow", false)]
    [InlineData("rm -rf ./src", "command", "allow", false)]
    [InlineData("dotnet test && del *.cs", "command", "allow", false)]
    [InlineData("Edit", "mcp__ide__edit_file", "allow", false)]
    [InlineData("dotnet test", "command", "", false)]
    public void Auto_approve_matcher_rejects_writes_and_requires_explicit_whitelist(
        string detail, string tool, string optionId, bool expected)
    {
        var rules = new AutoApproveRules
        {
            Enabled = true,
            Commands = ["dotnet test", "git status", "git commit", "rm"],
            Tools = ["mcpbus_status", "Edit"]
        };
        Assert.Equal(expected, BlockerService.ShouldAutoApprove(rules, tool, detail, optionId));
        rules.Enabled = false;
        Assert.False(BlockerService.ShouldAutoApprove(rules, tool, detail, optionId));
    }

    [Fact]
    public async Task Question_and_error_blockers_are_recorded_and_question_can_be_answered()
    {
        await using var host = await TestHost.StartAsync();
        var pid = Environment.ProcessId;
        await RegisterBridgeAsync(host, pid);

        var state = new JsonObject
        {
            ["pendingQuestion"] = new JsonObject
            {
                ["requestId"] = "q-1", ["title"] = "选择测试环境",
                ["questions"] = new JsonArray(new JsonObject { ["id"] = "env", ["question"] = "目标环境?" })
            },
            ["error"] = new JsonObject { ["code"] = 1001, ["message"] = "context limit exceeded" }
        };
        await host.PostRawAsync("/api/ide/events", StateEvent("c3", state, pid));

        using (var blockers = await host.GetJsonAsync("/api/blockers"))
        {
            var list = blockers.RootElement.GetProperty("data").GetProperty("blockers");
            Assert.Equal(2, list.GetArrayLength());
            Assert.Contains(list.EnumerateArray(), b => b.GetProperty("kind").GetString() == "question");
            Assert.Contains(list.EnumerateArray(), b =>
                b.GetProperty("kind").GetString() == "error" &&
                b.GetProperty("detail").GetString()!.Contains("上下文超限"));
        }

        var answer = Task.Run(() => host.PostJsonAsync("/api/ide/question/respond", new
        {
            instancePid = pid, conversationId = "c3", requestId = "q-1", answers = new { env = "staging" }
        }));
        for (var i = 0; i < 40; i++)
        {
            if (host.Host.IdeBridge.PollRequests(pid).Count > 0) break;
            await Task.Delay(50);
        }
        var req = Assert.Single(host.Host.IdeBridge.PollRequests(pid));
        Assert.Equal("question/respond", req.Method);
        Assert.True(host.Host.IdeBridge.Respond(req.Id, true, JsonNode.Parse("{}"), null));
        using (var resp = await answer) Assert.True(resp.RootElement.GetProperty("ok").GetBoolean());

        using (var blockers = await host.GetJsonAsync("/api/blockers"))
        {
            var list = blockers.RootElement.GetProperty("data").GetProperty("blockers");
            Assert.Equal(1, list.GetArrayLength());
            Assert.Equal("error", list[0].GetProperty("kind").GetString());
        }
    }
}
