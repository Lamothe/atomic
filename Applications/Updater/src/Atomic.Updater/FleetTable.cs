using Adw;
using Gtk;
using HeaderBar = Adw.HeaderBar;

namespace Atomic.Updater;

internal sealed class FleetTable
{
    private readonly StringList items = StringList.New([]);
    private IReadOnlyDictionary<string, FleetRow> rows = new Dictionary<string, FleetRow>();

    public FleetTable()
    {
        View = ColumnView.New(NoSelection.New(items));
        View.ShowRowSeparators = true;
        View.ShowColumnSeparators = true;
        AddColumn("", 44, row => row.Selected);
        AddColumn("Computer", 146, row => row.Name, expand: true);
        AddColumn("Updates", 166, row => row.Updates);
        AddColumn("Connection", 116, row => row.Connection);
        AddColumn("IP address", 138, row => row.Address);
        AddColumn("OS", 91, row => row.OperatingSystem);
        AddColumn("ATOMIC Desktop", 220, row => row.AtomicVersion);
        AddColumn("Details", 68, row => row.Details);
    }

    public ColumnView View { get; }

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
    private readonly CellStatus updates = new();
    private readonly CellStatus connection = new();
    private FleetStatus? snapshot;
    private FleetResult? statusResult;
    private FleetResult? updateResult;
    private FleetResult? lastAction;
    private string? progress;
    private bool changingUpdates;

    public FleetRow(FleetComputer computer, Widget parent)
    {
        Computer = computer;
        Selected = new CheckButton { Halign = Align.Center, Valign = Align.Center, Hexpand = true, TooltipText = $"Select {computer.Endpoint}" };
        var hostname = Cell(computer.Endpoint);
        hostname.AddCssClass("heading");
        var name = Box.New(Orientation.Vertical, 1);
        name.Hexpand = true;
        name.Valign = Align.Center;
        name.MarginTop = name.MarginBottom = 3;
        name.Append(hostname);
        name.Append(caption);
        caption.AddCssClass("caption");
        caption.AddCssClass("dim-label");
        Name = name;
        Details = new Button { IconName = "help-about-symbolic", TooltipText = $"Details for {computer.Endpoint}",
            Hexpand = true, Halign = Align.Center, Valign = Align.Center };
        Details.AddCssClass("flat");
        Details.OnClicked += (_, _) => ShowDetails(parent);
        ApplyCaption();
        updates.Show("Not checked", "dim-label");
        connection.Show(computer.IsLocal ? "Local" : "Not checked", "dim-label");
    }

    public FleetComputer Computer { get; }
    public CheckButton Selected { get; }
    public Widget Name { get; }
    public Widget Updates => updates.Widget;
    public Widget Connection => connection.Widget;
    public Label Address { get; } = Cell("—");
    public Label OperatingSystem { get; } = Cell("—");
    public Label AtomicVersion { get; } = Cell("—");
    public Button Details { get; }
    public bool ProbeStarted { get; private set; }
    public bool IsProbing { get; private set; }
    public bool IsUpToDate => updateResult?.UpdatesAvailable is false;
    public bool HasUpdates => updateResult?.UpdatesAvailable is true;
    public bool HasCheckIssue => !IsProbing && !IsUpToDate && !HasUpdates;

    public void BeginProbe(bool checkingConnection)
    {
        ProbeStarted = IsProbing = true;
        updateResult = null;
        updates.Show("Checking…", "dim-label");
        if (checkingConnection && !Computer.IsLocal) connection.Show("Connecting…", "dim-label");
    }

    public void EndProbe() => IsProbing = false;

    public void RecordStatus(FleetResult result)
    {
        statusResult = result;
        SetSnapshot(result.Status);
        if (result.Outcome != FleetOutcome.Succeeded)
            updates.Show("Not checked", "dim-label");
    }

    public void RecordUpdates(FleetResult result)
    {
        updateResult = result;
        switch (result.UpdatesAvailable)
        {
            case false: updates.Show("Up to date", "success", "object-select-symbolic"); break;
            case true: updates.Show("Updates available", "warning", "software-update-available-symbolic"); break;
            case null: updates.Show("Check failed", "error", "dialog-warning-symbolic"); break;
        }
    }

    public void Queue(FleetAction action)
    {
        lastAction = null;
        changingUpdates = action is FleetAction.Update or FleetAction.UpdateAndRestart;
        if (changingUpdates)
        {
            updateResult = null;
            updates.Show("Queued", "dim-label");
        }
        progress = "Queued…";
        ApplyCaption();
    }

    public void Working(string message)
    {
        progress = message;
        if (changingUpdates) updates.Show("In progress", "dim-label");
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
            if (result.Outcome == FleetOutcome.Succeeded) updates.Show("Not checked", "dim-label");
            else updates.Show("Status unknown", "warning", "dialog-warning-symbolic");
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
        caption.Visible = text.Length > 0;
    }

    private void SetSnapshot(FleetStatus? report)
    {
        snapshot = report;
        var (text, tone, icon) = report switch
        {
            { IsManagementNode: true } => ("Local alias", "warning", "dialog-warning-symbolic"),
            not null when Computer.IsLocal => ("Local", "dim-label", (string?)null),
            { SshVerified: true } => ("Online", "success", (string?)null),
            { Network: "SSH reachable" or "SSH port refused the connection" } => ("SSH failed", "error", (string?)null),
            _ => ("Unreachable", "error", (string?)null),
        };
        connection.Show(text, tone, icon);
        if (report?.Network is { } network) connection.Widget.TooltipText = network;
        Apply(Address, report?.Addresses.FirstOrDefault() ?? "—");
        var os = report?.OperatingSystem?.Split(" (", 2, StringSplitOptions.None)[0];
        Apply(OperatingSystem, os?.Replace("Fedora Linux ", "Fedora ", StringComparison.Ordinal) ?? "—");
        Apply(AtomicVersion, report?.AtomicVersion ?? "—");
    }

    private void ShowDetails(Widget parent)
    {
        var body = Box.New(Orientation.Vertical, 20);
        body.MarginStart = body.MarginEnd = body.MarginTop = body.MarginBottom = 20;
        if (snapshot is { } data)
        {
            var resources = new List<string> { $"Memory: {(data.Memory is { } mem ? $"{Size(mem.TotalKiB - mem.AvailableKiB)} used of {Size(mem.TotalKiB)} ({Size(mem.AvailableKiB)} available)" : "Unavailable")}" };
            if (data.Disks is { Length: > 0 } disks)
                resources.AddRange(disks.Select(disk => $"{disk.Path}: {Size(disk.AvailableKiB)} free of {Size(disk.TotalKiB)} ({disk.UsedPercent} used)"));
            else resources.Add("Disk space: Unavailable");
            Section("System", $"OS: {data.OperatingSystem ?? "Unavailable"}\nATOMIC Desktop: {data.AtomicVersion ?? "Unavailable"}");
            Section("Connection and access", $"{data.Network}\nIP: {(data.Addresses.Length > 0 ? string.Join(", ", data.Addresses) : "Unavailable")}\n" +
                $"Passwordless SSH: {(Computer.IsLocal ? "Not needed" : data.SshVerified ? "Verified" : "Not verified")}\n" +
                $"Passwordless sudo (DNF): {Sudo(data.SudoUpdate)}\nPasswordless sudo (restart): {Sudo(data.SudoRestart)}" +
                (Computer.IsLocal ? " · uses desktop authorisation" : "") + (data.Detail.Length > 0 ? $"\n\n{data.Detail}" : ""));
            Section("Disk and memory", string.Join('\n', resources));
        }
        else Section("Status", statusResult is { } failed ? Describe(failed) : "Waiting for a status check.");
        Section("RPM updates", updateResult is { } check ? Describe(check) : updates.Text);
        if (lastAction is { } action) Section("Last action", Describe(action));
        else if (progress is { } working) Section("Activity", working);
        var view = new ToolbarView { Content = new ScrolledWindow { HscrollbarPolicy = PolicyType.Never, Child = body } };
        view.AddTopBar(new HeaderBar());
        new Adw.Dialog { Title = Computer.Endpoint, ContentWidth = 600, ContentHeight = 520, Child = view }.Present(parent);
        return;

        void Section(string heading, string detail)
        {
            var header = new Label { Label_ = heading, Xalign = 0 };
            header.AddCssClass("heading");
            var text = new Label { Label_ = detail, Xalign = 0, Wrap = true, WrapMode = Pango.WrapMode.WordChar, Selectable = true };
            var section = Box.New(Orientation.Vertical, 6);
            section.Append(header);
            section.Append(text);
            body.Append(section);
        }
    }

    private static string Sudo(bool? ok) => ok switch { true => "Verified", false => "Not available", null => "Not checked" };
    private static string Size(long kib) => kib >= 1024 * 1024 ? $"{kib / (1024d * 1024):0.0} GiB" : $"{kib / 1024d:0.0} MiB";
    private static string Describe(FleetResult result) => result.Detail.Length == 0 ? result.Summary : $"{result.Summary}\n\n{result.Detail}";
    private static Label Cell(string text) => new() { Label_ = text, Xalign = 0, Hexpand = true,
        Valign = Align.Center, Ellipsize = Pango.EllipsizeMode.End, TooltipText = text };

    private static void Apply(Label label, string text) => label.Label_ = label.TooltipText = text;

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
        public string Text => label.Label_ ?? "";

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
