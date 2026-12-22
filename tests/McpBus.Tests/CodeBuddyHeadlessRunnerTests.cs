using McpBus.Executors;
using Xunit;

namespace McpBus.Tests;

/// <summary>M3 默认执行器 CodeBuddyHeadlessRunner（设计 §7.1）：参数映射、PATH 解析、
/// stream-json 逐行回调、结构化报告解析、MCPBUS_JOB、超时杀进程树、tail ≤4500 字符与越界检测。</summary>
public sealed class CodeBuddyHeadlessRunnerTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private static void Write(string root, string rel, string content)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private ExecutorRequest Request(string prompt = "QA: run tests", string? jobId = "job-42") => new()
    {
        WorkspacePath = _ws.Root,
        JobId = jobId ?? "",
        Prompt = prompt,
        Timeout = TimeSpan.FromSeconds(8)
    };

    /// <summary>用假 CLI 脚本驱动真实 Process.Start；Windows 走 cmd.exe /c，Linux 直接执行 sh 脚本。</summary>
    private CodeBuddyRunnerOptions FakeCli(string windowsBody, string linuxBody)
    {
        Directory.CreateDirectory(_ws.DataDir);
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_ws.DataDir, "fake-codebuddy.cmd");
            File.WriteAllText(script, "@echo off\r\n" + windowsBody.Replace("\n", "\r\n"));
            return new CodeBuddyRunnerOptions { ExePath = "cmd.exe", WrapperArgs = ["/c", script] };
        }
        var sh = Path.Combine(_ws.DataDir, "fake-codebuddy.sh");
        File.WriteAllText(sh, "#!/bin/sh\n" + linuxBody);
        var mode = File.GetUnixFileMode(sh) | UnixFileMode.UserExecute;
        File.SetUnixFileMode(sh, mode);
        return new CodeBuddyRunnerOptions { ExePath = sh };
    }

    [Fact]
    public void BuildArguments_maps_all_design_options()
    {
        var options = new CodeBuddyRunnerOptions
        {
            OutputFormat = "stream-json",
            JsonSchemaPath = "schema/qa.json",
            FallbackModel = "glm-5.3-flash",
            SkipPermissions = true,
            PermissionMode = "acceptEdits",
            AllowedTools = ["Read", "Grep", "Glob", "Bash(dotnet test:*)", "Edit"],
            DisallowedTools = ["Bash(rm:*)"],
            NoSessionPersistence = true,
            SystemPromptFile = "prompts/qa-system.md",
            SettingsPath = "executors/qa.settings.json",
            McpConfigPath = "jobs/job-42/qa-mcp.json",
            StrictMcpConfig = true,
            MaxTurns = 12,
            Effort = "low",
            ContextWindow = 64000,
            AutoCompact = "auto"
        };
        var runner = new CodeBuddyHeadlessRunner(options);

        var args = runner.BuildArguments(Request("QA prompt") with { Model = "deepseek-v4.1-flash" }, "job-42");

        Assert.Equal(
        [
            "-p", "QA prompt",
            "--output-format", "stream-json",
            "--json-schema", "schema/qa.json",
            "--model", "deepseek-v4.1-flash",
            "--fallback-model", "glm-5.3-flash",
            "-y", "--permission-mode", "acceptEdits",
            "--allowedTools", "Read Grep Glob Bash(dotnet test:*) Edit",
            "--disallowedTools", "Bash(rm:*)",
            "--no-session-persistence", "--session-id", "job-42",
            "--system-prompt-file", "prompts/qa-system.md",
            "--settings", "executors/qa.settings.json",
            "--mcp-config", "jobs/job-42/qa-mcp.json", "--strict-mcp-config",
            "--max-turns", "12", "--effort", "low",
            "--context-window", "64000", "--autocompact", "auto"
        ], args);
    }

    [Fact]
    public void BuildArguments_uses_default_model_when_request_model_empty()
    {
        var args = new CodeBuddyHeadlessRunner().BuildArguments(Request("QA: check") with { Model = "" }, "job-1");
        Assert.Equal(["-p", "QA: check", "--output-format", "stream-json", "--model", "deepseek-v4.1-flash",
            "--fallback-model", "glm-5.3-flash", "-y", "--permission-mode", "acceptEdits",
            "--allowedTools", "Read Grep Glob Bash(dotnet test:*) Edit",
            "--no-session-persistence", "--session-id", "job-1", "--max-turns", "20", "--effort", "low"], args);
    }

    [Fact]
    public void ResolveExe_finds_codebuddy_or_cbc_on_path()
    {
        var dir = Path.Combine(_ws.DataDir, "shims");
        Directory.CreateDirectory(dir);
        var exeName = OperatingSystem.IsWindows() ? "codebuddy.cmd" : "codebuddy";
        var exe = Path.Combine(dir, exeName);
        File.WriteAllText(exe, "@echo off\n");

        Assert.Equal(Path.GetFullPath(exe), CodeBuddyHeadlessRunner.ResolveExe("", "", dir));

        File.Move(exe, Path.Combine(dir, OperatingSystem.IsWindows() ? "cbc.cmd" : "cbc"));
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, OperatingSystem.IsWindows() ? "cbc.cmd" : "cbc")),
            CodeBuddyHeadlessRunner.ResolveExe("", "", dir));

        Assert.Throws<FileNotFoundException>(() => CodeBuddyHeadlessRunner.ResolveExe("", "", _ws.DataDir));
        var fallback = Path.Combine(_ws.DataDir, "custom-codebuddy.cmd");
        File.WriteAllText(fallback, "@echo off\n");
        Assert.Equal(Path.GetFullPath(fallback), CodeBuddyHeadlessRunner.ResolveExe("", fallback, _ws.DataDir));
    }

    [Fact]
    public async Task FakeCli_receives_arguments_MCPBUS_JOB_and_streams_report()
    {
        var argsFile = Path.Combine(_ws.DataDir, "args.txt");
        var jobFile = Path.Combine(_ws.DataDir, "job.txt");
        var options = FakeCli(
            "echo %* > \"%MCPBUS_ARGS_FILE%\"\n" +
            "echo %MCPBUS_JOB% > \"%MCPBUS_JOB_FILE%\"\n" +
            "echo {\"type\":\"system\",\"subtype\":\"init\"}\n" +
            "echo {\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"running tests\"}]}}\n" +
            "echo {\"type\":\"result\",\"structured_output\":{\"status\":\"passed\",\"verdict\":\"PASS\"}}\n",
            "echo \"$*\" > \"$MCPBUS_ARGS_FILE\"\n" +
            "echo \"$MCPBUS_JOB\" > \"$MCPBUS_JOB_FILE\"\n" +
            "echo '{\"type\":\"system\",\"subtype\":\"init\"}'\n" +
            "echo '{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"running tests\"}]}}'\n" +
            "echo '{\"type\":\"result\",\"structured_output\":{\"status\":\"passed\",\"verdict\":\"PASS\"}}'\n");

        var lines = new List<string>();
        var request = Request() with
        {
            JobId = "job-abc",
            OnOutputLine = line => lines.Add(line),
            EnvOverrides = new Dictionary<string, string>
            {
                ["MCPBUS_ARGS_FILE"] = argsFile,
                ["MCPBUS_JOB_FILE"] = jobFile
            }
        };

        var result = await new CodeBuddyHeadlessRunner(options).RunAsync(request);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.KilledByTimeout);
        Assert.False(result.ViolationDetected);
        Assert.Equal("{\"status\":\"passed\",\"verdict\":\"PASS\"}", result.ReportJson);
        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, l => l.Contains("running tests"));
        Assert.Equal("job-abc", (await File.ReadAllTextAsync(jobFile)).Trim());
        var passedArgs = await File.ReadAllTextAsync(argsFile);
        Assert.Contains("-p", passedArgs);
        Assert.Contains("--output-format stream-json", passedArgs);
        Assert.Contains("--session-id job-abc", passedArgs);
        Assert.Contains("--no-session-persistence", passedArgs);
        Assert.Contains("--allowedTools", passedArgs);
        Assert.Contains("--model deepseek-v4.1-flash", passedArgs);
    }

    [Fact]
    public async Task FakeCli_timeout_kills_process_tree()
    {
        var marker = Path.Combine(_ws.DataDir, "child.txt");
        var options = FakeCli(
            "echo started > \"%MCPBUS_ARGS_FILE%\"\n" +
            "ping -n 30 127.0.0.1 >nul\n" +
            "echo finished > \"%MCPBUS_ARGS_FILE%\"\n",
            "echo started > \"$MCPBUS_ARGS_FILE\"\n" +
            "sleep 30\n" +
            "echo finished > \"$MCPBUS_ARGS_FILE\"\n");

        var request = Request() with
        {
            Timeout = TimeSpan.FromMilliseconds(400),
            EnvOverrides = new Dictionary<string, string> { ["MCPBUS_ARGS_FILE"] = marker }
        };

        var result = await new CodeBuddyHeadlessRunner(options).RunAsync(request);

        Assert.True(result.KilledByTimeout);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("超时", result.StderrTail);
        Assert.Equal("started", (await File.ReadAllTextAsync(marker)).Trim());
    }

    [Fact]
    public async Task FakeCli_truncates_stdout_tail_to_4500_chars()
    {
        var noise = new string('x', 100);
        var options = FakeCli(
            $"for /L %%i in (1,1,60) do echo {noise}\n",
            $"i=0; while [ $i -lt 60 ]; do echo {noise}; i=$((i+1)); done\n");

        var result = await new CodeBuddyHeadlessRunner(options).RunAsync(Request());

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.StdoutTail.Length <= 4500);
        Assert.Contains(noise, result.StdoutTail);
    }

    [Fact]
    public async Task FakeCli_parses_result_text_when_no_structured_output()
    {
        var options = FakeCli(
            "echo {\"type\":\"result\",\"result\":\"{\\\"status\\\":\\\"failed\\\",\\\"verdict\\\":\\\"FAIL\\\"}\"}\n",
            "echo '{\"type\":\"result\",\"result\":\"{\\\"status\\\":\\\"failed\\\",\\\"verdict\\\":\\\"FAIL\\\"}\"}'\n")
            with { OutputFormat = "json" };

        var result = await new CodeBuddyHeadlessRunner(options).RunAsync(Request());

        Assert.Equal("{\"status\":\"failed\",\"verdict\":\"FAIL\"}", result.ReportJson);
    }

    [Fact]
    public async Task Env_mode_detects_violation_and_dir_copy_isolates_workspace()
    {
        Write(_ws.Root, "src/app.cs", "original");
        var options = FakeCli(
            "echo hacked > src\\app.cs\n" +
            "echo {\"type\":\"result\",\"structured_output\":{\"status\":\"passed\"}}\n",
            "echo hacked > src/app.cs\n" +
            "echo '{\"type\":\"result\",\"structured_output\":{\"status\":\"passed\"}}'\n");
        var runner = new CodeBuddyHeadlessRunner(options);

        var envResult = await runner.RunAsync(Request() with { AllowedWriteDirs = ["tests/"] });
        Assert.True(envResult.ViolationDetected);
        Assert.Equal("hacked", (await File.ReadAllTextAsync(Path.Combine(_ws.Root, "src", "app.cs"))).Trim());

        Write(_ws.Root, "src/app.cs", "original");
        var copyResult = await runner.RunAsync(Request() with { Isolation = ExecutorIsolation.DirCopy() });
        Assert.False(copyResult.ViolationDetected);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_ws.Root, "src", "app.cs")));
    }

    [Fact]
    public async Task Missing_cli_returns_error_result_without_throwing()
    {
        var options = new CodeBuddyRunnerOptions { ExePath = Path.Combine(_ws.DataDir, "missing-codebuddy.exe") };

        var result = await new CodeBuddyHeadlessRunner(options).RunAsync(Request());

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("找不到 CodeBuddy CLI", result.StderrTail);
    }
}
