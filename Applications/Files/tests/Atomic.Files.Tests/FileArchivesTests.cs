using System.IO.Compression;
using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class FileArchivesTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("atomic-files-zip-test-").FullName;

    static FileArchivesTests() => Gio.Module.Initialize();

    [Fact]
    public void FolderAndZipRoundTripWithNestedFilesEmptyFoldersAndHiddenFiles()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "Some notes")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "nested", "empty"));
        File.WriteAllText(Path.Combine(folder, "nested", "résumé.txt"), "notes");
        File.WriteAllText(Path.Combine(folder, ".hidden"), "hidden text");

        Assert.Equal("Some notes.zip", Run(folder, ZipOperation.Compress));
        var zip = Path.Combine(root, "Some notes.zip");
        Assert.Equal("Some notes (2)", Run(zip, ZipOperation.Extract));
        var extracted = Path.Combine(root, "Some notes (2)", "Some notes");
        Assert.Equal("notes", File.ReadAllText(Path.Combine(extracted, "nested", "résumé.txt")));
        Assert.Equal("hidden text", File.ReadAllText(Path.Combine(extracted, ".hidden")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(extracted, "nested", "empty")));
        Assert.True(File.Exists(zip));
        Assert.True(Directory.Exists(folder));
        AssertNoStagingDirectories();
    }

    [Fact]
    public void CompressionNeverOverwritesExistingResults()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "notes")).FullName;
        var occupied = Path.Combine(root, "notes.zip");
        var dangling = Path.Combine(root, "notes (2).zip");
        File.WriteAllText(occupied, "existing content");
        File.CreateSymbolicLink(dangling, "missing");

        Assert.Equal("notes (3).zip", Run(folder, ZipOperation.Compress));
        using var archive = ZipFile.OpenRead(Path.Combine(root, "notes (3).zip"));
        Assert.Equal("notes/", Assert.Single(archive.Entries).FullName);
        Assert.Equal("existing content", File.ReadAllText(occupied));
        Assert.Equal("missing", new FileInfo(dangling).LinkTarget);
        AssertNoStagingDirectories();
    }

    [Fact]
    public void ExtractionAcceptsUppercaseZipExtensionAndPreservesExistingFiles()
    {
        var zip = Path.Combine(root, "notes.ZIP");
        var existing = Directory.CreateDirectory(Path.Combine(root, "notes")).FullName;
        File.WriteAllText(Path.Combine(existing, "data.txt"), "existing content");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            AddEntry(archive, "data.txt", "archive content");

        Assert.Equal("notes (2)", Run(zip, ZipOperation.Extract));
        Assert.Equal("archive content", File.ReadAllText(Path.Combine(root, "notes (2)", "data.txt")));
        Assert.Equal("existing content", File.ReadAllText(Path.Combine(existing, "data.txt")));
    }

    [Fact]
    public void AnInvalidArchiveDoesNotPublishADirectory()
    {
        var zip = Path.Combine(root, "invalid.zip");
        File.WriteAllText(zip, "not a zip");

        Assert.Throws<InvalidDataException>(() => Run(zip, ZipOperation.Extract));
        Assert.Equal(zip, Assert.Single(Directory.EnumerateFileSystemEntries(root)));
    }

    [Fact]
    public void ExtractionRejectsEntriesOutsideTheOutputAndDiscardsIncompleteResults()
    {
        var zip = Path.Combine(root, "invalid.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            AddEntry(archive, "valid.txt", "allowed");
            AddEntry(archive, "../../outside.txt", "not allowed");
        }

        Assert.Throws<IOException>(() => Run(zip, ZipOperation.Extract));
        Assert.Equal(zip, Assert.Single(Directory.EnumerateFileSystemEntries(root)));
    }

    [Fact]
    public void CompressionDoesNotFollowLinksOrPublishAnIncompleteArchive()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "notes")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(folder, "parent"), root);

        var error = Assert.Throws<IOException>(() => Run(folder, ZipOperation.Compress));
        Assert.Contains("symbolic links", error.Message);
        Assert.Equal(folder, Assert.Single(Directory.EnumerateFileSystemEntries(root)));
    }

    [Theory]
    [InlineData("file:///tmp/example.ZIP", Gio.FileType.Regular, "Extract")]
    [InlineData("file:///tmp/folder.zip", Gio.FileType.Directory, "Compress")]
    [InlineData("file:///tmp/notes.txt", Gio.FileType.Regular, null)]
    [InlineData("file:///tmp/link.zip", Gio.FileType.SymbolicLink, null)]
    [InlineData("file:///", Gio.FileType.Directory, null)]
    [InlineData("smb://server/share/notes.zip", Gio.FileType.Regular, null)]
    public void OnlySupportedItemsOfferAnArchiveAction(string uri, Gio.FileType type, string? expected)
    {
        var location = Gio.FileHelper.NewForUri(uri);
        using var entry = Gio.FileInfo.New();
        entry.SetFileType(type);
        Assert.Equal(expected, FileArchives.OperationFor(entry, location)?.ToString());
    }

    private static void AddEntry(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }

    private static string Run(string path, ZipOperation operation) =>
        FileArchives.Run(Gio.FileHelper.NewForPath(path), operation);

    private void AssertNoStagingDirectories() => Assert.Empty(Directory.EnumerateDirectories(root, ".atomic-files-zip-*"));

    public void Dispose() => Directory.Delete(root, recursive: true);
}
