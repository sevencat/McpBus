using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>BusService：工作区登记、领任务、delegate_testing（宽松版活动任务 / QA_BUSY / 结论）、关单门禁。</summary>
public sealed class BusServiceTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly McpBusStore _store;
    private readonly FileTaskService _tasks = new();
    private readonly List<IQaRunner> _runners = new();

    public BusServiceTests()
    {
        _store = new McpBusStore(Path.Combine(_ws.DataDir, "mcpbus.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _ws.Dispose();
    }

    private BusService CreateBus(IQaRunner? runner = null, bool allowUnregistered = false, string workspacePath = "")
    {
        var qa = runner ?? new StubQaRunner();
        _runners.Add(qa);
        return new BusService(_tasks, _store, qa, _ws.DataDir, allowUnregistered, workspacePath);
    }

    private static FakeQaRunner PassRunner(string summary = "qa passed") =>
        new(_ => new QaRunOutcome("passed", "report: ok", 0, summary));

    [Fact]
    public void AddWorkspace_registers_and_rejects_missing_dir()
    {
        var bus = CreateBus();
        var ok = bus.AddWorkspace(_ws.Root);
        var missing = bus.AddWorkspace(Path.Combine(_ws.Root, "不存在"));

        Assert.True(ok.Ok);
        Assert.True(_store.IsRegistered(_ws.Root));
        Assert.False(missing.Ok);
        Assert.Equal(ErrorCodes.WorkspaceUnknown, missing.Error!.Code);
        Assert.False(bus.AddWorkspace("  ").Ok);
    }

    [Fact]
    public void GetNextTask_rejects_unregistered_workspace()
    {
        var bus = CreateBus();
        var envelope = bus.GetNextTask(_ws.Root);

        Assert.False(envelope.Ok);
        Assert.Equal(ErrorCodes.WorkspaceUnknown, envelope.Error!.Code);
    }

    [Fact]
    public void GetNextTask_with_allowUnregistered_works_without_registration()
    {
        var bus = CreateBus(allowUnregistered: true);
        var created = bus.CreateTask(_ws.Root, "未登记也能跑", null, 2, "task", null, null);
        Assert.True(created.Ok);

        var envelope = bus.GetNextTask(_ws.Root);

        Assert.True(envelope.Ok);
        Assert.NotNull(((NextTaskData)envelope.Data!).Issue);
    }

    [Fact]
    public void GetNextTask_claims_then_empty_queue_returns_NO_READY_TASK()
    {
        var bus = CreateBus();
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var created = bus.CreateTask(_ws.Root, "唯一任务", null, 2, "task", null, null);
        var issueId = ((CreateTaskResultData)created.Data!).Issue.Id;

        var first = bus.GetNextTask(_ws.Root);
        var second = bus.GetNextTask(_ws.Root);

        Assert.True(first.Ok);
        var data = (NextTaskData)first.Data!;
        Assert.Equal(issueId, data.Issue!.Id);
        Assert.StartsWith(RunRecord.RunIdPrefix, data.RunId);
        Assert.Equal(RunStates.Claimed, data.RunState);
        // 同一 conversation 的第二次 get_next_task 幂等返回同一 Run，不产生第二条 Run。
        Assert.True(second.Ok);
        Assert.Equal(data.RunId, ((NextTaskData)second.Data!).RunId);
        Assert.Single(_store.ListRuns(_ws.Root));
    }

    [Fact]
    public async Task DelegateTesting_without_active_issue_returns_NO_ACTIVE_RUN()
    {
        var bus = CreateBus(PassRunner());
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        bus.CreateTask(_ws.Root, "还没领取", null, 2, "task", null, null);

        var (envelope, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs
        {
            WorkspacePath = _ws.Root,
            FeatureSummary = "改动摘要"
        });

        Assert.False(envelope.Ok);
        Assert.Equal(ErrorCodes.NoActiveRun, envelope.Error!.Code);
        Assert.Null(data);
    }

    [Fact]
    public async Task DelegateTesting_loose_active_issue_then_passed_verdict()
    {
        var bus = CreateBus(PassRunner("fake ok"));
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        bus.CreateTask(_ws.Root, "被领取的任务", null, 2, "task", null, null);
        var claimed = (NextTaskData)bus.GetNextTask(_ws.Root).Data!;
        var issueId = claimed.Issue!.Id;

        var (envelope, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs
        {
            WorkspacePath = _ws.Root,
            FeatureSummary = "实现了功能",
            ChangedFiles = ["src/a.cs"]
        });

        Assert.True(envelope.Ok);
        Assert.NotNull(data);
        Assert.True(data!.Success);
        Assert.Equal("passed", data.Status);
        Assert.NotNull(data.VerdictId);
        Assert.True(data.QaJobId > 0);

        var verdict = _store.LastVerdict(_ws.Root, issueId);
        Assert.NotNull(verdict);
        Assert.Equal("passed", verdict!.Status);
        Assert.Equal(issueId, verdict.IssueId);
        Assert.Contains("report: ok", verdict.Report);

        var job = _store.GetQaJob(data.QaJobId);
        Assert.NotNull(job);
        Assert.Equal("passed", job!.Status);
    }

    [Fact]
    public async Task DelegateTesting_same_workspace_queues_serially()
    {
        var runner = new BlockingQaRunner();
        var bus = CreateBus(runner);
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        bus.CreateTask(_ws.Root, "占住 QA", null, 2, "task", null, null);
        var issueId = ((NextTaskData)bus.GetNextTask(_ws.Root).Data!).Issue!.Id;

        var first = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "in flight" });
        await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 同工作区第二个请求排队等第一个完成（设计 §6.3-2），不是立即 QA_BUSY。
        var second = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "排队" });
        await Task.Delay(100);
        Assert.False(second.IsCompleted, "同工作区并发 QA 应排队而非立即返回");

        runner.Release.SetResult();
        var firstResult = await first;
        var secondResult = await second;
        Assert.True(firstResult.Envelope.Ok);
        Assert.Equal("passed", firstResult.Data!.Status);
        Assert.True(secondResult.Envelope.Ok);
        Assert.Equal("passed", secondResult.Data!.Status);
        Assert.Single(_store.Verdicts(_ws.Root, issueId));
    }

    [Fact]
    public async Task CloseTask_without_verdict_is_rejected_by_gate()
    {
        var bus = CreateBus(PassRunner());
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var issueId = ClaimOne(bus);

        var envelope = bus.CloseTask(_ws.Root, issueId, "完成");

        Assert.True(envelope.Ok);
        var data = (CloseTaskResultData)envelope.Data!;
        Assert.False(data.Closed);
        Assert.True(data.Rejected);
        Assert.Contains("delegate_testing", data.Reason);
        Assert.Equal("in_progress", _tasks.ShowTask(_ws.Root, issueId)!.Status);
    }

    [Fact]
    public async Task CloseTask_with_failed_verdict_is_rejected()
    {
        var bus = CreateBus(new FakeQaRunner(_ => new QaRunOutcome("failed", "report: failed", 1, "tests failed")));
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var issueId = ClaimOne(bus);

        var (qaEnvelope, qaData) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "失败案例" });
        Assert.True(qaEnvelope.Ok);
        Assert.False(qaData!.Success);
        Assert.Equal("failed", qaData.Status);

        var envelope = bus.CloseTask(_ws.Root, issueId, "还想关单");
        var data = (CloseTaskResultData)envelope.Data!;

        Assert.False(data.Closed);
        Assert.True(data.Rejected);
        Assert.Contains("failed", data.Reason);
    }

    [Fact]
    public async Task CloseTask_with_passed_verdict_closes_with_reason_format()
    {
        var bus = CreateBus(PassRunner("fake ok"));
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var issueId = ClaimOne(bus);

        await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "通过案例" });
        var envelope = bus.CloseTask(_ws.Root, issueId, "改动摘要与测试通过情况");
        var data = (CloseTaskResultData)envelope.Data!;

        Assert.True(data.Closed);
        Assert.False(data.Rejected);
        Assert.Equal("改动摘要与测试通过情况| QA: fake ok", data.Reason);
        var issue = _tasks.ShowTask(_ws.Root, issueId)!;
        Assert.Equal("closed", issue.Status);
        Assert.Equal("改动摘要与测试通过情况| QA: fake ok", issue.CloseReason);
    }

    [Fact]
    public async Task CloseTask_after_pass_then_fail_uses_latest_verdict()
    {
        // M2 语义：QA_PASSED 后重复 delegate 是幂等返回（QA 已通过，不重跑），不会再出现「通过后又失败」。
        var calls = 0;
        var bus = CreateBus(new FakeQaRunner(_ =>
        {
            calls++;
            return new QaRunOutcome("passed", "report: passed", 0, "passed");
        }));
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var issueId = ClaimOne(bus);

        var first = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "第一轮" });
        var second = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "第二轮" });

        Assert.True(first.Envelope.Ok);
        Assert.True(second.Envelope.Ok);
        Assert.Equal(1, calls);
        Assert.Equal(first.Data!.RunId, second.Data!.RunId);
        Assert.Equal(RunStates.QaPassed, second.Data!.RunState);
        Assert.Single(_store.ListRuns(_ws.Root));

        var data = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "通过后关单").Data!;
        Assert.True(data.Closed);
        Assert.False(data.Rejected);
    }

    [Fact]
    public async Task McpBusStatus_reports_active_issue_and_verdict_current()
    {
        var bus = CreateBus(PassRunner());
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var issueId = ClaimOne(bus);

        var before = (McpBusStatusData)bus.McpBusStatus(_ws.Root).Data!;
        Assert.Equal(issueId, before.ActiveIssue!.Id);
        Assert.False(before.VerdictCurrent);
        Assert.Null(before.LastVerdict);

        await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "通过" });

        var after = (McpBusStatusData)bus.McpBusStatus(_ws.Root).Data!;
        Assert.True(after.VerdictCurrent);
        Assert.Equal("passed", after.LastVerdict!.Status);
        Assert.Equal(0, after.ReadyCount);
    }

    [Fact]
    public void ShowTask_returns_issue_and_verdicts()
    {
        var bus = CreateBus(PassRunner());
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var issueId = ClaimOne(bus);
        _store.AddVerdict(_ws.Root, issueId, 1, "passed", "手工写入的结论", "job-1", "report");

        var envelope = bus.ShowTask(_ws.Root, issueId);
        var data = (TaskDetailData)envelope.Data!;

        Assert.True(envelope.Ok);
        Assert.Equal(issueId, data.Issue.Id);
        Assert.Single(data.Verdicts);
        Assert.Equal("passed", data.Verdicts[0].Status);
    }

    [Fact]
    public async Task DelegateTesting_explicit_issue_id_requires_active_run_for_that_issue()
    {
        // M2 严格语义：显式 issueId 指向的 issue 没有活动 Run 时也返回 NO_ACTIVE_RUN（不能凭空给未领取的任务测 QA）。
        var bus = CreateBus(PassRunner());
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var firstId = ClaimOne(bus);
        var second = bus.CreateTask(_ws.Root, "另一个任务", null, 2, "task", null, null);
        var secondId = ((CreateTaskResultData)second.Data!).Issue.Id;

        var (envelope, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs
        {
            WorkspacePath = _ws.Root,
            FeatureSummary = "显式指定任务",
            IssueId = secondId
        });

        Assert.False(envelope.Ok);
        Assert.Equal(ErrorCodes.NoActiveRun, envelope.Error!.Code);
        Assert.Null(data);
        Assert.NotNull(_store.GetActiveRunForIssue(_ws.Root, firstId));
        Assert.Null(_store.GetActiveRunForIssue(_ws.Root, secondId));
        Assert.Null(_store.LastVerdict(_ws.Root, secondId));
    }

    private string ClaimOne(BusService bus)
    {
        var created = bus.CreateTask(_ws.Root, "待处理任务", null, 2, "task", null, null);
        if (!created.Ok) throw new InvalidOperationException(created.Error?.Message);
        var claimed = bus.GetNextTask(_ws.Root);
        if (!claimed.Ok) throw new InvalidOperationException(claimed.Error?.Message);
        return ((NextTaskData)claimed.Data!).Issue!.Id;
    }
}
