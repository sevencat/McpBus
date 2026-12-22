using System.Diagnostics;
using System.Text;

namespace McpBus.Executors;

/// <summary>
/// 兜底执行器：只跑工作区里现成的测试命令（<c>dotnet test</c>、<c>pytest</c> 等），不写新测试（设计 §7.1）。
/// <list type="bullet">
/// <item>命令优先取构造参数；未提供时把 <see cref="ExecutorRequest.Prompt"/> 当作命令行解析；</item>
/// <item><c>env</c> 模式直接在工作区执行，事后比对文件快照检测 <see cref="ExecutorRequest.AllowedWriteDirs"/> 外的越界写入；</item>
/// <item><c>dir-copy</c> 模式把工作区复制到临时目录执行，原工作区保持不变；</item>
/// <item>超时 Kill 整棵进程树并置 <see cref="ExecutorResult.KilledByTimeout"/>；输出逐行推给
/// <see cref="ExecutorRequest.OnOutputLine"/>，同时保留尾部与最后一段 JSON 报告。</item>
/// </list>
/// </summary>
public sealed class ShellRunner : IAgentExecutor
{
    private readonly string? _command;
    private readonly IReadOnlyList<string> _args;

    public ShellRunner(string? command = null, IReadOnlyList<string>? args = null)
    {
        _command = string.IsNullOrWhiteSpace(command) ? null : command;
        _args = args ?? [];
    }

    public string Name => "shell";

    public async Task<ExecutorResult> RunAsync(ExecutorRequest request, CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow.ToString("O");
        var stdout = new ExecutorWorkspace.TailBuffer(16 * 1024);
        var stderr = new ExecutorWorkspace.TailBuffer(16 * 1024);
        var jsonLines = new ExecutorWorkspace.TailBuffer(64 * 1024);
        ExecutorWorkspace.Session? session = null;

        try
        {
            var command = _command;
            var args = _args;
            if (command is null)
            {
                var parts = SplitCommandLine(request.Prompt);
                if (parts.Count == 0) throw new ArgumentException("未配置命令且 Prompt 为空，ShellRunner 无法执行。", nameof(request));
                command = parts[0];
                args = parts.Skip(1).ToList();
            }

            session = ExecutorWorkspace.Prepare(request);
            var workDir = session.WorkDir;

            var psi = new ProcessStartInfo
            {
                FileName = command,
                WorkingDirectory = workDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            foreach (var (key, value) in request.EnvOverrides) psi.Environment[key] = value;
            psi.Environment["MCPBUS_WORKSPACE"] = request.WorkspacePath;
            psi.Environment["MCPBUS_EXECUTOR"] = Name;

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                stdout.Add(e.Data);
                var trimmed = e.Data.Trim();
                if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) jsonLines.Add(trimmed);
                request.OnOutputLine?.Invoke(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                stderr.Add(e.Data);
                request.OnOutputLine?.Invoke("[stderr] " + e.Data);
            };

            var killed = false;
            var exitCode = -1;
            process.Start();
            request.OnProcessStarted?.Invoke(process.Id);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeout = request.Timeout > TimeSpan.Zero ? request.Timeout : TimeSpan.FromMinutes(5);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                killed = true;
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync().ConfigureAwait(false); } catch { }
                stderr.Add($"执行超时（{timeout.TotalSeconds:0}s），已杀掉进程树。");
            }

            return new ExecutorResult
            {
                ExitCode = exitCode,
                StdoutTail = stdout.ToString(),
                StderrTail = stderr.ToString(),
                ReportJson = jsonLines.ToString().Split('\n').LastOrDefault(s => s.Trim().Length > 0),
                StartedAt = started,
                FinishedAt = DateTimeOffset.UtcNow.ToString("O"),
                KilledByTimeout = killed,
                ViolationDetected = session.DetectViolation(),
                ProcessId = process.Id
            };
        }
        catch (Exception ex)
        {
            stderr.Add(ex.Message);
            return new ExecutorResult
            {
                ExitCode = -1, StdoutTail = stdout.ToString(), StderrTail = stderr.ToString(),
                StartedAt = started, FinishedAt = DateTimeOffset.UtcNow.ToString("O")
            };
        }
        finally
        {
            session?.Dispose();
        }
    }

    /// <summary>把命令行拆成 argv（支持单/双引号）；不经过 shell。</summary>
    internal static List<string> SplitCommandLine(string commandLine)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        var has = false;
        foreach (var c in commandLine)
        {
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else current.Append(c);
                continue;
            }
            if (c is '\'' or '"') { quote = c; has = true; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (has || current.Length > 0) { result.Add(current.ToString()); current.Clear(); has = false; }
                continue;
            }
            current.Append(c);
            has = true;
        }
        if (has || current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
