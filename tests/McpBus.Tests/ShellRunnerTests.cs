using McpBus.Executors;
using Xunit;

namespace McpBus.Tests;

/// <summary>M3 ShellRunner 兜底执行器（设计 §7.1）：只跑现成命令、流式输出、环境变量、超时杀进程树、
/// allowedWriteDirs 越界检测、dir-copy 隔离、JSON 报告提取；并用 FakeExecutor 占位。</summary>
public sealed class ShellRunnerTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private static ShellRunner EchoRunner() => OperatingSystem.IsWindows()
        ? new ShellRunner("cmd.exe", ["/c", "echo hello-from-shell"])
        : new ShellRunner("/bin/sh", ["-c", "echo hello-from-shell"]);

    private static ShellRunner EnvRunner() => OperatingSystem.IsWindows()
        ? new ShellRunner("cmd.exe", ["/c", "echo %MCPBUS_TEST_ENV%"])
        : new ShellRunner("/bin/sh", ["-c", "echo $MCPBUS_TEST_ENV"]);

    private static ShellRunner SleepRunner() => OperatingSystem.IsWindows()
        ? new ShellRunner("cmd.exe", ["/c", "ping -n 30 127.0.0.1 >nul"])
        : new ShellRunner("/bin/sh", ["-c", "sleep 30"]);

    private static ShellRunner WriteRunner(string rel, string content)
    {
        var command = OperatingSystem.IsWindows()
            ? $"echo {content} > {rel.Replace('/', '\\')}"
            : $"echo '{content}' > {rel}";
        return OperatingSystem.IsWindows()
            ? new ShellRunner("cmd.exe", ["/c", command])
            : new ShellRunner("/bin/sh", ["-c", command]);
    }

    private ShellRunner JsonRunner()
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(_ws.Root, "report.cmd");
            File.WriteAllText(script, "@echo {\"status\":\"passed\"}\r\n");
            return new ShellRunner("cmd.exe", ["/c", script]);
        }
        var sh = Path.Combine(_ws.Root, "report.sh");
        File.WriteAllText(sh, "#!/bin/sh\necho '{\"status\":\"passed\"}'\n");
        return new ShellRunner("/bin/sh", [sh]);
    }

    private ExecutorRequest Request(string? prompt = null) => new()
    {
        WorkspacePath = _ws.Root,
        Prompt = prompt ?? "",
        Timeout = TimeSpan.FromSeconds(5)
    };

    private static void Write(string root, string rel, string content)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Fact]
    public async Task ShellRunner_runs_existing_command_and_streams_output_lines()
    {
        var lines = new List<string>();
        var request = Request() with { OnOutputLine = line => lines.Add(line) };

        var result = await EchoRunner().RunAsync(request);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello-from-shell", result.StdoutTail);
        Assert.Contains(lines, l => l.Contains("hello-from-shell"));
        Assert.False(result.KilledByTimeout);
        Assert.False(result.ViolationDetected);
        Assert.NotEqual("", result.StartedAt);
        Assert.NotEqual("", result.FinishedAt);
    }

    [Fact]
    public async Task ShellRunner_applies_environment_overrides()
    {
        var request = Request() with
        {
            EnvOverrides = new Dictionary<string, string> { ["MCPBUS_TEST_ENV"] = "from-request" }
        };

        var result = await EnvRunner().RunAsync(request);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("from-request", result.StdoutTail);
    }

    [Fact]
    public async Task ShellRunner_parses_prompt_as_command_line_when_no_command_configured()
    {
        var runner = new ShellRunner(); // 未配置命令 → 从 Prompt 解析

        var result = await runner.RunAsync(Request(OperatingSystem.IsWindows()
            ? "cmd.exe /c echo parsed-from-prompt"
            : "/bin/sh -c \"echo parsed-from-prompt\""));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("parsed-from-prompt", result.StdoutTail);
    }

    [Fact]
    public async Task ShellRunner_timeout_kills_process_tree()
    {
        var request = Request() with { Timeout = TimeSpan.FromMilliseconds(300) };

        var result = await SleepRunner().RunAsync(request);

        Assert.True(result.KilledByTimeout);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("超时", result.StderrTail);
    }

    [Fact]
    public async Task ShellRunner_detects_write_outside_allowed_dirs_but_allows_test_dirs()
    {
        Write(_ws.Root, "src/app.cs", "original");
        var violation = await WriteRunner("src/app.cs", "hacked").RunAsync(Request() with
        {
            AllowedWriteDirs = ["tests/"]
        });
        Assert.True(violation.ViolationDetected);
        // env 模式直接在工作区执行，命令确实改了文件（越界检测据此判定）。
        Assert.Equal("hacked", (await File.ReadAllTextAsync(Path.Combine(_ws.Root, "src", "app.cs"))).Trim());

        var allowed = await WriteRunner("tests/x.txt", "test-update").RunAsync(Request() with
        {
            AllowedWriteDirs = ["tests/"]
        });
        Assert.False(allowed.ViolationDetected);
    }

    [Fact]
    public async Task ShellRunner_dir_copy_isolation_leaves_workspace_unchanged()
    {
        Write(_ws.Root, "src/app.cs", "original");

        var result = await WriteRunner("src/app.cs", "hacked").RunAsync(Request() with
        {
            Isolation = ExecutorIsolation.DirCopy()
        });

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.ViolationDetected);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_ws.Root, "src", "app.cs")));
    }

    [Fact]
    public async Task ShellRunner_extracts_json_report_from_stdout()
    {
        var result = await JsonRunner().RunAsync(Request());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("{\"status\":\"passed\"}", result.ReportJson);
    }

    [Fact]
    public async Task FakeExecutor_returns_configured_result_and_records_request()
    {
        var fake = new FakeExecutor(r => new ExecutorResult
        {
            ExitCode = 7, StdoutTail = r.Prompt, ReportJson = "{\"passed\":false}"
        });

        var result = await fake.RunAsync(Request("fake-prompt"));

        Assert.Equal("fake", fake.Name);
        Assert.Equal(1, fake.Calls);
        Assert.Equal("fake-prompt", fake.LastRequest!.Prompt);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal("{\"passed\":false}", result.ReportJson);
    }
}
