using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BeadSharp.Core.Storage.Sqlite;

/// <summary>Thin wrapper over a prepared statement; disposable, single use.</summary>
public sealed class SqliteStatement : IDisposable
{
    private readonly IntPtr _db;
    private IntPtr _stmt;
    private readonly string _sql;

    internal SqliteStatement(IntPtr db, IntPtr stmt, string sql)
    {
        _db = db;
        _stmt = stmt;
        _sql = sql;
    }

    internal IntPtr Handle => _stmt;

    public int ColumnCount => Sqlite3.ColumnCount(_stmt);

    public string ColumnName(int index) => Sqlite3.ColumnName(_stmt, index);

    public SqliteStatement Bind(object?[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            BindOne(i + 1, args[i]);
        }
        return this;
    }

    private void BindOne(int index, object? value)
    {
        int rc;
        switch (value)
        {
            case null or DBNull:
                rc = Sqlite3.BindNull(_stmt, index);
                break;
            case string s:
                rc = Sqlite3.BindText(_stmt, index, Encoding.UTF8.GetBytes(s));
                break;
            case bool b:
                rc = Sqlite3.BindInt64(_stmt, index, b ? 1 : 0);
                break;
            case int or long or short or byte or sbyte or ushort or uint:
                rc = Sqlite3.BindInt64(_stmt, index, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case ulong ul:
                rc = Sqlite3.BindInt64(_stmt, index, unchecked((long)ul));
                break;
            case double d:
                rc = Sqlite3.BindDouble(_stmt, index, d);
                break;
            case float f:
                rc = Sqlite3.BindDouble(_stmt, index, f);
                break;
            case decimal m:
                rc = Sqlite3.BindDouble(_stmt, index, (double)m);
                break;
            case DateTimeOffset dto:
                rc = Sqlite3.BindText(_stmt, index, Encoding.UTF8.GetBytes(BeadSharp.Core.Support.BeadTime.Format(dto)));
                break;
            case DateTime dt:
                rc = Sqlite3.BindText(_stmt, index, Encoding.UTF8.GetBytes(BeadSharp.Core.Support.BeadTime.Format(new DateTimeOffset(dt, TimeSpan.Zero))));
                break;
            case JsonElement je:
                rc = Sqlite3.BindText(_stmt, index, Encoding.UTF8.GetBytes(je.GetRawText()));
                break;
            default:
                rc = Sqlite3.BindText(_stmt, index, Encoding.UTF8.GetBytes(value.ToString() ?? ""));
                break;
        }

        if (rc != Sqlite3.Ok) throw new SqliteException(rc, Sqlite3.ErrorMessage(_db), _sql);
    }

    /// <summary>Returns true when a row is available, false when the statement is done.</summary>
    public bool Step()
    {
        var rc = Sqlite3.Step(_stmt);
        if (rc == Sqlite3.Row) return true;
        if (rc == Sqlite3.Done) return false;
        throw new SqliteException(rc, Sqlite3.ErrorMessage(_db), _sql);
    }

    public void StepToEnd()
    {
        while (Step())
        {
        }
    }

    public string? Text(int index) => Sqlite3.ColumnText(_stmt, index);

    public long Int64(int index) => Sqlite3.ColumnInt64(_stmt, index);

    public double Double(int index) => Sqlite3.ColumnDouble(_stmt, index);

    public bool IsNull(int index) => Sqlite3.ColumnType(_stmt, index) == Sqlite3.TypeNull;

    public int Type(int index) => Sqlite3.ColumnType(_stmt, index);

    public bool IsInteger(int index) => Type(index) == Sqlite3.TypeInteger;

    public bool IsFloat(int index) => Type(index) == Sqlite3.TypeFloat;

    public void Dispose()
    {
        if (_stmt == IntPtr.Zero) return;
        Sqlite3.Finalize(_stmt);
        _stmt = IntPtr.Zero;
    }
}

/// <summary>One result row, addressable by column name.</summary>
public sealed class SqliteRow
{
    private readonly SqliteStatement _stmt;
    private readonly Dictionary<string, int> _index;

    internal SqliteRow(SqliteStatement stmt, Dictionary<string, int> index)
    {
        _stmt = stmt;
        _index = index;
    }

    public int Ordinal(string name)
    {
        if (_index.TryGetValue(name, out var i)) return i;
        throw new SqliteException(0, $"column '{name}' not present in result", "");
    }

    public bool IsNull(string name) => _stmt.IsNull(Ordinal(name));

    public string Str(string name) => _stmt.Text(Ordinal(name)) ?? "";

    public string? StrOrNull(string name) => _stmt.IsNull(Ordinal(name)) ? null : _stmt.Text(Ordinal(name));

    public int Int(string name) => (int)_stmt.Int64(Ordinal(name));

    public int? IntOrNull(string name) => _stmt.IsNull(Ordinal(name)) ? null : (int)_stmt.Int64(Ordinal(name));

    public long Long(string name) => _stmt.Int64(Ordinal(name));

    public double Double(string name) => _stmt.Double(Ordinal(name));

    public bool Bool(string name) => _stmt.Int64(Ordinal(name)) != 0;
}

/// <summary>A single SQLite connection (WAL, busy timeout, immediate transactions).</summary>
public sealed class SqliteDatabase : IDisposable
{
    private IntPtr _db;
    private int _transactionDepth;
    private readonly string _path;

    /// <param name="readOnly">Opens the file for inspection only; nothing is written (no WAL switch).</param>
    public SqliteDatabase(string path, bool readOnly = false)
    {
        _path = System.IO.Path.GetFullPath(path);
        if (!readOnly)
        {
            var directory = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }

        var bytes = Encoding.UTF8.GetBytes(_path + "\0");
        var flags = readOnly ? Sqlite3.OpenReadOnly : Sqlite3.OpenReadWrite | Sqlite3.OpenCreate;
        var rc = Sqlite3.Open(bytes, out var db, flags | Sqlite3.OpenNoMutex, IntPtr.Zero);
        if (rc != Sqlite3.Ok)
        {
            if (db != IntPtr.Zero) Sqlite3.Close(db);
            throw new SqliteException(rc, $"cannot open database {_path}");
        }
        _db = db;
        try
        {
            Exec("PRAGMA busy_timeout=5000");
            if (!readOnly)
            {
                Exec("PRAGMA journal_mode=WAL");
                Exec("PRAGMA synchronous=NORMAL");
            }
            Exec("PRAGMA foreign_keys=OFF");
        }
        catch
        {
            // Setting a pragma is the first read of the file, so a non-SQLite file fails here. Close
            // the handle we just opened instead of leaking it to the finalizer.
            Sqlite3.Close(_db);
            _db = IntPtr.Zero;
            throw;
        }
    }

    public string Path => _path;

    public bool InTransaction => _transactionDepth > 0;

    internal IntPtr Handle => _db;

    /// <summary>
    /// Invoked after a statement that changed data. BeadSharp uses it to emit the
    /// <c>.bdsharp/last-touched</c> signal that dashboards watch, the same way bd does.
    /// </summary>
    public Action? AfterWrite { get; set; }

    private void Wrote()
    {
        try
        {
            AfterWrite?.Invoke();
        }
        catch
        {
            // A failed signal must never fail the write that succeeded.
        }
    }

    public SqliteStatement Prepare(string sql) => Sqlite3.Prepare(_db, sql);

    /// <summary>Runs one or more semicolon separated statements.</summary>
    public void Exec(string sql)
    {
        foreach (var statement in SplitStatements(sql))
        {
            using var st = Prepare(statement);
            st.StepToEnd();
        }
    }

    public int Execute(string sql, params object?[] args)
    {
        using var st = Prepare(sql);
        st.Bind(args);
        st.StepToEnd();
        var changes = Sqlite3.Changes(_db);
        if (changes > 0) Wrote();
        return changes;
    }

    public long ExecuteInsert(string sql, params object?[] args)
    {
        using var st = Prepare(sql);
        st.Bind(args);
        st.StepToEnd();
        var id = Sqlite3.LastInsertRowId(_db);
        Wrote();
        return id;
    }

    public List<T> Query<T>(string sql, object?[] args, Func<SqliteRow, T> map)
    {
        using var st = Prepare(sql);
        st.Bind(args);
        var count = st.ColumnCount;
        var index = new Dictionary<string, int>(count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++) index[st.ColumnName(i)] = i;

        var rows = new List<T>();
        if (count == 0) return rows;
        while (st.Step())
        {
            rows.Add(map(new SqliteRow(st, index)));
        }
        return rows;
    }

    public List<Dictionary<string, object?>> QueryRows(string sql, params object?[] args)
    {
        using var st = Prepare(sql);
        st.Bind(args);
        var count = st.ColumnCount;
        var names = new string[count];
        for (var i = 0; i < count; i++) names[i] = st.ColumnName(i);

        var rows = new List<Dictionary<string, object?>>();
        while (st.Step())
        {
            var row = new Dictionary<string, object?>(count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < count; i++)
            {
                if (st.IsNull(i)) row[names[i]] = null;
                else if (st.IsInteger(i)) row[names[i]] = st.Int64(i);
                else if (st.IsFloat(i)) row[names[i]] = st.Double(i);
                else row[names[i]] = st.Text(i);
            }
            rows.Add(row);
        }
        return rows;
    }

    public long? ScalarLong(string sql, params object?[] args)
    {
        using var st = Prepare(sql);
        st.Bind(args);
        if (!st.Step()) return null;
        return st.IsNull(0) ? null : st.Int64(0);
    }

    public string? ScalarString(string sql, params object?[] args)
    {
        using var st = Prepare(sql);
        st.Bind(args);
        if (!st.Step()) return null;
        return st.Text(0);
    }

    public void Begin()
    {
        if (_transactionDepth++ == 0) Exec("BEGIN IMMEDIATE");
    }

    public void Commit()
    {
        if (_transactionDepth == 0) return;
        if (--_transactionDepth == 0) Exec("COMMIT");
    }

    public void Rollback()
    {
        if (_transactionDepth == 0) return;
        try
        {
            Exec("ROLLBACK");
        }
        catch (SqliteException)
        {
            // nothing left to roll back
        }
        _transactionDepth = 0;
    }

    /// <summary>Runs <paramref name="action"/> atomically (nested calls join the outer transaction).</summary>
    public T Transaction<T>(Func<T> action)
    {
        if (_transactionDepth > 0) return action();
        Begin();
        try
        {
            var result = action();
            Commit();
            return result;
        }
        catch
        {
            Rollback();
            throw;
        }
    }

    public void Transaction(Action action) => Transaction(() =>
    {
        action();
        return 0;
    });

    public static IEnumerable<string> SplitStatements(string sql)
    {
        var sb = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        foreach (var c in sql)
        {
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;

            if (c == ';' && !inSingle && !inDouble)
            {
                var text = sb.ToString().Trim();
                if (text.Length > 0) yield return text;
                sb.Clear();
                continue;
            }
            sb.Append(c);
        }
        var tail = sb.ToString().Trim();
        if (tail.Length > 0) yield return tail;
    }

    public void Dispose()
    {
        if (_db == IntPtr.Zero) return;
        if (_transactionDepth > 0) Rollback();
        Sqlite3.Close(_db);
        _db = IntPtr.Zero;
    }
}
