using System.Runtime.InteropServices;
using System.Text;

namespace BeadSharp.Core.Storage.Sqlite;

/// <summary>
/// Minimal, NativeAOT-safe SQLite binding. No reflection, no dynamic marshalling:
/// every call is a plain P/Invoke into the bundled <c>e_sqlite3</c> native library.
/// </summary>
internal static class Sqlite3
{
    private const string Lib = "e_sqlite3";

    internal const int Ok = 0;
    internal const int Row = 100;
    internal const int Done = 101;

    internal const int OpenReadOnly = 0x00000001;
    internal const int OpenReadWrite = 0x00000002;
    internal const int OpenCreate = 0x00000004;
    internal const int OpenNoMutex = 0x00008000;

    internal const int TypeInteger = 1;
    internal const int TypeFloat = 2;
    internal const int TypeText = 3;
    internal const int TypeBlob = 4;
    internal const int TypeNull = 5;

    private static readonly IntPtr Transient = new(-1);

    [DllImport(Lib, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Open(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

    [DllImport(Lib, EntryPoint = "sqlite3_close_v2", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int Close(IntPtr db);

    [DllImport(Lib, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ErrMsgPtr(IntPtr db);

    [DllImport(Lib, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int PrepareRaw(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, out IntPtr tail);

    [DllImport(Lib, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int StepRaw(IntPtr stmt);

    [DllImport(Lib, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeRaw(IntPtr stmt);

    [DllImport(Lib, EntryPoint = "sqlite3_reset", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ResetRaw(IntPtr stmt);

    [DllImport(Lib, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindTextRaw(IntPtr stmt, int index, byte[] value, int n, IntPtr destructor);

    [DllImport(Lib, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindInt64Raw(IntPtr stmt, int index, long value);

    [DllImport(Lib, EntryPoint = "sqlite3_bind_double", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindDoubleRaw(IntPtr stmt, int index, double value);

    [DllImport(Lib, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindNullRaw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_column_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnCountRaw(IntPtr stmt);

    [DllImport(Lib, EntryPoint = "sqlite3_column_type", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnTypeRaw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern long ColumnInt64Raw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_column_double", CallingConvention = CallingConvention.Cdecl)]
    private static extern double ColumnDoubleRaw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnTextRaw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnBytesRaw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_column_name", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ColumnNameRaw(IntPtr stmt, int index);

    [DllImport(Lib, EntryPoint = "sqlite3_changes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ChangesRaw(IntPtr db);

    [DllImport(Lib, EntryPoint = "sqlite3_last_insert_rowid", CallingConvention = CallingConvention.Cdecl)]
    private static extern long LastInsertRowIdRaw(IntPtr db);

    internal static string ErrorMessage(IntPtr db)
    {
        if (db == IntPtr.Zero) return "sqlite error";
        var ptr = ErrMsgPtr(db);
        return ptr == IntPtr.Zero ? "sqlite error" : (Marshal.PtrToStringUTF8(ptr) ?? "sqlite error");
    }

    internal static SqliteStatement Prepare(IntPtr db, string sql)
    {
        var bytes = Encoding.UTF8.GetBytes(sql);
        var rc = PrepareRaw(db, bytes, bytes.Length, out var stmt, out _);
        if (rc != Ok) throw new SqliteException(rc, ErrorMessage(db), sql);
        if (stmt == IntPtr.Zero) throw new SqliteException(rc, "empty sql statement", sql);
        return new SqliteStatement(db, stmt, sql);
    }

    internal static int Step(IntPtr stmt) => StepRaw(stmt);

    internal static void Finalize(IntPtr stmt) => FinalizeRaw(stmt);

    internal static void Reset(IntPtr stmt) => ResetRaw(stmt);

    internal static int BindText(IntPtr stmt, int index, byte[] value)
    {
        var rc = BindTextRaw(stmt, index, value, value.Length, Transient);
        if (rc is 0 or 20 or 21) return Ok;
        return rc;
    }

    internal static int BindInt64(IntPtr stmt, int index, long value) => BindInt64Raw(stmt, index, value);

    internal static int BindDouble(IntPtr stmt, int index, double value) => BindDoubleRaw(stmt, index, value);

    internal static int BindNull(IntPtr stmt, int index) => BindNullRaw(stmt, index);

    internal static int ColumnCount(IntPtr stmt) => ColumnCountRaw(stmt);

    internal static int ColumnType(IntPtr stmt, int index) => ColumnTypeRaw(stmt, index);

    internal static long ColumnInt64(IntPtr stmt, int index) => ColumnInt64Raw(stmt, index);

    internal static double ColumnDouble(IntPtr stmt, int index) => ColumnDoubleRaw(stmt, index);

    internal static string? ColumnText(IntPtr stmt, int index)
    {
        if (ColumnTypeRaw(stmt, index) == TypeNull) return null;
        var ptr = ColumnTextRaw(stmt, index);
        if (ptr == IntPtr.Zero) return null;
        var length = ColumnBytesRaw(stmt, index);
        return length == 0 ? "" : Marshal.PtrToStringUTF8(ptr, length);
    }

    internal static string ColumnName(IntPtr stmt, int index)
    {
        var ptr = ColumnNameRaw(stmt, index);
        return ptr == IntPtr.Zero ? "" : (Marshal.PtrToStringUTF8(ptr) ?? "");
    }

    internal static int Changes(IntPtr db) => ChangesRaw(db);

    internal static long LastInsertRowId(IntPtr db) => LastInsertRowIdRaw(db);
}

public sealed class SqliteException : Exception
{
    public SqliteException(int code, string message, string? sql = null)
        : base(sql is null ? message : $"{message} [{sql}]")
    {
        Code = code;
        Sql = sql ?? "";
    }

    public int Code { get; }

    public string Sql { get; }
}
