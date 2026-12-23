using Atomic.Terminal;
using System.Runtime.InteropServices;

if (args is ["-h" or "--help"])
{
    Console.WriteLine(LaunchRequest.Help);
    return 0;
}
try { LaunchRequest.Parse(args, Environment.CurrentDirectory); }
catch (ArgumentException error)
{
    Console.Error.WriteLine($"{TerminalApplication.Name}: {error.Message}");
    return 2;
}

if (!NativeLibrary.TryLoad(Vte.Library, out var vte))
{
    Console.Error.WriteLine("ATOMIC Terminal requires GTK 4 VTE. On Fedora, install vte291-gtk4.");
    return 1;
}
NativeLibrary.Free(vte);
Adw.Module.Initialize();
GLib.Functions.SetApplicationName(TerminalApplication.Name);
var separate = Environment.GetEnvironmentVariable("ATOMIC_TERMINAL_NEW_INSTANCE") == "1" ||
    Environment.GetEnvironmentVariable("ATOMIC_FILES_NEW_INSTANCE") == "1";
var terminal = new TerminalApplication(separate);
return terminal.GtkApp.RunWithSynchronizationContext([TerminalApplication.Id, .. args]);
