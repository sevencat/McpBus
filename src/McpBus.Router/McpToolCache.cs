using Microsoft.Data.Sqlite;

namespace McpBus.Router;

/// <summary>上游工具目录 SQLite 缓存：上游不可用时使用上次缓存（设计 §9.3）。</summary>
public sealed class McpToolCache : IDisposable
{
    private readonly object _gate = new();
    private readonly SqliteConnection _db;

    public McpToolCache(string databasePath)
    {
        var full = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        _db = new SqliteConnection($"Data Source={full}");
        _db.Open();
        _db.Exec("PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;");
        _db.Exec("""
            CREATE TABLE IF NOT EXISTS mcp_tool_cache (
                server       TEXT NOT NULL,
                name         TEXT NOT NULL,
                description  TEXT NOT NULL DEFAULT '',
                input_schema TEXT NOT NULL DEFAULT '{}',
                hash         TEXT NOT NULL DEFAULT '',
                cached_at    TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (server, name)
            );
            """);
    }

    public List<UpstreamTool> Load(string server)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT name, description, input_schema, hash FROM mcp_tool_cache WHERE server = $server ORDER BY name";
            cmd.Parameters.AddWithValue("$server", server);
            using var reader = cmd.ExecuteReader();
            var list = new List<UpstreamTool>();
            while (reader.Read())
            {
                list.Add(new UpstreamTool(server, reader.GetString(0), reader.GetString(1),
                    reader.GetString(2), reader.GetString(3)));
            }
            return list;
        }
    }

    public void Save(string server, IReadOnlyList<UpstreamTool> tools)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using (var del = _db.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM mcp_tool_cache WHERE server = $server";
                del.Parameters.AddWithValue("$server", server);
                del.ExecuteNonQuery();
            }
            foreach (var tool in tools)
            {
                using var ins = _db.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO mcp_tool_cache (server, name, description, input_schema, hash, cached_at)
                    VALUES ($server, $name, $description, $input_schema, $hash, $cached_at)
                    """;
                ins.Parameters.AddWithValue("$server", server);
                ins.Parameters.AddWithValue("$name", tool.Name);
                ins.Parameters.AddWithValue("$description", tool.Description);
                ins.Parameters.AddWithValue("$input_schema", tool.InputSchema);
                ins.Parameters.AddWithValue("$hash", tool.Hash);
                ins.Parameters.AddWithValue("$cached_at", now);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void Clear(string server)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM mcp_tool_cache WHERE server = $server";
            cmd.Parameters.AddWithValue("$server", server);
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate) { try { _db.Dispose(); } catch { } }
    }
}

internal static class SqliteCommandExtensions
{
    internal static void Exec(this SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
