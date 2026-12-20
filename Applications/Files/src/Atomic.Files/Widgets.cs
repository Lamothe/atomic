namespace Atomic.Files;

internal static class Widgets
{
    public static Gtk.Button IconButton(string icon, string description, Action clicked)
    {
        var button = Gtk.Button.NewFromIconName(icon);
        button.TooltipText = description;
        button.OnClicked += (_, _) => clicked();
        return button;
    }

    public static Gtk.ScrolledWindow Scroll(Gtk.Widget child)
    {
        var scroller = Gtk.ScrolledWindow.New();
        scroller.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroller.Child = child;
        scroller.Vexpand = true;
        scroller.Hexpand = true;
        return scroller;
    }

    public static Gtk.Label EllipsizedLabel(string? text = null)
    {
        var label = Gtk.Label.New(text);
        label.Xalign = 0;
        label.Ellipsize = Pango.EllipsizeMode.End;
        return label;
    }

    public static void Margins(Gtk.Widget widget, int horizontal, int vertical)
    {
        widget.MarginTop = widget.MarginBottom = vertical;
        widget.MarginStart = widget.MarginEnd = horizontal;
    }

    public static void Clear(Gtk.Box box)
    {
        while (box.GetFirstChild() is { } child)
            box.Remove(child);
    }

    public static Gio.Menu Menu(params (string Label, string Action)[][] sections)
    {
        var menu = Gio.Menu.New();
        foreach (var items in sections)
        {
            var section = Gio.Menu.New();
            foreach (var (label, action) in items)
                section.Append(label, $"win.{action}");
            menu.AppendSection(null, section);
        }
        return menu;
    }

    public static Gtk.SignalListItemFactory Factory(
        Func<Gtk.ListItem, Gtk.Widget> create, Action<Gtk.ListItem, Gtk.Widget> bind,
        Action<Gtk.Widget>? unbind = null)
    {
        var factory = Gtk.SignalListItemFactory.New();
        factory.OnSetup += (_, args) =>
        {
            var item = (Gtk.ListItem)args.Object;
            item.Child = create(item);
        };
        factory.OnBind += (_, args) =>
        {
            var item = (Gtk.ListItem)args.Object;
            if (item.Child is { } child)
                bind(item, child);
        };
        if (unbind is not null)
            factory.OnUnbind += (_, args) =>
            {
                if (((Gtk.ListItem)args.Object).Child is { } child)
                    unbind(child);
            };
        return factory;
    }

    public static void SetIcon(Gtk.Image image, Gio.Icon? icon, string fallback)
    {
        if (icon is null)
            image.SetFromIconName(fallback);
        else
            image.SetFromGicon(icon);
    }

}
