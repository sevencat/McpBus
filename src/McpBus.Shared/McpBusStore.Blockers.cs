using System.Text.Json;

namespace McpBus.Shared;

/// <summary>M2 阻塞项（审批 / 提问 / 报错）与自动放行审计的 SQLite 持久化（设计 §6.6）。</summary>
public sealed partial class McpBusStore
{
    private void EnsureBlockerSchema()
    {
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS blocker (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                kind            TEXT NOT NULL,
                instance_pid    INTEGER NOT NULL DEFAULT 0,
                conversation_id TEXT NOT NULL DEFAULT '',
                request_id      TEXT NOT NULL DEFAULT '',
                tool            TEXT NOT NULL DEFAULT '',
                detail          TEXT NOT NULL DEFAULT '',
                text            TEXT NOT NULL DEFAULT '',
                workspace       TEXT NOT NULL DEFAULT '',
                status          TEXT NOT NULL DEFAULT 'pending',
                resolution      TEXT NOT NULL DEFAULT '',
                option_id       TEXT NOT NULL DEFAULT '',
                created_at      TEXT NOT NULL,
                resolved_at     TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS ix_blocker_status ON blocker(status, id);
            CREATE INDEX IF NOT EXISTS ix_blocker_conv ON blocker(conversation_id, status);
            CREATE UNIQUE INDEX IF NOT EXISTS ix_blocker_request ON blocker(kind, request_id)
                WHERE request_id <> '';
            """);
    }

    public void UpsertBlocker(BlockerDto b)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(b.RequestId))
            {
                var existing = _db.Query("SELECT id FROM blocker WHERE kind=$kind AND request_id=$rid",
                    r => r.Long("id"), ("$kind", b.Kind), ("$rid", b.RequestId)).FirstOrDefault();
                if (existing > 0)
                {
                    _db.Exec("""
                        UPDATE blocker SET detail=$detail, tool=$tool, text=$text, status=$status,
                            resolution=$resolution, option_id=$optionId, resolved_at=$resolvedAt
                        WHERE id=$id
                        """,
                        ("$detail", b.Detail), ("$tool", b.Tool), ("$text", b.Text),
                        ("$status", b.Status), ("$resolution", b.Resolution), ("$optionId", b.OptionId),
                        ("$resolvedAt", b.ResolvedAt), ("$id", existing));
                    return;
                }
            }
            _db.Exec("""
                INSERT INTO blocker(kind, instance_pid, conversation_id, request_id, tool, detail, text,
                    workspace, status, resolution, option_id, created_at, resolved_at)
                VALUES($kind, $pid, $conv, $rid, $tool, $detail, $text, $ws,
                    $status, $resolution, $optionId, $createdAt, $resolvedAt)
                """,
                ("$kind", b.Kind), ("$pid", (long)b.InstancePid), ("$conv", b.ConversationId),
                ("$rid", b.RequestId), ("$tool", b.Tool), ("$detail", b.Detail), ("$text", b.Text),
                ("$ws", b.Workspace), ("$status", b.Status), ("$resolution", b.Resolution),
                ("$optionId", b.OptionId), ("$createdAt", b.CreatedAt), ("$resolvedAt", b.ResolvedAt));
        }
    }

    public bool ResolveBlocker(string requestId, string resolution, string? optionId = null)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return false;
        lock (_gate)
        {
            return _db.Exec("""
                UPDATE blocker SET status='resolved', resolution=$res, option_id=$opt, resolved_at=$now
                WHERE request_id=$rid AND status='pending'
                """, ("$res", resolution), ("$opt", optionId ?? ""),
                ("$now", DateTimeOffset.UtcNow.ToString("O")), ("$rid", requestId)) > 0;
        }
    }

    public List<BlockerDto> ListBlockers(string? workspace = null, bool includeResolved = false, int limit = 100)
    {
        lock (_gate)
        {
            var sql = "SELECT * FROM blocker WHERE 1=1";
            var args = new List<(string, object?)>();
            if (!includeResolved) sql += " AND status='pending'";
            if (!string.IsNullOrWhiteSpace(workspace))
            {
                sql += " AND (workspace=$ws OR workspace='')";
                args.Add(("$ws", workspace));
            }
            sql += " ORDER BY id DESC LIMIT $limit";
            args.Add(("$limit", (long)Math.Clamp(limit, 1, 500)));
            return [.. _db.Query(sql, ReadBlocker, args.ToArray())];
        }
    }

    public int CountActiveBlockers(string? workspace = null)
    {
        lock (_gate)
        {
            var sql = "SELECT COUNT(*) AS n FROM blocker WHERE status='pending'";
            var args = new List<(string, object?)>();
            if (!string.IsNullOrWhiteSpace(workspace))
            {
                sql += " AND (workspace=$ws OR workspace='')";
                args.Add(("$ws", workspace));
            }
            return (int)_db.Query(sql, r => r.Long("n"), args.ToArray()).FirstOrDefault();
        }
    }

    public bool HasActiveBlockers(string? workspace = null) => CountActiveBlockers(workspace) > 0;

    public bool HasActiveBlockerForConversation(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        lock (_gate)
        {
            return _db.Query("SELECT COUNT(*) AS n FROM blocker WHERE status='pending' AND conversation_id=$conv",
                r => r.Long("n"), ("$conv", conversationId)).FirstOrDefault() > 0;
        }
    }

    public void AppendAudit(string tool, bool ok, string? error = null, string? conversationId = null,
        string? workspace = null, long durationMs = 0)
    {
        lock (_gate)
        {
            _db.Exec("""
                INSERT INTO invocation_audit(ts, conversation_id, workspace_id, tool, upstream, ok, duration_ms, error)
                VALUES($ts, $conv, $ws, $tool, $upstream, $ok, $ms, $err)
                """,
                ("$ts", DateTimeOffset.UtcNow.ToString("O")), ("$conv", conversationId ?? ""),
                ("$ws", workspace ?? ""), ("$tool", tool), ("$upstream", ""),
                ("$ok", ok ? 1L : 0L), ("$ms", durationMs), ("$err", error ?? ""));
        }
    }

    public List<InvocationAuditDto> ListAudit(int limit = 100)
    {
        lock (_gate)
        {
            return [.. _db.Query("SELECT * FROM invocation_audit ORDER BY id DESC LIMIT $limit",
                r => new InvocationAuditDto
                {
                    Id = r.Long("id"), Ts = r.Str("ts"), ConversationId = r.Str("conversation_id"),
                    Workspace = r.Str("workspace_id"), Tool = r.Str("tool"), Upstream = r.Str("upstream"),
                    Ok = r.Long("ok") != 0, DurationMs = (int)r.Long("duration_ms"), Error = r.Str("error")
                }, ("$limit", (long)Math.Clamp(limit, 1, 500)))];
        }
    }

    private static BlockerDto ReadBlocker(SqliteRow r) => new()
    {
        Id = r.Long("id"),
        Kind = r.Str("kind"),
        InstancePid = (int)r.Long("instance_pid"),
        ConversationId = r.Str("conversation_id"),
        RequestId = r.Str("request_id"),
        Tool = r.Str("tool"),
        Detail = r.Str("detail"),
        Text = r.Str("text"),
        Workspace = r.Str("workspace"),
        Status = r.Str("status"),
        Resolution = r.Str("resolution"),
        OptionId = r.Str("option_id"),
        CreatedAt = r.Str("created_at"),
        ResolvedAt = r.Str("resolved_at")
    };
}
