using Atomic.Drive;
using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class GoogleDriveTransfersTests
{
    static GoogleDriveTransfersTests() => Gio.Module.Initialize();

    [Fact]
    public void DownloadsSnapshotDriveIdsAndSafeNamesAndRejectUnsupportedSelections()
    {
        using var text = GoogleDriveItems.ToFileInfo(new("file-id", "some/notes.txt", "text/plain"));
        using var other = GoogleDriveItems.ToFileInfo(new("image-id", "photo.png", "image/png"));
        using var folder = GoogleDriveItems.ToFileInfo(new("folder-id", "Folder", GoogleDriveEntry.FolderType));
        using var doc = GoogleDriveItems.ToFileInfo(new("doc-id", "Document", "application/vnd.google-apps.document"));
        var downloads = GoogleDriveTransfers.SelectDownloads([text, other]);
        Assert.NotNull(downloads);
        Assert.Equal([new("file-id", "some_notes.txt"), new("image-id", "photo.png")],
            downloads);
        Assert.Null(GoogleDriveTransfers.SelectDownloads([text, folder]));
        Assert.Null(GoogleDriveTransfers.SelectDownloads([doc]));
    }

    [Fact]
    public void DriveDragsOnlyCopyBetweenDriveAndLocalPaths()
    {
        using var local = Gio.FileHelper.NewForPath("/tmp");
        using var remote = Gio.FileHelper.NewForUri("sftp://example.test/folder");
        using var root = BrowserLocation.GoogleDriveRoot;
        var drive = new BrowserLocation(root, new DriveFolderLocation("nested-id", "Nested", null));
        var available = true;
        var download = new FileDragDrop.DriveSources([new("file-id", "notes.txt")], () => available);
        Assert.True(FileDragDrop.CanCopy(download, new BrowserLocation(local)));
        Assert.False(FileDragDrop.CanCopy(download, new BrowserLocation(remote)));
        Assert.False(FileDragDrop.CanCopy(download, drive));
        Assert.True(FileDragDrop.CanCopy(new FileDragDrop.FileSources([local]), drive));
        Assert.False(FileDragDrop.CanCopy(new FileDragDrop.FileSources([local, remote]), drive));
        available = false;
        Assert.False(FileDragDrop.CanCopy(download, new BrowserLocation(local)));
    }

    [Fact]
    public async Task FolderDropPlansNestedAndEmptyFoldersAlongsideRegularFiles()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(folder.FullName, "Project"));
            var child = Directory.CreateDirectory(Path.Combine(root.FullName, "Nested"));
            Directory.CreateDirectory(Path.Combine(child.FullName, "Empty"));
            var nestedFile = Path.Combine(child.FullName, ".notes.txt");
            var standalone = Path.Combine(folder.FullName, "standalone.txt");
            File.WriteAllText(nestedFile, "nested example");
            File.WriteAllText(standalone, "standalone example");
            using var directory = Gio.FileHelper.NewForPath(root.FullName);
            using var file = Gio.FileHelper.NewForPath(standalone);

            var items = await GoogleDriveTransfers.PlanDropUploadAsync([directory, file], CancellationToken.None);
            Assert.Collection(items,
                item =>
                {
                    var project = Assert.IsType<GoogleDriveTransfers.UploadFolder>(item);
                    Assert.Equal("Project", project.Name);
                    var nested = Assert.IsType<GoogleDriveTransfers.UploadFolder>(Assert.Single(project.Children));
                    Assert.Equal("Nested", nested.Name);
                    var empty = Assert.Single(nested.Children.OfType<GoogleDriveTransfers.UploadFolder>());
                    Assert.Equal("Empty", empty.Name);
                    Assert.Empty(empty.Children);
                    Assert.Equal(nestedFile, Assert.Single(nested.Children.OfType<GoogleDriveTransfers.UploadFile>()).Path);
                },
                item => Assert.Equal(standalone, Assert.IsType<GoogleDriveTransfers.UploadFile>(item).Path));

            Directory.CreateSymbolicLink(Path.Combine(child.FullName, "loop"), root.FullName);
            var error = await Assert.ThrowsAsync<GoogleDriveException>(() =>
                GoogleDriveTransfers.PlanDropUploadAsync([directory, file], CancellationToken.None));
            Assert.Contains("loop", error.Message);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task UploadValidationRejectsFoldersAndSymlinks()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(folder.FullName, "notes.txt");
            var link = Path.Combine(folder.FullName, "link");
            File.WriteAllText(file, "example");
            File.CreateSymbolicLink(link, file);
            using var regular = Gio.FileHelper.NewForPath(file);
            using var directory = Gio.FileHelper.NewForPath(folder.FullName);
            using var symlink = Gio.FileHelper.NewForPath(link);
            Assert.Equal([file], await GoogleDriveTransfers.UploadPathsAsync([regular], CancellationToken.None));
            await Assert.ThrowsAsync<GoogleDriveException>(() => GoogleDriveTransfers.UploadPathsAsync([regular, directory], CancellationToken.None));
            await Assert.ThrowsAsync<GoogleDriveException>(() => GoogleDriveTransfers.UploadPathsAsync([symlink], CancellationToken.None));
        }
        finally { folder.Delete(recursive: true); }
    }
}
