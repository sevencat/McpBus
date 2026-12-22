namespace McpBus.Shared;

/// <summary>Run 状态（设计 §6.1）。字符串值直接落库（<c>run.state</c>）与对外返回。</summary>
public static class RunStates
{
    public const string Claimed = "CLAIMED";
    public const string Coding = "CODING";
    public const string QaRunning = "QA_RUNNING";
    public const string QaPassed = "QA_PASSED";
    public const string QaFailed = "QA_FAILED";
    public const string QaError = "QA_ERROR";
    /// <summary>QA 连续可重试失败达到上限（默认 3 次）：不得关单，需人工介入（设计 §6.4）。</summary>
    public const string QaUnavailable = "QA_UNAVAILABLE";
    /// <summary>同一 Run 连续 delegate_testing 次数达到上限（默认 5 次）：需人工介入（设计 §6.3-7）。</summary>
    public const string Blocked = "BLOCKED";
    public const string Closed = "CLOSED";
    public const string Interrupted = "INTERRUPTED";
    public const string Abandoned = "ABANDONED";

    /// <summary>活动 Run：会阻塞同一 conversation / 同一 issue 再建第二条 Run。</summary>
    public static bool IsActive(string state) => state is Claimed or Coding or QaRunning or QaFailed or QaError or QaPassed
        or QaUnavailable or Blocked;

    /// <summary>需要人工介入后才可继续推进的挂起状态（QA_UNAVAILABLE / BLOCKED）。</summary>
    public static bool IsHalted(string state) => state is QaUnavailable or Blocked;

    /// <summary>终态 Run：不再参与活动/阻塞判定。</summary>
    public static bool IsTerminal(string state) => state is Closed or Interrupted or Abandoned;

    /// <summary>可发起 delegate_testing 的状态（QA 通过后需先关单，不能直接重复测；QA_RUNNING 由闸门返回 QA_BUSY）。</summary>
    public static bool CanDelegate(string state) => state is Claimed or Coding or QaRunning or QaFailed or QaError
        or Interrupted or QaUnavailable;
}

/// <summary>Server 启动时把残留 Run 置 INTERRUPTED 的原因（写入 run.last_error 与 run_event）。</summary>
public static class RunInterruptReasons
{
    public const string ServerRestart = "SERVER_RESTART";
}

/// <summary>run_event.kind：状态迁移、QA 开始/结论等（供任务历史与 SSE）。</summary>
public static class RunEventKinds
{
    public const string StateChange = "state_change";
    public const string QaStarted = "qa_started";
    public const string QaFinished = "qa_finished";
    public const string Closed = "closed";
    public const string Interrupted = "interrupted";
    public const string Abandoned = "abandoned";
    /// <summary>告警事件（QA_UNAVAILABLE / BLOCKED 等需人工介入，UI/SSE 订阅）。</summary>
    public const string Alert = "alert";
}

/// <summary>持久化的 Run 记录（对应 <c>run</c> 表，设计 §5.2）。</summary>
public sealed class RunRecord
{
    public long Id { get; set; }
    public string WorkspaceId { get; set; } = "";
    public string IssueId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public int InstancePid { get; set; }
    public string State { get; set; } = RunStates.Claimed;
    public string Owner { get; set; } = "";
    public string ClaimedAt { get; set; } = "";
    public string QaStartedAt { get; set; } = "";
    public string VerifiedAt { get; set; } = "";
    public string ClosedAt { get; set; } = "";
    public string CloseReason { get; set; } = "";
    public string BuildHash { get; set; } = "";
    public int RetryCount { get; set; }
    public string LastError { get; set; } = "";

    /// <summary>Run 的可读标识：<c>run:{id}</c>（对外 runId / 事件 runId 统一用它）。</summary>
    public string RunKey => $"{RunIdPrefix}{Id}";
    public const string RunIdPrefix = "run:";
}

/// <summary>run_event 记录（每次状态迁移 / QA 阶段 / 关单 / 中断）。</summary>
public sealed class RunEventRecord
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public string Ts { get; set; } = "";
    public string Kind { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
}
