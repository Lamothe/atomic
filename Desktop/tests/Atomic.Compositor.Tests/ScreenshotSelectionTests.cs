namespace Atomic.Desktop.Compositor.Tests;

public sealed class ScreenshotSelectionTests
{
    [Fact]
    public void RegionReplyFollowsTheSelectedBounds()
    {
        var selection = new ScreenshotSelection();
        var reply = NewReply();
        selection.BeginRequest(true, 100, 100, reply);
        var request = selection.SnapshotRequest()!.Value;
        Assert.True(request.Dim);
        selection.SetSnapshot(request.Generation, new byte[40_000], null, 400);
        selection.BeginDrag((42, 34));
        selection.EndDrag((12, 14));
        var capture = selection.TakeCapture()!.Value;
        Assert.Equal(new Rect(12, 14, 31, 21), capture.Region);
        Assert.Same(reply, capture.Reply);
        Assert.False(selection.IsSelecting);
    }

    [Fact]
    public async Task CancellationDoesNotAffectASubsequentCapture()
    {
        var selection = new ScreenshotSelection();
        var abandoned = NewReply();
        var completed = NewReply();
        selection.BeginRequest(true, 100, 100, abandoned);
        var stale = selection.SnapshotRequest()!.Value;
        Assert.Throws<InvalidOperationException>(() => selection.BeginRequest(false, 100, 100, completed));
        Assert.True(selection.CancelRequest(abandoned));
        Assert.Empty(await abandoned.Task);
        selection.BeginRequest(false, 100, 100, completed);
        Assert.False(selection.CancelRequest(abandoned));
        selection.SetSnapshot(stale.Generation, [], null, 0);
        Assert.Null(selection.TakeCapture());
        var current = selection.SnapshotRequest()!.Value;
        Assert.False(current.Dim);
        selection.SetSnapshot(current.Generation, new byte[40_000], null, 400);
        var capture = selection.TakeCapture()!.Value;
        Assert.Equal(new Rect(0, 0, 100, 100), capture.Region);
        Assert.Same(completed, capture.Reply);
    }

    private static TaskCompletionSource<byte[]> NewReply() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
