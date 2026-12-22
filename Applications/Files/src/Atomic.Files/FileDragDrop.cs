using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FileDragDrop
{
    private static readonly ConditionalWeakTable<Gdk.Drag, Gio.File[]> FileDrags = new();
    private const Gdk.DragAction TransferActions = Gdk.DragAction.Copy | Gdk.DragAction.Move;
    internal sealed record Destination(Gio.File Folder, Gtk.Widget? Highlight = null);

    public static void EnableDrag(Gtk.Widget widget, Func<Gio.File[]?> files)
    {
        var source = Gtk.DragSource.New();
        source.Actions = TransferActions;
        Gio.File[]? prepared = null;
        // Resolve item drags before the view's rubber-band gesture handles them.
        source.PropagationPhase = Gtk.PropagationPhase.Capture;
        source.OnPrepare += (_, _) =>
        {
            prepared = files();
            if (prepared is not { Length: > 0 } locations)
                return null!;

            source.SetState(Gtk.EventSequenceState.Claimed);
            return MakeContent(locations);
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
        Action<Gio.File, Gio.File[], bool> transfer)
    {
        var target = Gtk.DropTarget.New(Gdk.FileList.GetGType(), TransferActions);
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

        Gdk.DragAction ActionFor(Destination? destination)
        {
            if (destination is null || target.GetCurrentDrop() is not { } drop)
                return 0;
            if (drop.GetDrag() is { } drag && FileDrags.TryGetValue(drag, out var files))
            {
                var folder = destination.Folder;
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
            return drop.GetActions() & Gdk.DragAction.Copy;
        }

        Gdk.DragAction Hover(double x, double y)
        {
            var destination = locate(x, y);
            var action = ActionFor(destination);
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
            var action = ActionFor(destination);
            lastFolder = null;
            if (destination is null || action == 0)
                return false;
            var files = GetFiles(args.Value);
            if (files.Length == 0)
                return false;
            transfer(destination.Folder, files, action == Gdk.DragAction.Move);
            return true;
        };
        widget.AddController(target);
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
