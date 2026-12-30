namespace Atomic.Drive;

// Stop accepting work for a live release switch without interrupting work
// already admitted. The owner can still stop immediately at session shutdown.
internal sealed class DriveRequestDrain
{
    private readonly object gate = new();
    private readonly TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool draining;
    private int active;

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        bool accepted;
        lock (gate)
        {
            accepted = !draining;
            if (accepted)
                active++;
        }
        if (!accepted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new DriveFailure("Google Drive is switching to the updated ATOMIC release. Try again shortly."),
                context.RequestAborted);
            return;
        }
        try { await next(context); }
        finally
        {
            lock (gate)
            {
                active--;
                FinishIfIdle();
            }
        }
    }

    public Task BeginAsync()
    {
        lock (gate)
        {
            draining = true;
            FinishIfIdle();
            return idle.Task;
        }
    }

    private void FinishIfIdle()
    {
        if (draining && active == 0)
            idle.TrySetResult();
    }
}
