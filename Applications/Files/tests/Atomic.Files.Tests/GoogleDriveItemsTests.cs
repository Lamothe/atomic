using System.Text.Json;
using Atomic.Drive;
using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class GoogleDriveItemsTests
{
    static GoogleDriveItemsTests() => Gio.Module.Initialize();

    [Fact]
    public void DriveRowsHaveSortableMetadataButNoFilesystemIdentity()
    {
        var item = JsonSerializer.Deserialize<GoogleDriveEntry>("""
            {"id":"file-id","name":"Some report.pdf","mimeType":"application/pdf","size":"4096","modifiedTime":"2026-12-30T10:00:00Z"}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        using var row = GoogleDriveItems.ToFileInfo(item);

        Assert.Equal("file-id", GoogleDriveItems.Id(row));
        Assert.Equal("Some report.pdf", row.GetDisplayName());
        Assert.Equal("application/pdf", row.GetContentType());
        Assert.Equal(4096, FileSystem.Size(row));
        Assert.Equal((ulong)item.ModifiedTime!.Value.ToUnixTimeSeconds(), row.GetAttributeUint64("time::modified"));
        Assert.Null(row.GetAttributeObject(FileSystem.FileAttribute));
        Assert.True(GoogleDriveItems.IsDownloadable(row));
    }

    [Fact]
    public void DriveFoldersUseTheStandardHiddenFileRuleAndWorkspaceFilesAreNotDownloads()
    {
        using var folder = GoogleDriveItems.ToFileInfo(new("folder-id", ".Trash-1000", GoogleDriveEntry.FolderType));
        using var document = GoogleDriveItems.ToFileInfo(new("doc-id", "Document", "application/vnd.google-apps.document"));

        Assert.True(FileSystem.IsDirectory(folder));
        Assert.True(FileSystem.IsHidden(folder));
        Assert.False(GoogleDriveItems.IsDownloadable(folder));
        Assert.False(GoogleDriveItems.IsDownloadable(document));
    }

    [Theory]
    [InlineData("../notes.txt", ".._notes.txt")]
    [InlineData("a\nb.txt", "a_b.txt")]
    [InlineData("..", "Download")]
    [InlineData("  ", "Download")]
    public void DownloadNamesAreSafeLocalBasenames(string name, string expected) =>
        Assert.Equal(expected, GoogleDriveItems.DownloadName(name));
}
