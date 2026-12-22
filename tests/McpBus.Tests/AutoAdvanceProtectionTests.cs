using System.Text.Json;
using System.Text.Json.Nodes;
using BeadSharp.Core.Model;
using BeadSharp.Core.Storage.Sqlite;
using McpBus.Issues;
using McpBus.Server;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan delta) => _now += delta;
}

/// <summary>M5 保护策略（设计 §6.5-5 / §6.6）：
/// 同会话冷却、每小时限额、重复停止与签名恢复、重入、Forget、写锁/Blocker 暂停与保护日志。</summary>
public sealed class AutoAdvanceProtectionTests
{
    private static IdeSessionSnapshot Session(string cwd, int pid = 4242, string conv = "c1") =>
        new(pid, conv, cwd, false, 0, false, null, "assistant", 30, "idle");

    private static Issue CreateTask(TestHost host, string title) =>
        host.Host.Tasks.CreateTask(host.WorkDir,
            new CreateTaskInput(title, "protection test", 1, "task", null, null), "test");

    private static AutoAdvanceScheduler NewScheduler(TestHost host, FakeAutoAdvanceIde ide, ManualTimeProvider clock,
        int cooldown = 45, int hourly = 10, int repeat = 3) =>
        new(host.Host.Bus, ide, new AutoAdvanceOptions
        {
            TickInterval = TimeSpan.Zero,
            CooldownSeconds = cooldown,
            HourlyLimit = hourly,
            RepeatLimit = repeat,
            TimeProvider = clock
        });

    /// <summary>结束当前活动 Run 以便在同一会话继续触发保护判定（issue 保持 in_progress）。</summary>
    private static void AbandonActiveRun(TestHost host)
    {
        var run = host.Host.Store.GetActiveRun(host.WorkDir);
        if (run is not null) host.Host.Bus.AbandonRun(run.Id, "test reset", "test");
    }

    /// <summary>结束 Run 并把 issue 重新置为 open，保持 ready 集合不变（模拟推送后无状态变化）。</summary>
    private static void ResetToReady(TestHost host, string issueId)
    {
        AbandonActiveRun(host);
        using var store = new SqliteStore(host.IssueDb);
        var issue = store.GetIssue(issueId);
        if (issue is not null)
        {
            issue.Status = "open";
            issue.Assignee = "";
            store.UpdateIssue(issue);
        }
    }

    [Fact]
    public async Task Cooldown_blocks_until_45s_then_allows_and_forget_resets_immediately()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "任务 A");
        CreateTask(host, "任务 B");
        CreateTask(host, "任务 C");
        var clock = new ManualTimeProvider();
        var ide = new FakeAutoAdvanceIde { Sessions = { Session(host.WorkDir) } };
        var scheduler = NewScheduler(host, ide, clock);

        var first = await scheduler.TickAsync();
        Assert.Single(first.Pushed);
        AbandonActiveRun(host);

        clock.Advance(TimeSpan.FromSeconds(10));
        var cooled = await scheduler.TickAsync();
        Assert.Empty(cooled.Pushed);
        Assert.Contains(cooled.Skipped, s => s.Reason.StartsWith("COOLDOWN(", StringComparison.Ordinal));
        Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "COOLDOWN");
        Assert.Single(ide.Prompts);

        scheduler.Forget(4242, "c1");
        var afterForget = await scheduler.TickAsync();
        Assert.Single(afterForget.Pushed);
        Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "FORGET");
        AbandonActiveRun(host);

        clock.Advance(TimeSpan.FromSeconds(46));
        var afterCooldown = await scheduler.TickAsync();
        Assert.Single(afterCooldown.Pushed);
        Assert.Equal(3, ide.Prompts.Count);
    }

    [Fact]
    public async Task Hourly_limit_blocks_after_limit_and_recovers_after_one_hour()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "限流 1");
        CreateTask(host, "限流 2");
        CreateTask(host, "限流 3");
        var clock = new ManualTimeProvider();
        var ide = new FakeAutoAdvanceIde { Sessions = { Session(host.WorkDir) } };
        var scheduler = NewScheduler(host, ide, clock, cooldown: 0, hourly: 2, repeat: 0);

        Assert.Single((await scheduler.TickAsync()).Pushed);
        AbandonActiveRun(host);
        Assert.Single((await scheduler.TickAsync()).Pushed);
        AbandonActiveRun(host);

        var limited = await scheduler.TickAsync();
        Assert.Empty(limited.Pushed);
        Assert.Contains(limited.Skipped, s => s.Reason.StartsWith("HOURLY_LIMIT(2/2)", StringComparison.Ordinal));
        Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "HOURLY_LIMIT");
        Assert.Equal(2, ide.Prompts.Count);

        clock.Advance(TimeSpan.FromMinutes(61));
        var recovered = await scheduler.TickAsync();
        Assert.Single(recovered.Pushed);
        Assert.Equal(3, ide.Prompts.Count);
    }

    [Fact]
    public async Task Repeat_limit_stops_same_ready_signature_and_resumes_when_signature_changes()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        var issue = CreateTask(host, "重复任务");
        var clock = new ManualTimeProvider();
        var ide = new FakeAutoAdvanceIde { Sessions = { Session(host.WorkDir) } };
        var scheduler = NewScheduler(host, ide, clock, cooldown: 0, hourly: 0, repeat: 3);

        for (var i = 0; i < 3; i++)
        {
            var tick = await scheduler.TickAsync();
            Assert.Single(tick.Pushed);
            ResetToReady(host, issue.Id);
        }
        Assert.Equal(3, ide.Prompts.Count);

        var stopped = await scheduler.TickAsync();
        Assert.Empty(stopped.Pushed);
        Assert.Contains(stopped.Skipped, s => s.Reason.StartsWith("REPEAT_LIMIT_REACHED(3/3)", StringComparison.Ordinal));
        Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "REPEAT_LIMIT_REACHED");

        // ready 集合 signature 变化后解除重复停止。
        CreateTask(host, "新加入任务");
        var resumed = await scheduler.TickAsync();
        Assert.Single(resumed.Pushed);
        Assert.Equal(4, ide.Prompts.Count);
    }

    [Fact]
    public async Task Blocker_pauses_cooldown_timer_and_blocks_until_resolved()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "阻塞前任务");
        CreateTask(host, "阻塞后任务");
        var clock = new ManualTimeProvider();
        var ide = new FakeAutoAdvanceIde { Sessions = { Session(host.WorkDir) } };
        var scheduler = NewScheduler(host, ide, clock);
        Assert.Single((await scheduler.TickAsync()).Pushed);
        AbandonActiveRun(host);

        var state = JsonNode.Parse("""
            {"pendingPermissions":[{"requestId":"perm-pause","detail":"git status","options":[{"id":"allow","label":"允许"}]}]}
            """);
        await host.Host.Blockers.IngestStateAsync(4242, "c1", state, host.WorkDir);

        clock.Advance(TimeSpan.FromSeconds(60));
        var blocked = await scheduler.TickAsync();
        Assert.Empty(blocked.Pushed);
        Assert.Contains(blocked.Skipped, s => s.Reason == "BLOCKER_PENDING");
        Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "BLOCKER_PENDING");

        host.Host.Blockers.Resolve("perm-pause", "manual");
        var stillCooling = await scheduler.TickAsync();
        Assert.Empty(stillCooling.Pushed);
        Assert.Contains(stillCooling.Skipped, s => s.Reason.StartsWith("COOLDOWN(", StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(46));
        var resumed = await scheduler.TickAsync();
        Assert.Single(resumed.Pushed);
    }

    [Fact]
    public async Task Workspace_write_lock_skips_advance_and_records_protection_log()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "写锁任务");
        var clock = new ManualTimeProvider();
        var ide = new FakeAutoAdvanceIde { Sessions = { Session(host.WorkDir) } };
        var scheduler = NewScheduler(host, ide, clock);

        using (host.Host.Bus.WorkspaceGate.TryAcquire(host.WorkDir))
        {
            var locked = await scheduler.TickAsync();
            Assert.Empty(locked.Pushed);
            Assert.Empty(ide.Prompts);
            Assert.Contains(locked.Skipped, s => s.Reason == "WORKSPACE_LOCKED");
            Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "WORKSPACE_LOCKED");
        }

        var free = await scheduler.TickAsync();
        Assert.Single(free.Pushed);
    }

    [Fact]
    public async Task Reentrant_tick_is_rejected_and_logged()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "重入任务");
        var clock = new ManualTimeProvider();
        var ide = new FakeAutoAdvanceIde { Sessions = { Session(host.WorkDir) } };
        var scheduler = NewScheduler(host, ide, clock);
        OrchestrateTickData? nested = null;
        ide.OnPrompt = async (_, _) =>
        {
            nested = await scheduler.TickAsync();
            await Task.CompletedTask;
        };

        var outer = await scheduler.TickAsync();
        Assert.Single(outer.Pushed);
        Assert.NotNull(nested);
        Assert.Equal("REENTRANT_TICK_SKIPPED", nested!.Note);
        Assert.Contains(scheduler.RecentProtectionEvents(), e => e.Reason == "REENTRANT_TICK_SKIPPED");
    }

    [Fact]
    public async Task User_message_event_forgets_cooldown_and_desk_auto_continue_defaults_off()
    {
        await using var host = await TestHost.StartAsync();
        host.Host.Bus.AddWorkspace(host.WorkDir);
        CreateTask(host, "消息 Forget 任务 1");
        CreateTask(host, "消息 Forget 任务 2");
        var pid = Environment.ProcessId;
        await PushIdeSnapshotAsync(host, pid);

        using (var info = await host.GetJsonAsync("/api/orchestrate/protection"))
        {
            var data = info.RootElement.GetProperty("data");
            Assert.Equal(45, data.GetProperty("cooldownSeconds").GetInt32());
            Assert.Equal(10, data.GetProperty("hourlyLimit").GetInt32());
            Assert.Equal(3, data.GetProperty("repeatLimit").GetInt32());
            Assert.False(data.GetProperty("deskAutoContinue").GetBoolean());
        }

        // 第一次推进：下发 prompt/submit 并由 Proxy 回传。
        var (requestId, _) = await AdvanceAndRespondAsync(host, pid);
        Assert.False(string.IsNullOrWhiteSpace(requestId));
        AbandonActiveRun(host);

        // 用户手动发送消息事件 → Forget 重置冷却，立即能再次推进。
        await host.PostRawAsync("/api/ide/events", JsonSerializer.Serialize(new
        {
            bridgeId = "auto-advance-test",
            events = new[]
            {
                new
                {
                    kind = "message", instancePid = pid, conversationId = "c-http",
                    payload = new { role = "user", content = "继续" },
                    ts = DateTimeOffset.UtcNow.ToString("O")
                }
            }
        }));
        var second = await AdvanceAndRespondAsync(host, pid);
        Assert.False(string.IsNullOrWhiteSpace(second.Prompt));

        using (var info = await host.GetJsonAsync("/api/orchestrate/protection"))
        {
            var events = info.RootElement.GetProperty("data").GetProperty("events");
            Assert.Contains(events.EnumerateArray(), e => e.GetProperty("reason").GetString() == "FORGET");
        }

        await host.PostJsonAsync("/api/orchestrate/desk-auto-continue", new { enabled = true });
        using (var info = await host.GetJsonAsync("/api/orchestrate/protection"))
            Assert.True(info.RootElement.GetProperty("data").GetProperty("deskAutoContinue").GetBoolean());
    }

    private static async Task PushIdeSnapshotAsync(TestHost host, int pid)
    {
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
    }

    private static async Task<(string RequestId, string Prompt)> AdvanceAndRespondAsync(TestHost host, int pid)
    {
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
        var prompt = queued.GetProperty("params").GetProperty("prompt").GetString() ?? "";
        await host.PostJsonAsync("/api/ide/bridge/respond", new
        {
            requestId = queued.GetProperty("id").GetString(), ok = true, result = new { }
        });
        using var advance = await advanceTask;
        Assert.Equal(1, advance.RootElement.GetProperty("data").GetProperty("pushed").GetArrayLength());
        return (queued.GetProperty("id").GetString() ?? "", prompt);
    }
}
