using System.Text.Json;
using BeadSharp.Core.Json;
using BeadSharp.Core.Model;
using BeadSharp.Core.Storage;
using BeadSharp.Core.Storage.Remote;
using BeadSharp.Core.Storage.Sqlite;
using BeadSharp.Core.Support;

namespace BeadSharp.Core;

public static class StoreFactory
{
    /// <summary>Opens the store described by the workspace: remote HTTP or embedded SQLite.</summary>
    public static IStore Open(Workspace workspace)
    {
        if (workspace.IsRemote)
        {
            return new RemoteStore(workspace.ServerUrl!, workspace.ProjectName, workspace.ApiKey,
                workspace.UserName, workspace.Password);
        }

        // EnsureSchema probes the file through the connection it already has, so opening a second
        // one here (as a separate Probe call) only cost a file open per command.
        var store = new SqliteStore(workspace.DatabasePath);
        store.EnsureSchema();
        return store;
    }
}

/// <summary>All beads behaviour lives here; the CLI and the HTTP server are thin shells.</summary>
public sealed class BeadService
{
    private readonly IStore _store;
    private readonly Workspace _workspace;

    public BeadService(IStore store, Workspace workspace, string actor)
    {
        _store = store;
        _workspace = workspace;
        Actor = actor;
    }

    public IStore Store => _store;

    public Workspace Workspace => _workspace;

    public string Actor { get; }

    /// <summary>
    /// Resolved on first use rather than in the constructor: over HTTP every constructor read was a
    /// round trip (and a 210k-iteration password check on the server), so `bds list` used to pay for
    /// metadata it never looked at.
    /// </summary>
    public string Prefix
    {
        get => _prefix ??= ResolvePrefix();
        set => _prefix = value;
    }

    private string? _prefix;

    private string ResolvePrefix()
    {
        var prefix = _store.GetMeta("prefix");
        if (string.IsNullOrWhiteSpace(prefix))
        {
            prefix = _workspace.Prefix;
            _store.SetMeta("prefix", prefix!);
        }
        return prefix!;
    }

    /// <summary>Writes the <c>created_at</c> marker bd keeps on the workspace, once, on first write.</summary>
    private void EnsureFileMetadata()
    {
        if (_fileMetadata) return;
        _fileMetadata = true;
        if (string.IsNullOrWhiteSpace(_store.GetMeta("created_at"))) _store.SetMeta("created_at", BeadTime.NowString());
    }

    private bool _fileMetadata;

    private static string Now => BeadTime.NowString();

    private static BeadException NotFound(string id) => new($"issue not found: {id}", 1, "not_found");

    // ------------------------------------------------------------------
    // create / update / close
    // ------------------------------------------------------------------

    public Issue Create(CreateRequest req)
    {
        var title = (req.Title ?? "").Trim();
        if (title.Length == 0) throw new BeadException("title is required", 2, "invalid");
        if (req.Priority is { } p && (p < 0 || p > 4)) throw new BeadException("priority must be between 0 and 4", 2, "invalid");

        EnsureFileMetadata();
        var now = Now;
        var status = Statuses.Normalize(req.Status);
        var type = IssueTypes.Normalize(req.Type);

        string id;
        Issue? parent = null;
        if (!string.IsNullOrWhiteSpace(req.Id))
        {
            id = req.Id.Trim();
            if (_store.IssueExists(id)) throw new BeadException($"issue already exists: {id}", 1, "conflict");
        }
        else if (!string.IsNullOrWhiteSpace(req.Parent))
        {
            parent = RequireIssue(req.Parent!.Trim());
            id = NextChildId(parent.Id);
        }
        else
        {
            id = BeadsIds.NewTopLevel(Prefix, _store.IssueExists);
        }

        var issue = new Issue
        {
            Id = id,
            Title = title,
            Description = req.Description ?? "",
            Design = req.Design ?? "",
            AcceptanceCriteria = req.Acceptance ?? "",
            Notes = req.Notes ?? "",
            SpecId = req.SpecId ?? "",
            Status = status,
            Priority = req.Priority ?? 2,
            IssueType = type,
            Assignee = (req.Assignee ?? "").Trim(),
            Owner = req.Owner ?? "",
            EstimatedMinutes = req.Estimate,
            CreatedAt = now,
            CreatedBy = Actor,
            UpdatedAt = now,
            DueAt = BeadTime.NormalizeDateOrNull(req.Due),
            DeferUntil = BeadTime.NormalizeDateOrNull(req.DeferUntil),
            ExternalRef = req.ExternalRef ?? "",
            Metadata = ParseMetadataArgument(req.Metadata),
            Ephemeral = req.Ephemeral
        };

        if (status == Statuses.InProgress) issue.StartedAt = now;
        if (Statuses.IsClosed(status))
        {
            issue.ClosedAt = now;
            issue.CloseReason = "Closed";
        }

        if (req.DryRun) return issue;

        var labels = req.Labels
            .SelectMany(SplitList)
            .Where(l => l.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (labels.Count == 0 && parent is not null && !req.NoInheritLabels)
        {
            labels = _store.GetLabels(parent.Id);
        }

        _store.BeginTransaction();
        try
        {
            _store.InsertIssue(issue);
            if (labels.Count > 0) _store.SetLabels(issue.Id, labels);
            if (parent is not null)
            {
                _store.InsertDependency(new Dependency
                {
                    IssueId = issue.Id,
                    DependsOnId = parent.Id,
                    Type = DepTypes.ParentChild,
                    CreatedAt = now,
                    CreatedBy = Actor
                });
            }
            AddCreateDependencies(issue, req.Deps);
            Record(issue, "create", ["title", "status", "priority", "issue_type"], now);
            _store.CommitTransaction();
        }
        catch
        {
            _store.RollbackTransaction();
            throw;
        }

        return RequireIssue(issue.Id);
    }

    public List<Issue> Update(IEnumerable<string> ids, UpdateRequest req)
    {
        var updated = new List<Issue>();
        var idList = ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToList();
        if (idList.Count == 0) throw new BeadException("no issue ids given", 2, "invalid");

        foreach (var id in idList)
        {
            var issue = RequireIssue(id);
            var now = Now;
            var fields = new List<string>();

            if (req.Title is not null) { issue.Title = req.Title.Trim(); fields.Add("title"); }
            if (req.Description is not null) { issue.Description = req.Description; fields.Add("description"); }
            if (req.Design is not null) { issue.Design = req.Design; fields.Add("design"); }
            if (req.Acceptance is not null) { issue.AcceptanceCriteria = req.Acceptance; fields.Add("acceptance"); }
            if (req.Notes is not null) { issue.Notes = req.Notes; fields.Add("notes"); }
            if (req.AppendNotes is not null)
            {
                issue.Notes = string.IsNullOrEmpty(issue.Notes) ? req.AppendNotes : issue.Notes + "\n" + req.AppendNotes;
                fields.Add("notes");
            }
            if (req.Priority is { } priority)
            {
                if (priority is < 0 or > 4) throw new BeadException("priority must be between 0 and 4", 2, "invalid");
                issue.Priority = priority;
                fields.Add("priority");
            }
            if (req.Type is not null) { issue.IssueType = IssueTypes.Normalize(req.Type); fields.Add("issue_type"); }
            if (req.Estimate is { } estimate) { issue.EstimatedMinutes = estimate; fields.Add("estimate"); }
            if (req.ExternalRef is not null) { issue.ExternalRef = req.ExternalRef; fields.Add("external_ref"); }
            if (req.SpecId is not null) { issue.SpecId = req.SpecId; fields.Add("spec_id"); }
            if (req.Owner is not null) { issue.Owner = req.Owner; fields.Add("owner"); }
            if (req.Metadata is not null) { issue.Metadata = ParseMetadataArgument(req.Metadata); fields.Add("metadata"); }
            if (req.SetPinned is { } pinned) { issue.Pinned = pinned; fields.Add("pinned"); }
            if (req.Due is not null) { issue.DueAt = BeadTime.NormalizeDateOrNull(req.Due); fields.Add("due_at"); }
            if (req.DeferUntil is not null) { issue.DeferUntil = BeadTime.NormalizeDateOrNull(req.DeferUntil); fields.Add("defer_until"); }
            if (req.Assignee is not null) { issue.Assignee = req.Assignee.Trim(); fields.Add("assignee"); }

            var targetStatus = req.Status is null ? issue.Status : Statuses.Normalize(req.Status);
            if (req.Claim)
            {
                issue.Assignee = Actor;
                targetStatus = Statuses.InProgress;
                fields.Add("claim");
            }
            if (req.Unclaim)
            {
                issue.Assignee = "";
                if (targetStatus == Statuses.InProgress) targetStatus = Statuses.Open;
                fields.Add("unclaim");
            }

            if (targetStatus != issue.Status)
            {
                ApplyStatusTransition(issue, targetStatus, req.CloseReason, now, fields);
            }

            if (req.AddLabels.Count > 0)
            {
                var existing = _store.GetLabels(issue.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var label in req.AddLabels.SelectMany(SplitList))
                {
                    if (label.Length == 0 || existing.Contains(label)) continue;
                    _store.AddLabel(issue.Id, label);
                    existing.Add(label);
                }
                fields.Add("labels");
            }

            if (req.RemoveLabels.Count > 0)
            {
                foreach (var label in req.RemoveLabels.SelectMany(SplitList))
                {
                    _store.RemoveLabel(issue.Id, label);
                }
                fields.Add("labels");
            }

            if (req.Parent is not null)
            {
                foreach (var dep in _store.QueryDependencies(issueId: issue.Id, type: DepTypes.ParentChild))
                {
                    _store.RemoveDependency(issue.Id, dep.DependsOnId, DepTypes.ParentChild);
                }
                if (req.Parent.Length > 0)
                {
                    AddDependency(issue.Id, req.Parent, DepTypes.ParentChild, checkCycle: false);
                }
                fields.Add("parent");
            }

            issue.UpdatedAt = now;
            _store.UpdateIssue(issue);
            Record(issue, "update", fields, now);
            updated.Add(RequireIssue(issue.Id));
        }

        return updated;
    }

    public List<Issue> Close(IEnumerable<string> ids, string? reason)
    {
        var closed = new List<Issue>();
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()))
        {
            var issue = RequireIssue(id);
            if (Statuses.IsClosed(issue.Status))
            {
                closed.Add(issue);
                continue;
            }

            var now = Now;
            var fields = new List<string> { "status" };
            ApplyStatusTransition(issue, Statuses.Closed, reason, now, fields);
            issue.ClosedBySession = Actor;
            issue.UpdatedAt = now;
            _store.UpdateIssue(issue);
            Record(issue, "close", fields, now);
            closed.Add(RequireIssue(id));
        }
        return closed;
    }

    public List<Issue> Reopen(IEnumerable<string> ids, string? reason)
    {
        var reopened = new List<Issue>();
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()))
        {
            var issue = RequireIssue(id);
            if (!Statuses.IsClosed(issue.Status))
            {
                reopened.Add(issue);
                continue;
            }

            var now = Now;
            issue.Status = Statuses.Open;
            issue.ClosedAt = null;
            issue.CloseReason = "";
            issue.ClosedBySession = "";
            issue.UpdatedAt = now;
            _store.UpdateIssue(issue);
            Record(issue, "reopen", ["status"], now);
            reopened.Add(RequireIssue(id));
        }
        return reopened;
    }

    public int Delete(IEnumerable<string> ids)
    {
        var count = 0;
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()))
        {
            if (!_store.IssueExists(id)) throw NotFound(id);
            _store.DeleteIssue(id);
            Record(new Issue { Id = id, Title = id }, "delete", ["issue"], Now);
            count++;
        }
        return count;
    }

    public Issue Defer(string id, string? until, string? reason)
    {
        var issue = RequireIssue(id);
        var now = Now;
        issue.Status = Statuses.Deferred;
        issue.DeferUntil = BeadTime.NormalizeDateOrNull(until) ?? BeadTime.Format(BeadTime.Now.AddDays(1));
        if (!string.IsNullOrWhiteSpace(reason))
        {
            issue.Notes = AppendLine(issue.Notes, $"deferred: {reason.Trim()}");
        }
        issue.UpdatedAt = now;
        _store.UpdateIssue(issue);
        Record(issue, "defer", ["status", "defer_until"], now);
        return RequireIssue(id);
    }

    public Issue Undefer(string id)
    {
        var issue = RequireIssue(id);
        var now = Now;
        issue.Status = Statuses.Open;
        issue.DeferUntil = null;
        issue.UpdatedAt = now;
        _store.UpdateIssue(issue);
        Record(issue, "undefer", ["status", "defer_until"], now);
        return RequireIssue(id);
    }

    public Issue Claim(string id)
    {
        var issue = RequireIssue(id);
        var now = Now;
        issue.Assignee = Actor;
        issue.Status = Statuses.InProgress;
        issue.StartedAt ??= now;
        issue.UpdatedAt = now;
        _store.UpdateIssue(issue);
        Record(issue, "claim", ["assignee", "status"], now);
        return RequireIssue(id);
    }

    // ------------------------------------------------------------------
    // reads
    // ------------------------------------------------------------------

    public Issue RequireIssue(string id)
    {
        var issue = _store.GetIssue(id);
        if (issue is null) throw NotFound(id);
        return issue;
    }

    public List<Issue> List(IssueQuery query)
    {
        if (query.Limit == 0 && !query.All && query.Statuses is null) query = query.Clone();
        return _store.QueryIssues(query);
    }

    public List<Issue> Ready(int limit = 100) =>
        _store.QueryIssues(new IssueQuery { Ready = true, Limit = limit, Sort = "priority" });

    public List<Issue> Blocked(int limit = 0) =>
        _store.QueryIssues(new IssueQuery { Blocked = true, Limit = limit });

    public List<Issue> Children(string parentId) =>
        _store.QueryIssues(new IssueQuery { Parent = parentId, All = true, IncludeClosed = true, Limit = 0 });

    public List<Issue> Search(string text, IssueQuery? filters = null, int limit = 50)
    {
        var query = filters?.Clone() ?? new IssueQuery();
        query.Text = text;
        query.Limit = limit;
        if (query.Statuses is null) query.All = true;
        return _store.QueryIssues(query);
    }

    public List<Dependency> Dependencies(string id, string direction, string? type)
    {
        return direction switch
        {
            "up" or "dependents" => _store.QueryDependencies(dependsOnId: id, type: type),
            _ => _store.QueryDependencies(issueId: id, type: type)
        };
    }

    public int Count(IssueQuery query) => _store.CountIssues(query);

    public CountResult CountGrouped(IssueQuery query, string groupBy)
    {
        var issues = _store.QueryIssues(new IssueQuery
        {
            Statuses = query.Statuses,
            Type = query.Type,
            Labels = query.Labels,
            Assignee = query.Assignee,
            Priority = query.Priority,
            All = true,
            IncludeClosed = true,
            IncludeTemplates = true,
            IncludeEphemeral = true,
            Limit = 0
        });

        var groups = groupBy switch
        {
            "priority" => issues.GroupBy(i => i.Priority.ToString()).Select(g => new CountBucket { Key = g.Key, Count = g.Count() }),
            "type" => issues.GroupBy(i => i.IssueType).Select(g => new CountBucket { Key = g.Key, Count = g.Count() }),
            "assignee" => issues.GroupBy(i => string.IsNullOrEmpty(i.Assignee) ? "(unassigned)" : i.Assignee).Select(g => new CountBucket { Key = g.Key, Count = g.Count() }),
            "label" => issues.SelectMany(i => i.Labels.Count == 0 ? ["(none)"] : i.Labels).GroupBy(l => l).Select(g => new CountBucket { Key = g.Key, Count = g.Count() }),
            _ => issues.GroupBy(i => i.Status).Select(g => new CountBucket { Key = g.Key, Count = g.Count() })
        };

        var buckets = groups.OrderByDescending(b => b.Count).ThenBy(b => b.Key, StringComparer.Ordinal).ToList();
        return new CountResult { Count = buckets.Sum(b => b.Count), Groups = buckets };
    }

    public StatsResult Stats()
    {
        var all = _store.QueryIssues(new IssueQuery
        {
            All = true,
            IncludeClosed = true,
            IncludeTemplates = true,
            IncludeEphemeral = true,
            Limit = 0
        });

        var closed = all.Where(i => Statuses.IsClosed(i.Status)).ToList();
        var summary = new StatsSummary
        {
            TotalIssues = all.Count,
            OpenIssues = all.Count(i => i.Status == Statuses.Open),
            InProgressIssues = all.Count(i => i.Status == Statuses.InProgress),
            BlockedIssues = all.Count(i => i.IsBlocked || i.Status == Statuses.Blocked),
            ClosedIssues = closed.Count,
            DeferredIssues = all.Count(i => i.Status == Statuses.Deferred),
            PinnedIssues = all.Count(i => i.Pinned),
            ReadyIssues = _store.CountIssues(new IssueQuery { Ready = true, Limit = 0 })
        };

        var leadTimes = closed
            .Select(i => (Closed: BeadTime.TryParse(i.ClosedAt, out var c) ? c : (DateTimeOffset?)null,
                          Created: BeadTime.TryParse(i.CreatedAt, out var cr) ? cr : (DateTimeOffset?)null))
            .Where(t => t.Closed is not null && t.Created is not null)
            .Select(t => (t.Closed!.Value - t.Created!.Value).TotalHours)
            .ToList();
        summary.AverageLeadTimeHours = leadTimes.Count == 0 ? 0 : Math.Round(leadTimes.Average(), 2);

        var epics = all.Where(i => i.IssueType == "epic" && !Statuses.IsClosed(i.Status)).ToList();
        summary.EpicsEligibleForClosure = epics.Count(epic =>
        {
            var children = Children(epic.Id);
            return children.Count > 0 && children.All(c => Statuses.IsClosed(c.Status));
        });

        return new StatsResult { Summary = summary };
    }

    public List<HistoryEntry> History(string id, int limit)
    {
        RequireIssue(id);
        return _store.QueryRevisions(id, limit).Select(rev => new HistoryEntry
        {
            CommitHash = "rev-" + rev.Seq,
            Committer = rev.Actor,
            CommitDate = rev.CreatedAt,
            Issue = BeadJson.Deserialize<Issue>(rev.Snapshot)
        }).ToList();
    }

    public List<Issue> Stale(int days)
    {
        var cutoff = BeadTime.Format(BeadTime.Now.AddDays(-Math.Abs(days)));
        return _store.QueryIssues(new IssueQuery { UpdatedBefore = cutoff, All = true, IncludeClosed = false, Limit = 0, Sort = "updated" })
            .Where(i => !Statuses.IsClosed(i.Status))
            .ToList();
    }

    public List<Issue> Orphans() => new();

    public List<Issue> Lint() =>
        _store.QueryIssues(new IssueQuery { All = true, Limit = 0 })
            .Where(i => string.IsNullOrWhiteSpace(i.Description) && i.IssueType is "epic" or "feature" or "bug")
            .ToList();

    // ------------------------------------------------------------------
    // comments / labels
    // ------------------------------------------------------------------

    public Comment AddComment(string id, string text)
    {
        RequireIssue(id);
        var comment = new Comment
        {
            Id = BeadsIds.ShortCommentId(),
            IssueId = id,
            Author = Actor,
            Text = text,
            CreatedAt = Now
        };
        _store.InsertComment(comment);
        Record(new Issue { Id = id, Title = id }, "comment", ["comment"], Now);
        return comment;
    }

    public List<Comment> Comments(string id)
    {
        RequireIssue(id);
        return _store.GetComments(id);
    }

    public List<string> Labels(string id) => _store.GetLabels(id);

    public List<string> AllLabels() => _store.AllLabels();

    public void AddLabels(IEnumerable<string> ids, IEnumerable<string> labels)
    {
        var list = labels.SelectMany(SplitList).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        foreach (var id in ids)
        {
            RequireIssue(id);
            foreach (var label in list) _store.AddLabel(id, label);
            Record(new Issue { Id = id, Title = id }, "label", list, Now);
        }
    }

    public void RemoveLabels(IEnumerable<string> ids, IEnumerable<string> labels)
    {
        foreach (var id in ids)
        {
            RequireIssue(id);
            foreach (var label in labels.SelectMany(SplitList)) _store.RemoveLabel(id, label);
            Record(new Issue { Id = id, Title = id }, "label", labels, Now);
        }
    }

    public int PropagateLabel(string parentId, string label)
    {
        RequireIssue(parentId);
        var children = Children(parentId);
        foreach (var child in children)
        {
            _store.AddLabel(child.Id, label);
        }
        return children.Count;
    }

    // ------------------------------------------------------------------
    // dependencies
    // ------------------------------------------------------------------

    public void AddDependency(string issueId, string dependsOnId, string? type = null, bool checkCycle = true)
    {
        var normalized = DepTypes.Normalize(type);
        if (string.IsNullOrWhiteSpace(issueId) || string.IsNullOrWhiteSpace(dependsOnId))
            throw new BeadException("both issue ids are required", 2, "invalid");
        if (issueId == dependsOnId) throw new BeadException("an issue cannot depend on itself", 2, "invalid");
        if (!DepTypes.IsKnown(normalized))
            throw new BeadException($"unknown dependency type: {type}", 2, "invalid");

        RequireIssue(issueId);
        if (!dependsOnId.StartsWith("external:", StringComparison.Ordinal)) RequireIssue(dependsOnId);

        if (checkCycle && DepTypes.IsBlocking(normalized) && WouldCreateCycle(issueId, dependsOnId))
        {
            throw new BeadException($"dependency would create a cycle: {issueId} -> {dependsOnId}", 1, "cycle");
        }

        _store.InsertDependency(new Dependency
        {
            IssueId = issueId,
            DependsOnId = dependsOnId,
            Type = normalized,
            CreatedAt = Now,
            CreatedBy = Actor
        });
        Record(new Issue { Id = issueId, Title = issueId }, "dep_add", [dependsOnId], Now);
    }

    public int RemoveDependency(string issueId, string dependsOnId, string? type = null)
    {
        RequireIssue(issueId);
        var removed = _store.RemoveDependency(issueId, dependsOnId, type);
        Record(new Issue { Id = issueId, Title = issueId }, "dep_remove", [dependsOnId], Now);
        return removed;
    }

    public bool WouldCreateCycle(string issueId, string dependsOnId)
    {
        var edges = BlockingEdges();
        var stack = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        stack.Push(dependsOnId);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == issueId) return true;
            if (!seen.Add(current)) continue;
            if (edges.TryGetValue(current, out var next))
            {
                foreach (var target in next) stack.Push(target);
            }
        }
        return false;
    }

    public List<List<string>> FindCycles()
    {
        var edges = BlockingEdges();
        var cycles = new List<List<string>>();
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        var path = new List<string>();

        void Visit(string node)
        {
            state[node] = 1;
            path.Add(node);
            if (edges.TryGetValue(node, out var next))
            {
                foreach (var target in next)
                {
                    var status = state.GetValueOrDefault(target, 0);
                    if (status == 0) Visit(target);
                    else if (status == 1)
                    {
                        var index = path.IndexOf(target);
                        if (index >= 0) cycles.Add(path.Skip(index).ToList());
                    }
                }
            }
            path.RemoveAt(path.Count - 1);
            state[node] = 2;
        }

        foreach (var node in edges.Keys)
        {
            if (state.GetValueOrDefault(node, 0) == 0) Visit(node);
        }

        // Deduplicate rotations of the same cycle.
        var unique = new List<List<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cycle in cycles)
        {
            var key = string.Join("->", cycle);
            if (seen.Add(key)) unique.Add(cycle);
        }
        return unique;
    }

    private Dictionary<string, List<string>> BlockingEdges()
    {
        var edges = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var dep in _store.QueryDependencies())
        {
            if (!DepTypes.IsBlocking(dep.Type)) continue;
            if (!edges.TryGetValue(dep.IssueId, out var list))
            {
                list = new List<string>();
                edges[dep.IssueId] = list;
            }
            list.Add(dep.DependsOnId);
        }
        return edges;
    }

    // ------------------------------------------------------------------
    // export / import / sync
    // ------------------------------------------------------------------

    public List<Issue> ExportAll()
    {
        return _store.QueryIssues(new IssueQuery
        {
            All = true,
            IncludeClosed = true,
            IncludeTemplates = true,
            IncludeEphemeral = true,
            IncludeComments = true,
            Limit = 0
        });
    }

    public string ExportJsonl()
    {
        var issues = ExportAll();
        var lines = issues.Select(i => BeadJson.Serialize(i)).ToList();
        return lines.Count == 0 ? "" : string.Join("\n", lines) + "\n";
    }

    public int WriteJsonl()
    {
        var content = ExportJsonl();
        File.WriteAllText(_workspace.JsonlPath, content);
        _store.SetMeta("jsonl_flushed_at", Now);
        return content.Length == 0 ? 0 : content.Count(c => c == '\n');
    }

    public int ImportJsonl(IEnumerable<string> lines, bool dryRun = false)
    {
        var imported = 0;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            Issue? issue;
            try
            {
                issue = BeadJson.Deserialize<Issue>(line);
            }
            catch (JsonException)
            {
                continue;
            }
            if (issue is null || string.IsNullOrWhiteSpace(issue.Id)) continue;

            if (string.IsNullOrWhiteSpace(issue.CreatedAt)) issue.CreatedAt = Now;
            if (string.IsNullOrWhiteSpace(issue.UpdatedAt)) issue.UpdatedAt = issue.CreatedAt;
            issue.Status = Statuses.Normalize(issue.Status);
            issue.IssueType = IssueTypes.Normalize(issue.IssueType);
            if (dryRun)
            {
                imported++;
                continue;
            }

            _store.BeginTransaction();
            try
            {
                if (_store.IssueExists(issue.Id)) _store.UpdateIssue(issue);
                else _store.InsertIssue(issue);
                if (issue.Labels.Count > 0) _store.SetLabels(issue.Id, issue.Labels);
                foreach (var dep in issue.Dependencies)
                {
                    if (string.IsNullOrWhiteSpace(dep.IssueId)) dep.IssueId = issue.Id;
                    if (string.IsNullOrWhiteSpace(dep.Type)) dep.Type = DepTypes.Blocks;
                    if (dep.IssueId == dep.DependsOnId) continue;
                    if (string.IsNullOrWhiteSpace(dep.CreatedAt)) dep.CreatedAt = issue.CreatedAt;
                    _store.InsertDependency(dep);
                }
                foreach (var comment in issue.Comments ?? [])
                {
                    if (string.IsNullOrWhiteSpace(comment.Id)) comment.Id = BeadsIds.ShortCommentId();
                    if (string.IsNullOrWhiteSpace(comment.IssueId)) comment.IssueId = issue.Id;
                    if (string.IsNullOrWhiteSpace(comment.CreatedAt)) comment.CreatedAt = issue.CreatedAt;
                    _store.InsertComment(comment);
                }
                _store.CommitTransaction();
            }
            catch
            {
                _store.RollbackTransaction();
                throw;
            }
            imported++;
        }
        return imported;
    }

    // ------------------------------------------------------------------
    // events / config / vocabulary
    // ------------------------------------------------------------------

    public List<BeadEvent> Events(long sinceSeq, int limit) => _store.QueryEvents(sinceSeq, limit);

    public long EventHead() => _store.EventHead();

    public string? GetConfig(string key)
    {
        if (Workspace.ConnectionKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            return key.ToLowerInvariant() switch
            {
                "server" => _workspace.ServerUrl,
                "api-key" => _workspace.ApiKey,
                "user" => _workspace.UserName,
                "password" => _workspace.Password,
                _ => _workspace.ProjectName
            };
        }
        if (key.Equals("agents-file", StringComparison.OrdinalIgnoreCase)) return _workspace.AgentsFile;
        if (key == "events-journal") return _store.GetConfig(key) ?? "true";
        return _store.GetConfig(key);
    }

    public void SetConfig(string key, string value)
    {
        if (Workspace.ConnectionKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            switch (key.ToLowerInvariant())
            {
                case "server":
                    _workspace.ServerUrl = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                    break;
                case "api-key":
                    _workspace.ApiKey = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                    break;
                case "user":
                    _workspace.UserName = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                    break;
                case "password":
                    _workspace.Password = string.IsNullOrEmpty(value) ? null : value;
                    break;
                default:
                    _workspace.ProjectName = BeadsIds.SanitizeProject(value);
                    break;
            }
            _workspace.SaveConnectionSettings();
            return;
        }
        if (key.Equals("agents-file", StringComparison.OrdinalIgnoreCase))
        {
            _workspace.AgentsFile = Agents.AgentInstructions.NormalizeRelativePath(value);
            _workspace.SaveConnectionSettings();
            return;
        }
        _store.SetConfig(key, value);
    }

    public bool RemoveConfig(string key)
    {
        if (Workspace.ConnectionKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            switch (key.ToLowerInvariant())
            {
                case "server": _workspace.ServerUrl = null; break;
                case "api-key": _workspace.ApiKey = null; break;
                case "user": _workspace.UserName = null; break;
                case "password": _workspace.Password = null; break;
                default: _workspace.ProjectName = BeadsIds.SanitizeProject(Path.GetFileName(_workspace.Root)); break;
            }
            _workspace.SaveConnectionSettings();
            return true;
        }
        if (key.Equals("agents-file", StringComparison.OrdinalIgnoreCase))
        {
            _workspace.AgentsFile = Agents.AgentInstructions.DefaultFileName;
            _workspace.SaveConnectionSettings();
            return true;
        }
        var existed = _store.GetConfig(key) is not null;
        _store.RemoveConfig(key);
        return existed;
    }

    public Dictionary<string, string> ListConfig()
    {
        var result = _store.AllConfig();
        result["events-journal"] = result.TryGetValue("events-journal", out var journal) ? journal : "true";
        if (!string.IsNullOrWhiteSpace(_workspace.ServerUrl)) result["server"] = _workspace.ServerUrl!;
        if (!string.IsNullOrWhiteSpace(_workspace.ApiKey)) result["api-key"] = _workspace.ApiKey!;
        if (!string.IsNullOrWhiteSpace(_workspace.UserName)) result["user"] = _workspace.UserName!;
        if (!string.IsNullOrWhiteSpace(_workspace.Password)) result["password"] = MaskedPassword;
        result["agents-file"] = _workspace.AgentsFile;
        return result;
    }

    /// <summary>Placeholder shown instead of the password by <c>config list</c>.</summary>
    public const string MaskedPassword = "***";

    public List<string> CustomStatuses() => SplitConfigList(_store.GetConfig("status.custom"));

    public List<string> CustomTypes() => SplitConfigList(_store.GetConfig("types.custom"));

    public ContextResult Context() => new()
    {
        BdVersion = "bds " + BeadVersion.SemVer,
        BeadsDir = _workspace.BeadsDir,
        BdSharpDir = _workspace.BeadsDir,
        RepoRoot = _workspace.Root,
        CwdRepoRoot = _workspace.Root,
        Database = _store.Location,
        Backend = _store.Backend,
        DoltMode = _workspace.IsRemote ? "proxied-server" : "embedded",
        ProjectId = _workspace.ProjectName,
        User = _workspace.UserName ?? "",
        Role = "owner",
        IsWorktree = File.Exists(Path.Combine(_workspace.Root, ".git")),
        SyncRemote = _workspace.JsonlPath
    };

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private void ApplyStatusTransition(Issue issue, string status, string? reason, string now, List<string> changed)
    {
        var previous = issue.Status;
        issue.Status = status;
        if (!changed.Contains("status")) changed.Add("status");

        if (Statuses.IsClosed(status) && !Statuses.IsClosed(previous))
        {
            issue.ClosedAt = now;
            issue.CloseReason = string.IsNullOrWhiteSpace(reason) ? "Closed" : reason!.Trim();
            issue.ClosedBySession = Actor;
            changed.Add("closed_at");
        }
        else if (!Statuses.IsClosed(status) && Statuses.IsClosed(previous))
        {
            issue.ClosedAt = null;
            issue.CloseReason = "";
            issue.ClosedBySession = "";
        }

        if (status == Statuses.InProgress && issue.StartedAt is null) issue.StartedAt = now;
    }

    private string NextChildId(string parentId)
    {
        var existing = _store.CountIssues(new IssueQuery
        {
            Parent = parentId,
            All = true,
            IncludeClosed = true,
            IncludeTemplates = true,
            IncludeEphemeral = true,
            Limit = 0
        });
        var ordinal = existing + 1;
        while (_store.IssueExists(BeadsIds.NewChild(parentId, ordinal))) ordinal++;
        return BeadsIds.NewChild(parentId, ordinal);
    }

    private void AddCreateDependencies(Issue issue, IEnumerable<string> specs)
    {
        foreach (var spec in specs.SelectMany(SplitList))
        {
            var raw = spec.Trim();
            if (raw.Length == 0) continue;
            if (raw.StartsWith("external:", StringComparison.OrdinalIgnoreCase)) continue;

            var type = DepTypes.Blocks;
            var target = raw;
            if (!raw.StartsWith("blocked-by:", StringComparison.OrdinalIgnoreCase) &&
                !raw.StartsWith("depends-on:", StringComparison.OrdinalIgnoreCase))
            {
                var colon = raw.IndexOf(':');
                if (colon > 0)
                {
                    var prefix = raw[..colon];
                    var rest = raw[(colon + 1)..];
                    if (prefix.Equals("blocks", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_store.IssueExists(rest))
                        {
                            _store.InsertDependency(new Dependency
                            {
                                IssueId = rest,
                                DependsOnId = issue.Id,
                                Type = DepTypes.Blocks,
                                CreatedAt = Now,
                                CreatedBy = Actor
                            });
                        }
                        continue;
                    }
                    type = DepTypes.Normalize(prefix);
                    target = rest;
                }
            }
            else
            {
                target = raw[(raw.IndexOf(':') + 1)..];
            }

            if (target.Length == 0 || target == issue.Id) continue;
            if (!_store.IssueExists(target)) continue;
            _store.InsertDependency(new Dependency
            {
                IssueId = issue.Id,
                DependsOnId = target,
                Type = type,
                CreatedAt = Now,
                CreatedBy = Actor
            });
        }
    }

    private void Record(Issue issue, string kind, IEnumerable<string> fields, string? now = null)
    {
        var timestamp = now ?? Now;
        var payload = BeadJson.Serialize(new Dictionary<string, string>
        {
            ["title"] = issue.Title,
            ["status"] = issue.Status,
            ["issue_type"] = issue.IssueType,
            ["fields"] = string.Join(",", fields)
        });
        _store.AppendEvent(new BeadEvent
        {
            Kind = kind,
            IssueId = issue.Id,
            Actor = Actor,
            Payload = payload,
            CreatedAt = timestamp
        });
        if (kind is "create" or "update" or "close" or "reopen" or "defer" or "undefer" or "claim")
        {
            var current = _store.GetIssue(issue.Id);
            _store.AppendRevision(issue.Id, Actor, BeadJson.Serialize(current ?? issue), timestamp);
        }
    }

    private static JsonElement? ParseMetadataArgument(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var raw = text.Trim();
        if (raw.StartsWith('@'))
        {
            var path = raw[1..];
            if (!File.Exists(path)) throw new BeadException($"metadata file not found: {path}", 2, "invalid");
            raw = File.ReadAllText(path);
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new BeadException("metadata must be a JSON object", 2, "invalid");
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new BeadException("metadata must be valid JSON", 2, "invalid");
        }
    }

    private static IEnumerable<string> SplitList(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static List<string> SplitConfigList(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? new List<string>()
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string AppendLine(string existing, string line) =>
        string.IsNullOrEmpty(existing) ? line : existing + "\n" + line;
}
