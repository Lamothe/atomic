using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FileSystem
{
    private static readonly Gio.FileProgressCallback IgnoreProgress = (_, _, _) => { };

    public const string FileAttribute = "standard::file";
    public const string Attributes =
        "standard::name,standard::display-name,standard::type,standard::is-hidden," +
        "standard::is-backup,standard::is-symlink,standard::icon,standard::symbolic-icon," +
        "standard::content-type,standard::size,standard::target-uri,time::modified," +
        "thumbnail::path,thumbnail::is-valid,trash::orig-path";

    public const string TrashUri = "trash:///";

    public static Gio.File Home => Gio.FileHelper.NewForPath(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static Gio.File FromAddress(string value, Gio.File? relativeTo = null)
    {
        var address = value.Trim();
        if (address == "~")
            return Home;
        if (address.StartsWith("~/", StringComparison.Ordinal))
            return Home.ResolveRelativePath(address[2..]);
        // GIO parses native paths and URI schemes using their respective escaping rules.
        if (Path.IsPathRooted(address))
            return Gio.FileHelper.NewForPath(address);
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            if (uri.UserInfo.Contains(':'))
                throw new ArgumentException("Enter the password when prompted instead of putting it in the address.");
            return Gio.FileHelper.NewForUri(address);
        }

        return (relativeTo ?? Home).ResolveRelativePath(address);
    }

    public static bool IsServer(Gio.File location) => location.GetUriScheme() is
        "smb" or "sftp" or "ssh" or "ftp" or "ftps" or "dav" or "davs" or "afp" or "nfs";

    public static bool IsFolderType(Gio.FileType type) =>
        type is Gio.FileType.Directory or Gio.FileType.Mountable;

    // The type at a location, following symlinks, or null when it cannot be read
    // (it does not exist, is not mounted, or access was denied).
    public static Gio.FileType? QueryType(Gio.File location)
    {
        try
        {
            using var info = location.QueryInfo("standard::type", Gio.FileQueryInfoFlags.None, null);
            return info.GetFileType();
        }
        catch (GLib.GException)
        {
            return null;
        }
    }

    // The first non-empty line of pasted text, trimmed and unquoted when the
    // whole line is wrapped in matching quotes, as shells quote paths with spaces.
    public static string? FirstPastedLine(string text)
    {
        foreach (var rawLine in text.Split(['\r', '\n']))
        {
            var line = rawLine.Trim();
            if (line.Length >= 2 && line[0] == line[^1] && line[0] is '"' or '\'')
                line = line[1..^1].Trim();
            if (line.Length > 0)
                return line;
        }
        return null;
    }

    public static Gio.File FileOf(Gio.FileInfo info) =>
        info.GetAttributeObject(FileAttribute) as Gio.File
        ?? throw new IOException("The file's location is unavailable.");

    public static Gio.File DestinationOf(Gio.FileInfo info) =>
        info.GetFileType() is Gio.FileType.Shortcut or Gio.FileType.Mountable &&
        info.GetAttributeString("standard::target-uri") is { Length: > 0 } target
            ? Gio.FileHelper.NewForUri(target)
            : FileOf(info);

    public static bool IsDirectory(Gio.FileInfo info) =>
        info.GetFileType() is Gio.FileType.Directory or Gio.FileType.Mountable;

    public static bool IsHidden(Gio.FileInfo info) =>
        info.GetAttributeBoolean("standard::is-hidden") || info.GetAttributeBoolean("standard::is-backup") ||
        info.GetName() is { } name && (name.StartsWith('.') || name.EndsWith('~'));

    public static long? CountDirectoryItems(Gio.File directory, bool showHidden, Gio.Cancellable cancellation)
    {
        if (!directory.IsNative())
            return null;

        using var filesystem = directory.QueryFilesystemInfo("filesystem::remote,filesystem::type", cancellation);
        if (filesystem.GetAttributeBoolean("filesystem::remote") ||
            filesystem.GetAttributeString("filesystem::type") is "autofs" or "fuse.gvfsd-fuse")
            return null;

        using var entries = directory.EnumerateChildren(
            "standard::name,standard::is-hidden,standard::is-backup",
            Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation);
        long count = 0;
        while (entries.NextFile(cancellation) is { } entry)
        {
            using (entry)
                if (showHidden || !IsHidden(entry))
                    count++;
        }
        return count;
    }

    public static long Size(Gio.FileInfo info) =>
        (long)Math.Min(info.GetAttributeUint64("standard::size"), (ulong)long.MaxValue);

    public static string Label(Gio.File file)
    {
        if (file.Equal(Home))
            return "Home";
        return file.GetUri() switch
        {
            "file:///" => "File System",
            "network:///" => "Network",
            "recent:///" => "Recent",
            TrashUri => "Trash",
            "atomic-starred:///" => "Starred",
            _ => file.GetBasename() is { Length: > 0 } name && name != "/"
                ? name : file.GetParseName()
        };
    }

    public static Gio.FileInfo MakeEntry(Gio.File file, string label, string icon, Gio.FileType type)
    {
        var entry = Gio.FileInfo.New();
        entry.SetDisplayName(label);
        entry.SetName(file.GetBasename() ?? label);
        entry.SetFileType(type);
        entry.SetIcon(Gio.ThemedIcon.New(icon));
        entry.SetSymbolicIcon(Gio.ThemedIcon.New(icon));
        SetFile(entry, file);
        return entry;
    }

    public static int CompareNames(Gio.FileInfo left, Gio.FileInfo right) =>
        string.CompareOrdinal(
            GLib.Functions.Utf8CollateKeyForFilename(left.GetDisplayName(), -1),
            GLib.Functions.Utf8CollateKeyForFilename(right.GetDisplayName(), -1));

    public static bool IsWithin(Gio.File location, Gio.File root) =>
        location.Equal(root) || location.HasPrefix(root);

    public static string ValidateName(string name)
    {
        if (name.Length == 0 || name is "." or ".." || name.Contains('/') || name.Contains('\0'))
            throw new ArgumentException("Enter a name without slashes.");
        return name;
    }

    public static void CreateDocument(Gio.File folder, string name, Gio.File? template)
    {
        var destination = folder.GetChildForDisplayName(ValidateName(name));
        if (template is null)
        {
            using var stream = destination.Create(Gio.FileCreateFlags.None, null);
            stream.Close(null);
            return;
        }
        if (template.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null) != Gio.FileType.Regular)
            throw new IOException("The document template is unavailable.");
        template.Copy(destination, Gio.FileCopyFlags.None, null, IgnoreProgress);
    }

    public static List<Gio.FileInfo> Search(
        Gio.File root, string query, bool showHidden, Gio.Cancellable cancellation)
    {
        var results = new List<Gio.FileInfo>();
        FolderSearch.Crawl(root, query, new SearchFilters(FilenamesOnly: true), showHidden, cancellation, results.Add);
        return results;
    }

    public static bool ShareLocalFilesystem(IEnumerable<Gio.File> files, Gio.File folder)
    {
        if (!folder.IsNative())
            return false;
        try
        {
            var volume = FilesystemId(folder);
            if (volume is null)
                return false;
            var checkedParents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                using var parent = file.GetParent();
                if (!file.IsNative() || parent is null ||
                    (checkedParents.Add(parent.GetUri()) && FilesystemId(parent) != volume))
                    return false;
            }
            return true;
        }
        catch (GLib.GException)
        {
            return false;
        }

        static string? FilesystemId(Gio.File location)
        {
            using var info = location.QueryInfo("id::filesystem", Gio.FileQueryInfoFlags.None, null);
            return info.GetAttributeString("id::filesystem");
        }
    }

    public static void Transfer(Gio.File source, Gio.File folder, bool move,
        Action<string, long, long>? report = null)
    {
        var name = source.GetBasename() ?? throw new IOException("The source file has no name.");
        var destination = folder.GetChild(name);
        if (source.Equal(destination) && move)
            return;
        if (IsWithin(destination, source) ||
            (source.IsNative() && folder.IsNative() && source.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null) == Gio.FileType.Directory
             && IsWithinLocalDirectory(folder, source)))
            throw new IOException("A folder cannot be copied or moved into itself.");

        if (move)
        {
            // GIO handles normal moves and same-backend renames, without overwriting.
            source.Move(destination, Gio.FileCopyFlags.NofollowSymlinks, null, ProgressFor(source, report));
            return;
        }

        var created = new List<Gio.File>();
        try
        {
            Copy(source, destination, created, report);
        }
        catch
        {
            // Existing files never enter this list. Clean up entries created by this copy.
            for (var index = created.Count - 1; index >= 0; index--)
            {
                try { created[index].Delete(null); }
                catch (GLib.GException) { }
            }
            throw;
        }
    }

    public static bool TryTrash(Gio.File file)
    {
        // Preserve the GIO error code so the caller can distinguish an unsupported Trash from other failures.
        var native = (GObject.Object)file;
        var success = Gio.Internal.File.Trash(native.Handle.DangerousGetHandle(), IntPtr.Zero, out var handle);
        GC.KeepAlive(native);
        if (success)
            return true;

        using var error = new GLib.Error(handle);
        if (error.Matches(Gio.Functions.IoErrorQuark(), (int)Gio.IOErrorEnum.NotSupported))
            return false;
        throw new IOException(error.Message);
    }

    public static void EmptyTrash()
    {
        var trash = Gio.FileHelper.NewForUri(TrashUri);
        var items = new List<Gio.File>();
        VisitChildren(trash, null, (child, _) =>
        {
            items.Add(child);
            return true;
        });

        GLib.GException? failure = null;
        foreach (var item in items)
        {
            // GIO's Trash backend deletes each top-level item with its contents.
            try { item.Delete(null); }
            catch (GLib.GException error) { failure ??= error; }
        }
        if (failure is not null)
            throw new IOException($"Could not empty Trash. {failure.Message}", failure);
    }

    public static void Delete(Gio.File file)
    {
        if (file.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null) == Gio.FileType.Directory)
            VisitChildren(file, null, (child, _) => { Delete(child); return true; });
        file.Delete(null);
    }

    public static void Restore(Gio.FileInfo info)
    {
        var originalPath = info.GetAttributeByteString("trash::orig-path")
            ?? throw new IOException("The original location is unavailable.");
        FileOf(info).Move(Gio.FileHelper.NewForPath(originalPath), Gio.FileCopyFlags.NofollowSymlinks, null, IgnoreProgress);
    }

    public static string FormatModified(Gio.FileInfo info, bool use24Hour)
    {
        return GetModifiedTime(info) is { } modified
            ? $"{modified:d} {FormatClockTime(modified, use24Hour)}"
            : "—";
    }

    public static string FormatModifiedRelative(Gio.FileInfo info, bool use24Hour)
    {
        return GetModifiedTime(info) is { } modified
            ? FormatRelativeDate(modified, DateTime.Now, use24Hour)
            : "—";
    }

    internal static string FormatRelativeDate(DateTime modified, DateTime localNow, bool use24Hour)
    {
        // Work in local calendar days so a change of UTC offset does not move an entry across a day boundary.
        var days = (localNow.Date - modified.Date).Days;
        if (days is >= -1 and <= 1)
        {
            var day = days switch { -1 => "Tomorrow", 0 => "Today", _ => "Yesterday" };
            return $"{day}, {FormatClockTime(modified, use24Hour)}";
        }

        var distance = Math.Abs(days);
        var (count, unit) = distance switch
        {
            < 7 => (distance, "day"),
            < 31 => (distance / 7, "week"),
            < 365 => (Math.Max(1, (int)(distance / 30.4)), "month"),
            _ => (Math.Max(1, (int)(distance / 365.25)), "year")
        };

        if (count == 1)
            return days > 0 ? $"Last {unit}" : $"Next {unit}";
        return days > 0 ? $"{count} {unit}s ago" : $"In {count} {unit}s";
    }

    private static string FormatClockTime(DateTime time, bool use24Hour) =>
        time.ToString(use24Hour ? "HH:mm" : "h:mm tt");

    internal static DateTime? GetModifiedTime(Gio.FileInfo info)
    {
        const string attribute = "time::modified";
        var seconds = info.GetAttributeUint64(attribute);
        return !info.HasAttribute(attribute) || seconds > 253402300799
            ? null
            : DateTimeOffset.FromUnixTimeSeconds((long)seconds).LocalDateTime;
    }

    private static bool IsWithinLocalDirectory(Gio.File folder, Gio.File source)
    {
        var parent = CanonicalPath(folder.GetPath()!);
        var root = CanonicalPath(source.GetPath()!);
        return string.Equals(parent, root, StringComparison.Ordinal) ||
               parent.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + "/", StringComparison.Ordinal);
    }

    private static string CanonicalPath(string path)
    {
        var pointer = RealPath(path, IntPtr.Zero);
        if (pointer == IntPtr.Zero)
            throw new IOException($"Could not resolve “{path}”.", new Win32Exception(Marshal.GetLastPInvokeError()));
        try { return Marshal.PtrToStringUTF8(pointer)!; }
        finally { Free(pointer); }
    }

    [DllImport("libc.so.6", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc.so.6", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    internal static void SetFile(Gio.FileInfo info, Gio.File file) =>
        info.SetAttributeObject(FileAttribute, (GObject.Object)file);

    private static void Copy(Gio.File source, Gio.File destination, List<Gio.File> created,
        Action<string, long, long>? report)
    {
        if (source.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null) != Gio.FileType.Directory)
        {
            source.Copy(destination, Gio.FileCopyFlags.NofollowSymlinks, null, ProgressFor(source, report));
            created.Add(destination);
            return;
        }

        destination.MakeDirectory(null);
        created.Add(destination);
        VisitChildren(source, null, (child, info) =>
        {
            Copy(child, destination.GetChild(info.GetName()), created, report);
            return true;
        });
    }

    private static Gio.FileProgressCallback ProgressFor(Gio.File source, Action<string, long, long>? report)
    {
        if (report is null)
            return IgnoreProgress;
        var name = source.GetBasename() ?? source.GetParseName();
        report(name, 0, 0);
        return (bytes, total, _) => report(name, bytes, total);
    }

    private static void VisitChildren(
        Gio.File directory, Gio.Cancellable? cancellation, Func<Gio.File, Gio.FileInfo, bool> visit)
    {
        using var enumerator = directory.EnumerateChildren(
            Attributes, Gio.FileQueryInfoFlags.NofollowSymlinks, cancellation);
        while (enumerator.NextFile(cancellation) is { } info)
            if (!visit(enumerator.GetChild(info), info))
                break;
    }

    public static string FullPath(Gio.File file) => file.GetPath() ?? file.GetUri();

    public static string FullPath(Gio.FileInfo info)
    {
        // A trashed item's own location is only its Trash URI; its full path is where it came from.
        if (info.HasAttribute("trash::orig-path") &&
            info.GetAttributeByteString("trash::orig-path") is { Length: > 0 } original)
            return original;
        return FullPath(DestinationOf(info));
    }

    public static string FullPaths(IEnumerable<Gio.FileInfo> entries) =>
        string.Join("\n", entries.Select(FullPath));

    public static string FullPaths(IEnumerable<Gio.File> files) =>
        string.Join("\n", files.Select(FullPath));

    public static string UriList(IEnumerable<Gio.File> locations) =>
        string.Join("\r\n", locations.Select(location => location.GetUri())) + "\r\n";

    public static Gio.File[] ParseUriList(string data) =>
        data.Split(['\r', '\n', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith('#') && Uri.TryCreate(line, UriKind.Absolute, out var uri)
                && uri.Scheme.Length > 1 && !uri.UserInfo.Contains(':'))
            .Select(Gio.FileHelper.NewForUri)
            .ToArray();
}
