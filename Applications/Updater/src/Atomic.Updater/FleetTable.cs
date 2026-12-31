using System.Globalization;
using Gtk;

namespace Atomic.Updater;

internal sealed class FleetTable
{
    internal const int HeaderHeight = 34;
    private const int SelectionWidth = 44;
    private readonly CheckButton selectAll = new() { TooltipText = "Select all computers (including this computer)" };
    private bool syncingHeader;
    private readonly StringList items = StringList.New([]);
    private IReadOnlyDictionary<string, FleetRow> rows = new Dictionary<string, FleetRow>();

    public FleetTable()
    {
        View = ColumnView.New(NoSelection.New(items));
        View.ShowRowSeparators = true;
        View.ShowColumnSeparators = true;
        AddColumn("", SelectionWidth, row => row.Selected);
        selectAll.OnToggled += (_, _) =>
        {
            if (!syncingHeader) SelectionRequested?.Invoke(selectAll.Active);
        };
        AddColumn("Computer", 150, row => row.Name, expand: true);
        AddColumn("Updates", 208, row => row.Updates);
        AddColumn("Connection", 106, row => row.Connection);
        AddColumn("OS", 84, row => row.OperatingSystem);
        AddColumn("Access", 101, row => row.Access);
        AddColumn("CPU", 81, row => row.Cpu);
        AddColumn("GPU", 93, row => row.Gpu);
        AddColumn("Memory", 90, row => row.Memory);
        AddColumn("Disk", 104, row => row.Disk);
    }

    public ColumnView View { get; }

    public event Action<bool>? SelectionRequested;

    public Widget PlaceSelectionHeader(ScrolledWindow scroll)
    {
        // ColumnView only accepts text and menus in column headers. Overlay the
        // checkbox over the fixed-width, untitled column without altering GTK internals.
        var overlay = new Overlay { Child = scroll };
        var corner = new Fixed { Halign = Align.Start, Valign = Align.Start, Overflow = Overflow.Hidden,
            WidthRequest = SelectionWidth, HeightRequest = HeaderHeight };
        corner.Put(selectAll, 0, 0);
        overlay.AddOverlay(corner);
        overlay.SetClipOverlay(corner, true);
        var horizontal = scroll.GetHadjustment();
        void AlignHeader()
        {
            // Do not leave an invisible keyboard target when its column is scrolled away.
            corner.Visible = horizontal.Value < SelectionWidth;
            if (!corner.Visible) return;
            corner.WidthRequest = SelectionWidth - (int)horizontal.Value;
            selectAll.Measure(Orientation.Horizontal, -1, out _, out var width, out _, out _);
            selectAll.Measure(Orientation.Vertical, width, out _, out var height, out _, out _);
            corner.Move(selectAll, 1 + (SelectionWidth - width) / 2d - horizontal.Value, (HeaderHeight - height) / 2d);
        }
        horizontal.OnValueChanged += (_, _) => AlignHeader();
        overlay.OnMap += (_, _) => AlignHeader();
        return overlay;
    }

    public void SetHeaderSelection(int selected, int total, bool enabled)
    {
        syncingHeader = true;
        try
        {
            var allSelected = total > 0 && selected == total;
            selectAll.Active = allSelected;
            selectAll.Inconsistent = selected > 0 && !allSelected;
            selectAll.Sensitive = enabled && total > 0;
            selectAll.TooltipText = allSelected ? "Clear selection" : "Select all computers (including this computer)";
        }
        finally { syncingHeader = false; }
    }

    public void SetRows(IReadOnlyList<FleetRow> computers)
    {
        rows = computers.ToDictionary(row => row.Computer.Endpoint, StringComparer.Ordinal);
        items.Splice(0, items.GetNItems(), computers.Select(row => row.Computer.Endpoint).ToArray());
    }

    private void AddColumn(string title, int width, Func<FleetRow, Widget> cell, bool expand = false)
    {
        var factory = SignalListItemFactory.New();
        factory.OnSetup += (_, args) =>
        {
            var item = (ListItem)args.Object;
            item.Activatable = false;
            item.Child = Box.New(Orientation.Horizontal, 0);
        };
        factory.OnBind += (_, args) =>
        {
            if (args.Object is not ListItem { Child: Box holder, Item: StringObject key } ||
                !rows.TryGetValue(key.GetString(), out var row)) return;
            holder.Append(cell(row));
        };
        factory.OnUnbind += (_, args) =>
        {
            if (args.Object is ListItem { Child: Box holder } && holder.GetFirstChild() is { } child)
                holder.Remove(child);
        };
        var column = ColumnViewColumn.New(title, factory);
        column.FixedWidth = width;
        column.Expand = expand;
        column.Resizable = width >= 91;
        View.AppendColumn(column);
    }
}

internal sealed class FleetRow
{
    private readonly Label caption = Cell("");
    private readonly Label address = Cell("");
    private readonly CellStatus updates = new();
    private readonly CellStatus connection = new();
    private readonly CellStatus access = new();
    private readonly Button packageLink = new() { Valign = Align.Center, Hexpand = true, Visible = false };
    private readonly CellStatus packageSummary = new();
    private readonly Meter cpu = new();
    private readonly Meter gpu = new();
    private readonly Meter memory = new();
    private readonly Meter disk = new();
    private FleetStatus? snapshot;
    private FleetMetrics? lastSample;
    private bool telemetryInterrupted;
    private FleetResult? updateResult;
    private FleetResult? lastAction;
    private string? progress;
    private bool changingUpdates;

    public FleetRow(FleetComputer computer, Action<FleetComputer, IReadOnlyList<FleetPackageUpdate>, bool> openPackages)
    {
        Computer = computer;
        Selected = new CheckButton { Halign = Align.Center, Valign = Align.Center, Hexpand = true, TooltipText = $"Select {computer.Endpoint}" };
        var hostname = Cell(computer.Endpoint);
        hostname.AddCssClass("heading");
        var name = Box.New(Orientation.Vertical, 1);
        name.Hexpand = true;
        name.Valign = Align.Center;
        name.MarginTop = name.MarginBottom = 5;
        name.Append(hostname);
        name.Append(address);
        address.Visible = false;
        name.Append(caption);
        caption.AddCssClass("caption");
        caption.AddCssClass("dim-label");
        address.AddCssClass("caption");
        address.AddCssClass("dim-label");
        Name = name;
        var software = Box.New(Orientation.Horizontal, 0);
        software.Hexpand = true;
        software.Valign = Align.Center;
        software.MarginTop = software.MarginBottom = 4;
        var linkContent = Box.New(Orientation.Horizontal, 4);
        linkContent.Append(packageSummary.Widget);
        linkContent.Append(new Image { IconName = "go-next-symbolic", PixelSize = 12 });
        packageLink.Child = linkContent;
        packageLink.AddCssClass("flat");
        packageLink.AddCssClass("fleet-package-link");
        packageLink.OnClicked += (_, _) =>
        {
            if (updateResult is { PendingPackages.Length: > 0 } result)
                openPackages(Computer, result.PendingPackages, result.RestartToInstall);
        };
        software.Append(updates.Widget);
        software.Append(packageLink);
        Updates = software;
        access.Show("—", "dim-label");
        ApplyCaption();
        ShowUpdateStatus("Not checked", "dim-label");
        connection.Show(computer.IsLocal ? "Local" : "Not checked", "dim-label");
    }

    public FleetComputer Computer { get; }
    public CheckButton Selected { get; }
    public Widget Name { get; }
    public Widget Updates { get; }
    public Widget Connection => connection.Widget;
    public Label OperatingSystem { get; } = Cell("—");
    public Widget Access => access.Widget;
    public Widget Cpu => cpu.Widget;
    public Widget Gpu => gpu.Widget;
    public Widget Memory => memory.Widget;
    public Widget Disk => disk.Widget;
    public FleetPackageUpdate[]? PendingPackages => updateResult?.PendingPackages;
    public bool RestartToInstall => updateResult?.RestartToInstall == true;
    public bool PackageNavigationEnabled { set => packageLink.Sensitive = value; }
    public bool CanPoll { get; private set; }
    public bool Polling { get; set; }
    public long NextPoll { get; private set; }
    public bool NeedsStatus => !Computer.IsLocal && (telemetryInterrupted || snapshot is not { SshVerified: true });
    public bool ProbeStarted { get; private set; }
    public bool IsProbing { get; private set; }
    public bool IsUpToDate => updateResult is { PendingPackages.Length: 0, RestartToInstall: false };
    public bool HasUpdates => updateResult is { PendingPackages.Length: > 0 } or { RestartToInstall: true };
    public bool HasCheckIssue => !IsProbing && !IsUpToDate && !HasUpdates;

    public void BeginProbe(bool checkingConnection)
    {
        ProbeStarted = IsProbing = true;
        updateResult = null;
        ShowUpdateStatus("Checking…", "dim-label");
        if (checkingConnection && !Computer.IsLocal) connection.Show("Connecting…", "dim-label");
    }

    public void EndProbe() => IsProbing = false;

    public void RecordStatus(FleetResult result)
    {
        SetSnapshot(result.Status);
        if (result.Status is null && result.Detail.Length > 0) connection.Widget.TooltipText = ShortDetail(result.Detail);
        if (result.Outcome != FleetOutcome.Succeeded)
            ShowUpdateStatus("Not checked", "dim-label");
    }

    public void RecordUpdates(FleetResult result)
    {
        updateResult = result;
        if (result.PendingPackages is { Length: > 0 } pending)
        {
            var atomic = pending.Count(package => package.IsAtomic);
            var label = result.RestartToInstall ? "Restart to install" : FleetPackages.CountLabel(pending.Length);
            if (!result.RestartToInstall && atomic > 0) label += $" · {atomic} ATOMIC";
            packageSummary.Show(label, "warning", "software-update-available-symbolic");
            packageLink.TooltipText = $"View {FleetPackages.CountLabel(pending.Length)} for {Computer.Endpoint}";
            updates.Widget.Visible = false;
            packageLink.Visible = true;
        }
        else if (result.RestartToInstall)
        {
            ShowUpdateStatus("Restart to install", "warning", "software-update-available-symbolic");
            updates.Widget.TooltipText = result.Detail;
        }
        else if (IsUpToDate) ShowUpdateStatus("Up to date", "success", "object-select-symbolic");
        else
        {
            ShowUpdateStatus("Check failed", "error", "dialog-warning-symbolic");
            updates.Widget.TooltipText = ShortDetail(result.Detail) ?? result.Summary;
        }
    }

    private void ShowUpdateStatus(string text, string colour, string? glyph = null)
    {
        packageLink.Visible = false;
        updates.Widget.Visible = true;
        updates.Show(text, colour, glyph);
    }

    public void Queue(FleetAction action)
    {
        lastAction = null;
        changingUpdates = action is FleetAction.Update or FleetAction.UpdateAndRestart;
        if (changingUpdates)
        {
            updateResult = null;
            ShowUpdateStatus("Queued", "dim-label");
        }
        progress = "Queued…";
        ApplyCaption();
    }

    public void Working(string message)
    {
        progress = message;
        if (changingUpdates) ShowUpdateStatus("In progress", "dim-label");
        ApplyCaption();
    }

    public void Complete(FleetAction action, FleetResult result)
    {
        progress = null;
        changingUpdates = false;
        lastAction = result;
        if (result.Status is { } status) SetSnapshot(status);
        if (action is FleetAction.Update or FleetAction.UpdateAndRestart)
        {
            if (result.Outcome == FleetOutcome.Succeeded) ShowUpdateStatus("Not checked", "dim-label");
            else ShowUpdateStatus("Status unknown", "warning", "dialog-warning-symbolic");
        }
        if (action is (FleetAction.Restart or FleetAction.UpdateAndRestart) && result.Outcome == FleetOutcome.Unconfirmed)
            connection.Show("Not confirmed", "warning", "dialog-warning-symbolic");
        if (Computer.IsLocal && action is (FleetAction.Restart or FleetAction.UpdateAndRestart) && result.Outcome == FleetOutcome.Succeeded)
            connection.Show("Restarting…", "dim-label");
        ApplyCaption();
    }

    private void ApplyCaption()
    {
        var text = progress ?? (lastAction is { Outcome: not FleetOutcome.Succeeded } action ? action.Summary
            : Computer.IsLocal ? "This computer" : "");
        Apply(caption, text);
        if (lastAction is { Outcome: not FleetOutcome.Succeeded } failed)
            caption.TooltipText = ShortDetail(failed.Detail) ?? failed.Summary;
        caption.Visible = text.Length > 0;
    }

    private void SetSnapshot(FleetStatus? report)
    {
        snapshot = report;
        CanPoll = report?.IsManagementNode != true;
        telemetryInterrupted = false;
        var (text, tone) = report switch
        {
            { IsManagementNode: true } => ("Local alias", "warning"),
            not null when Computer.IsLocal => ("Local", "dim-label"),
            { SshVerified: true } => ("Online", "success"),
            { Network: "SSH reachable" or "SSH port refused the connection" } => ("SSH failed", "error"),
            _ => ("Unreachable", "error"),
        };
        connection.Show(text, tone);
        if (report is not null) connection.Widget.TooltipText = ShortDetail(report.Detail) ?? report.Network;
        if (report is { Addresses.Length: > 0 })
        {
            address.Label_ = report.Addresses[0];
            address.TooltipText = string.Join("\n", report.Addresses);
            address.Visible = true;
        }
        else address.Visible = false;
        var os = report?.OperatingSystem?.Split(" (", 2, StringSplitOptions.None)[0];
        Apply(OperatingSystem, os?.Replace("Fedora Linux ", "Fedora ", StringComparison.Ordinal) ?? "—");
        OperatingSystem.TooltipText = report?.OperatingSystem ?? "OS version unavailable";
        var warnings = new List<string>();
        var sudoMissing = false;
        if (report is not null && (Computer.IsLocal || report.SshVerified))
        {
            AddWarning(report.SudoUpdate, "DNF");
            if (!Computer.IsLocal) AddWarning(report.SudoRestart, "restart");
        }
        access.Show(warnings.Count > 0 ? (sudoMissing ? "Sudo missing" : "Unverified") : "—", warnings.Count > 0 ? "warning" : "dim-label");
        void AddWarning(bool? verified, string operation)
        {
            if (verified == true) return;
            sudoMissing |= verified == false;
            warnings.Add($"Passwordless sudo for {operation} {(verified == false ? "is unavailable" : "was not verified")}.");
        }
        access.Widget.TooltipText = warnings.Count > 0 ? string.Join('\n', warnings) : null;
        SetResources(report?.Disks ?? [], report?.Memory);
    }

    public void RecordMetrics(FleetMetrics sample)
    {
        NextPoll = 0;
        if (!Computer.IsLocal && lastSample is { } previousBoot && previousBoot.BootId != sample.BootId)
            telemetryInterrupted = true;
        var usage = sample.Cpu is { } current && lastSample is { Cpu: { } previous } last && last.BootId == sample.BootId
            ? current.UsageSince(previous) : null;
        cpu.Show(usage, "CPU busy since the previous sample", sample.Cpu is not null && usage is null ? "Sampling…" : null);
        lastSample = sample;
        var busiest = (sample.Gpus.Length > 0 ? sample.Gpus.Max(g => g.Percent) : null);
        var gpuInfo = sample.Gpus.Length > 0 ? string.Join('\n', sample.Gpus.Select(device =>
            $"{device.Name}: {(device.Percent is { } percent ? $"{percent}%" : "unavailable")}")) : "The GPU driver did not report utilisation.";
        gpu.Show(busiest / 100d, sample.Gpus.Length > 1 && busiest is not null ? $"Busiest reporting GPU\n{gpuInfo}" : gpuInfo);
        SetResources(sample.Disks, sample.Memory);
    }

    public void MetricsUnavailable(string reason)
    {
        NextPoll = Environment.TickCount64 + 15_000;
        lastSample = null;
        cpu.Show(null, reason);
        gpu.Show(null, reason);
        memory.Show(null, reason);
        disk.Show(null, reason);
        if (!Computer.IsLocal && snapshot?.SshVerified == true && !IsProbing)
        {
            telemetryInterrupted = true;
            updateResult = null;
            connection.Show("Not responding", "error");
            connection.Widget.TooltipText = reason;
            ShowUpdateStatus("Not checked", "dim-label");
        }
    }

    private void SetResources(FleetDisk[] disks, FleetMemory? usage)
    {
        if (usage is { } ram)
            memory.Show((ram.TotalKiB - ram.AvailableKiB) / (double)ram.TotalKiB,
                $"{Size(ram.TotalKiB - ram.AvailableKiB)} used of {Size(ram.TotalKiB)}; {Size(ram.AvailableKiB)} available");
        else memory.Show(null, "Memory usage unavailable");
        var volumes = disks.Select(volume => (Volume: volume, Percent: int.TryParse(volume.UsedPercent.TrimEnd('%'),
            CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : (int?)null)).Where(entry => entry.Percent.HasValue).ToArray();
        if (volumes.Length > 0 && volumes.MaxBy(entry => entry.Percent) is { Percent: { } percent })
            disk.Show(Math.Clamp(percent / 100d, 0, 1), string.Join('\n', volumes.Select(entry =>
                $"{entry.Volume.Path}: {entry.Percent}% used · {Size(entry.Volume.AvailableKiB)} free of {Size(entry.Volume.TotalKiB)}")),
                $"{percent}%", warn: true);
        else disk.Show(null, "Disk usage unavailable");
    }

    internal static string? ShortDetail(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        detail = detail.Trim();
        return detail.Length <= 380 ? detail : "…" + detail[^380..];
    }

    private static string Size(long kib) => kib >= 1024 * 1024 ? $"{kib / (1024d * 1024):0.0} GiB" : $"{kib / 1024d:0.0} MiB";
    private static Label Cell(string text) => new() { Label_ = text, Xalign = 0, Hexpand = true,
        Valign = Align.Center, Ellipsize = Pango.EllipsizeMode.End, TooltipText = text };

    private static void Apply(Label label, string text) => label.Label_ = label.TooltipText = text;

    private sealed class Meter
    {
        private readonly Label text = Cell("—");
        private readonly ProgressBar bar = new() { Inverted = true, Valign = Align.Center, Visible = false };

        public Meter()
        {
            bar.SetOrientation(Orientation.Vertical);
            bar.AddCssClass("fleet-meter");
            Widget = Box.New(Orientation.Horizontal, 7);
            Widget.Hexpand = true;
            Widget.Valign = Align.Center;
            Widget.Append(bar);
            Widget.Append(text);
        }

        public Box Widget { get; }

        public void Show(double? fraction, string tooltip, string? label = null, bool warn = false)
        {
            text.Label_ = label ?? (fraction is { } used ? $"{used * 100:0}%" : "—");
            Widget.TooltipText = tooltip;
            bar.Visible = fraction.HasValue;
            bar.Fraction = fraction ?? 0;
            if (warn && fraction >= 0.9) bar.AddCssClass("fleet-disk-full");
            else bar.RemoveCssClass("fleet-disk-full");
        }
    }

    private sealed class CellStatus
    {
        private readonly Image icon = new() { PixelSize = 16, Visible = false };
        private readonly Label label = Cell("");
        private string? cssClass;

        public CellStatus()
        {
            Widget = Box.New(Orientation.Horizontal, 6);
            Widget.Hexpand = true;
            Widget.Valign = Align.Center;
            Widget.Append(icon);
            Widget.Append(label);
        }

        public Box Widget { get; }
        public void Show(string text, string colour, string? glyph = null)
        {
            if (cssClass is { } previous) { label.RemoveCssClass(previous); icon.RemoveCssClass(previous); }
            label.AddCssClass(colour);
            icon.AddCssClass(colour);
            cssClass = colour;
            label.Label_ = Widget.TooltipText = text;
            icon.IconName = glyph;
            icon.Visible = glyph is not null;
        }
    }
}
