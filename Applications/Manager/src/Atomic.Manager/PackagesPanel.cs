using Adw;
using Gtk;

namespace Atomic.Manager;

internal sealed class PackagesPanel
{
    private enum View { Updates, Installed, Available }
    private readonly Adw.ApplicationWindow window;
    private readonly FleetComputer computer;
    private readonly IFleetPackageManager? manager;
    private readonly Action changed;
    private readonly Action busyChanged;
    private bool enabled;
    private bool checking;
    private bool prepared;
    private IReadOnlyList<FleetPackageUpdate>? pending;
    public Box Content { get; } = Box.New(Orientation.Vertical, 8);
    private readonly Box results = Box.New(Orientation.Vertical, 12);
    private readonly Box filters = Box.New(Orientation.Horizontal, 0);
    private readonly Box searchRow = Box.New(Orientation.Horizontal, 8);
    private readonly Entry query = new() { PlaceholderText = "Search by package name", Hexpand = true, PrimaryIconName = "system-search-symbolic" };
    private readonly Button search = new() { Label = "Search", Sensitive = false };
    private readonly Label status = new() { Wrap = true, Xalign = 0, UseMarkup = false };
    private readonly Label receipt = new() { Wrap = true, Selectable = true, Xalign = 0, UseMarkup = false, Visible = false };
    private readonly List<Button> installButtons = [];
    private View view;
    private int request;
    private bool searching;

    public PackagesPanel(Adw.ApplicationWindow window, FleetComputer computer, IFleetPackageManager? manager,
        Action changed, Action busyChanged)
    {
        this.window = window;
        this.computer = computer;
        this.manager = manager;
        this.changed = changed;
        this.busyChanged = busyChanged;
        view = View.Updates;
        filters.AddCssClass("linked");
        filters.Halign = Align.Start;
        ToggleButton? first = null;
        foreach (var filter in Enum.GetValues<View>())
        {
            var button = new ToggleButton { Label = filter.ToString(), Active = filter == view };
            if (first is null) first = button;
            else button.SetGroup(first);
            button.OnToggled += (_, _) => { if (button.Active && view != filter) ShowView(filter); };
            filters.Append(button);
        }
        searchRow.Append(query);
        searchRow.Append(search);
        query.OnChanged += (_, _) =>
        {
            if (view != View.Updates && !Busy) ResetSearch();
        };
        query.OnActivate += async (_, _) => await Search();
        search.OnClicked += async (_, _) => await Search();
        status.AddCssClass("dim-label");
        var heading = Box.New(Orientation.Horizontal, 8);
        heading.Append(FleetRow.SectionLabel("Packages"));
        heading.Append(filters);
        Content.Append(heading);
        Content.Append(searchRow);
        Content.Append(receipt);
        Content.Append(status);
        Content.Append(results);
        receipt.WrapMode = status.WrapMode = Pango.WrapMode.WordChar;
        ShowView(view);
    }

    public bool Busy { get; private set; }

    public void SetEnabled(bool value)
    {
        enabled = value;
        UpdateControls();
    }

    public void SetUpdates(IReadOnlyList<FleetPackageUpdate>? updates, bool restartToInstall, bool isChecking)
    {
        if (ReferenceEquals(pending, updates) && prepared == restartToInstall && checking == isChecking) return;
        pending = updates;
        prepared = restartToInstall;
        checking = isChecking;
        if (view == View.Updates) ShowView(view);
    }

    private void ShowView(View filter)
    {
        view = filter;
        searchRow.Visible = view != View.Updates;
        ResetSearch();
        if (view != View.Updates) return;
        if (checking || pending is null || pending.Count == 0 || prepared)
            status.Label_ = checking ? "Checking for RPM updates…" : prepared ? "Restart this computer to install prepared updates."
                : pending is null ? "No update list available." : "No RPM updates available.";
        else status.Label_ = "";
        status.Visible = status.Label_.Length > 0;
        if (checking || pending is null) return;
        AddUpdateGroup("ATOMIC packages", pending.Where(entry => entry.IsAtomic));
        AddUpdateGroup("Other RPM packages", pending.Where(entry => !entry.IsAtomic));
    }

    private void ResetSearch()
    {
        request++;
        status.Visible = true;
        searching = false;
        ClearResults();
        status.Label_ = manager is null ? "Package search is unavailable." : view switch
        {
            View.Installed => "Search this computer’s installed RPMs.",
            View.Available => "Search for RPMs this computer can install from its enabled repositories.",
            _ => "",
        };
        UpdateControls();
    }

    private async Task Search()
    {
        var term = query.GetText().Trim();
        if (!enabled || manager is null || Busy || searching || view == View.Updates || !PackageManagement.SearchTerm().IsMatch(term)) return;
        var id = ++request;
        var installed = view == View.Installed;
        searching = true;
        ClearResults();
        status.Label_ = "Searching…";
        UpdateControls();
        try
        {
            var found = await manager.SearchPackages(computer, term, installed);
            if (id != request) return;
            const int shown = 150;
            status.Label_ = found.Length switch
            {
                0 => "No packages match. Try another name.",
                1 => "1 package found.",
                > shown => $"Showing the first {shown} of {found.Length} packages. Narrow your search for more specific results.",
                _ => $"{found.Length} packages found.",
            };
            var group = new PreferencesGroup();
            foreach (var package in found.Take(shown))
            {
                var row = PackageRow(package);
                if (!installed)
                {
                    var install = new Button { Label = "Install…", Valign = Align.Center, TooltipText = $"Preview install of {package.Name}" };
                    install.OnClicked += async (_, _) => await Install(package);
                    installButtons.Add(install);
                    row.AddSuffix(install);
                }
                group.Add(row);
            }
            if (found.Length > 0) results.Append(group);
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (id == request) status.Label_ = $"Couldn’t search for packages. {ErrorText(error)}";
        }
        finally
        {
            if (id == request) { searching = false; UpdateControls(); }
        }
    }

    private async Task Install(FleetPackage package)
    {
        if (!enabled || manager is null || Busy || searching || view != View.Available) return;
        Busy = true;
        busyChanged();
        ShowReceipt($"Preparing the install for {package.Name}…", "dim-label");
        UpdateControls();
        var attempted = false;
        try
        {
            var plan = await manager.PreviewInstall(computer, package);
            if (!await Confirm(plan)) { receipt.Visible = false; return; }
            attempted = true;
            ShowReceipt($"Installing {package.Name} on {computer.Endpoint}…", "dim-label");
            var result = await manager.InstallPackage(computer, plan);
            ShowReceipt(result.Summary, result.Outcome switch
            {
                FleetOutcome.Succeeded => "success", FleetOutcome.Unconfirmed => "warning", _ => "error",
            });
            if (result.Outcome != FleetOutcome.Succeeded) receipt.TooltipText = FleetRow.ShortDetail(result.Detail);
        }
        catch (Exception error) when (IsExpected(error))
        {
            ShowReceipt($"{(attempted ? "Couldn’t install the package." : "Couldn’t prepare the install.")} {ErrorText(error)}", "error");
        }
        finally
        {
            if (attempted)
            {
                // The transaction may have changed which packages are still available.
                ResetSearch();
                changed();
            }
            Busy = false;
            busyChanged();
        }
    }

    private Task<bool> Confirm(FleetInstallPlan plan)
    {
        var dialog = Adw.AlertDialog.New($"Install {plan.Package.Name}?", $"Review the changes DNF proposes for {computer.Endpoint}.");
        var list = Box.New(Orientation.Vertical, 7);
        list.MarginStart = list.MarginEnd = 8;
        list.MarginTop = list.MarginBottom = 8;
        foreach (var change in plan.Changes)
        {
            var label = new Label { Label_ = $"{change.Action}: {change.Identity} ({change.Reason})", UseMarkup = false,
                Xalign = 0, Wrap = true, WrapMode = Pango.WrapMode.WordChar, Selectable = true };
            list.Append(label);
        }
        dialog.ExtraChild = new ScrolledWindow { Child = list, HscrollbarPolicy = PolicyType.Never, MinContentHeight = 80,
            MaxContentHeight = 270, PropagateNaturalHeight = true };
        dialog.AddResponse("cancel", "Cancel");
        dialog.AddResponse("install", "Install");
        dialog.CloseResponse = dialog.DefaultResponse = "cancel";
        dialog.SetResponseAppearance("install", plan.Changes.Any(change => change.Action is "Remove" or "Downgrade")
            ? ResponseAppearance.Destructive : ResponseAppearance.Suggested);
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.OnResponse += (_, response) => answer.TrySetResult(response.Response == "install");
        dialog.Present(window);
        return answer.Task;
    }

    private void AddUpdateGroup(string heading, IEnumerable<FleetPackageUpdate> entries)
    {
        var group = new PreferencesGroup { Title = heading };
        var count = 0;
        foreach (var entry in entries)
        {
            var row = PackageRow(entry.Package);
            if (entry.Replaces.Length > 0)
                row.Subtitle += "\nReplaces: " + string.Join(", ", entry.Replaces.Select(p => $"{p.Name}.{p.Architecture} {p.Version}"));
            group.Add(row);
            count++;
        }
        if (count > 0) results.Append(group);
    }

    private static ActionRow PackageRow(FleetPackage package) => new()
    {
        Title = package.Name, UseMarkup = false,
        Subtitle = string.Join(" · ", new[] { package.Version, package.Architecture, package.Repository }.Where(value => value.Length > 0)),
    };

    private void ClearResults()
    {
        while (results.GetFirstChild() is { } child) results.Remove(child);
        installButtons.Clear();
    }

    private void UpdateControls()
    {
        filters.Sensitive = !Busy;
        query.Sensitive = enabled && !Busy && manager is not null;
        search.Sensitive = enabled && !Busy && !searching && manager is not null && PackageManagement.SearchTerm().IsMatch(query.GetText().Trim());
        foreach (var install in installButtons) install.Sensitive = enabled && !Busy && !searching;
    }

    private void ShowReceipt(string message, string tone)
    {
        foreach (var css in new[] { "dim-label", "success", "warning", "error" }) receipt.RemoveCssClass(css);
        receipt.AddCssClass(tone);
        receipt.Label_ = message;
        receipt.TooltipText = null;
        receipt.Visible = true;
    }

    private static bool IsExpected(Exception error) => FleetBatch.IsExpected(error) || error is System.Text.Json.JsonException;
    private static string ErrorText(Exception error) => error is System.Text.Json.JsonException ? "DNF returned unreadable data." : error.Message;
}
