using BeadSharp.Core.Support;

namespace BeadSharp.Core.Storage.Sqlite;

/// <summary>
/// Folds a pre-shared-database project file (<c>&lt;project&gt;/.bdsharp/bdsharp.db</c>) into the server's
/// single database. The old file is attached read-only in practice (only <c>SELECT</c>s run against it),
/// its rows are copied under the project name, and the file is then renamed to <c>bdsharp.db.imported</c>
/// so the next start does not try again.
/// </summary>
public static class LegacyImport
{
    /// <summary>
    /// Copies <paramref name="legacyPath"/> into <paramref name="sharedPath"/> as tenant
    /// <paramref name="project"/>. Returns false when there is nothing to do: no file, a foreign
    /// database, or a project that already holds data in the shared file.
    /// </summary>
    public static bool Import(string legacyPath, string sharedPath, string project)
    {
        if (!File.Exists(legacyPath)) return false;
        if (string.Equals(Path.GetFullPath(legacyPath), Path.GetFullPath(sharedPath), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            SqliteStore.Probe(legacyPath);
        }
        catch (BeadException)
        {
            return false;
        }

        using (var seed = new SqliteStore(sharedPath, project)) seed.EnsureSchema();

        var imported = false;
        using (var db = new SqliteDatabase(sharedPath))
        {
            db.Exec($"ATTACH DATABASE '{legacyPath.Replace("'", "''")}' AS legacy");
            try
            {
                if (HasTable(db, "issues") && !HasTenant(db, project))
                {
                    var singleTenant = !HasColumn(db, "issues", Schema.ProjectColumn);
                    db.Transaction(() => CopyAll(db, project, singleTenant));
                    imported = true;
                }
            }
            finally
            {
                db.Exec("DETACH DATABASE legacy");
            }
        }

        if (imported)
        {
            // The copy roughly multiplied the row counts; refresh the planner's statistics once.
            using (var db = new SqliteDatabase(sharedPath)) db.Exec("ANALYZE");
            Retire(legacyPath);
        }
        return imported;
    }

    private static void CopyAll(SqliteDatabase db, string project, bool singleTenant)
    {
        if (HasTable(db, "meta"))
        {
            // schema_version describes the shared file, not the imported project.
            db.Execute(
                "INSERT OR IGNORE INTO main.meta(project, key, value) " +
                "SELECT ?, key, value FROM legacy.meta WHERE key <> 'schema_version'", project);
        }

        Copy(db, project, singleTenant, "config", "key, value");
        Copy(db, project, singleTenant, "issues", Schema.IssueColumns);
        Copy(db, project, singleTenant, "dependencies", "issue_id, depends_on_id, type, created_at, created_by, metadata");
        Copy(db, project, singleTenant, "labels", "issue_id, label");
        Copy(db, project, singleTenant, "comments", "id, issue_id, author, text, created_at");
        // Events and history get fresh sequence numbers; insertion order keeps their relative order.
        Copy(db, project, singleTenant, "events", "kind, issue_id, actor, payload, created_at", "seq");
        Copy(db, project, singleTenant, "issue_history", "issue_id, actor, snapshot, created_at", "id");
    }

    private static void Copy(SqliteDatabase db, string project, bool singleTenant, string table, string columns,
        string? orderBy = null)
    {
        if (!HasTable(db, table)) return;
        var filter = singleTenant ? "" : " WHERE project = ''";
        var order = orderBy is null ? "" : $" ORDER BY {orderBy}";
        db.Execute(
            $"INSERT OR IGNORE INTO main.{table} (project, {columns}) " +
            $"SELECT ?, {columns} FROM legacy.{table}{filter}{order}", project);
    }

    /// <summary>Marks the file as converted so a restarted server does not import it twice.</summary>
    private static void Retire(string legacyPath)
    {
        try
        {
            File.Move(legacyPath, legacyPath + ".imported", overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var side = legacyPath + suffix;
                if (File.Exists(side)) File.Delete(side);
            }
        }
        catch (IOException)
        {
            // The data is already in the shared file; leaving the source behind only costs a retry.
        }
    }

    /// <summary>True when the project already holds anything in the shared file (issues or settings).</summary>
    private static bool HasTenant(SqliteDatabase db, string project) =>
        (db.ScalarLong("SELECT 1 FROM main.issues WHERE project = ? LIMIT 1", project) ?? 0) != 0 ||
        (db.ScalarLong("SELECT 1 FROM main.meta WHERE project = ? LIMIT 1", project) ?? 0) != 0;

    private static bool HasTable(SqliteDatabase db, string table) =>
        (db.ScalarLong("SELECT 1 FROM legacy.sqlite_master WHERE type = 'table' AND name = ?", table) ?? 0) != 0;

    private static bool HasColumn(SqliteDatabase db, string table, string column) =>
        db.Query($"PRAGMA legacy.table_info({table})", [], r => r.Str("name"))
            .Exists(name => name.Equals(column, StringComparison.OrdinalIgnoreCase));
}
