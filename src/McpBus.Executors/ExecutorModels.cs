namespace McpBus.Executors;

/// <summary>QA / 编码代理执行器（设计 §7.1）。</summary>
public interface IAgentExecutor
{
    /// <summary><c>codebuddy</c> / <c>cline</c> / <c>shell</c> / <c>fake</c>。</summary>
    string Name { get; }

    Task<ExecutorResult> RunAsync(ExecutorRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// 隔离配置：<c>dir-copy</c> 把工作区复制到临时目录执行（原工作区不受影响），
/// <c>env</c> 直接在工作区执行（用 <see cref="ExecutorRequest.AllowedWriteDirs"/> 做事后越界检测）。
/// </summary>
public sealed record ExecutorIsolation
{
    public const string ModeEnv = "env";
    public const string ModeDirCopy = "dir-copy";

    public string Mode { get; init; } = ModeEnv;
    public string BaseProfile { get; init; } = "";

    public static ExecutorIsolation Env() => new() { Mode = ModeEnv };
    public static ExecutorIsolation DirCopy(string baseProfile = "") => new() { Mode = ModeDirCopy, BaseProfile = baseProfile };
}

/// <summary>一次执行请求（设计 §7.1）。</summary>
public sealed record ExecutorRequest
{
    public string WorkspacePath { get; init; } = "";
    /// <summary>QA job id：注入 <c>MCPBUS_JOB</c> 并作为 <c>--session-id</c>（设计 §7.1）。</summary>
    public string JobId { get; init; } = "";
    /// <summary>提示词；ShellRunner 中如果没有单独配置命令，则把它当作命令行解析。</summary>
    public string Prompt { get; init; } = "";
    /// <summary>模型名（CodeBuddyHeadlessRunner 使用；ShellRunner 忽略）。</summary>
    public string Model { get; init; } = "";
    /// <summary>允许写入的目录/文件规则（相对工作区）；env 模式下其余文件变化视为越界。</summary>
    public IReadOnlyList<string> AllowedWriteDirs { get; init; } = [];
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
    public IReadOnlyDictionary<string, string> EnvOverrides { get; init; } = new Dictionary<string, string>();
    public ExecutorIsolation Isolation { get; init; } = ExecutorIsolation.Env();
    /// <summary>流式日志回调（SSE / 日志落地）。</summary>
    public Action<string>? OnOutputLine { get; init; }
    /// <summary>子进程启动回调（用于 qa_jobs 记录 PID，重启时按进程树清理）。</summary>
    public Action<int>? OnProcessStarted { get; init; }
    /// <summary>本次 job 专属的 <c>qa-mcp.json</c> 路径（覆盖执行器静态配置，配合 --strict-mcp-config）。</summary>
    public string? McpConfigPath { get; init; }
}

/// <summary>一次执行结果（设计 §7.1）。</summary>
public sealed record ExecutorResult
{
    public int ExitCode { get; init; }
    public string StdoutTail { get; init; } = "";
    public string StderrTail { get; init; } = "";
    /// <summary>从 stdout 中提取的最后一段 JSON 对象（QA schema）；没有则 null。</summary>
    public string? ReportJson { get; init; }
    public string StartedAt { get; init; } = "";
    public string FinishedAt { get; init; } = "";
    public bool KilledByTimeout { get; init; }
    public bool ViolationDetected { get; init; }
    /// <summary>执行器子进程 PID（供 qa_jobs 记录与重启时按进程树清理）。</summary>
    public int ProcessId { get; init; }
}
