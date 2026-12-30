using Microsoft.AspNetCore.Http;
using Xunit;

namespace Atomic.Drive.Tests;

public sealed class DriveRequestDrainTests
{
    [Fact]
    public async Task RejectsNewWorkAndLetsAnExistingTransferFinish()
    {
        var drain = new DriveRequestDrain();
        var transferFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfer = drain.InvokeAsync(new DefaultHttpContext(), _ => transferFinished.Task);
        Assert.False(transfer.IsCompleted);

        var idle = drain.BeginAsync();
        Assert.False(idle.IsCompleted);
        var nextRequest = new DefaultHttpContext();
        using var response = new MemoryStream();
        nextRequest.Response.Body = response;
        await drain.InvokeAsync(nextRequest, _ => throw new InvalidOperationException("New work should not start during drain."));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, nextRequest.Response.StatusCode);
        Assert.Contains("updated ATOMIC release", System.Text.Encoding.UTF8.GetString(response.ToArray()), StringComparison.Ordinal);
        Assert.False(idle.IsCompleted);

        transferFinished.TrySetResult();
        await transfer.WaitAsync(TimeSpan.FromSeconds(5));
        await idle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(idle, drain.BeginAsync());
    }
}
