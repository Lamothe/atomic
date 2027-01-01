using System.Globalization;
using Gtk;

namespace Atomic.Manager;

internal sealed class FleetRow
{
    private readonly Label caption = Cell("");
    private readonly Label metadata = Cell("OS version unavailable");
    // Adw.Spinner restarts its animation when shown again after a check.
    private readonly Adw.Spinner activity = new() { Valign = Align.Center, Visible = false };
    private string statusText = "Not checked";
    private readonly Label hostname;
    private readonly Image deviceIcon;
    private string? tone;
    private readonly CellStatus status = new();
    private string? connectionDetail;
    private string? updateDetail;
    private ConnectionState connectionState;
    private bool probingConnection;
    private (string Text, string Tone, string? Glyph)? transientStatus;
    private readonly ResourceGraph cpu = new("CPU", "cpu");
    private readonly ResourceGraph gpu = new("GPU", "gpu");
    private readonly ResourceGraph memory = new("Memory", "memory");
    private readonly ResourceGraph disk = new("Disk", "disk");
    private FleetStatus? snapshot;
    private FleetMetrics? lastSample;
    private bool telemetryInterrupted;
    private FleetResult? updateResult;
    private FleetResult? lastAction;
    private string? progress;
    private bool changingUpdates;

    private enum ConnectionState { NotChecked, Online, Local, LocalAlias, SshFailed, Unreachable, NotConfirmed, Restarting, NotResponding }

    public FleetRow(FleetComputer computer)
    {
        Computer = computer;
        hostname = Cell(computer.Endpoint);
        hostname.AddCssClass("heading");
        var name = Box.New(Orientation.Vertical, 2);
        name.Hexpand = true;
        name.Valign = Align.Center;
        name.Append(hostname);
        name.Append(caption);
        caption.AddCssClass("caption");
        caption.AddCssClass("dim-label");
        deviceIcon = new Image { IconName = "computer-symbolic", PixelSize = 20 };
        var identity = Box.New(Orientation.Horizontal, 10);
        identity.AddCssClass("manager-identity");
        identity.Append(deviceIcon);
        identity.Append(name);
        identity.Append(activity);
        ListRow = new ListBoxRow { Child = identity, Activatable = true };

        Details = Box.New(Orientation.Vertical, 18);
        Details.AddCssClass("manager-details");
        var heading = Box.New(Orientation.Horizontal, 12);
        heading.AddCssClass("manager-detail-heading");
        var title = Cell(computer.Host.ToUpperInvariant());
        title.AddCssClass("title-1");
        metadata.AddCssClass("caption");
        metadata.AddCssClass("dim-label");
        var systemIdentity = Box.New(Orientation.Vertical, 2);
        systemIdentity.Hexpand = true;
        systemIdentity.Valign = Align.Center;
        systemIdentity.Append(title);
        systemIdentity.Append(metadata);
        heading.Append(systemIdentity);
        heading.Append(status.Widget);
        Details.Append(heading);

        var resources = Box.New(Orientation.Vertical, 8);
        resources.Append(SectionLabel("Resource usage"));
        var graphs = Box.New(Orientation.Horizontal, 8);
        graphs.Homogeneous = true;
        graphs.AddCssClass("manager-graphs");
        foreach (var graph in new[] { cpu, gpu, memory, disk }) graphs.Append(graph.Widget);
        resources.Append(graphs);
        Details.Append(resources);
        connectionState = computer.IsLocal ? ConnectionState.Local : ConnectionState.NotChecked;
        ShowUpdateStatus("Not checked", "dim-label", "dialog-information-symbolic");
    }

    public static Label SectionLabel(string text)
    {
        var label = Cell(text);
        label.AddCssClass("heading");
        return label;
    }

    public FleetComputer Computer { get; }
    public ListBoxRow ListRow { get; }
    public Box Details { get; }
    public PackagesPanel? Packages { get; set; }
    public FleetPackageUpdate[]? PendingPackages => updateResult?.PendingPackages;
    public bool RunningAction { get; set; }
    public bool Busy => RunningAction || Packages?.Busy == true;
    public string? Feedback { get; set; }
    public string? OperationText => progress ?? Feedback ?? lastAction?.Summary;
    public bool RestartToInstall => updateResult?.RestartToInstall == true;
    public bool CanAct => !IsProbing && connectionState is ConnectionState.Local or ConnectionState.Online;
    public bool CanPoll { get; private set; }
    public bool Polling { get; set; }
    public long NextPoll { get; private set; }
    public bool NeedsStatus => !Computer.IsLocal && (telemetryInterrupted || snapshot is not { SshVerified: true });
    public bool ProbeStarted { get; private set; }
    public bool IsProbing { get; private set; }
    public bool IsUpToDate => updateResult is { PendingPackages.Length: 0, RestartToInstall: false };
    public bool HasUpdates => updateResult is { PendingPackages.Length: > 0 } or { RestartToInstall: true };

    public void BeginProbe(bool checkingConnection)
    {
        ProbeStarted = IsProbing = true;
        probingConnection = checkingConnection && !Computer.IsLocal;
        updateResult = null;
        updateDetail = null;
        transientStatus = null;
        RefreshStatus();
    }

    public void EndProbe()
    {
        IsProbing = false;
        RefreshStatus();
    }

    public void RecordStatus(FleetResult result)
    {
        SetSnapshot(result.Status);
        if (result.Status is null)
        {
            connectionDetail = ShortDetail(result.Detail);
            if (!Computer.IsLocal) connectionState = ConnectionState.Unreachable;
        }
        if (result.Outcome != FleetOutcome.Succeeded)
            ShowUpdateStatus("Not checked", "dim-label");
        else RefreshStatus();
    }

    public void RecordUpdates(FleetResult result)
    {
        updateResult = result;
        transientStatus = null;
        updateDetail = result.RestartToInstall ? (result.Detail.Length > 0 ? result.Detail : null)
            : IsUpToDate ? null : ShortDetail(result.Detail) ?? result.Summary;
        RefreshStatus();
    }

    private void ShowUpdateStatus(string text, string colour, string? glyph = null)
    {
        transientStatus = (text, colour, glyph);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        switch (connectionState)
        {
            case ConnectionState.Unreachable: ShowStatus("Unreachable", "error", "dialog-warning-symbolic"); return;
            case ConnectionState.SshFailed: ShowStatus("SSH failed", "error", "dialog-warning-symbolic"); return;
            case ConnectionState.NotResponding: ShowStatus("Not responding", "error", "dialog-warning-symbolic"); return;
            case ConnectionState.LocalAlias: ShowStatus("Local alias", "warning", "dialog-warning-symbolic"); return;
            case ConnectionState.NotConfirmed: ShowStatus("Not confirmed", "warning", "dialog-warning-symbolic"); return;
            case ConnectionState.Restarting: ShowStatus("Restarting…", "dim-label"); return;
        }
        if (IsProbing)
        {
            ShowStatus(probingConnection ? "Connecting…" : "Checking…", "dim-label");
            return;
        }
        if (transientStatus is { } transient)
        {
            ShowStatus(transient.Text, transient.Tone, transient.Glyph);
            return;
        }
        if (updateResult is { PendingPackages: { Length: > 0 } pending })
        {
            var atomic = pending.Count(package => package.IsAtomic);
            var label = updateResult.RestartToInstall ? "Restart to install" : FleetPackages.CountLabel(pending.Length);
            if (!updateResult.RestartToInstall && atomic > 0) label += $" · {atomic} ATOMIC";
            ShowStatus(label, "warning", "software-update-available-symbolic");
            return;
        }
        if (updateResult is { RestartToInstall: true })
            ShowStatus("Restart to install", "warning", "software-update-available-symbolic");
        else if (IsUpToDate) ShowStatus("Up to date", "success", "object-select-symbolic");
        else if (updateResult is not null) ShowStatus("Check failed", "error", "dialog-warning-symbolic");
        else if (connectionState == ConnectionState.Online) ShowStatus("Online", "success");
        else if (connectionState == ConnectionState.Local) ShowStatus("Local", "dim-label");
        else ShowStatus("Not checked", "dim-label");
    }

    private void ShowStatus(string text, string colour, string? glyph = null)
    {
        if (tone is not null)
        {
            hostname.RemoveCssClass(tone);
            deviceIcon.RemoveCssClass(tone);
        }
        tone = colour;
        hostname.AddCssClass(tone);
        deviceIcon.AddCssClass(tone);
        status.Show(text, colour, glyph ?? "dialog-information-symbolic");
        var details = new[] { connectionDetail, updateDetail }.Where(detail => detail is { Length: > 0 }).Distinct().ToArray();
        status.Widget.TooltipText = details.Length > 0 ? string.Join("\n", details) : text;
        statusText = text;
        RefreshSidebar();
    }

    public void Queue(FleetAction action)
    {
        lastAction = null;
        Feedback = null;
        changingUpdates = action is FleetAction.Update or FleetAction.UpdateAndRestart;
        if (changingUpdates)
        {
            updateResult = null;
            ShowUpdateStatus("Queued", "dim-label");
        }
        progress = "Queued…";
        RefreshSidebar();
    }

    public void Working(string message)
    {
        progress = message;
        if (changingUpdates) ShowUpdateStatus("In progress", "dim-label");
        RefreshSidebar();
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
        {
            connectionState = ConnectionState.NotConfirmed;
            connectionDetail = ShortDetail(result.Detail) ?? result.Summary;
        }
        if (Computer.IsLocal && action is (FleetAction.Restart or FleetAction.UpdateAndRestart) && result.Outcome == FleetOutcome.Succeeded)
            connectionState = ConnectionState.Restarting;
        RefreshStatus();
        RefreshSidebar();
    }

    public void RefreshSidebar()
    {
        var working = Busy || IsProbing || connectionState == ConnectionState.Restarting;
        activity.Visible = working;
        var text = progress ?? (Packages?.Busy == true ? "Managing packages…" :
            IsProbing ? (probingConnection ? "Connecting…" : "Checking…") :
            RunningAction && Feedback is { } message ? message : statusText);
        caption.Label_ = text;
        caption.TooltipText = !working && lastAction is { Outcome: not FleetOutcome.Succeeded } failed
            ? ShortDetail(failed.Detail) ?? failed.Summary : text;
        ListRow.TooltipText = $"{Computer.Endpoint} · {text}";
    }

    private void SetSnapshot(FleetStatus? report)
    {
        snapshot = report;
        CanPoll = report?.IsManagementNode != true;
        telemetryInterrupted = false;
        probingConnection = false;
        connectionState = report switch
        {
            { IsManagementNode: true } => ConnectionState.LocalAlias,
            null => Computer.IsLocal ? ConnectionState.Local : ConnectionState.Unreachable,
            _ when Computer.IsLocal => ConnectionState.Local,
            { SshVerified: true } => ConnectionState.Online,
            { Network: "SSH reachable" or "SSH port refused the connection" } => ConnectionState.SshFailed,
            _ => ConnectionState.Unreachable,
        };
        if (report is not null) connectionDetail = ShortDetail(report.Detail) ?? report.Network;
        var addresses = report?.Addresses ?? [];
        var os = report?.OperatingSystem?.Split(" (", 2, StringSplitOptions.None)[0];
        var osName = os?.Replace("Fedora Linux ", "Fedora ", StringComparison.Ordinal) ?? "OS version unavailable";
        metadata.Label_ = addresses.Length == 0 ? osName : $"{addresses[0]} · {osName}";
        metadata.TooltipText = string.Join("\n", addresses.Append(report?.OperatingSystem ?? osName));
        RefreshStatus();
        if (lastSample is null) SetResources(report?.Disks ?? [], report?.Memory, append: false);
    }

    public void RecordMetrics(FleetMetrics sample)
    {
        NextPoll = 0;
        if (lastSample is { } previousBoot && previousBoot.BootId != sample.BootId)
        {
            telemetryInterrupted = !Computer.IsLocal;
            foreach (var graph in new[] { cpu, gpu, memory, disk }) graph.Clear();
        }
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
            connectionState = ConnectionState.NotResponding;
            connectionDetail = reason;
            ShowUpdateStatus("Not checked", "dim-label");
        }
    }

    private void SetResources(FleetDisk[] disks, FleetMemory? usage, bool append = true)
    {
        if (usage is { } ram)
            memory.Show((ram.TotalKiB - ram.AvailableKiB) / (double)ram.TotalKiB,
                $"{Size(ram.TotalKiB - ram.AvailableKiB)} used of {Size(ram.TotalKiB)}; {Size(ram.AvailableKiB)} available", append: append);
        else memory.Show(null, "Memory usage unavailable", append: append);
        var volumes = disks.Select(volume => (Volume: volume, Percent: int.TryParse(volume.UsedPercent.TrimEnd('%'),
            CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : (int?)null)).Where(entry => entry.Percent.HasValue).ToArray();
        if (volumes.Length > 0 && volumes.MaxBy(entry => entry.Percent) is { Percent: { } percent })
            disk.Show(Math.Clamp(percent / 100d, 0, 1), string.Join('\n', volumes.Select(entry =>
                $"{entry.Volume.Path}: {entry.Percent}% used · {Size(entry.Volume.AvailableKiB)} free of {Size(entry.Volume.TotalKiB)}")),
                $"{percent}%", warn: true, append: append);
        else disk.Show(null, "Disk usage unavailable", append: append);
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

    private sealed class CellStatus
    {
        private readonly Image icon = new() { PixelSize = 16, Visible = false };
        private readonly Label label = Cell("");
        private string? cssClass;

        public CellStatus()
        {
            Widget = Box.New(Orientation.Horizontal, 6);
            Widget.AddCssClass("manager-status-badge");
            label.AddCssClass("heading");
            label.Hexpand = false;
            Widget.Valign = Align.Center;
            Widget.Append(icon);
            Widget.Append(label);
        }

        public Box Widget { get; }
        public void Show(string text, string colour, string? glyph = null)
        {
            if (cssClass is { } previous)
            {
                Widget.RemoveCssClass(previous);
                label.RemoveCssClass(previous);
                icon.RemoveCssClass(previous);
            }
            if (colour != "dim-label") Widget.AddCssClass(colour);
            label.AddCssClass(colour);
            icon.AddCssClass(colour);
            cssClass = colour;
            label.Label_ = text;
            label.TooltipText = null;
            icon.IconName = glyph;
            icon.Visible = glyph is not null;
        }
    }
}
