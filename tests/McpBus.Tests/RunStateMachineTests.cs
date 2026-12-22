using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>
/// M2 §6.1 Run 状态机与 SQLite 持久化：
/// 存储层迁移合法性 / 不变式 / run_event 留痕 / 幂等 get_next_task 与 delegate_testing / 重启 INTERRUPTED。
/// </summary>
public sealed class RunStateMachineTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly string _dbPath;

    public RunStateMachineTests()
    {
        _dbPath = Path.Combine(_ws.DataDir, "mcpbus.db");
    }

    public void Dispose() => _ws.Dispose();

    private McpBusStore NewStore() => new(_dbPath);

    private static BusService NewBus(McpBusStore store, TestWorkspace ws, IQaRunner? runner = null) =>
        new(new FileTaskService(), store, runner ?? new StubQaRunner(), ws.DataDir, allowUnregistered: true);

    private static FakeQaRunner Runner(string status) =>
        new(_ => new QaRunOutcome(status, "report: " + status, status == "passed" ? 0 : 1, status));

    // ── 状态机（存储层） ──────────────────────────────────────

    [Fact]
    public void Legal_transitions_are_enforced()
    {
        // 正向链路
        Assert.True(McpBusStore.IsLegalTransition(RunStates.Claimed, RunStates.Coding));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.Coding, RunStates.QaRunning));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.QaRunning, RunStates.QaPassed));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.QaRunning, RunStates.QaFailed));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.QaPassed, RunStates.Closed));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.QaFailed, RunStates.Coding));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.Interrupted, RunStates.Coding));

        // CLOSED 只能从 QA_PASSED 迁移
        Assert.False(McpBusStore.IsLegalTransition(RunStates.Claimed, RunStates.Closed));
        Assert.False(McpBusStore.IsLegalTransition(RunStates.Coding, RunStates.Closed));
        Assert.False(McpBusStore.IsLegalTransition(RunStates.QaFailed, RunStates.Closed));
        Assert.False(McpBusStore.IsLegalTransition(RunStates.QaError, RunStates.Closed));
        Assert.False(McpBusStore.IsLegalTransition(RunStates.Interrupted, RunStates.Closed));
        Assert.False(McpBusStore.IsLegalTransition(RunStates.Abandoned, RunStates.Closed));

        // 终态不可再迁出
        Assert.Empty(AllNextStates(RunStates.Closed));
        Assert.Empty(AllNextStates(RunStates.Abandoned));

        // QA_PASSED 不能直接回到 QA_RUNNING（必须先退回 CODING）
        Assert.False(McpBusStore.IsLegalTransition(RunStates.QaPassed, RunStates.QaRunning));
        Assert.True(McpBusStore.IsLegalTransition(RunStates.QaPassed, RunStates.Coding));
    }

    private static IEnumerable<string> AllNextStates(string from) => new[]
    {
        RunStates.Claimed, RunStates.Coding, RunStates.QaRunning, RunStates.QaPassed, RunStates.QaFailed,
        RunStates.QaError, RunStates.QaUnavailable, RunStates.Blocked, RunStates.Closed, RunStates.Interrupted, RunStates.Abandoned
    }.Where(to => McpBusStore.IsLegalTransition(from, to));

    [Fact]
    public void Transition_writes_run_event_and_persists_state()
    {
        using (var store = NewStore())
        {
            var run = store.CreateRun(_ws.Root, "ws-1", "conv-a");
            Assert.Equal(RunStates.Claimed, run.State);
            Assert.Equal("run:1", run.RunKey);

            store.TransitionRun(run.Id, RunStates.Coding);
            store.TransitionRun(run.Id, RunStates.QaRunning);
            store.MarkQaStarted(run.Id);
            store.TransitionRun(run.Id, RunStates.QaPassed, RunEventKinds.QaFinished, new { verdictId = 7 });
        }

        using (var store = NewStore())
        {
            var run = store.GetRun(1)!;
            Assert.Equal(RunStates.QaPassed, run.State);
            Assert.NotEqual("", run.VerifiedAt);
            Assert.NotEqual("", run.QaStartedAt);

            var events = store.RunEvents(1);
            Assert.Equal(5, events.Count); // 创建(CLAIMED) + CODING + QA_RUNNING + qa_started + QA_PASSED
            Assert.Equal(RunEventKinds.StateChange, events[0].Kind);
            Assert.Contains("\"to\":\"CLAIMED\"", events[0].PayloadJson);
            Assert.Contains("\"from\":\"CLAIMED\"", events[1].PayloadJson);
            Assert.Contains("\"to\":\"CODING\"", events[1].PayloadJson);
            Assert.Equal(RunEventKinds.QaStarted, events[3].Kind);
            Assert.Equal(RunEventKinds.QaFinished, events[4].Kind);
            Assert.Contains("verdictId", events[4].PayloadJson);
        }
    }

    [Fact]
    public void Illegal_transition_throws_and_leaves_state_unchanged()
    {
        using var store = NewStore();
        var run = store.CreateRun(_ws.Root, "ws-1");
        Assert.Throws<InvalidOperationException>(() => store.TransitionRun(run.Id, RunStates.Closed));
        Assert.Throws<InvalidOperationException>(() => store.TransitionRun(run.Id, RunStates.QaPassed));
        Assert.Equal(RunStates.Claimed, store.GetRun(run.Id)!.State);
        Assert.Single(store.RunEvents(run.Id));
    }

    [Fact]
    public void Only_one_active_run_per_conversation_and_per_issue()
    {
        using var store = NewStore();
        var run = store.CreateRun(_ws.Root, "ws-1", "conv-a");

        // 同一 conversation 的第二个活动 Run 被拒绝
        Assert.Throws<InvalidOperationException>(() => store.CreateRun(_ws.Root, "ws-2", "conv-a"));
        // 同一 issue 的第二个非终态 Run 被拒绝（即使换 conversation）
        Assert.Throws<InvalidOperationException>(() => store.CreateRun(_ws.Root, "ws-1", "conv-b"));

        store.TransitionRun(run.Id, RunStates.Coding);
        store.TransitionRun(run.Id, RunStates.QaRunning);
        store.TransitionRun(run.Id, RunStates.QaPassed);
        Assert.Throws<InvalidOperationException>(() => store.CreateRun(_ws.Root, "ws-3", "conv-a"));

        store.TransitionRun(run.Id, RunStates.Closed);
        var next = store.CreateRun(_ws.Root, "ws-2", "conv-a");
        Assert.Equal(2, next.Id);
        Assert.Single(store.ListRuns(_ws.Root), r => RunStates.IsActive(r.State));
    }

    [Fact]
    public void Interrupt_running_on_startup_marks_all_unfinished_runs()
    {
        using (var store = NewStore())
        {
            var a = store.CreateRun(_ws.Root, "ws-a", "conv-a");
            store.TransitionRun(a.Id, RunStates.Coding);
            store.TransitionRun(a.Id, RunStates.QaRunning);
            var b = store.CreateRun(_ws.Root, "ws-b", "conv-b");
            store.TransitionRun(b.Id, RunStates.Coding);
            store.TransitionRun(b.Id, RunStates.QaRunning);
            store.TransitionRun(b.Id, RunStates.QaPassed);
            var c = store.CreateRun(_ws.Root, "ws-c", "conv-c");
            store.TransitionRun(c.Id, RunStates.Coding);
            store.TransitionRun(c.Id, RunStates.QaRunning);
            store.TransitionRun(c.Id, RunStates.QaFailed);
            store.TransitionRun(c.Id, RunStates.Coding);
            store.TransitionRun(c.Id, RunStates.QaRunning);
            store.TransitionRun(c.Id, RunStates.QaPassed);
            store.TransitionRun(c.Id, RunStates.Closed);
        }

        // 模拟 Server 重启：重新打开同一数据库并执行恢复
        using (var store = NewStore())
        {
            // 只中断未完成的 Run（CLAIMED/CODING/QA_RUNNING）；QA_PASSED 仍属非终态（等待关单或退回），CLOSED 是终态。
            var interrupted = store.InterruptRunningOnStartup();
            Assert.Single(interrupted); // 只有 a（停在 QA_RUNNING）
            foreach (var r in interrupted)
            {
                var persisted = store.GetRun(r.Id)!;
                Assert.Equal(RunStates.Interrupted, persisted.State);
                Assert.Equal(RunInterruptReasons.ServerRestart, persisted.LastError);
                Assert.Contains(store.RunEvents(r.Id), e => e.Kind == RunEventKinds.Interrupted);
            }
            Assert.Equal(RunStates.Interrupted, store.GetRun(1)!.State);
            Assert.Equal(RunStates.QaPassed, store.GetRun(2)!.State);
            Assert.Equal(RunStates.Closed, store.GetRun(3)!.State);

            // 再次重启不重复处理
            Assert.Empty(store.InterruptRunningOnStartup());
        }
    }

    // ── 业务层（BusService） ──────────────────────────────────

    [Fact]
    public async Task GetNextTask_creates_run_and_repeat_returns_same_run_idempotently()
    {
        using var store = NewStore();
        using var bus = NewBus(store, _ws);
        bus.CreateTask(_ws.Root, "任务 A", null, 1, "task", null, null);

        var first = (NextTaskData)bus.GetNextTask(_ws.Root, "conv-1").Data!;
        var second = (NextTaskData)bus.GetNextTask(_ws.Root, "conv-1").Data!;

        Assert.Equal(first.RunId, second.RunId);
        Assert.Equal(RunStates.Claimed, first.RunState);
        Assert.Equal(RunStates.Claimed, second.RunState);
        var runs = store.ListRuns(_ws.Root);
        Assert.Single(runs);
        Assert.Equal("conv-1", runs[0].ConversationId);

        // 另一个 conversation 不会拿到同一个活动 Run（严格性：要么领取新任务，要么 NO_READY_TASK）
        var other = bus.GetNextTask(_ws.Root, "conv-2");
        Assert.False(other.Ok);
        Assert.Equal(ErrorCodes.NoReadyTask, other.Error!.Code);
        Assert.Single(store.ListRuns(_ws.Root));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task DelegateTesting_without_run_returns_strict_NO_ACTIVE_RUN()
    {
        using var store = NewStore();
        using var bus = NewBus(store, _ws, Runner("passed"));
        bus.CreateTask(_ws.Root, "没有领取", null, 2, "task", null, null);

        var (envelope, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "x" });

        Assert.False(envelope.Ok);
        Assert.Equal(ErrorCodes.NoActiveRun, envelope.Error!.Code);
        Assert.Null(data);
        Assert.Empty(store.ListRuns(_ws.Root));
    }

    [Fact]
    public async Task Run_lifecycle_claim_to_closed_with_events_and_complete_gate()
    {
        using var store = NewStore();
        using var bus = NewBus(store, _ws, Runner("passed"));
        bus.AddWorkspace(_ws.Root);
        bus.CreateTask(_ws.Root, "全链路", null, 1, "task", null, null);

        var next = (NextTaskData)bus.GetNextTask(_ws.Root, "conv-1").Data!;
        var issueId = next.Issue!.Id;
        var runId = long.Parse(next.RunId!.Split(':')[1]);

        // 未 QA 直接关单：被门禁拒绝，Run 仍为 CLAIMED
        var early = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "提前关单").Data!;
        Assert.True(early.Rejected);
        Assert.Equal(RunStates.Claimed, store.GetRun(runId)!.State);

        // QA 失败：Run → QA_FAILED
        var runnerFail = new BlockingQaRunner();
        // 用可切换结果的 runner 不必要；这里直接验证：通过后进入 QA_PASSED
        var (qaEnv, qaData) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "实现了功能" });
        Assert.True(qaEnv.Ok);
        Assert.True(qaData!.Success);
        Assert.Equal(next.RunId, qaData.RunId);
        Assert.Equal(RunStates.QaPassed, qaData.RunState);
        Assert.Equal(RunStates.QaPassed, store.GetRun(runId)!.State);

        // 重复 delegate：幂等返回，不产生第二条 Run，也不重复跑 QA
        var (qaEnv2, qaData2) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "再次委托" });
        Assert.True(qaEnv2.Ok);
        Assert.Equal(qaData.RunId, qaData2!.RunId);
        Assert.Equal(RunStates.QaPassed, qaData2.RunState);
        Assert.Equal(qaData.VerdictId, qaData2.VerdictId);
        Assert.Single(store.ListRuns(_ws.Root));

        // QA 通过后关单：Run → CLOSED（唯一合法来源 QA_PASSED）
        var closed = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "完成内容与验证").Data!;
        Assert.True(closed.Closed);
        Assert.False(closed.Rejected);
        Assert.Equal(next.RunId, closed.RunId);
        var run = store.GetRun(runId)!;
        Assert.Equal(RunStates.Closed, run.State);
        Assert.NotEqual("", run.ClosedAt);
        Assert.Contains("QA:", run.CloseReason);

        var kinds = store.RunEvents(runId).Select(e => e.Kind).ToList();
        Assert.Contains(RunEventKinds.StateChange, kinds);
        Assert.Contains(RunEventKinds.QaStarted, kinds);
        Assert.Contains(RunEventKinds.QaFinished, kinds);
        Assert.Contains(RunEventKinds.Closed, kinds);
        Assert.Equal(RunStates.Closed, store.GetRun(runId)!.State);
    }

    [Fact]
    public async Task Failed_qa_sets_QA_FAILED_and_allows_retry_delegate()
    {
        var statuses = new Queue<string>(["failed", "passed"]);
        var runner = new FakeQaRunner(_ => new QaRunOutcome(statuses.Dequeue(), "report", 1, "qa"));
        using var store = NewStore();
        using var bus = NewBus(store, _ws, runner);
        bus.AddWorkspace(_ws.Root);
        bus.CreateTask(_ws.Root, "失败重试", null, 2, "task", null, null);

        var next = (NextTaskData)bus.GetNextTask(_ws.Root, "conv-1").Data!;
        var issueId = next.Issue!.Id;
        var runId = long.Parse(next.RunId!.Split(':')[1]);

        var (_, failData) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "第一次" });
        Assert.False(failData!.Success);
        Assert.Equal("failed", failData.Status);
        Assert.Equal(RunStates.QaFailed, failData.RunState);
        Assert.Equal(RunStates.QaFailed, store.GetRun(runId)!.State);
        Assert.True(store.GetRun(runId)!.State == RunStates.QaFailed);

        // QA_FAILED 下不能关单
        var rejected = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "失败后关单").Data!;
        Assert.False(rejected.Closed);
        Assert.True(rejected.Rejected);

        // 重新委托：同一 Run 从 QA_FAILED → QA_RUNNING → QA_PASSED
        var (_, passData) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "第二次" });
        Assert.True(passData!.Success);
        Assert.Equal(RunStates.QaPassed, passData.RunState);
        Assert.Equal(next.RunId, passData.RunId);
        Assert.Single(store.ListRuns(_ws.Root));

        var closed = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "修复后关单").Data!;
        Assert.True(closed.Closed);
    }

    [Fact]
    public async Task Interrupted_run_from_restart_can_be_reclaimed_and_delegated()
    {
        string issueId;
        long runId;
        using (var store = NewStore())
        using (var bus = NewBus(store, _ws))
        {
            bus.AddWorkspace(_ws.Root);
            bus.CreateTask(_ws.Root, "重启中断", null, 1, "task", null, null);
            var next = (NextTaskData)bus.GetNextTask(_ws.Root, "conv-1").Data!;
            issueId = next.Issue!.Id;
            runId = long.Parse(next.RunId!.Split(':')[1]);
        }

        // 新进程启动：残留 Run 被置 INTERRUPTED，并可在同一 Run 上继续（CLAIMED→…→INTERRUPTED→CODING→…）
        using (var store = NewStore())
        {
            store.InterruptRunningOnStartup();
            Assert.Equal(RunStates.Interrupted, store.GetRun(runId)!.State);
            Assert.Contains(store.RunEvents(runId), e => e.Kind == RunEventKinds.Interrupted);

            using var bus = NewBus(store, _ws, Runner("passed"));
            var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "重启后继续" });
            Assert.True(env.Ok);
            Assert.True(data!.Success);
            Assert.Equal(RunStates.QaPassed, data.RunState);
            Assert.Equal($"run:{runId}", data.RunId);
            Assert.Single(store.ListRuns(_ws.Root));
        }
    }

    [Fact]
    public async Task Status_and_show_include_run_info()
    {
        using var store = NewStore();
        using var bus = NewBus(store, _ws, Runner("passed"));
        bus.AddWorkspace(_ws.Root);
        bus.CreateTask(_ws.Root, "状态查看", null, 2, "task", null, null);
        var next = (NextTaskData)bus.GetNextTask(_ws.Root, "conv-1").Data!;
        var issueId = next.Issue!.Id;

        var before = (McpBusStatusData)bus.McpBusStatus(_ws.Root).Data!;
        Assert.NotNull(before.ActiveRun);
        Assert.Equal(RunStates.Claimed, before.ActiveRun!.State);
        Assert.False(before.VerdictCurrent);

        await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "通过" });
        var after = (McpBusStatusData)bus.McpBusStatus(_ws.Root).Data!;
        Assert.Equal(RunStates.QaPassed, after.ActiveRun!.State);
        Assert.True(after.VerdictCurrent);

        var detail = (TaskDetailData)bus.ShowTask(_ws.Root, issueId).Data!;
        Assert.NotNull(detail.Run);
        Assert.Equal(RunStates.QaPassed, detail.Run!.State);
        Assert.Equal(next.RunId, detail.Run.RunId);
    }
}
