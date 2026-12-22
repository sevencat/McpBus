using System.Diagnostics;
using System.Text.Json;

namespace McpBus.Executors;

/// <summary>CodeBuddy / cbc 非交互 CLI 配置（设计 §7.1）。</summary>
public sealed record CodeBuddyRunnerOptions
{
    /// <summary>显式 CLI 路径；为空时按 <c>codebuddy</c> → <c>cbc</c> 从 PATH 解析。</summary>
    public string ExePath { get; set; } = "";

    /// <summary>PATH 中找不到时的可选回退路径（可由 settings 指定本机 shims 路径）。</summary>
    public string FallbackExePath { get; set; } = "";

    /// <summary>插在 CLI 参数之前的包装参数（例如用 <c>cmd.exe /c script.cmd</c> 跑假 CLI）。</summary>
    public IReadOnlyList<string> WrapperArgs { get; set; } = [];

    public string OutputFormat { get; set; } = "stream-json";
    public string? JsonSchemaPath { get; set; }
    public string Model { get; set; } = "deepseek-v4.1-flash";
    public string FallbackModel { get; set; } = "glm-5.3-flash";
    public bool SkipPermissions { get; set; } = true;
    public string PermissionMode { get; set; } = "acceptEdits";
    public IReadOnlyList<string> AllowedTools { get; set; } = ["Read", "Grep", "Glob", "Bash(dotnet test:*)", "Edit"];
    public IReadOnlyList<string> DisallowedTools { get; set; } = [];
    public string? Tools { get; set; }
    public bool NoSessionPersistence { get; set; } = true;
    public string? SystemPromptFile { get; set; }
    public string? SettingsPath { get; set; }
    public string? McpConfigPath { get; set; }
    public bool StrictMcpConfig { get; set; } = true;
    public int MaxTurns { get; set; } = 20;
    public string Effort { get; set; } = "low";
    public int? ContextWindow { get; set; }
    /// <summary><c>--autocompact</c> 的值，如 <c>auto</c> 或 token 数；为空则不启用。</summary>
    public string? AutoCompact { get; set; }
    /// <summary>输出 tail 最大字符数（设计 §13.1：≤4500）。</summary>
    public int MaxOutputChars { get; set; } = 4500;
}

/// <summary>
/// 默认 QA / 编码代理执行器：调用 <c>codebuddy</c> / <c>cbc</c> 非交互 CLI（设计 §7.1）。
/// 使用 <see cref="ProcessStartInfo.ArgumentList"/> 直接启动，不经过 <c>cmd /c</c>；
/// <c>cwd = workspace</c>；注入 <c>MCPBUS_JOB=&lt;jobId&gt;</c>；超时 <c>Kill(entireProcessTree: true)</c>；
/// stream-json 逐行回调 <see cref="ExecutorRequest.OnOutputLine"/> 并解析末尾结构化报告。
/// </summary>
public sealed class CodeBuddyHeadlessRunner : IAgentExecutor
{
    private readonly CodeBuddyRunnerOptions _options;

    public CodeBuddyHeadlessRunner(CodeBuddyRunnerOptions? options = null) => _options = options ?? new();

    public string Name => "codebuddy";

    public async Task<ExecutorResult> RunAsync(ExecutorRequest request, CancellationToken cancellationToken = default)
    {
        var started = DateTimeOffset.UtcNow.ToString("O");
        var maxChars = _options.MaxOutputChars > 0 ? _options.MaxOutputChars : 4500;
        var stdout = new ExecutorWorkspace.TailBuffer(maxChars);
        var stderr = new ExecutorWorkspace.TailBuffer(maxChars);
        var jsonLines = new ExecutorWorkspace.TailBuffer(64 * 1024);
        var parser = new ReportParser();
        ExecutorWorkspace.Session? session = null;

        try
        {
            session = ExecutorWorkspace.Prepare(request);
            var exe = ResolveExe(_options.ExePath, _options.FallbackExePath);
            // --session-id 要求以字母/数字开头，仅含字母数字与 _:-（实测 codebuddy --help）。
            var sessionId = IsValidSessionId(request.JobId) ? request.JobId : Guid.NewGuid().ToString("N");
            var args = BuildArguments(request, sessionId);
            if (args.Count == 0) throw new ArgumentException("未配置 Prompt，CodeBuddyHeadlessRunner 无法执行。", nameof(request));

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
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            foreach (var (key, value) in request.EnvOverrides) psi.Environment[key] = value;
            psi.Environment["MCPBUS_JOB"] = string.IsNullOrWhiteSpace(request.JobId) ? sessionId : request.JobId;
            psi.Environment["MCPBUS_WORKSPACE"] = request.WorkspacePath;
            psi.Environment["MCPBUS_EXECUTOR"] = Name;

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                stdout.Add(e.Data);
                request.OnOutputLine?.Invoke(e.Data);
                var trimmed = e.Data.Trim();
                if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
                {
                    jsonLines.Add(trimmed);
                    parser.Feed(trimmed);
                }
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
                // 确保异步 stdout/stderr 回调把最后几行冲刷完。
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

            var report = parser.Final() ?? LastJsonLine(jsonLines);
            var violation = session.DetectViolation() || parser.Violation || ReportParser.HasViolation(report);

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
            session?.Dispose();
        }
    }

    /// <summary>按设计 §7.1 的样例顺序组装 CLI 参数（不含包装参数）。</summary>
    internal IReadOnlyList<string> BuildArguments(ExecutorRequest request, string sessionId)
    {
        var args = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Prompt)) return args;

        args.Add("-p");
        args.Add(request.Prompt);
        args.Add("--output-format");
        args.Add(string.IsNullOrWhiteSpace(_options.OutputFormat) ? "stream-json" : _options.OutputFormat);

        if (!string.IsNullOrWhiteSpace(_options.JsonSchemaPath))
        {
            args.Add("--json-schema");
            args.Add(_options.JsonSchemaPath);
        }

        var model = string.IsNullOrWhiteSpace(request.Model) ? _options.Model : request.Model;
        if (!string.IsNullOrWhiteSpace(model))
        {
            args.Add("--model");
            args.Add(model);
        }
        if (!string.IsNullOrWhiteSpace(_options.FallbackModel))
        {
            args.Add("--fallback-model");
            args.Add(_options.FallbackModel);
        }

        if (_options.SkipPermissions) args.Add("-y");
        if (!string.IsNullOrWhiteSpace(_options.PermissionMode))
        {
            args.Add("--permission-mode");
            args.Add(_options.PermissionMode);
        }
        if (_options.AllowedTools.Count > 0)
        {
            args.Add("--allowedTools");
            args.Add(string.Join(" ", _options.AllowedTools));
        }
        if (_options.DisallowedTools.Count > 0)
        {
            args.Add("--disallowedTools");
            args.Add(string.Join(" ", _options.DisallowedTools));
        }
        if (!string.IsNullOrWhiteSpace(_options.Tools))
        {
            args.Add("--tools");
            args.Add(_options.Tools);
        }

        if (_options.NoSessionPersistence) args.Add("--no-session-persistence");
        args.Add("--session-id");
        args.Add(sessionId);

        if (!string.IsNullOrWhiteSpace(_options.SystemPromptFile))
        {
            args.Add("--system-prompt-file");
            args.Add(_options.SystemPromptFile);
        }
        if (!string.IsNullOrWhiteSpace(_options.SettingsPath))
        {
            args.Add("--settings");
            args.Add(_options.SettingsPath);
        }
        var mcpConfig = !string.IsNullOrWhiteSpace(request.McpConfigPath)
            ? request.McpConfigPath
            : _options.McpConfigPath;
        if (!string.IsNullOrWhiteSpace(mcpConfig))
        {
            args.Add("--mcp-config");
            args.Add(mcpConfig);
            if (_options.StrictMcpConfig) args.Add("--strict-mcp-config");
        }

        if (_options.MaxTurns > 0)
        {
            args.Add("--max-turns");
            args.Add(_options.MaxTurns.ToString());
        }
        if (!string.IsNullOrWhiteSpace(_options.Effort))
        {
            args.Add("--effort");
            args.Add(_options.Effort);
        }
        if (_options.ContextWindow is > 0)
        {
            args.Add("--context-window");
            args.Add(_options.ContextWindow.Value.ToString());
        }
        if (!string.IsNullOrWhiteSpace(_options.AutoCompact))
        {
            args.Add("--autocompact");
            args.Add(_options.AutoCompact);
        }

        return args;
    }

    /// <summary>从 PATH 解析 <c>codebuddy</c> / <c>cbc</c>；找不到时尝试可选回退路径。</summary>
    internal static string ResolveExe(string configured, string? fallback = null, string? pathOverride = null)
    {
        var path = pathOverride ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] names = string.IsNullOrWhiteSpace(configured) ? ["codebuddy", "cbc"] : [configured];

        foreach (var name in names)
        {
            if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
            {
                if (File.Exists(name)) return Path.GetFullPath(name);
                continue;
            }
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
        throw new FileNotFoundException($"找不到 CodeBuddy CLI（尝试 codebuddy / cbc，PATH: {dirs.Length} 项）；请在 settings 配置 Executors:CodeBuddy:ExePath。");
    }

    private static bool IsValidSessionId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        if (!char.IsAsciiLetterOrDigit(id[0])) return false;
        foreach (var c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or ':' or '-')) return false;
        }
        return true;
    }

    private static IEnumerable<string> ExecutableNames(string name)
    {
        if (!OperatingSystem.IsWindows()) return [name];
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        return exts.Select(e => name + e.ToLowerInvariant()).Append(name);
    }

    private static string? LastJsonLine(ExecutorWorkspace.TailBuffer buffer)
        => buffer.ToString().Split('\n').LastOrDefault(s => s.Trim().Length > 0);

    /// <summary>解析 stream-json / json 输出里的结构化 QA 报告（优先 CLI 的 structured_output）。</summary>
    private sealed class ReportParser
    {
        private string? _structured;
        private string? _candidate;
        private string? _resultLine;
        private bool _violation;

        public void Feed(string line)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { return; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;

                if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                {
                    _structured = structured.GetRawText();
                    _violation |= HasViolation(_structured);
                }

                if (root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                    string.Equals(type.GetString(), "result", StringComparison.OrdinalIgnoreCase))
                {
                    _resultLine = root.GetRawText();
                    if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String)
                    {
                        var text = result.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            var trimmed = text.Trim();
                            if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && TryParseObject(trimmed))
                            {
                                _candidate = trimmed;
                                _violation |= HasViolation(trimmed);
                            }
                        }
                    }
                }

                if (IsReportShape(root))
                {
                    _candidate = root.GetRawText();
                    _violation |= HasViolation(_candidate);
                }
            }
        }

        public string? Final() => _structured ?? _candidate ?? _resultLine;

        public bool Violation => _violation;

        internal static bool HasViolation(string? json)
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

        private static bool IsReportShape(JsonElement root)
            => root.TryGetProperty("status", out _) || root.TryGetProperty("verdict", out _) || root.TryGetProperty("ok", out _);

        private static bool TryParseObject(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException) { return false; }
        }
    }
}
