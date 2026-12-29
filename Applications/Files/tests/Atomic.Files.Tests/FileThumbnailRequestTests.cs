using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class FileThumbnailRequestTests
{
    static FileThumbnailRequestTests() => Gio.Module.Initialize();

    [Theory]
    [InlineData("video/mp4", "video/mp4")]
    [InlineData("video/x-matroska", "video/x-matroska")]
    [InlineData("application/mxf", "application/mxf")]
    [InlineData("image/jpeg", null)]
    public void LocalMediaCanBePreviewedWithoutACache(string contentType, string? videoMimeType)
    {
        var location = Gio.FileHelper.NewForPath("/tmp/local media");
        using var entry = Entry(location, contentType, Gio.FileType.Regular);

        var request = Assert.IsType<FileThumbnailRequest>(FileThumbnailRequest.FromEntry(entry));
        Assert.Equal(location.GetUri(), request.Location?.GetUri());
        Assert.Equal(videoMimeType, request.VideoMimeType);
        Assert.Null(request.CachedPath);
    }

    [Theory]
    [InlineData("smb://server/share/movie.mp4", "video/mp4", Gio.FileType.Regular)]
    [InlineData("file:///tmp/movie.mp4", "video/mp4", Gio.FileType.SymbolicLink)]
    [InlineData("file:///tmp/folder", "video/mp4", Gio.FileType.Directory)]
    [InlineData("file:///tmp/article.txt", "text/plain", Gio.FileType.Regular)]
    public void DoesNotGenerateThumbnailsForOtherEntries(string uri, string contentType, Gio.FileType type)
    {
        using var entry = Entry(Gio.FileHelper.NewForUri(uri), contentType, type);

        Assert.Null(FileThumbnailRequest.FromEntry(entry));
    }

    [Fact]
    public void RemoteVideoCanUseAnExistingThumbnailButCannotGenerateOne()
    {
        using var entry = Entry(Gio.FileHelper.NewForUri("smb://server/media/movie.mp4"), "video/mp4", Gio.FileType.Regular);
        const string cache = "/tmp/cached video thumbnail.png";
        entry.SetAttributeByteString("thumbnail::path", cache);
        Assert.Null(FileThumbnailRequest.FromEntry(entry));

        entry.SetAttributeBoolean("thumbnail::is-valid", true);
        var request = Assert.IsType<FileThumbnailRequest>(FileThumbnailRequest.FromEntry(entry));
        Assert.Equal(cache, request.CachedPath);
        Assert.Null(request.Location);
    }

    private static Gio.FileInfo Entry(Gio.File location, string contentType, Gio.FileType type)
    {
        var entry = FileSystem.MakeEntry(location, "Media", "video-x-generic", type);
        entry.SetContentType(contentType);
        return entry;
    }
}
