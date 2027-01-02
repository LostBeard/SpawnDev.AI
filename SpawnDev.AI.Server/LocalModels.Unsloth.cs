using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SpawnDev.AI.Server;

public static partial class LocalModels
{
    /// <summary>
    /// The models of Unsloth's desktop program, from the folder its user has moved them to and from those the user has added there. It keeps them as Hugging Face's cache does, and says where in its own database. That holds private chats and keys, too: it is
    /// opened for reading, in a way that leaves no file beside it, and asked for the folders alone. None when the program is not there, was never told another folder, or the system has no SQLite (Windows and macOS bring it, most Linux systems have it).
    /// </summary>
    /// <param name="database">Default: <c>.unsloth/studio/studio.db</c> in the user's folder.</param>
    public static IReadOnlyList<LocalModel> FindUnsloth(string? database = null)
    {
        var (cache, folders) = UnslothFolders(database ?? InHome(".unsloth", "studio", "studio.db"));
        // one of the folders can hold another, or the cache: the first name of a file counts
        return [.. new[] { cache == null ? [] : (IReadOnlyList<LocalModel>)[.. FindHuggingFace(System.IO.Path.Combine(cache, "hub")).Select(m => m with { Owner = "Unsloth" })] }.Concat(folders.Select(f => Files(f, "Unsloth", _ => null))).SelectMany(m => m).DistinctBy(m => m.Path, Paths)];
    }
    private static StringComparer Paths => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Where Unsloth's program keeps Hugging Face's cache (without the "hub" at its end), if it was told, and the folders it was told to look in.</summary>
    internal static (string? Cache, IReadOnlyList<string> Folders) UnslothFolders(string database)
    {
        if (OperatingSystem.IsBrowser() || !File.Exists(database)) return (null, []);
        using var db = SystemSqlite.OpenToRead(database); if (db == null) return (null, []);
        string? cache = null;
        try { if (db.Texts("SELECT value_json FROM app_settings WHERE key = 'hugging_face_cache_home'") is [{ } json, ..]) { using var value = JsonDocument.Parse(json); cache = value.RootElement.ValueKind == JsonValueKind.String ? value.RootElement.GetString() : null; } }
        catch (JsonException) { }
        return (string.IsNullOrWhiteSpace(cache) ? null : cache, db.Texts("SELECT path FROM scan_folders ORDER BY id"));
    }
}

/// <summary>The SQLite library that the system brings: enough to read a few texts from another program's database.</summary>
internal sealed class SystemSqlite : IDisposable
{
    // winsqlite3 has the calling convention of Windows' own functions, the others C's: what Winapi means on each
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int OpenCall(byte[] name, out nint db, int flags, nint vfs);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int PrepareCall(nint db, byte[] sql, int bytes, out nint statement, nint rest);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int OneCall(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate nint TextCall(nint statement, int column);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int NumberCall(nint handle, int number);
    private sealed record Calls(OpenCall Open, PrepareCall Prepare, OneCall Step, OneCall Finish, OneCall Close, TextCall Text, NumberCall Bytes, NumberCall Wait);

    private static readonly Lazy<Calls?> Library = new(() =>
    {
        foreach (var name in OperatingSystem.IsWindows() ? new[] { "winsqlite3.dll" } : OperatingSystem.IsMacOS() ? ["/usr/lib/libsqlite3.dylib"] : ["libsqlite3.so.0", "libsqlite3.so"])
        {
            if (!NativeLibrary.TryLoad(name, out nint lib)) continue;
            T Of<T>(string call) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, call));
            try { return new(Of<OpenCall>("sqlite3_open_v2"), Of<PrepareCall>("sqlite3_prepare_v2"), Of<OneCall>("sqlite3_step"), Of<OneCall>("sqlite3_finalize"), Of<OneCall>("sqlite3_close"), Of<TextCall>("sqlite3_column_text"), Of<NumberCall>("sqlite3_column_bytes"), Of<NumberCall>("sqlite3_busy_timeout")); }
            catch (EntryPointNotFoundException) { }
        }
        return null;
    });

    private const int Read = 1, ReadWriteCreate = 2 | 4, Uri = 0x40, Row = 100;
    private readonly Calls _calls; private nint _db;
    private SystemSqlite(Calls calls, nint db) => (_calls, _db) = (calls, db);

    internal static bool There => Library.Value != null;

    /// <summary>
    /// A database that belongs to somebody else. Reading one in WAL mode makes two files beside it, which a reader cannot take away again. So while nobody has it open (no -wal file with something in it) it is opened as one that does not change;
    /// otherwise through the files that its owner has made. Null: it cannot be read.
    /// </summary>
    internal static SystemSqlite? OpenToRead(string path)
    {
        bool inUse = File.Exists(path + "-wal");
        var full = System.IO.Path.GetFullPath(path).Replace('\\', '/').Replace("%", "%25").Replace("?", "%3f").Replace("#", "%23");
        return Open($"file://{(full.StartsWith('/') ? "" : "/")}{full}?{(inUse ? "mode=ro" : "immutable=1")}", Read | Uri);
    }

    /// <summary>Tests: a database of our own.</summary>
    internal static SystemSqlite? Create(string path) => Open(path, ReadWriteCreate);

    private static SystemSqlite? Open(string name, int flags)
    {
        if (Library.Value is not { } calls) return null;
        if (calls.Open(Zero(name), out nint db, flags, 0) != 0) { calls.Close(db); return null; }
        calls.Wait(db, 250); return new(calls, db);
    }

    /// <summary>The first column of every row, as text. None when the question fails: another version of the program may have other tables.</summary>
    internal IReadOnlyList<string> Texts(string sql)
    {
        ObjectDisposedException.ThrowIf(_db == 0, this); var found = new List<string>();
        if (_calls.Prepare(_db, Zero(sql), -1, out nint statement, 0) != 0) return found;
        try { while (_calls.Step(statement) == Row) if (_calls.Text(statement, 0) is not 0 and var text) found.Add(Marshal.PtrToStringUTF8(text, _calls.Bytes(statement, 0))); }
        finally { _calls.Finish(statement); }
        return found;
    }

    private static byte[] Zero(string text) => Encoding.UTF8.GetBytes(text + '\0');
    public void Dispose() { if (_db != 0) { _calls.Close(_db); _db = 0; } }
}
