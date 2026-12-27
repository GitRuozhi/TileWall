using System.Runtime.InteropServices;
using System.Text;

namespace TileWall.ApplicationModel.LiveTiles;

/// <summary>Minimal read-only P/Invoke wrapper over Windows built-in winsqlite3.dll (zero external NuGet dependencies).</summary>
internal sealed class ReadOnlyWinSqlite : IDisposable
{
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;
    private const int SqliteOpenReadOnly = 0x00000001;
    private const int SqliteOpenNoMutex = 0x00008000;
    private const int SqliteNull = 5;
    private const int SqliteBlob = 4;
    private const int MaxBlobBytes = 65536;

    private nint _db;
    private string? _tempDirectory;

    private ReadOnlyWinSqlite(nint db, string? tempDirectory)
    {
        _db = db;
        _tempDirectory = tempDirectory;
    }

    internal static ReadOnlyWinSqlite? TryOpenReadOnly(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        // Try direct read-only open first (fast path, zero disk copy).
        if (TryOpenHandle(path, out var db))
            return new ReadOnlyWinSqlite(db, null);

        // If WpnUserService holds a WAL lock preventing direct open, copy db + wal/shm into a short-lived temp snapshot.
        string? tempDir = null;
        try
        {
            tempDir = Path.Combine(Path.GetTempPath(), "TileWall-Wpn-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var snapshotPath = Path.Combine(tempDir, "wpndatabase.db");
            CopySharedRead(path, snapshotPath);
            CopySharedReadIfExists(path + "-wal", snapshotPath + "-wal");
            CopySharedReadIfExists(path + "-shm", snapshotPath + "-shm");
            if (TryOpenHandle(snapshotPath, out var snapDb))
                return new ReadOnlyWinSqlite(snapDb, tempDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }
        CleanupTempDirectory(tempDir);
        return null;
    }

    internal bool Query(string sql, Action<StatementRow> onRow, int maxRows = 64, params object[] parameters)
    {
        if (_db == 0) return false;
        var utf8Sql = Encoding.UTF8.GetBytes(sql);
        var rc = sqlite3_prepare_v2(_db, utf8Sql, utf8Sql.Length, out var stmt, out _);
        if (rc != SqliteOk || stmt == 0) return false;
        try
        {
            var pinned = new List<GCHandle>();
            try
            {
                for (var i = 0; i < parameters.Length; i++)
                {
                    var idx = i + 1;
                    switch (parameters[i])
                    {
                        case string s:
                            var bytes = Encoding.UTF8.GetBytes(s);
                            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                            pinned.Add(handle);
                            if (sqlite3_bind_text(stmt, idx, handle.AddrOfPinnedObject(), bytes.Length, 0) != SqliteOk)
                                return false;
                            break;
                        case long l:
                            if (sqlite3_bind_int64(stmt, idx, l) != SqliteOk)
                                return false;
                            break;
                        case int iv:
                            if (sqlite3_bind_int64(stmt, idx, iv) != SqliteOk)
                                return false;
                            break;
                    }
                }

                var count = 0;
                while (count < maxRows)
                {
                    var step = sqlite3_step(stmt);
                    if (step == SqliteRow)
                    {
                        onRow(new StatementRow(stmt));
                        count++;
                    }
                    else
                    {
                        return step == SqliteDone;
                    }
                }
                return true;
            }
            finally
            {
                foreach (var handle in pinned) handle.Free();
            }
        }
        finally
        {
            _ = sqlite3_finalize(stmt);
        }
    }

    public void Dispose()
    {
        if (_db != 0)
        {
            _ = sqlite3_close_v2(_db);
            _db = 0;
        }
        var dir = _tempDirectory;
        _tempDirectory = null;
        CleanupTempDirectory(dir);
    }

    private static bool TryOpenHandle(string path, out nint db)
    {
        db = 0;
        try
        {
            var utf8Path = Encoding.UTF8.GetBytes(path + "\0");
            var rc = sqlite3_open_v2(utf8Path, out db, SqliteOpenReadOnly | SqliteOpenNoMutex, null);
            if (rc != SqliteOk || db == 0)
            {
                if (db != 0) { _ = sqlite3_close_v2(db); db = 0; }
                return false;
            }
            _ = sqlite3_busy_timeout(db, 250);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            db = 0;
            return false;
        }
    }

    private static void CopySharedRead(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private static void CopySharedReadIfExists(string source, string destination)
    {
        if (!File.Exists(source)) return;
        try { CopySharedRead(source, destination); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void CleanupTempDirectory(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal readonly ref struct StatementRow(nint stmt)
    {
        public bool IsNull(int column) => sqlite3_column_type(stmt, column) == SqliteNull;

        public long Int64(int column) => IsNull(column) ? 0 : sqlite3_column_int64(stmt, column);

        public string TextOrBlobUtf8(int column, int maxBytes = MaxBlobBytes)
        {
            var type = sqlite3_column_type(stmt, column);
            if (type == SqliteNull) return string.Empty;
            var length = sqlite3_column_bytes(stmt, column);
            if (length <= 0 || length > maxBytes) return string.Empty;
            var ptr = type == SqliteBlob ? sqlite3_column_blob(stmt, column) : sqlite3_column_text(stmt, column);
            if (ptr == 0) return string.Empty;
            var buffer = new byte[length];
            Marshal.Copy(ptr, buffer, 0, length);
            var offset = buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
            return Encoding.UTF8.GetString(buffer, offset, buffer.Length - offset);
        }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] filename, out nint ppDb, int flags, string? zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close_v2(nint db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(nint db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(nint db, byte[] zSql, int nByte, out nint ppStmt, out nint pzTail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(nint stmt, int index, nint value, int n, nint destructor);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_int64(nint stmt, int index, long value);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(nint stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_type(nint stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long sqlite3_column_int64(nint stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint sqlite3_column_text(nint stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint sqlite3_column_blob(nint stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(nint stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(nint stmt);
}
