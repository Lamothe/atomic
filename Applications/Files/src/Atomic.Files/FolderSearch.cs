using System.Text;
using System.Threading.Channels;

namespace Atomic.Files;

internal static class FolderSearch
{
    internal const int Limit = 1000;
    private const int PlainTextLimit = 1024 * 1024;
    private const string VisibilityAttributes = "standard::name,standard::type,standard::is-hidden,standard::is-backup,standard::is-symlink";

    public static async Task Read(Gio.File root, string query, SearchFilters filters, bool showHidden,
        Gio.Cancellable cancellation, Action<Gio.FileInfo[]> publish)
    {
        var updates = Channel.CreateUnbounded<Gio.FileInfo>(new UnboundedChannelOptions { SingleReader = true });
        var scan = Task.Run(() => Crawl(root, query, filters, showHidden, cancellation, Emit));
        var index = root.IsNative() && query.Length >= 2
            ? Task.Run(() => Indexed(root, query, filters, showHidden, cancellation, Emit))
            : Task.CompletedTask;
        _ = Complete();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<Gio.FileInfo>();
        while (await updates.Reader.WaitToReadAsync())
        {
            while (batch.Count < 64 && updates.Reader.TryRead(out var file))
            {
                if (seen.Count < Limit && seen.Add(FileSystem.FileOf(file).GetUri()))
                    batch.Add(file);
                else
                    file.Dispose();
            }
            if (batch.Count > 0)
            {
                publish(batch.ToArray());
                batch.Clear();
            }
        }

        void Emit(Gio.FileInfo item) => updates.Writer.TryWrite(item);

        async Task Complete()
        {
            try
            {
                await Task.WhenAll(scan, index).ConfigureAwait(false);
                updates.Writer.TryComplete();
            }
            catch (Exception error)
            {
                updates.Writer.TryComplete(error);
            }
        }
    }

    internal static void Crawl(Gio.File root, string query, SearchFilters filters, bool showHidden,
        Gio.Cancellable cancellation, Action<Gio.FileInfo> emit)
    {
        var folders = new Queue<Gio.File>();
        folders.Enqueue(root);
        var textFiles = new Queue<Gio.File>();
        var readText = !filters.FilenamesOnly && query.Length >= 2;
        var attributes = VisibilityAttributes + ",standard::display-name";
        if (filters.Type != SearchFileType.Any || readText)
            attributes += ",standard::fast-content-type,standard::size";
        if (filters.From.HasValue || filters.Through.HasValue)
            attributes += ",time::modified";

        var found = 0;
        while (found < Limit && !cancellation.IsCancelled() && folders.TryDequeue(out var folder))
        {
            try
            {
                using var entries = folder.EnumerateChildren(attributes, Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation);
                while (found < Limit && !cancellation.IsCancelled() && entries.NextFile(cancellation) is { } entry)
                {
                    using var info = entry;
                    if (!showHidden && FileSystem.IsHidden(info))
                        continue;
                    var item = entries.GetChild(info);
                    if (info.GetFileType() == Gio.FileType.Directory && !info.GetAttributeBoolean("standard::is-symlink"))
                        folders.Enqueue(item);
                    if (!filters.Matches(info, acceptUnknownType: true))
                        continue;
                    if (NameMatches(info, query))
                        Publish(item);
                    else if (readText && IsPlainText(info))
                        textFiles.Enqueue(item);
                }
            }
            catch (GLib.GException error) when (!folder.Equal(root) || cancellation.IsCancelled())
            {
                // An inaccessible child does not prevent search elsewhere in the scope.
                error.Dispose();
            }
        }

        // Read unindexed plain text after the filename scan has delivered its matches.
        while (found < Limit && !cancellation.IsCancelled() && textFiles.TryDequeue(out var file))
        {
            if (ContainsText(file, query, cancellation))
                Publish(file);
        }

        void Publish(Gio.File file)
        {
            if (ReadMatch(file, filters, showHidden, cancellation) is not { } info)
                return;
            emit(info);
            found++;
        }
    }

    internal static bool NameMatches(Gio.FileInfo file, string query) =>
        file.GetDisplayName().Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static bool IsPlainText(Gio.FileInfo info) =>
        info.GetFileType() == Gio.FileType.Regular && !info.GetAttributeBoolean("standard::is-symlink") &&
        info.GetAttributeString("standard::fast-content-type")?.StartsWith("text/", StringComparison.Ordinal) == true &&
        info.GetSize() is > 0 and <= PlainTextLimit;

    private static bool ContainsText(Gio.File file, string query, Gio.Cancellable cancellation)
    {
        try
        {
            if (file.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation) != Gio.FileType.Regular)
                return false;
            using var input = file.Read(cancellation);
            using var buffer = new MemoryStream();
            Span<byte> chunk = stackalloc byte[8192];
            while (buffer.Length < PlainTextLimit)
            {
                var remaining = (int)Math.Min(chunk.Length, PlainTextLimit - buffer.Length);
                var count = (int)input.Read(chunk[..remaining], cancellation);
                if (count <= 0)
                    break;
                buffer.Write(chunk[..count]);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)
                .Contains(query, StringComparison.CurrentCultureIgnoreCase);
        }
        catch (GLib.GException error)
        {
            error.Dispose();
            return false;
        }
    }

    private static void Indexed(Gio.File root, string query, SearchFilters filters, bool showHidden,
        Gio.Cancellable cancellation, Action<Gio.FileInfo> emit)
    {
        var visibleParents = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (uri, contents) in LocalSearch.Find(root.GetUri(), query, !filters.FilenamesOnly, cancellation))
        {
            if (cancellation.IsCancelled())
                break;
            var file = Gio.FileHelper.NewForUri(uri);
            if (!file.IsNative() || !file.HasPrefix(root) || !AccessibleParent(file.GetParent()))
                continue;
            if (ReadMatch(file, filters, showHidden, cancellation) is not { } info)
                continue;
            if (contents || NameMatches(info, query))
                emit(info);
            else
                info.Dispose();
        }

        bool AccessibleParent(Gio.File? parent)
        {
            if (parent is null)
                return false;
            if (parent.Equal(root))
                return true;
            var uri = parent.GetUri();
            if (!visibleParents.TryGetValue(uri, out var visible))
            {
                try
                {
                    using var info = parent.QueryInfo(VisibilityAttributes, Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation);
                    visible = info.GetFileType() == Gio.FileType.Directory && !info.GetAttributeBoolean("standard::is-symlink") &&
                        (showHidden || !FileSystem.IsHidden(info)) && AccessibleParent(parent.GetParent());
                }
                catch (GLib.GException error)
                {
                    error.Dispose();
                    visible = false;
                }
                visibleParents.Add(uri, visible);
            }
            return visible;
        }
    }

    private static Gio.FileInfo? ReadMatch(Gio.File file, SearchFilters filters, bool showHidden, Gio.Cancellable cancellation)
    {
        try
        {
            var info = file.QueryInfo(FileSystem.Attributes, Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation);
            if ((!showHidden && FileSystem.IsHidden(info)) || !filters.Matches(info))
            {
                info.Dispose();
                return null;
            }
            FileSystem.SetFile(info, file);
            return info;
        }
        catch (GLib.GException error)
        {
            error.Dispose();
            return null;
        }
    }
}
