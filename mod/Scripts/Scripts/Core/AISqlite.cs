// AISqlite — a thin wrapper over Windows' own SQLite (C:\Windows\System32\winsqlite3.dll; SysWOW64 for a 32-bit
// process) by P/Invoke (기억 통합 SQLite 단계 A, 2026-11-15; work/2026-11/2026-11-15-기억통합설계/runtime-provider.md:
// no managed provider is in the game, a bundled sqlite3.dll would be read as an assembly, winsqlite3 3.53.4 has every
// export used here; the mod already P/Invokes kernel32 / psapi in the game, Core/AIBuildProbe.cs).
// - C# 8, no unsafe: text goes in as UTF-8 byte[] (zero-terminated where SQLite wants a C string) and comes out by
//   Marshal.Copy. StdCall: what winsqlite3 uses on 32-bit (Mono 32-bit monocheck); ignored on 64-bit (the game).
// - One connection per thread that opens it (AIMemWriter: the writer thread alone). Errors are AISqliteException with
//   the result code (5 SQLITE_BUSY, 6 SQLITE_LOCKED, 10 SQLITE_IOERR, 19 SQLITE_CONSTRAINT ...) and SQLite's message.
// Unity-free (Tools/core-tests MemDbTests; Tools/core-tests/monocheck MemDbCheck).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public sealed class AISqliteException : Exception
{
    public readonly int Code;
    public readonly string Raw;   // SQLite's message alone
    public AISqliteException(int code, string msg) : base($"sqlite {code}: {msg}") { Code = code; Raw = msg; }
    public bool Busy => (Code & 0xff) == 5 || (Code & 0xff) == 6;
}

public static class AISqliteNative
{
    public const string Lib = "winsqlite3.dll";
    public const int OK = 0, ROW = 100, DONE = 101;
    public const int OPEN_READONLY = 0x1, OPEN_READWRITE = 0x2, OPEN_CREATE = 0x4, OPEN_FULLMUTEX = 0x10000;
    public const int INTEGER = 1, FLOAT = 2, TEXT = 3, BLOB = 4, NULL = 5;
    public static readonly IntPtr Transient = new IntPtr(-1);

    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern IntPtr sqlite3_libversion();
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_threadsafe();
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errmsg);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern void sqlite3_free(IntPtr p);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nBytes, out IntPtr stmt, IntPtr tail);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_reset(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_clear_bindings(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_bind_text(IntPtr stmt, int i, byte[] v, int n, IntPtr destructor);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_bind_int64(IntPtr stmt, int i, long v);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_bind_double(IntPtr stmt, int i, double v);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_bind_null(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_column_type(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern IntPtr sqlite3_column_text(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_column_bytes(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern long sqlite3_column_int64(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern double sqlite3_column_double(IntPtr stmt, int i);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern long sqlite3_last_insert_rowid(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_changes(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_extended_errcode(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport(Lib, CallingConvention = CallingConvention.StdCall)] public static extern int sqlite3_get_autocommit(IntPtr db);

    // a C string for SQLite: UTF-8 with the terminating zero
    public static byte[] Z(string s)
    {
        var b = Encoding.UTF8.GetBytes(s ?? "");
        var r = new byte[b.Length + 1];
        Buffer.BlockCopy(b, 0, r, 0, b.Length);
        return r;
    }

    public static string Str(IntPtr p)
    {
        if (p == IntPtr.Zero) return null;
        int n = 0; while (Marshal.ReadByte(p, n) != 0) n++;
        var b = new byte[n]; Marshal.Copy(p, b, 0, n);
        return Encoding.UTF8.GetString(b);
    }

    public static string Version() { try { return Str(sqlite3_libversion()); } catch (Exception e) { return "unavailable (" + e.GetType().Name + ")"; } }
}

public sealed class AISqlite : IDisposable
{
    private IntPtr _db;
    public readonly string Path;
    public readonly bool ReadOnly;
    public bool IsOpen => _db != IntPtr.Zero;

    private AISqlite(IntPtr db, string path, bool ro) { _db = db; Path = path; ReadOnly = ro; }

    // create: the file is made when missing (only AIMemDb.Create asks for it). busyMs: how long a locked database is waited
    // for inside SQLite before SQLITE_BUSY (the writer retries after that by its own rule).
    public static AISqlite Open(string path, bool create, bool readOnly = false, int busyMs = 1000)
    {
        int flags = (readOnly ? AISqliteNative.OPEN_READONLY : AISqliteNative.OPEN_READWRITE) | AISqliteNative.OPEN_FULLMUTEX;
        if (create && !readOnly) flags |= AISqliteNative.OPEN_CREATE;
        int rc = AISqliteNative.sqlite3_open_v2(AISqliteNative.Z(path), out IntPtr db, flags, IntPtr.Zero);
        if (rc != AISqliteNative.OK)
        {
            string msg = db != IntPtr.Zero ? AISqliteNative.Str(AISqliteNative.sqlite3_errmsg(db)) : "open failed";
            if (db != IntPtr.Zero) AISqliteNative.sqlite3_close_v2(db);
            throw new AISqliteException(rc, msg + " (" + path + ")");
        }
        AISqliteNative.sqlite3_busy_timeout(db, Math.Max(0, busyMs));
        return new AISqlite(db, path, readOnly);
    }

    private IntPtr H { get { if (_db == IntPtr.Zero) throw new ObjectDisposedException("AISqlite"); return _db; } }

    public AISqliteException Error(int rc) => new AISqliteException(AISqliteNative.sqlite3_extended_errcode(H) is int x && x != 0 ? x : rc, AISqliteNative.Str(AISqliteNative.sqlite3_errmsg(H)));

    // one or more statements without results (DDL, PRAGMA, BEGIN / COMMIT)
    public void Exec(string sql)
    {
        int rc = AISqliteNative.sqlite3_exec(H, AISqliteNative.Z(sql), IntPtr.Zero, IntPtr.Zero, out IntPtr err);
        string msg = AISqliteNative.Str(err);
        if (err != IntPtr.Zero) AISqliteNative.sqlite3_free(err);
        if (rc != AISqliteNative.OK) throw new AISqliteException(AISqliteNative.sqlite3_extended_errcode(H) is int x && x != 0 ? x : rc, (msg ?? "exec failed") + " :: " + Head(sql));
    }

    private static string Head(string sql) { sql = (sql ?? "").Replace('\n', ' '); return sql.Length > 120 ? sql.Substring(0, 120) + "…" : sql; }

    public AISqliteStmt Prepare(string sql)
    {
        var b = AISqliteNative.Z(sql);
        int rc = AISqliteNative.sqlite3_prepare_v2(H, b, b.Length, out IntPtr st, IntPtr.Zero);
        if (rc != AISqliteNative.OK) { var e = Error(rc); throw new AISqliteException(e.Code, e.Raw + " :: " + Head(sql)); }
        return new AISqliteStmt(this, st, sql);
    }

    // the first column of the first row (null: no row / NULL)
    public string Scalar(string sql, params object[] args)
    {
        using (var s = Prepare(sql)) { s.BindAll(args); return s.Step() ? s.Text(0) : null; }
    }

    public long ScalarLong(string sql, long dflt, params object[] args)
    {
        using (var s = Prepare(sql)) { s.BindAll(args); return s.Step() && !s.IsNull(0) ? s.Long(0) : dflt; }
    }

    // a statement without rows; the rows it changed
    public int Run(string sql, params object[] args)
    {
        using (var s = Prepare(sql)) { s.BindAll(args); s.Step(); return Changes; }
    }

    public List<string[]> Rows(string sql, params object[] args)
    {
        var res = new List<string[]>();
        using (var s = Prepare(sql))
        {
            s.BindAll(args);
            while (s.Step())
            {
                int n = s.ColumnCount; var r = new string[n];
                for (int i = 0; i < n; i++) r[i] = s.Text(i);
                res.Add(r);
            }
        }
        return res;
    }

    public long LastInsertRowId => AISqliteNative.sqlite3_last_insert_rowid(H);
    public int Changes => AISqliteNative.sqlite3_changes(H);
    public bool InTransaction => AISqliteNative.sqlite3_get_autocommit(H) == 0;

    public void Dispose() => Close();
    public int Close()
    {
        if (_db == IntPtr.Zero) return 0;
        int rc = AISqliteNative.sqlite3_close_v2(_db);
        _db = IntPtr.Zero;
        return rc;
    }
}

public sealed class AISqliteStmt : IDisposable
{
    private readonly AISqlite _c;
    private IntPtr _st;
    private readonly string _sql;
    internal AISqliteStmt(AISqlite c, IntPtr st, string sql) { _c = c; _st = st; _sql = sql; }

    private IntPtr H { get { if (_st == IntPtr.Zero) throw new ObjectDisposedException("AISqliteStmt"); return _st; } }

    private void Check(int rc) { if (rc != AISqliteNative.OK) throw _c.Error(rc); }

    // 1-based like SQLite; null, string, bool, int, long, double (anything else as its invariant text)
    public AISqliteStmt Bind(int i, object v)
    {
        switch (v)
        {
            case null: Check(AISqliteNative.sqlite3_bind_null(H, i)); break;
            // "" as a 1-byte array of length 0: an empty managed array may be passed as a NULL pointer, which SQLite binds as
            // NULL, not as the empty text (review 2026-11-15; checked on both Monos by MemDbCheck)
            case string s: { var b = Encoding.UTF8.GetBytes(s); int n = b.Length; if (n == 0) b = new byte[1]; Check(AISqliteNative.sqlite3_bind_text(H, i, b, n, AISqliteNative.Transient)); break; }
            case bool bo: Check(AISqliteNative.sqlite3_bind_int64(H, i, bo ? 1 : 0)); break;
            case int n: Check(AISqliteNative.sqlite3_bind_int64(H, i, n)); break;
            case long l: Check(AISqliteNative.sqlite3_bind_int64(H, i, l)); break;
            case double d: Check(AISqliteNative.sqlite3_bind_double(H, i, d)); break;
            case float f: Check(AISqliteNative.sqlite3_bind_double(H, i, f)); break;
            default: { var b = Encoding.UTF8.GetBytes(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)); Check(AISqliteNative.sqlite3_bind_text(H, i, b, b.Length, AISqliteNative.Transient)); break; }
        }
        return this;
    }

    public AISqliteStmt BindAll(object[] args)
    {
        if (args != null) for (int i = 0; i < args.Length; i++) Bind(i + 1, args[i]);
        return this;
    }

    // true: a row is there to read; false: done. Errors throw (the statement is reset first).
    public bool Step()
    {
        int rc = AISqliteNative.sqlite3_step(H);
        if (rc == AISqliteNative.ROW) return true;
        if (rc == AISqliteNative.DONE) return false;
        var e = _c.Error(rc);
        AISqliteNative.sqlite3_reset(_st);
        throw new AISqliteException(e.Code, e.Raw + " :: " + (_sql.Length > 120 ? _sql.Substring(0, 120) + "…" : _sql));
    }

    // the statement again with new values (a prepared insert used for every row of a batch)
    public AISqliteStmt Again() { AISqliteNative.sqlite3_reset(H); AISqliteNative.sqlite3_clear_bindings(H); return this; }

    public int ColumnCount => AISqliteNative.sqlite3_column_count(H);
    public bool IsNull(int i) => AISqliteNative.sqlite3_column_type(H, i) == AISqliteNative.NULL;
    public long Long(int i) => AISqliteNative.sqlite3_column_int64(H, i);
    public double Double(int i) => AISqliteNative.sqlite3_column_double(H, i);
    public string Text(int i)
    {
        IntPtr p = AISqliteNative.sqlite3_column_text(H, i);
        if (p == IntPtr.Zero) return null;
        int n = AISqliteNative.sqlite3_column_bytes(H, i);
        var b = new byte[n]; Marshal.Copy(p, b, 0, n);
        return Encoding.UTF8.GetString(b);
    }

    public void Dispose()
    {
        if (_st == IntPtr.Zero) return;
        AISqliteNative.sqlite3_finalize(_st);
        _st = IntPtr.Zero;
    }
}
