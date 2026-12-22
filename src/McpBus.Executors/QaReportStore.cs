using System.Text;
using McpBus.Issues;

namespace McpBus.Executors;

/// <summary>
/// QA 全文报告落盘与精简摘要（设计 §6.3-7 / §13.1）：
/// 全文写 <c>&lt;DataDir&gt;/qa_reports/&lt;runId&gt;/&lt;jobId&gt;.md</c>，返回给模型的摘要 ≤4500 字符。
/// </summary>
public static class QaReportStore
{
    public const int MaxSummaryChars = 4500;

    public static string ReportPath(string dataDir, long runId, string jobId)
    {
        var name = Sanitize(jobId);
        return Path.Combine(Path.GetFullPath(dataDir), "qa_reports", runId.ToString(), name + ".md");
    }

    /// <summary>写入完整 Markdown 报告，返回绝对路径。</summary>
    public static string WriteFullReport(string dataDir, long runId, string jobId, string content)
    {
        var path = ReportPath(dataDir, runId, jobId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    /// <summary>把全文报告裁成 ≤<paramref name="maxChars"/> 的摘要（保留尾部关键信息并标注全文路径）。</summary>
    public static string TrimSummary(string? text, string? reportPath = null, int maxChars = MaxSummaryChars)
    {
        var limit = maxChars > 0 ? maxChars : MaxSummaryChars;
        var content = (text ?? "").TrimEnd();
        if (content.Length <= limit) return content;

        var notice = string.IsNullOrWhiteSpace(reportPath)
            ? "\n...(早期输出已省略，完整报告见 <DataDir>/qa_reports/<runId>/<jobId>.md)...\n"
            : $"\n...(早期输出已省略，完整报告见 {reportPath})...\n";
        var keep = Math.Max(0, limit - notice.Length);
        var tail = content[^keep..];
        var result = notice + tail;
        return result.Length > limit ? result[^limit..] : result;
    }

    /// <summary>组装落盘用的完整报告（含请求上下文、执行器输出与结构化结论）。</summary>
    public static string BuildMarkdown(QaRunRequest request, ExecutorResult result, QaReport report, QaDecision decision)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# QA 报告：{request.JobId}");
        sb.AppendLine();
        sb.AppendLine($"- issueId: {request.IssueId}");
        sb.AppendLine($"- runId: {request.RunId}");
        sb.AppendLine($"- workspacePath: {request.WorkspacePath}");
        sb.AppendLine($"- featureSummary: {request.FeatureSummary}");
        sb.AppendLine($"- changedFiles: {(request.ChangedFiles.Count == 0 ? "(none)" : string.Join(", ", request.ChangedFiles))}");
        sb.AppendLine($"- status: {decision.Status}");
        sb.AppendLine($"- verdict: {report.Verdict}");
        sb.AppendLine($"- exitCode: {result.ExitCode}");
        sb.AppendLine($"- killedByTimeout: {result.KilledByTimeout}");
        sb.AppendLine($"- violationDetected: {decision.ViolationDetected}");
        sb.AppendLine($"- retryable: {decision.Retryable}");
        sb.AppendLine($"- summary: {decision.Summary}");
        sb.AppendLine();
        sb.AppendLine("## 结构化报告");
        sb.AppendLine(report.Parsed ? report.ToString() : "(未解析到结构化报告)");
        sb.AppendLine();
        sb.AppendLine("## stdout");
        sb.AppendLine("```text");
        sb.AppendLine(result.StdoutTail);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## stderr");
        sb.AppendLine("```text");
        sb.AppendLine(result.StderrTail);
        sb.AppendLine("```");
        return sb.ToString();
    }

    private static string Sanitize(string jobId)
    {
        var chars = (jobId ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray();
        var name = new string(chars).Trim('-', '.');
        return name.Length == 0 ? "job" : name;
    }
}
