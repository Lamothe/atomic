using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class VolumeAccess
{
    // GirCore 0.7 exposes these asynchronous entry points through the generated
    // native bindings. Complete and release the managed task in the GIO callback.
    private static readonly Gio.Internal.AsyncReadyCallback Completion = Complete;
    private delegate bool Finish(IntPtr source, IntPtr result, out GLib.Internal.ErrorOwnedHandle error);

    public static Task Mount(Gio.File location, Gtk.Window window, Gio.Cancellable cancellation) =>
        Run((operation, done) => Gio.Internal.File.MountEnclosingVolume(
                Handle(location), Gio.MountMountFlags.None, Handle(operation), Handle(cancellation), Completion, done),
            Gio.Internal.File.MountEnclosingVolumeFinish, window, allowAlreadyMounted: true);

    public static Task Disconnect(Gio.Mount mount, Gtk.Window window) =>
        Run((operation, done) => Gio.Internal.Mount.UnmountWithOperation(
                Handle(mount), Gio.MountUnmountFlags.None, Handle(operation), IntPtr.Zero, Completion, done),
            Gio.Internal.Mount.UnmountWithOperationFinish, window, allowAlreadyMounted: false);

    public static IReadOnlyList<Gio.Mount> GetMounts(Gio.VolumeMonitor monitor)
    {
        var list = monitor.GetMounts();
        if (list is null)
            return [];

        try
        {
            var mounts = new List<Gio.Mount>();
            for (uint index = 0, length = GLib.List.Length(list); index < length; index++)
            {
                var pointer = GLib.List.NthData(list, index);
                mounts.Add(new Gio.MountHelper(new GObject.Internal.ObjectHandle(pointer, true)));
            }
            return mounts;
        }
        finally
        {
            list.Handle.Dispose();
        }
    }

    private static async Task Run(
        Action<Gtk.MountOperation, IntPtr> begin, Finish finish, Gtk.Window window, bool allowAlreadyMounted)
    {
        using var operation = Gtk.MountOperation.New(window);
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = GCHandle.Alloc(new Request(result, finish, allowAlreadyMounted));
        try
        {
            begin(operation, GCHandle.ToIntPtr(state));
        }
        catch
        {
            state.Free();
            throw;
        }

        await result.Task;
    }

    private static void Complete(IntPtr source, IntPtr result, IntPtr data)
    {
        var state = GCHandle.FromIntPtr(data);
        var request = (Request)state.Target!;
        state.Free();
        try
        {
            if (request.Finish(source, result, out var handle))
            {
                request.Result.SetResult();
                return;
            }

            using var error = new GLib.Error(handle);
            var domain = Gio.Functions.IoErrorQuark();
            if (error.Matches(domain, (int)Gio.IOErrorEnum.AlreadyMounted) && request.AllowAlreadyMounted)
                request.Result.SetResult();
            else if (error.Matches(domain, (int)Gio.IOErrorEnum.Cancelled) ||
                     error.Matches(domain, (int)Gio.IOErrorEnum.FailedHandled))
                request.Result.SetCanceled();
            else
                request.Result.SetException(new IOException(error.Message));
        }
        catch (Exception error)
        {
            request.Result.TrySetException(error);
        }
    }

    private static IntPtr Handle(object instance) =>
        ((GObject.Object)instance).Handle.DangerousGetHandle();

    private sealed record Request(TaskCompletionSource Result, Finish Finish, bool AllowAlreadyMounted);
}
