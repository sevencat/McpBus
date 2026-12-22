using System.Collections.Concurrent;
using BeadSharp.Core;
using BeadSharp.Core.Model;
using BeadSharp.Core.Storage;
using BeadSharp.Core.Support;
using BeadSharp.Server;

namespace McpBus.Issues;

/// <summary>
/// 基于内嵌 BeadSharp Core 的任务服务（设计 §8.4）：每个工作区按 cwd 向上解析
/// <c>.bdsharp/config.yaml</c>；本地模式开 <c>&lt;root&gt;/.bdsharp/bdsharp.db</c>，
/// server 模式走内嵌 <see cref="ProjectRegistry"/> 的共享 <c>bds.db</c> + <c>project</c> 列隔离，
/// 同一份数据同时供 <c>/beads</c> 兼容端点使用，不发 HTTP、不起子进程、不读写 <c>.beads/</c>。
/// </summary>
public sealed class FileTaskService : ITaskService
{
    private readonly ProjectRegistry? _registry;
    private readonly WorkspacePathResolver _resolver;
    private readonly ConcurrentDictionary<string, WorkspacePathResolution> _resolutions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, BeadService> _services = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="registry">内嵌 bds-server 的项目注册表；传入后 server 模式与 /beads 端点共享同一 IStore。</param>
    public FileTaskService(ProjectRegistry? registry = null)
    {
        _registry = registry;
        _resolver = new WorkspacePathResolver(registry?.Root);
    }

    public TaskWorkspace Resolve(string workspacePath, bool createIfMissing = true)
    {
        var resolution = GetResolution(workspacePath, createIfMissing);
        return new TaskWorkspace(resolution.Root, resolution.BeadsDir, resolution.DatabasePath,
            resolution.Prefix, resolution.ToWorkspace().ProjectName);
    }

    public TaskClaimResult GetNextTask(string workspacePath, string? actor = null)
    {
        var service = GetService(workspacePath, actor);
        lock (LockFor(workspacePath))
        {
            var ready = service.Ready(50);
            var next = ready.FirstOrDefault(IsActionable);
            if (next is not null)
            {
                var claimed = service.Claim(next.Id);
                return new TaskClaimResult(claimed, Array.Empty<Issue>());
            }

            var blocked = service.Blocked(20).Where(i => IsActionable(i)).ToList();
            return new TaskClaimResult(null, blocked);
        }
    }

    public IReadOnlyList<Issue> ReadyTasks(string workspacePath, int limit = 20)
    {
        var service = GetService(workspacePath, null);
        lock (LockFor(workspacePath))
        {
            return [.. service.Ready(Math.Clamp(limit, 1, 100)).Where(IsActionable)];
        }
    }

    public Issue? ShowTask(string workspacePath, string issueId)
    {
        var service = GetService(workspacePath, null);
        lock (LockFor(workspacePath))
        {
            var query = IssueQuery.ById(issueId);
            query.IncludeComments = true;
            var list = service.Store.QueryIssues(query);
            return list.Count > 0 ? list[0] : null;
        }
    }

    public TaskCloseResult CloseTask(string workspacePath, string issueId, string summary, string? actor = null)
    {
        var service = GetService(workspacePath, actor);
        lock (LockFor(workspacePath))
        {
            var issue = service.Store.GetIssue(issueId)
                ?? throw new BeadException($"issue '{issueId}' not found", 1, "not_found");
            var closed = service.Close([issueId], summary)[0];
            return new TaskCloseResult(true, false, summary, closed.Id);
        }
    }

    public Issue CreateTask(string workspacePath, CreateTaskInput input, string? actor = null)
    {
        var service = GetService(workspacePath, actor);
        lock (LockFor(workspacePath))
        {
            var issue = service.Create(new CreateRequest
            {
                Title = input.Title,
                Description = input.Description,
                Priority = input.Priority,
                Type = input.Type,
                Parent = input.ParentId,
                Deps = input.DependsOn?.ToList() ?? new List<string>()
            });
            return service.Store.GetIssue(issue.Id) ?? issue;
        }
    }

    public void AddComment(string workspacePath, string issueId, string text, string? actor = null)
    {
        var service = GetService(workspacePath, actor);
        lock (LockFor(workspacePath))
        {
            service.AddComment(issueId, text);
        }
    }

    public TaskStats GetStats(string workspacePath)
    {
        var service = GetService(workspacePath, null);
        lock (LockFor(workspacePath))
        {
            var summary = service.Stats().Summary;
            return new TaskStats(summary.TotalIssues, summary.OpenIssues, summary.InProgressIssues, summary.BlockedIssues,
                summary.ClosedIssues, summary.ReadyIssues);
        }
    }

    public Issue? GetActiveIssue(string workspacePath)
    {
        var service = GetService(workspacePath, null);
        lock (LockFor(workspacePath))
        {
            var inProgress = service.Store.QueryIssues(new IssueQuery
            {
                Statuses = [Statuses.InProgress],
                Sort = "updated",
                Limit = 1,
                All = true
            });
            return inProgress.FirstOrDefault();
        }
    }

    private BeadService GetService(string workspacePath, string? actor)
    {
        var resolution = GetResolution(workspacePath, createIfMissing: true);
        var key = StoreKey(resolution);
        var name = string.IsNullOrWhiteSpace(actor) ? "mcpbus" : actor.Trim();
        return _services.AddOrUpdate(key,
            _ => CreateBeadService(resolution, name),
            (_, existing) => existing.Actor == name ? existing : CreateBeadService(resolution, name));
    }

    /// <summary>Workspaces already created/opened in this process (for diagnostics).</summary>
    public IReadOnlyCollection<string> KnownWorkspaces => _resolutions.Keys.ToList();

    private BeadService CreateBeadService(WorkspacePathResolution resolution, string actor)
    {
        var store = OpenStore(resolution);
        return new BeadService(store, resolution.ToWorkspace(), actor);
    }

    private IStore OpenStore(WorkspacePathResolution resolution)
    {
        if (resolution.IsShared && _registry is not null)
        {
            var project = _registry.ResolveProject(resolution.Project);
            return _registry.GetStore(project);
        }
        return resolution.OpenStore();
    }

    private WorkspacePathResolution GetResolution(string workspacePath, bool createIfMissing)
    {
        var full = Path.GetFullPath(workspacePath);
        if (_resolutions.TryGetValue(full, out var known)) return known;
        var resolution = _resolver.Resolve(full, createIfMissing);
        return _resolutions.GetOrAdd(full, resolution);
    }

    private static string StoreKey(WorkspacePathResolution resolution) =>
        resolution.DatabasePath + "\0" + resolution.Project;

    private object LockFor(string workspacePath) =>
        _locks.GetOrAdd(StoreKey(GetResolution(workspacePath, createIfMissing: true)), _ => new object());

    private static bool IsActionable(Issue issue) =>
        !Statuses.IsClosed(issue.Status) && issue.IssueType != "milestone";
}
