using System.Diagnostics;
using Atomic.Scheduler;
using Atomic.Scheduling;
using Gtk;

var store = Store.Default();
if (args is ["--service"])
{
    await new Runner(store).Run();
    return 0;
}
if (args.Length != 0 && !(args is ["--job", var id] && SchedulerJobs.ValidId(id))) return 2;
var selected = args.Length == 2 ? args[1] : null;
Adw.Module.Initialize();
GLib.Functions.SetApplicationName("ATOMIC Scheduler");
var application = Adw.Application.New("atomic.scheduler", Gio.ApplicationFlags.NonUnique);
Adw.ApplicationWindow? window = null;
application.OnActivate += (_, _) =>
{
    if (window is null) window = new SchedulerWindow(application, store, selected).Window;
    window.Present();
};
return application.RunWithSynchronizationContext(["atomic.scheduler"]);

internal sealed class SchedulerWindow
{
    private readonly Store store;
    private readonly Box list = Box.New(Orientation.Vertical, 12);
    private readonly Label service = Text("");
    private string? selected;
    private bool refreshing;
    private uint timer;
    private string previous = "";
    internal Adw.ApplicationWindow Window { get; }

    internal SchedulerWindow(Adw.Application app, Store store, string? selected)
    {
        this.store = store;
        this.selected = selected;
        Window = Adw.ApplicationWindow.New(app);
        Window.Title = "ATOMIC Scheduler";
        Window.SetDefaultSize(770, 620);
        var header = new Adw.HeaderBar();
        var refresh = Button.NewWithLabel("Refresh");
        header.PackEnd(refresh);
        var body = Box.New(Orientation.Vertical, 10);
        body.MarginStart = body.MarginEnd = body.MarginTop = body.MarginBottom = 18;
        body.Append(service);
        body.Append(list);
        var toolbar = new Adw.ToolbarView { Content = new ScrolledWindow { Child = body, Vexpand = true } };
        toolbar.AddTopBar(header);
        Window.Content = toolbar;
        refresh.OnClicked += async (_, _) => await Refresh();
        Window.OnMap += (_, _) =>
        {
            _ = Start();
            if (timer == 0) timer = GLib.Functions.TimeoutAdd(0, 5000, () => { _ = Refresh(); return true; });
        };
        Window.OnUnmap += (_, _) => { if (timer != 0) { GLib.Source.Remove(timer); timer = 0; } };
    }

    private async Task Start()
    {
        try
        {
            await Systemctl("daemon-reload");
            await Systemctl("start", Runner.Unit);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        { service.Label_ = e.Message; }
        await Refresh();
    }

    private static async Task<bool> Systemctl(params string[] args)
    {
        var start = new ProcessStartInfo("/usr/bin/systemctl") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--user");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Could not contact systemd.");
        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    private async Task Refresh()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            var active = await Systemctl("is-active", Runner.Unit);
            var (jobs, errors) = await RegisteredJob.Discover();
            service.Label_ = (active ? "Scheduler is running. Times are local to this computer." :
                "Scheduler is not running. Jobs won't start until the user service is running.") +
                (errors.Length == 0 ? "" : "\n" + string.Join("\n", errors));
            var now = DateTimeOffset.Now;
            var entries = jobs.OrderBy(item => item.Job.Id != selected).ThenBy(item => item.Job.Name)
                .Select(item => (item, schedule: store.Get(item.Job.Id) ?? Schedule.Default(item.Job, now),
                    runs: store.History(item.Job.Id).Take(20).Select(entry => entry.Run).ToArray())).ToArray();
            var signature = string.Join('\n', entries.Select(entry => System.Text.Json.JsonSerializer.Serialize(new
            {
                entry.item.Job, entry.schedule.Enabled, entry.schedule.Time, entry.schedule.Days, entry.runs,
                Next = entry.schedule.Occurrence(now, TimeZoneInfo.Local, true), Active = active
            }, SchedulerJobs.Json)));
            if (signature == previous && list.GetFirstChild() is not null) return;
            previous = signature;
            while (list.GetFirstChild() is { } child) list.Remove(child);
            if (entries.Length == 0) list.Append(Text("No jobs yet. Save a scheduled automation in Home, or install ATOMIC Manager."));
            foreach (var (entry, schedule, runs) in entries) Add(entry, schedule, runs, active, now);
            if (selected is not null && !entries.Any(entry => entry.item.Job.Id == selected))
                list.Prepend(Text("That job isn't available. Save it in its owning app first."));
            if (selected is { } target && entries.FirstOrDefault(entry => entry.item.Job.Id == target) is { item: not null } match)
            {
                selected = null;
                Edit(match.item.Job, match.schedule);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        { service.Label_ = $"Could not load jobs: {e.Message}"; }
        finally { refreshing = false; }
    }

    private void Add(RegisteredJob entry, Schedule schedule, RunRecord[] runs, bool active, DateTimeOffset now)
    {
        var job = entry.Job;
        var card = Box.New(Orientation.Vertical, 5);
        var name = Text(job.Name);
        name.AddCssClass("title-3");
        card.Append(name);
        var next = schedule.Occurrence(now, TimeZoneInfo.Local, true);
        var days = string.Join(", ", schedule.Days.OrderBy(day => (day + 6) % 7).Select(day => ((DayOfWeek)day).ToString()[..3]));
        card.Append(Text($"{entry.Provider.Name} · {days} at {schedule.Time} · " + (!job.Available ? "Disabled in app" :
            !schedule.Enabled ? "Paused" : next is null ? "No upcoming run" : $"Next: {next.Value:ddd d MMM, h:mm tt}")));
        card.Append(Text(runs.FirstOrDefault() is { } last ? $"Last: {last.Due.ToLocalTime():d MMM, h:mm tt} · {last.Outcome} — {last.Summary}" : "No recorded runs"));
        var actions = Box.New(Orientation.Horizontal, 8);
        var edit = Button.NewWithLabel("Edit schedule…");
        edit.OnClicked += (_, _) => Edit(job, store.Get(job.Id) ?? schedule);
        actions.Append(edit);
        var run = Button.NewWithLabel("Run now…");
        run.Sensitive = active && job.Available && runs.FirstOrDefault()?.Outcome != "Running";
        run.OnClicked += (_, _) =>
        {
            var confirm = Adw.AlertDialog.New($"Run {job.Name} now?", job.Id == SchedulerJobs.Fleet ?
                "This can install updates and restart computers, including this one. Save your work first." :
                "Home will apply the saved automation actions immediately.");
            confirm.AddResponse("cancel", "Cancel");
            confirm.AddResponse("run", "Run now");
            confirm.CloseResponse = "cancel";
            confirm.OnResponse += (_, args) =>
            {
                if (args.Response != "run") return;
                try { store.Request(job.Id, DateTimeOffset.Now); run.Sensitive = false; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { service.Label_ = e.Message; }
            };
            confirm.Present(Window);
        };
        actions.Append(run);
        var history = Button.NewWithLabel("History…");
        history.Sensitive = runs.Length > 0;
        history.OnClicked += (_, _) => ShowHistory(job, store.History(job.Id).Take(20).Select(entry => entry.Run));
        actions.Append(history);
        card.Append(actions);
        list.Append(card);
        list.Append(Separator.New(Orientation.Horizontal));
    }

    private void Edit(Job job, Schedule schedule)
    {
        var dialog = Adw.AlertDialog.New($"Schedule {job.Name}", "Choose the local time and days to run this job.");
        var controls = Box.New(Orientation.Vertical, 10);
        var enabled = CheckButton.NewWithLabel("Schedule enabled");
        enabled.Active = schedule.Enabled;
        controls.Append(enabled);
        var time = TimeOnly.ParseExact(schedule.Time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var clock = Box.New(Orientation.Horizontal, 6);
        var hour = SpinButton.NewWithRange(0, 23, 1);
        var minute = SpinButton.NewWithRange(0, 59, 1);
        hour.Value = time.Hour;
        minute.Value = time.Minute;
        clock.Append(Text("Hour")); clock.Append(hour); clock.Append(Text("Minute")); clock.Append(minute);
        controls.Append(clock);
        var dayRows = new[] { Box.New(Orientation.Horizontal, 8), Box.New(Orientation.Horizontal, 8) };
        var days = Enumerable.Range(0, 7).ToDictionary(day => day, day => CheckButton.NewWithLabel(((DayOfWeek)day).ToString()[..3]));
        foreach (var (day, button) in days.OrderBy(pair => (pair.Key + 6) % 7))
        {
            button.Active = schedule.Days.Contains(day);
            dayRows[(day + 6) % 7 / 4].Append(button);
            button.OnToggled += (_, _) => dialog.SetResponseEnabled("save", days.Values.Any(check => check.Active));
        }
        foreach (var row in dayRows) controls.Append(row);
        dialog.ExtraChild = controls;
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("save", "Save schedule");
        dialog.CloseResponse = "cancel";
        dialog.SetResponseAppearance("save", Adw.ResponseAppearance.Suggested);
        dialog.OnResponse += async (_, args) =>
        {
            if (args.Response != "save") return;
            try
            {
                hour.Update(); minute.Update();
                store.Save(job.Id, new Schedule(enabled.Active, $"{hour.GetValueAsInt():D2}:{minute.GetValueAsInt():D2}",
                    [.. days.Where(pair => pair.Value.Active).Select(pair => pair.Key)], DateTimeOffset.Now));
                await Refresh();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { service.Label_ = e.Message; }
        };
        dialog.Present(Window);
    }

    private void ShowHistory(Job job, IEnumerable<RunRecord> runs)
    {
        var dialog = Adw.AlertDialog.New($"Run history · {job.Name}", "Most recent 20 recorded runs.");
        var body = Box.New(Orientation.Vertical, 10);
        foreach (var record in runs)
        {
            var text = Text($"{record.Due.ToLocalTime():ddd d MMM yyyy, h:mm tt} · {record.Outcome}\n{record.Summary}" +
                (record.Details.Length == 0 ? "" : "\n" + string.Join('\n', record.Details)));
            text.Selectable = true;
            body.Append(text);
        }
        dialog.ExtraChild = new ScrolledWindow { Child = body, MinContentHeight = 270, MinContentWidth = 320 };
        dialog.AddResponse("close", "Close");
        dialog.Present(Window);
    }

    private static Label Text(string text) => new() { Label_ = text, Xalign = 0, Wrap = true, WrapMode = Pango.WrapMode.WordChar };
}
