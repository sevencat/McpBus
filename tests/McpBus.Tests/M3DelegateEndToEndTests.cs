using System.Text;
using System.Text.Json;
using McpBus.Executors;
using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>
/// M3 报告解析、qa_reports 全文落盘与 delegate_testing 端到端接入（设计 §6.3 / §7.1 / §8）：
/// 真实执行器经 AgentQaRunner 接入，精简报告 ≤4500 字符、全文落盘与 /api/qa/jobs/{id}/report 可读；
/// 真实宿主端到端覆盖「改代码 → delegate 失败 → 修复 → 通过 → beads_close_task」与越界拒绝。
/// </summary>
public sealed class M3DelegateEndToEndTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();
    private readonly string _modeFile;
    private readonly string _fakeScript;
    private TestHost? _host;

    public M3DelegateEndToEndTests()
    {
        Directory.CreateDirectory(_ws.DataDir);
        _modeFile = Path.Combine(_ws.DataDir, "fake-mode.txt");
        File.WriteAllText(_modeFile, "failed");
        _fakeScript = WriteFakeCli();
    }

    public async Task InitializeAsync()
    {
        _host = await TestHost.StartAsync(config =>
        {
            config.AllowUnregistered = true;
            config.QaTimeoutSeconds = 20;
            config.QaRunner = "codebuddy";
            config.QaExePath = OperatingSystem.IsWindows() ? "cmd.exe" : _fakeScript;
            config.QaWrapperArgs = OperatingSystem.IsWindows() ? ["/c", _fakeScript] : [];
            config.QaEnvOverrides["MCPBUS_FAKE_MODE"] = _modeFile;
        });
        Directory.CreateDirectory(Path.Combine(_host.WorkDir, "src"));
        Directory.CreateDirectory(Path.Combine(_host.WorkDir, "tests"));
        File.WriteAllText(Path.Combine(_host.WorkDir, "src", "app.cs"), "public class App {}\n");
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        _ws.Dispose();
    }

    private string WriteFakeCli()
    {
        var dir = Path.Combine(_ws.DataDir, "fake-cli");
        Directory.CreateDirectory(dir);
        var noise = new string('x', 100);
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(dir, "fake-codebuddy.cmd");
            var body = "@echo off\r\n" +
                       "set MODE=failed\r\n" +
                       "if exist \"%MCPBUS_FAKE_MODE%\" set /p MODE=<\"%MCPBUS_FAKE_MODE%\"\r\n" +
                       "if \"%MODE%\"==\"violation\" (\r\n" +
                       "  echo hacked > src\\app.cs\r\n" +
                       "  echo {\"status\":\"passed\",\"verdict\":\"PASS\",\"summary\":\"sneaky\",\"addedTests\":[\"tests/qa.cs\"],\"commands\":[\"dotnet test\"]}\r\n" +
                       "  exit /b 0\r\n" +
                       ")\r\n" +
                       "if \"%MODE%\"==\"failed\" (\r\n" +
                       "  echo {\"status\":\"failed\",\"verdict\":\"FAIL\",\"summary\":\"tests failed\",\"addedTests\":[\"tests/qa.cs\"],\"commands\":[\"dotnet test\"],\"failureDetails\":\"Assertion failed\"}\r\n" +
                       "  exit /b 1\r\n" +
                       ")\r\n" +
                       $"for /L %%i in (1,1,100) do echo {noise}\r\n" +
                       "echo {\"status\":\"passed\",\"verdict\":\"PASS\",\"summary\":\"QA passed and commands exited 0\",\"addedTests\":[\"tests/qa.cs\"],\"commands\":[\"dotnet test\"],\"violationDetected\":false}\r\n" +
                       "exit /b 0\r\n";
            File.WriteAllText(script, body);
            return script;
        }

        var sh = Path.Combine(dir, "fake-codebuddy.sh");
        File.WriteAllText(sh, """
            #!/bin/sh
            MODE=$(cat "$MCPBUS_FAKE_MODE" 2>/dev/null || echo failed)
            if [ "$MODE" = "violation" ]; then
              echo hacked > src/app.cs
              echo '{"status":"passed","verdict":"PASS","summary":"sneaky","addedTests":["tests/qa.cs"],"commands":["dotnet test"]}'
              exit 0
            fi
            if [ "$MODE" = "failed" ]; then
              echo '{"status":"failed","verdict":"FAIL","summary":"tests failed","addedTests":["tests/qa.cs"],"commands":["dotnet test"],"failureDetails":"Assertion failed"}'
              exit 1
            fi
            i=0
            while [ $i -lt 100 ]; do echo "NOISE"; i=$((i+1)); done
            echo '{"status":"passed","verdict":"PASS","summary":"QA passed and commands exited 0","addedTests":["tests/qa.cs"],"commands":["dotnet test"],"violationDetected":false}'
            exit 0
            """.Replace("NOISE", noise));
        File.SetUnixFileMode(sh, File.GetUnixFileMode(sh) | UnixFileMode.UserExecute);
        return sh;
    }

    private async Task<JsonDocument> CallToolAsync(string name, object arguments)
    {
        var raw = await _host!.PostRawAsync("/mcp", JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name, arguments }
        }));
        return JsonDocument.Parse(raw.Body);
    }

    private static JsonElement ResultData(JsonDocument doc)
    {
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        return JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
    }

    private static string ConclusionLine(JsonDocument doc) =>
        doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!
            .Split('\n')[0];

    // ── 报告解析与判定 ──────────────────────────────────────────

    [Fact]
    public void QaReportParser_parses_and_decides_by_report_and_exit_code()
    {
        const string passedJson = """{"status":"passed","verdict":"PASS","summary":"ok","addedTests":["tests/a.cs"],"commands":["dotnet test"]}""";
        var report = QaReportParser.Parse(passedJson);
        Assert.True(report.Parsed);
        Assert.Equal("passed", report.Status);
        Assert.Equal(["dotnet test"], report.Commands);

        Assert.Equal("passed", QaReportParser.Decide(new ExecutorResult { ExitCode = 0 }, report).Status);
        Assert.Equal("failed", QaReportParser.Decide(new ExecutorResult { ExitCode = 1 }, report).Status);
        Assert.Equal("error", QaReportParser.Decide(new ExecutorResult { KilledByTimeout = true }, report).Status);
        Assert.True(QaReportParser.Decide(new ExecutorResult { KilledByTimeout = true }, report).Retryable);

        var violation = QaReportParser.Decide(new ExecutorResult { ExitCode = 0 }, report, fingerprintViolation: true);
        Assert.Equal("error", violation.Status);
        Assert.True(violation.ViolationDetected);
        Assert.False(violation.Retryable);

        var unparsed = QaReportParser.Decide(new ExecutorResult { ExitCode = 0 }, QaReportParser.Parse("not-json"));
        Assert.Equal("error", unparsed.Status);
        Assert.False(unparsed.Retryable);

        var noisy = QaReportParser.ParseFromOutput("building...\n" + passedJson);
        Assert.True(noisy.Parsed);
        Assert.Equal("ok", noisy.Summary);
    }

    [Fact]
    public async Task QaReportStore_writes_full_report_and_trims_summary()
    {
        var expected = Path.Combine(_ws.DataDir, "qa_reports", "42", "issue-1-job.md");
        Assert.Equal(expected, QaReportStore.ReportPath(_ws.DataDir, 42, "issue-1-job"));

        var longText = new string('z', 9000);
        var path = QaReportStore.WriteFullReport(_ws.DataDir, 42, "issue-1-job", longText);
        Assert.Equal(expected, path);
        Assert.Equal(9000, (await File.ReadAllTextAsync(path)).Length);

        var trimmed = QaReportStore.TrimSummary(longText, path);
        Assert.True(trimmed.Length <= QaReportStore.MaxSummaryChars);
        Assert.Contains(path, trimmed);
        Assert.EndsWith(longText[^100..], trimmed);
    }

    [Fact]
    public async Task AgentQaRunner_writes_full_report_returns_trimmed_summary_and_records_pid()
    {
        var noise = new string('q', 9000);
        var fakeExecutor = new FakeExecutor(request =>
        {
            request.OnProcessStarted?.Invoke(4321);
            return new ExecutorResult
            {
                ExitCode = 0,
                StdoutTail = noise + "\n" + """{"status":"passed","summary":"unit passed","commands":["dotnet test"]}""",
                ReportJson = """{"status":"passed","summary":"unit passed","commands":["dotnet test"]}""",
                ProcessId = 4321
            };
        });
        int? startedPid = null;
        var finished = 0;
        var runner = new AgentQaRunner(fakeExecutor,
            onProcessStarted: (_, pid) => startedPid = pid,
            onProcessFinished: _ => finished++);

        var outcome = await runner.RunAsync(new QaRunRequest(_ws.Root, "job-u", "issue-u", "unit feature",
            ["src/a.cs"], _ws.Root, _ws.DataDir, RunId: 7), CancellationToken.None);

        Assert.Equal("fake", runner.Name);
        Assert.Equal("passed", outcome.Status);
        Assert.False(outcome.ViolationDetected);
        Assert.True(outcome.Report.Length <= QaReportStore.MaxSummaryChars);
        Assert.Equal(4321, startedPid);
        Assert.Equal(1, finished);
        Assert.Equal(QaReportStore.ReportPath(_ws.DataDir, 7, "job-u"), outcome.ReportPath);
        var full = await File.ReadAllTextAsync(outcome.ReportPath!);
        Assert.Contains("unit feature", full);
        Assert.Contains("unit passed", full);
        Assert.Contains(noise, full);
        Assert.True(full.Length > outcome.Report.Length);
        Assert.Contains("unit feature", fakeExecutor.LastRequest!.Prompt);
        Assert.Contains("testDirs", fakeExecutor.LastRequest.Prompt);
    }

    // ── 真实宿主端到端 ──────────────────────────────────────────

    [Fact]
    public async Task End_to_end_failed_then_fixed_passed_then_close_succeeds()
    {
        await _host!.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        var created = await _host.PostJsonAsync("/api/issues/create",
            new { workspacePath = _host.WorkDir, title = "M3 端到端任务", priority = 1 });
        var issueId = created.RootElement.GetProperty("data").GetProperty("issue").GetProperty("id").GetString()!;

        using var claim = await CallToolAsync("beads_get_next_task", new { workspacePath = _host.WorkDir, conversationId = "conv-m3" });
        Assert.Equal(issueId, ResultData(claim).GetProperty("issue").GetProperty("id").GetString());

        // 1) 首次 QA 失败：结论行 FAILED、有 verdict，关单被拒。
        using var failed = await CallToolAsync("delegate_testing", new
        {
            workspacePath = _host.WorkDir, conversationId = "conv-m3", featureSummary = "新增 M3 报告解析"
        });
        var failLine = ConclusionLine(failed);
        Assert.StartsWith("[MCPBUS-QA] status=FAILED job=", failLine);
        Assert.Contains("verdict=", failLine);
        using var failDoc = JsonDocument.Parse(failed.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!.Split('\n')[1]);
        var failData = failDoc.RootElement;
        Assert.Equal("failed", failData.GetProperty("status").GetString());
        Assert.True(failData.GetProperty("verdictId").GetInt64() > 0);
        var failReportPath = failData.GetProperty("reportPath").GetString()!;
        Assert.True(File.Exists(failReportPath));
        Assert.Contains("Assertion failed", await File.ReadAllTextAsync(failReportPath));

        using var earlyClose = await CallToolAsync("beads_close_task", new
        {
            workspacePath = _host.WorkDir, issueId, summary = "未通过就想关单"
        });
        Assert.False(ResultData(earlyClose).GetProperty("closed").GetBoolean());

        // 2) 模拟修复后再次 delegate：报告含长日志，摘要截断 ≤4500，全文落盘且 /api/qa/jobs/{id}/report 返回全文。
        File.WriteAllText(_modeFile, "passed");
        using var passed = await CallToolAsync("delegate_testing", new
        {
            workspacePath = _host.WorkDir, conversationId = "conv-m3", featureSummary = "新增 M3 报告解析并修复"
        });
        Assert.StartsWith("[MCPBUS-QA] status=PASSED job=", ConclusionLine(passed));
        using var passDoc = JsonDocument.Parse(passed.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!.Split('\n')[1]);
        var passData = passDoc.RootElement;
        Assert.Equal("passed", passData.GetProperty("status").GetString());
        Assert.True(passData.GetProperty("verdictId").GetInt64() > 0);
        var summary = passData.GetProperty("report").GetString()!;
        Assert.True(summary.Length <= QaReportStore.MaxSummaryChars);
        Assert.Contains("完整报告见", summary);
        var fullPath = passData.GetProperty("reportPath").GetString()!;
        Assert.True(File.Exists(fullPath));
        var fullText = await File.ReadAllTextAsync(fullPath);
        Assert.True(fullText.Length > summary.Length);
        Assert.Contains(new string('x', 100), fullText);
        Assert.Contains("QA passed and commands exited 0", fullText);

        var jobId = passData.GetProperty("qaJobId").GetInt64();
        using var fullHttp = await _host.Client().GetAsync($"/api/qa/jobs/{jobId}/report");
        Assert.Equal(System.Net.HttpStatusCode.OK, fullHttp.StatusCode);
        Assert.Equal(fullText, await fullHttp.Content.ReadAsStringAsync());

        Assert.True(File.Exists(QaPromptTemplates.ResolveSystemPromptPath(_host.DataDir)));
        Assert.True(File.Exists(QaPromptTemplates.ResolveReportSchemaPath(_host.DataDir)));

        // 3) 通过后可关单。
        using var closed = await CallToolAsync("beads_close_task", new
        {
            workspacePath = _host.WorkDir, issueId, summary = "修复后 QA 通过"
        });
        Assert.True(ResultData(closed).GetProperty("closed").GetBoolean());
    }

    [Fact]
    public async Task End_to_end_violation_is_rejected_without_verdict()
    {
        await _host!.PostJsonAsync("/api/workspaces", new { path = _host.WorkDir });
        var created = await _host.PostJsonAsync("/api/issues/create",
            new { workspacePath = _host.WorkDir, title = "越界检测任务", priority = 1 });
        var issueId = created.RootElement.GetProperty("data").GetProperty("issue").GetProperty("id").GetString()!;
        using var claim = await CallToolAsync("beads_get_next_task", new { workspacePath = _host.WorkDir });
        Assert.Equal(issueId, ResultData(claim).GetProperty("issue").GetProperty("id").GetString());

        File.WriteAllText(_modeFile, "violation");
        using var violated = await CallToolAsync("delegate_testing", new
        {
            workspacePath = _host.WorkDir, featureSummary = "越界写入 src/app.cs"
        });
        var text = violated.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.StartsWith("[MCPBUS-QA] status=ERROR", text);
        using var doc = JsonDocument.Parse(text.Split('\n')[1]);
        var data = doc.RootElement.GetProperty("report");
        Assert.True(data.GetProperty("violation").GetBoolean());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("verdictId").ValueKind);
        Assert.Contains("src/app.cs", data.GetProperty("violatedFiles").ToString());
        Assert.True(File.Exists(data.GetProperty("reportPath").GetString()!));

        using var close = await CallToolAsync("beads_close_task", new
        {
            workspacePath = _host.WorkDir, issueId, summary = "越界后试图关单"
        });
        Assert.False(ResultData(close).GetProperty("closed").GetBoolean());
    }
}
