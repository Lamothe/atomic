using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class FileSystemTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("atomic-files-").FullName;

    static FileSystemTests() => Gio.Module.Initialize();

    [Fact]
    public void NetworkAddressRoundTripsWithoutLosingEscapedPathCharacters()
    {
        var location = FileSystem.FromAddress("smb://server/team/Project%20A");
        Assert.True(FileSystem.IsServer(location));
        Assert.Equal("smb://server/team/Project%20A", location.GetUri());
        Assert.Equal(location.GetUri(), Assert.Single(FileSystem.ParseUriList(FileSystem.UriList([location]))).GetUri());
        Assert.Throws<ArgumentException>(() => FileSystem.FromAddress("smb://user:secret@server/team"));
    }

    [Fact]
    public void GoogleDriveFoldersKeepApiIdentityAndParentsWithoutFilesystemPaths()
    {
        var address = FileSystem.FromAddress(BrowserLocation.GoogleDriveUri);
        var root = new BrowserLocation(address);
        var first = root with { DriveFolder = new("folder1", "Work / projects", null) };
        var second = root with { DriveFolder = new("folder2", "Work / projects", null) };
        var child = root with { DriveFolder = new("folder3", "Reports", first.DriveFolder) };

        Assert.True(root.IsGoogleDrive);
        Assert.True(address.Equal(BrowserLocation.GoogleDriveRoot));
        Assert.Null(address.GetPath());
        Assert.False(FileSystem.IsServer(address));
        Assert.Equal("Google Drive", root.Label);
        Assert.Null(root.Parent);
        Assert.Equal("Work / projects", first.Label);
        Assert.False(first.SameAs(second));
        Assert.True(root.SameAs(first.Parent!.Value));
        Assert.True(first.SameAs(child.Parent!.Value));
    }

    [Fact]
    public void FullPathIsTheLocalPathOrTheUriForRemoteLocations()
    {
        var local = Path.Combine(root, "a folder", "notes.txt");
        Assert.Equal(local, FileSystem.FullPath(Local(local)));

        var remote = Gio.FileHelper.NewForUri("smb://server/team/Project%20A/notes.txt");
        Assert.Equal("smb://server/team/Project%20A/notes.txt", FileSystem.FullPath(remote));
    }

    [Fact]
    public void FullPathsJoinsSelectedItemsOnePerLine()
    {
        var first = Path.Combine(root, "first.txt");
        var second = Path.Combine(root, "second.txt");
        var entries = new[]
        {
            FileSystem.MakeEntry(Local(first), "first.txt", "text-x-generic", Gio.FileType.Regular),
            FileSystem.MakeEntry(Local(second), "second.txt", "text-x-generic", Gio.FileType.Regular),
        };

        Assert.Equal($"{first}\n{second}", FileSystem.FullPaths(entries));
        Assert.Equal(first, FileSystem.FullPath(entries[0]));
    }

    [Fact]
    public void FullPathOfATrashedItemIsItsOriginalPath()
    {
        var original = Path.Combine(root, "gone.txt");
        var entry = FileSystem.MakeEntry(Gio.FileHelper.NewForUri("trash:///"), "gone.txt",
            "text-x-generic", Gio.FileType.Regular);
        entry.SetAttributeByteString("trash::orig-path", original);

        Assert.Equal(original, FileSystem.FullPath(entry));
    }

    [Fact]
    public void TransferCopiesAndMovesFilesWithTheirContents()
    {
        var source = CreateFolder("source");
        var destination = CreateFolder("destination");
        var original = Path.Combine(source, "file.txt");
        var transferred = Path.Combine(destination, "file.txt");
        System.IO.File.WriteAllText(original, "transfer fixture");

        FileSystem.Transfer(Local(original), Local(destination), move: false);
        Assert.True(System.IO.File.Exists(original));
        Assert.Equal("transfer fixture", System.IO.File.ReadAllText(transferred));

        System.IO.File.Delete(original);
        FileSystem.Transfer(Local(transferred), Local(source), move: true);
        Assert.False(System.IO.File.Exists(transferred));
        Assert.Equal("transfer fixture", System.IO.File.ReadAllText(original));
    }

    [Fact]
    public void FolderCopyReportsBytesForEachNestedFile()
    {
        var source = CreateFolder("source");
        var nested = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
        var destination = CreateFolder("destination");
        System.IO.File.WriteAllBytes(Path.Combine(source, "first.bin"), new byte[65536]);
        System.IO.File.WriteAllBytes(Path.Combine(nested, "second.bin"), new byte[131072]);
        var samples = new List<(string Name, long Bytes, long Total)>();

        FileSystem.Transfer(Local(source), Local(destination), move: false,
            (name, bytes, total) => samples.Add((name, bytes, total)));

        Assert.Equal(("first.bin", 0L, 0L), samples.First(sample => sample.Name == "first.bin"));
        Assert.Equal(("first.bin", 65536L, 65536L), samples.Last(sample => sample.Name == "first.bin"));
        Assert.Equal(("second.bin", 0L, 0L), samples.First(sample => sample.Name == "second.bin"));
        Assert.Equal(("second.bin", 131072L, 131072L), samples.Last(sample => sample.Name == "second.bin"));
        Assert.True(System.IO.File.Exists(Path.Combine(destination, "source", "nested", "second.bin")));
    }

    [Fact]
    public void CopyPreservesExistingFilesWhenNamesConflict()
    {
        var source = CreateFolder("source");
        var destination = CreateFolder("destination");
        var existing = Directory.CreateDirectory(Path.Combine(destination, "source")).FullName;
        System.IO.File.WriteAllText(Path.Combine(source, "data"), "source");
        System.IO.File.WriteAllText(Path.Combine(existing, "data"), "existing");

        Assert.Throws<GLib.GException>(() => FileSystem.Transfer(Local(source), Local(destination), move: false));
        Assert.Equal("existing", System.IO.File.ReadAllText(Path.Combine(existing, "data")));
        Assert.Equal("source", System.IO.File.ReadAllText(Path.Combine(source, "data")));
    }

    [Fact]
    public void CreateDocumentSupportsTemplatesAndPreservesExistingFiles()
    {
        var folder = Local(CreateFolder("documents"));
        var template = Path.Combine(root, "template.txt");
        System.IO.File.WriteAllText(template, "template contents");

        FileSystem.CreateDocument(folder, "blank.txt", null);
        FileSystem.CreateDocument(folder, "draft.txt", Local(template));

        Assert.Empty(System.IO.File.ReadAllText(Path.Combine(root, "documents", "blank.txt")));
        Assert.Equal("template contents", System.IO.File.ReadAllText(Path.Combine(root, "documents", "draft.txt")));
        Assert.Throws<GLib.GException>(() => FileSystem.CreateDocument(folder, "draft.txt", null));
        Assert.Equal("template contents", System.IO.File.ReadAllText(Path.Combine(root, "documents", "draft.txt")));
    }

    [Fact]
    public void CopyRejectsDestinationInsideSourceEvenThroughASymlink()
    {
        var source = CreateFolder("source");
        var child = Directory.CreateDirectory(Path.Combine(source, "child")).FullName;
        var alias = Path.Combine(root, "alias");
        Directory.CreateSymbolicLink(alias, child);

        Assert.Throws<IOException>(() => FileSystem.Transfer(Local(source), Local(alias), move: false));
        Assert.Empty(Directory.GetFileSystemEntries(child));
    }

    [Fact]
    public void SearchTraversesRealFoldersButSkipsHiddenFoldersAndSymlinkLoops()
    {
        var child = CreateFolder("child");
        var hidden = CreateFolder(".hidden");
        System.IO.File.WriteAllText(Path.Combine(child, "match.txt"), "");
        System.IO.File.WriteAllText(Path.Combine(hidden, "other-match.txt"), "");
        Directory.CreateSymbolicLink(Path.Combine(child, "loop"), root);

        using var cancellation = Gio.Cancellable.New();
        var visible = FileSystem.Search(Local(root), "match", showHidden: false, cancellation);
        var all = FileSystem.Search(Local(root), "match", showHidden: true, cancellation);

        Assert.Equal("match.txt", Assert.Single(visible).GetDisplayName());
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public void ContentSearchHonorsTypeDateAndHiddenFilters()
    {
        var visible = Path.Combine(CreateFolder("visible"), "report.txt");
        var old = Path.Combine(root, "old.txt");
        var hidden = Path.Combine(CreateFolder(".private"), "hidden.txt");
        foreach (var path in new[] { visible, old, hidden })
            System.IO.File.WriteAllText(path, "Quarterly totals");
        System.IO.File.SetLastWriteTime(old, DateTime.Today.AddDays(-5));

        var today = DateOnly.FromDateTime(DateTime.Today);
        var filters = new SearchFilters(SearchFileType.Text, today, today);
        var matches = new List<Gio.FileInfo>();
        using var cancellation = Gio.Cancellable.New();
        FolderSearch.Crawl(Local(root), "quarterly", filters, showHidden: false, cancellation, matches.Add);

        Assert.Equal(visible, FileSystem.FileOf(Assert.Single(matches)).GetPath());
        matches.Clear();
        FolderSearch.Crawl(Local(root), "quarterly", filters with { FilenamesOnly = true }, false, cancellation, matches.Add);
        Assert.Empty(matches);
    }

    [Fact]
    public void FolderSizeCountsImmediateItemsAndHonorsHiddenFiles()
    {
        var folder = CreateFolder("folder");
        var nested = Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName;
        System.IO.File.WriteAllText(Path.Combine(nested, "deep.txt"), "");
        System.IO.File.WriteAllText(Path.Combine(folder, "visible.txt"), "");
        System.IO.File.WriteAllText(Path.Combine(folder, ".hidden"), "");
        System.IO.File.WriteAllText(Path.Combine(folder, "backup~"), "");

        using var cancellation = Gio.Cancellable.New();
        Assert.Equal(2L, FileSystem.CountDirectoryItems(Local(folder), false, cancellation));
        Assert.Equal(4L, FileSystem.CountDirectoryItems(Local(folder), true, cancellation));
    }

    [Fact]
    public void FolderSizeSkipsNonNativeShares()
    {
        using var cancellation = Gio.Cancellable.New();
        var remote = Gio.FileHelper.NewForUri("smb://server/share");
        Assert.Null(FileSystem.CountDirectoryItems(remote, false, cancellation));
    }

    [Fact]
    public void QueryTypeDistinguishesFoldersFilesAndMissingPaths()
    {
        var folder = Local(CreateFolder("a folder"));
        var filePath = Path.Combine(folder.GetPath()!, "notes.txt");
        var file = Local(filePath);
        System.IO.File.WriteAllText(filePath, "notes");
        var linkFolder = Local(CreateFolder("target folder"));
        var folderLink = Path.Combine(root, "folder link");
        var fileLink = Path.Combine(root, "file link.txt");
        Directory.CreateSymbolicLink(folderLink, linkFolder.GetPath()!);
        File.CreateSymbolicLink(fileLink, filePath);

        Assert.Equal(Gio.FileType.Directory, FileSystem.QueryType(folder));
        Assert.Equal(Gio.FileType.Regular, FileSystem.QueryType(file));
        Assert.Equal(Gio.FileType.Directory, FileSystem.QueryType(Local(folderLink)));
        Assert.Equal(Gio.FileType.Regular, FileSystem.QueryType(Local(fileLink)));
        Assert.Null(FileSystem.QueryType(Local(Path.Combine(root, "missing.txt"))));
        Assert.True(FileSystem.IsFolderType(Gio.FileType.Directory));
        Assert.True(FileSystem.IsFolderType(Gio.FileType.Mountable));
        Assert.False(FileSystem.IsFolderType(Gio.FileType.Regular));
    }

    [Theory]
    [InlineData("/home/michael/notes.txt", "/home/michael/notes.txt")]
    [InlineData("  /home/michael/a folder  ", "/home/michael/a folder")]
    [InlineData("\r\n/home/michael/notes.txt\r\n/home/michael/other.txt\r\n", "/home/michael/notes.txt")]
    [InlineData("\"/home/michael/a folder\"", "/home/michael/a folder")]
    [InlineData("'/home/michael/notes.txt'", "/home/michael/notes.txt")]
    [InlineData("", null)]
    [InlineData("  \r\n  ", null)]
    public void FirstPastedLineTakesTheFirstNonEmptyLineTrimmedAndUnquoted(string text, string? expected)
    {
        Assert.Equal(expected, FileSystem.FirstPastedLine(text));
    }

    [Theory]
    [InlineData(0, true, "Today, 02:45")]
    [InlineData(1, true, "Yesterday, 02:45")]
    [InlineData(3, true, "3 days ago")]
    [InlineData(7, true, "Last week")]
    [InlineData(31, true, "Last month")]
    [InlineData(365, true, "Last year")]
    [InlineData(-1, false, "Tomorrow, 2:45 AM")]
    public void ModifiedDatesAreRelativeToTheLocalCalendarDay(int daysAgo, bool use24Hour, string expected)
    {
        using var culture = new CultureScope(System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        var localNow = new DateTime(2026, 12, 21, 1, 0, 0);
        var modified = localNow.Date.AddDays(-daysAgo).AddHours(2).AddMinutes(45);
        Assert.Equal(expected, FileSystem.FormatRelativeDate(modified, localNow, use24Hour));
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;

        public CultureScope(System.Globalization.CultureInfo culture) =>
            System.Globalization.CultureInfo.CurrentCulture = culture;

        public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = previous;
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static Gio.File Local(string path) => Gio.FileHelper.NewForPath(path);

    private string CreateFolder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
}
