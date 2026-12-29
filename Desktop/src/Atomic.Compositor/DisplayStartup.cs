namespace Atomic.Desktop.Compositor;

/// <summary>Keeps a console login alive while its screen is powered off.</summary>
internal static class DisplayStartup
{
    internal static T? WaitForOutput<T>(Func<bool, (T? Output, bool CanWait)> probe,
        Action waiting, TimeSpan retryInterval, CancellationToken cancellationToken) where T : struct
    {
        var retrying = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            var (output, canWait) = probe(retrying);
            if (output.HasValue || !canWait)
            {
                return output;
            }

            if (!retrying)
            {
                waiting();
                retrying = true;
            }

            // Re-probe even if the driver does not deliver a hotplug event.
            if (cancellationToken.WaitHandle.WaitOne(retryInterval))
            {
                break;
            }
        }

        return null;
    }
}
