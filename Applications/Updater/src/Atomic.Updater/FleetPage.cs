using Adw;
using Gtk;
using AlertDialog = Adw.AlertDialog;

namespace Atomic.Updater;

internal sealed class FleetPage
{
    private readonly Adw.ApplicationWindow window;
    private readonly FleetInventory inventory;
    private readonly FleetBatch batch;
    private readonly IFleetBackend backend;
    private readonly SemaphoreSlim metricSlots = new(4);
    private uint pollTimer;
    private readonly SemaphoreSlim statusSlots = new(4);
    private readonly SemaphoreSlim updateSlots = new(4);
    private readonly LocalModuleActions localModules;
    private DesktopModuleState? moduleState;
    private readonly Action<FleetComputer, IReadOnlyList<FleetPackageUpdate>?, bool, bool> openPackages;
    private readonly List<FleetRow> rows = [];
    private readonly ListBox computerList = new() { SelectionMode = SelectionMode.Single };
    private readonly Box detailsHost = Box.New(Orientation.Vertical, 0);
    private readonly Adw.NavigationSplitView split = Adw.NavigationSplitView.New();
    private readonly List<Button> actions = [];
    private readonly List<Button> detailButtons = [];
    private FleetRow? selectedRow;
    private readonly Label summary = Text("");
    private readonly Label setup = Text("");
    private readonly Button reload = new() { Label = "Reload modules", TooltipText = "Reload eligible modules on this computer", Visible = false };
    private readonly Button refresh = new() { Label = "Refresh", TooltipText = "Recheck status and updates for all computers" };
    private readonly Button packages = new() { Label = "Packages" };
    private readonly Button backToList = new() { Label = "Computers", IconName = "go-previous-symbolic", Visible = false, Halign = Align.Start };
    private readonly Button manage = new() { Label = "Manage computers…" };
    private string? feedback;
    private bool localRestartRequested;
    private bool closed;

    public FleetPage(Adw.ApplicationWindow window, IFleetBackend backend, IDesktopModules desktopModules, FleetInventory inventory,
        Action<FleetComputer, IReadOnlyList<FleetPackageUpdate>?, bool, bool> openPackages)
    {
        this.window = window;
        this.inventory = inventory;
        this.backend = backend;
        this.openPackages = openPackages;
        localModules = new(desktopModules);
        batch = new(backend);
        var tools = Box.New(Orientation.Horizontal, 8);
        tools.MarginStart = tools.MarginEnd = 14;
        tools.MarginTop = tools.MarginBottom = 8;
        var fleetTitle = new Label { Label_ = "Computers", Xalign = 0, Hexpand = true };
        fleetTitle.AddCssClass("heading");
        fleetTitle.AddCssClass("fleet-title");
        tools.Append(fleetTitle);
        tools.Append(refresh);
        tools.Append(manage);
        setup.AddCssClass("dim-label");
        setup.MarginStart = setup.MarginEnd = 14;
        setup.MarginBottom = 8;
        computerList.AddCssClass("navigation-sidebar");
        computerList.OnRowSelected += (_, args) =>
        {
            var row = rows.FirstOrDefault(candidate => candidate.ListRow == args.Row);
            if (row is not null && row != selectedRow) SelectRow(row);
        };
        var listScroll = new ScrolledWindow
        {
            HscrollbarPolicy = PolicyType.Never, VscrollbarPolicy = PolicyType.Automatic,
            Vexpand = true, Child = computerList, PropagateNaturalHeight = true,
        };
        listScroll.AddCssClass("fleet-frame");
        summary.MarginStart = summary.MarginEnd = 14;
        summary.MarginTop = summary.MarginBottom = 8;
        var sidebar = Box.New(Orientation.Vertical, 0);
        sidebar.Append(listScroll);
        sidebar.Append(summary);
        var sidebarPage = new NavigationPage { Title = "Computers", Child = sidebar };
        backToList.OnClicked += (_, _) => split.ShowContent = false;
        split.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "collapsed") backToList.Visible = split.Collapsed;
        };
        detailsHost.AddCssClass("fleet-details");
        var detailsScroll = new ScrolledWindow
        {
            HscrollbarPolicy = PolicyType.Never, VscrollbarPolicy = PolicyType.Automatic,
            Vexpand = true, Child = detailsHost,
        };
        var content = Box.New(Orientation.Vertical, 0);
        content.Append(backToList);
        content.Append(detailsScroll);
        var contentPage = new NavigationPage { Title = "Computer details", Child = content };
        split.Sidebar = sidebarPage;
        split.Content = contentPage;
        split.MinSidebarWidth = 250;
        split.MaxSidebarWidth = 340;
        split.Vexpand = true;
        split.MarginStart = split.MarginEnd = 14;
        split.MarginTop = 4;
        split.MarginBottom = 12;
        var style = CssProvider.New();
        style.LoadFromString("""
            .fleet-title { font-size: 1.25em; }
            .fleet-frame { border: 1px solid alpha(currentColor, 0.20); border-radius: 12px; background-color: var(--view-bg-color); }
            .fleet-frame list { background: transparent; }
            .fleet-details progressbar.fleet-meter > trough { min-width: 7px; min-height: 26px; }
            .fleet-details progressbar.fleet-meter > trough > progress { min-width: 7px; min-height: 0; }
            .fleet-details .fleet-disk-full progress { background-color: var(--warning-color); }
            button.fleet-package-link { padding: 0 4px; }
            """);
        StyleContext.AddProviderForDisplay(window.GetDisplay(), style, 600);
        var root = Box.New(Orientation.Vertical, 0);
        root.Append(tools);
        root.Append(setup);
        root.Append(split);
        Page = root;
        Page.OnMap += (_, _) => StartPolling();
        Page.OnUnmap += (_, _) => StopPolling();
        reload.OnClicked += async (_, _) => await ReloadLocalModules();
        refresh.OnClicked += (_, _) =>
        {
            if (Busy || localRestartRequested || closed) return;
            feedback = null;
            StartProbes(rows);
        };
        packages.OnClicked += (_, _) =>
        {
            if (selectedRow is not { } row || !packages.Sensitive || Busy || localRestartRequested) return;
            this.openPackages(row.Computer, row.PendingPackages, row.RestartToInstall, false);
        };
        AddAction("Update", FleetAction.Update);
        AddAction("Restart", FleetAction.Restart);
        AddAction("Update then restart", FleetAction.UpdateAndRestart);
        detailButtons.Add(packages);
        detailButtons.Add(reload);
        manage.OnClicked += async (_, _) => await ManageComputers();
        try { SetComputers(FleetInventory.Parse(inventory.Read())); }
        catch (Exception error) when (error is FormatException || FleetBatch.IsExpected(error))
        {
            SetComputers([]);
            setup.Label_ = $"Couldn’t load the remote computers. {error.Message}";
            setup.Visible = true;
        }
    }

    public Widget Page { get; }
    public bool Busy { get; private set; }

    public void StartProbes() => StartProbes(rows.Where(row => !row.ProbeStarted));

    private void StartProbes(IEnumerable<FleetRow> targets)
    {
        if (closed) return;
        var pending = targets.Where(row => !row.IsProbing).ToArray();
        foreach (var row in pending) row.BeginProbe(checkingConnection: true);
        UpdateActions();
        foreach (var row in pending) _ = Probe(row);
    }

    public void StopProbes()
    {
        closed = true;
        StopPolling();
    }

    public void RefreshComputer(FleetComputer computer) => StartProbes(rows.Where(row => row.Computer == computer));

    private void StartPolling()
    {
        if (closed || pollTimer != 0) return;
        PollVisibleRows();
        pollTimer = GLib.Functions.TimeoutAdd(0, 5000, () => { PollVisibleRows(); return true; });
    }

    private void StopPolling()
    {
        if (pollTimer == 0) return;
        GLib.Source.Remove(pollTimer);
        pollTimer = 0;
    }

    private void PollVisibleRows()
    {
        if (closed || Busy || localRestartRequested || !Page.GetMapped()) return;
        var now = Environment.TickCount64;
        foreach (var row in rows.Where(row => row.CanPoll && !row.Polling && row.NextPoll <= now).ToArray()) _ = Poll(row);
    }

    private async Task Poll(FleetRow row)
    {
        bool Active() => !closed && !Busy && !localRestartRequested && Page.GetMapped() && rows.Contains(row);
        row.Polling = true;
        await metricSlots.WaitAsync();
        try
        {
            if (!Active()) return;
            FleetMetrics sample;
            try { sample = await backend.ReadMetrics(row.Computer); }
            catch (Exception error) when (FleetBatch.IsExpected(error))
            {
                if (Active())
                {
                    row.MetricsUnavailable(FleetRow.ShortDetail(error.Message) ?? "Resource sample unavailable.");
                    UpdateActions();
                }
                return;
            }
            if (!Active()) return;
            row.RecordMetrics(sample);
            if (row.NeedsStatus && !row.IsProbing)
            {
                row.BeginProbe(checkingConnection: true);
                UpdateActions();
                _ = Probe(row);
            }
        }
        finally
        {
            row.Polling = false;
            metricSlots.Release();
        }
    }

    private async Task Probe(FleetRow row, FleetStatus? knownStatus = null)
    {
        bool StillEnrolled() => !closed && rows.Contains(row);
        async Task<FleetResult?> Check(FleetAction action, SemaphoreSlim slots)
        {
            await slots.WaitAsync();
            try
            {
                if (!StillEnrolled()) return null;
                var result = await batch.RunOne(action, row.Computer, static _ => { });
                if (StillEnrolled())
                {
                    if (action == FleetAction.Status)
                    {
                        row.RecordStatus(result);
                        if (result.Outcome == FleetOutcome.Succeeded && !row.Polling && !Busy && Page.GetMapped()) _ = Poll(row);
                    }
                    else row.RecordUpdates(result);
                }
                return result;
            }
            finally { slots.Release(); }
        }

        try
        {
            // A slow package repository must not delay reachability checks on other computers.
            if (knownStatus is { IsManagementNode: false } && (row.Computer.IsLocal || knownStatus.SshVerified) ||
                (await Check(FleetAction.Status, statusSlots))?.Outcome == FleetOutcome.Succeeded)
                await Check(FleetAction.CheckUpdates, updateSlots);
            if (row.Computer.IsLocal && StillEnrolled()) moduleState = await localModules.Check();
        }
        finally
        {
            row.EndProbe();
            if (StillEnrolled()) UpdateActions();
        }
    }

    public void UpdateActions()
    {
        var selected = selectedRow;
        var waitingForProbe = selected?.IsProbing == true;
        foreach (var button in actions)
            button.Sensitive = !Busy && !waitingForProbe && !localRestartRequested && selected is not null;
        reload.Visible = !localRestartRequested && selected?.Computer.IsLocal == true && selected.IsUpToDate && !selected.IsProbing &&
            moduleState?.Pending.Any() == true;
        reload.Sensitive = !Busy;
        packages.Sensitive = !Busy && !localRestartRequested && selected is not null && !waitingForProbe;
        packages.TooltipText = selected is { } current ? $"Manage packages on {current.Computer.Endpoint}" : "Select a computer to manage its packages";
        foreach (var row in rows) row.PackageNavigationEnabled = !Busy && !localRestartRequested && !row.IsProbing;
        manage.Sensitive = !Busy && !localRestartRequested;
        refresh.Sensitive = !Busy && !localRestartRequested && rows.Any(row => !row.IsProbing);
        summary.Label_ = Busy ? feedback ?? "Working…" : localRestartRequested ? "Restart requested for this computer."
            : feedback ?? (selected is { IsProbing: true } probing ? $"Checking {probing.Computer.Endpoint}…" : FleetSummary());
        summary.TooltipText = feedback;
    }

    private void SelectRow(FleetRow row)
    {
        selectedRow = row;
        while (detailsHost.GetFirstChild() is { } child) detailsHost.Remove(child);
        detailsHost.Append(row.Details);
        foreach (var button in detailButtons)
        {
            if (button.GetParent() is Box parent) parent.Remove(button);
            else if (button.GetParent() is FlowBoxChild wrapper && wrapper.GetParent() is FlowBox flowParent)
            {
                wrapper.SetChild(null);
                flowParent.Remove(wrapper);
            }
            row.Actions.Append(button);
        }
        split.ShowContent = true;
        UpdateActions();
    }

    private async Task ReloadLocalModules()
    {
        if (Busy || localRestartRequested || !reload.Visible) return;
        Busy = true;
        feedback = "Reloading desktop modules on this computer…";
        UpdateActions();
        try
        {
            feedback = await localModules.ReloadPending() ?? "No desktop modules were reloaded.";
            moduleState = await localModules.Check();
        }
        finally
        {
            Busy = false;
            UpdateActions();
        }
    }

    private string FleetSummary()
    {
        if (rows.Any(row => row.IsProbing)) return "Checking computers…";
        var summary = $"{rows.Count(row => row.IsUpToDate)} up to date  ·  {rows.Count(row => row.HasUpdates)} with updates";
        var issues = rows.Count(row => row.HasCheckIssue);
        return issues == 0 ? summary : $"{summary}  ·  {issues} not checked";
    }

    private void SetComputers(FleetComputer[] computers)
    {
        var known = rows.ToDictionary(row => row.Computer);
        rows.Clear();
        foreach (var computer in computers.Prepend(FleetComputer.Local))
        {
            if (!known.TryGetValue(computer, out var row))
                row = new FleetRow(computer, (target, pending, prepared) => openPackages(target, pending, prepared, true));
            rows.Add(row);
        }
        while (computerList.GetFirstChild() is { } child) computerList.Remove(child);
        foreach (var row in rows) computerList.Append(row.ListRow);
        setup.Label_ = "Add remote computers by hostname, SSH alias or IP address.";
        setup.Visible = computers.Length == 0;
        feedback = null;
        var selected = selectedRow is { } current && rows.Contains(current) ? current : rows.FirstOrDefault();
        if (selected is not null && selected != selectedRow) SelectRow(selected);
        else if (selected is not null) { computerList.SelectRow(selected.ListRow); UpdateActions(); }
        else
        {
            selectedRow = null;
            while (detailsHost.GetFirstChild() is { } child) detailsHost.Remove(child);
            UpdateActions();
        }
    }

    private void AddAction(string label, FleetAction action)
    {
        var button = new Button { Label = label };
        button.OnClicked += async (_, _) => await Execute(action, label);
        actions.Add(button);
        detailButtons.Add(button);
    }

    private async Task Execute(FleetAction action, string label)
    {
        if (Busy || localRestartRequested) return;
        var target = selectedRow;
        if (target is null || target.IsProbing) return;
        var computer = target.Computer;
        var local = computer.IsLocal;
        var updates = action is FleetAction.Update or FleetAction.UpdateAndRestart;
        var restarts = action is FleetAction.Restart or FleetAction.UpdateAndRestart;
        if (updates || restarts)
        {
            var description = action switch
            {
                FleetAction.Update => "Install available Fedora and ATOMIC RPM updates live using DNF.",
                FleetAction.Restart => "Restart this computer. Already prepared or scheduled offline updates may run at boot. Save your work first.",
                _ => "Install RPM updates live using DNF, then restart this computer only if its update succeeds, even if it was already up to date. Save your work first.",
            };
            var targets = local ? $"{computer.Host} (this computer)" : computer.Endpoint;
            if (!await Confirm(label + "?", description + "\n\n" + targets, label, restarts)) return;
        }
        if (Busy || localRestartRequested || closed || target.IsProbing) return;
        Busy = true;
        var completed = 0;
        var failed = 0;
        var unconfirmed = 0;
        FleetRow? updatedLocal = null;
        FleetStatus? updatedLocalStatus = null;
        string? moduleFeedback = null;
        try
        {
            target.Queue(action);
            feedback = $"{label} · 0 of 1 finished";
            UpdateActions();
            await batch.Run(action, [computer],
                (ignored, text) => target.Working(text),
                (ignoredComputer, result) =>
                {
                    target.Complete(action, result);
                    completed++;
                    if (result.Outcome == FleetOutcome.Failed) failed++;
                    if (result.Outcome == FleetOutcome.Unconfirmed) unconfirmed++;
                    if (result.Outcome == FleetOutcome.Succeeded)
                    {
                        if (computer.IsLocal && restarts) localRestartRequested = true;
                        else if (computer.IsLocal)
                        {
                            updatedLocal = target;
                            updatedLocalStatus = result.Status;
                        }
                        else
                        {
                            target.BeginProbe(checkingConnection: result.Status is null);
                            _ = Probe(target, result.Status);
                        }
                    }
                    feedback = $"{label} · {completed} of 1 finished";
                    UpdateActions();
                });
            if (updatedLocal is not null)
            {
                feedback = "Reloading eligible desktop modules on this computer…";
                UpdateActions();
                moduleFeedback = await localModules.ReloadPending();
                updatedLocal.BeginProbe(checkingConnection: updatedLocalStatus is null);
                _ = Probe(updatedLocal, updatedLocalStatus);
            }
        }
        finally
        {
            Busy = false;
            feedback = $"{label}: {completed - failed - unconfirmed} succeeded · {failed} failed · {unconfirmed} unconfirmed";
            if (moduleFeedback is not null) feedback += $" · {moduleFeedback}";
            UpdateActions();
        }
    }

    private async Task ManageComputers()
    {
        string text;
        try { text = inventory.Read(); }
        catch (Exception error) when (FleetBatch.IsExpected(error)) { text = ""; }
        var description = "Enter one hostname, SSH alias or IP address per line. To use a specific login, enter user@host. This computer is added automatically.";
        var input = new TextView { Monospace = true, TopMargin = 8, BottomMargin = 8, LeftMargin = 8, RightMargin = 8 };
        var buffer = input.Buffer ?? throw new InvalidOperationException("The inventory editor has no text buffer.");
        buffer.SetText(text, -1);
        var dialog = AlertDialog.New("Manage remote computers", description);
        dialog.ExtraChild = new ScrolledWindow { MinContentHeight = 140, Child = input };
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("save", "Save");
        dialog.SetResponseAppearance("save", ResponseAppearance.Suggested);
        dialog.CloseResponse = "cancel";
        void Validate()
        {
            buffer.GetBounds(out var start, out var end);
            text = buffer.GetText(start, end, true);
            try { _ = FleetInventory.Parse(text); dialog.Body = description; dialog.SetResponseEnabled("save", true); }
            catch (FormatException error) { dialog.Body = error.Message; dialog.SetResponseEnabled("save", false); }
        }
        buffer.OnChanged += (_, _) => Validate();
        Validate();
        if (await Response(dialog) != "save") return;
        try
        {
            inventory.Save(text);
            SetComputers(FleetInventory.Parse(text));
            StartProbes();
        }
        catch (Exception error) when (FleetBatch.IsExpected(error))
        {
            var alert = AlertDialog.New("Couldn’t save computers", error.Message);
            alert.AddResponse("close", "Close");
            alert.Present(window);
        }
    }

    private async Task<bool> Confirm(string title, string detail, string action, bool destructive)
    {
        var dialog = AlertDialog.New(title, detail);
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("run", action);
        dialog.SetResponseAppearance("run", destructive ? ResponseAppearance.Destructive : ResponseAppearance.Suggested);
        dialog.DefaultResponse = dialog.CloseResponse = "cancel";
        return await Response(dialog) == "run";
    }

    private Task<string> Response(AlertDialog dialog)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.OnResponse += (_, args) => answer.TrySetResult(args.Response);
        dialog.Present(window);
        return answer.Task;
    }

    private static Label Text(string value) => new() { Label_ = value, Xalign = 0, Wrap = true, WrapMode = Pango.WrapMode.WordChar };
}
