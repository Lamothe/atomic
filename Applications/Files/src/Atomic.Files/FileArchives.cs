using System.IO.Compression;

namespace Atomic.Files;

internal enum ZipOperation { Extract, Compress }

internal static class FileArchives
{
    public static ZipOperation? OperationFor(Gio.FileInfo entry, Gio.File file)
    {
        if (!file.IsNative() || file.GetBasename() is not { } name || name == "/" || entry.GetIsSymlink())
            return null;

        return entry.GetFileType() switch
        {
            Gio.FileType.Directory => ZipOperation.Compress,
            Gio.FileType.Regular when name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) => ZipOperation.Extract,
            _ => null
        };
    }

    public static string Run(Gio.File source, ZipOperation operation)
    {
        if (!source.IsNative() || source.GetPath() is not { } path || source.GetBasename() is not { } name ||
            Path.GetDirectoryName(path) is not { } parent)
            throw new IOException("Select a local ZIP file or folder.");

        var extracting = operation == ZipOperation.Extract;
        var type = source.QueryFileType(Gio.FileQueryInfoFlags.NofollowSymlinks, null);
        if (extracting ? type != Gio.FileType.Regular : type != Gio.FileType.Directory)
            throw new IOException(extracting ? "The ZIP file is unavailable." : "The folder is unavailable.");

        var stem = extracting ? Path.GetFileNameWithoutExtension(name) : name;
        if (stem is "" or "." or "..")
            stem = "Archive";

        // Stage beside the source in a private directory. Publish only complete results, on the same filesystem.
        var staging = GLib.Functions.Mkdtemp(Path.Combine(parent, ".atomic-files-zip-XXXXXX"))
            ?? throw new IOException("Could not create a temporary directory beside the source.");
        try
        {
            var result = Path.Combine(staging, "result");
            if (extracting)
                ZipFile.ExtractToDirectory(path, result);
            else
            {
                using var output = ZipFile.Open(result, ZipArchiveMode.Create);
                AddFolder(output, source, name + "/");
            }

            using var staged = (GObject.Object)Gio.FileHelper.NewForPath(result);
            for (var number = 1; ; number++)
            {
                var label = (number == 1 ? stem : $"{stem} ({number})") + (extracting ? "" : ".zip");
                var candidate = Path.Combine(parent, label);
                if (Path.Exists(candidate))
                    continue;

                using var destination = (GObject.Object)Gio.FileHelper.NewForPath(candidate);
                try
                {
                    ((Gio.File)staged).Move((Gio.File)destination,
                        Gio.FileCopyFlags.NofollowSymlinks | Gio.FileCopyFlags.NoFallbackForMove, null, (_, _, _) => { });
                    return label;
                }
                catch (GLib.GException) when (Path.Exists(candidate))
                {
                    // A name can also be taken while the archive operation is finishing.
                }
            }
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void AddFolder(ZipArchive archive, Gio.File folder, string prefix)
    {
        archive.CreateEntry(prefix);
        using var entries = folder.EnumerateChildren("standard::name,standard::type",
            Gio.FileQueryInfoFlags.NofollowSymlinks, null);
        while (entries.NextFile(null) is { } entry)
        {
            using var info = entry;
            using var child = (GObject.Object)entries.GetChild(info);
            var name = info.GetName();
            switch (info.GetFileType())
            {
                case Gio.FileType.Directory:
                    AddFolder(archive, (Gio.File)child, prefix + name + "/");
                    break;
                case Gio.FileType.Regular when ((Gio.File)child).GetPath() is { } path:
                    archive.CreateEntryFromFile(path, prefix + name);
                    break;
                default:
                    throw new IOException($"Cannot compress “{name}”: symbolic links and special files are not supported.");
            }
        }
    }
}
