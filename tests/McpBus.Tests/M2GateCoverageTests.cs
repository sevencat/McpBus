using System.Diagnostics;
using System.Text.Json;
using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>M2 门禁与状态机补强（设计 §6.1 / §6.2 / §6.4）：
/// 非法迁移全矩阵、git 指纹模式端到端关单门禁、真实重启恢复 INTERRUPTED 与残留执行器清理。</summary>
public sealed class M2GateCoverageTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly string _dbPath;

    public M2GateCoverageTests() => _dbPath = Path.Combine(_ws.DataDir, "mcpbus.db");

    public void Dispose() => _ws.Dispose();

    private static readonly string[] AllStates =
    [
        RunStates.Claimed, RunStates.Coding, RunStates.QaRunning, RunStates.QaPassed,
        RunStates.QaFailed, RunStates.QaError, RunStates.QaUnavailable, RunStates.Blocked,
        RunStates.Interrupted, RunStates.Closed, RunStates.Abandoned
    ];

    [Fact]
    public void All_illegal_transitions_are_rejected_by_store_without_run_event()
    {
        using var store = new McpBusStore(_dbPath);
        var legalCount = 0;
        var illegalCount = 0;

        foreach (var from in AllStates)
        {
            foreach (var to in AllStates)
            {
                var legal = McpBusStore.IsLegalTransition(from, to);
                var run = store.CreateRun(_ws.Root, $"issue-{from}-{to}", $"conv-{from}-{to}");
                DriveToState(store, run.Id, from);
                var before = store.RunEvents(run.Id).Count;

                if (legal)
                {
                    legalCount++;
                    var moved = store.TransitionRun(run.Id, to, RunEventKinds.StateChange);
                    Assert.Equal(to, moved.State);
                    Assert.Equal(before + 1, store.RunEvents(run.Id).Count);
                }
                else
                {
                    illegalCount++;
                    Assert.Throws<InvalidOperationException>(() =>
                        store.TransitionRun(run.Id, to, RunEventKinds.StateChange));
                    Assert.Equal(before, store.RunEvents(run.Id).Count);
                }
            }
        }

        Assert.True(legalCount > 15);
        Assert.True(illegalCount > 80);
    }

    [Fact]
    public async Task Git_fingerprint_mode_enforces_gate_on_close_and_violation_during_qa()
    {
        RunGit(_ws.Root, "init");
        RunGit(_ws.Root, "config user.email test@example.com");
        RunGit(_ws.Root, "config user.name test");
        Write(_ws.Root, "src/app.cs", "class App {}");
        RunGit(_ws.Root, "add .");
        RunGit(_ws.Root, "commit -m init");

        using var store = new McpBusStore(_dbPath);
        store.SetSetting(GateSettings.FingerprintModeKey, CodeFingerprint.ModeGit);
        Assert.Equal(CodeFingerprint.ModeGit, GateSettings.Load(store).FingerprintMode);

        var bus = new BusService(new FileTaskService(), store,
            new FakeQaRunner(_ => new QaRunOutcome("passed", "report: ok", 0, "passed")),
            _ws.DataDir, allowUnregistered: true);
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var created = bus.CreateTask(_ws.Root, "git 模式门禁", null, 2, "task", null, null);
        var issueId = ((CreateTaskResultData)created.Data!).Issue.Id;
        Assert.True(bus.GetNextTask(_ws.Root, "conv-1").Ok);

        var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs
        {
            WorkspacePath = _ws.Root, FeatureSummary = "git 模式"
        });
        Assert.True(env.Ok);
        Assert.Equal(RunStates.QaPassed, data!.RunState);
        var verdictsBefore = store.Verdicts(_ws.Root, issueId).Count;
        Assert.Equal(1, verdictsBefore);

        // QA 通过后修改业务代码 → git diff 指纹变化，关单被拒
        Write(_ws.Root, "src/app.cs", "class App { after qa }");
        var rejected = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "想关单").Data!;
        Assert.False(rejected.Closed);
        Assert.True(rejected.Rejected);
        Assert.Equal(RunStates.Coding, store.GetLatestRunForIssue(_ws.Root, issueId)!.State);

        // 重新 QA 期间再越界修改 → QA_VIOLATION，无 verdict
        var violatingRunner = new FakeQaRunner(req =>
        {
            Write(req.WorkspacePath, "src/app.cs", "class App { hacked during qa }");
            return new QaRunOutcome("passed", "report: ok", 0, "passed");
        });
        var bus2 = new BusService(new FileTaskService(), store, violatingRunner,
            _ws.DataDir, allowUnregistered: true);
        var (violationEnv, violationData) = await bus2.DelegateTestingAsync(new DelegateTestingArgs
        {
            WorkspacePath = _ws.Root, FeatureSummary = "越界"
        });
        Assert.False(violationEnv.Ok);
        Assert.Equal(ErrorCodes.QaViolation, violationEnv.Error!.Code);
        Assert.True(violationData!.Violation);
        Assert.Equal(verdictsBefore, store.Verdicts(_ws.Root, issueId).Count);
    }

    [Fact]
    public void Startup_recovery_interrupts_open_runs_and_marks_orphan_qa_jobs_error()
    {
        using var orphan = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 >nul")
        {
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("无法启动残留执行器模拟进程");

        using (var store = new McpBusStore(_dbPath))
        {
            var run = store.CreateRun(_ws.Root, "restart-issue", "conv-1");
            store.TransitionRun(run.Id, RunStates.QaRunning, RunEventKinds.QaStarted);
            store.CreateQaJob(_ws.Root, "restart-issue", "job-restart-1", run.Id);
            store.SetQaJobPid("job-restart-1", orphan.Id);
        }

        // 模拟进程重启：重新打开同一 SQLite 并执行恢复流程
        using var reopened = new McpBusStore(_dbPath);
        Assert.Equal(1, QaProcessCleanup.KillOrphans(reopened));
        Assert.Empty(reopened.UnfinishedQaJobs());
        var interrupted = reopened.InterruptRunningOnStartup();

        Assert.Single(interrupted);
        Assert.Equal(RunStates.Interrupted, interrupted[0].State);
        Assert.Contains(reopened.RunEvents(interrupted[0].Id), e => e.Kind == "interrupted");
        Assert.Empty(reopened.InterruptRunningOnStartup());
    }

    private static void DriveToState(McpBusStore store, long runId, string target)
    {
        if (target == RunStates.Claimed) return;
        var visited = new HashSet<string>(StringComparer.Ordinal) { RunStates.Claimed };
        var queue = new Queue<List<string>>();
        queue.Enqueue([RunStates.Claimed]);
        while (queue.Count > 0)
        {
            var path = queue.Dequeue();
            var last = path[^1];
            if (last == target)
            {
                foreach (var step in path.Skip(1)) store.TransitionRun(runId, step, RunEventKinds.StateChange);
                return;
            }
            foreach (var next in AllStates)
            {
                if (!McpBusStore.IsLegalTransition(last, next) || !visited.Add(next)) continue;
                queue.Enqueue([.. path, next]);
            }
        }
        throw new InvalidOperationException($"无法从 CLAIMED 合法到达 {target}");
    }

    private static void Write(string root, string rel, string content)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void RunGit(string root, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 git");
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {args} 失败: {stdout} {stderr}");
    }
}
