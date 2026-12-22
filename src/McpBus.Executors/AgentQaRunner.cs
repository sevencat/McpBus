using McpBus.Issues;

namespace McpBus.Executors;

/// <summary><see cref="AgentQaRunner"/> 配置（设计 §6.3 / §7.1 / §7.2）。</summary>
public sealed record AgentQaRunnerOptions
{
    /// <summary>允许 QA 写入的测试目录/文件规则（同时用于提示词与 env 模式越界检测）。</summary>
    public IReadOnlyList<string> TestDirs { get; init; } = QaPromptOptions.DefaultTestDirs;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
    public IReadOnlyDictionary<string, string> EnvOverrides { get; init; } = new Dictionary<string, string>();
    /// <summary>工作区隔离模式，缺省 env（由 McpBus 指纹检测越界）。</summary>
    public ExecutorIsolation Isolation { get; init; } = ExecutorIsolation.Env();
    public Action<string>? OnOutputLine { get; init; }
    /// <summary>QA 阶段专用 MCP 配置路径（M4 生成，供 --mcp-config --strict-mcp-config 使用）。</summary>
    public string? McpConfigPath { get; init; }
    /// <summary>模板所在基目录；缺省 <see cref="AppContext.BaseDirectory"/>。</summary>
    public string? PromptBaseDir { get; init; }
    public int MaxSummaryChars { get; init; } = QaReportStore.MaxSummaryChars;
}

/// <summary>
/// 把 <see cref="IAgentExecutor"/> 接入 <see cref="IQaRunner"/>（设计 §6.3 / §7.1）：
/// 用 QaPromptTemplates 渲染提示词 → 调真实执行器 → 解析结构化报告并结合退出码/指纹判定 →
/// 全文落盘 <c>&lt;DataDir&gt;/qa_reports/&lt;runId&gt;/&lt;jobId&gt;.md</c>，返回 ≤4500 字符精简摘要。
/// </summary>
public sealed class AgentQaRunner : IQaRunner
{
    private readonly IAgentExecutor _executor;
    private readonly AgentQaRunnerOptions _options;
    private readonly Action<string, int>? _onProcessStarted;
    private readonly Action<string>? _onProcessFinished;

    public AgentQaRunner(IAgentExecutor executor, AgentQaRunnerOptions? options = null,
        Action<string, int>? onProcessStarted = null, Action<string>? onProcessFinished = null)
    {
        _executor = executor;
        _options = options ?? new();
        _onProcessStarted = onProcessStarted;
        _onProcessFinished = onProcessFinished;
    }

    public string Name => _executor.Name;

    public async Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken)
    {
        var prompt = QaPromptTemplates.Render(new QaPromptOptions
        {
            FeatureSummary = request.FeatureSummary,
            ChangedFiles = request.ChangedFiles,
            TestDirs = _options.TestDirs
        });
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in _options.EnvOverrides) env[key] = value;
        env["MCPBUS_ISSUE"] = request.IssueId;

        var execRequest = new ExecutorRequest
        {
            WorkspacePath = request.WorkspacePath,
            JobId = request.JobId,
            Prompt = prompt,
            AllowedWriteDirs = _options.TestDirs,
            Timeout = _options.Timeout,
            EnvOverrides = env,
            Isolation = _options.Isolation,
            OnOutputLine = _options.OnOutputLine,
            OnProcessStarted = pid => _onProcessStarted?.Invoke(request.JobId, pid),
            McpConfigPath = request.McpConfigPath
        };

        try
        {
            var result = await _executor.RunAsync(execRequest, cancellationToken).ConfigureAwait(false);
            var report = QaReportParser.Parse(result.ReportJson);
            if (!report.Parsed) report = QaReportParser.ParseFromOutput(result.StdoutTail);
            var decision = QaReportParser.Decide(result, report);

            var full = QaReportStore.BuildMarkdown(request, result, report, decision);
            var reportPath = QaReportStore.WriteFullReport(request.DataDir, request.RunId, request.JobId, full);
            // 返回给模型的精简报告基于执行器完整输出截断（≤4500），全文在 reportPath。
            var body = $"{decision.Summary}\n{result.StdoutTail}\n{result.StderrTail}".TrimEnd();
            var trimmed = QaReportStore.TrimSummary(body, reportPath, _options.MaxSummaryChars);
            var verdictSummary = Trim(decision.Summary, 300);

            return new QaRunOutcome(decision.Status, trimmed, result.ExitCode, verdictSummary)
            {
                ViolationDetected = decision.ViolationDetected,
                Retryable = decision.Retryable,
                ReportPath = reportPath
            };
        }
        finally
        {
            _onProcessFinished?.Invoke(request.JobId);
        }
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private static string Trim(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }
}
