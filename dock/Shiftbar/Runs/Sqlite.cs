using System.Runtime.InteropServices;
using System.Text;

namespace Shiftbar.Runs;

/// One-off read-only queries through the SQLite that ships with Windows and macOS, so nothing is bundled for them.
internal static class Sqlite
{
    /// The rows' columns as text; empty on any failure (no file, no such table, locked).
    public static List<string?[]> Query(string file, string sql, params string[] args)
    {
        var rows = new List<string?[]>();
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() || !File.Exists(file)) return rows;
        nint db = 0, st = 0;
        try
        {
            if (sqlite3_open_v2(Utf8(file), out db, 1 /* read-only */, 0) != 0) return rows;
            sqlite3_busy_timeout(db, 300);
            if (sqlite3_prepare_v2(db, Utf8(sql), -1, out st, 0) != 0) return rows;
            for (var i = 0; i < args.Length; i++) sqlite3_bind_text(st, i + 1, Utf8(args[i]), -1, -1 /* copied */);
            while (rows.Count < 1000 && sqlite3_step(st) == 100)
            {
                var r = new string?[sqlite3_column_count(st)];
                for (var c = 0; c < r.Length; c++) r[c] = Marshal.PtrToStringUTF8(sqlite3_column_text(st, c));
                rows.Add(r);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        finally
        {
            if (st != 0) sqlite3_finalize(st);
            if (db != 0) sqlite3_close_v2(db);
        }
        return rows;
    }

    static Sqlite() => NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, (name, _, _) =>
        name == Dll && OperatingSystem.IsMacOS() && NativeLibrary.TryLoad("/usr/lib/libsqlite3.dylib", out var lib) ? lib : 0);

    static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    const string Dll = "winsqlite3.dll";
    [DllImport(Dll)] static extern int sqlite3_open_v2(byte[] file, out nint db, int flags, nint vfs);
    [DllImport(Dll)] static extern int sqlite3_busy_timeout(nint db, int ms);
    [DllImport(Dll)] static extern int sqlite3_prepare_v2(nint db, byte[] sql, int len, out nint st, nint tail);
    [DllImport(Dll)] static extern int sqlite3_bind_text(nint st, int at, byte[] text, int len, nint free);
    [DllImport(Dll)] static extern int sqlite3_step(nint st);
    [DllImport(Dll)] static extern int sqlite3_column_count(nint st);
    [DllImport(Dll)] static extern nint sqlite3_column_text(nint st, int col);
    [DllImport(Dll)] static extern int sqlite3_finalize(nint st);
    [DllImport(Dll)] static extern int sqlite3_close_v2(nint db);
}
