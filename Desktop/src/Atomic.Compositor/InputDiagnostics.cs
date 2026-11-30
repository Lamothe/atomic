namespace Atomic.Desktop.Compositor;

/// <summary>Recent input-state and shell events for debugging, without key codes or typed text.</summary>
internal static class InputDiagnostics
{
    private const int Capacity = 24;
    private static readonly Queue<string> Events = new(Capacity);
    private static readonly object Gate = new();

    internal static void Record(string message)
    {
        lock (Gate)
        {
            if (Events.Count == Capacity)
            {
                Events.Dequeue();
            }
            Events.Enqueue($"{DateTimeOffset.Now:HH:mm:ss.fff zzz} {message.Replace('\n', ' ').Replace('\r', ' ')}");
        }
    }

    internal static string[] Snapshot()
    {
        lock (Gate)
        {
            return Events.ToArray();
        }
    }
}
