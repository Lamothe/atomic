using Xunit;

namespace Atomic.Files.Tests;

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

    public void Dispose() => Directory.Delete(root, recursive: true);

    private static Gio.File Local(string path) => Gio.FileHelper.NewForPath(path);

    private string CreateFolder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
}
