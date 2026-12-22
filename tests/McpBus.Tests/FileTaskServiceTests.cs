using McpBus.Issues;
using Xunit;

namespace McpBus.Tests;

/// <summary>内嵌 BeadSharp Core 的本地任务服务：领任务、建任务、注释、统计、关单（不经门禁的底层行为）。</summary>
public sealed class FileTaskServiceTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly FileTaskService _tasks = new();

    public void Dispose() => _ws.Dispose();

    [Fact]
    public void Resolve_creates_bdsharp_workspace()
    {
        var workspace = _tasks.Resolve(_ws.Root, createIfMissing: true);

        Assert.Equal(Path.GetFullPath(_ws.Root).TrimEnd(Path.DirectorySeparatorChar), workspace.RootPath.TrimEnd(Path.DirectorySeparatorChar));
        Assert.True(Directory.Exists(workspace.BeadsDir));
        Assert.Equal(".bdsharp", Path.GetFileName(workspace.BeadsDir.TrimEnd(Path.DirectorySeparatorChar)));
        Assert.NotEmpty(workspace.Prefix);
    }

    [Fact]
    public void GetNextTask_claims_highest_priority_ready_issue()
    {
        _tasks.Resolve(_ws.Root);
        var low = _tasks.CreateTask(_ws.Root, new CreateTaskInput("低优先级任务", null, 3, "task", null, null));
        var high = _tasks.CreateTask(_ws.Root, new CreateTaskInput("高优先级任务", null, 1, "task", null, null));

        var claim = _tasks.GetNextTask(_ws.Root);

        Assert.NotNull(claim.Issue);
        Assert.Equal(high.Id, claim.Issue!.Id);
        Assert.Equal("in_progress", claim.Issue.Status);
        Assert.Empty(claim.Blocked);
        Assert.NotEqual(low.Id, claim.Issue.Id);
    }

    [Fact]
    public void GetNextTask_returns_null_with_blocked_when_only_blocked_remaining()
    {
        _tasks.Resolve(_ws.Root);
        var dep = _tasks.CreateTask(_ws.Root, new CreateTaskInput("前置任务", null, 2, "task", null, null));
        var blocked = _tasks.CreateTask(_ws.Root, new CreateTaskInput("依赖任务", null, 2, "task", null, [dep.Id]));

        // 先把前置任务领走（in_progress），依赖任务仍被阻塞，不应被领取。
        var first = _tasks.GetNextTask(_ws.Root);
        Assert.NotNull(first.Issue);
        Assert.Equal(dep.Id, first.Issue!.Id);

        var claim = _tasks.GetNextTask(_ws.Root);
        Assert.Null(claim.Issue);
        Assert.Contains(claim.Blocked, i => i.Id == blocked.Id);
    }

    [Fact]
    public void CreateTask_adds_comment_and_stats_reflect_state()
    {
        _tasks.Resolve(_ws.Root);
        var issue = _tasks.CreateTask(_ws.Root, new CreateTaskInput("写测试", "描述", 2, "task", null, null));
        _tasks.AddComment(_ws.Root, issue.Id, "QA 结论：通过");
        var shown = _tasks.ShowTask(_ws.Root, issue.Id);

        Assert.NotNull(shown);
        Assert.Equal("写测试", shown!.Title);
        Assert.Contains(shown.Comments ?? new(), c => c.Text.Contains("QA 结论"));

        var stats = _tasks.GetStats(_ws.Root);
        Assert.Equal(1, stats.Total);
        Assert.Equal(1, stats.Ready);
        Assert.Equal(0, stats.Closed);
    }

    [Fact]
    public void CloseTask_marks_issue_closed_and_records_reason()
    {
        _tasks.Resolve(_ws.Root);
        var issue = _tasks.CreateTask(_ws.Root, new CreateTaskInput("待关闭", null, 2, "task", null, null));

        var result = _tasks.CloseTask(_ws.Root, issue.Id, "完成内容与验证结果", actor: "tester");
        var shown = _tasks.ShowTask(_ws.Root, issue.Id);

        Assert.True(result.Closed);
        Assert.False(result.Rejected);
        Assert.Equal(issue.Id, result.IssueId);
        Assert.NotNull(shown);
        Assert.Equal("closed", shown!.Status);
        Assert.Equal("完成内容与验证结果", shown.CloseReason);
    }

    [Fact]
    public void GetActiveIssue_returns_in_progress_issue_only()
    {
        _tasks.Resolve(_ws.Root);
        _tasks.CreateTask(_ws.Root, new CreateTaskInput("还没领的任务", null, 2, "task", null, null));
        Assert.Null(_tasks.GetActiveIssue(_ws.Root));

        var claim = _tasks.GetNextTask(_ws.Root);
        var active = _tasks.GetActiveIssue(_ws.Root);

        Assert.NotNull(active);
        Assert.Equal(claim.Issue!.Id, active!.Id);
        Assert.Equal("in_progress", active.Status);
    }

    [Fact]
    public void ShowTask_unknown_id_returns_null()
    {
        _tasks.Resolve(_ws.Root);
        Assert.Null(_tasks.ShowTask(_ws.Root, "no-such-id"));
    }
}
