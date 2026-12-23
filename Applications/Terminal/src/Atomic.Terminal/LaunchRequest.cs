namespace Atomic.Terminal;

internal sealed record LaunchRequest(bool Tab, string? Directory, string? Title, bool Maximise, bool Fullscreen, string[] Command)
{
    internal bool CanRestore => !Tab && Directory is null && Title is null && Command.Length == 0;

    internal const string Help = """
        Usage: ATOMIC Terminal [--new-window | --tab] [-d DIRECTORY] [-T TITLE]
                               [--maximize | --fullscreen] [-- COMMAND [ARGUMENTS...]]

        Open a shell in a new window, or append a tab to the active window.
        Use -- to run a command with its arguments instead of starting the shell.
        """;

    internal static LaunchRequest Parse(string[] args, string origin)
    {
        bool tab = false, window = false, maximise = false, fullscreen = false;
        string? directory = null, title = null;
        string[] command = [];
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                command = args[(i + 1)..];
                if (command.Length == 0 || command[0].Length == 0)
                    throw new ArgumentException("Pass a command after --.");
                break;
            }

            var option = arg.Split('=', 2);
            switch (option[0])
            {
                case "-d" or "--working-directory":
                    var path = Value();
                    if (path.Length == 0)
                        throw new ArgumentException("Pass a working directory.");
                    directory = Path.GetFullPath(path, origin);
                    if (!System.IO.Directory.Exists(directory))
                        throw new ArgumentException($"Working directory does not exist: {directory}");
                    break;
                case "-T" or "--title": title = Value(); break;
                case "--tab" when option.Length == 1: tab = true; break;
                case "--new-window" when option.Length == 1: window = true; break;
                case "--maximize" when option.Length == 1: maximise = true; break;
                case "--fullscreen" when option.Length == 1: fullscreen = true; break;
                default: throw new ArgumentException($"Unknown argument: {arg}");
            }

            string Value() => option.Length == 2 ? option[1] : ++i < args.Length ? args[i] :
                throw new ArgumentException($"Pass a value to {arg}.");
        }
        if (tab && window)
            throw new ArgumentException("Choose either --tab or --new-window.");
        if (fullscreen && maximise)
            throw new ArgumentException("Choose either --maximize or --fullscreen.");
        return new(tab, directory, title, maximise, fullscreen, command);
    }
}
