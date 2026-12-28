namespace Atomic.Files;

internal sealed class TransferPanel : IDisposable
{
    private readonly FileTransfers transfers;
    private readonly Gtk.Box rows = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
    private readonly Dictionary<FileTransfers.Job, Row> active = [];
    private uint timer;

    public TransferPanel(FileTransfers transfers)
    {
        this.transfers = transfers;
        Widgets.Margins(rows, 14, 8);
        var scroll = Widgets.Scroll(rows);
        scroll.Vexpand = false;
        scroll.PropagateNaturalHeight = true;
        scroll.MaxContentHeight = 140;
        Widget = scroll;
        transfers.Changed += UpdateJobs;
        UpdateJobs();
    }

    public Gtk.Widget Widget { get; }

    private void UpdateJobs()
    {
        foreach (var job in active.Keys.Except(transfers.Active).ToArray())
        {
            rows.Remove(active[job].Widget);
            active.Remove(job);
        }
        foreach (var job in transfers.Active)
        {
            if (active.ContainsKey(job))
                continue;
            var row = new Row(job);
            active.Add(job, row);
            rows.Append(row.Widget);
        }

        Widget.Visible = active.Count != 0;
        if (active.Count == 0)
            StopTimer();
        else if (timer == 0)
        {
            Refresh();
            // Sample the latest state instead of posting to GTK for every GIO callback.
            timer = GLib.Functions.TimeoutAdd(200, 120, () =>
            {
                Refresh();
                return true;
            });
        }
    }

    private void Refresh()
    {
        foreach (var row in active.Values)
            row.Update();
    }

    private void StopTimer()
    {
        if (timer == 0)
            return;
        GLib.Source.Remove(timer);
        timer = 0;
    }

    public void Dispose()
    {
        transfers.Changed -= UpdateJobs;
        StopTimer();
    }

    private sealed class Row
    {
        private readonly FileTransfers.Job job;
        private readonly Gtk.Label label = Widgets.EllipsizedLabel();
        private readonly Gtk.ProgressBar bar = Gtk.ProgressBar.New();
        private FileTransfers.Progress? previous;

        public Row(FileTransfers.Job job)
        {
            this.job = job;
            Widget = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
            Widget.Append(label);
            Widget.Append(bar);
            Update();
        }

        public Gtk.Box Widget { get; }

        public void Update()
        {
            var state = job.Current;
            if (state != previous)
            {
                var position = job.Count > 1 ? $" item {state.Item:N0} of {job.Count:N0}" : "";
                var name = state.Name.Length > 0 ? $" · {state.Name}" : "";
                var bytes = state.Total > 0 ? $" · {Size(state.Bytes)} of {Size(state.Total)}" :
                    state.Bytes > 0 ? $" · {Size(state.Bytes)}" : "";
                label.Label_ = $"{(job.Move ? "Moving" : "Copying")}{position}{bytes}{name}";
                label.TooltipText = label.Label_;
                if (state.Total > 0)
                    bar.Fraction = Math.Clamp((double)state.Bytes / state.Total, 0, 1);
                previous = state;
            }
            if (state.Total <= 0)
                bar.Pulse();
        }

        private static string Size(long bytes) => GLib.Functions.FormatSizeForDisplay(Math.Max(0, bytes));
    }
}
