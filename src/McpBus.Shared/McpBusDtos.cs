using System.Text.Json.Serialization;
using BeadSharp.Core.Model;

namespace McpBus.Shared;

public sealed class WorkspaceDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("beadsDir")] public string BeadsDir { get; set; } = "";
    [JsonPropertyName("databasePath")] public string DatabasePath { get; set; } = "";
    [JsonPropertyName("prefix")] public string Prefix { get; set; } = "";
    [JsonPropertyName("project")] public string Project { get; set; } = "";
}

public sealed class IssueBriefDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("priority")] public int Priority { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "task";
    [JsonPropertyName("labels")] public List<string> Labels { get; set; } = new();

    public static IssueBriefDto From(Issue issue) => new()
    {
        Id = issue.Id,
        Title = issue.Title,
        Description = issue.Description,
        Priority = issue.Priority,
        Type = issue.IssueType,
        Labels = issue.Labels
    };
}

public sealed class NextTaskData
{
    [JsonPropertyName("issue")] public IssueBriefDto? Issue { get; set; }
    [JsonPropertyName("blocked")] public List<IssueBriefDto> Blocked { get; set; } = new();
    [JsonPropertyName("runId")] public string? RunId { get; set; }
    [JsonPropertyName("runState")] public string? RunState { get; set; }
}

public sealed class TaskDetailData
{
    [JsonPropertyName("issue")] public Issue Issue { get; set; } = new();
    [JsonPropertyName("verdicts")] public List<QaVerdict> Verdicts { get; set; } = new();
    [JsonPropertyName("run")] public RunDto? Run { get; set; }
}

/// <summary>Run 对外视图（MCP / REST 共用）。</summary>
public sealed class RunDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("runId")] public string RunId { get; set; } = "";
    [JsonPropertyName("workspace")] public string Workspace { get; set; } = "";
    [JsonPropertyName("issueId")] public string IssueId { get; set; } = "";
    [JsonPropertyName("conversationId")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("claimedAt")] public string ClaimedAt { get; set; } = "";
    [JsonPropertyName("qaStartedAt")] public string QaStartedAt { get; set; } = "";
    [JsonPropertyName("verifiedAt")] public string VerifiedAt { get; set; } = "";
    [JsonPropertyName("closedAt")] public string ClosedAt { get; set; } = "";
    [JsonPropertyName("closeReason")] public string CloseReason { get; set; } = "";
    [JsonPropertyName("buildHash")] public string BuildHash { get; set; } = "";
    [JsonPropertyName("retryCount")] public int RetryCount { get; set; }
    [JsonPropertyName("lastError")] public string LastError { get; set; } = "";

    public static RunDto From(RunRecord r) => new()
    {
        Id = r.Id, RunId = r.RunKey, Workspace = r.WorkspaceId, IssueId = r.IssueId,
        ConversationId = r.ConversationId, State = r.State, Owner = r.Owner,
        ClaimedAt = r.ClaimedAt, QaStartedAt = r.QaStartedAt, VerifiedAt = r.VerifiedAt,
        ClosedAt = r.ClosedAt, CloseReason = r.CloseReason, BuildHash = r.BuildHash,
        RetryCount = r.RetryCount, LastError = r.LastError
    };
}

public sealed class RunEventDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("runId")] public long RunId { get; set; }
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("payloadJson")] public string PayloadJson { get; set; } = "{}";

    public static RunEventDto From(RunEventRecord e) => new()
    {
        Id = e.Id, RunId = e.RunId, Ts = e.Ts, Kind = e.Kind, PayloadJson = e.PayloadJson
    };
}

public sealed class RunListData
{
    [JsonPropertyName("runs")] public List<RunDto> Runs { get; set; } = new();
    [JsonPropertyName("total")] public int Total { get; set; }
    [JsonPropertyName("limit")] public int Limit { get; set; }
    [JsonPropertyName("offset")] public int Offset { get; set; }
}

public sealed class RunDetailData
{
    [JsonPropertyName("run")] public RunDto Run { get; set; } = new();
    [JsonPropertyName("events")] public List<RunEventDto> Events { get; set; } = new();
    [JsonPropertyName("qaJobs")] public List<QaJobRecord> QaJobs { get; set; } = new();
    [JsonPropertyName("verdicts")] public List<QaVerdict> Verdicts { get; set; } = new();
}

/// <summary>自动推进的一次推送/建议明细（设计 §6.5）。</summary>
public sealed class AutoAdvanceActionData
{
    [JsonPropertyName("instancePid")] public int InstancePid { get; set; }
    [JsonPropertyName("conversationId")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("workspace")] public string? Workspace { get; set; }
    [JsonPropertyName("issueId")] public string? IssueId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("runId")] public string? RunId { get; set; }
    [JsonPropertyName("prompt")] public string? Prompt { get; set; }
}

/// <summary>自动推进跳过某会话的原因（便于诊断与保护策略日志）。</summary>
public sealed class AutoAdvanceSkipData
{
    [JsonPropertyName("instancePid")] public int InstancePid { get; set; }
    [JsonPropertyName("conversationId")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("workspace")] public string? Workspace { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
}

/// <summary>/api/orchestrate/advance 的返回（一次自动推进巡检结果）。</summary>
public sealed class OrchestrateTickData
{
    [JsonPropertyName("paused")] public bool Paused { get; set; }
    [JsonPropertyName("ranAt")] public string RanAt { get; set; } = "";
    [JsonPropertyName("note")] public string Note { get; set; } = "无满足条件的在线会话或 ready 任务为空。";
    [JsonPropertyName("mode")] public string Mode { get; set; } = "auto";
    [JsonPropertyName("evaluated")] public int Evaluated { get; set; }
    [JsonPropertyName("pushed")] public List<AutoAdvanceActionData> Pushed { get; set; } = [];
    [JsonPropertyName("suggestions")] public List<AutoAdvanceActionData> Suggestions { get; set; } = [];
    [JsonPropertyName("skipped")] public List<AutoAdvanceSkipData> Skipped { get; set; } = [];
}

public sealed class OrchestratePauseData
{
    [JsonPropertyName("paused")] public bool Paused { get; set; }
    [JsonPropertyName("workspace")] public string? Workspace { get; set; }
}

public sealed class OrchestrateModeData
{
    [JsonPropertyName("mode")] public string Mode { get; set; } = "auto";
    [JsonPropertyName("note")] public string Note { get; set; } = "已保存并生效";
}

public sealed class AutoAdvanceProtectionEventDto
{
    [JsonPropertyName("at")] public string At { get; set; } = "";
    [JsonPropertyName("instancePid")] public int InstancePid { get; set; }
    [JsonPropertyName("conversationId")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("workspace")] public string? Workspace { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
}

public sealed class AutoAdvanceProtectionData
{
    [JsonPropertyName("cooldownSeconds")] public int CooldownSeconds { get; set; }
    [JsonPropertyName("hourlyLimit")] public int HourlyLimit { get; set; }
    [JsonPropertyName("repeatLimit")] public int RepeatLimit { get; set; }
    [JsonPropertyName("deskAutoContinue")] public bool DeskAutoContinue { get; set; }
    [JsonPropertyName("events")] public List<AutoAdvanceProtectionEventDto> Events { get; set; } = [];
}

public sealed class DeskAutoContinueData
{
    [JsonPropertyName("deskAutoContinue")] public bool DeskAutoContinue { get; set; }
}

public sealed class CreateTaskResultData
{
    [JsonPropertyName("issue")] public Issue Issue { get; set; } = new();
}

public sealed class CloseTaskResultData
{
    [JsonPropertyName("closed")] public bool Closed { get; set; }
    [JsonPropertyName("rejected")] public bool Rejected { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("runId")] public string? RunId { get; set; }
}

public sealed class DelegateTestingResultData
{
    [JsonPropertyName("success")] public bool Success { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "error";
    [JsonPropertyName("report")] public string Report { get; set; } = "";
    [JsonPropertyName("qaJobId")] public long QaJobId { get; set; }
    [JsonPropertyName("verdictId")] public long? VerdictId { get; set; }
    [JsonPropertyName("runId")] public string? RunId { get; set; }
    [JsonPropertyName("runState")] public string? RunState { get; set; }
    [JsonPropertyName("violation")] public bool Violation { get; set; }
    [JsonPropertyName("violatedFiles")] public List<string> ViolatedFiles { get; set; } = new();
    [JsonPropertyName("retryable")] public bool Retryable { get; set; }
    [JsonPropertyName("retryCount")] public int RetryCount { get; set; }
    [JsonPropertyName("maxRetries")] public int MaxRetries { get; set; }
    [JsonPropertyName("errorCode")] public string? ErrorCode { get; set; }
    [JsonPropertyName("errorMessage")] public string? ErrorMessage { get; set; }
    /// <summary>机器可解析结论行（设计 §8）：<c>[MCPBUS-QA] status=PASSED job=12 verdict=7</c>。</summary>
    [JsonPropertyName("conclusionLine")] public string ConclusionLine { get; set; } = "";
    /// <summary>QA 全文报告落盘路径（<c>&lt;DataDir&gt;/qa_reports/&lt;runId&gt;/&lt;jobId&gt;.md</c>）。</summary>
    [JsonPropertyName("reportPath")] public string? ReportPath { get; set; }
    /// <summary>本次 QA 的隔离 MCP 配置路径（<c>&lt;DataDir&gt;/jobs/&lt;jobId&gt;/qa-mcp.json</c>）。</summary>
    [JsonPropertyName("mcpConfigPath")] public string? McpConfigPath { get; set; }

    public static string BuildConclusionLine(string status, long qaJobId, long? verdictId) =>
        $"[MCPBUS-QA] status={status.ToUpperInvariant()} job={qaJobId} verdict={verdictId ?? 0}";
}

public sealed class QaVerdict
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; set; } = "";
    [JsonPropertyName("issueId")] public string IssueId { get; set; } = "";
    [JsonPropertyName("qaJobId")] public long QaJobId { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("jobId")] public string JobId { get; set; } = "";
    [JsonPropertyName("report")] public string Report { get; set; } = "";
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("runId")] public long? RunId { get; set; }
    [JsonPropertyName("passed")] public bool Passed { get; set; }
}

public sealed class QaJobRecord
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; set; } = "";
    [JsonPropertyName("issueId")] public string IssueId { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("jobId")] public string JobId { get; set; } = "";
    [JsonPropertyName("report")] public string Report { get; set; } = "";
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("finishedAt")] public string FinishedAt { get; set; } = "";
    [JsonPropertyName("runId")] public long? RunId { get; set; }
    [JsonPropertyName("startedAt")] public string StartedAt { get; set; } = "";
    /// <summary>执行器进程 PID（MCPBUS_JOB 对应进程，供重启清理）。</summary>
    [JsonPropertyName("pid")] public int Pid { get; set; }
}

public sealed class McpBusStatusData
{
    [JsonPropertyName("workspace")] public WorkspaceDto? Workspace { get; set; }
    [JsonPropertyName("activeIssue")] public IssueBriefDto? ActiveIssue { get; set; }
    [JsonPropertyName("lastVerdict")] public QaVerdict? LastVerdict { get; set; }
    [JsonPropertyName("blockedCount")] public int BlockedCount { get; set; }
    [JsonPropertyName("readyCount")] public int ReadyCount { get; set; }
    [JsonPropertyName("verdictCurrent")] public bool VerdictCurrent { get; set; }
    [JsonPropertyName("activeRun")] public RunDto? ActiveRun { get; set; }
    [JsonPropertyName("workspaces")] public List<WorkspaceDto> Workspaces { get; set; } = new();
    [JsonPropertyName("blockerCount")] public int BlockerCount { get; set; }
}

public sealed class StatusData
{
    [JsonPropertyName("version")] public string Version { get; set; } = "0.1.0";
    [JsonPropertyName("dataDir")] public string DataDir { get; set; } = "";
    [JsonPropertyName("serverUrl")] public string ServerUrl { get; set; } = "";
    [JsonPropertyName("workspaces")] public List<WorkspaceDto> Workspaces { get; set; } = new();
    [JsonPropertyName("stats")] public List<WorkspaceStatsDto> Stats { get; set; } = new();
    [JsonPropertyName("blockers")] public List<BlockerDto> Blockers { get; set; } = new();
    [JsonPropertyName("blockerCount")] public int BlockerCount { get; set; }
}

public sealed class WorkspaceStatsDto
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("ready")] public int Ready { get; set; }
    [JsonPropertyName("inProgress")] public int InProgress { get; set; }
    [JsonPropertyName("blocked")] public int Blocked { get; set; }
    [JsonPropertyName("closed")] public int Closed { get; set; }
    [JsonPropertyName("total")] public int Total { get; set; }
}

[JsonSerializable(typeof(WorkspaceDto))]
[JsonSerializable(typeof(List<WorkspaceDto>))]
[JsonSerializable(typeof(WorkspaceStatsDto))]
[JsonSerializable(typeof(List<WorkspaceStatsDto>))]
[JsonSerializable(typeof(IssueBriefDto))]
[JsonSerializable(typeof(List<IssueBriefDto>))]
[JsonSerializable(typeof(NextTaskData))]
[JsonSerializable(typeof(TaskDetailData))]
[JsonSerializable(typeof(CreateTaskResultData))]
[JsonSerializable(typeof(CloseTaskResultData))]
[JsonSerializable(typeof(DelegateTestingResultData))]
[JsonSerializable(typeof(QaVerdict))]
[JsonSerializable(typeof(List<QaVerdict>))]
[JsonSerializable(typeof(QaJobRecord))]
[JsonSerializable(typeof(McpBusStatusData))]
[JsonSerializable(typeof(RunDto))]
[JsonSerializable(typeof(List<RunDto>))]
[JsonSerializable(typeof(RunEventDto))]
[JsonSerializable(typeof(List<RunEventDto>))]
[JsonSerializable(typeof(RunListData))]
[JsonSerializable(typeof(RunDetailData))]
[JsonSerializable(typeof(StatusData))]
[JsonSerializable(typeof(Envelope))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(AddCommentData))]
[JsonSerializable(typeof(ClosureCheckData))]
[JsonSerializable(typeof(AlertEvent))]
[JsonSerializable(typeof(List<AlertEvent>))]
[JsonSerializable(typeof(OrchestrateTickData))]
[JsonSerializable(typeof(OrchestratePauseData))]
[JsonSerializable(typeof(OrchestrateModeData))]
[JsonSerializable(typeof(AutoAdvanceActionData))]
[JsonSerializable(typeof(List<AutoAdvanceActionData>))]
[JsonSerializable(typeof(AutoAdvanceSkipData))]
[JsonSerializable(typeof(List<AutoAdvanceSkipData>))]
[JsonSerializable(typeof(AutoAdvanceProtectionEventDto))]
[JsonSerializable(typeof(List<AutoAdvanceProtectionEventDto>))]
[JsonSerializable(typeof(AutoAdvanceProtectionData))]
[JsonSerializable(typeof(DeskAutoContinueData))]
[JsonSerializable(typeof(BlockerDto))]
[JsonSerializable(typeof(List<BlockerDto>))]
[JsonSerializable(typeof(InvocationAuditDto))]
[JsonSerializable(typeof(List<InvocationAuditDto>))]
[JsonSerializable(typeof(AutoApproveRules))]
public partial class McpBusJsonContext : JsonSerializerContext
{
}

public sealed class AddCommentData
{
    [JsonPropertyName("ok")] public bool Ok { get; set; } = true;
    [JsonPropertyName("issueId")] public string IssueId { get; set; } = "";
}

/// <summary>IDE 会话阻塞项（设计 §6.6）：permission / question / error。</summary>
public sealed class BlockerDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("instancePid")] public int InstancePid { get; set; }
    [JsonPropertyName("conversationId")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = "";
    [JsonPropertyName("tool")] public string Tool { get; set; } = "";
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("workspace")] public string Workspace { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "pending";
    [JsonPropertyName("resolution")] public string Resolution { get; set; } = "";
    [JsonPropertyName("optionId")] public string OptionId { get; set; } = "";
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("resolvedAt")] public string ResolvedAt { get; set; } = "";
}

/// <summary>自动放行白名单（默认 enabled=false，仅显式列出的只读命令/工具可自动放行）。</summary>
public sealed class AutoApproveRules
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("commands")] public List<string> Commands { get; set; } = new();
    [JsonPropertyName("tools")] public List<string> Tools { get; set; } = new();
}

public sealed class InvocationAuditDto
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("ts")] public string Ts { get; set; } = "";
    [JsonPropertyName("conversationId")] public string ConversationId { get; set; } = "";
    [JsonPropertyName("workspace")] public string Workspace { get; set; } = "";
    [JsonPropertyName("tool")] public string Tool { get; set; } = "";
    [JsonPropertyName("upstream")] public string Upstream { get; set; } = "";
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("durationMs")] public int DurationMs { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}

public sealed class ClosureCheckData
{
    [JsonPropertyName("allowed")] public bool Allowed { get; set; }
    [JsonPropertyName("issueId")] public string IssueId { get; set; } = "";
    [JsonPropertyName("verdictId")] public long? VerdictId { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
}

