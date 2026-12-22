using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FileDragDrop
{
    public static void EnableDrag(Gtk.Widget widget, Func<Gio.File[]?> files)
    {
        var source = Gtk.DragSource.New();
        source.Actions = Gdk.DragAction.Copy;
        // Resolve item drags before the view's rubber-band gesture handles them.
        source.PropagationPhase = Gtk.PropagationPhase.Capture;
        source.OnPrepare += (_, _) =>
        {
            if (files() is not { Length: > 0 } locations)
                return null!;

            source.SetState(Gtk.EventSequenceState.Claimed);
            return MakeContent(locations);
        };
        // A Wayland drag can finish without a pointer release on this widget.
        source.OnDragEnd += (_, _) => source.Reset();
        widget.AddController(source);
    }

    public static void EnableDrop(Gtk.Widget widget, Func<double, double, Gio.File?> folder, Action<Gio.File, Gio.File[]> copy)
    {
        var target = Gtk.DropTarget.New(Gdk.FileList.GetGType(), Gdk.DragAction.Copy);
        target.OnDrop += (_, args) =>
        {
            if (folder(args.X, args.Y) is not { } destination)
                return false;
            var files = GetFiles(args.Value);
            if (files.Length == 0)
                return false;
            copy(destination, files);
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
