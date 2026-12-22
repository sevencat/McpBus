using McpBus.Executors;
using Xunit;

namespace McpBus.Tests;

/// <summary>M3 ClineRunner（设计 §7.1 / §2.3）：cline -y、隔离 CLINE_DIR 与基础 profile 复制、
/// 成功清理/失败保留最多 1 天、超时杀进程树、未安装不崩溃、dir-copy/env 隔离与越界检测。</summary>
public sealed class ClineRunnerTests : IDisposable
{
    private readonly TestWorkspace _ws = new();

    public void Dispose() => _ws.Dispose();

    private static void Write(string root, string rel, string content)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private ExecutorRequest Request(string? prompt = "QA: run tests", string? jobId = "cline-job-1") => new()
    {
        WorkspacePath = _ws.Root,
        JobId = jobId ?? "",
        Prompt = prompt ?? "",
        Timeout = TimeSpan.FromSeconds(8)
    };

    private ClineRunnerOptions Options(string windowsBody, string linuxBody, string? sessionRoot = null,
        string? baseProfile = null)
    {
        Directory.CreateDirectory(_ws.DataDir);
        var scriptDir = Path.Combine(_ws.DataDir, "fake-cline");
        Directory.CreateDirectory(scriptDir);
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(scriptDir, "fake-cline.cmd");
            File.WriteAllText(script, "@echo off\r\n" + windowsBody.Replace("\n", "\r\n"));
            return new ClineRunnerOptions
            {
                ExePath = "cmd.exe",
                WrapperArgs = ["/c", script],
                SessionRoot = sessionRoot ?? Path.Combine(_ws.DataDir, "sessions"),
                BaseProfileDir = baseProfile ?? Path.Combine(_ws.DataDir, "cline-base")
            };
        }
        var sh = Path.Combine(scriptDir, "fake-cline.sh");
        File.WriteAllText(sh, "#!/bin/sh\n" + linuxBody);
        File.SetUnixFileMode(sh, File.GetUnixFileMode(sh) | UnixFileMode.UserExecute);
        return new ClineRunnerOptions
        {
            ExePath = sh,
            SessionRoot = sessionRoot ?? Path.Combine(_ws.DataDir, "sessions"),
            BaseProfileDir = baseProfile ?? Path.Combine(_ws.DataDir, "cline-base")
        };
    }

    [Fact]
    public void ResolveExe_finds_cline_on_path_or_fallback()
    {
        var dir = Path.Combine(_ws.DataDir, "shims");
        Directory.CreateDirectory(dir);
        var exeName = OperatingSystem.IsWindows() ? "cline.cmd" : "cline";
        var exe = Path.Combine(dir, exeName);
        File.WriteAllText(exe, "@echo off\n");

        Assert.Equal(Path.GetFullPath(exe), ClineRunner.ResolveExe("", "", dir));
        Assert.Throws<FileNotFoundException>(() => ClineRunner.ResolveExe("", "", _ws.DataDir));
        var fallback = Path.Combine(_ws.DataDir, "custom-cline.cmd");
        File.WriteAllText(fallback, "@echo off\n");
        Assert.Equal(Path.GetFullPath(fallback), ClineRunner.ResolveExe("", fallback, _ws.DataDir));
    }

    [Fact]
    public async Task Fake_cline_receives_args_CLINE_DIR_and_base_profile_then_cleans_session()
    {
        var baseProfile = Path.Combine(_ws.DataDir, "cline-base");
        Write(baseProfile, "settings.json", "{\"model\":\"deepseek\"}");
        Write(baseProfile, "cache/ignored.bin", "junk");

        var capture = Path.Combine(_ws.DataDir, "capture.txt");
        var options = Options(
            "echo %* > \"%CLINE_CAPTURE%\"\n" +
            "echo %CLINE_DIR% >> \"%CLINE_CAPTURE%\"\n" +
            "echo %MCPBUS_JOB% >> \"%CLINE_CAPTURE%\"\n" +
            "echo cline-working\n" +
            "echo {\"status\":\"passed\",\"verdict\":\"PASS\"}\n",
            "echo \"$*\" > \"$CLINE_CAPTURE\"\n" +
            "echo \"$CLINE_DIR\" >> \"$CLINE_CAPTURE\"\n" +
            "echo \"$MCPBUS_JOB\" >> \"$CLINE_CAPTURE\"\n" +
            "echo cline-working\n" +
            "echo '{\"status\":\"passed\",\"verdict\":\"PASS\"}'\n",
            baseProfile: baseProfile);

        var lines = new List<string>();
        var result = await new ClineRunner(options).RunAsync(Request() with
        {
            OnOutputLine = l => lines.Add(l),
            EnvOverrides = new Dictionary<string, string> { ["CLINE_CAPTURE"] = capture, ["CLINE_DIR"] = "should-be-overridden" }
        });

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.KilledByTimeout);
        Assert.False(result.ViolationDetected);
        Assert.Equal("{\"status\":\"passed\",\"verdict\":\"PASS\"}", result.ReportJson);
        Assert.Contains("cline-working", result.StdoutTail);
        Assert.Contains(lines, l => l.Contains("cline-working"));

        var captured = (await File.ReadAllLinesAsync(capture)).Select(l => l.Trim()).ToList();
        Assert.Equal(3, captured.Count);
        Assert.Contains("-y", captured[0]);
        Assert.Contains("QA: run tests", captured[0]);
        Assert.StartsWith(Path.Combine(_ws.DataDir, "sessions", "cline-job-1"), captured[1]);
        Assert.Equal("cline-job-1", captured[2]);
        Assert.False(Directory.Exists(captured[1])); // 成功后清理隔离目录
        Assert.Empty(Directory.GetDirectories(Path.Combine(_ws.DataDir, "sessions")));
    }

    [Fact]
    public async Task Failure_preserves_session_dir_with_expiry_and_cleanup_expired_removes_it()
    {
        var options = Options(
            "echo {\"status\":\"failed\"}\nexit /b 2\n",
            "echo '{\"status\":\"failed\"}'\nexit 2\n");
        var runner = new ClineRunner(options);

        var result = await runner.RunAsync(Request(jobId: "failed-job"));
        Assert.Equal(2, result.ExitCode);
        Assert.False(result.KilledByTimeout);
        Assert.Equal("{\"status\":\"failed\"}", result.ReportJson);

        var sessionDir = Path.Combine(_ws.DataDir, "sessions", "failed-job");
        Assert.True(Directory.Exists(sessionDir));
        var marker = Path.Combine(sessionDir, ".mcpbus-keep-until");
        Assert.True(File.Exists(marker));
        Assert.True(DateTimeOffset.Parse((await File.ReadAllTextAsync(marker)).Trim()) > DateTimeOffset.UtcNow);

        // 将过期时间改到过去，下一次运行应自动清理。
        await File.WriteAllTextAsync(marker, DateTimeOffset.UtcNow.AddDays(-2).ToString("O"));
        Assert.Equal(1, runner.CleanupExpiredSessions());
        Assert.False(Directory.Exists(sessionDir));
    }

    [Fact]
    public async Task Timeout_kills_process_tree_and_preserves_session()
    {
        var marker = Path.Combine(_ws.DataDir, "started.txt");
        var options = Options(
            "echo started > \"%CLINE_MARKER%\"\nping -n 30 127.0.0.1 >nul\necho finished > \"%CLINE_MARKER%\"\n",
            "echo started > \"$CLINE_MARKER\"\nsleep 30\necho finished > \"$CLINE_MARKER\"\n");

        var result = await new ClineRunner(options).RunAsync(Request(jobId: "timeout-job") with
        {
            Timeout = TimeSpan.FromMilliseconds(400),
            EnvOverrides = new Dictionary<string, string> { ["CLINE_MARKER"] = marker }
        });

        Assert.True(result.KilledByTimeout);
        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("超时", result.StderrTail);
        Assert.Equal("started", (await File.ReadAllTextAsync(marker)).Trim());
        Assert.True(Directory.Exists(Path.Combine(_ws.DataDir, "sessions", "timeout-job")));
    }

    [Fact]
    public async Task Missing_cline_returns_clear_error_without_throwing()
    {
        var options = new ClineRunnerOptions
        {
            ExePath = Path.Combine(_ws.DataDir, "missing-cline.exe"),
            SessionRoot = Path.Combine(_ws.DataDir, "sessions")
        };

        var result = await new ClineRunner(options).RunAsync(Request());

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("找不到 Cline CLI", result.StderrTail);
        Assert.False(Directory.Exists(options.SessionRoot));
    }

    [Fact]
    public async Task Env_mode_detects_violation_and_dir_copy_cleans_temp_workspace()
    {
        Write(_ws.Root, "src/app.cs", "original");
        var copyDirFile = Path.Combine(_ws.DataDir, "copy-dir.txt");
        var options = Options(
            "echo %CD% > \"%CLINE_COPY_FILE%\"\necho hacked > src\\app.cs\necho {\"status\":\"passed\"}\n",
            "pwd > \"$CLINE_COPY_FILE\"\necho hacked > src/app.cs\necho '{\"status\":\"passed\"}'\n");
        var runner = new ClineRunner(options);

        var env = await runner.RunAsync(Request() with { AllowedWriteDirs = ["tests/"] });
        Assert.True(env.ViolationDetected);
        Assert.Equal("hacked", (await File.ReadAllTextAsync(Path.Combine(_ws.Root, "src", "app.cs"))).Trim());

        Write(_ws.Root, "src/app.cs", "original");
        var copy = await runner.RunAsync(Request() with
        {
            Isolation = ExecutorIsolation.DirCopy(),
            EnvOverrides = new Dictionary<string, string> { ["CLINE_COPY_FILE"] = copyDirFile }
        });

        Assert.False(copy.ViolationDetected);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(_ws.Root, "src", "app.cs")));
        var copiedDir = (await File.ReadAllTextAsync(copyDirFile)).Trim();
        Assert.NotEqual(Path.GetFullPath(_ws.Root), copiedDir);
        Assert.False(Directory.Exists(copiedDir)); // dir-copy 临时副本已清理
    }

    [Fact]
    public async Task Fake_cline_truncates_tail_to_4500_chars()
    {
        var noise = new string('y', 100);
        var options = Options(
            $"for /L %%i in (1,1,60) do echo {noise}\n",
            $"i=0; while [ $i -lt 60 ]; do echo {noise}; i=$((i+1)); done\n");

        var result = await new ClineRunner(options).RunAsync(Request());

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.StdoutTail.Length <= 4500);
        Assert.Contains(noise, result.StdoutTail);
    }
}
