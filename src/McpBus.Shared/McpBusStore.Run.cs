using System.Text.Json;

namespace McpBus.Shared;

/// <summary>
/// <see cref="McpBusStore"/> 的 Run 部分（设计 §5.2 / §6.1）：建 run / run_event 及扩展列，
/// 实现状态机迁移（含不变式校验）并写入 <c>run_event</c>。
/// 所有改状态的路径都走 <see cref="TransitionRun"/>，保证不变式不被绕过。
/// </summary>
public sealed partial class McpBusStore
{
    private static readonly Dictionary<string, string[]> LegalTransitions = new(StringComparer.Ordinal)
    {
        [RunStates.Claimed] = [RunStates.Coding, RunStates.QaRunning, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.Coding] = [RunStates.QaRunning, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.QaRunning] = [RunStates.QaPassed, RunStates.QaFailed, RunStates.QaError, RunStates.QaUnavailable, RunStates.Blocked, RunStates.Interrupted],
        [RunStates.QaFailed] = [RunStates.Coding, RunStates.QaRunning, RunStates.Blocked, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.QaError] = [RunStates.Coding, RunStates.QaRunning, RunStates.QaUnavailable, RunStates.Blocked, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.QaUnavailable] = [RunStates.Coding, RunStates.QaRunning, RunStates.QaFailed, RunStates.QaError, RunStates.Blocked, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.QaPassed] = [RunStates.Closed, RunStates.Coding, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.Interrupted] = [RunStates.Coding, RunStates.Abandoned],
        [RunStates.Blocked] = [RunStates.Coding, RunStates.Interrupted, RunStates.Abandoned],
        [RunStates.Closed] = [],
        [RunStates.Abandoned] = []
    };

    private void EnsureRunSchema()
    {
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS run (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                workspace_id    TEXT NOT NULL,
                issue_id        TEXT NOT NULL,
                conversation_id TEXT NOT NULL DEFAULT '',
                instance_pid    INTEGER NOT NULL DEFAULT 0,
                state           TEXT NOT NULL DEFAULT 'CLAIMED',
                owner           TEXT NOT NULL DEFAULT '',
                claimed_at      TEXT NOT NULL DEFAULT '',
                qa_started_at   TEXT NOT NULL DEFAULT '',
                verified_at     TEXT NOT NULL DEFAULT '',
                closed_at       TEXT NOT NULL DEFAULT '',
                close_reason    TEXT NOT NULL DEFAULT '',
                build_hash      TEXT NOT NULL DEFAULT '',
                retry_count     INTEGER NOT NULL DEFAULT 0,
                last_error      TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_run_ws_state ON run(workspace_id, state);
            CREATE INDEX IF NOT EXISTS ix_run_ws_issue ON run(workspace_id, issue_id, id);
            CREATE INDEX IF NOT EXISTS ix_run_ws_conv ON run(workspace_id, conversation_id, id);
            CREATE TABLE IF NOT EXISTS run_event (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                run_id       INTEGER NOT NULL,
                ts           TEXT NOT NULL,
                kind         TEXT NOT NULL,
                payload_json TEXT NOT NULL DEFAULT '{}'
            );
            CREATE INDEX IF NOT EXISTS ix_run_event_run ON run_event(run_id, id);
            CREATE TABLE IF NOT EXISTS invocation_audit (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                ts              TEXT NOT NULL,
                conversation_id TEXT NOT NULL DEFAULT '',
                workspace_id    TEXT NOT NULL DEFAULT '',
                tool            TEXT NOT NULL DEFAULT '',
                upstream        TEXT NOT NULL DEFAULT '',
                ok              INTEGER NOT NULL DEFAULT 0,
                duration_ms     INTEGER NOT NULL DEFAULT 0,
                error           TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS settings (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL DEFAULT ''
            );
            """);

        // 既有表补列（一期库升级到 M2 结构；重复执行安全）。
        EnsureColumn("qa_jobs", "run_id", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("qa_jobs", "report_summary", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_jobs", "report_path", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_jobs", "started_at", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_jobs", "attempts", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn("qa_jobs", "timeout_ms", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("qa_jobs", "work_dir", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_jobs", "model", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_jobs", "pid", "INTEGER NOT NULL DEFAULT 0");

        EnsureColumn("qa_verdicts", "run_id", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn("qa_verdicts", "passed", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn("qa_verdicts", "build_status", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_verdicts", "tests_added_json", "TEXT NOT NULL DEFAULT '[]'");
        EnsureColumn("qa_verdicts", "test_files_json", "TEXT NOT NULL DEFAULT '[]'");
        EnsureColumn("qa_verdicts", "build_hash_after", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_verdicts", "decided_at", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("qa_verdicts", "source", "TEXT NOT NULL DEFAULT ''");
    }

    private void EnsureColumn(string table, string column, string definition)
    {
        var exists = _db.Query($"PRAGMA table_info({table})", r => r.Str("name"))
            .Any(n => string.Equals(n, column, StringComparison.OrdinalIgnoreCase));
        if (!exists)
        {
            _db.Exec($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
        }
    }

    // ── 状态机查询 ──────────────────────────────────────────────

    /// <summary>当前状态允许迁移到的下一个状态（非法组合返回 false）。</summary>
    public static bool IsLegalTransition(string from, string to) =>
        LegalTransitions.TryGetValue(from, out var targets) && targets.Contains(to, StringComparer.Ordinal);

    // ── Run 读 ────────────────────────────────────────────────

    public RunRecord? GetRun(long id)
    {
        lock (_gate)
        {
            return _db.Query("SELECT * FROM run WHERE id = $id", MapRun, ("$id", id)).FirstOrDefault();
        }
    }

    /// <summary>某工作区当前活动 Run（活动 = CLAIMED/CODING/QA_RUNNING/QA_FAILED/QA_ERROR/QA_PASSED/QA_UNAVAILABLE/BLOCKED）。</summary>
    public RunRecord? GetActiveRun(string workspace)
    {
        var ws = NormalizePath(workspace);
        lock (_gate)
        {
            return _db.Query(
                "SELECT * FROM run WHERE workspace_id = $w AND state IN ('CLAIMED','CODING','QA_RUNNING','QA_FAILED','QA_ERROR','QA_PASSED','QA_UNAVAILABLE','BLOCKED') " +
                "ORDER BY id DESC LIMIT 1",
                MapRun, ("$w", ws)).FirstOrDefault();
        }
    }

    /// <summary>某工作区某 issue 的当前非终态 Run（同一 issue 最多一个非终态 Run）。</summary>
    public RunRecord? GetActiveRunForIssue(string workspace, string issueId)
    {
        var ws = NormalizePath(workspace);
        lock (_gate)
        {
            return _db.Query(
                "SELECT * FROM run WHERE workspace_id = $w AND issue_id = $i AND state NOT IN ('CLOSED','INTERRUPTED','ABANDONED') " +
                "ORDER BY id DESC LIMIT 1",
                MapRun, ("$w", ws), ("$i", issueId)).FirstOrDefault();
        }
    }

    public RunRecord? GetLatestRunForIssue(string workspace, string issueId)
    {
        var ws = NormalizePath(workspace);
        lock (_gate)
        {
            return _db.Query("SELECT * FROM run WHERE workspace_id = $w AND issue_id = $i ORDER BY id DESC LIMIT 1",
                MapRun, ("$w", ws), ("$i", issueId)).FirstOrDefault();
        }
    }

    public List<RunRecord> ListRuns(string? workspace = null, string? issueId = null, int limit = 50, int offset = 0, string? state = null)
    {
        var ws = string.IsNullOrWhiteSpace(workspace) ? null : NormalizePath(workspace);
        var st = string.IsNullOrWhiteSpace(state) ? null : state.Trim().ToUpperInvariant();
        lock (_gate)
        {
            var sql = "SELECT * FROM run WHERE ($w IS NULL OR workspace_id = $w) AND ($i IS NULL OR issue_id = $i) " +
                      "AND ($s IS NULL OR state = $s) ORDER BY id DESC LIMIT $l OFFSET $o";
            return _db.Query(sql, MapRun, ("$w", ws), ("$i", issueId), ("$s", st), ("$l", limit), ("$o", Math.Max(0, offset))).ToList();
        }
    }

    /// <summary>按条件统计 Run 总数（分页用）。</summary>
    public int CountRuns(string? workspace = null, string? issueId = null, string? state = null)
    {
        var ws = string.IsNullOrWhiteSpace(workspace) ? null : NormalizePath(workspace);
        var st = string.IsNullOrWhiteSpace(state) ? null : state.Trim().ToUpperInvariant();
        lock (_gate)
        {
            return (int)_db.Query(
                "SELECT COUNT(*) AS c FROM run WHERE ($w IS NULL OR workspace_id = $w) AND ($i IS NULL OR issue_id = $i) " +
                "AND ($s IS NULL OR state = $s)", r => r.Long("c"), ("$w", ws), ("$i", issueId), ("$s", st)).FirstOrDefault();
        }
    }

    /// <summary>某 Run 关联的 QA 作业（按 id 升序）。</summary>
    public List<QaJobRecord> QaJobsForRun(long runId)
    {
        lock (_gate)
        {
            return _db.Query(
                "SELECT id, workspace, issue_id, job_id, status, report, created_at, finished_at, run_id, started_at, pid FROM qa_jobs WHERE run_id = $r ORDER BY id",
                MapQaJob, ("$r", runId)).ToList();
        }
    }

    /// <summary>某 Run 关联的 QA verdict（按 id 升序）。</summary>
    public List<QaVerdict> VerdictsForRun(long runId)
    {
        lock (_gate)
        {
            return _db.Query(
                "SELECT id, workspace, issue_id, qa_job_id, status, summary, job_id, report, created_at, run_id, passed " +
                "FROM qa_verdicts WHERE run_id = $r ORDER BY id",
                MapVerdict, ("$r", runId)).ToList();
        }
    }

    public List<RunEventRecord> RunEvents(long runId, int limit = 200)
    {
        lock (_gate)
        {
            return _db.Query("SELECT id, run_id, ts, kind, payload_json FROM run_event WHERE run_id = $r ORDER BY id LIMIT $l",
                r => new RunEventRecord { Id = r.Long("id"), RunId = r.Long("run_id"), Ts = r.Str("ts"), Kind = r.Str("kind"), PayloadJson = r.Str("payload_json") },
                ("$r", runId), ("$l", limit)).ToList();
        }
    }

    // ── Run 建 / 迁移 ─────────────────────────────────────────

    /// <summary>
    /// 创建 Run。不变式：
    /// ① 同一 workspace 同时最多一个活动 Run（conversation 为空视为同一会话）；
    /// ② 同一 workspace + issue 同时最多一个非终态 Run。
    /// 违反时抛 <see cref="InvalidOperationException"/>（调用方应先查询并用幂等返回）。
    /// 创建成功后写一条 <c>state_change</c>（from=空, to=CLAIMED）。
    /// </summary>
    public RunRecord CreateRun(string workspace, string issueId, string conversationId = "", string owner = "", int instancePid = 0,
        int retryCount = 0)
    {
        var ws = NormalizePath(workspace);
        var now = Now();
        var pid = instancePid > 0 ? instancePid : Environment.ProcessId;
        lock (_gate)
        {
            // 不变式①：同一 conversation 同时最多一个活动 Run（conversationId 缺省按空串归组）。
            var existing = _db.Query(
                "SELECT * FROM run WHERE workspace_id = $w AND conversation_id = $c " +
                "AND state NOT IN ('CLOSED','INTERRUPTED','ABANDONED') ORDER BY id DESC LIMIT 1",
                MapRun, ("$w", ws), ("$c", conversationId ?? "")).FirstOrDefault();
            if (existing is not null)
            {
                throw new InvalidOperationException(
                    $"conversation '{conversationId}' 已有活动 Run {existing.RunKey}（issue={existing.IssueId}, state={existing.State}）");
            }

            // 不变式②：同一 issue 同时最多一个非终态 Run。
            var existingIssue = _db.Query(
                "SELECT * FROM run WHERE workspace_id = $w AND issue_id = $i " +
                "AND state NOT IN ('CLOSED','INTERRUPTED','ABANDONED') ORDER BY id DESC LIMIT 1",
                MapRun, ("$w", ws), ("$i", issueId)).FirstOrDefault();
            if (existingIssue is not null)
            {
                throw new InvalidOperationException(
                    $"issue {issueId} 已有非终态 Run {existingIssue.RunKey}（state={existingIssue.State}）");
            }

            var id = _db.ExecScalar(
                "INSERT INTO run(workspace_id, issue_id, conversation_id, instance_pid, state, owner, claimed_at, retry_count, last_error) " +
                "VALUES ($w, $i, $c, $p, 'CLAIMED', $o, $t, $r, '')",
                ("$w", ws), ("$i", issueId), ("$c", conversationId ?? ""), ("$p", pid), ("$o", owner ?? ""),
                ("$t", now), ("$r", retryCount));
            _db.Exec("INSERT INTO run_event(run_id, ts, kind, payload_json) VALUES ($r, $t, 'state_change', $p)",
                ("$r", id), ("$t", now), ("$p", Payload(new { from = "", to = RunStates.Claimed, issueId, conversationId = conversationId ?? "" })));
            return _db.Query("SELECT * FROM run WHERE id = $id", MapRun, ("$id", id)).First();
        }
    }

    /// <summary>
    /// 状态迁移：校验合法性（非法抛 <see cref="InvalidOperationException"/>）并记录 <c>run_event</c>。
    /// <paramref name="kind"/> 缺省为 <c>state_change</c>。
    /// </summary>
    public RunRecord TransitionRun(long runId, string to, string kind = RunEventKinds.StateChange, object? payload = null)
    {
        var now = Now();
        lock (_gate)
        {
            var run = _db.Query("SELECT * FROM run WHERE id = $id", MapRun, ("$id", runId)).FirstOrDefault()
                ?? throw new InvalidOperationException($"run {runId} 不存在");
            if (!IsLegalTransition(run.State, to))
            {
                throw new InvalidOperationException($"非法 Run 状态迁移：{run.State} → {to}（run={run.RunKey}）");
            }

            var sets = new List<string> { "state = $s" };
            var args = new List<(string, object?)> { ("$s", to), ("$id", runId) };
            if (to == RunStates.Closed)
            {
                sets.Add("closed_at = $t");
                args.Add(("$t", now));
            }
            if (to == RunStates.QaPassed)
            {
                sets.Add("verified_at = $t");
                args.Add(("$t", now));
            }
            _db.Exec($"UPDATE run SET {string.Join(", ", sets)} WHERE id = $id", args.ToArray());

            var eventPayload = payload is null
                ? Payload(new { from = run.State, to })
                : MergePayload(new { from = run.State, to }, payload);
            _db.Exec("INSERT INTO run_event(run_id, ts, kind, payload_json) VALUES ($r, $t, $k, $p)",
                ("$r", runId), ("$t", now), ("$k", kind), ("$p", eventPayload));
            return _db.Query("SELECT * FROM run WHERE id = $id", MapRun, ("$id", runId)).First();
        }
    }

    /// <summary>记录 QA 开始（只在 Run 为 QA_RUNNING 时记录 qa_started_at 与 qa_started 事件）。</summary>
    public void MarkQaStarted(long runId)
    {
        var now = Now();
        lock (_gate)
        {
            var state = _db.Query("SELECT state FROM run WHERE id = $id", r => r.Str("state"), ("$id", runId)).FirstOrDefault();
            if (state != RunStates.QaRunning) return;
            _db.Exec("UPDATE run SET qa_started_at = $t WHERE id = $id", ("$t", now), ("$id", runId));
            _db.Exec("INSERT INTO run_event(run_id, ts, kind, payload_json) VALUES ($r, $t, 'qa_started', '{}')", ("$r", runId), ("$t", now));
        }
    }

    public void SetRunCloseReason(long runId, string reason)
    {
        lock (_gate)
        {
            _db.Exec("UPDATE run SET close_reason = $s WHERE id = $id", ("$s", reason ?? ""), ("$id", runId));
        }
    }

    public void SetRunBuildHash(long runId, string buildHash)
    {
        lock (_gate)
        {
            _db.Exec("UPDATE run SET build_hash = $h WHERE id = $id", ("$h", buildHash ?? ""), ("$id", runId));
        }
    }

    /// <summary>更新 Run 的重试计数（retry_count，设计 §6.3-7 / §6.4）。</summary>
    public void SetRunRetryCount(long runId, int retryCount)
    {
        lock (_gate)
        {
            _db.Exec("UPDATE run SET retry_count = $r WHERE id = $id", ("$r", retryCount), ("$id", runId));
        }
    }

    /// <summary>更新 Run 的最近错误（last_error）。</summary>
    public void SetRunLastError(long runId, string error)
    {
        lock (_gate)
        {
            _db.Exec("UPDATE run SET last_error = $e WHERE id = $id", ("$e", error ?? ""), ("$id", runId));
        }
    }

    /// <summary>人工重试时设置连续错误计数基线（只统计基线之后的 qa_jobs）。</summary>
    public void SetRunQaErrorBaseline(long runId, long qaJobId)
    {
        SetSetting($"run.errorBaseline.{runId}", qaJobId.ToString());
    }

    /// <summary>某 Run 最近一个 qa_jobs.id（无则 0）。</summary>
    public long LastQaJobIdForRun(long runId)
    {
        lock (_gate)
        {
            return _db.Query("SELECT COALESCE(MAX(id), 0) AS m FROM qa_jobs WHERE run_id = $r",
                r => r.Long("m"), ("$r", runId)).FirstOrDefault();
        }
    }

    /// <summary>
    /// 某 Run 连续可重试 QA_ERROR 次数（设计 §6.4）：按 qa_jobs 倒序统计该 Run 最近连续的 error 作业数，
    /// 遇到 passed/failed、越界（report 含 [QA_VIOLATION]）或人工重试基线即停止。
    /// </summary>
    public int ConsecutiveQaErrors(long runId)
    {
        var baseline = long.TryParse(GetSetting($"run.errorBaseline.{runId}"), out var b) ? b : 0;
        lock (_gate)
        {
            var rows = _db.Query(
                "SELECT status, report FROM qa_jobs WHERE run_id = $r AND id > $base ORDER BY id DESC LIMIT 50",
                r => (Status: r.Str("status"), Report: r.Str("report")), ("$r", runId), ("$base", baseline)).ToList();
            var count = 0;
            foreach (var row in rows)
            {
                if (!string.Equals(row.Status, "error", StringComparison.OrdinalIgnoreCase)) break;
                if (row.Report.Contains("[QA_VIOLATION]", StringComparison.Ordinal)) break;
                count++;
            }
            return count;
        }
    }

    /// <summary>
    /// 人工重试（POST /api/runs/{id}/retry，设计 §6.4 / §8.1）：仅允许 INTERRUPTED / QA_UNAVAILABLE / BLOCKED → CODING，
    /// 清空 last_error 与 retry_count（给新的一轮配额）并写 run_event。状态不允许时返回 null。
    /// </summary>
    public RunRecord? RetryRun(long runId, string operatorName = "api")
    {
        var run = GetRun(runId);
        if (run is null) return null;
        if (!IsLegalTransition(run.State, RunStates.Coding)) return null;
        if (run.State == RunStates.Coding) return run;
        var updated = TransitionRun(runId, RunStates.Coding, RunEventKinds.StateChange, new { reason = "manual_retry", by = operatorName });
        SetRunLastError(runId, "");
        SetRunRetryCount(runId, 0);
        SetRunQaErrorBaseline(runId, LastQaJobIdForRun(runId));
        updated.LastError = "";
        updated.RetryCount = 0;
        return updated;
    }

    /// <summary>放弃 Run（POST /api/runs/{id}/abandon）：非终态 → ABANDONED，写 run_event。终态/不存在返回 null。</summary>
    public RunRecord? AbandonRun(long runId, string reason = "", string operatorName = "api")
    {
        var run = GetRun(runId);
        if (run is null) return null;
        if (!IsLegalTransition(run.State, RunStates.Abandoned)) return null;
        return TransitionRun(runId, RunStates.Abandoned, RunEventKinds.Abandoned, new { reason, by = operatorName });
    }

    /// <summary>追加一条 run_event（不做状态迁移），用于告警/记录（如 <c>alert</c>）。</summary>
    public void AppendRunEvent(long runId, string kind, object? payload = null)
    {
        lock (_gate)
        {
            _db.Exec("INSERT INTO run_event(run_id, ts, kind, payload_json) VALUES ($r, $t, $k, $p)",
                ("$r", runId), ("$t", Now()), ("$k", kind), ("$p", Payload(payload ?? new { })));
        }
    }

    /// <summary>Server 重启恢复：把未完成的 Run 置 <c>INTERRUPTED</c>（写 last_error 与 run_event），返回受影响列表。</summary>
    public List<RunRecord> InterruptRunningOnStartup(string reason = RunInterruptReasons.ServerRestart)
    {
        var now = Now();
        lock (_gate)
        {
            // 只中断「未完成」的 Run：QA_PASSED / QA_UNAVAILABLE / BLOCKED 仍是非终态（等待人工关单/重试），保留给重启后继续处理。
            var running = _db.Query(
                "SELECT * FROM run WHERE state IN ('CLAIMED','CODING','QA_RUNNING') ORDER BY id",
                MapRun).ToList();
            foreach (var run in running)
            {
                _db.Exec("UPDATE run SET state = 'INTERRUPTED', last_error = $e WHERE id = $id", ("$e", reason), ("$id", run.Id));
                _db.Exec("INSERT INTO run_event(run_id, ts, kind, payload_json) VALUES ($r, $t, 'interrupted', $p)",
                    ("$r", run.Id), ("$t", now),
                    ("$p", Payload(new { from = run.State, to = RunStates.Interrupted, reason })));
                run.State = RunStates.Interrupted;
                run.LastError = reason;
            }
            return running;
        }
    }

    /// <summary>幂等确认：给定 run 的最近一条 verdict 是否为本 Run 的 passed（QA_PASSED 的唯一依据）。</summary>
    public bool HasPassingVerdictForRun(long runId)
    {
        lock (_gate)
        {
            var v = _db.Query(
                "SELECT status FROM qa_verdicts WHERE run_id = $r ORDER BY id DESC LIMIT 1",
                r => r.Str("status"), ("$r", runId)).FirstOrDefault();
            return v is not null && string.Equals(v, "passed", StringComparison.OrdinalIgnoreCase);
        }
    }

    // ── 扩展表最小 CRUD（settings / invocation_audit） ────────

    public string? GetSetting(string key)
    {
        lock (_gate)
        {
            return _db.Query("SELECT value FROM settings WHERE key = $k", r => r.Str("value"), ("$k", key)).FirstOrDefault();
        }
    }

    public void SetSetting(string key, string value)
    {
        lock (_gate)
        {
            _db.Exec("INSERT INTO settings(key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v", ("$k", key), ("$v", value));
        }
    }

    public void AddInvocationAudit(string conversationId, string workspace, string tool, string upstream, bool ok,
        long durationMs, string error = "")
    {
        lock (_gate)
        {
            _db.Exec(
                "INSERT INTO invocation_audit(ts, conversation_id, workspace_id, tool, upstream, ok, duration_ms, error) " +
                "VALUES ($t, $c, $w, $tool, $u, $ok, $d, $e)",
                ("$t", Now()), ("$c", conversationId ?? ""), ("$w", string.IsNullOrWhiteSpace(workspace) ? "" : NormalizePath(workspace)),
                ("$tool", tool ?? ""), ("$u", upstream ?? ""), ("$ok", ok ? 1 : 0), ("$d", durationMs), ("$e", error ?? ""));
        }
    }

    private static RunRecord MapRun(SqliteRow r) => new()
    {
        Id = r.Long("id"), WorkspaceId = r.Str("workspace_id"), IssueId = r.Str("issue_id"),
        ConversationId = r.Str("conversation_id"), InstancePid = (int)r.Long("instance_pid"), State = r.Str("state"),
        Owner = r.Str("owner"), ClaimedAt = r.Str("claimed_at"), QaStartedAt = r.Str("qa_started_at"),
        VerifiedAt = r.Str("verified_at"), ClosedAt = r.Str("closed_at"), CloseReason = r.Str("close_reason"),
        BuildHash = r.Str("build_hash"), RetryCount = (int)r.Long("retry_count"), LastError = r.Str("last_error")
    };

    private static string Payload(object value) => JsonSerializer.Serialize(value);

    private static string MergePayload(object basePayload, object extra)
    {
        using var a = JsonDocument.Parse(Payload(basePayload));
        using var b = JsonDocument.Parse(Payload(extra));
        var merged = new Dictionary<string, JsonElement>();
        foreach (var p in a.RootElement.EnumerateObject()) merged[p.Name] = p.Value;
        foreach (var p in b.RootElement.EnumerateObject()) merged[p.Name] = p.Value;
        return JsonSerializer.Serialize(merged);
    }
}
