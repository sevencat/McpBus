using System.Diagnostics;
using System.Text.Json;

namespace McpBus.Executors;

/// <summary>ClineRunner 配置（设计 §7.1 / §2.3）。</summary>
public sealed record ClineRunnerOptions
{
    /// <summary>Cline CLI 名称或绝对路径；缺省从 PATH 解析 <c>cline</c>。</summary>
    public string ExePath { get; set; } = "cline";

    /// <summary>PATH 找不到时的可选回退路径。</summary>
    public string FallbackExePath { get; set; } = "";

    /// <summary>只复制基础 profile（预先配置好便宜模型与 Key 的 CLINE_DIR）。</summary>
    public string BaseProfileDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cline-qa-base");

    /// <summary>每次运行的会话根目录，缺省 <c>%TEMP%\mcpbus</c>。</summary>
    public string SessionRoot { get; set; } = Path.Combine(Path.GetTempPath(), "mcpbus");

    /// <summary>启动参数（<c>-y</c> 与 prompt 之前插入），供包装器/测试使用。</summary>
    public IReadOnlyList<string> WrapperArgs { get; set; } = [];

    /// <summary>输出 tail 最大字符数（设计 §13.1：≤4500）。</summary>
    public int MaxOutputChars { get; set; } = 4500;

    /// <summary>出错或超时时保留会话目录供排查的最长时间（最多 1 天）。</summary>
    public TimeSpan ErrorRetention { get; set; } = TimeSpan.FromDays(1);
}

/// <summary>
/// 备选 QA 执行器：<c>cline -y &lt;prompt&gt;</c>（设计 §7.1、参考设计2 ClineQaRunner）。
/// 每次运行都在 <c>%TEMP%\mcpbus\&lt;job&gt;\</c> 建独立 <c>CLINE_DIR</c>，只复制基础 profile，
/// 结束后清理；失败/超时保留最多 1 天供排查；未安装 cline 时返回明确错误而不崩溃。
/// 工作区隔离（<c>dir-copy</c> / <c>env</c>）与越界检测复用 <see cref="ExecutorWorkspace"/>。
/// </summary>
public sealed class ClineRunner : IAgentExecutor
{
    private const string KeepMarker = ".mcpbus-keep-until";
    private static readonly string[] IgnoredProfileDirs =
        ["node_modules", ".git", "cache", "logs", "logs-debug", "sessions"];

    private readonly ClineRunnerOptions _options;

    public ClineRunner(ClineRunnerOptions? options = null) => _options = options ?? new();

    public string Name => "cline";

    public async Task<ExecutorResult> RunAsync(ExecutorRequest request, CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow.ToString("O");
        var maxChars = _options.MaxOutputChars > 0 ? _options.MaxOutputChars : 4500;
        var stdout = new ExecutorWorkspace.TailBuffer(maxChars);
        var stderr = new ExecutorWorkspace.TailBuffer(maxChars);
        var jsonLines = new ExecutorWorkspace.TailBuffer(64 * 1024);
        ExecutorWorkspace.Session? session = null;
        string? sessionClineDir = null;
        var preserve = false;

        try
        {
            if (string.IsNullOrWhiteSpace(request.Prompt))
                throw new ArgumentException("未配置 Prompt，ClineRunner 无法执行。", nameof(request));

            session = ExecutorWorkspace.Prepare(request);
            var exe = ResolveExe(_options.ExePath, _options.FallbackExePath);
            CleanupExpiredSessions();
            sessionClineDir = CreateSessionDir(request.JobId);
            CopyBaseProfile(sessionClineDir);

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = session.WorkDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in _options.WrapperArgs) psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add(request.Prompt);

            foreach (var (key, value) in request.EnvOverrides) psi.Environment[key] = value;
            psi.Environment["MCPBUS_JOB"] = string.IsNullOrWhiteSpace(request.JobId)
                ? Path.GetFileName(sessionClineDir)
                : request.JobId;
            psi.Environment["MCPBUS_WORKSPACE"] = request.WorkspacePath;
            psi.Environment["MCPBUS_EXECUTOR"] = Name;
            // 隔离目录最后由执行器控制，避免请求环境变量覆盖。
            psi.Environment["CLINE_DIR"] = sessionClineDir;

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                stdout.Add(e.Data);
                request.OnOutputLine?.Invoke(e.Data);
                var trimmed = e.Data.Trim();
                if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) jsonLines.Add(trimmed);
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
                await process.WaitForExitAsync().ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
            catch (OperationCanceledException)
            {
                killed = true;
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync().ConfigureAwait(false); } catch { }
                stderr.Add($"执行超时（{timeout.TotalSeconds:0}s），已杀掉进程树。");
            }

            var report = ExtractReport(jsonLines.ToString());
            var violation = session.DetectViolation() || HasViolation(report);
            if (exitCode != 0 || killed) preserve = true;

            return new ExecutorResult
            {
                ExitCode = exitCode,
                StdoutTail = stdout.ToString(),
                StderrTail = stderr.ToString(),
                ReportJson = report,
                StartedAt = started,
                FinishedAt = DateTimeOffset.UtcNow.ToString("O"),
                KilledByTimeout = killed,
                ViolationDetected = violation,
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
            if (sessionClineDir is not null)
            {
                if (preserve)
                {
                    var until = DateTimeOffset.UtcNow + (_options.ErrorRetention > TimeSpan.Zero
                        ? _options.ErrorRetention
                        : TimeSpan.FromDays(1));
                    try { File.WriteAllText(Path.Combine(sessionClineDir, KeepMarker), until.ToString("O")); }
                    catch { }
                }
                else
                {
                    TryDelete(sessionClineDir);
                }
            }
            session?.Dispose();
        }
    }

    /// <summary>清理超过 <see cref="ClineRunnerOptions.ErrorRetention"/> 的失败会话目录。</summary>
    public int CleanupExpiredSessions()
    {
        var root = Path.GetFullPath(_options.SessionRoot);
        if (!Directory.Exists(root)) return 0;
        var retention = _options.ErrorRetention > TimeSpan.Zero ? _options.ErrorRetention : TimeSpan.FromDays(1);
        var now = DateTimeOffset.UtcNow;
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var marker = Path.Combine(dir, KeepMarker);
            DateTimeOffset expires;
            if (File.Exists(marker))
            {
                if (!DateTimeOffset.TryParse(File.ReadAllText(marker).Trim(), out expires)) expires = now;
            }
            else
            {
                expires = Directory.GetLastWriteTimeUtc(dir);
            }
            if (now - expires >= retention && TryDelete(dir)) removed++;
        }
        return removed;
    }

    private string CreateSessionDir(string? jobId)
    {
        var root = Path.GetFullPath(_options.SessionRoot);
        Directory.CreateDirectory(root);
        var dir = Path.Combine(root, SanitizeSessionName(jobId));
        if (Directory.Exists(dir)) TryDelete(dir);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private void CopyBaseProfile(string targetDir)
    {
        var baseDir = Path.GetFullPath(_options.BaseProfileDir);
        if (!Directory.Exists(baseDir)) return;

        var stack = new Stack<string>();
        stack.Push(baseDir);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var rel = Path.GetRelativePath(baseDir, dir);
            var destDir = rel == "." ? targetDir : Path.Combine(targetDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(destDir);
            IEnumerable<string> subDirs;
            IEnumerable<string> files;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
                files = Directory.EnumerateFiles(dir);
            }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                if (IgnoredProfileDirs.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) continue;
                stack.Push(sub);
            }
            foreach (var file in files)
            {
                try { File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true); }
                catch { }
            }
        }
    }

    /// <summary>从 PATH 解析 cline；找不到时给出明确错误，不抛到调用方之外。</summary>
    internal static string ResolveExe(string configured, string? fallback = null, string? pathOverride = null)
    {
        var name = string.IsNullOrWhiteSpace(configured) ? "cline" : configured.Trim();
        var path = pathOverride ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            if (File.Exists(name)) return Path.GetFullPath(name);
        }
        else
        {
            foreach (var dir in dirs)
            {
                foreach (var candidate in ExecutableNames(name))
                {
                    var full = Path.Combine(dir, candidate);
                    if (File.Exists(full)) return full;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallback) && File.Exists(fallback)) return Path.GetFullPath(fallback);
        throw new FileNotFoundException($"找不到 Cline CLI（尝试 {name}）；请安装 cline 或配置 Executors:Cline:ExePath。");
    }

    private static IEnumerable<string> ExecutableNames(string name)
    {
        if (!OperatingSystem.IsWindows()) return [name];
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        return exts.Select(e => name + e.ToLowerInvariant()).Append(name);
    }

    private static string SanitizeSessionName(string? jobId)
    {
        var text = (jobId ?? "").Trim().ToLowerInvariant();
        var chars = text.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray();
        var name = new string(chars).Trim('-', '.');
        return name.Length == 0 ? "job-" + Guid.NewGuid().ToString("N")[..8] : name;
    }

    private static string? ExtractReport(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            try
            {
                using var doc = JsonDocument.Parse(lines[i]);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    (root.TryGetProperty("status", out _) || root.TryGetProperty("verdict", out _) || root.TryGetProperty("ok", out _)))
                {
                    return root.GetRawText();
                }
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static bool HasViolation(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("violationDetected", out var v) &&
                   v.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private static bool TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); return true; }
        catch { return false; }
    }
}
