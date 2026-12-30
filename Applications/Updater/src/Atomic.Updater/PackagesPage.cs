using Adw;
using Gtk;
using HeaderBar = Adw.HeaderBar;

namespace Atomic.Updater;

internal static class PackagesPage
{
    public static NavigationPage Create(FleetComputer computer, IReadOnlyList<FleetPackageUpdate> pending, bool prepared)
    {
        var title = new WindowTitle { Title = "Packages", Subtitle = computer.IsLocal ? $"{computer.Host} · This computer" : computer.Endpoint };
        var toolbar = new ToolbarView();
        toolbar.AddTopBar(new HeaderBar { TitleWidget = title });
        var content = Box.New(Orientation.Vertical, 20);
        content.MarginTop = content.MarginBottom = 20;
        content.MarginStart = content.MarginEnd = 20;
        var summary = new Label { Xalign = 0, Wrap = true,
            Label_ = prepared ? $"{FleetPackages.CountLabel(pending.Count)} prepared. Use Restart in Fleet to install them."
                : $"{FleetPackages.CountLabel(pending.Count)} available on this computer." };
        summary.AddCssClass("heading");
        content.Append(summary);
        AddGroup("ATOMIC packages", pending.Where(entry => entry.IsAtomic));
        AddGroup("Other RPM packages", pending.Where(entry => !entry.IsAtomic));
        toolbar.Content = new ScrolledWindow { Vexpand = true, HscrollbarPolicy = PolicyType.Never,
            Child = new Clamp { MaximumSize = 900, Child = content } };
        return new NavigationPage { Title = "Packages", Child = toolbar };

        void AddGroup(string heading, IEnumerable<FleetPackageUpdate> entries)
        {
            var group = new PreferencesGroup { Title = heading };
            var count = 0;
            foreach (var entry in entries)
            {
                var package = entry.Package;
                var details = string.Join(" · ", new[] { package.Version, package.Architecture, package.Repository }
                    .Where(value => value.Length > 0));
                if (entry.Replaces.Length > 0)
                    details += "\nReplaces: " + string.Join(", ", entry.Replaces.Select(p => $"{p.Name}.{p.Architecture} {p.Version}"));
                group.Add(new ActionRow { Title = package.Name, Subtitle = details, UseMarkup = false });
                count++;
            }
            if (count > 0) content.Append(group);
        }
    }
}
