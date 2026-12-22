using System.Text.Json;
using BeadSharp.Core.Model;
using BeadSharp.Core.Support;
using McpBus.Issues;

namespace McpBus.Shared;

/// <summary>
/// McpBus 业务服务：工作区解析、任务（内嵌 BeadSharp Core）、QA 委托（delegate_testing）与关单门禁。
/// 同时供 <c>/mcp</c> 工具调用与 <c>/api/issues/*</c>、<c>/api/qa/*</c> 使用（同一套状态）。
/// 注意：代码不直接读写 <c>.bdsharp/</c>，只经 <see cref="ITaskService"/>（内嵌 Core）。
/// </summary>
public sealed class BusService : IDisposable
{
    private readonly ITaskService _tasks;
    private readonly McpBusStore _store;
    private readonly IQaRunner _qa;
    private readonly bool _allowUnregistered;
    private readonly WorkspaceGate _workspaceGate = new();
    private readonly AlertHub _alerts = new();
    private readonly string _workspacePath;

    public BusService(ITaskService tasks, McpBusStore store, IQaRunner qa, string dataDir, bool allowUnregistered = false,
        string workspacePath = "")
    {
        _tasks = tasks;
        _store = store;
        _qa = qa;
        DataDir = dataDir;
        _allowUnregistered = allowUnregistered;
        _workspacePath = workspacePath;
    }

    public string DataDir { get; }
    public McpBusStore Store => _store;
    /// <summary>需要人工介入的告警流（QA_UNAVAILABLE / BLOCKED），供 SSE <c>/api/events</c> 订阅。</summary>
    public AlertHub Alerts => _alerts;
    /// <summary>工作区写锁（按规范路径，同工作区 QA/关单/认领串行）。</summary>
    public WorkspaceGate WorkspaceGate => _workspaceGate;

    public Envelope AddWorkspace(string? path, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return Envelope.Fail(ErrorCodes.InvalidArgument, "path 不能为空");
        var full = McpBusStore.NormalizePath(path);
        if (!Directory.Exists(full)) return Envelope.Fail(ErrorCodes.WorkspaceUnknown, $"目录不存在: {full}");
        var workspace = _tasks.Resolve(full, createIfMissing: true);
        _store.AddWorkspace(full, displayName ?? Path.GetFileName(full));
        return Envelope.Success(WorkspaceOf(workspace));
    }

    public Envelope ListWorkspaces()
    {
        var list = _store.ListWorkspaces();
        foreach (var w in list)
        {
            try
            {
                var resolved = _tasks.Resolve(w.Path, createIfMissing: false);
                w.BeadsDir = resolved.BeadsDir;
                w.DatabasePath = resolved.DatabasePath;
                w.Prefix = resolved.Prefix;
                if (string.IsNullOrEmpty(w.Project)) w.Project = resolved.ProjectName;
            }
            catch
            {
                // 目录已被删除的登记项：保留记录，字段留空。
            }
        }
        return Envelope.Success(list);
    }

    /// <summary>M2 阻塞项服务（由宿主注入；用于状态暴露与自动推进门控）。</summary>
    public BlockerService? Blockers { get; set; }

    /// <summary>M5 自动推进调度器（由宿主注入；注入后 /api/orchestrate/advance 走真实评估）。</summary>
    public AutoAdvanceScheduler? AutoAdvance { get; set; }

    /// <summary>M4 QA 阶段 MCP 配置生成器（由宿主注入；缺省时仍生成空 mcpServers 防全局泄漏）。</summary>
    public IQaMcpConfigProvider? QaMcpConfigProvider { get; set; }

    private const string OrchestrateModeKey = "orchestrate.mode";
    private const string DeskAutoContinueKey = "desk.autoContinue";

    /// <summary>自动推进模式：off / suggest / auto；缺省 on（即 auto，§14 决定 7）。</summary>
    public string GetAutoAdvanceMode() => AutoAdvanceModes.Normalize(_store.GetSetting(OrchestrateModeKey));

    public Envelope SetAutoAdvanceMode(string? mode)
    {
        var normalized = AutoAdvanceModes.Normalize(mode);
        _store.SetSetting(OrchestrateModeKey, normalized);
        return Envelope.Success(new OrchestrateModeData { Mode = normalized });
    }

    /// <summary>Desk 原 autoContinue 开关：保留但默认关闭，避免与 McpBus 自动推进双路推送打架（§14 待确认 2）。</summary>
    public bool GetDeskAutoContinue() =>
        string.Equals(_store.GetSetting(DeskAutoContinueKey), "true", StringComparison.OrdinalIgnoreCase);

    public Envelope SetDeskAutoContinue(bool enabled)
    {
        _store.SetSetting(DeskAutoContinueKey, enabled ? "true" : "false");
        return Envelope.Success(new DeskAutoContinueData { DeskAutoContinue = enabled });
    }

    /// <summary>把 IDE cwd 向上解析到工作区根路径（不创建 .bdsharp）；无法解析时返回 null。</summary>
    public string? ResolveWorkspaceRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return _tasks.Resolve(path, createIfMissing: false).RootPath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只读获取 ready 任务（suggest 模式使用，不认领）。</summary>
    public IReadOnlyList<Issue> ReadyTasks(string root, int limit = 1)
    {
        try
        {
            return _tasks.ReadyTasks(root, limit);
        }
        catch
        {
            return [];
        }
    }

    public Envelope Status()
    {
        var workspaces = (List<WorkspaceDto>)ListWorkspaces().Data!;
        var stats = new List<WorkspaceStatsDto>();
        foreach (var w in workspaces)
        {
            try
            {
                var s = _tasks.GetStats(w.Path);
                stats.Add(new WorkspaceStatsDto
                {
                    Path = w.Path, Ready = s.Ready, InProgress = s.InProgress, Blocked = s.Blocked, Closed = s.Closed, Total = s.Total
                });
            }
            catch
            {
                stats.Add(new WorkspaceStatsDto { Path = w.Path });
            }
        }
        var blockers = Blockers?.Active() ?? [];
        return Envelope.Success(new StatusData
        {
            DataDir = DataDir, Workspaces = workspaces, Stats = stats,
            Blockers = blockers, BlockerCount = blockers.Count
        });
    }

    public Envelope GetNextTask(string? workspacePath, string? conversationId = null, string? actor = null)
    {
        if (!TryResolveWorkspace(workspacePath, out var ws, out var error)) return error!;
        // 设计 §7.2-3：QA 运行期间整个工作区处于写锁内，不允许并行认领。
        using var lease = _workspaceGate.TryAcquire(ws!.RootPath);
        if (lease is null) return Envelope.Fail(new ApiError(ErrorCodes.QaBusy, "工作区 QA 运行中，暂不能领取新任务，请稍后重试。", true));
        var conv = conversationId?.Trim() ?? "";
        try
        {
            // 幂等：同一 conversation 已有活动 Run 时直接返回它（不产生第二条 Run，也不重复 claim）。
            var existing = ActiveRunForConversation(ws!.RootPath, conv);
            if (existing is not null)
            {
                var issue = _tasks.ShowTask(ws.RootPath, existing.IssueId);
                if (issue is not null)
                {
                    return Envelope.Success(new NextTaskData
                    {
                        Issue = IssueBriefDto.From(issue),
                        Blocked = new List<IssueBriefDto>(),
                        RunId = existing.RunKey,
                        RunState = existing.State
                    });
                }
            }

            var result = _tasks.GetNextTask(ws.RootPath, actor);
            if (result.Issue is null)
            {
                var blocked = result.Blocked.Select(IssueBriefDto.From).ToList();
                return Envelope.Fail(new ApiError(ErrorCodes.NoReadyTask,
                    blocked.Count > 0
                        ? $"没有可领取的任务；当前阻塞项 {blocked.Count} 个（先完成前置任务）。"
                        : "没有可领取的任务（队列为空）。", false));
            }

            RunRecord run;
            try
            {
                run = _store.CreateRun(ws.RootPath, result.Issue.Id, conv, actor ?? "");
            }
            catch (InvalidOperationException)
            {
                // 并发/残留活动 Run：幂等返回它（若仍存在），否则按通用错误返回。
                var active = ActiveRunForConversation(ws.RootPath, conv) ?? _store.GetActiveRun(ws.RootPath);
                if (active is null) throw;
                var issue = _tasks.ShowTask(ws.RootPath, active.IssueId) ?? result.Issue;
                return Envelope.Success(new NextTaskData
                {
                    Issue = IssueBriefDto.From(issue),
                    Blocked = new List<IssueBriefDto>(),
                    RunId = active.RunKey,
                    RunState = active.State
                });
            }

            return Envelope.Success(new NextTaskData
            {
                Issue = IssueBriefDto.From(result.Issue),
                Blocked = result.Blocked.Select(IssueBriefDto.From).ToList(),
                RunId = run.RunKey,
                RunState = run.State
            });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    /// <summary>活动 Run 解析：按 conversationId（精确）优先；未指定时取工作区最新活动 Run。</summary>
    private RunRecord? ActiveRunForConversation(string workspace, string conversationId)
    {
        var runs = _store.ListRuns(workspace, limit: 100);
        foreach (var r in runs)
        {
            if (!RunStates.IsActive(r.State)) continue;
            if (string.IsNullOrEmpty(conversationId) || string.Equals(r.ConversationId, conversationId, StringComparison.Ordinal))
            {
                return r;
            }
        }
        return null;
    }

    public Envelope ShowTask(string? workspacePath, string? issueId)
    {
        if (!TryResolveWorkspace(workspacePath, out var ws, out var error)) return error!;
        if (string.IsNullOrWhiteSpace(issueId)) return Envelope.Fail(ErrorCodes.InvalidArgument, "issueId 不能为空");
        try
        {
            var issue = _tasks.ShowTask(ws!.RootPath, issueId.Trim());
            if (issue is null) return Envelope.Fail(ErrorCodes.IssuesError, $"issue not found: {issueId}");
            return Envelope.Success(new TaskDetailData
            {
                Issue = issue,
                Verdicts = _store.Verdicts(ws.RootPath, issueId.Trim()),
                Run = _store.GetLatestRunForIssue(ws.RootPath, issueId.Trim()) is { } run ? RunDto.From(run) : null
            });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    public Envelope CreateTask(string? workspacePath, string? title, string? description, int? priority, string? type,
        string? parentId, IReadOnlyList<string>? dependsOn, string? actor = null)
    {
        if (!TryResolveWorkspace(workspacePath, out var ws, out var error)) return error!;
        if (string.IsNullOrWhiteSpace(title)) return Envelope.Fail(ErrorCodes.InvalidArgument, "title 不能为空");
        try
        {
            var issue = _tasks.CreateTask(ws!.RootPath,
                new CreateTaskInput(title.Trim(), description, priority, type, parentId, dependsOn), actor);
            return Envelope.Success(new CreateTaskResultData { Issue = issue });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    public Envelope AddComment(string? workspacePath, string? issueId, string? text, string? actor = null)
    {
        if (!TryResolveWorkspace(workspacePath, out var ws, out var error)) return error!;
        if (string.IsNullOrWhiteSpace(issueId)) return Envelope.Fail(ErrorCodes.InvalidArgument, "issueId 不能为空");
        if (string.IsNullOrWhiteSpace(text)) return Envelope.Fail(ErrorCodes.InvalidArgument, "text 不能为空");
        try
        {
            _tasks.AddComment(ws!.RootPath, issueId.Trim(), text, actor);
            return Envelope.Success(new AddCommentData { Ok = true, IssueId = issueId.Trim() });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    /// <summary>
    /// delegate_testing（设计 §6.3 / §6.4 / §8）：必须存在活动 Run（<c>CLAIMED/CODING/QA_FAILED/QA_ERROR/INTERRUPTED/QA_UNAVAILABLE</c>），
    /// 否则严格返回 <c>NO_ACTIVE_RUN</c>。同一工作区内的 QA 通过 <see cref="WorkspaceGate"/> 串行排队（按到达顺序，超时返回
    /// <c>QA_TIMEOUT</c>）；执行后按结论迁到 <c>QA_PASSED/QA_FAILED/QA_ERROR/QA_UNAVAILABLE/BLOCKED</c>：
    /// <list type="bullet">
    /// <item>passed/failed 写入 verdict；passed 记录 build_hash；</item>
    /// <item>可重试 QA_ERROR（超时/启动失败/网络）不产生 verdict，计数 +1，连续 3 次 → <c>QA_UNAVAILABLE</c> + 告警事件；</item>
    /// <item>不可重试 QA_ERROR（越界修改、执行器无配置）不产生 verdict，返回明确原因；</item>
    /// <item>同一 Run 连续 delegate 次数达到上限（默认 5）→ <c>BLOCKED</c>，需人工 <c>/api/runs/{id}/retry</c> 或 abandon。</item>
    /// </list>
    /// 返回数据首行由 <see cref="McpProtocol.ToMcpResult"/> 输出为 <c>[MCPBUS-QA] status=… job=… verdict=…</c>。
    /// </summary>
    /// <summary>
    /// 生成 QA 阶段隔离 MCP 配置（设计 §7.1 / §9.7）：有注入生成器时按生效规则筛选上游；
    /// 否则写空 <c>mcpServers</c>，保证 QA 进程始终带 <c>--mcp-config --strict-mcp-config</c>，不继承用户全局配置。
    /// </summary>
    public QaMcpConfigResult PrepareQaMcpConfig(string workspace, string jobId, string stage = "qa")
    {
        if (QaMcpConfigProvider is not null)
            return QaMcpConfigProvider.Generate(DataDir, workspace, jobId, stage);

        var jobDir = Path.Combine(DataDir, "jobs", SanitizeJobId(jobId));
        Directory.CreateDirectory(jobDir);
        var path = Path.Combine(jobDir, "qa-mcp.json");
        File.WriteAllText(path, "{\n  \"mcpServers\": {}\n}\n", new System.Text.UTF8Encoding(false));
        return new QaMcpConfigResult(path, [],
            $"stage={stage}: 未注入规则生成器，生成空 mcpServers 并启用 --strict-mcp-config，防止 QA 继承用户全局 MCP");
    }

    private static string SanitizeJobId(string raw)
    {
        var chars = (raw ?? "").Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        return new string(chars).Trim('_') is { Length: > 0 } clean ? clean : "job";
    }

    public async Task<(Envelope Envelope, DelegateTestingResultData? Data)> DelegateTestingAsync(DelegateTestingArgs args,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveWorkspace(args.WorkspacePath, out var ws, out var error)) return (error!, null);
        var issueId = args.IssueId?.Trim();
        var conv = args.ConversationId?.Trim() ?? "";

        RunRecord? run;
        try
        {
            run = ResolveActiveRun(ws!.RootPath, issueId, conv);
        }
        catch (Exception ex)
        {
            return (IssuesError(ex), null);
        }

        if (run is null)
        {
            return (Envelope.Fail(new ApiError(ErrorCodes.NoActiveRun,
                "没有活动 Run：请先调用 beads_get_next_task 领取任务，再 delegate_testing。", false)), null);
        }

        // 设计 §6.3-2 / §7.2-3：同工作区写锁（WorkspaceGate），已有 QA 时后来的请求排队等待，超时 → QA_TIMEOUT/QA_ERROR。
        var gateSettings = GateSettings.Load(_store);
        var queueTimeout = TimeSpan.FromSeconds(gateSettings.QueueTimeoutSecondsFor(ws.RootPath));
        IDisposable? lease;
        try
        {
            lease = await _workspaceGate.AcquireAsync(ws.RootPath, queueTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (Envelope.Fail(new ApiError(ErrorCodes.QaTimeout, "QA 排队等待被取消。", true)), null);
        }

        if (lease is null)
        {
            // 排队超时：返回 QA_ERROR(timeout)；若该 Run 仍处于 QA_RUNNING（前一个 QA 长时间未结束）保持原状，由看门狗/重启处理。
            var latest = _store.GetRun(run.Id) ?? run;
            var timeoutReport = new DelegateTestingResultData
            {
                QaJobId = 0, Status = "error", Success = false, RunId = latest.RunKey, RunState = latest.State,
                Retryable = true, ErrorCode = ErrorCodes.QaTimeout, ErrorMessage = "排队超时",
                Report = $"QA 排队超时：工作区 [{ws.RootPath}] 已有 QA 在执行，等待超过 {queueTimeout.TotalSeconds:0} 秒；请稍后重试。"
            };
            timeoutReport.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", 0, null);
            return (Envelope.Fail(new ApiError(ErrorCodes.QaTimeout, timeoutReport.Report, true)), timeoutReport);
        }

        try
        {
            // 重新读取，避免等待/并发期间状态被改变。
            run = _store.GetRun(run.Id);
            if (run is null || run.State == RunStates.Abandoned)
            {
                return (Envelope.Fail(new ApiError(ErrorCodes.NoActiveRun,
                    $"Run 当前状态不可再次 delegate_testing（{run?.State ?? "missing"}）。", false)), null);
            }
            if (run.State == RunStates.Closed)
            {
                return (Envelope.Fail(new ApiError(ErrorCodes.NoActiveRun,
                    $"Run {run.RunKey} 已关闭（issue={run.IssueId}），没有活动 Run；请先领取新任务。", false)), null);
            }
            if (run.State == RunStates.QaPassed)
            {
                // 并发期间前一个 QA 已通过：幂等返回通过结论，不重跑 QA、不新建 Run。
                var passedReport = BuildPassedReport(ws.RootPath, run);
                return (Envelope.Success(passedReport), passedReport);
            }
            if (run.State == RunStates.Blocked)
            {
                var blockedData = BlockedRunErrorData(run, gateSettings.MaxRetries);
                return (Envelope.Fail(new ApiError(ErrorCodes.RunBlocked, blockedData.ErrorMessage!, false)), blockedData);
            }
            if (run.State == RunStates.Claimed)
            {
                // CLAIMED 需先进入 CODING（合法边 CLAIMED→CODING→QA_RUNNING）；属正常推进，不计入 retry_count。
                run = _store.TransitionRun(run.Id, RunStates.Coding, RunEventKinds.StateChange,
                    new { issueId = run.IssueId, reason = "delegate_testing" });
            }

            // 同一 Run 连续 delegate_testing 次数（设计 §6.3-7）：每次实际执行计入 retry_count；
            // 超过上限（默认 5）→ BLOCKED，需人工介入（/api/runs/{id}/retry 或 abandon）。
            var attempt = run.RetryCount + 1;
            if (attempt > gateSettings.MaxRetries)
            {
                var blocked = _store.TransitionRun(run.Id, RunStates.Blocked, RunEventKinds.StateChange,
                    new { issueId = run.IssueId, reason = "retry_limit", retryCount = run.RetryCount, maxRetries = gateSettings.MaxRetries });
                var payload = new { run = blocked.RunKey, issueId = run.IssueId, state = blocked.State, retryCount = blocked.RetryCount, attempt, maxRetries = gateSettings.MaxRetries };
                _store.SetRunLastError(run.Id, $"retry_limit ({attempt}/{gateSettings.MaxRetries})");
                _store.AppendRunEvent(run.Id, RunEventKinds.Alert, payload);
                _alerts.Publish(RunEventKinds.Alert, payload);
                var blockedData = BlockedRunErrorData(blocked, gateSettings.MaxRetries, attempt);
                return (Envelope.Fail(new ApiError(ErrorCodes.RunBlocked, blockedData.ErrorMessage!, false)), blockedData);
            }

            if (run.State != RunStates.QaRunning)
            {
                // INTERRUPTED 不能直达 QA_RUNNING（状态机合法边为 INTERRUPTED→CODING→QA_RUNNING）。
                if (run.State == RunStates.Interrupted)
                {
                    run = _store.TransitionRun(run.Id, RunStates.Coding, RunEventKinds.StateChange,
                        new { issueId = run.IssueId, reason = "resume_after_interrupt" });
                }
                run = _store.TransitionRun(run.Id, RunStates.QaRunning, RunEventKinds.StateChange,
                    new { issueId = run.IssueId, featureSummary = args.FeatureSummary ?? "" });
            }
            _store.SetRunRetryCount(run.Id, attempt);
            run.RetryCount = attempt;
            _store.SetRunLastError(run.Id, "");
            _store.MarkQaStarted(run.Id);

            var jobId = $"{run.IssueId}-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            var job = _store.CreateQaJob(ws.RootPath, run.IssueId, jobId, run.Id);
            var qaMcpConfig = PrepareQaMcpConfig(ws.RootPath, jobId);

            // QA 执行前指纹快照（设计 §6.3-4 / §7.2）：测试目录外文件被改即越界（QA_ERROR，不产生 verdict）。
            var preSnapshot = gateSettings.UseFileFingerprint ? CodeFingerprint.TakeSnapshot(ws.RootPath, gateSettings) : null;

            var report = new DelegateTestingResultData
            {
                QaJobId = job.Id, Status = "error", Success = false, RunId = run.RunKey, RunState = run.State,
                RetryCount = run.RetryCount, MaxRetries = gateSettings.MaxRetries,
                McpConfigPath = qaMcpConfig.Path,
                ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", job.Id, null)
            };
            try
            {
                var outcome = await _qa.RunAsync(
                    new QaRunRequest(ws.RootPath, jobId, run.IssueId, args.FeatureSummary ?? "", args.ChangedFiles ?? [],
                        Path.Combine(DataDir, "qa_reports"), DataDir, run.Id, qaMcpConfig.Path), cancellationToken).ConfigureAwait(false);
                var summary = Trim(outcome.Summary, 300);
                report.ReportPath = outcome.ReportPath;

                // QA 执行后比较指纹：测试目录外任何变更 → 越界 QA_ERROR 且不产生 verdict。
                FingerprintDiff? fpDiff = null;
                FingerprintSnapshot? postSnapshot = null;
                if (preSnapshot is not null)
                {
                    postSnapshot = CodeFingerprint.TakeSnapshot(ws.RootPath, gateSettings);
                    fpDiff = CodeFingerprint.Compare(preSnapshot, postSnapshot);
                }
                var violation = outcome.ViolationDetected || (fpDiff?.Violation ?? false);
                if (violation)
                {
                    var violated = new List<string>();
                    if (fpDiff is not null)
                    {
                        violated.AddRange(fpDiff.Added);
                        violated.AddRange(fpDiff.Modified);
                        violated.AddRange(fpDiff.Removed);
                    }
                    report.Status = "error";
                    report.Success = false;
                    report.Violation = true;
                    report.ViolatedFiles = violated;
                    report.Retryable = false;
                    var detail = fpDiff is not null && fpDiff.Violation
                        ? fpDiff.Describe()
                        : "执行器报告越界修改";
                    report.ErrorCode = ErrorCodes.QaViolation;
                    report.ErrorMessage = $"QA 越界修改了测试目录外的文件（{detail}），未产生 verdict；请撤销这些修改后重新 delegate_testing。";
                    report.Report = $"{outcome.Report}\n\n[QA_VIOLATION] 测试目录外文件被修改：{detail}";
                    if (violated.Count == 0) report.ViolatedFiles = new List<string> { "unknown" };
                    _store.FinishQaJob(job.Id, "error", report.Report);
                    var violationPayload = new { status = "error", summary, violation = true, violatedFiles = violated, qaJobId = job.Id };
                    var updatedV = _store.TransitionRun(run.Id, RunStates.QaError, RunEventKinds.QaFinished, violationPayload);
                    report.RunState = updatedV.State;
                    report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", job.Id, null);
                    return (Envelope.Fail(new ApiError(ErrorCodes.QaViolation, report.ErrorMessage, false)), report);
                }

                var passed = string.Equals(outcome.Status, "passed", StringComparison.OrdinalIgnoreCase);
                var status = passed ? "passed" : string.Equals(outcome.Status, "failed", StringComparison.OrdinalIgnoreCase) ? "failed" : "error";
                var postHash = postSnapshot?.Hash ?? "";

                report.Status = status;
                report.Success = passed;
                report.Report = outcome.Report;
                report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine(status, job.Id, null);
                _store.FinishQaJob(job.Id, status, outcome.Report);

                if (status == "error")
                {
                    // 可重试 / 不可重试 QA_ERROR（设计 §6.4）：不产生 verdict；可重试类计数，连续达到上限 → QA_UNAVAILABLE 并告警。
                    var retryable = outcome.Retryable;
                    report.Retryable = retryable;
                    report.ErrorCode = ErrorCodes.QaError;
                    report.ErrorMessage = outcome.Report;
                    var consecutive = retryable ? _store.ConsecutiveQaErrors(run.Id) : 0;
                    if (retryable && consecutive >= gateSettings.ConsecutiveErrorLimit)
                    {
                        var unavailable = _store.TransitionRun(run.Id, RunStates.QaUnavailable, RunEventKinds.QaFinished,
                            new { status, summary, qaJobId = job.Id, retryable = true, consecutiveErrors = consecutive });
                        var alertPayload = new
                        {
                            kind = "qa_unavailable", run = unavailable.RunKey, issueId = run.IssueId, workspace = ws.RootPath,
                            consecutiveErrors = consecutive, qaJobId = job.Id, summary
                        };
                        _store.SetRunLastError(run.Id, $"QA_UNAVAILABLE: {summary}");
                        _store.AppendRunEvent(run.Id, RunEventKinds.Alert, alertPayload);
                        _alerts.Publish(RunEventKinds.Alert, alertPayload);
                        report.RunState = unavailable.State;
                        report.ErrorMessage = $"QA 执行器连续 {consecutive} 次可重试错误，Run 已置为 QA_UNAVAILABLE（不得关单）；请排查执行器后由人工调用 POST /api/runs/{run.Id}/retry 再继续。原因：{summary}";
                        report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", job.Id, null);
                        return (Envelope.Fail(new ApiError(ErrorCodes.QaUnavailable, report.ErrorMessage, true)), report);
                    }

                    var errored = _store.TransitionRun(run.Id, RunStates.QaError, RunEventKinds.QaFinished,
                        new { status, summary, qaJobId = job.Id, retryable, consecutiveErrors = consecutive });
                    report.RunState = errored.State;
                    report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", job.Id, null);
                    var detail = string.IsNullOrWhiteSpace(outcome.Report) ? summary : Trim(outcome.Report, 300);
                    if (retryable)
                    {
                        report.ErrorMessage = $"QA 执行器可重试错误（{summary}：{detail}），未产生 verdict；可直接再次 delegate_testing（连续 {consecutive}/{gateSettings.ConsecutiveErrorLimit}）。";
                        return (Envelope.Fail(new ApiError(ErrorCodes.QaError, report.ErrorMessage, true)), report);
                    }
                    report.ErrorMessage = $"QA 执行器不可重试错误（{summary}：{detail}），未产生 verdict；请先修复执行器配置/环境后再 delegate_testing。";
                    return (Envelope.Fail(new ApiError(ErrorCodes.QaError, report.ErrorMessage, false)), report);
                }

                // passed / failed：写入 verdict（唯一产生 verdict 的路径，门禁只信数据库 verdict）。
                var verdict = _store.AddVerdict(ws.RootPath, run.IssueId, job.Id, status, summary, jobId, outcome.Report, run.Id, "delegate_testing", postHash);
                report.VerdictId = verdict.Id;
                if (passed)
                {
                    // QA_PASSED 时记录比较指纹（build_hash），关单前重新计算，不一致则拒绝（§6.1-4）。
                    _store.SetRunBuildHash(run.Id, postHash);
                    _store.SetRunRetryCount(run.Id, 0);
                }
                var nextState = passed ? RunStates.QaPassed : RunStates.QaFailed;
                var updated = _store.TransitionRun(run.Id, nextState, RunEventKinds.QaFinished,
                    new { status, summary, verdictId = verdict.Id, qaJobId = job.Id, buildHash = postHash });
                report.RunState = updated.State;
                report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine(status, job.Id, verdict.Id);
            }
            catch (Exception ex)
            {
                // 执行异常：按可重试 QA_ERROR 处理（不产生 verdict；连续 3 次 → QA_UNAVAILABLE）。
                var msg = Trim(ex.Message, 300);
                report.Status = "error";
                report.Success = false;
                report.Report = ex.Message;
                report.Retryable = true;
                report.ErrorCode = ErrorCodes.QaError;
                var consecutive = _store.ConsecutiveQaErrors(run.Id);
                _store.FinishQaJob(job.Id, "error", ex.Message);
                if (consecutive >= gateSettings.ConsecutiveErrorLimit)
                {
                    var unavailable = _store.TransitionRun(run.Id, RunStates.QaUnavailable, RunEventKinds.QaFinished,
                        new { status = "error", summary = msg, qaJobId = job.Id, retryable = true, consecutiveErrors = consecutive, exception = ex.GetType().Name });
                    var alertPayload = new
                    {
                        kind = "qa_unavailable", run = unavailable.RunKey, issueId = run.IssueId, workspace = ws.RootPath,
                        consecutiveErrors = consecutive, qaJobId = job.Id, summary = msg
                    };
                    _store.SetRunLastError(run.Id, $"QA_UNAVAILABLE: {msg}");
                    _store.AppendRunEvent(run.Id, RunEventKinds.Alert, alertPayload);
                    _alerts.Publish(RunEventKinds.Alert, alertPayload);
                    report.RunState = unavailable.State;
                    report.ErrorMessage = $"QA 执行器连续 {consecutive} 次可重试错误，Run 已置为 QA_UNAVAILABLE（不得关单）；请人工介入。原因：{msg}";
                    report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", job.Id, null);
                    return (Envelope.Fail(new ApiError(ErrorCodes.QaUnavailable, report.ErrorMessage, true)), report);
                }
                var updated = _store.TransitionRun(run.Id, RunStates.QaError, RunEventKinds.QaFinished,
                    new { status = "error", summary = msg, qaJobId = job.Id, retryable = true, consecutiveErrors = consecutive, exception = ex.GetType().Name });
                report.RunState = updated.State;
                report.ErrorMessage = $"QA 执行异常（{msg}），未产生 verdict；可再次 delegate_testing（连续 {consecutive}/{gateSettings.ConsecutiveErrorLimit}）。";
                report.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", job.Id, null);
                return (Envelope.Fail(new ApiError(ErrorCodes.QaError, report.ErrorMessage, true)), report);
            }

            var okEnvelope = report.Status == "passed" || report.Status == "failed"
                ? Envelope.Success(report)
                : Envelope.Fail(new ApiError(report.ErrorCode ?? ErrorCodes.QaError, report.ErrorMessage ?? "", report.Retryable));
            return (okEnvelope, report);
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <summary>QA_PASSED 幂等返回（经 WorkspaceGate 排队后前一个 QA 已通过）。</summary>
    private DelegateTestingResultData BuildPassedReport(string workspace, RunRecord run)
    {
        var lastVerdict = _store.LastVerdict(workspace, run.IssueId);
        var passedReport = new DelegateTestingResultData
        {
            QaJobId = lastVerdict?.QaJobId ?? 0,
            Status = "passed",
            Success = true,
            Report = lastVerdict?.Report ?? "",
            VerdictId = lastVerdict?.Id,
            RunId = run.RunKey,
            RunState = run.State,
            RetryCount = run.RetryCount
        };
        passedReport.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("passed", passedReport.QaJobId, passedReport.VerdictId);
        return passedReport;
    }

    private static DelegateTestingResultData BlockedRunErrorData(RunRecord run, int maxRetries, int? attempt = null)
    {
        var data = new DelegateTestingResultData
        {
            QaJobId = 0, Status = "error", Success = false, RunId = run.RunKey, RunState = run.State,
            Retryable = false, ErrorCode = ErrorCodes.RunBlocked, RetryCount = run.RetryCount, MaxRetries = maxRetries,
            Violation = false, ErrorMessage = BlockedRunMessage(run, maxRetries, attempt)
        };
        data.Report = data.ErrorMessage!;
        data.ConclusionLine = DelegateTestingResultData.BuildConclusionLine("error", 0, null);
        return data;
    }

    private static string BlockedRunMessage(RunRecord run, int maxRetries, int? attempt = null) =>
        $"Run {run.RunKey} 处于 BLOCKED：同一 Run 连续 delegate_testing 次数达到上限（{attempt ?? maxRetries}/{maxRetries}），需人工介入；" +
        $"可调用 POST /api/runs/{run.Id}/retry 重试或 POST /api/runs/{run.Id}/abandon 放弃后再继续。";


    /// <summary>找到本次 delegate 对应的活动 Run：显式 issueId 时取该 issue 的活动 Run，否则取会话/工作区活动 Run。</summary>
    private RunRecord? ResolveActiveRun(string workspace, string? issueId, string conversationId)
    {
        if (!string.IsNullOrWhiteSpace(issueId))
        {
            // 显式 issueId：取该 issue 最近一个 Run；状态是否可委托/已通过/已关闭交给后续逻辑判断。
            return _store.GetLatestRunForIssue(workspace, issueId!);
        }

        // 未指定 issueId：在工作区最近的 Run 中找「可委托」的 Run（活动状态 + INTERRUPTED；CLOSED/ABANDONED 不算）。
        // QA_PASSED 也纳入解析，以便幂等返回通过结论（不再重跑 QA）。
        var runs = _store.ListRuns(workspace, limit: 100);
        var candidates = runs.Where(r => RunStates.CanDelegate(r.State) || r.State == RunStates.QaPassed).ToList();
        if (!string.IsNullOrEmpty(conversationId))
        {
            var forConv = candidates.FirstOrDefault(r =>
                string.Equals(r.ConversationId, conversationId, StringComparison.Ordinal));
            if (forConv is not null) return forConv;
        }
        return candidates.FirstOrDefault();
    }

    /// <summary>关单门禁 + 关单（设计 §6.4 / §8）：最近一次 verdict 必须为 passed，否则 <c>closed:false, rejected:true</c>。</summary>
    public Envelope CloseTask(string? workspacePath, string? issueId, string? summary, string? conversationId = null,
        string? actor = null)
    {
        if (!TryResolveWorkspace(workspacePath, out var ws, out var error)) return error!;
        // 设计 §7.2-3：QA 运行期间整个工作区处于写锁内，不允许并行关单。
        using var lease = _workspaceGate.TryAcquire(ws!.RootPath);
        if (lease is null) return Envelope.Fail(new ApiError(ErrorCodes.QaBusy, "工作区 QA 运行中，暂不能关单，请稍后重试。", true));
        if (string.IsNullOrWhiteSpace(issueId)) return Envelope.Fail(ErrorCodes.InvalidArgument, "issueId 不能为空");
        if (string.IsNullOrWhiteSpace(summary)) return Envelope.Fail(ErrorCodes.InvalidArgument, "summary 不能为空");

        var id = issueId.Trim();
        Issue? issue;
        try
        {
            issue = _tasks.ShowTask(ws!.RootPath, id);
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }

        if (issue is null) return Envelope.Fail(ErrorCodes.IssuesError, $"issue not found: {id}");

        // 门禁（设计 §6.4）：仅当该 issue 最近一次非终态 Run 处于 QA_PASSED，且其 verdict 属于本 Run 且 passed=true 时允许关单；
        // CLOSED 只能从 QA_PASSED 迁移。
        var run = _store.GetLatestRunForIssue(ws.RootPath, id);
        if (run is null)
        {
            return RejectClose(ws.RootPath, id,
                "未通过 delegate_testing：该任务尚无活动 Run 与 QA 结论，请先领取任务并调用 delegate_testing 后再关单。");
        }

        if (run.State == RunStates.Closed)
        {
            return Envelope.Success(new CloseTaskResultData { Closed = true, Rejected = false, Reason = "任务已关闭。" });
        }

        if (run.State is RunStates.Abandoned or RunStates.Interrupted)
        {
            return RejectClose(ws.RootPath, id,
                $"Run {run.RunKey} 已进入终态（{run.State}），不能关单；请重新领取任务。", run.RunKey);
        }

        if (run.State != RunStates.QaPassed)
        {
            var lastVerdict = _store.LastVerdict(ws.RootPath, id);
            if (lastVerdict is null)
            {
                return RejectClose(ws.RootPath, id,
                    "未通过 delegate_testing：该任务尚无 QA 结论，请先调用 delegate_testing 并在通过后再关单。", run.RunKey);
            }

            if (!string.Equals(lastVerdict.Status, "passed", StringComparison.OrdinalIgnoreCase))
            {
                return RejectClose(ws.RootPath, id,
                    $"未通过 delegate_testing（QA 状态: {lastVerdict.Status}）。修复后重新 delegate_testing 再关单。", run.RunKey);
            }

            return RejectClose(ws.RootPath, id,
                $"未通过 delegate_testing（Run 状态: {run.State}）。请先重新执行 delegate_testing 并通过后再关单。", run.RunKey);
        }

        var verdict = _store.LastVerdict(ws.RootPath, id);
        if (verdict is null || verdict.RunId != run.Id || !verdict.Passed)
        {
            return RejectClose(ws.RootPath, id,
                "未通过 delegate_testing：当前 Run 的 QA 结论已失效（verdict 不属于本 Run 或非 passed），请重新 delegate_testing。", run.RunKey);
        }

        // 关单门禁-代码改动检测（设计 §6.1-4 / §7.2）：QA_PASSED 时记录的 build_hash 与当前工作区重新计算的指纹不一致
        // → 测试通过后代码又改了，拒绝关单并把 Run 从 QA_PASSED 退回 CODING，要求重新 delegate_testing。
        var gate = GateSettings.Load(_store);
        if (gate.UseFileFingerprint && !string.IsNullOrEmpty(run.BuildHash))
        {
            var oldHash = run.BuildHash;
            var currentHash = CodeFingerprint.TakeSnapshot(ws.RootPath, gate).Hash;
            if (!string.Equals(currentHash, oldHash, StringComparison.Ordinal))
            {
                var back = _store.TransitionRun(run.Id, RunStates.Coding, RunEventKinds.StateChange,
                    new { reason = "code_changed_after_qa", expectedHash = oldHash, actualHash = currentHash });
                _store.SetRunBuildHash(run.Id, "");
                return RejectClose(ws.RootPath, id,
                    "测试通过后代码又改了，请重新 delegate_testing（代码指纹与 QA_PASSED 时不一致，Run 已退回 CODING）。", back.RunKey);
            }
        }

        try
        {
            if (Statuses.IsClosed(issue.Status))
            {
                return Envelope.Success(new CloseTaskResultData { Closed = true, Rejected = false, Reason = "任务已关闭。" });
            }

            var closeReason = $"{summary.Trim()}| QA: {verdict.Summary}";
            _tasks.CloseTask(ws.RootPath, id, closeReason, actor);
            _store.SetRunCloseReason(run.Id, closeReason);
            _store.TransitionRun(run.Id, RunStates.Closed, RunEventKinds.Closed, new { closeReason });
            return Envelope.Success(new CloseTaskResultData
            {
                Closed = true, Rejected = false, Reason = closeReason, RunId = run.RunKey
            });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    public Envelope McpBusStatus(string? workspacePath)
    {
        var workspace = TryResolveWorkspace(workspacePath, out var ws, out var error);
        if (!workspace) return error!;

        var data = new McpBusStatusData { Workspace = WorkspaceOf(ws!) };
        try
        {
            var activeRun = _store.GetActiveRun(ws!.RootPath);
            data.ActiveRun = activeRun is null ? null : RunDto.From(activeRun);
            var active = activeRun is not null
                ? _tasks.ShowTask(ws.RootPath, activeRun.IssueId)
                : _tasks.GetActiveIssue(ws.RootPath);
            data.ActiveIssue = active is null ? null : IssueBriefDto.From(active);
            var stats = _tasks.GetStats(ws.RootPath);
            data.BlockedCount = stats.Blocked;
            data.ReadyCount = stats.Ready;
            data.BlockerCount = Blockers?.ActiveCount(ws.RootPath) ?? 0;
            if (active is not null)
            {
                data.LastVerdict = _store.LastVerdict(ws.RootPath, active.Id);
                data.VerdictCurrent = activeRun is not null &&
                    activeRun.State == RunStates.QaPassed &&
                    data.LastVerdict is not null &&
                    data.LastVerdict.RunId == activeRun.Id &&
                    data.LastVerdict.Passed;
            }
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }

        return Envelope.Success(data);
    }

    /// <summary>Run 列表（可选按 workspace / issueId / state 过滤，含分页；含终态）。</summary>
    public Envelope ListRuns(string? workspacePath = null, string? issueId = null, int limit = 50, int offset = 0, string? state = null)
    {
        try
        {
            limit = Math.Clamp(limit, 1, 200);
            offset = Math.Max(0, offset);
            var runs = _store.ListRuns(workspacePath, issueId, limit, offset, state).Select(RunDto.From).ToList();
            var total = _store.CountRuns(workspacePath, issueId, state);
            return Envelope.Success(new RunListData { Runs = runs, Total = total, Limit = limit, Offset = offset });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    /// <summary>单个 Run 详情 + 事件流 + qa_jobs + verdicts（设计 §8.1）。</summary>
    public Envelope GetRun(long id)
    {
        try
        {
            var run = _store.GetRun(id);
            if (run is null) return Envelope.Fail(ErrorCodes.InvalidArgument, $"run {id} 不存在");
            var events = _store.RunEvents(id).Select(RunEventDto.From).ToList();
            var data = new RunDetailData
            {
                Run = RunDto.From(run), Events = events,
                QaJobs = _store.QaJobsForRun(id), Verdicts = _store.VerdictsForRun(id)
            };
            return Envelope.Success(data);
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    /// <summary>外部编排直接指派（POST /api/orchestrate/assign）：为指定 issue 建 Run，不触发自动推进。</summary>
    public Envelope AssignRun(string? workspacePath, string? issueId, int instancePid = 0, string? conversationId = null,
        string? owner = null)
    {
        if (!TryResolveWorkspace(workspacePath, out var ws, out var error)) return error!;
        if (string.IsNullOrWhiteSpace(issueId)) return Envelope.Fail(ErrorCodes.InvalidArgument, "issueId 不能为空");
        using var lease = _workspaceGate.TryAcquire(ws!.RootPath);
        if (lease is null) return Envelope.Fail(new ApiError(ErrorCodes.QaBusy, "工作区 QA 运行中，暂不能指派任务，请稍后重试。", true));
        var id = issueId.Trim();
        try
        {
            var issue = _tasks.ShowTask(ws.RootPath, id);
            if (issue is null) return Envelope.Fail(ErrorCodes.IssuesError, $"issue not found: {id}");
            if (_store.GetActiveRunForIssue(ws.RootPath, id) is not null)
                return Envelope.Fail(ErrorCodes.InvalidArgument, $"issue {id} 已有活动 Run，不能重复指派。");
            var conv = conversationId?.Trim() ?? "";
            if (!string.IsNullOrEmpty(conv) && ActiveRunForConversation(ws.RootPath, conv) is not null)
                return Envelope.Fail(ErrorCodes.InvalidArgument, $"会话 {conv} 已有活动 Run，不能重复指派。");
            var run = _store.CreateRun(ws.RootPath, id, conv, owner ?? "", instancePid);
            return Envelope.Success(RunDto.From(run));
        }
        catch (InvalidOperationException ex)
        {
            return Envelope.Fail(ErrorCodes.InvalidArgument, $"指派失败（已有活动 Run 或状态冲突）：{ex.Message}");
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    private const string OrchestratePausedKey = "orchestrate.paused";

    private static string PauseKey(string? workspace) =>
        string.IsNullOrWhiteSpace(workspace) ? OrchestratePausedKey : $"{OrchestratePausedKey}.{McpBusStore.NormalizePath(workspace)}";

    /// <summary>自动推进是否暂停（全局或按工作区；计数由 settings 表持久化）。</summary>
    public bool IsOrchestrationPaused(string? workspace = null) =>
        string.Equals(_store.GetSetting(PauseKey(workspace)), "true", StringComparison.OrdinalIgnoreCase);

    public Envelope SetOrchestrationPaused(bool paused, string? workspace = null)
    {
        try
        {
            _store.SetSetting(PauseKey(workspace), paused ? "true" : "false");
            return Envelope.Success(new OrchestratePauseData
            {
                Paused = paused, Workspace = string.IsNullOrWhiteSpace(workspace) ? null : McpBusStore.NormalizePath(workspace)
            });
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    /// <summary>手动触发一次自动推进评估（同步包装，供兼容调用方）。</summary>
    public Envelope EvaluateAdvance(string? workspace = null) =>
        Envelope.Success(EvaluateAdvanceAsync(workspace).GetAwaiter().GetResult());

    /// <summary>手动触发一次自动推进评估（一次巡检 tick）。未注入调度器时仅评估暂停状态与阻塞项。</summary>
    public Task<OrchestrateTickData> EvaluateAdvanceAsync(string? workspace = null, CancellationToken cancellationToken = default)
    {
        if (AutoAdvance is not null) return AutoAdvance.TickAsync(workspace, cancellationToken);
        var paused = IsOrchestrationPaused(workspace);
        var blockerCount = Blockers?.ActiveCount(workspace) ?? 0;
        var note = blockerCount > 0
            ? $"BLOCKER_PENDING: {blockerCount} 个待处理审批/提问/报错，暂停 Run 进展计时且不触发自动推进"
            : "未注入自动推进调度器；本入口仅评估暂停状态。";
        return Task.FromResult(new OrchestrateTickData
        {
            Paused = paused || blockerCount > 0,
            Mode = GetAutoAdvanceMode(),
            Note = note,
            RanAt = DateTimeOffset.UtcNow.ToString("O")
        });
    }

    /// <summary>关单被拒：返回 <c>closed:false, rejected:true</c>，并在 issue 评论里留痕（门禁记录）。</summary>
    private Envelope RejectClose(string workspace, string issueId, string reason, string? runId = null)
    {
        try
        {
            _tasks.AddComment(workspace, issueId, $"[MCPBUS-GATE] {reason}", "mcpbus");
        }
        catch
        {
            // 评论留痕失败不影响门禁拒绝的判定。
        }
        return Envelope.Success(new CloseTaskResultData { Closed = false, Rejected = true, Reason = reason, RunId = runId });
    }

    /// <summary>人工重试（POST /api/runs/{id}/retry，设计 §8.1）：INTERRUPTED / QA_UNAVAILABLE → CODING。</summary>
    public Envelope RetryRun(long id, string operatorName = "api")
    {
        try
        {
            var run = _store.RetryRun(id, operatorName);
            if (run is null) return Envelope.Fail(ErrorCodes.InvalidArgument, $"run {id} 不存在或当前状态不允许重试（仅允许 INTERRUPTED/QA_UNAVAILABLE）");
            return Envelope.Success(RunDto.From(run));
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    /// <summary>放弃 Run（POST /api/runs/{id}/abandon，设计 §8.1）：非终态 → ABANDONED。</summary>
    public Envelope AbandonRun(long id, string? reason = null, string operatorName = "api")
    {
        try
        {
            var run = _store.AbandonRun(id, reason ?? "", operatorName);
            if (run is null) return Envelope.Fail(ErrorCodes.InvalidArgument, $"run {id} 不存在或已是终态，不能放弃");
            return Envelope.Success(RunDto.From(run));
        }
        catch (Exception ex)
        {
            return IssuesError(ex);
        }
    }

    private bool TryResolveWorkspace(string? workspacePath, out TaskWorkspace? workspace, out Envelope? error)
    {
        workspace = null;
        error = null;
        var path = string.IsNullOrWhiteSpace(workspacePath) ? _workspacePath : workspacePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = Envelope.Fail(ErrorCodes.WorkspaceUnknown, "缺少 workspacePath，且服务端未配置默认工作区；请先 mcpbus workspace add 或在请求里传 workspacePath。");
            return false;
        }

        var full = McpBusStore.NormalizePath(path);
        if (!_allowUnregistered && !_store.IsRegistered(full))
        {
            error = Envelope.Fail(ErrorCodes.WorkspaceUnknown, $"工作区未登记: {full}；请先 mcpbus workspace add {full} 或在 Desktop 中登记。");
            return false;
        }

        if (!Directory.Exists(full) && !_allowUnregistered)
        {
            error = Envelope.Fail(ErrorCodes.WorkspaceUnknown, $"工作区目录不存在: {full}");
            return false;
        }

        try
        {
            workspace = _tasks.Resolve(full, createIfMissing: _allowUnregistered);
            return true;
        }
        catch (Exception ex)
        {
            error = IssuesError(ex);
            return false;
        }
    }

    private static WorkspaceDto WorkspaceOf(TaskWorkspace w) => new()
    {
        Path = w.RootPath, BeadsDir = w.BeadsDir, DatabasePath = w.DatabasePath, Prefix = w.Prefix, Project = w.ProjectName
    };

    private static Envelope IssuesError(Exception ex) =>
        Envelope.Fail(ErrorCodes.IssuesError, ex is BeadException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}");

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    public void Dispose()
    {
        _alerts.Dispose();
    }
}
