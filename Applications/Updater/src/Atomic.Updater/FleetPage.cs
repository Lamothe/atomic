using Adw;
using Gtk;
using AlertDialog = Adw.AlertDialog;

namespace Atomic.Updater;

internal sealed class FleetPage
{
    private readonly Adw.ApplicationWindow window;
    private readonly FleetInventory inventory;
    private readonly FleetBatch batch;
    private readonly SemaphoreSlim statusSlots = new(4);
    private readonly SemaphoreSlim updateSlots = new(4);
    private readonly Func<bool> canUseLocal;
    private readonly PreferencesGroup hosts = new() { Title = "Computers" };
    private readonly List<ComputerRow> rows = [];
    private readonly List<Button> actions = [];
    private readonly Label summary = Text("");
    private readonly Label setup = Text("");
    private readonly Button selectRemotes = new() { Label = "Select remotes" };
    private readonly Button manage = new() { Label = "Manage computers…" };
    private string? feedback;
    private bool localRestartRequested;
    private bool closed;

    public FleetPage(Adw.ApplicationWindow window, IFleetBackend backend, FleetInventory inventory, Func<bool> canUseLocal)
    {
        this.window = window;
        this.inventory = inventory;
        this.canUseLocal = canUseLocal;
        batch = new(backend);
        var body = Box.New(Orientation.Vertical, 12);
        body.MarginTop = body.MarginBottom = body.MarginStart = body.MarginEnd = 18;
        var tools = Box.New(Orientation.Horizontal, 8);
        tools.Append(selectRemotes);
        tools.Append(manage);
        body.Append(tools);
        setup.AddCssClass("dim-label");
        body.Append(setup);
        body.Append(hosts);
        var footer = Box.New(Orientation.Vertical, 8);
        footer.MarginTop = footer.MarginBottom = 12;
        footer.MarginStart = footer.MarginEnd = 18;
        summary.SetLines(3);
        footer.Append(summary);
        var checkActions = Box.New(Orientation.Horizontal, 8);
        AddAction(checkActions, "Check status", FleetAction.Status);
        AddAction(checkActions, "Check updates", FleetAction.CheckUpdates);
        footer.Append(checkActions);
        var changeActions = Box.New(Orientation.Horizontal, 8);
        AddAction(changeActions, "Update", FleetAction.Update);
        AddAction(changeActions, "Restart", FleetAction.Restart);
        AddAction(changeActions, "Update then restart", FleetAction.UpdateAndRestart);
        footer.Append(changeActions);
        var root = Box.New(Orientation.Vertical, 0);
        root.Append(new ScrolledWindow { HscrollbarPolicy = PolicyType.Never, Vexpand = true,
            Child = new Clamp { MaximumSize = 760, TighteningThreshold = 600, Child = body } });
        root.Append(Separator.New(Orientation.Horizontal));
        root.Append(new Clamp { MaximumSize = 760, TighteningThreshold = 600, Child = footer });
        Page = root;
        selectRemotes.OnClicked += (_, _) =>
        {
            var remotes = rows.Where(row => !row.Computer.IsLocal).ToArray();
            var select = remotes.Any(row => !row.Selected.Active);
            foreach (var row in remotes) row.Selected.Active = select;
        };
        manage.OnClicked += async (_, _) => await ManageComputers();
        try { SetComputers(FleetInventory.Parse(inventory.Read())); }
        catch (Exception error) when (error is FormatException || FleetBatch.IsExpected(error))
        {
            SetComputers([]);
            setup.Label_ = $"Couldn’t load the remote computers. {error.Message}";
        }
    }

    public Widget Page { get; }
    public bool HasRemotes => rows.Any(row => !row.Computer.IsLocal);
    public bool Busy { get; private set; }
    public bool HoldsLocal { get; private set; }
    public bool LocalRestartRequested => localRestartRequested;
    public event Action? StateChanged;
    public event Action? LocalUpdatesAttempted;

    public void StartProbes()
    {
        if (closed) return;
        var pending = rows.Where(row => !row.ProbeStarted).ToArray();
        foreach (var row in pending) row.BeginProbe();
        UpdateActions();
        foreach (var row in pending) _ = Probe(row);
    }

    public void StopProbes() => closed = true;

    private async Task Probe(ComputerRow row)
    {
        bool StillEnrolled() => !closed && rows.Contains(row);
        async Task<FleetResult?> Check(FleetAction action, SemaphoreSlim slots)
        {
            await slots.WaitAsync();
            try
            {
                if (!StillEnrolled()) return null;
                row.Pending(action);
                var result = await batch.RunOne(action, row.Computer, row.Working);
                if (StillEnrolled()) row.Complete(result);
                return result;
            }
            finally { slots.Release(); }
        }

        try
        {
            // A slow package repository must not delay reachability checks on other computers.
            var status = await Check(FleetAction.Status, statusSlots);
            if (status?.Outcome == FleetOutcome.Succeeded)
                await Check(FleetAction.CheckUpdates, updateSlots);
        }
        finally
        {
            row.EndProbe();
            if (StillEnrolled()) UpdateActions();
        }
    }

    public void UpdateActions()
    {
        var selected = rows.Where(row => row.Selected.Active).ToArray();
        var local = selected.Any(row => row.Computer.IsLocal);
        var waitingForLocal = local && !canUseLocal();
        var waitingForProbe = selected.Any(row => row.IsProbing);
        foreach (var button in actions)
            button.Sensitive = !Busy && !waitingForLocal && !waitingForProbe && !localRestartRequested && selected.Length > 0;
        foreach (var row in rows) row.Selected.Sensitive = !Busy && !localRestartRequested;
        var remotes = rows.Where(row => !row.Computer.IsLocal).ToArray();
        selectRemotes.Sensitive = !Busy && !localRestartRequested && remotes.Length > 0;
        selectRemotes.Label = remotes.Length > 0 && remotes.All(row => row.Selected.Active) ? "Clear remotes" : "Select remotes";
        manage.Sensitive = !Busy && !localRestartRequested;
        summary.Label_ = Busy ? feedback ?? "Working…" : localRestartRequested ? "Restart requested for this computer."
            : waitingForLocal ? "This computer is busy on the This Computer tab. Wait or deselect it."
            : waitingForProbe ? "Checking the selected computers. Wait or deselect computers still being checked."
            : feedback ?? (selected.Length == 0 ? (rows.Any(row => row.IsProbing) ? "Checking computers…" : "Select computers to run an action.") :
                $"{selected.Length} selected{(local ? " · includes this computer" : " · this computer excluded")}");
    }

    private void SetComputers(FleetComputer[] computers)
    {
        var known = rows.ToDictionary(row => row.Computer);
        foreach (var row in rows) hosts.Remove(row.Widget);
        rows.Clear();
        foreach (var computer in computers.Prepend(FleetComputer.Local))
        {
            if (!known.TryGetValue(computer, out var row))
            {
                row = new ComputerRow(computer);
                row.Selected.OnToggled += (_, _) => { feedback = null; UpdateActions(); };
            }
            rows.Add(row);
            hosts.Add(row.Widget);
        }
        setup.Label_ = computers.Length == 0
            ? "Add remote computers by hostname, SSH alias or IP address."
            : "Select a computer to act on it, or select several for a batch. Expand a row to see its details.";
        feedback = null;
        UpdateActions();
    }

    private void AddAction(Box box, string label, FleetAction action)
    {
        var button = new Button { Label = label };
        button.OnClicked += async (_, _) => await Execute(action, label);
        box.Append(button);
        actions.Add(button);
    }

    private async Task Execute(FleetAction action, string label)
    {
        if (Busy || localRestartRequested) return;
        var selected = rows.Where(row => row.Selected.Active).ToDictionary(row => row.Computer);
        var local = selected.Keys.Any(computer => computer.IsLocal);
        if (selected.Count == 0 || selected.Values.Any(row => row.IsProbing) || local && !canUseLocal()) return;
        var updates = action is FleetAction.Update or FleetAction.UpdateAndRestart;
        var restarts = action is FleetAction.Restart or FleetAction.UpdateAndRestart;
        if (updates || restarts)
        {
            var description = action switch
            {
                FleetAction.Update => "Install available Fedora and ATOMIC RPM updates live using DNF.",
                FleetAction.Restart => "Restart the selected computers. Any already scheduled offline updates may run at boot. Save your work first.",
                _ => "Install RPM updates live using DNF, then restart each computer only if its update succeeds, even if it was already up to date. Save your work first.",
            };
            if (local) description += " This computer is included and will go last.";
            var targets = string.Join('\n', selected.Keys.OrderBy(computer => computer.IsLocal)
                .Select(computer => computer.IsLocal ? $"{computer.Host} (this computer)" : computer.Endpoint));
            if (!await Confirm(label + "?", description + "\n\n" + targets, label, restarts)) return;
        }
        if (Busy || local && !canUseLocal()) return;
        Busy = true;
        HoldsLocal = local;
        var completed = 0;
        var failed = 0;
        var unconfirmed = 0;
        try
        {
            foreach (var row in selected.Values) row.Pending(action);
            feedback = $"{label} · 0 of {selected.Count} finished";
            UpdateActions();
            StateChanged?.Invoke();
            await batch.Run(action, selected.Keys.ToArray(),
                (computer, text) => selected[computer].Working(text),
                (computer, result) =>
                {
                    selected[computer].Complete(result);
                    completed++;
                    if (result.Outcome == FleetOutcome.Failed) failed++;
                    if (result.Outcome == FleetOutcome.Unconfirmed) unconfirmed++;
                    if (computer.IsLocal && restarts && result.Outcome == FleetOutcome.Succeeded) localRestartRequested = true;
                    feedback = $"{label} · {completed} of {selected.Count} finished";
                    UpdateActions();
                });
        }
        finally
        {
            Busy = HoldsLocal = false;
            feedback = $"{label}: {completed - failed - unconfirmed} succeeded · {failed} failed · {unconfirmed} unconfirmed";
            if (local && updates && !localRestartRequested) LocalUpdatesAttempted?.Invoke();
            UpdateActions();
            StateChanged?.Invoke();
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

    private sealed class ComputerRow
    {
        private readonly Label status = Text("Waiting for a status check…");
        private readonly Label action = Text("");
        private readonly Label updateCheck = Text("");
        private FleetStatus? lastStatus;
        private string? actionSummary = "Not checked";
        private string? updateSummary;
        private FleetAction currentAction;
        private string? cssClass;

        public ComputerRow(FleetComputer computer)
        {
            Computer = computer;
            Widget = new() { Title = computer.IsLocal ? $"{computer.Host} (this computer)" : computer.Endpoint,
                UseMarkup = false, SubtitleLines = 2 };
            Selected = new CheckButton { Valign = Align.Center, TooltipText = $"Select {computer.Endpoint}" };
            Widget.AddPrefix(Selected);
            var details = Box.New(Orientation.Vertical, 12);
            details.MarginStart = details.MarginEnd = details.MarginTop = details.MarginBottom = 12;
            status.Selectable = action.Selectable = updateCheck.Selectable = true;
            action.Visible = updateCheck.Visible = false;
            details.Append(status);
            details.Append(updateCheck);
            details.Append(action);
            Widget.AddRow(new ListBoxRow { Child = details, Selectable = false, Activatable = false });
            RenderSubtitle();
        }

        public FleetComputer Computer { get; }
        public ExpanderRow Widget { get; }
        public CheckButton Selected { get; }
        public bool ProbeStarted { get; private set; }
        public bool IsProbing { get; private set; }

        public void BeginProbe()
        {
            ProbeStarted = IsProbing = true;
            Working("Queued for status check…");
        }

        public void EndProbe() => IsProbing = false;

        public void Pending(FleetAction nextAction)
        {
            currentAction = nextAction;
            if (nextAction is FleetAction.CheckUpdates or FleetAction.Update or FleetAction.UpdateAndRestart)
            {
                updateCheck.Visible = false;
                updateSummary = null;
            }
            Working("Queued…");
        }

        public void Working(string message)
        {
            actionSummary = message;
            SetColour(null);
            action.Label_ = message;
            action.Visible = true;
            RenderSubtitle();
        }

        public void Complete(FleetResult result)
        {
            actionSummary = result.Summary;
            SetColour(result.Outcome switch { FleetOutcome.Failed => "error", FleetOutcome.Unconfirmed => "warning", _ => null });
            if (result.Status is { } report)
            {
                lastStatus = report;
                status.Label_ = FormatStatus(report, Computer.IsLocal);
            }
            var detail = result.Detail.Length > 0 ? $"{result.Summary}\n{result.Detail}" : result.Summary;
            if (currentAction == FleetAction.CheckUpdates)
            {
                actionSummary = null;
                updateSummary = result.Summary;
                updateCheck.Label_ = detail;
                updateCheck.Visible = true;
                action.Visible = false;
            }
            else
            {
                action.Label_ = detail;
                action.Visible = true;
            }
            RenderSubtitle();
        }

        private void SetColour(string? colour)
        {
            if (cssClass is not null) Widget.RemoveCssClass(cssClass);
            cssClass = colour;
            if (colour is not null) Widget.AddCssClass(colour);
        }

        private void RenderSubtitle()
        {
            var words = new[] { actionSummary, updateSummary, lastStatus?.Network, lastStatus?.Addresses.FirstOrDefault(), lastStatus?.OperatingSystem,
                lastStatus?.AtomicVersion is { } version ? $"ATOMIC {(version == "Not installed" ? "not installed" : version)}" : null };
            Widget.Subtitle = string.Join(" · ", words.OfType<string>());
        }

        private static string FormatStatus(FleetStatus report, bool local)
        {
            static string Sudo(bool? ok) => ok switch { true => "Verified", false => "Not available", null => "Not checked" };
            static string Size(long kib) => kib >= 1024 * 1024 ? $"{kib / (1024d * 1024):0.0} GiB" : $"{kib / 1024d:0.0} MiB";
            var lines = new List<string>
            {
                $"Network: {report.Network}",
                $"IP: {(report.Addresses.Length > 0 ? string.Join(", ", report.Addresses) : "Unavailable")}",
                $"Passwordless SSH: {(local ? "Not needed for this computer" : report.SshVerified ? "Verified" : "Not verified")}",
                $"Passwordless sudo (DNF): {Sudo(report.SudoUpdate)}",
                $"Passwordless sudo (restart): {Sudo(report.SudoRestart)}{(local ? " · local restart uses desktop authorisation" : "")}",
                $"OS: {report.OperatingSystem ?? "Unavailable"}",
                $"ATOMIC Desktop: {report.AtomicVersion ?? "Unavailable"}",
                $"Memory: {(report.Memory is { } memory ? $"{Size(memory.TotalKiB - memory.AvailableKiB)} used of {Size(memory.TotalKiB)} ({Size(memory.AvailableKiB)} available)" : "Unavailable")}",
            };
            if (report.Disks is { Length: > 0 } disks)
                lines.AddRange(disks.Select(disk => $"Disk {disk.Path}: {Size(disk.AvailableKiB)} free of {Size(disk.TotalKiB)} ({disk.UsedPercent} used)"));
            else lines.Add("Disk space: Unavailable");
            if (report.Detail.Length > 0) lines.Add("\n" + report.Detail);
            return string.Join('\n', lines);
        }
    }
}
