using BeadSharp.Core.Model;

namespace McpBus.Issues;

/// <summary>
/// 调度层对任务库的唯一入口（设计 §8.4）：直接调内嵌 BeadSharp Core，不走 HTTP、不起子进程。
/// 所有方法均对同一工作区串行化（避免与任务库内部事务交叉）。
/// </summary>
public interface ITaskService
{
    /// <summary>解析工作区（按 cwd 向上找 <c>.bdsharp/</c>，找不到时按规则创建）。</summary>
    TaskWorkspace Resolve(string workspacePath, bool createIfMissing = true);

    TaskClaimResult GetNextTask(string workspacePath, string? actor = null);

    /// <summary>只读获取 ready 列表（不认领），供自动推进 suggest 模式提示使用。</summary>
    IReadOnlyList<Issue> ReadyTasks(string workspacePath, int limit = 20);

    Issue? ShowTask(string workspacePath, string issueId);

    TaskCloseResult CloseTask(string workspacePath, string issueId, string summary, string? actor = null);

    Issue CreateTask(string workspacePath, CreateTaskInput input, string? actor = null);

    void AddComment(string workspacePath, string issueId, string text, string? actor = null);

    TaskStats GetStats(string workspacePath);

    /// <summary>当前工作区里"正在进行/最近被领取"的 issue，供宽松版 delegate_testing 绑定。</summary>
    Issue? GetActiveIssue(string workspacePath);
}

public sealed record TaskWorkspace(string RootPath, string BeadsDir, string DatabasePath, string Prefix, string ProjectName);

public sealed record TaskClaimResult(Issue? Issue, IReadOnlyList<Issue> Blocked);

public sealed record TaskCloseResult(bool Closed, bool Rejected, string Reason, string? IssueId = null);

public sealed record CreateTaskInput(string Title, string? Description, int? Priority, string? Type, string? ParentId,
    IReadOnlyList<string>? DependsOn);

public sealed record TaskStats(int Total, int Open, int InProgress, int Blocked, int Closed, int Ready);
