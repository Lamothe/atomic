using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Atomic.Files;

internal static partial class LocalSearch
{
    private const string Library = "libtinysparql-3.0.so.0";
    private const string Service = "org.freedesktop.Tracker3.Miner.Files";
    private const string FilenameQuery = """
        {
          GRAPH tracker:FileSystem {
            ?file a nfo:FileDataObject ; nie:url ?url ; fts:match ~words .
          }
          BIND(false AS ?contentMatch)
        }
        """;
    private const string ContentQuery = """
        UNION {
          GRAPH tracker:Documents {
            ?document nie:isStoredAs ?file ; fts:match ~words .
          }
          GRAPH tracker:FileSystem { ?file nie:url ?url . }
          BIND(true AS ?contentMatch)
        }
        """;

    public static IEnumerable<(string Uri, bool Contents)> Find(string root, string query, bool searchContents,
        Gio.Cancellable cancellation)
    {
        var words = string.Join(' ', Words().Matches(query).Take(20).Select(word => word.Value.ToLowerInvariant()));
        if (words.Length == 0 || cancellation.IsCancelled())
            yield break;

        using var connection = Connect();
        if (connection is null || connection.IsInvalid || cancellation.IsCancelled())
            yield break;

        var statementText = "SELECT DISTINCT ?url ?contentMatch WHERE { " + FilenameQuery +
            (searchContents ? ContentQuery : "") + " FILTER(STRSTARTS(?url, ~prefix)) } LIMIT 3000";
        var cancel = cancellation.Handle.DangerousGetHandle();
        using var statement = Prepare(connection, statementText, cancel, out var error);
        if (FreeError(error) || statement.IsInvalid)
            yield break;

        Bind(statement, "words", words);
        Bind(statement, "prefix", root.EndsWith('/') ? root : root + "/");
        using var cursor = Execute(statement, cancel, out error);
        if (FreeError(error) || cursor.IsInvalid)
            yield break;

        while (!cancellation.IsCancelled())
        {
            var found = Next(cursor, cancel, out error);
            if (FreeError(error) || found == 0)
                break;
            if (Marshal.PtrToStringUTF8(GetString(cursor, 0, 0)) is { } uri)
                yield return (uri, GetBoolean(cursor, 1) != 0);
        }
    }

    private static NativeObject? Connect()
    {
        try
        {
            var connection = Open(Service, 0, 0, out var error);
            FreeError(error);
            return connection;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static bool FreeError(nint error)
    {
        if (error == 0)
            return false;
        ErrorFree(error);
        return true;
    }

    private sealed class NativeObject() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            GObject.Internal.Object.Unref(handle);
            return true;
        }
    }

    [GeneratedRegex(@"[\p{L}\p{N}\p{M}]+")]
    private static partial Regex Words();

    [DllImport(Library, EntryPoint = "tracker_sparql_connection_bus_new")]
    private static extern NativeObject Open([MarshalAs(UnmanagedType.LPUTF8Str)] string service,
        nint objectPath, nint bus, out nint error);

    [DllImport(Library, EntryPoint = "tracker_sparql_connection_query_statement")]
    private static extern NativeObject Prepare(NativeObject connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string query,
        nint cancellation, out nint error);

    [DllImport(Library, EntryPoint = "tracker_sparql_statement_bind_string")]
    private static extern void Bind(NativeObject statement, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(Library, EntryPoint = "tracker_sparql_statement_execute")]
    private static extern NativeObject Execute(NativeObject statement, nint cancellation, out nint error);

    [DllImport(Library, EntryPoint = "tracker_sparql_cursor_next")]
    private static extern int Next(NativeObject cursor, nint cancellation, out nint error);

    [DllImport(Library, EntryPoint = "tracker_sparql_cursor_get_string")]
    private static extern nint GetString(NativeObject cursor, int column, nint length);

    [DllImport(Library, EntryPoint = "tracker_sparql_cursor_get_boolean")]
    private static extern int GetBoolean(NativeObject cursor, int column);

    [DllImport("libglib-2.0.so.0", EntryPoint = "g_error_free")]
    private static extern void ErrorFree(nint error);
}
