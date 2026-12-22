using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McpBus.Issues;

namespace McpBus.Shared;

/// <summary>
/// Server 侧的最小状态存储：SQLite 文件放在 exe 同目录（设计约定：日志/配置/Key 统一收进 SQLite）。
/// 一期保存：登记工作区、QA job/verdict；后续里程碑扩展为完整 Run 状态机。
/// </summary>
public sealed partial class McpBusStore : IDisposable
{
    private readonly object _gate = new();
    private readonly SqliteConnection _db;

    public McpBusStore(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _db = new SqliteConnection(DatabasePath);
        _db.Open();
        _db.Exec("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS workspaces (
                path        TEXT PRIMARY KEY,
                display_name TEXT NOT NULL DEFAULT '',
                created_at  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS qa_jobs (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                workspace    TEXT NOT NULL,
                issue_id     TEXT NOT NULL DEFAULT '',
                job_id       TEXT NOT NULL DEFAULT '',
                status       TEXT NOT NULL DEFAULT 'running',
                report       TEXT NOT NULL DEFAULT '',
                created_at   TEXT NOT NULL,
                finished_at  TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS qa_verdicts (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                workspace   TEXT NOT NULL,
                issue_id    TEXT NOT NULL DEFAULT '',
                qa_job_id   INTEGER NOT NULL DEFAULT 0,
                status      TEXT NOT NULL DEFAULT '',
                summary     TEXT NOT NULL DEFAULT '',
                job_id      TEXT NOT NULL DEFAULT '',
                report      TEXT NOT NULL DEFAULT '',
                created_at  TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_verdict_issue ON qa_verdicts(workspace, issue_id, id);
            """);
        // M2：§5.2 的 run / run_event（以及 qa_job / qa_verdict / invocation_audit / settings 的扩展列）。
        EnsureRunSchema();
        EnsureBlockerSchema();
    }

    public string DatabasePath { get; }

    public void AddWorkspace(string path, string? displayName = null)
    {
        var full = NormalizePath(path);
        lock (_gate)
        {
            _db.Exec(
                "INSERT INTO workspaces(path, display_name, created_at) VALUES ($p, $n, $c) " +
                "ON CONFLICT(path) DO UPDATE SET display_name = CASE WHEN $n <> '' THEN $n ELSE display_name END",
                ("$p", full), ("$n", displayName ?? ""), ("$c", DateTimeOffset.UtcNow.ToString("O")));
        }
    }

    public bool RemoveWorkspace(string path)
    {
        var full = NormalizePath(path);
        lock (_gate) return _db.Exec("DELETE FROM workspaces WHERE path = $p", ("$p", full)) > 0;
    }

    public List<WorkspaceDto> ListWorkspaces()
    {
        lock (_gate)
        {
            return _db.Query("SELECT path, display_name, created_at FROM workspaces ORDER BY created_at",
                r => new WorkspaceDto { Path = r.Str("path"), Project = r.Str("display_name") }).ToList();
        }
    }

    public bool IsRegistered(string path)
    {
        var full = NormalizePath(path);
        lock (_gate)
        {
            foreach (var row in _db.Query("SELECT path FROM workspaces", r => r.Str("path")))
            {
                if (string.Equals(NormalizePath(row), full, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    public QaJobRecord CreateQaJob(string workspace, string issueId, string jobId, long runId = 0)
    {
        var now = Now();
        lock (_gate)
        {
            var id = _db.ExecScalar(
                "INSERT INTO qa_jobs(workspace, issue_id, job_id, status, created_at, run_id, started_at) VALUES ($w, $i, $j, 'running', $c, $r, $c)",
                ("$w", NormalizePath(workspace)), ("$i", issueId), ("$j", jobId), ("$c", now), ("$r", runId));
            return new QaJobRecord
            {
                Id = id, WorkspacePath = workspace, IssueId = issueId, JobId = jobId, Status = "running",
                CreatedAt = now, StartedAt = now, RunId = runId > 0 ? runId : null
            };
        }
    }

    public void FinishQaJob(long id, string status, string report)
    {
        lock (_gate)
        {
            _db.Exec("UPDATE qa_jobs SET status = $s, report = $r, finished_at = $f WHERE id = $id",
                ("$s", status), ("$r", report), ("$f", Now()), ("$id", id));
        }
    }

    public QaJobRecord? GetQaJob(long id)
    {
        lock (_gate)
        {
            return _db.Query("SELECT id, workspace, issue_id, job_id, status, report, created_at, finished_at, run_id, started_at, pid FROM qa_jobs WHERE id = $id",
                MapQaJob, ("$id", id)).FirstOrDefault();
        }
    }

    /// <summary>记录/清空某 QA 作业的执行器 PID（MCPBUS_JOB 对应进程，供重启清理）。</summary>
    public void SetQaJobPid(string jobId, int pid)
    {
        lock (_gate)
        {
            _db.Exec("UPDATE qa_jobs SET pid = $p WHERE job_id = $j", ("$p", pid), ("$j", jobId ?? ""));
        }
    }

    /// <summary>清理残留执行器后，清空所有未结束作业的 PID 记录。</summary>
    public void ClearQaJobPids()
    {
        lock (_gate)
        {
            _db.Exec("UPDATE qa_jobs SET pid = 0 WHERE status = 'running'");
        }
    }

    /// <summary>未完成（status='running'）的 QA 作业；Server 重启时据此清理残留执行器。</summary>
    public List<QaJobRecord> UnfinishedQaJobs()
    {
        lock (_gate)
        {
            return _db.Query(
                "SELECT id, workspace, issue_id, job_id, status, report, created_at, finished_at, run_id, started_at, pid FROM qa_jobs WHERE status = 'running' ORDER BY id",
                MapQaJob).ToList();
        }
    }

    private static QaJobRecord MapQaJob(SqliteRow r) => new()
    {
        Id = r.Long("id"), WorkspacePath = r.Str("workspace"), IssueId = r.Str("issue_id"),
        JobId = r.Str("job_id"), Status = r.Str("status"), Report = r.Str("report"),
        CreatedAt = r.Str("created_at"), FinishedAt = r.Str("finished_at"),
        RunId = r.Long("run_id") > 0 ? r.Long("run_id") : null, StartedAt = r.Str("started_at"),
        Pid = (int)r.Long("pid")
    };

    public QaVerdict AddVerdict(string workspace, string issueId, long qaJobId, string status, string summary, string jobId, string report,
        long runId = 0, string source = "", string buildHashAfter = "")
    {
        var now = Now();
        var passed = string.Equals(status, "passed", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        lock (_gate)
        {
            var id = _db.ExecScalar(
                "INSERT INTO qa_verdicts(workspace, issue_id, qa_job_id, status, summary, job_id, report, created_at, run_id, passed, source, build_hash_after) " +
                "VALUES ($w, $i, $q, $s, $m, $j, $r, $c, $run, $p, $src, $bh)",
                ("$w", NormalizePath(workspace)), ("$i", issueId), ("$q", qaJobId), ("$s", status),
                ("$m", summary), ("$j", jobId), ("$r", report), ("$c", now), ("$run", runId), ("$p", passed), ("$src", source),
                ("$bh", buildHashAfter ?? ""));
            return new QaVerdict
            {
                Id = id, WorkspacePath = workspace, IssueId = issueId, QaJobId = qaJobId, Status = status,
                Summary = summary, JobId = jobId, Report = report, CreatedAt = now, RunId = runId > 0 ? runId : null, Passed = passed == 1
            };
        }
    }

    public QaVerdict? LastVerdict(string workspace, string issueId)
    {
        var full = NormalizePath(workspace);
        lock (_gate)
        {
            return _db.Query(
                "SELECT id, workspace, issue_id, qa_job_id, status, summary, job_id, report, created_at, run_id, passed " +
                "FROM qa_verdicts WHERE workspace = $w AND issue_id = $i ORDER BY id DESC LIMIT 1",
                MapVerdict, ("$w", full), ("$i", issueId)).FirstOrDefault();
        }
    }

    public List<QaVerdict> Verdicts(string workspace, string issueId, int limit = 20)
    {
        var full = NormalizePath(workspace);
        lock (_gate)
        {
            return _db.Query(
                "SELECT id, workspace, issue_id, qa_job_id, status, summary, job_id, report, created_at, run_id, passed " +
                "FROM qa_verdicts WHERE workspace = $w AND issue_id = $i ORDER BY id DESC LIMIT $l",
                MapVerdict, ("$w", full), ("$i", issueId), ("$l", limit)).ToList();
        }
    }

    public QaVerdict? VerdictById(long id)
    {
        lock (_gate)
        {
            return _db.Query(
                "SELECT id, workspace, issue_id, qa_job_id, status, summary, job_id, report, created_at, run_id, passed " +
                "FROM qa_verdicts WHERE id = $id", MapVerdict, ("$id", id)).FirstOrDefault();
        }
    }

    public long? LastVerdictId(string workspace, string issueId) => LastVerdict(workspace, issueId)?.Id;

    public bool HasPassedVerdict(string workspace, string issueId)
    {
        var v = LastVerdict(workspace, issueId);
        return v is not null && string.Equals(v.Status, "passed", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => _db.Dispose();

    private static QaVerdict MapVerdict(SqliteRow r)
    {
        var runId = r.Long("run_id");
        return new QaVerdict
        {
            Id = r.Long("id"), WorkspacePath = r.Str("workspace"), IssueId = r.Str("issue_id"),
            QaJobId = r.Long("qa_job_id"), Status = r.Str("status"), Summary = r.Str("summary"),
            JobId = r.Str("job_id"), Report = r.Str("report"), CreatedAt = r.Str("created_at"),
            RunId = runId > 0 ? runId : null, Passed = string.Equals(r.Str("status"), "passed", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    public static string NormalizePath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

/// <summary>极简 Microsoft.Data.Sqlite 包装（参数化、无反射）。</summary>
public sealed class SqliteConnection : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;

    public SqliteConnection(string path)
    {
        _conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
    }

    public void Open() => _conn.Open();

    public int Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public long ExecScalar(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql + "; SELECT last_insert_rowid();";
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = cmd.ExecuteScalar();
        return result is null or DBNull ? 0 : Convert.ToInt64(result);
    }

    public IEnumerable<T> Query<T>(string sql, Func<SqliteRow, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(map(new SqliteRow(reader)));
        }
        return rows;
    }

    public void Dispose() => _conn.Dispose();
}

public sealed class SqliteRow
{
    private readonly System.Data.Common.DbDataReader _reader;

    public SqliteRow(System.Data.Common.DbDataReader reader) => _reader = reader;

    public string Str(string name)
    {
        var i = _reader.GetOrdinal(name);
        return _reader.IsDBNull(i) ? "" : _reader.GetString(i);
    }

    public long Long(string name)
    {
        var i = _reader.GetOrdinal(name);
        return _reader.IsDBNull(i) ? 0 : _reader.GetInt64(i);
    }
}

