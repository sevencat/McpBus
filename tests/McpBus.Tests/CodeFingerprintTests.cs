using McpBus.Issues;
using McpBus.Shared;
using Xunit;

namespace McpBus.Tests;

/// <summary>
/// M2 代码改动指纹检测（设计 §6.3-4 / §7.2）：
/// full/git 两种模式快照、测试目录规则、QA 期间越界修改 → QA_VIOLATION（QA_ERROR 且无 verdict）、
/// 通过后代码又改 → 关单门禁拒绝并退回 CODING、gate.useFileFingerprint=false 关闭比对。
/// </summary>
public sealed class CodeFingerprintTests : IDisposable
{
    private readonly TestWorkspace _ws = new();
    private readonly McpBusStore _store;
    private readonly FileTaskService _tasks = new();
    private readonly List<IQaRunner> _runners = new();

    public CodeFingerprintTests()
    {
        _store = new McpBusStore(Path.Combine(_ws.DataDir, "mcpbus.db"));
    }

    public void Dispose()
    {
        _store.Dispose();
        _ws.Dispose();
    }

    private BusService CreateBus(IQaRunner runner, bool allowUnregistered = true)
    {
        _runners.Add(runner);
        return new BusService(_tasks, _store, runner, _ws.DataDir, allowUnregistered);
    }

    private static void Write(string root, string rel, string content)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void Remove(string root, string rel)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(full)) File.Delete(full);
    }

    private static void InitGitRepo(string root)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = root,
            Arguments = "init -q",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        p!.WaitForExit(15000);
    }

    // ── 快照与比较（full / git） ─────────────────────────────

    [Fact]
    public void Full_snapshot_is_stable_and_detects_add_modify_remove_outside_tests()
    {
        Write(_ws.Root, "src/app.cs", "class App {}");
        Write(_ws.Root, "src/util.cs", "class Util {}");
        Write(_ws.Root, "tests/app.Tests.cs", "test");
        Write(_ws.Root, "bin/debug/out.dll", "build artifact");

        var settings = new GateSettings { FingerprintMode = CodeFingerprint.ModeFull };
        var before = CodeFingerprint.TakeSnapshot(_ws.Root, settings);
        Assert.Equal(CodeFingerprint.ModeFull, before.Mode);
        Assert.True(before.Files.ContainsKey("src/app.cs"));
        Assert.False(before.Files.ContainsKey("tests/app.Tests.cs")); // 测试文件不进指纹
        Assert.False(before.Files.ContainsKey("bin/debug/out.dll")); // 忽略构建产物

        var same = CodeFingerprint.TakeSnapshot(_ws.Root, settings);
        Assert.Equal(before.Hash, same.Hash);
        Assert.False(CodeFingerprint.Compare(before, same).Violation);

        // 测试目录/忽略目录变化不算越界
        Write(_ws.Root, "tests/app.Tests.cs", "test changed");
        Write(_ws.Root, "bin/debug/other.dll", "more artifact");
        Write(_ws.Root, "obj/x.o", "obj");
        var afterTestChange = CodeFingerprint.TakeSnapshot(_ws.Root, settings);
        Assert.False(CodeFingerprint.Compare(before, afterTestChange).Violation);
        Assert.Equal(before.Hash, afterTestChange.Hash);

        // 测试目录外：修改 / 新增 / 删除 → 越界
        Write(_ws.Root, "src/app.cs", "class App { int changed; }");
        Write(_ws.Root, "src/new.cs", "new");
        Remove(_ws.Root, "src/util.cs");
        var afterBizChange = CodeFingerprint.TakeSnapshot(_ws.Root, settings);
        var diff = CodeFingerprint.Compare(before, afterBizChange);
        Assert.True(diff.Violation);
        Assert.Contains("src/app.cs", diff.Modified);
        Assert.Contains("src/new.cs", diff.Added);
        Assert.Contains("src/util.cs", diff.Removed);
        Assert.Contains("src/app.cs", diff.Describe());
    }

    [Fact]
    public void Git_mode_uses_git_and_falls_back_to_full_without_repo()
    {
        Write(_ws.Root, "src/app.cs", "class App {}");
        var gitSettings = new GateSettings { FingerprintMode = CodeFingerprint.ModeGit };

        // 非 git 仓库 → 回退 full
        var fallback = CodeFingerprint.TakeSnapshot(_ws.Root, gitSettings);
        Assert.Equal(CodeFingerprint.ModeFull, fallback.Mode);

        // 初始化为 git 仓库 → git 模式生效，且同样检测测试目录外修改
        InitGitRepo(_ws.Root);
        var before = CodeFingerprint.TakeSnapshot(_ws.Root, gitSettings);
        Assert.Equal(CodeFingerprint.ModeGit, before.Mode);
        Assert.True(before.Files.ContainsKey("src/app.cs"));

        var same = CodeFingerprint.TakeSnapshot(_ws.Root, gitSettings);
        Assert.Equal(before.Hash, same.Hash);
        Assert.False(CodeFingerprint.Compare(before, same).Violation);

        Write(_ws.Root, "src/app.cs", "class App { changed }");
        var after = CodeFingerprint.TakeSnapshot(_ws.Root, gitSettings);
        var diff = CodeFingerprint.Compare(before, after);
        Assert.True(diff.Violation);
        Assert.Contains("src/app.cs", diff.Modified);

        // git 模式下测试目录变化仍不算越界
        var beforeTest = after;
        Write(_ws.Root, "tests/x.Tests.cs", "test");
        var afterTest = CodeFingerprint.TakeSnapshot(_ws.Root, gitSettings);
        Assert.False(CodeFingerprint.Compare(beforeTest, afterTest).Violation);
    }

    [Fact]
    public void IsTestPath_matches_test_dir_and_file_rules()
    {
        var rules = GateSettings.DefaultTestDirs;
        Assert.True(CodeFingerprint.IsTestPath("tests/a.cs", rules));
        Assert.True(CodeFingerprint.IsTestPath("sub/tests/b.cs", rules));
        Assert.True(CodeFingerprint.IsTestPath("McpBus.Tests/Foo.cs", rules));
        Assert.True(CodeFingerprint.IsTestPath("test_main.py", rules));
        Assert.True(CodeFingerprint.IsTestPath("pkg/foo_test.go", rules));
        Assert.True(CodeFingerprint.IsTestPath("tests/McpBus.Tests.csproj", rules));

        Assert.False(CodeFingerprint.IsTestPath("src/app.cs", rules));
        Assert.False(CodeFingerprint.IsTestPath("src/testing/helper.cs", rules));
        Assert.False(CodeFingerprint.IsTestPath("README.md", rules));

        // testDirs 可配置：自定义规则生效
        var custom = new List<string> { "qa_specs/" };
        Assert.True(CodeFingerprint.IsTestPath("qa_specs/x.cs", custom));
        Assert.False(CodeFingerprint.IsTestPath("tests/a.cs", custom));
    }

    [Fact]
    public void GateSettings_load_reads_settings_table_with_defaults()
    {
        var defaults = GateSettings.Load(_store);
        Assert.True(defaults.UseFileFingerprint);
        Assert.Equal(CodeFingerprint.ModeFull, defaults.FingerprintMode);
        Assert.Equal(GateSettings.DefaultTestDirs, defaults.TestDirs);

        _store.SetSetting(GateSettings.UseFileFingerprintKey, "false");
        _store.SetSetting(GateSettings.FingerprintModeKey, "git");
        _store.SetSetting(GateSettings.TestDirsKey, "specs/, checks/");

        var loaded = GateSettings.Load(_store);
        Assert.False(loaded.UseFileFingerprint);
        Assert.Equal(CodeFingerprint.ModeGit, loaded.FingerprintMode);
        Assert.Equal(["specs/", "checks/"], loaded.TestDirs);
    }

    // ── QA 期间越界修改 / 关单门禁 ───────────────────────────

    private (BusService Bus, string IssueId) ClaimTask(IQaRunner runner)
    {
        var bus = CreateBus(runner);
        Assert.True(bus.AddWorkspace(_ws.Root).Ok);
        var created = bus.CreateTask(_ws.Root, "指纹门禁任务", null, 2, "task", null, null);
        var issueId = ((CreateTaskResultData)created.Data!).Issue.Id;
        var next = bus.GetNextTask(_ws.Root, "conv-1");
        Assert.True(next.Ok);
        return (bus, issueId);
    }

    [Fact]
    public async Task Delegate_testing_modifying_non_test_file_returns_QA_VIOLATION_and_no_verdict()
    {
        Write(_ws.Root, "src/app.cs", "class App {}");
        var runner = new FakeQaRunner(req =>
        {
            // QA 执行期间越界修改测试目录外的源码
            Write(req.WorkspacePath, "src/app.cs", "class App { hacked }");
            return new QaRunOutcome("passed", "report: ok", 0, "passed");
        });
        var (bus, issueId) = ClaimTask(runner);

        var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "越界" });

        Assert.False(env.Ok);
        Assert.Equal(ErrorCodes.QaViolation, env.Error!.Code);
        Assert.NotNull(data);
        Assert.True(data!.Violation);
        Assert.Contains("src/app.cs", data.ViolatedFiles);
        Assert.Equal(RunStates.QaError, data.RunState);

        // 不产生 verdict
        Assert.Empty(_store.Verdicts(_ws.Root, issueId));
        var run = _store.GetLatestRunForIssue(_ws.Root, issueId)!;
        Assert.Equal(RunStates.QaError, run.State);
        Assert.Contains(_store.RunEvents(run.Id), e => e.Kind == RunEventKinds.QaFinished);
    }

    [Fact]
    public async Task Delegate_testing_modifying_test_dir_still_passes()
    {
        Write(_ws.Root, "src/app.cs", "class App {}");
        var runner = new FakeQaRunner(req =>
        {
            // QA 允许修改测试目录下的文件
            Write(req.WorkspacePath, "tests/app.Tests.cs", "// updated test");
            return new QaRunOutcome("passed", "report: ok", 0, "passed");
        });
        var (bus, issueId) = ClaimTask(runner);

        var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "测试修改" });

        Assert.True(env.Ok);
        Assert.Equal("passed", data!.Status);
        Assert.False(data.Violation);
        var run = _store.GetLatestRunForIssue(_ws.Root, issueId)!;
        Assert.Equal(RunStates.QaPassed, run.State);
        Assert.NotEmpty(run.BuildHash);
        Assert.Single(_store.Verdicts(_ws.Root, issueId));
    }

    [Fact]
    public async Task Close_task_rejected_when_code_changed_after_qa_passed()
    {
        Write(_ws.Root, "src/app.cs", "class App {}");
        var runner = new FakeQaRunner(_ => new QaRunOutcome("passed", "report: ok", 0, "passed"));
        var (bus, issueId) = ClaimTask(runner);

        var (env, _) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "通过" });
        Assert.True(env.Ok);

        // QA 通过后业务代码又被修改 → 关单被拒并退回 CODING
        Write(_ws.Root, "src/app.cs", "class App { modified after qa }");
        var rejected = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "想关单").Data!;
        Assert.False(rejected.Closed);
        Assert.True(rejected.Rejected);
        Assert.Contains("delegate_testing", rejected.Reason);

        var run = _store.GetLatestRunForIssue(_ws.Root, issueId)!;
        Assert.Equal(RunStates.Coding, run.State);
        Assert.Equal("", run.BuildHash);
        Assert.NotEqual("closed", _tasks.ShowTask(_ws.Root, issueId)!.Status);

        // 重新 delegate_testing 通过后即可关单
        var (env2, data2) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "重新测试" });
        Assert.True(env2.Ok);
        Assert.Equal(RunStates.QaPassed, data2!.RunState);
        var closed = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "重新通过后关单").Data!;
        Assert.True(closed.Closed);
        Assert.False(closed.Rejected);
    }

    [Fact]
    public async Task Use_file_fingerprint_false_disables_comparison()
    {
        Write(_ws.Root, "src/app.cs", "class App {}");
        _store.SetSetting(GateSettings.UseFileFingerprintKey, "false");
        var runner = new FakeQaRunner(req =>
        {
            Write(req.WorkspacePath, "src/app.cs", "class App { changed }");
            return new QaRunOutcome("passed", "report: ok", 0, "passed");
        });
        var (bus, issueId) = ClaimTask(runner);

        // 关闭文件比对后，QA 期间改动非测试文件不再判越界
        var (env, data) = await bus.DelegateTestingAsync(new DelegateTestingArgs { WorkspacePath = _ws.Root, FeatureSummary = "关闭比对" });
        Assert.True(env.Ok);
        Assert.False(data!.Violation);
        Assert.Equal(RunStates.QaPassed, data.RunState);
        Assert.Equal("", _store.GetLatestRunForIssue(_ws.Root, issueId)!.BuildHash);

        // 也没有 build_hash，关单前不做指纹比对
        Write(_ws.Root, "src/app.cs", "class App { changed again }");
        var closed = (CloseTaskResultData)bus.CloseTask(_ws.Root, issueId, "关单").Data!;
        Assert.True(closed.Closed);
    }
}
