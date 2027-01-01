using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FileDragDrop
{
    private static readonly ConditionalWeakTable<Gdk.Drag, Sources> FileDrags = new();
    private const Gdk.DragAction TransferActions = Gdk.DragAction.Copy | Gdk.DragAction.Move;
    internal abstract record Sources;
    internal sealed record FileSources(Gio.File[] Files) : Sources;
    internal sealed record DriveSources(GoogleDriveTransfers.Download[] Files, Func<bool> IsAvailable) : Sources;
    internal sealed record Destination(BrowserLocation Location, Gtk.Widget? Highlight = null);

    public static void EnableDrag(Gtk.Widget widget, Func<Sources?> files)
    {
        var source = Gtk.DragSource.New();
        source.Actions = TransferActions;
        Sources? prepared = null;
        // Resolve item drags before the view's rubber-band gesture handles them.
        source.PropagationPhase = Gtk.PropagationPhase.Capture;
        source.OnPrepare += (_, _) =>
        {
            prepared = files();
            if (prepared is null or FileSources { Files.Length: 0 } or DriveSources { Files.Length: 0 })
                return null!;

            source.Actions = prepared is DriveSources ? Gdk.DragAction.Copy : TransferActions;
            source.SetState(Gtk.EventSequenceState.Claimed);
            return prepared is FileSources locations ? MakeContent(locations.Files) : MakeDriveContent();
        };
        source.OnDragBegin += (_, args) =>
        {
            if (prepared is { } locations)
                FileDrags.Add(args.Drag, locations);
            prepared = null;
        };
        // A Wayland drag can finish without a pointer release on this widget.
        source.OnDragEnd += (_, args) =>
        {
            // A file-manager drop target transfers the files itself.
            FileDrags.Remove(args.Drag);
            prepared = null;
            source.Reset();
        };
        widget.AddController(source);
    }

    public static void EnableDrop(Gtk.Widget widget, Func<double, double, Destination?> locate,
        Action<BrowserLocation, Sources, bool> transfer)
    {
        AddTarget(Gdk.FileList.GetGType(), drive: false);
        AddTarget(Gio.ListStore.GetGType(), drive: true);

        void AddTarget(GObject.Type type, bool drive)
        {
            var target = Gtk.DropTarget.New(type, drive ? Gdk.DragAction.Copy : TransferActions);
            Gtk.Widget? highlighted = null;
            Gio.File? lastFolder = null;
            bool sameFilesystem = false;

            void Highlight(Gtk.Widget? next)
            {
                if (ReferenceEquals(highlighted, next))
                    return;
                highlighted?.RemoveCssClass("file-drop-target");
                highlighted = next;
                highlighted?.AddCssClass("file-drop-target");
            }

            Gdk.DragAction ActionFor(Destination? destination, Gdk.Drop drop, Sources? sources)
            {
                if (destination is null || drive && sources is not DriveSources || !CanCopy(sources, destination.Location))
                    return 0;
                var copy = drop.GetActions() & Gdk.DragAction.Copy;
                if (drive || destination.Location.IsGoogleDrive)
                    return copy;

                if (sources is FileSources(var files) && drop.GetDrag() is not null)
                {
                    var folder = destination.Location.File;
                    if (files.Any(file => folder.Equal(file) || folder.HasPrefix(file)))
                        return 0;
                    if (lastFolder is null || !lastFolder.Equal(folder))
                    {
                        lastFolder = folder;
                        sameFilesystem = FileSystem.ShareLocalFilesystem(files, folder);
                    }
                    if (sameFilesystem && (drop.GetActions() & Gdk.DragAction.Move) != 0 &&
                        (drop.GetDevice().GetModifierState() & Gdk.ModifierType.ControlMask) == 0)
                        return Gdk.DragAction.Move;
                }
                return copy;
            }

            Gdk.DragAction Hover(double x, double y)
            {
                var destination = locate(x, y);
                var action = target.GetCurrentDrop() is { } drop ? ActionFor(destination, drop, SourcesFor(drop)) : 0;
                Highlight(action != 0 ? destination?.Highlight : null);
                return action;
            }

            target.OnEnter += (_, args) => Hover(args.X, args.Y);
            target.OnMotion += (_, args) => Hover(args.X, args.Y);
            target.OnLeave += (_, _) =>
            {
                Highlight(null);
                lastFolder = null;
            };
            target.OnDrop += (_, args) =>
            {
                Highlight(null);
                var destination = locate(args.X, args.Y);
                var drop = target.GetCurrentDrop();
                var sources = drop is null ? null : SourcesFor(drop);
                var action = drop is null ? 0 : ActionFor(destination, drop, sources);
                lastFolder = null;
                if (destination is null || action == 0)
                    return false;
                if (!drive && sources is null)
                    sources = new FileSources(GetFiles(args.Value));
                if (sources is null or FileSources { Files.Length: 0 } || !CanCopy(sources, destination.Location))
                    return false;
                transfer(destination.Location, sources, action == Gdk.DragAction.Move);
                return true;
            };
            widget.AddController(target);
        }
    }

    private static Sources? SourcesFor(Gdk.Drop drop) => drop.GetDrag() is { } drag && FileDrags.TryGetValue(drag, out var sources)
        ? sources : null;

    internal static bool CanCopy(Sources? sources, BrowserLocation destination) => sources switch
    {
        DriveSources drive => !destination.IsGoogleDrive && destination.File.GetPath() is not null && drive.IsAvailable(),
        FileSources files when destination.IsGoogleDrive => files.Files.All(file => file.GetPath() is not null),
        _ => true
    };

    private static Gdk.ContentProvider MakeDriveContent()
    {
        // This GTK format stays in-process. Only local sources offer a URI list.
        using var marker = Gio.ListStore.New(Gio.FileInfo.GetGType());
        using var value = new GObject.Value().Init(Gio.ListStore.GetGType());
        try
        {
            value.SetObject(marker);
            return Gdk.ContentProvider.NewForValue(value);
        }
        finally { value.Unset(); }
    }

    private static Gdk.ContentProvider MakeContent(Gio.File[] files)
    {
        using var boxedFiles = Gdk.FileList.NewFromArray(files, (uint)files.Length);
        var value = new GObject.Value().Init(Gdk.FileList.GetGType());
        try
        {
            value.SetBoxed(boxedFiles.Handle.DangerousGetHandle());
            return Gdk.ContentProvider.NewForValue(value);
        }
        finally
        {
            value.Unset();
        }
    }

    private static Gio.File[] GetFiles(GObject.Value value)
    {
        var pointer = value.GetBoxed();
        if (pointer == IntPtr.Zero)
            return [];

        // GTK owns this list and its GFiles. Copy only the URIs before the drop ends.
        var result = new List<Gio.File>();
        for (var node = GetNativeFiles(pointer); node != IntPtr.Zero; node = Marshal.ReadIntPtr(node, IntPtr.Size))
        {
            using var uri = Gio.Internal.File.GetUri(Marshal.ReadIntPtr(node));
            result.Add(Gio.FileHelper.NewForUri(uri.ConvertToString()));
        }
        return result.ToArray();
    }

    [DllImport("libgtk-4.so.1", EntryPoint = "gdk_file_list_get_files")]
    private static extern IntPtr GetNativeFiles(IntPtr fileList);
}
