using System.Runtime.InteropServices;

namespace Atomic.Files;

internal static class FileApps
{
    private static readonly Gio.Internal.AsyncReadyCallback OnDefaultLaunched = CompleteDefault;

    public static async Task<bool> LaunchDefault(Gio.File file, Gio.AppLaunchContext context)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var uri = GLib.Internal.NonNullableUtf8StringOwnedHandle.Create(file.GetUri());
        var state = GCHandle.Alloc(completion);
        try
        {
            Gio.Internal.AppInfo.LaunchDefaultForUriAsync(uri, context.Handle.DangerousGetHandle(),
                IntPtr.Zero, OnDefaultLaunched, GCHandle.ToIntPtr(state));
        }
        catch
        {
            state.Free();
            throw;
        }
        return await completion.Task;
    }

    public static (Gio.AppInfo[] Apps, Gio.AppInfo? DefaultApp) ForType(string type)
    {
        var choices = new List<Gio.AppInfo>();
        var preferred = Gio.AppInfoHelper.GetDefaultForType(type, mustSupportUris: false);
        var registered = Gio.AppInfoHelper.GetAllForType(type);
        try
        {
            GLib.List.Foreach(registered, pointer =>
            {
                var app = new Gio.AppInfoHelper(new GObject.Internal.ObjectHandle(pointer, true));
                if (preferred is null || !app.Equal(preferred))
                    choices.Add(app);
                else
                    app.Dispose();
            });
        }
        finally
        {
            // Free the full GList; the generated handle frees only its first node.
            GLib.Internal.List.Free(registered.Handle);
            registered.Handle.SetHandleAsInvalid();
        }

        var sorted = choices.OrderBy(app => app.GetDisplayName(), StringComparer.CurrentCultureIgnoreCase);
        return ((preferred is not null ? sorted.Prepend(preferred) : sorted).ToArray(), preferred);
    }

    public static void Launch(Gio.AppInfo app, Gio.File file, Gio.AppLaunchContext context)
    {
        using var arguments = GLib.Internal.List.Prepend(GLib.Internal.ListUnownedHandle.NullHandle, Handle(file));
        try
        {
            if (Gio.Internal.AppInfo.Launch(Handle(app), arguments, Handle(context), out var handle))
                return;
            if (handle.IsInvalid)
                throw new IOException($"Could not open the file with {app.GetDisplayName()}.");

            using var error = new GLib.Error(handle);
            throw new IOException(error.Message);
        }
        finally
        {
            GLib.Internal.List.Free(arguments);
            GC.KeepAlive(file);
            GC.KeepAlive(app);
            GC.KeepAlive(context);
        }
    }

    private static IntPtr Handle(object instance) => ((GObject.Object)instance).Handle.DangerousGetHandle();

    private static void CompleteDefault(nint source, nint result, nint data)
    {
        var state = GCHandle.FromIntPtr(data);
        var completion = (TaskCompletionSource<bool>)state.Target!;
        state.Free();
        try
        {
            var opened = Gio.Internal.AppInfo.LaunchDefaultForUriFinish(result, out var handle);
            if (opened || handle.IsInvalid)
            {
                completion.SetResult(opened);
                return;
            }

            using var error = new GLib.Error(handle);
            var domain = Gio.Functions.IoErrorQuark();
            if (error.Matches(domain, (int)Gio.IOErrorEnum.NotSupported) || error.Matches(domain, (int)Gio.IOErrorEnum.NotFound))
                completion.SetResult(false);
            else
                completion.SetException(new IOException(error.Message));
        }
        catch (Exception error)
        {
            completion.TrySetException(error);
        }
    }
}
