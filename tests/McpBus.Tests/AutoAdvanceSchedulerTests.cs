using System.Text.Json;
using System.Text.Json.Nodes;
using BeadSharp.Core.Model;
using McpBus.Issues;
using McpBus.Server;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

internal sealed class FakeAutoAdvanceIde : IAutoAdvanceIde
{
    public List<IdeSessionSnapshot> Sessions { get; } = [];
    public List<(IdeSessionSnapshot Session, string Prompt)> Prompts { get; } = [];
    public Func<IdeSessionSnapshot, string, Task>? OnPrompt { get; set; }

    public IReadOnlyList<IdeSessionSnapshot> SnapshotSessions() => Sessions.ToList();

    public async Task SendPromptAsync(IdeSessionSnapshot session, string prompt, CancellationToken cancellationToken = default)
    {
        Prompts.Add((session, prompt));
        if (OnPrompt is not null) await OnPrompt(session, prompt).ConfigureAwait(false);
    }
}

/// <summary>M5 自动推进（设计 §6.5 第 1~4 步）：假 IDE 管道 + 假 tick 验证会话条件、
/// claim + 建 Run + prompt/submit 推送、唯一性约束、模式开关与 5 秒后台 tick。</summary>
public sealed class AutoAdvanceSchedulerTests
{
    private static IdeSessionSnapshot IdleSession(string cwd, int pid = 4242, string conversationId = "c1", double idle = 30) =>
        new(pid, conversationId, cwd, false, 0, false, null, "assistant", idle, "idle");

    private static Issue CreateTask(TestHost host, string title) =>
        host.Host.Tasks.CreateTask(host.WorkDir,
            new CreateTaskInput(title, "auto advance test", 1, "task", null, null), "test");

    [Fact]
    public async Task Eligible_session_auto_claims_creates_run_and_pushes_once()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var issue = CreateTask(host, "自动推进任务 A");
        var ide = new FakeAutoAdvanceIde();
        ide.Sessions.Add(IdleSession(host.WorkDir));
        var scheduler = new AutoAdvanceScheduler(host.Host.Bus, ide);

        var first = await scheduler.TickAsync();
        Assert.Equal("auto", first.Mode);
        Assert.Equal(1, first.Evaluated);
        Assert.Single(first.Pushed);
        Assert.Equal(issue.Id, first.Pushed[0].IssueId);
        Assert.Equal("自动推进任务 A", first.Pushed[0].Title);
        Assert.False(string.IsNullOrWhiteSpace(first.Pushed[0].RunId));
        Assert.Contains(issue.Id, first.Pushed[0].Prompt!);
        Assert.Contains("delegate_testing", first.Pushed[0].Prompt!);
        Assert.Single(ide.Prompts);

        // 已 claim 且 Run 为活动态，issue 与 Run 共用唯一性约束。
        var claimed = host.Host.Tasks.ShowTask(host.WorkDir, issue.Id);
        Assert.NotNull(claimed);
        Assert.Equal("in_progress", claimed.Status);
        var run = host.Host.Store.GetActiveRun(host.WorkDir);
        Assert.NotNull(run);
        Assert.Equal(issue.Id, run.IssueId);
        Assert.Equal("CLAIMED", run.State);
        Assert.Equal("c1", run.ConversationId);

        // 再次 tick：不会重复推送。
        var second = await scheduler.TickAsync();
        Assert.Empty(second.Pushed);
        Assert.Contains(second.Skipped, s => s.Reason == "ACTIVE_RUN");
        Assert.Single(ide.Prompts);
    }

    [Fact]
    public async Task Existing_active_run_prevents_duplicate_push()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "已有 Run 的任务");
        host.Host.Bus.GetNextTask(host.WorkDir, "c1", "model");

        var ide = new FakeAutoAdvanceIde();
        ide.Sessions.Add(IdleSession(host.WorkDir));
        var result = await new AutoAdvanceScheduler(host.Host.Bus, ide).TickAsync();

        Assert.Empty(result.Pushed);
        Assert.Empty(ide.Prompts);
        Assert.Contains(result.Skipped, s => s.Reason == "ACTIVE_RUN");
    }

    [Fact]
    public async Task Empty_ready_queue_does_not_push_or_claim()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var ide = new FakeAutoAdvanceIde();
        ide.Sessions.Add(IdleSession(host.WorkDir));

        var result = await new AutoAdvanceScheduler(host.Host.Bus, ide).TickAsync();

        Assert.Empty(result.Pushed);
        Assert.Empty(ide.Prompts);
        Assert.Contains(result.Skipped, s => s.Reason == "NO_READY_TASK");
        Assert.Null(host.Host.Store.GetActiveRun(host.WorkDir));
    }

    [Theory]
    [InlineData("inflight")]
    [InlineData("pendingPermission")]
    [InlineData("pendingQuestion")]
    [InlineData("error")]
    [InlineData("lastUser")]
    [InlineData("idleTooShort")]
    public async Task Session_conditions_gate_advance(string condition)
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var issue = CreateTask(host, "门控任务");
        var ide = new FakeAutoAdvanceIde();
        var session = condition switch
        {
            "inflight" => IdleSession(host.WorkDir) with { Inflight = true },
            "pendingPermission" => IdleSession(host.WorkDir) with { PendingPermissions = 1 },
            "pendingQuestion" => IdleSession(host.WorkDir) with { PendingQuestion = true },
            "error" => IdleSession(host.WorkDir) with { Error = "context limit" },
            "lastUser" => IdleSession(host.WorkDir) with { LastMessageRole = "user" },
            _ => IdleSession(host.WorkDir, idle: 5)
        };
        ide.Sessions.Add(session);

        var result = await new AutoAdvanceScheduler(host.Host.Bus, ide).TickAsync();

        Assert.Empty(result.Pushed);
        Assert.Empty(ide.Prompts);
        Assert.NotEmpty(result.Skipped);
        Assert.Equal("open", host.Host.Tasks.ShowTask(host.WorkDir, issue.Id)!.Status);
    }

    [Fact]
    public async Task Mode_off_and_suggest_do_not_claim_or_push()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var issue = CreateTask(host, "建议任务");
        var ide = new FakeAutoAdvanceIde();
        ide.Sessions.Add(IdleSession(host.WorkDir));
        var scheduler = new AutoAdvanceScheduler(host.Host.Bus, ide);

        scheduler.Mode = "suggest";
        var suggest = await scheduler.TickAsync();
        Assert.Equal("suggest", suggest.Mode);
        Assert.Single(suggest.Suggestions);
        Assert.Equal(issue.Id, suggest.Suggestions[0].IssueId);
        Assert.Empty(suggest.Pushed);
        Assert.Empty(ide.Prompts);
        Assert.Equal("open", host.Host.Tasks.ShowTask(host.WorkDir, issue.Id)!.Status);

        scheduler.Mode = "off";
        var off = await scheduler.TickAsync();
        Assert.True(off.Paused);
        Assert.Contains("AUTO_ADVANCE_OFF", off.Note);
        Assert.Empty(ide.Prompts);
        Assert.Equal("open", host.Host.Tasks.ShowTask(host.WorkDir, issue.Id)!.Status);
    }

    [Fact]
    public async Task Ide_session_state_parser_matches_ide_state_shape()
    {
        var now = DateTimeOffset.UtcNow;
        var state = JsonNode.Parse("""
            {
              "inflight": false,
              "lastMessageRole": "assistant",
              "lastActivityAt": "NOW"
            }
            """)!.AsObject();
        state["lastActivityAt"] = now.AddSeconds(-35).ToString("O");

        var snapshot = IdeSessionStateParser.Parse(99, "conv-9", "C:/ws", "idle", state, null, TimeProvider.System);
        Assert.True(snapshot.IsEligible(20));
        Assert.Equal("assistant", snapshot.LastMessageRole);
        Assert.True(snapshot.IdleSeconds >= 34);

        var busy = IdeSessionStateParser.Parse(99, "conv-9", "C:/ws", "working",
            JsonNode.Parse("""{"lastMessageRole":"assistant","idleSeconds":60}"""));
        Assert.Equal("SESSION_INFLIGHT", busy.IneligibleReason(20));

        var pending = IdeSessionStateParser.Parse(99, "conv-9", "C:/ws", "idle",
            JsonNode.Parse("""{"lastMessageRole":"assistant","idleSeconds":60,"pendingPermissions":[{"requestId":"r1"}]}"""));
        Assert.Equal("PENDING_PERMISSION", pending.IneligibleReason(20));

        var messages = IdeSessionStateParser.Parse(99, "conv-9", "C:/ws", "idle",
            JsonNode.Parse("""{"messages":[{"role":"user","content":"hi"},{"role":"assistant","content":"done"}],"idleSeconds":40}"""));
        Assert.True(messages.IsEligible(20));
    }

    [Fact]
    public async Task Http_advance_endpoint_queues_prompt_submit_through_ide_bridge()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var issue = CreateTask(host, "HTTP 自动推进任务");
        var pid = Environment.ProcessId;

        await host.PostRawAsync("/api/ide/events", JsonSerializer.Serialize(new
        {
            bridgeId = "auto-advance-test",
            events = new object[]
            {
                new
                {
                    kind = "instances", instancePid = 0, conversationId = "",
                    payload = new { instances = new[] { new { pid, socket = "pipe", cwd = host.WorkDir, alive = true } } }
                },
                new
                {
                    kind = "conversations", instancePid = pid, conversationId = "",
                    payload = new
                    {
                        conversations = new[]
                        {
                            new
                            {
                                conversationId = "c-http", activity = "idle",
                                state = new { inflight = false, lastMessageRole = "assistant", idleSeconds = 30 }
                            }
                        }
                    }
                }
            }
        }));

        // 请求进入 IdeBridgeHub 下行队列，Proxy --ide-bridge 取回落到本机 IDE 并回传结果。
        var advanceTask = host.PostJsonAsync("/api/orchestrate/advance", new { });
        JsonElement queued = default;
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline)
        {
            using var requests = await host.GetJsonAsync($"/api/ide/bridge/requests?instancePid={pid}");
            var list = requests.RootElement.GetProperty("data");
            if (list.GetArrayLength() > 0)
            {
                queued = list[0].Clone();
                break;
            }
            await Task.Delay(30);
        }
        Assert.Equal(JsonValueKind.Object, queued.ValueKind);
        Assert.Equal("prompt/submit", queued.GetProperty("method").GetString());
        Assert.Equal("c-http", queued.GetProperty("params").GetProperty("conversationId").GetString());
        Assert.Contains(issue.Id, queued.GetProperty("params").GetProperty("prompt").GetString());

        await host.PostJsonAsync("/api/ide/bridge/respond", new
        {
            requestId = queued.GetProperty("id").GetString(), ok = true, result = new { }
        });
        using var advance = await advanceTask;
        var data = advance.RootElement.GetProperty("data");
        Assert.False(data.GetProperty("paused").GetBoolean());
        Assert.Equal(1, data.GetProperty("pushed").GetArrayLength());
        var pushed = data.GetProperty("pushed")[0];
        Assert.Equal(issue.Id, pushed.GetProperty("issueId").GetString());
        Assert.Contains(issue.Id, pushed.GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task Background_tick_runs_on_configured_interval()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "后台 tick 任务");
        var ide = new FakeAutoAdvanceIde();
        ide.Sessions.Add(IdleSession(host.WorkDir, idle: 30));

        var previous = host.Host.Bus.AutoAdvance;
        using var scheduler = new AutoAdvanceScheduler(host.Host.Bus, ide,
            new AutoAdvanceOptions { TickInterval = TimeSpan.FromMilliseconds(80) });
        host.Host.Bus.AutoAdvance = scheduler;
        try
        {
            scheduler.Start();
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (ide.Prompts.Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.Single(ide.Prompts);
        }
        finally
        {
            scheduler.Stop();
            host.Host.Bus.AutoAdvance = previous;
        }
    }
}
