using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>
/// M2 门禁与失败重试（设计 §6.3 / §6.4 / §7.2 / §8）：
/// QA_UNAVAILABLE / retry_count→BLOCKED / 工作区写锁串行排队与超时 / 结论行 / 关单拒绝评论 /
/// 人工 retry & abandon / 告警 SSE / 重启残留执行器清理。
/// </summary>
public sealed class GateRetryTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly McpBusStore _store;
    private readonly FileTaskService _tasks = new();

    public GateRetryTests()
    {
        _store = new McpBusStore(Path.Combine(_ws.DataDir, "mcpbus.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _ws.Dispose();
    }

    private BusService CreateBus(IQaRunner runner, string? workspacePath = null)
    {
        var bus = new BusService(_tasks, _store, runner, _ws.DataDir, allowUnregistered: true,
            workspacePath: workspacePath ?? _ws.Root);
        return bus;
    }

    private (BusService Bus, string IssueId, long RunId) ClaimTask(IQaRunner runner, string? workspacePath = null)
    {
        var bus = CreateBus(runner, workspacePath);
        var root = workspacePath ?? _ws.Root;
        Assert.True(bus.AddWorkspace(root).Ok);
        var created = bus.CreateTask(root, "门禁重试任务", null, 2, "task", null, null);
        var issueId = ((CreateTaskResultData)created.Data!).Issue.Id;
        var next = (NextTaskData)bus.GetNextTask(root).Data!;
        var runId = long.Parse(next.RunId!.Split(':')[1]);
        return (bus, issueId, runId);
    }

    private static QaRunOutcome RetryableError(string summary = "timeout") =>
        new("error", $"report: {summary}", -1, summary) { Retryable = true };

    private static void Write(string root, string rel, string content)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    // ── QA_ERROR / QA_UNAVAILABLE ─────────────────────────────

    [Fact]
    public async Task Consecutive_retryable_qa_errors_set_QA_UNAVAILABLE_with_no_verdict_and_alert()
    {
        var errors = 0;
        using var bus = CreateBus(new FakeQaRunner(_ => { errors++; return RetryableError("timeout"); }));
        var (_, issueId, runId) = ClaimTask(new StubQaRunner());
        // 重新用同一数据库创建一个带错误 runner 的 BusService（避免任务重复 claim）。
        using var qaBus = CreateBus(new FakeQaRunner(_ => { errors++; return RetryableError("timeout"); }));

        for (var i = 1; i <= 3; i++)
        {
            var (env, data) = await qaBus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = $"第 {i} 次" });
            Assert.False(env.Ok);
            Assert.NotNull(data);
            Assert.Equal("error", data!.Status);
            Assert.True(data.Retryable);
            Assert.Null(data.VerdictId);
            Assert.Equal(i == 3 ? ErrorCodes.QaUnavailable : ErrorCodes.QaError, env.Error!.Code);
            Assert.StartsWith("[MCPBUS-QA] status=ERROR job=", data.ConclusionLine);
            Assert.Equal(i == 3 ? RunStates.QaUnavailable : RunStates.QaError, data.RunState);
        }

        Assert.Equal(3, errors);
        Assert.Empty(_store.Verdicts(_ws.Root, issueId));
        var run = _store.GetRun(runId)!;
        Assert.Equal(RunStates.QaUnavailable, run.State);
        Assert.Contains("QA_UNAVAILABLE", run.LastError);
        Assert.Contains(_store.RunEvents(runId), e => e.Kind == RunEventKinds.Alert);
        Assert.Contains(qaBus.Alerts.Recent(), a => a.Kind == RunEventKinds.Alert);

        // QA_UNAVAILABLE 不得放行关单，且写门禁评论。
        var rejected = (CloseTaskResultData)qaBus.CloseTask(_ws.Root, issueId, "强行关单").Data!;
        Assert.False(rejected.Closed);
        Assert.True(rejected.Rejected);
        var issue = _tasks.ShowTask(_ws.Root, issueId)!;
        Assert.Contains(issue.Comments ?? [], c => c.Text.Contains("[MCPBUS-GATE]"));

        // 人工重试后清空连续错误计数基线，可再容忍 2 次错误。
        var retried = qaBus.RetryRun(runId);
        Assert.True(retried.Ok);
        Assert.Equal(RunStates.Coding, ((RunDto)retried.Data!).State);
        var (env2, data2) = await qaBus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "重试后" });
        Assert.Equal(ErrorCodes.QaError, env2.Error!.Code);
        Assert.Equal(RunStates.QaError, data2!.RunState);
    }

    [Fact]
    public async Task Non_retryable_qa_error_returns_no_verdict_and_explains_reason()
    {
        using var bus = CreateBus(new FakeQaRunner(_ => new QaRunOutcome("error", "runner account missing", -1, "config") { Retryable = false }));
        var (_, issueId, runId) = ClaimTask(new StubQaRunner());

        var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "无配置" });

        Assert.False(env.Ok);
        Assert.Equal(ErrorCodes.QaError, env.Error!.Code);
        Assert.False(env.Error.Retryable);
        Assert.False(data!.Retryable);
        Assert.Null(data.VerdictId);
        Assert.Contains("runner account missing", data.ErrorMessage);
        Assert.Empty(_store.Verdicts(_ws.Root, issueId));
        Assert.Equal(RunStates.QaError, _store.GetRun(runId)!.State);
    }

    // ── retry_count → BLOCKED ─────────────────────────────────

    [Fact]
    public async Task Qa_failed_retry_count_reaches_limit_sets_BLOCKED_and_retry_resets_it()
    {
        _store.SetSetting(GateSettings.MaxRetriesKey, "3");
        var calls = 0;
        using var qaBus = CreateBus(new FakeQaRunner(_ =>
        {
            calls++;
            return new QaRunOutcome("failed", $"report: fail {calls}", 1, "tests failed");
        }));
        var (_, issueId, runId) = ClaimTask(new StubQaRunner());

        for (var i = 1; i <= 3; i++)
        {
            var (env, data) = await qaBus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = $"修复 {i}" });
            Assert.True(env.Ok);
            Assert.Equal("failed", data!.Status);
            Assert.Equal(i, data.RetryCount);
            Assert.Equal(RunStates.QaFailed, data.RunState);
            Assert.NotNull(data.VerdictId);
        }

        // 第 4 次：retry_count 已到上限 3 → BLOCKED，不再执行 QA，无新 verdict。
        var (blockedEnv, blockedData) = await qaBus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "第 4 次" });
        Assert.False(blockedEnv.Ok);
        Assert.Equal(ErrorCodes.RunBlocked, blockedEnv.Error!.Code);
        Assert.Equal(RunStates.Blocked, blockedData!.RunState);
        Assert.Equal(3, blockedData.RetryCount);
        Assert.Equal(3, calls);
        Assert.Equal(3, _store.Verdicts(_ws.Root, issueId).Count);
    }

    [Fact]
    public async Task Blocked_run_can_be_manually_retried_and_abandoned()
    {
        _store.SetSetting(GateSettings.MaxRetriesKey, "1");
        using var qaBus = CreateBus(new FakeQaRunner(_ => new QaRunOutcome("failed", "fail", 1, "fail")));
        var (_, issueId, runId) = ClaimTask(new StubQaRunner());

        await qaBus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "1" });
        var (env, _) = await qaBus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "2" });
        Assert.Equal(ErrorCodes.RunBlocked, env.Error!.Code);
        Assert.Single(_store.Verdicts(_ws.Root, issueId));

        var retried = qaBus.RetryRun(runId);
        Assert.True(retried.Ok);
        Assert.Equal(RunStates.Coding, ((RunDto)retried.Data!).State);
        Assert.Equal(0, ((RunDto)retried.Data!).RetryCount);

        var abandoned = qaBus.AbandonRun(runId, "人工放弃");
        Assert.True(abandoned.Ok);
        Assert.Equal(RunStates.Abandoned, ((RunDto)abandoned.Data!).State);
        Assert.False(qaBus.AbandonRun(runId).Ok);
    }

    // ── 工作区写锁 / 排队 / 超时 ───────────────────────────────

    [Fact]
    public async Task Different_workspaces_run_in_parallel_and_same_workspace_queues()
    {
        var ws2 = new TestWorkspace("parallel-ws2");
        try
        {
            var runner = new MultiBlockingQaRunner();
            using var bus = CreateBus(runner);
            var (_, _, _) = ClaimTask(runner);

            // ws2 另建一个任务并领取
            bus.AddWorkspace(ws2.Root);
            bus.CreateTask(ws2.Root, "ws2 任务", null, 2, "task", null, null);
            bus.GetNextTask(ws2.Root);

            var a = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "ws1-first" });
            await runner.EnteredCount.WaitForCountAsync(1, TimeSpan.FromSeconds(10));
            var b = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = ws2.Root, FeatureSummary = "ws2-first" });
            // 不同工作区不互相阻塞：第二个 QA 也应立即进入执行器。
            await runner.EnteredCount.WaitForCountAsync(2, TimeSpan.FromSeconds(3));

            // 同一工作区的第三个请求必须排队。
            var c = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "ws1-queued" });
            await Task.Delay(150);
            Assert.Equal(2, runner.Concurrent);
            Assert.False(c.IsCompleted);

            runner.Release.SetResult();
            Assert.True((await a).Envelope.Ok);
            Assert.True((await b).Envelope.Ok);
            Assert.True((await c).Envelope.Ok);
        }
        finally
        {
            ws2.Dispose();
        }
    }

    [Fact]
    public async Task Queued_qa_timeout_returns_QA_TIMEOUT_with_conclusion_line()
    {
        _store.SetSetting(GateSettings.QaQueueTimeoutOverridesKey, $"{_ws.Root}=1");
        var runner = new BlockingQaRunner();
        using var bus = CreateBus(runner);
        var (_, _, _) = ClaimTask(runner);

        var first = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "in flight" });
        await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "排队超时" });
        Assert.False(env.Ok);
        Assert.Equal(ErrorCodes.QaTimeout, env.Error!.Code);
        Assert.True(env.Error.Retryable);
        Assert.Equal(ErrorCodes.QaTimeout, data!.ErrorCode);
        Assert.StartsWith("[MCPBUS-QA] status=ERROR job=0 verdict=0", data.ConclusionLine);

        runner.Release.SetResult();
        Assert.True((await first).Envelope.Ok);
    }

    [Fact]
    public async Task Close_task_and_get_next_task_are_rejected_while_qa_holds_workspace_write_lock()
    {
        var runner = new BlockingQaRunner();
        using var bus = CreateBus(runner);
        var (_, issueId, _) = ClaimTask(runner);

        var qa = bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "in flight" });
        await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var close = bus.CloseTask(_ws.Root, issueId, "QA 期间关单");
        Assert.False(close.Ok);
        Assert.Equal(ErrorCodes.QaBusy, close.Error!.Code);
        var next = bus.GetNextTask(_ws.Root);
        Assert.False(next.Ok);
        Assert.Equal(ErrorCodes.QaBusy, next.Error!.Code);

        runner.Release.SetResult();
        Assert.True((await qa).Envelope.Ok);
    }

    // ── 结论行 / 拒绝评论 ─────────────────────────────────────

    [Fact]
    public void Close_task_rejection_writes_gate_comment()
    {
        using var bus = CreateBus(new StubQaRunner());
        var (_, issueId, _) = ClaimTask(new StubQaRunner());

        var rejected = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "未 QA 关单").Data!;
        Assert.True(rejected.Rejected);
        var comments = _tasks.ShowTask(_ws.Root, issueId)!.Comments ?? [];
        Assert.Contains(comments, c => c.Text.StartsWith("[MCPBUS-GATE]") && c.Text.Contains("delegate_testing"));
    }

    [Fact]
    public void Delegate_testing_via_mcp_starts_with_machine_readable_conclusion_line()
    {
        using var bus = CreateBus(new StubQaRunner());
        var protocol = new McpProtocol(bus);
        bus.AddWorkspace(_ws.Root);
        bus.CreateTask(_ws.Root, "结论行任务", null, 1, "task", null, null);
        bus.GetNextTask(_ws.Root);

        JsonNode? Call(object arguments) => protocol.Handle(JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "delegate_testing", arguments }
        })).RootElement);

        var result = Call(new { workspacePath = _ws.Root, featureSummary = "结论行" });
        var text = result!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        var lines = text.Split('\n', 2);
        Assert.StartsWith("[MCPBUS-QA] status=PASSED job=", lines[0]);
        Assert.Contains(" verdict=", lines[0]);
        using var json = JsonDocument.Parse(lines[1]);
        Assert.Equal("passed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(lines[0], json.RootElement.GetProperty("conclusionLine").GetString());
    }

    // ── HTTP / SSE / 重启清理 ─────────────────────────────────

    [Fact]
    public async Task Http_retry_abandon_and_alerts_endpoints_work()
    {
        await using var host = await TestHost.StartAsync();
        using var client = host.Client();
        await host.PostJsonAsync("/api/workspaces", new { path = host.WorkDir });
        var created = await host.PostJsonAsync("/api/issues/create", new { workspacePath = host.WorkDir, title = "HTTP 重试任务", priority = 1 });
        var issueId = created.RootElement.GetProperty("data").GetProperty("issue").GetProperty("id").GetString()!;
        var next = await host.PostJsonAsync("/api/issues/next", new { workspacePath = host.WorkDir });
        var runId = next.RootElement.GetProperty("data").GetProperty("runId").GetString()!.Split(':')[1];

        // 模拟 Server 重启中断
        var interrupted = host.Host.Store.InterruptRunningOnStartup();
        Assert.Single(interrupted);

        var retried = await host.PostJsonAsync($"/api/runs/{runId}/retry", new { });
        Assert.Equal("CODING", retried.RootElement.GetProperty("data").GetProperty("state").GetString());

        host.Host.Bus.Alerts.Publish(RunEventKinds.Alert, new { kind = "qa_unavailable", issueId });
        var alerts = await host.GetJsonAsync("/api/alerts", client);
        Assert.True(alerts.RootElement.GetArrayLength() >= 1);


        var abandoned = await host.PostJsonAsync($"/api/runs/{runId}/abandon", new { reason = "手动放弃" });
        Assert.Equal("ABANDONED", abandoned.RootElement.GetProperty("data").GetProperty("state").GetString());

        // QA_UNAVAILABLE 之后自动推进认领被门禁拒绝
        var rejected = await host.PostJsonAsync("/api/issues/close", new { workspacePath = host.WorkDir, issueId, summary = "强行关单" });
        Assert.True(rejected.RootElement.GetProperty("data").GetProperty("rejected").GetBoolean());
    }

    [Fact]
    public void QaProcessCleanup_kills_orphan_process_tree_and_marks_job_error()
    {
        var dbPath = Path.Combine(_ws.DataDir, "orphan.db");
        long runId;
        long jobId;
        int pid;
        using (var store = new McpBusStore(dbPath))
        {
            Write(_ws.Root, "src/app.cs", "class App {}");
            var run = store.CreateRun(_ws.Root, "orphan-issue");
            store.TransitionRun(run.Id, RunStates.Coding);
            store.TransitionRun(run.Id, RunStates.QaRunning);
            var job = store.CreateQaJob(_ws.Root, "orphan-issue", "orphan-job-1", run.Id);
            runId = run.Id;
            jobId = job.Id;
            var child = StartSleepProcess();
            pid = child.Id;
            store.SetQaJobPid(job.JobId, pid);
            Assert.Single(store.UnfinishedQaJobs());
        }

        Assert.True(TryAlive(pid), "测试子进程应在重启前仍存活");
        using (var store = new McpBusStore(dbPath))
        {
            var killed = QaProcessCleanup.KillOrphans(store);
            Assert.Equal(1, killed);
            var job = store.GetQaJob(jobId)!;
            Assert.Equal("error", job.Status);
            Assert.Contains("[QA_ORPHAN_KILLED]", job.Report);
            Assert.Empty(store.UnfinishedQaJobs());

            var interrupted = store.InterruptRunningOnStartup();
            Assert.Single(interrupted);
            Assert.Equal(RunStates.Interrupted, store.GetRun(runId)!.State);
        }
        Assert.False(TryAlive(pid), "残留执行器进程树应已被杀掉");
    }

    private static Process StartSleepProcess()
    {
        var psi = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "sleep",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (OperatingSystem.IsWindows())
        {
            psi.Arguments = "/c ping -n 60 127.0.0.1 >nul";
        }
        else
        {
            psi.ArgumentList.Add("60");
        }
        return Process.Start(psi)!;
    }

    private static bool TryAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>可同时放行多个工作区首个 QA、其余阻塞的执行器。</summary>
    private sealed class MultiBlockingQaRunner : IQaRunner
    {
        private int _entered;
        private int _concurrent;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CountSignal EnteredCount { get; } = new();
        public int Concurrent => Volatile.Read(ref _concurrent);
        public string Name => "multi-blocking";

        public async Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken)
        {
            var n = Interlocked.Increment(ref _entered);
            Interlocked.Increment(ref _concurrent);
            EnteredCount.Set(n);
            try
            {
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new QaRunOutcome("passed", "ok", 0, "ok");
            }
            finally
            {
                Interlocked.Decrement(ref _concurrent);
            }
        }
    }

    private sealed class CountSignal
    {
        private readonly TaskCompletionSource[] _waiters = Enumerable.Range(1, 10)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        public void Set(int count)
        {
            if (count >= 1 && count <= _waiters.Length) _waiters[count - 1].TrySetResult();
        }

        public async Task WaitForCountAsync(int count, TimeSpan timeout)
        {
            if (count < 1 || count > _waiters.Length) throw new ArgumentOutOfRangeException(nameof(count));
            await _waiters[count - 1].Task.WaitAsync(timeout).ConfigureAwait(false);
        }
    }
}
