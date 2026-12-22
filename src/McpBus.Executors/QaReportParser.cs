using System.Text.Json;

namespace McpBus.Executors;

/// <summary>从执行器 stdout 解析出的结构化 QA 报告（设计 §6.3-6 / §7.1）。</summary>
public sealed record QaReport(
    string Status,
    string Verdict,
    string Summary,
    IReadOnlyList<string> AddedTests,
    IReadOnlyList<string> Commands,
    string FailureDetails,
    bool ViolationDetected,
    bool Parsed);

/// <summary>报告 + 退出码 + 指纹比较的最终判定。</summary>
public sealed record QaDecision(string Status, bool Retryable, string Summary, bool ViolationDetected);

/// <summary>
/// 解析执行器结构化报告，并与测试命令退出码、前后指纹比较共同决定 QA_PASSED/QA_FAILED/QA_ERROR（设计 §6.3-6）。
/// 门禁只信数据库 verdict，不信模型转述；报告解析只作为 verdict 生成的输入。
/// </summary>
public static class QaReportParser
{
    public static QaReport Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Empty();

            var statusRaw = Str(root, "status") ?? Str(root, "verdict") ?? "";
            var status = NormalizeStatus(statusRaw);
            if (status is null) return Empty();

            var verdict = Str(root, "verdict") ?? status.ToUpperInvariant();
            var summary = Str(root, "summary") ?? Str(root, "error") ?? Str(root, "failureDetails") ?? "";
            var failure = Str(root, "failureDetails") ?? Str(root, "failureSummary") ?? "";
            var added = Strings(root, "addedTests", "testsAdded", "testFiles");
            var commands = Strings(root, "commands", "testCommands");
            var violation = root.TryGetProperty("violationDetected", out var v) && v.ValueKind == JsonValueKind.True;

            return new QaReport(status, verdict, summary, added, commands, failure, violation, true);
        }
        catch (JsonException)
        {
            return Empty();
        }
    }

    /// <summary>从可能混杂日志的 stdout 中倒序查找最后一个结构化 JSON 报告行。</summary>
    public static QaReport ParseFromOutput(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return Empty();
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!line.StartsWith('{') || !line.EndsWith('}')) continue;
            var parsed = Parse(line);
            if (parsed.Parsed) return parsed;
        }
        return Empty();
    }

    /// <summary>
    /// 依据报告、退出码、超时与指纹决定是否通过：
    /// <list type="bullet">
    /// <item>超时 → 可重试 QA_ERROR；</item>
    /// <item>越界（执行器或指纹）→ 不可重试 QA_ERROR；</item>
    /// <item>报告解析失败 → 不可重试 QA_ERROR（避免模型转述放行）；</item>
    /// <item>passed 且退出码 0 且报告列出了实际执行的测试命令 → QA_PASSED；</item>
    /// <item>failed 或退出码非 0 → QA_FAILED；</item>
    /// <item>报告 error → 可重试 QA_ERROR。</item>
    /// </list>
    /// </summary>
    public static QaDecision Decide(ExecutorResult result, QaReport report, bool fingerprintViolation = false)
    {
        if (result.KilledByTimeout)
            return new QaDecision("error", true, "QA 执行超时（进程树已终止）", false);
        if (result.ViolationDetected || report.ViolationDetected || fingerprintViolation)
            return new QaDecision("error", false, "QA 越界修改了测试目录外的文件", true);
        if (!report.Parsed)
            return new QaDecision("error", false, "无法解析执行器输出的结构化 QA 报告", false);

        if (string.Equals(report.Status, "error", StringComparison.OrdinalIgnoreCase))
            return new QaDecision("error", true, FirstNonEmpty(report.FailureDetails, report.Summary, "QA 执行器报告 error"), false);

        if (string.Equals(report.Status, "passed", StringComparison.OrdinalIgnoreCase))
        {
            if (result.ExitCode == 0 && report.Commands.Count > 0)
                return new QaDecision("passed", false, FirstNonEmpty(report.Summary, "QA 通过"), false);
            return new QaDecision("failed", false,
                $"报告声明 passed，但构建/测试退出码为 {result.ExitCode} 或未列出实际执行的测试命令", false);
        }

        return new QaDecision("failed", false, FirstNonEmpty(report.FailureDetails, report.Summary, "QA 测试失败"), false);
    }

    private static QaReport Empty() => new("", "", "", [], [], "", false, false);

    private static string? NormalizeStatus(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "passed" or "pass" or "ok" or "true" => "passed",
        "failed" or "fail" or "false" => "failed",
        "error" or "err" => "error",
        _ => null
    };

    private static string? Str(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        }
        return null;
    }

    private static List<string> Strings(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array) continue;
            var list = value.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            if (list.Count > 0) return list;
        }
        return [];
    }

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
}
