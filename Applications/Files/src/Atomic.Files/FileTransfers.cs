namespace Atomic.Files;

// Owned by the application, not by the window that started a transfer.
internal sealed class FileTransfers(Adw.Application application)
{
    private readonly List<Job> active = [];

    public IReadOnlyList<Job> Active => active;
    public event Action? Changed;
    public event Action<string>? Finished;

    // Start and finish on the GTK thread; only GIO file operations run on a worker.
    public async Task Run(Gio.File[] sources, Gio.File destination, bool move, Action? onSuccess = null)
    {
        var job = new Job(sources.Length, move);
        application.Hold();
        active.Add(job);
        try
        {
            Changed?.Invoke();
            string? failure = null;
            try
            {
                await Task.Run(() => job.Run(sources, destination));
                onSuccess?.Invoke();
            }
            catch (Exception error) { failure = error.Message; }

            var title = failure is not null ? (move ? "Move failed" : "Copy failed") :
                $"{(move ? "Moved" : "Copied")} {job.Count:N0} {(job.Count == 1 ? "item" : "items")}";
            if (application.ActiveWindow is not null)
                Finished?.Invoke(failure is null ? title : $"{title}: {failure}");
            else if (application.GetDbusConnection() is not null)
            {
                using var notification = Gio.Notification.New(title);
                notification.SetBody(failure ?? destination.GetParseName());
                application.SendNotification(null, notification);
            }
            else if (failure is not null)
                Console.Error.WriteLine($"{title}: {failure}");
        }
        finally
        {
            active.Remove(job);
            application.Release();
            Changed?.Invoke();
        }
    }

    public sealed record Progress(int Item, string Name, long Bytes, long Total);

    public sealed class Job(int count, bool move)
    {
        private volatile Progress progress = new(1, "", 0, 0);

        public int Count { get; } = count;
        public bool Move { get; } = move;
        public Progress Current => progress;

        public void Run(Gio.File[] sources, Gio.File destination)
        {
            for (var index = 0; index < sources.Length; index++)
            {
                var source = sources[index];
                var item = index + 1;
                progress = new(item, source.GetBasename() ?? source.GetParseName(), 0, 0);
                FileSystem.Transfer(source, destination, Move, (name, bytes, total) =>
                    progress = new(item, name, bytes, total));
            }
        }
    }
}
