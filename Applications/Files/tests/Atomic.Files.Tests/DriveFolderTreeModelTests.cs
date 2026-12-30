using Atomic.Drive;
using Xunit;

namespace Atomic.Files.Tests;

[Collection("Gio native library")]
public sealed class DriveFolderTreeModelTests
{
    static DriveFolderTreeModelTests() => Gio.Module.Initialize();

    [Fact]
    public void LoadsOnlyExpandedBranchesAndShowsFoldersWithTheirDriveIds()
    {
        var requests = new List<string>();
        using var tree = new DriveFolderTreeModel((folder, _) =>
        {
            requests.Add(folder);
            return Task.FromResult<GoogleDriveEntry[]>(folder == "root"
                ? [Folder("first", "Same name"), Folder("second", "Same name"), new("file", "Not a folder.txt", "text/plain")]
                : [Folder("nested", "Nested folder")]);
        }, Assert.Fail);

        Assert.Empty(requests);
        var root = tree.Children("root");
        Assert.Empty(requests);
        tree.Load("root");
        Assert.Equal(new[] { "root" }, requests);
        Assert.Equal(new[] { "first", "second" }, Ids(root));
        tree.Load("second");
        Assert.Equal(new[] { "nested" }, Ids(tree.Children("second")));
        Assert.Equal(new[] { "root", "second" }, requests);
    }

    [Fact]
    public void RefreshPreservesExistingRowsAndDropsFoldersThatNoLongerExist()
    {
        using var tree = new DriveFolderTreeModel((_, _) =>
            Task.FromResult<GoogleDriveEntry[]>([Folder("keep", "Existing"), Folder("remove", "Removed")]), Assert.Fail);
        var root = tree.Children("root");
        tree.Load("root");
        var original = (GObject.Object)root.GetObject(0)!;
        tree.Update("root", [Folder("keep", "Existing"), Folder("new", "New folder")]);
        Assert.Equal(new[] { "keep", "new" }, Ids(root));
        Assert.Equal(original.Handle.DangerousGetHandle(), ((GObject.Object)root.GetObject(0)!).Handle.DangerousGetHandle());
        tree.Reset();
        Assert.Empty(Ids(root));
    }

    [Fact]
    public void SwitchingAccountsCancelsPendingBranchRequests()
    {
        var pending = new TaskCompletionSource<GoogleDriveEntry[]>();
        CancellationToken started = default;
        using var tree = new DriveFolderTreeModel((_, cancellation) =>
        {
            started = cancellation;
            return pending.Task;
        }, Assert.Fail);
        var previous = tree.Children("root");
        tree.Load("root");
        Assert.True(started.CanBeCanceled);
        tree.Reset();
        Assert.True(started.IsCancellationRequested);
        pending.SetResult([Folder("stale", "Old account folder")]);
        Assert.Empty(Ids(previous));
    }

    private static string[] Ids(Gio.ListModel model) => Enumerable.Range(0, (int)model.GetNItems())
        .Select(index => GoogleDriveItems.Id((Gio.FileInfo)model.GetObject((uint)index)!)).ToArray();

    private static GoogleDriveEntry Folder(string id, string name) => new(id, name, GoogleDriveEntry.FolderType);
}
