using System.Text.Json.Serialization;

namespace BeadSharp.Core.Model;

/// <summary>Input for <c>create</c>. A null field means "not supplied".</summary>
public sealed class CreateRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Design { get; set; }
    public string? Acceptance { get; set; }
    public string? Notes { get; set; }
    public string? Type { get; set; }
    public string? Status { get; set; }
    public int? Priority { get; set; }
    public string? Assignee { get; set; }
    public string? Owner { get; set; }
    public string? Parent { get; set; }
    public string? Id { get; set; }
    public string? ExternalRef { get; set; }
    public string? SpecId { get; set; }
    public string? Due { get; set; }
    public string? DeferUntil { get; set; }
    public string? Metadata { get; set; }
    public int? Estimate { get; set; }
    public List<string> Labels { get; set; } = new();
    public List<string> Deps { get; set; } = new();
    public bool NoInheritLabels { get; set; }
    public bool Ephemeral { get; set; }
    public bool DryRun { get; set; }
}

/// <summary>Input for <c>update</c>. Only non-null fields change the issue.</summary>
public sealed class UpdateRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Design { get; set; }
    public string? Acceptance { get; set; }
    public string? Notes { get; set; }
    public string? AppendNotes { get; set; }
    public string? Type { get; set; }
    public string? Status { get; set; }
    public int? Priority { get; set; }
    public string? Assignee { get; set; }
    public string? Owner { get; set; }
    public string? Parent { get; set; }
    public string? ExternalRef { get; set; }
    public string? SpecId { get; set; }
    public string? Due { get; set; }
    public string? DeferUntil { get; set; }
    public string? Metadata { get; set; }
    public int? Estimate { get; set; }
    public List<string> AddLabels { get; set; } = new();
    public List<string> RemoveLabels { get; set; } = new();
    public bool Claim { get; set; }
    public bool Unclaim { get; set; }
    public bool Pinned { get; set; }
    public bool? SetPinned { get; set; }
    public string? CloseReason { get; set; }
}

public sealed class CountBucket
{
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; }
}

public sealed class StatsSummary
{
    [JsonPropertyName("total_issues")] public int TotalIssues { get; set; }
    [JsonPropertyName("open_issues")] public int OpenIssues { get; set; }
    [JsonPropertyName("in_progress_issues")] public int InProgressIssues { get; set; }
    [JsonPropertyName("blocked_issues")] public int BlockedIssues { get; set; }
    [JsonPropertyName("closed_issues")] public int ClosedIssues { get; set; }
    [JsonPropertyName("deferred_issues")] public int DeferredIssues { get; set; }
    [JsonPropertyName("pinned_issues")] public int PinnedIssues { get; set; }
    [JsonPropertyName("ready_issues")] public int ReadyIssues { get; set; }
    [JsonPropertyName("epics_eligible_for_closure")] public int EpicsEligibleForClosure { get; set; }
    [JsonPropertyName("average_lead_time_hours")] public double AverageLeadTimeHours { get; set; }
}

public sealed class StatsResult
{
    [JsonPropertyName("summary")] public StatsSummary Summary { get; set; } = new();
}

public sealed class ContextResult
{
    [JsonPropertyName("bd_version")] public string BdVersion { get; set; } = "";
    [JsonPropertyName("beads_dir")] public string BeadsDir { get; set; } = "";
    [JsonPropertyName("bdsharp_dir")] public string BdSharpDir { get; set; } = "";
    [JsonPropertyName("repo_root")] public string RepoRoot { get; set; } = "";
    [JsonPropertyName("cwd_repo_root")] public string CwdRepoRoot { get; set; } = "";
    [JsonPropertyName("database")] public string Database { get; set; } = "";
    [JsonPropertyName("backend")] public string Backend { get; set; } = "sqlite";
    [JsonPropertyName("dolt_mode")] public string DoltMode { get; set; } = "embedded";
    [JsonPropertyName("project_id")] public string ProjectId { get; set; } = "";
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "owner";
    [JsonPropertyName("is_worktree")] public bool IsWorktree { get; set; }
    [JsonPropertyName("is_redirected")] public bool IsRedirected { get; set; }
    [JsonPropertyName("sync_remote")] public string SyncRemote { get; set; } = "";
}

public sealed class HistoryEntry
{
    [JsonPropertyName("CommitHash")] public string CommitHash { get; set; } = "";
    [JsonPropertyName("Committer")] public string Committer { get; set; } = "";
    [JsonPropertyName("CommitDate")] public string CommitDate { get; set; } = "";
    [JsonPropertyName("Issue")] public Issue? Issue { get; set; }
}

/// <summary>Payload for <c>onboard --json</c>: the agent-instructions text and where it belongs.</summary>
public sealed class AgentSnippetDto
{
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("profile")] public string Profile { get; set; } = "minimal";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
}

/// <summary>One editor recipe from <c>setup --list</c>.</summary>
public sealed class AgentRecipeDto
{
    [JsonPropertyName("recipe")] public string Recipe { get; set; } = "";
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("installed")] public bool Installed { get; set; }
}
