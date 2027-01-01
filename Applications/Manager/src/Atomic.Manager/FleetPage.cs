using Adw;
using Gtk;
using AlertDialog = Adw.AlertDialog;

namespace Atomic.Manager;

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
    private readonly List<FleetRow> rows = [];
    private readonly ListBox computerList = new() { SelectionMode = SelectionMode.Single };
    private readonly Box detailsHost = Box.New(Orientation.Vertical, 0);
    private readonly NavigationSplitView split = NavigationSplitView.New();
    private readonly Dictionary<FleetAction, Button> actions = [];
    private FleetRow? selectedRow;
    private readonly Label operation = new() { Xalign = 0, Hexpand = true, Ellipsize = Pango.EllipsizeMode.End };
    private readonly Label setup = Text("");
    private readonly Button reload = new() { Label = "Reload modules", TooltipText = "Reload eligible modules on this computer", Visible = false };
    private readonly Button refresh = new() { IconName = "view-refresh-symbolic", TooltipText = "Recheck status and updates for all computers" };
    private readonly Button backToList = new() { IconName = "go-previous-symbolic", TooltipText = "Back to computer list", Visible = false };
    private readonly Button manage = new() { Label = "Manage computers…" };
    private readonly MenuButton more = new() { IconName = "view-more-symbolic", TooltipText = "Restart options" };
    private readonly Button update;
    private bool localRestartPending;
    private bool localRestartRequested;
    private bool closed;

    public FleetPage(Adw.ApplicationWindow window, IFleetBackend backend, IDesktopModules desktopModules, FleetInventory inventory)
    {
        this.window = window;
        this.inventory = inventory;
        this.backend = backend;
        localModules = new(desktopModules);
        batch = new(backend);
        ManagerStyle.Install(window.GetDisplay());

        computerList.AddCssClass("navigation-sidebar");
        computerList.AddCssClass("manager-computer-list");
        computerList.OnRowSelected += (_, args) =>
        {
            var row = rows.FirstOrDefault(candidate => candidate.ListRow == args.Row);
            if (row is not null && row != selectedRow) SelectRow(row);
        };
        computerList.OnRowActivated += (_, _) => { if (selectedRow is not null) split.ShowContent = true; };
        var listScroll = new ScrolledWindow
        {
            HscrollbarPolicy = PolicyType.Never, VscrollbarPolicy = PolicyType.Automatic,
            Vexpand = true, Child = computerList,
        };
        listScroll.AddCssClass("manager-list-scroll");
        var sidebar = Box.New(Orientation.Vertical, 0);
        sidebar.AddCssClass("manager-sidebar");
        sidebar.Append(listScroll);
        setup.AddCssClass("dim-label");
        var management = Box.New(Orientation.Vertical, 8);
        management.AddCssClass("manager-sidebar-controls");
        management.Append(setup);
        management.Append(manage);
        manage.AddCssClass("flat");
        sidebar.Append(management);
        manage.OnClicked += async (_, _) => await ManageComputers();

        var detailsScroll = new ScrolledWindow
        {
            HscrollbarPolicy = PolicyType.Never, VscrollbarPolicy = PolicyType.Automatic,
            Vexpand = true, Child = new Clamp { MaximumSize = 980, Child = detailsHost },
        };
        detailsScroll.AddCssClass("manager-details-scroll");
        var detailToolbar = new ToolbarView { Content = detailsScroll, BottomBarStyle = ToolbarStyle.Flat };
        var footer = Box.New(Orientation.Horizontal, 8);
        footer.AddCssClass("manager-actions");
        operation.AddCssClass("dim-label");
        operation.AddCssClass("caption");
        footer.Append(operation);
        footer.Append(reload);
        update = ActionButton("Update", FleetAction.Update);
        update.RemoveCssClass("flat");
        update.AddCssClass("suggested-action");
        footer.Append(update);
        var restartOptions = Box.New(Orientation.Vertical, 4);
        restartOptions.Append(ActionButton("Restart…", FleetAction.Restart));
        restartOptions.Append(ActionButton("Update then restart…", FleetAction.UpdateAndRestart));
        foreach (var button in actions.Values.Where(button => button != update)) button.AddCssClass("flat");
        more.Popover = new Popover { Child = restartOptions };
        footer.Append(more);
        detailToolbar.AddBottomBar(footer);
        split.Sidebar = new NavigationPage { Title = "Fleet", Child = sidebar };
        split.Content = new NavigationPage { Title = "Computer details", Child = detailToolbar };
        split.MinSidebarWidth = 215;
        split.MaxSidebarWidth = 270;
        split.SidebarWidthFraction = 0.23;
        var header = new Adw.HeaderBar { DecorationLayout = ":minimize,close" };
        header.PackStart(backToList);
        header.PackEnd(refresh);
        var toolbar = new ToolbarView { Content = split, TopBarStyle = ToolbarStyle.Raised };
        toolbar.AddTopBar(header);
        Page = toolbar;
        var narrow = Breakpoint.New(BreakpointCondition.Parse("max-width: 720sp"));
        narrow.OnApply += (_, _) => split.Collapsed = true;
        narrow.OnUnapply += (_, _) => split.Collapsed = false;
        window.AddBreakpoint(narrow);
        backToList.OnClicked += (_, _) => split.ShowContent = false;
        split.OnNotify += (_, _) => backToList.Visible = split.Collapsed && split.ShowContent;
        Page.OnMap += (_, _) => StartPolling();
        Page.OnUnmap += (_, _) => StopPolling();
        reload.OnClicked += async (_, _) => await ReloadLocalModules();
        refresh.OnClicked += (_, _) =>
        {
            if (localRestartPending || localRestartRequested || closed) return;
            StartProbes(rows);
        };
        try { SetComputers(FleetInventory.Parse(inventory.Read())); }
        catch (Exception error) when (error is FormatException || FleetBatch.IsExpected(error))
        {
            SetComputers([]);
            setup.Label_ = $"Couldn’t load the remote computers. {error.Message}";
            setup.Visible = true;
        }
    }

    public Widget Page { get; }
    public bool Busy => rows.Any(row => row.Busy);

    public void StartProbes() => StartProbes(rows.Where(row => !row.ProbeStarted));

    public void RefreshOnShow() => StartProbes(rows);

    private void StartProbes(IEnumerable<FleetRow> targets)
    {
        if (closed) return;
        var pending = targets.Where(CanProbe).ToArray();
        foreach (var row in pending) row.BeginProbe(checkingConnection: true);
        UpdateActions();
        foreach (var row in pending) _ = Probe(row);
    }

    private static bool CanProbe(FleetRow row) => !row.Busy && !row.IsProbing;

    public void StopProbes()
    {
        closed = true;
        StopPolling();
    }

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
        if (closed || localRestartRequested || !Page.GetMapped()) return;
        var now = Environment.TickCount64;
        foreach (var row in rows.Where(row => row.CanPoll && !row.Busy && !row.Polling && row.NextPoll <= now).ToArray()) _ = Poll(row);
    }

    private async Task Poll(FleetRow row)
    {
        bool Active() => !closed && !row.Busy && !localRestartRequested && Page.GetMapped() && rows.Contains(row);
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
                        if (result.Outcome == FleetOutcome.Succeeded && !row.Polling && !row.Busy && Page.GetMapped()) _ = Poll(row);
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

    private bool CanAct(FleetRow row) => !closed && !localRestartPending && !localRestartRequested && !row.Busy && row.ProbeStarted && row.CanAct;

    private bool CanExecute(FleetRow row, FleetAction action) => CanAct(row) &&
        (action == FleetAction.Restart || !row.RestartToInstall) &&
        (!row.Computer.IsLocal || action == FleetAction.Update || !rows.Any(other => !other.Computer.IsLocal && other.Busy));

    private void UpdateActions()
    {
        var selected = selectedRow;
        foreach (var (action, button) in actions)
            button.Sensitive = selected is not null && CanExecute(selected, action);
        more.Sensitive = actions[FleetAction.Restart].Sensitive || actions[FleetAction.UpdateAndRestart].Sensitive;
        more.TooltipText = selected?.Computer.IsLocal == true && rows.Any(row => !row.Computer.IsLocal && row.Busy)
            ? "Wait for remote operations to finish before restarting this computer" : "Restart options";
        reload.Visible = !localRestartRequested && selected?.Computer.IsLocal == true && selected.IsUpToDate && !selected.IsProbing &&
            moduleState?.Pending.Any() == true;
        reload.Sensitive = selected is not null && CanAct(selected);
        foreach (var row in rows)
        {
            row.Packages?.SetUpdates(row.PendingPackages, row.RestartToInstall, row.IsProbing);
            row.Packages?.SetEnabled(row == selected && CanAct(row));
            row.RefreshSidebar();
        }
        manage.Sensitive = !Busy && !localRestartRequested;
        refresh.Sensitive = !localRestartPending && !localRestartRequested && rows.Any(CanProbe);
        UpdateOperation();
    }

    private void UpdateOperation()
    {
        operation.Label_ = localRestartRequested && selectedRow?.Computer.IsLocal == true
            ? "Restart requested for this computer." : selectedRow?.OperationText ?? "";
        operation.TooltipText = operation.Label_.Length > 0 ? operation.Label_ : null;
    }

    private void SelectRow(FleetRow row)
    {
        selectedRow = row;
        if (row.Packages is null)
        {
            row.Packages = new PackagesPanel(window, row.Computer, backend as IFleetPackageManager,
                () => StartProbes([row]), UpdateActions);
            row.Details.Append(row.Packages.Content);
        }
        while (detailsHost.GetFirstChild() is { } child) detailsHost.Remove(child);
        detailsHost.Append(row.Details);
        if (detailsHost.GetAncestor(ScrolledWindow.GetGType()) is ScrolledWindow scroll) scroll.GetVadjustment().Value = 0;
        if (computerList.GetSelectedRow() != row.ListRow) computerList.SelectRow(row.ListRow);
        split.ShowContent = true;
        UpdateActions();
    }

    private async Task ReloadLocalModules()
    {
        if (selectedRow is not { } row || !row.Computer.IsLocal || !CanAct(row) || !reload.Visible) return;
        row.RunningAction = true;
        row.Feedback = "Reloading desktop modules on this computer…";
        UpdateActions();
        try
        {
            row.Feedback = await localModules.ReloadPending() ?? "No desktop modules were reloaded.";
            moduleState = await localModules.Check();
        }
        finally
        {
            row.RunningAction = false;
            UpdateActions();
        }
    }

    private void SetComputers(FleetComputer[] computers)
    {
        var known = rows.ToDictionary(row => row.Computer);
        rows.Clear();
        foreach (var computer in computers.Prepend(FleetComputer.Local))
        {
            if (!known.TryGetValue(computer, out var row))
                row = new FleetRow(computer);
            rows.Add(row);
        }
        while (computerList.GetFirstChild() is { } child) computerList.Remove(child);
        foreach (var row in rows) computerList.Append(row.ListRow);
        setup.Label_ = "Add remote computers by hostname, SSH alias or IP address.";
        setup.Visible = computers.Length == 0;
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

    private Button ActionButton(string label, FleetAction action)
    {
        var button = new Button { Label = label };
        button.OnClicked += async (_, _) =>
        {
            more.Popover?.Popdown();
            await Execute(action, label.TrimEnd('…'));
        };
        actions.Add(action, button);
        return button;
    }

    private async Task Execute(FleetAction action, string label)
    {
        if (selectedRow is not { } target || !CanExecute(target, action)) return;
        var computer = target.Computer;
        var restarts = action is FleetAction.Restart or FleetAction.UpdateAndRestart;
        var description = action switch
        {
            FleetAction.Update => "Install available Fedora and ATOMIC RPM updates live using DNF.",
            FleetAction.Restart => "Restart this computer. Already prepared or scheduled offline updates may run at boot. Save your work first.",
            _ => "Install RPM updates live using DNF, then restart this computer only if its update succeeds, even if it was already up to date. Save your work first.",
        };
        if (action != FleetAction.Restart)
        {
            var endpoint = computer.IsLocal ? $"{computer.Host} (this computer)" : computer.Endpoint;
            description += "\n\n" + endpoint;
        }
        if (!await Confirm(label + "?", description, label, restarts) ||
            !rows.Contains(target) || !CanExecute(target, action)) return;

        var restartingLocal = computer.IsLocal && restarts;
        if (restartingLocal) localRestartPending = true;
        target.RunningAction = true;
        FleetResult? result = null;
        try
        {
            target.Queue(action);
            UpdateActions();
            result = await batch.RunOne(action, computer, text =>
            {
                target.Working(text);
                if (selectedRow == target) UpdateOperation();
            });
            target.Complete(action, result);
            if (result.Outcome == FleetOutcome.Succeeded && computer.IsLocal)
            {
                if (restarts) localRestartRequested = true;
                else
                {
                    target.Feedback = "Reloading eligible desktop modules on this computer…";
                    UpdateActions();
                    var moduleFeedback = await localModules.ReloadPending();
                    target.Feedback = moduleFeedback is null ? result.Summary : $"{result.Summary} · {moduleFeedback}";
                }
            }
        }
        finally
        {
            target.RunningAction = false;
            if (restartingLocal) localRestartPending = false;
            if (result is { Outcome: FleetOutcome.Succeeded } && !restartingLocal)
            {
                target.BeginProbe(checkingConnection: result.Status is null);
                _ = Probe(target, result.Status);
            }
            UpdateActions();
        }
    }

    public async Task RunNightly(Action<string> log)
    {
        if (closed || localRestartPending || localRestartRequested)
        {
            log("Skipped: the management computer is restarting.");
            return;
        }
        var targets = new List<FleetRow>();
        foreach (var row in rows)
        {
            if (!CanProbe(row)) { log($"{row.Computer.Endpoint}: skipped because another operation is running."); continue; }
            row.RunningAction = true;
            row.Queue(FleetAction.Update);
            targets.Add(row);
        }
        UpdateActions();
        using var remoteSlots = new SemaphoreSlim(4);
        async Task Run(FleetRow row, Func<Task<bool>> canRestart)
        {
            FleetResult? result = null;
            var computer = row.Computer;
            try
            {
                result = await batch.RunNightlyOne(computer, text =>
                {
                    row.Working(text);
                    if (selectedRow == row) UpdateOperation();
                    log($"{computer.Endpoint}: {text}");
                }, canRestart);
                var restarting = computer.IsLocal && localRestartPending && result.Outcome == FleetOutcome.Succeeded;
                if (restarting) localRestartRequested = true;
                row.Complete(restarting ? FleetAction.UpdateAndRestart : FleetAction.Update, result);
                var detail = result.Outcome == FleetOutcome.Succeeded ? null : FleetRow.ShortDetail(result.Detail);
                log($"{computer.Endpoint}: {result.Summary}{(detail is null ? "" : $" — {detail}")}");
            }
            finally
            {
                row.RunningAction = false;
                if (computer.IsLocal) localRestartPending = false;
                if (result?.Outcome == FleetOutcome.Succeeded && !localRestartRequested && Page.GetMapped()) StartProbes([row]);
                UpdateActions();
            }
        }
        async Task RunRemote(FleetRow row)
        {
            await remoteSlots.WaitAsync();
            try { await Run(row, static () => Task.FromResult(true)); }
            finally { remoteSlots.Release(); }
        }
        var remotes = Task.WhenAll(targets.Where(row => !row.Computer.IsLocal).Select(RunRemote));
        if (targets.FirstOrDefault(row => row.Computer.IsLocal) is { } local)
        {
            var localWork = Run(local, async () =>
            {
                if (!remotes.IsCompleted) local.Working("Waiting for remote work before restarting this computer…");
                await remotes;
                if (rows.Any(row => !row.Computer.IsLocal && row.Busy)) return false;
                localRestartPending = true;
                UpdateActions();
                return true;
            });
            await Task.WhenAll(remotes, localWork);
        }
        else await remotes;
    }

    private async Task ManageComputers()
    {
        if (Busy || localRestartRequested || closed) return;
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
        if (await Response(dialog) != "save" || Busy || localRestartRequested || closed) return;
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
