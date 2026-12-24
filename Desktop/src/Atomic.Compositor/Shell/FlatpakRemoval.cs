using System.Runtime.InteropServices;

namespace Atomic.Desktop.Compositor;

internal static partial class FlatpakRemoval
{
    private const string Flatpak = "libflatpak.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string Gio = "libgio-2.0.so.0";
    private const int AppRefKind = 0;
    private const int UninstallOperation = 3;

    internal static void Run(string launcher, string app)
    {
        var root = RealPath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(launcher)!, "../../..")));
        var deployed = RealPath(launcher);
        var name = Path.GetFileNameWithoutExtension(launcher);
        var relative = Path.GetRelativePath(Path.Combine(root, "app", name), deployed).Split('/');
        if (relative.Length < 3 || relative[0] == "..")
            throw new IOException("The Flatpak launcher does not point into the installed app.");

        using var user = new ObjectRef(Require(flatpak_installation_new_user(0, out var error), error));
        if (Matches(user.Handle, root))
        {
            Remove(user.Handle, deployed, name, relative[0], relative[1], app);
            return;
        }
        var systems = Require(flatpak_get_system_installations(0, out error), error);
        try
        {
            var data = Marshal.ReadIntPtr(systems);
            var count = Marshal.ReadInt32(systems, IntPtr.Size);
            for (var i = 0; i < count; i++)
            {
                var system = Marshal.ReadIntPtr(data, i * IntPtr.Size);
                if (!Matches(system, root)) continue;
                Remove(system, deployed, name, relative[0], relative[1], app);
                return;
            }
            throw new IOException("This launcher does not belong to a configured Flatpak installation.");
        }
        finally { g_ptr_array_unref(systems); }
    }

    private static bool Matches(nint installation, string root)
    {
        using var path = new ObjectRef(flatpak_installation_get_path(installation));
        var nativePath = g_file_get_path(path.Handle);
        try { return TryRealPath(Text(nativePath)) == root; }
        finally { g_free(nativePath); }
    }

    private static void Remove(nint installation, string deployed, string name, string arch, string branch, string app)
    {
        using var installed = new ObjectRef(Require(flatpak_installation_get_installed_ref(installation, AppRefKind, name, arch, branch, 0, out var error), error));
        var deployDir = RealPath(Text(flatpak_installed_ref_get_deploy_dir(installed.Handle)));
        if (!deployed.StartsWith(deployDir + '/', StringComparison.Ordinal))
            throw new IOException("The Flatpak launcher does not match the installed app.");
        var reference = flatpak_ref_format_ref(installed.Handle);
        string appRef;
        try { appRef = Text(reference); }
        finally { g_free(reference); }
        var scope = flatpak_installation_get_is_user(installation) != 0 ? "user installation" : "system installation";
        var id = Text(flatpak_installation_get_id(installation));
        if (id is not ("" or "default")) scope += $" ({id})";
        using var transaction = new ObjectRef(Require(flatpak_transaction_new_for_installation(installation, 0, out error), error));
        flatpak_transaction_set_disable_dependencies(transaction.Handle, 1);
        flatpak_transaction_set_disable_related(transaction.Handle, 1);
        if (flatpak_transaction_add_uninstall(transaction.Handle, appRef, out error) == 0)
            throw TakeError(error);
        var declined = false;
        Exception? callbackError = null;
        Ready ready = (resolved, _) =>
        {
            try
            {
                var operations = flatpak_transaction_get_operations(resolved);
                try
                {
                    if (operations == 0 || Marshal.ReadIntPtr(operations, IntPtr.Size) != 0)
                        throw new IOException("Flatpak proposed changes beyond removing the selected app.");
                    var operation = Marshal.ReadIntPtr(operations);
                    if (flatpak_transaction_operation_get_operation_type(operation) != UninstallOperation ||
                        Text(flatpak_transaction_operation_get_ref(operation)) != appRef)
                        throw new IOException("Flatpak proposed changes beyond removing the selected app.");
                }
                finally { g_list_free(operations); }
                declined = !ShellUninstall.Confirm(app, $"Flatpak will remove this app from the {scope}:", [appRef]);
                return declined ? 0 : 1;
            }
            catch (Exception failure) { callbackError = failure; return 0; }
        };
        var signal = g_signal_connect_data(transaction.Handle, "ready-pre-auth", Marshal.GetFunctionPointerForDelegate(ready), 0, 0, 0);
        if (signal == 0) throw new IOException("Could not register Flatpak removal confirmation.");
        try
        {
            if (flatpak_transaction_run(transaction.Handle, 0, out error) == 0)
            {
                var failure = TakeError(error);
                if (callbackError is not null) throw callbackError;
                if (!declined) throw failure;
            }
        }
        finally
        {
            g_signal_handler_disconnect(transaction.Handle, signal);
            GC.KeepAlive(ready);
        }
    }

    private static string? TryRealPath(string path)
    {
        var resolved = realpath(path, 0);
        if (resolved == 0) return null;
        try { return Text(resolved); }
        finally { free(resolved); }
    }
    private static string RealPath(string path) => TryRealPath(path) ?? throw new IOException($"Could not resolve {path}.");
    private static string Text(nint pointer) => Marshal.PtrToStringUTF8(pointer) ?? "";
    private static nint Require(nint result, nint error) => result != 0 ? result : throw TakeError(error);
    private static IOException TakeError(nint error)
    {
        if (error == 0) return new IOException("Flatpak did not complete the operation.");
        try { return new IOException(Text(Marshal.ReadIntPtr(error, 8))); }
        finally { g_error_free(error); }
    }
    private sealed class ObjectRef(nint handle) : IDisposable
    {
        internal nint Handle => handle;
        public void Dispose() => g_object_unref(handle);
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Ready(nint transaction, nint userData);

    [LibraryImport(Flatpak)] private static partial nint flatpak_installation_new_user(nint cancellable, out nint error);
    [LibraryImport(Flatpak)] private static partial nint flatpak_get_system_installations(nint cancellable, out nint error);
    [LibraryImport(Flatpak)] private static partial nint flatpak_installation_get_path(nint installation);
    [LibraryImport(Flatpak)] private static partial nint flatpak_installation_get_id(nint installation);
    [LibraryImport(Flatpak)] private static partial int flatpak_installation_get_is_user(nint installation);
    [LibraryImport(Flatpak, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint flatpak_installation_get_installed_ref(nint installation, int kind, string name, string arch, string branch, nint cancellable, out nint error);
    [LibraryImport(Flatpak)] private static partial nint flatpak_installed_ref_get_deploy_dir(nint installed);
    [LibraryImport(Flatpak)] private static partial nint flatpak_ref_format_ref(nint reference);
    [LibraryImport(Flatpak)] private static partial nint flatpak_transaction_new_for_installation(nint installation, nint cancellable, out nint error);
    [LibraryImport(Flatpak)] private static partial void flatpak_transaction_set_disable_dependencies(nint transaction, int disabled);
    [LibraryImport(Flatpak)] private static partial void flatpak_transaction_set_disable_related(nint transaction, int disabled);
    [LibraryImport(Flatpak, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int flatpak_transaction_add_uninstall(nint transaction, string reference, out nint error);
    [LibraryImport(Flatpak)] private static partial int flatpak_transaction_run(nint transaction, nint cancellable, out nint error);
    [LibraryImport(Flatpak)] private static partial nint flatpak_transaction_get_operations(nint transaction);
    [LibraryImport(Flatpak)] private static partial int flatpak_transaction_operation_get_operation_type(nint operation);
    [LibraryImport(Flatpak)] private static partial nint flatpak_transaction_operation_get_ref(nint operation);
    [LibraryImport(GObject, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nuint g_signal_connect_data(nint instance, string signal, nint handler, nint data, nint destroy, int flags);
    [LibraryImport(GObject)] private static partial void g_signal_handler_disconnect(nint instance, nuint handler);
    [LibraryImport(GObject)] private static partial void g_object_unref(nint instance);
    [LibraryImport(Gio)] private static partial nint g_file_get_path(nint file);
    [LibraryImport(GLib)] private static partial void g_list_free(nint list);
    [LibraryImport(GLib)] private static partial void g_ptr_array_unref(nint array);
    [LibraryImport(GLib)] private static partial void g_error_free(nint error);
    [LibraryImport(GLib)] private static partial void g_free(nint pointer);
    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] private static partial nint realpath(string path, nint buffer);
    [LibraryImport("libc")] private static partial void free(nint pointer);
}
