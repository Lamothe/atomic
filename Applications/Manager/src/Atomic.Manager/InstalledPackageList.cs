using Gtk;

namespace Atomic.Manager;

internal sealed class InstalledPackageList
{
    private FleetPackage[] visible = [];
    private readonly ListView list;
    private readonly ScrolledWindow scroll;

    public InstalledPackageList(Func<FleetPackage, Task> remove)
    {
        var factory = SignalListItemFactory.New();
        factory.OnSetup += (_, args) =>
        {
            var item = (ListItem)args.Object;
            var title = new Label { Xalign = 0, Ellipsize = Pango.EllipsizeMode.End };
            var subtitle = new Label { Xalign = 0, Ellipsize = Pango.EllipsizeMode.End };
            subtitle.AddCssClass("caption");
            subtitle.AddCssClass("dim-label");
            var text = Box.New(Orientation.Vertical, 2);
            text.Hexpand = true;
            text.Valign = Align.Center;
            text.Append(title);
            text.Append(subtitle);
            var button = new Button { Label = "Remove…", Valign = Align.Center };
            button.AddCssClass("flat");
            button.OnClicked += async (_, _) =>
            {
                if (item.Position < visible.Length) await remove(visible[item.Position]);
            };
            var row = Box.New(Orientation.Horizontal, 8);
            row.Append(text);
            row.Append(button);
            item.Child = row;
        };
        factory.OnBind += (_, args) =>
        {
            var item = (ListItem)args.Object;
            if (item.Position >= visible.Length || item.Child is not Box row || row.GetFirstChild() is not Box text ||
                text.GetFirstChild() is not Label title || text.GetLastChild() is not Label subtitle ||
                row.GetLastChild() is not Button button) return;
            var package = visible[item.Position];
            title.Label_ = package.Name;
            subtitle.Label_ = PackagesPanel.PackageSubtitle(package);
            button.TooltipText = $"Preview removal of {package.Name} {package.Version} ({package.Architecture})";
        };
        list = ListView.New(null, factory);
        list.AddCssClass("manager-installed-list");
        list.AddCssClass("rich-list");
        scroll = new ScrolledWindow
        {
            Child = list, HscrollbarPolicy = PolicyType.Never, VscrollbarPolicy = PolicyType.Automatic,
            MaxContentHeight = 325, PropagateNaturalHeight = true, Visible = false,
        };
    }

    public Widget Widget => scroll;
    public bool ActionsEnabled { set => list.Sensitive = value; }

    public void SetPackages(FleetPackage[] packages)
    {
        visible = packages;
        scroll.Visible = packages.Length > 0;
        list.Model = NoSelection.New(StringList.New(packages.Select(package => package.Name).ToArray()));
        scroll.GetVadjustment().Value = 0;
    }
}
