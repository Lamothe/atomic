
namespace Atomic.Updater;

internal sealed partial class SuiteUpdate
{
    private string? DesktopCompatibility()
    {
        var installed = File.Exists(Path.Combine(SuitePrefix, "session/Atomic.Compositor"));
        const string wrapper = "/usr/local/bin/atomic-session";
        if (installed && (!File.Exists(wrapper) || !File.ReadAllText(wrapper).Contains("/atomic/updater/current/desktop/session", StringComparison.Ordinal)))
            throw new IOException("Run the suite installer once to enable per-user Desktop builds on this system.");
        var checkout = Path.Combine(home, "Projects/atomic/Desktop");
        if (File.Exists(Path.Combine(checkout, "scripts/atomic-dev.sh"))) return Path.Combine(checkout, "build/atomic");
        if (!installed) throw new IOException("Install the ATOMIC login session first, or keep the standard Desktop checkout for VT launches.");
        return null;
    }

    private void InstallLegacyDesktop(string source, string destination)
    {
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        var previous = Directory.CreateDirectory(Path.Combine(parent, ".atomic-before-update-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Run("cp", "-a", "--reflink=auto", Path.Combine(source, "."), previous);
            if (Directory.Exists(destination) || IsLink(destination))
            {
                Run("mv", "--exchange", "--no-copy", "-T", "--", previous, destination);
                log($"Previous desktop build: {previous}");
            }
            else Directory.Move(previous, destination);
        }
        catch { Directory.Delete(previous, true); throw; }
    }

    private void MigrateVideos()
    {
        var checkout = Path.Combine(home, "Projects/atomic/Applications/Videos");
        var config = Environment.GetEnvironmentVariable("ATOMIC_VIDEOS_CONFIG_DIR") ?? Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "atomic/atomic-videos");
        var legacyConfig = Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "atomic/home-theatre");
        foreach (var file in new[] { "settings.local.json", "history.local.json", "history.mercury.local.json" })
        {
            var source = Path.Combine(legacyConfig, file);
            if (!File.Exists(source)) source = Path.Combine(checkout, file);
            var destination = Path.Combine(config, file);
            if (!File.Exists(source) || File.Exists(destination) || IsLink(destination)) continue;
            Directory.CreateDirectory(config, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var scratch = new Scratch(config, ".atomic-videos-");
            var copy = Path.Combine(scratch.Path, file);
            File.Copy(source, copy);
            File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var result = Exec("ln", ["-T", "--", copy, destination], required: false);
            if (result.Code != 0 && !File.Exists(destination) && !IsLink(destination))
                throw new IOException($"Could not install Videos settings: {destination}");
        }
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static void ReplaceLink(string path, string destination)
    {
        using var scratch = new Scratch(Path.GetDirectoryName(path)!, ".atomic-link-");
        var link = Path.Combine(scratch.Path, "link");
        Directory.CreateSymbolicLink(link, destination);
        Run("mv", "-Tf", "--", link, path);
    }

    internal static string DesktopExecPath(string path) => '"' + path.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal)
        .Replace("$", "\\$", StringComparison.Ordinal).Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "%%", StringComparison.Ordinal) + '"';

    private string LauncherText(string entry, Target target)
    {
        var path = Path.Combine(active, target.Id);
        var oldCommand = $"{SuitePrefix}/bin/{target.Launcher}";
        var command = Path.Combine(path, "bin", target.Launcher!);
        return string.Join('\n', File.ReadLines(entry).Select(line =>
        {
            var prefix = "Exec=" + oldCommand;
            if (line == prefix || line.StartsWith(prefix + " ", StringComparison.Ordinal))
                return "Exec=" + DesktopExecPath(command) + line[prefix.Length..];
            if (line == "TryExec=" + oldCommand) return "TryExec=" + command;
            const string icon = "Icon=" + SuitePrefix + "/";
            return line.StartsWith(icon, StringComparison.Ordinal) ? $"Icon={path}/{line[icon.Length..]}" : line;
        })) + '\n';
    }

    private void KeepFilesIcon(string tree, Target target)
    {
        const string relative = "Applications/Files/atomic-files.png";
        var icon = Path.Combine(tree, "release", relative);
        if (File.Exists(icon)) return;
        var entry = Path.Combine(tree, "system/applications", target.Launcher + ".desktop");
        var text = File.ReadAllText(entry);
        const string generic = "\nIcon=system-file-manager\n";
        if (!text.Contains(generic, StringComparison.Ordinal)) return;
        foreach (var path in new[] { Path.Combine(active, "files"), Path.Combine(data, "atomic/files-app/current") })
        {
            var previous = Path.Combine(path, relative);
            if (!File.Exists(previous)) continue;
            File.Copy(previous, icon);
            File.WriteAllText(entry, text.Replace(generic, $"\nIcon={SuitePrefix}/{relative}\n", StringComparison.Ordinal));
            return;
        }
    }

    private void Publish(string tree, Target[] selected, string commit, string? legacy)
    {
        var releases = Directory.CreateDirectory(Path.Combine(root, "releases")).FullName;
        var sets = Directory.CreateDirectory(Path.Combine(root, "sets")).FullName;
        var menu = Directory.CreateDirectory(Path.Combine(data, "applications")).FullName;
        var payload = Path.Combine(tree, "release");
        foreach (var target in selected)
        {
            if (target.Launcher is { } launcher)
            {
                if (!IsExecutable(Path.Combine(payload, "bin", launcher))) throw new IOException($"Build did not produce {launcher}.");
            }
            else if (!File.Exists(Path.Combine(payload, "session/libcoreclr.so")) || !IsExecutable(Path.Combine(payload, "session/Atomic.Compositor")))
                throw new IOException("Build did not produce a complete ATOMIC Desktop.");
        }
        if (selected.FirstOrDefault(target => target.Id == "files") is { } files) KeepFilesIcon(tree, files);
        using var entries = new Scratch(menu, ".atomic-menu-");
        foreach (var target in selected.Where(t => t.Launcher is not null))
        {
            var filename = target.Launcher + ".desktop";
            var destination = Path.Combine(entries.Path, filename);
            File.WriteAllText(destination, LauncherText(Path.Combine(tree, "system/applications", filename), target));
            Run("desktop-file-validate", destination);
        }
        var release = Path.Combine(releases, "build-" + Guid.NewGuid().ToString("N"));
        var routes = Directory.CreateDirectory(Path.Combine(sets, "set-" + Guid.NewGuid().ToString("N"))).FullName;
        var published = false;
        var previousRoutes = IsLink(active) ? new DirectoryInfo(active).ResolveLinkTarget(true)?.FullName : null;
        try
        {
            File.WriteAllText(Path.Combine(payload, ".revision"), commit + '\n');
            Directory.Move(payload, release);
            if (Directory.Exists(active))
                foreach (var entry in new DirectoryInfo(active).EnumerateFileSystemInfos())
                    if (entry.LinkTarget is { } link && !selected.Any(t => t.Id == entry.Name))
                        Directory.CreateSymbolicLink(Path.Combine(routes, entry.Name), link);
            foreach (var target in selected) Directory.CreateSymbolicLink(Path.Combine(routes, target.Id), release);
            if (selected.Any(t => t.Id == "videos")) MigrateVideos();
            if (legacy is not null) InstallLegacyDesktop(Path.Combine(release, "session"), legacy);
            ReplaceLink(active, routes);
            published = true;
            foreach (var entry in Directory.EnumerateFiles(entries.Path)) File.Move(entry, Path.Combine(menu, Path.GetFileName(entry)), overwrite: true);
            foreach (var (key, path) in new[] { ("files", "atomic/files-app/current"), ("browser", "atomic-browser/current") })
                if (selected.Any(t => t.Id == key) && IsLink(Path.Combine(data, path))) ReplaceLink(Path.Combine(data, path), Path.Combine(active, key));
            if (selected.Any(t => t.Launcher is not null) && File.Exists("/usr/bin/update-desktop-database"))
                Exec("/usr/bin/update-desktop-database", [menu], required: false);
            log("Builds published.");
            try { Prune(releases, sets, routes, previousRoutes); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log($"Old releases retained: {ex.Message}"); }
        }
        finally
        {
            if (!published)
            {
                Directory.Delete(routes, recursive: true);
                if (Directory.Exists(release)) Directory.Delete(release, recursive: true);
            }
        }
    }

    private static bool IsExecutable(string path) => File.Exists(path) && (File.GetUnixFileMode(path) &
        (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    private void Prune(string releases, string sets, string current, string? previous)
    {
        // A running app can outlive the two most recent sets. Keep any release
        // still referenced by an executable, directory, descriptor or memory map.
        var keep = new HashSet<string>(StringComparer.Ordinal);
        // .NET wildcards do not support bracket expressions.
        var users = Directory.EnumerateDirectories("/proc").Where(path => char.IsAsciiDigit(Path.GetFileName(path)[0]));
        foreach (var proc in users)
        {
            try
            {
                foreach (var link in new[] { Path.Combine(proc, "exe"), Path.Combine(proc, "cwd") }
                    .Concat(Directory.EnumerateFileSystemEntries(Path.Combine(proc, "fd"))))
                    if (new FileInfo(link).LinkTarget is { } target) Keep(target);
                foreach (var line in File.ReadLines(Path.Combine(proc, "maps")))
                    if (line.IndexOf(releases + '/', StringComparison.Ordinal) is var i && i >= 0) Keep(line[i..]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var set in Directory.EnumerateDirectories(sets, "set-*"))
        {
            if (set == current || set == previous)
            {
                foreach (var entry in new DirectoryInfo(set).EnumerateFileSystemInfos())
                    if (entry.LinkTarget is { } link) Keep(link);
            }
            else Directory.Delete(set, recursive: true);
        }
        foreach (var release in Directory.EnumerateDirectories(releases, "build-*"))
            if (!keep.Contains(release)) { Directory.Delete(release, recursive: true); log($"Removed superseded release: {Path.GetFileName(release)}"); }

        void Keep(string path)
        {
            if (!path.StartsWith(releases + '/', StringComparison.Ordinal)) return;
            var name = path[(releases.Length + 1)..].Split('/', 2)[0];
            if (name.Length > 0) keep.Add(Path.Combine(releases, name));
        }
    }
}
