using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net.Sockets;
using System.Text.Json;
using Adw;
using Gtk;
using Application = Adw.Application;
using ApplicationWindow = Adw.ApplicationWindow;
using HeaderBar = Adw.HeaderBar;

namespace Atomic.Updater;

internal sealed class UpdaterWindow
{
    private readonly RunUpdate runUpdate;
    private readonly Func<bool> canLogOut;
    private readonly Func<Task> logOut;
    private readonly ConcurrentQueue<string> activity = new();
    private readonly StatusPage overview = new() { Vexpand = false };
    private readonly Label comparison = new() { Xalign = 0, Wrap = true, Visible = false };
    private readonly PreferencesGroup changes = new() { Visible = false };
    private readonly List<Widget> changeRows = [];
    private readonly TextView output = new() { Editable = false, CursorVisible = false, Monospace = true,
        WrapMode = WrapMode.WordChar, LeftMargin = 16, RightMargin = 16, TopMargin = 16, BottomMargin = 16 };
    private readonly Stack stack = new() { TransitionType = StackTransitionType.Crossfade, Vexpand = true };
    private readonly Label status = new() { Xalign = 0, Wrap = true, Hexpand = true };
    private readonly Gtk.Spinner spinner = new() { Visible = false };
    private readonly Button checkButton = Icon("view-refresh-symbolic", "Check for Updates");
    private readonly ToggleButton activityButton = new() { IconName = "utilities-terminal-symbolic", TooltipText = "View activity" };
    private readonly Button installButton = Action("Build and Install", "suggested-action");
    private readonly Button laterButton = Action("Later", name: "upgrade-later");
    private readonly Button logOutButton = Action("Log Out…", "suggested-action", "upgrade-log-out");
    private readonly ViewStack pages = new() { EnableTransitions = true, Vexpand = true };
    private readonly SystemUpdatePage system;
    private readonly DesktopModuleSection modules;
    private UpdateInfo? updateInfo;
    private bool busy;

    public UpdaterWindow(Application app, UpdateWorkflow workflow)
        : this(app, workflow.Run, () => DesktopSession.CanLogOut, DesktopSession.LogOut, new SystemUpdates(),
            DesktopModules.List, DesktopModules.Reload) { }

    internal UpdaterWindow(Application app, RunUpdate runUpdate, Func<bool> canLogOut, Func<Task> logOut,
        ISystemUpdates systemUpdates, Func<Task<IReadOnlyList<ModuleStatus>>> listModules,
        Func<ModuleStatus, Task<string>> reloadModule)
    {
        this.runUpdate = runUpdate;
        this.canLogOut = canLogOut;
        this.logOut = logOut;
        Window = ApplicationWindow.New(app);
        Window.Title = "ATOMIC Updater";
        Window.SetDefaultSize(640, 640);
        Window.SetSizeRequest(440, 420);
        system = new SystemUpdatePage(Window, systemUpdates, CanChangeSystem);
        modules = new DesktopModuleSection(CanChangeAtomic, canLogOut, listModules, reloadModule);
        Window.OnCloseRequest += (_, _) => busy || system.Busy || modules.IsReloading;
        system.BusyChanged += UpdateActions;
        modules.BusyChanged += UpdateActions;

        var header = new HeaderBar { TitleWidget = new ViewSwitcher { Stack = pages } };
        checkButton.OnClicked += (_, _) => Start(UpdateAction.Check);
        header.PackEnd(checkButton);
        activityButton.OnToggled += (_, _) =>
        {
            stack.VisibleChildName = activityButton.Active ? "activity" : "updates";
            activityButton.TooltipText = activityButton.Active ? "View updates" : "View activity";
        };
        header.PackStart(activityButton);
        header.PackEnd(system.CheckButton);

        stack.AddNamed(UpdatesPage(), "updates");
        stack.AddNamed(new ScrolledWindow { Child = output, Hexpand = true, Vexpand = true }, "activity");
        installButton.OnClicked += (_, _) => Start(UpdateAction.Install);
        laterButton.OnClicked += (_, _) => HideNextActions();
        logOutButton.OnClicked += (_, _) => ConfirmLogOut();
        var footer = Box.New(Orientation.Horizontal, 12);
        footer.MarginTop = footer.MarginBottom = 14;
        footer.MarginStart = footer.MarginEnd = 20;
        foreach (var widget in new Widget[] { spinner, status, installButton, laterButton, logOutButton })
            footer.Append(widget);
        var atomic = Box.New(Orientation.Vertical, 0);
        foreach (var widget in new Widget[] { stack, Separator.New(Orientation.Horizontal), footer }) atomic.Append(widget);
        pages.AddTitledWithIcon(system.Page, "system", "System", "computer-symbolic");
        pages.AddTitledWithIcon(atomic, "atomic", "ATOMIC", "software-update-available-symbolic");
        pages.VisibleChildName = "atomic";
        pages.OnNotify += (_, args) =>
        {
            if (args.Pspec.GetName() == "visible-child-name") TabChanged();
        };
        var toolbar = new ToolbarView { Content = pages };
        toolbar.AddTopBar(header);
        Window.Content = toolbar;
        TabChanged();
        Start(UpdateAction.Check);
        modules.Refresh();
    }

    public ApplicationWindow Window { get; }
    public void ShowSystem() => pages.VisibleChildName = "system";

    private void TabChanged()
    {
        var isSystem = pages.VisibleChildName == "system";
        activityButton.Visible = checkButton.Visible = !isSystem;
        system.CheckButton.Visible = isSystem;
        if (isSystem) system.EnsureLoaded();
    }

    private bool CanChangeSystem() => !busy && !modules.IsReloading;
    private bool CanChangeAtomic() => !busy && !system.IsChanging;

    private void UpdateActions()
    {
        checkButton.Sensitive = !busy;
        installButton.Sensitive = logOutButton.Sensitive = laterButton.Sensitive = CanChangeAtomic() && !modules.IsReloading;
        modules.UpdateActions();
        system.UpdateActions();
    }

    private static Button Action(string label, string? style = null, string? name = null)
    {
        var button = Button.NewWithLabel(label);
        button.Visible = false;
        button.Valign = Align.Center;
        if (style is not null) button.AddCssClass(style);
        if (name is not null) button.Name = name;
        return button;
    }

    private static Button Icon(string icon, string text) => new() { IconName = icon, TooltipText = text };

    private Widget UpdatesPage()
    {
        var page = Box.New(Orientation.Vertical, 20);
        page.MarginTop = 20;
        overview.AddCssClass("compact");
        page.Append(overview);
        var content = Box.New(Orientation.Vertical, 20);
        content.MarginBottom = content.MarginStart = content.MarginEnd = 26;
        comparison.AddCssClass("dim-label");
        content.Append(modules.Group);
        content.Append(comparison);
        content.Append(changes);
        page.Append(new ScrolledWindow { HscrollbarPolicy = PolicyType.Never, Vexpand = true,
            Child = new Clamp { MaximumSize = 640, TighteningThreshold = 520, Child = content } });
        return page;
    }

    private void ShowChanges(UpdateInfo info)
    {
        foreach (var row in changeRows) changes.Remove(row);
        changeRows.Clear();
        changes.Visible = info.Commits.Length > 0;
        changes.Title = "What’s new";
        var notes = new List<string>();
        if (info.Untracked.Length > 0)
            notes.Add($"Changes could not be verified for {string.Join(", ", info.Untracked)}.");
        if (info.Local.Length > 0)
            notes.Add($"This update replaces local builds of {string.Join(", ", info.Local)}.");
        if (info.Commits.Length == 0 && info.State != "current")
            notes.Add(info.State == "available" || info.Local.Length > 0
                ? "There are no incoming changes for the builds with a comparable source revision."
                : "The change list will be available after a build with a recorded source revision.");
        comparison.Label_ = string.Join('\n', notes);
        comparison.Visible = notes.Count > 0;
        foreach (var commit in info.Commits)
        {
            var components = string.Join(", ", commit.Components);
            Widget row;
            if (commit.Body.Length > 0)
            {
                var expander = new ExpanderRow { Title = commit.Subject, Subtitle = components, UseMarkup = false };
                expander.AddRow(new Label { Label_ = commit.Body, Xalign = 0, Wrap = true, Selectable = true,
                    MarginTop = 10, MarginBottom = 10, MarginStart = 16, MarginEnd = 16 });
                row = expander;
            }
            else row = new ActionRow { Title = commit.Subject, Subtitle = components, UseMarkup = false };
            changes.Add(row);
            changeRows.Add(row);
        }
    }

    private async void Start(UpdateAction action)
    {
        if (busy || (action == UpdateAction.Install && (!installButton.Visible || !installButton.Sensitive))) return;
        busy = true;
        UpdateActions();
        installButton.Visible = false;
        HideNextActions();
        spinner.Visible = true;
        spinner.Start();
        output.Buffer!.SetText("", -1);
        var check = action == UpdateAction.Check;
        if (check)
        {
            updateInfo = null;
            changes.Visible = comparison.Visible = false;
            overview.Title = "Checking for updates…";
            overview.Description = "";
            status.Label_ = "Checking the ATOMIC repository…";
        }
        else
        {
            status.Label_ = "Building and installing the ATOMIC suite…";
            activityButton.Active = true;
        }

        var timer = GLib.Functions.TimeoutAdd(0, 100, () => { FlushActivity(500); return true; });
        UpdateResult result;
        try { result = await runUpdate(action, updateInfo?.Revision, activity.Enqueue); }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or JsonException)
        {
            activity.Enqueue(error.Message + "\n");
            result = new(1);
        }
        GLib.Source.Remove(timer);
        FlushActivity(int.MaxValue);
        busy = false;
        UpdateActions();
        spinner.Stop();
        spinner.Visible = false;
        if (result.ExitCode != 0)
        {
            if (check) overview.Title = "Couldn’t check for updates";
            status.Label_ = check ? "Check failed. See activity for details." : "Build failed. See activity for details.";
            installButton.Visible = updateInfo is not null;
            activityButton.Active = true;
        }
        else if (check && result.Info is { } info)
        {
            updateInfo = info;
            overview.IconName = info.State == "current" ? "object-select-symbolic" : "software-update-available-symbolic";
            (overview.Title, overview.Description) = info.State switch
            {
                "current" => ("ATOMIC is up to date", ""),
                "available" => ("ATOMIC update available", "Build and install the full ATOMIC suite."),
                _ => ("Latest ATOMIC build available", "Build and install the full ATOMIC suite from GitHub."),
            };
            status.Label_ = "";
            ShowChanges(info);
            installButton.Visible = info.State != "current";
            activityButton.Active = false;
        }
        else if (!check)
        {
            updateInfo = null;
            overview.IconName = "object-select-symbolic";
            overview.Title = "Update installed";
            overview.Description = "Reopen apps to use the new builds.";
            changes.Title = "Recently installed changes";
            comparison.Visible = false;
            var inAtomic = canLogOut();
            status.Label_ = inAtomic ? "Reload desktop modules below, or log out to load the full Desktop update."
                : "The new Desktop will load the next time you sign in to ATOMIC.";
            laterButton.Visible = logOutButton.Visible = inAtomic;
            activityButton.Active = false;
            modules.Refresh(afterInstall: true);
        }
    }

    private void FlushActivity(int limit)
    {
        var lines = new System.Text.StringBuilder();
        while (limit-- > 0 && activity.TryDequeue(out var line)) lines.Append(line);
        if (lines.Length == 0) return;
        var buffer = output.Buffer!;
        buffer.GetEndIter(out var end);
        buffer.Insert(end, lines.ToString(), -1);
        buffer.GetEndIter(out end);
        buffer.PlaceCursor(end);
        output.ScrollMarkOnscreen(buffer.GetInsert());
    }

    private void HideNextActions() => laterButton.Visible = logOutButton.Visible = false;

    private void ConfirmLogOut()
    {
        if (!logOutButton.Visible || !logOutButton.Sensitive) return;
        var dialog = Adw.AlertDialog.New("Log Out?", "Save your work before logging out. Sign back in to use the new ATOMIC Desktop.");
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("logout", "Log Out");
        dialog.CloseResponse = dialog.DefaultResponse = "cancel";
        dialog.SetResponseAppearance("logout", ResponseAppearance.Destructive);
        dialog.OnResponse += (_, args) => { if (args.Response == "logout") RequestLogOut(); };
        dialog.Present(Window);
    }

    private async void RequestLogOut()
    {
        if (!logOutButton.Visible || !logOutButton.Sensitive) return;
        busy = true;
        UpdateActions();
        try
        {
            await logOut();
            status.Label_ = "Logging out…";
            HideNextActions();
        }
        catch (Exception error) when (error is IOException or SocketException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Could not log out: {error.Message}");
            status.Label_ = "Couldn’t log out. Try again or use Log Out in the ATOMIC system menu.";
        }
        finally
        {
            busy = false;
            UpdateActions();
        }
    }
}
