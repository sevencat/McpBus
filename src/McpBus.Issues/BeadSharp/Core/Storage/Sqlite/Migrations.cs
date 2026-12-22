namespace BeadSharp.Core.Storage.Sqlite;

/// <summary>
/// Brings an existing database file up to <see cref="Schema.Version"/>.
///
/// Only one upgrade exists so far: v1 kept one file per project with no tenant column, v2 keeps
/// every project in one file with a <c>project</c> column. Because SQLite cannot add a column to a
/// primary key, that upgrade is a table rebuild (rename, create, copy, drop) rather than an
/// <c>ALTER TABLE</c>; the rows of a v1 file all belong to the single-project tenant <c>''</c>.
/// </summary>
internal static class Migrations
{
    /// <summary>Suffix used for the old tables while they are being copied across.</summary>
    private const string LegacySuffix = "__v1";

    /// <summary>Index names v1 may have created; dropped first so the v2 indexes can take their names.</summary>
    private static readonly string[] LegacyIndexes =
    [
        "idx_issues_status", "idx_issues_updated", "idx_issues_priority", "idx_issues_assignee",
        "idx_issues_type", "idx_dependencies_target", "idx_labels_label", "idx_comments_issue",
        "idx_events_issue", "idx_history_issue"
    ];

    private static readonly string[] Tables =
    [
        "meta", "config", "issues", "dependencies", "labels", "comments", "events", "issue_history"
    ];

    /// <summary>
    /// Migrates <paramref name="db"/> in place and reports whether the file was rewritten. Safe to
    /// call on every open: a current file costs one <c>PRAGMA table_info</c> plus a few
    /// <c>PRAGMA index_info</c> reads.
    /// </summary>
    public static bool Apply(SqliteDatabase db)
    {
        if (IsLegacy(db))
        {
            Rebuild(db);
            db.Exec($"PRAGMA user_version = {Schema.Version}");
            return true;
        }

        return WidenIndexes(db);
    }

    /// <summary>v1 → v2: one file per project becomes one file with a tenant column on every table.</summary>
    private static void Rebuild(SqliteDatabase db)
    {
        db.Transaction(() =>
        {
            // A previous attempt may have died mid-way; start from a clean slate.
            foreach (var table in Tables) db.Exec($"DROP TABLE IF EXISTS {table}{LegacySuffix}");
            db.Exec("DROP VIEW IF EXISTS bd_events_seq");
            foreach (var index in LegacyIndexes) db.Exec($"DROP INDEX IF EXISTS {index}");

            foreach (var table in Tables)
            {
                if (HasTable(db, table)) db.Exec($"ALTER TABLE {table} RENAME TO {table}{LegacySuffix}");
            }

            // Creates the v2 tables; the legacy ones are still around, under the suffix.
            db.Exec(Schema.Ddl);

            Copy(db, "meta", "key, value");
            Copy(db, "config", "key, value");
            Copy(db, "issues", Schema.IssueColumns);
            Copy(db, "dependencies", "issue_id, depends_on_id, type, created_at, created_by, metadata");
            Copy(db, "labels", "issue_id, label");
            Copy(db, "comments", "id, issue_id, author, text, created_at");
            Copy(db, "events", "seq, kind, issue_id, actor, payload, created_at");
            Copy(db, "issue_history", "id, issue_id, actor, snapshot, created_at");

            foreach (var table in Tables) db.Exec($"DROP TABLE IF EXISTS {table}{LegacySuffix}");
        });

        // Fresh statistics for the planner; a rebuilt file has none.
        db.Exec("ANALYZE");
    }

    /// <summary>
    /// An early v2 file created the sort indexes without their trailing <c>created_at</c> column (and
    /// the dependency index without <c>issue_id</c>). <c>CREATE INDEX IF NOT EXISTS</c> cannot change an
    /// existing index, so those definitions are dropped here once; <see cref="Schema.Ddl"/> recreates
    /// them right after with the wider column list.
    /// </summary>
    private static bool WidenIndexes(SqliteDatabase db)
    {
        var changed = Widen(db, "idx_issues_priority", "created_at");
        changed |= Widen(db, "idx_issues_status", "created_at");
        changed |= Widen(db, "idx_dependencies_target", "issue_id");
        return changed;
    }

    private static bool Widen(SqliteDatabase db, string index, string trailingColumn)
    {
        var columns = db.Query($"SELECT name FROM pragma_index_info('{index}')", [], r => r.Str("name"));
        if (columns.Count == 0 || columns.Contains(trailingColumn)) return false;
        db.Exec($"DROP INDEX IF EXISTS {index}");
        return true;
    }

    /// <summary>
    /// True for a pre-tenant (v1) file: it has tables but <c>issues</c> has no project column.
    ///
    /// v1 never wrote <c>user_version</c>, so the marker alone rules it out — that keeps the 30-column
    /// <c>PRAGMA table_info</c> off the path of every command run against a current file.
    /// </summary>
    private static bool IsLegacy(SqliteDatabase db) =>
        (db.ScalarLong("PRAGMA user_version") ?? 0) != Schema.Version
        && HasTable(db, "issues")
        && !HasColumn(db, "issues", Schema.ProjectColumn);

    private static void Copy(SqliteDatabase db, string table, string columns)
    {
        if (!HasTable(db, table + LegacySuffix)) return;
        db.Exec($"INSERT INTO {table} (project, {columns}) SELECT '', {columns} FROM {table}{LegacySuffix}");
    }

    private static bool HasTable(SqliteDatabase db, string table) =>
        (db.ScalarLong("SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = ?", table) ?? 0) != 0;

    private static bool HasColumn(SqliteDatabase db, string table, string column) =>
        db.Query($"PRAGMA table_info({table})", [], r => r.Str("name"))
            .Exists(name => name.Equals(column, StringComparison.OrdinalIgnoreCase));
}
