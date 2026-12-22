using System.Diagnostics;
using System.Text;

namespace McpBus.Issues;

/// <summary>QA 执行器抽象（一期：ShellRunner 兜底；后续里程碑加 CodeBuddyHeadlessRunner / ClineRunner）。</summary>
public interface IQaRunner
{
    string Name { get; }

    Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken);
}

public sealed record QaRunRequest(string WorkspacePath, string JobId, string IssueId, string FeatureSummary,
    IReadOnlyList<string> ChangedFiles, string WorkDir, string DataDir, long RunId = 0,
    string? McpConfigPath = null);

public sealed record QaRunOutcome(string Status, string Report, int ExitCode, string Summary)
{
    /// <summary>QA 是否越界改了测试目录外的文件（fingerprint 事后检测填充；越界不产生 verdict）。</summary>
    public bool ViolationDetected { get; init; }

    /// <summary>QA 全文报告落盘路径（设计 §6.3-7）；Report 为 ≤4500 字符的精简摘要。</summary>
    public string? ReportPath { get; init; }

    /// <summary>
    /// status=error 时是否属于「可重试」（超时、执行器启动失败、网络等，设计 §6.4）；false 视为不可重试的错误。
    /// 越界修改（ViolationDetected）始终按不可重试处理。
    /// </summary>
    public bool Retryable { get; init; }
}

/// <summary>
/// 占位/兜底执行器：一期门禁与"失败被拒、通过后关单"链路走真实 QA 结论。
/// 后续接入 CodeBuddyHeadlessRunner（默认，E:\misedat\shims\codebuddy.exe）与 ClineRunner。
/// </summary>
public sealed class StubQaRunner : IQaRunner
{
    public string Name => "stub";

    public Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken)
    {
        var report = $"STUB QA: issue={request.IssueId} job={request.JobId}\n" +
                     $"summary: {request.FeatureSummary}\n" +
                     $"changedFiles: {(request.ChangedFiles.Count == 0 ? "(none)" : string.Join(", ", request.ChangedFiles))}\n";
        return Task.FromResult(new QaRunOutcome("passed", report, 0, "stub passed"));
    }
}

/// <summary>
/// 外部命令执行器：在 <c>qa.runnerCommand</c>/<c>qa.runnerArgs</c> 配置后走真实进程，
/// 退出码 0 视为 passed，其余 failed；超时按硬上限 Kill 整棵进程树（设计 §8.3）。
/// </summary>
public sealed class ShellQaRunner : IQaRunner
{
    private readonly string _command;
    private readonly IReadOnlyList<string> _args;
    private readonly TimeSpan _timeout;
    private readonly Action<string, int>? _onProcessStarted;
    private readonly Action<string>? _onProcessFinished;

    public ShellQaRunner(string command, IReadOnlyList<string> args, TimeSpan? timeout = null,
        Action<string, int>? onProcessStarted = null, Action<string>? onProcessFinished = null)
    {
        _command = command;
        _args = args;
        _timeout = timeout ?? TimeSpan.FromSeconds(300);
        _onProcessStarted = onProcessStarted;
        _onProcessFinished = onProcessFinished;
    }

    public string Name => "shell";

    public async Task<QaRunOutcome> RunAsync(QaRunRequest request, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _command,
            WorkingDirectory = Directory.Exists(request.WorkspacePath) ? request.WorkspacePath : request.WorkDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in _args) psi.ArgumentList.Add(arg);
        psi.Environment["MCPBUS_JOB"] = request.JobId;
        psi.Environment["MCPBUS_ISSUE"] = request.IssueId;
        psi.Environment["MCPBUS_WORKSPACE"] = request.WorkspacePath;

        using var process = new Process { StartInfo = psi };
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };

        try
        {
            process.Start();
            // 记录 MCPBUS_JOB=<jobId> 执行器 PID，供 Server 重启时按进程树清理残留（设计 §6.4）。
            _onProcessStarted?.Invoke(request.JobId, process.Id);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new QaRunOutcome("error", $"QA command timed out after {_timeout.TotalSeconds:0}s\n{output}", -1, "timeout")
                {
                    Retryable = true
                };
            }

            var status = process.ExitCode == 0 ? "passed" : "failed";
            return new QaRunOutcome(status, output.ToString(), process.ExitCode, $"{_command} exit {process.ExitCode}");
        }
        catch (Exception ex)
        {
            // 执行器启动失败/进程异常：可重试类 QA_ERROR（设计 §6.4）。
            return new QaRunOutcome("error", ex.Message, -1, ex.GetType().Name) { Retryable = true };
        }
        finally
        {
            _onProcessFinished?.Invoke(request.JobId);
        }
    }
}
