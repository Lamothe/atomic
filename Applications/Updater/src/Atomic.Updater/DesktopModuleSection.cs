using System.Net.Sockets;
using Adw;
using Gtk;

namespace Atomic.Updater;

internal sealed class DesktopModuleSection
{
    private readonly ExpanderRow section = new() { Title = "Desktop Modules", UseMarkup = false };
    private readonly Button refresh = new() { IconName = "view-refresh-symbolic", TooltipText = "Refresh module status", Valign = Align.Center };
    private readonly Button reloadAll = new() { Label = "Reload All Available", Valign = Align.Center, Visible = false };
    private readonly ActionRow controls = new() { Title = "Module status", UseMarkup = false, SubtitleLines = 4 };
    private readonly List<(ActionRow Row, Button Button, ModuleStatus Module)> rows = [];
    private readonly Func<bool> canReload;
    private readonly Func<bool> inAtomic;
    private readonly Func<Task<IReadOnlyList<ModuleStatus>>> list;
    private readonly Func<ModuleStatus, Task<string>> reload;
    private bool busy;
    private bool refreshPending;

    public DesktopModuleSection(Func<bool> canReload, Func<bool> inAtomic,
        Func<Task<IReadOnlyList<ModuleStatus>>> list, Func<ModuleStatus, Task<string>> reload)
    {
        this.canReload = canReload;
        this.inAtomic = inAtomic;
        this.list = list;
        this.reload = reload;
        reloadAll.AddCssClass("suggested-action");
        controls.AddSuffix(reloadAll);
        controls.AddSuffix(refresh);
        section.AddRow(controls);
        Group = new PreferencesGroup();
        Group.Add(section);
        refresh.OnClicked += (_, _) => Refresh();
        reloadAll.OnClicked += (_, _) => Update(rows.Where(r => r.Module.ReloadAvailable).Select(r => r.Module).ToArray());
    }

    public PreferencesGroup Group { get; }
    public bool IsReloading { get; private set; }
    public event Action? BusyChanged;

    public void Refresh(bool afterInstall = false)
    {
        if (afterInstall && inAtomic()) section.Expanded = true;
        if (busy) { refreshPending |= afterInstall; return; }
        Update([]);
    }

    public void UpdateActions()
    {
        refresh.Sensitive = !busy && inAtomic();
        reloadAll.Sensitive = !busy && canReload();
        foreach (var entry in rows) entry.Button.Sensitive = !busy && canReload() && entry.Module.CanReload;
    }

    private async void Update(ModuleStatus[] targets)
    {
        if (busy || (targets.Length > 0 && !canReload())) return;
        if (!inAtomic())
        {
            section.Subtitle = "Sign in to ATOMIC to reload desktop modules.";
            UpdateActions();
            return;
        }
        busy = true;
        IsReloading = targets.Length > 0;
        UpdateActions();
        BusyChanged?.Invoke();
        controls.Subtitle = targets.Length > 0 ? "Reloading modules…" : "Reading module status…";
        var messages = new List<string>();
        foreach (var target in targets)
        {
            try { messages.Add(await reload(target)); }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
            { messages.Add($"Reload failed for {target.Name}. {error.Message}"); }
        }
        IReadOnlyList<ModuleStatus> entries = [];
        try { entries = await list(); }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
        { messages.Add(error.Message); }
        foreach (var row in rows) section.Remove(row.Row);
        rows.Clear();
        foreach (var entry in entries.OrderByDescending(e => e.ReloadAvailable))
        {
            var subtitle = !entry.CanReload ? "Module file unavailable" : entry.ReloadAvailable ? "Reload available" : "Up to date";
            if (entry.LastReload.StartsWith("Reload failed", StringComparison.Ordinal)) subtitle += " · Last reload failed";
            var row = new ActionRow { Title = entry.Name, Subtitle = subtitle, UseMarkup = false };
            var button = new Button { Label = "Reload", Valign = Align.Center, TooltipText = $"Reload {entry.Name}" };
            if (entry.ReloadAvailable) button.AddCssClass("suggested-action");
            button.OnClicked += (_, _) => Update([entry]);
            row.AddSuffix(button);
            section.AddRow(row);
            rows.Add((row, button, entry));
        }
        var available = entries.Count(entry => entry.ReloadAvailable);
        section.Subtitle = entries.Count == 0 ? "Couldn’t read module status"
            : available == 0 ? "No module reloads available"
            : available == 1 ? "1 module ready to reload" : $"{available} modules ready to reload";
        reloadAll.Visible = available > 1;
        if (DesktopModules.SessionReloadPending(entries))
            messages.Add("Log out and back in to load the full ATOMIC Desktop update.");
        controls.Subtitle = messages.Count > 0 ? string.Join('\n', messages) : "Reload modules without ending your session.";
        controls.TooltipText = controls.Subtitle;
        busy = IsReloading = false;
        UpdateActions();
        BusyChanged?.Invoke();
        if (refreshPending) { refreshPending = false; Refresh(); }
    }
}
