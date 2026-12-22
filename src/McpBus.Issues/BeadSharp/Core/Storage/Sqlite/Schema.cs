namespace BeadSharp.Core.Storage.Sqlite;

/// <summary>
/// Schema v2: every table carries a <c>project</c> column so one database file can hold
/// several projects side by side (the server keeps all of them in a single <c>bds.db</c>).
///
/// v1 was one file per project with no tenant column; <see cref="Migrations"/> rewrites such a
/// file in place, stamping every row with project <c>''</c> (the single-project tenant).
/// </summary>
internal static class Schema
{
    public const int Version = 2;

    /// <summary>Column that scopes a row to one project; <c>''</c> is the sole tenant of a local file.</summary>
    public const string ProjectColumn = "project";

    /// <summary>Every column of <c>issues</c> except the tenant column, in table order.</summary>
    public const string IssueColumns =
        "id, title, description, design, acceptance_criteria, notes, spec_id, status, priority, " +
        "issue_type, assignee, owner, estimated_minutes, created_at, created_by, updated_at, " +
        "started_at, closed_at, close_reason, closed_by_session, due_at, defer_until, external_ref, " +
        "source_system, metadata, pinned, is_template, ephemeral";

    public const string Ddl = """
CREATE TABLE IF NOT EXISTS meta (
    project TEXT NOT NULL DEFAULT '',
    key     TEXT NOT NULL,
    value   TEXT NOT NULL,
    PRIMARY KEY (project, key)
);

CREATE TABLE IF NOT EXISTS config (
    project TEXT NOT NULL DEFAULT '',
    key     TEXT NOT NULL,
    value   TEXT NOT NULL,
    PRIMARY KEY (project, key)
);

CREATE TABLE IF NOT EXISTS issues (
    project             TEXT NOT NULL DEFAULT '',
    id                  TEXT NOT NULL,
    title               TEXT NOT NULL,
    description         TEXT NOT NULL DEFAULT '',
    design              TEXT NOT NULL DEFAULT '',
    acceptance_criteria TEXT NOT NULL DEFAULT '',
    notes               TEXT NOT NULL DEFAULT '',
    spec_id             TEXT NOT NULL DEFAULT '',
    status              TEXT NOT NULL DEFAULT 'open',
    priority            INTEGER NOT NULL DEFAULT 2,
    issue_type          TEXT NOT NULL DEFAULT 'task',
    assignee            TEXT NOT NULL DEFAULT '',
    owner               TEXT NOT NULL DEFAULT '',
    estimated_minutes   INTEGER,
    created_at          TEXT NOT NULL,
    created_by          TEXT NOT NULL DEFAULT '',
    updated_at          TEXT NOT NULL,
    started_at          TEXT,
    closed_at           TEXT,
    close_reason        TEXT NOT NULL DEFAULT '',
    closed_by_session   TEXT NOT NULL DEFAULT '',
    due_at              TEXT,
    defer_until         TEXT,
    external_ref        TEXT NOT NULL DEFAULT '',
    source_system       TEXT NOT NULL DEFAULT '',
    metadata            TEXT NOT NULL DEFAULT '',
    pinned              INTEGER NOT NULL DEFAULT 0,
    is_template         INTEGER NOT NULL DEFAULT 0,
    ephemeral           INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (project, id)
);

-- Every index starts with `project` so a query for one tenant never scans another's rows.
-- `priority`/`status` indexes carry `created_at` too: the default list order is
-- `priority, created_at`, and without the trailing column SQLite has to sort the tenant's
-- whole issue set in a temporary B-tree before it can apply LIMIT.
CREATE INDEX IF NOT EXISTS idx_issues_status   ON issues(project, status, priority, created_at);
CREATE INDEX IF NOT EXISTS idx_issues_priority ON issues(project, priority, created_at);
CREATE INDEX IF NOT EXISTS idx_issues_created  ON issues(project, created_at);
CREATE INDEX IF NOT EXISTS idx_issues_updated  ON issues(project, updated_at);
CREATE INDEX IF NOT EXISTS idx_issues_assignee ON issues(project, assignee);
CREATE INDEX IF NOT EXISTS idx_issues_type     ON issues(project, issue_type);

CREATE TABLE IF NOT EXISTS dependencies (
    project       TEXT NOT NULL DEFAULT '',
    issue_id      TEXT NOT NULL,
    depends_on_id TEXT NOT NULL,
    type          TEXT NOT NULL,
    created_at    TEXT NOT NULL,
    created_by    TEXT NOT NULL DEFAULT '',
    metadata      TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (project, issue_id, depends_on_id, type)
);

-- Reverse lookups ("what blocks/blocks-by/children of X") are covered by this index, so the
-- joined `issue_id` column saves the row fetch that a plain (project, depends_on_id, type) needs.
CREATE INDEX IF NOT EXISTS idx_dependencies_target ON dependencies(project, depends_on_id, type, issue_id);

CREATE TABLE IF NOT EXISTS labels (
    project  TEXT NOT NULL DEFAULT '',
    issue_id TEXT NOT NULL,
    label    TEXT NOT NULL,
    PRIMARY KEY (project, issue_id, label)
);

CREATE INDEX IF NOT EXISTS idx_labels_label ON labels(project, label);

CREATE TABLE IF NOT EXISTS comments (
    project    TEXT NOT NULL DEFAULT '',
    id         TEXT NOT NULL,
    issue_id   TEXT NOT NULL,
    author     TEXT NOT NULL DEFAULT '',
    text       TEXT NOT NULL,
    created_at TEXT NOT NULL,
    PRIMARY KEY (project, id)
);

CREATE INDEX IF NOT EXISTS idx_comments_issue ON comments(project, issue_id, created_at);

CREATE TABLE IF NOT EXISTS events (
    seq        INTEGER PRIMARY KEY AUTOINCREMENT,
    project    TEXT NOT NULL DEFAULT '',
    kind       TEXT NOT NULL,
    issue_id   TEXT NOT NULL DEFAULT '',
    actor      TEXT NOT NULL DEFAULT '',
    payload    TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_events_issue ON events(project, issue_id, seq);
CREATE INDEX IF NOT EXISTS idx_events_stream ON events(project, seq);

CREATE TABLE IF NOT EXISTS issue_history (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    project    TEXT NOT NULL DEFAULT '',
    issue_id   TEXT NOT NULL,
    actor      TEXT NOT NULL DEFAULT '',
    snapshot   TEXT NOT NULL,
    created_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_history_issue ON issue_history(project, issue_id, id);

CREATE VIEW IF NOT EXISTS bd_events_seq AS
    SELECT project, 0 AS id, COALESCE(MAX(seq), 0) + 1 AS next_seq FROM events GROUP BY project;
""";
}
