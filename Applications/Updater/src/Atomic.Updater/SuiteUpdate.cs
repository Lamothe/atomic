using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Atomic.Updater;

internal sealed partial class SuiteUpdate
{
    // The build-recipe workflow version this Updater speaks. A newer
    // fetched recipe does not lock the user out:see Install, which
    // bootstraps the fetched Updater and hands over to it.
    internal const string SupportedWorkflowVersion = "2";
    private const string BootstrappedVariable = "ATOMIC_UPDATER_BOOTSTRAPPED";
    internal const string Origin = "https://github.com/Lamothe/atomic.git";
    internal const string SuitePrefix = "/usr/local/lib/atomic-suite/current";
    private readonly string home, data, root, active, cache, remote, branch;
    private readonly Action<string> log;
    private readonly Target[] targets;
    private sealed record Target(string Id, string Name, string? Launcher);
    private sealed record Build(string? Revision, string? Source);

    internal SuiteUpdate(string assets, Action<string> log, string remote = Origin, string branch = "main")
    {
        this.log = log;
        this.remote = remote;
        this.branch = branch;
        home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        data = Xdg("XDG_DATA_HOME", ".local/share");
        root = Path.Combine(data, "atomic/updater");
        active = Path.Combine(root, "current");
        cache = Path.Combine(Xdg("XDG_CACHE_HOME", ".cache"), "atomic/updater/repo.git");
        targets = ReadTargets(File.ReadAllText(Path.Combine(assets, "targets.tsv")));
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9._-]+\z")]
    private static partial Regex IdPattern();
    [GeneratedRegex(@"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z")]
    private static partial Regex RevisionPattern();

    private static Target[] ReadTargets(string text)
    {
        var entries = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t') switch
            {
                [var id, var name, var launcher] when ValidId(id) && name.Length > 0 &&
                    (ValidId(launcher) || (id == "desktop" && launcher == "-")) => new Target(id, name, launcher == "-" ? null : launcher),
                _ => throw new IOException("Invalid ATOMIC target manifest.")
            }).ToArray();
        if (entries.Length == 0 || entries.Select(e => e.Id).Distinct().Count() != entries.Length)
            throw new IOException("Invalid ATOMIC target manifest.");
        return entries;
    }

    private static bool ValidId(string id) => id is not ("." or ".." or "-") && IdPattern().IsMatch(id);
    private string Xdg(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : Path.Combine(home, fallback);

    internal IEnumerable<(string Id, string Name, string? Revision)> List() =>
        targets.Select(target => (target.Id, target.Name, Installed(target).Revision));

    internal UpdateInfo Check()
    {
        using var updateLock = Lock();
        var latest = Fetch();
        return Describe(latest);
    }

    // Thrown (with the update lock released) to hand a mismatched update
    // over to the freshly published Updater from the fetched source.
    private sealed class BootstrapHandover(string[] arguments) : Exception
    {
        public string[] Arguments { get; } = arguments;
    }

    internal void Install(string[] selectedIds, string? requested)
    {
        try
        {
            using var updateLock = Lock();
            InstallLocked(selectedIds, requested);
        }
        catch (BootstrapHandover handover)
        {
            // The lock is released, so the new Updater can take it and
            // finish the update this process started.
            RunBootstrappedUpdater(handover.Arguments);
        }
    }

    private void InstallLocked(string[] selectedIds, string? requested)
    {
        var commit = Fetch();
        if (requested is not null && requested != commit)
            throw new IOException("The upstream version changed. Check for updates before building.");
        var available = ReadTargets(Git("show", $"{commit}:Applications/Updater/targets.tsv"));
        var selected = selectedIds.Length == 0 ? available : selectedIds.Distinct().Select(id =>
            available.FirstOrDefault(target => target.Id == id) ?? throw new ArgumentException($"Unknown target: {id}")).ToArray();
        var desktop = selected.Any(t => t.Id == "desktop");
        var legacy = desktop ? DesktopCompatibility() : null;
        using var scratch = new Scratch(root, ".atomic-update-");
        var source = Directory.CreateDirectory(Path.Combine(scratch.Path, "source")).FullName;
        var archive = Path.Combine(scratch.Path, "source.tar");
        Git("archive", "--format=tar", $"--output={archive}", commit);
        Run("tar", "-xf", archive, "-C", source);
        File.Delete(archive);
        var recipe = Path.Combine(source, "scripts/build-suite.sh");
        var workflowVersion = WorkflowVersion(recipe);
        if (workflowVersion != SupportedWorkflowVersion &&
            Environment.GetEnvironmentVariable(BootstrappedVariable) != "1")
            Bootstrap(recipe, source, commit, selectedIds, available);
        log("Selected: " + string.Join(", ", selected.Select(t => t.Name)));
        var tree = Path.Combine(scratch.Path, "tree");
        Exec(recipe, [tree, .. selected.Select(t => t.Id)], log, new Dictionary<string, string>
        {
            ["ATOMIC_BUILD_SOURCE"] = source,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        });
        log("Publishing to your account");
        Publish(tree, selected, commit, legacy);
        if (desktop) log("Sign out of ATOMIC Desktop and back in to load the new desktop build.");
        if (selected.Any(t => t.Launcher is not null)) log("Reopen any updated apps that are running.");
    }

    private static string? WorkflowVersion(string recipe)
    {
        var (code, output) = Exec(recipe, ["--selective-targets-version"], required: false);
        return code == 0 ? output.Trim() : null;
    }

    /// <summary>
    /// The fetched source speaks a newer workflow version than this
    /// Updater. Rather than refusing — which would lock out the very
    /// update that carries the new Updater — build and publish just the
    /// fetched Updater, then hand over to it to finish the update.
    /// </summary>
    private void Bootstrap(string recipe, string source, string commit, string[] selectedIds, Target[] available)
    {
        if (available.FirstOrDefault(target => target.Id == "updater") is not { } updater)
            throw new IOException("This source uses a newer updater workflow and does not include an ATOMIC Updater to bootstrap from.");
        log("This update needs a newer ATOMIC Updater. Installing it first, then restarting the update with it.");
        using var scratch = new Scratch(root, ".atomic-bootstrap-");
        var tree = Path.Combine(scratch.Path, "tree");
        Exec(recipe, [tree, "updater"], log, new Dictionary<string, string>
        {
            ["ATOMIC_BUILD_SOURCE"] = source,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
        });
        Publish(tree, [updater], commit, null);
        var arguments = new List<string> { "--remote", remote, "--branch", branch, "update" };
        if (selectedIds.Length == 0)
            arguments.Add("--all");
        else
            arguments.AddRange(selectedIds);
        arguments.Add("--revision");
        arguments.Add(commit);
        throw new BootstrapHandover([.. arguments]);
    }

    private void RunBootstrappedUpdater(string[] arguments)
    {
        var launcher = Path.Combine(active, "updater", "bin", "atomic-updater");
        if (!File.Exists(launcher))
            throw new IOException("The updated ATOMIC Updater was installed but its launcher is missing.");
        log("Restarting the update with the newer ATOMIC Updater.");
        var start = new ProcessStartInfo(launcher) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment[BootstrappedVariable] = "1";
        using var process = Process.Start(start) ?? throw new IOException("Could not start the updated ATOMIC Updater.");
        var stdout = Drain(process.StandardOutput, log);
        var stderr = Drain(process.StandardError, log);
        process.WaitForExit();
        stdout.GetAwaiter().GetResult();
        stderr.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new IOException($"The updated ATOMIC Updater could not finish the update (exit {process.ExitCode}).");
    }

    internal void InstallLauncher(string assets)
    {
        using var updateLock = Lock();
        using var scratch = new Scratch(root, ".atomic-update-");
        var tree = Path.Combine(scratch.Path, "tree");
        Exec(Path.Combine(assets, "stage.sh"), [tree], log);
        Publish(tree, [targets.Single(t => t.Id == "updater")], "bundled", null);
        log("ATOMIC Updater is available in your application menu.");
    }

    private FileStream Lock()
    {
        if (GetEffectiveUserId() == 0) throw new IOException("Run Updater as the account that uses ATOMIC.");
        Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { return File.Open(Path.Combine(root, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("Could not lock the update directory. Another ATOMIC update may be in progress.", ex); }
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUserId();

    private string Fetch()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        if (!File.Exists(Path.Combine(cache, "HEAD"))) Run("git", "init", "--quiet", "--bare", cache);
        Run("git", "check-ref-format", $"refs/heads/{branch}");
        log($"Fetching {branch} from {remote}");
        var environment = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" };
        string[] history = File.Exists(Path.Combine(cache, "shallow")) ? ["--unshallow"] : [];
        Exec("git", ["-C", cache, "fetch", "--no-tags", .. history, "--", remote,
            $"+refs/heads/{branch}:refs/atomic/upstream"], log, environment);
        var commit = Git("rev-parse", "FETCH_HEAD").Trim();
        if (!RevisionPattern().IsMatch(commit)) throw new IOException("Git returned an invalid source revision.");
        log("Upstream: " + Git("log", "-1", "--format=%h %s", commit).Trim());
        return commit;
    }

    private Build Installed(Target target)
    {
        var release = Path.Combine(active, target.Id);
        var revision = target.Id == "updater" && File.Exists(Path.Combine(release, ".updater-bundled")) ? "bundled"
            : ReadReceipt(Directory.Exists(release) ? release : SuitePrefix, ".revision");
        return new(revision, ReadReceipt(release, ".source-revision") ?? revision);
    }

    private static string? ReadReceipt(string directory, string file) => File.Exists(Path.Combine(directory, file))
        ? File.ReadAllText(Path.Combine(directory, file)).Trim() : null;

    private UpdateInfo Describe(string latest)
    {
        var builds = targets.Select(target => (Target: target, Build: Installed(target))).Where(pair =>
            pair.Target.Id != "updater" || pair.Build.Revision is not (null or "bundled")).ToArray();
        var known = builds.Select(pair => pair.Build.Source).OfType<string>().Distinct().Where(source =>
            RevisionPattern().IsMatch(source) && Exec("git", ["-C", cache, "merge-base", "--is-ancestor", source, latest], required: false).Code == 0).ToHashSet();
        var untracked = builds.Where(pair => pair.Build.Source is null || !known.Contains(pair.Build.Source)).Select(pair => pair.Target.Name).ToArray();
        var local = builds.Where(pair => pair.Build.Revision is not null && pair.Build.Revision != pair.Build.Source).Select(pair => pair.Target.Name).ToArray();
        var commits = new Dictionary<string, (string Subject, string Body, List<string> Components)>();
        if (known.Count == 1 && untracked.Length == 0 && local.Length == 0 && builds.Select(p => p.Build.Revision).Distinct().Count() == 1)
            Include(known.Single(), [], null);
        else
            foreach (var (target, build) in builds)
                if (build.Source is { } source && known.Contains(source) && source != latest)
                    Include(source, SourcePaths(target.Id), target.Name);
        var ordered = commits.Count == 0 ? [] : Git("rev-list", "--topo-order", latest).Split('\n')
            .Where(commits.ContainsKey).Select(id => commits[id]).Select(c => new Change(c.Subject, c.Body, [.. c.Components])).ToArray();
        return new(latest, ordered.Length > 0 ? "available" : untracked.Length + local.Length > 0 ? "untracked" : "current", untracked, local, ordered);

        void Include(string baseline, string[] paths, string? component)
        {
            var fields = Git(["log", "-z", "--format=%H%x00%s%x00%b", $"{baseline}..{latest}", "--", .. paths]).Split('\0');
            for (var i = 0; i + 2 < fields.Length; i += 3)
            {
                if (!commits.TryGetValue(fields[i], out var commit))
                    commits[fields[i]] = commit = (fields[i + 1] is { Length: > 0 } subject ? subject : "Untitled commit", fields[i + 2].Trim(), []);
                if (component is not null) commit.Components.Add(component);
            }
        }
    }

    private static string[] SourcePaths(string id)
    {
        const string gtk = "Applications/Shared/WindowChrome/GtkWindowChrome.cs";
        string[] paths = id switch
        {
            "desktop" => ["Desktop/"], "files" => ["Applications/Files/", gtk], "terminal" => ["Applications/Terminal/", gtk],
            "browser" => ["Applications/Browser/", "Applications/Shared/WindowChrome/controls.cjs", "Applications/Shared/WindowChrome/window.css"],
            "downloader" => ["Applications/Downloader/"], "studio" => ["Applications/Studio/"], "piano" => ["Applications/Piano/", gtk],
            "videos" => ["Applications/Videos/"], "slicer" => ["Applications/Slicer/", "scripts/install-slicer-profile.sh"],
            "viewer" => ["Applications/Atomic3dViewer/", gtk], "comfyui" => ["Applications/ComfyUILauncher/"],
            "home" => ["Applications/Home/"], "katana" => ["Applications/Katana/"], "updater" => ["Applications/Updater/"], _ => []
        };
        return id is "downloader" or "studio" or "videos" or "slicer" or "home" or "katana"
            ? [.. paths, "scripts/build-suite.sh", "Applications/Shared/profile.mjs", "Applications/Shared/WindowChrome/", "Applications/Slicer/package-lock.json"]
            : [.. paths, "scripts/build-suite.sh"];
    }

    private string Git(params string[] args) => Run("git", ["-C", cache, .. args]);
    private static string Run(string command, params string[] args) => Exec(command, args).Output;

    private static (int Code, string Output) Exec(string command, string[] args, Action<string>? output = null,
        Dictionary<string, string>? environment = null, bool required = true)
    {
        var start = new ProcessStartInfo(command) { UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (environment is not null) foreach (var (key, value) in environment) start.Environment[key] = value;
        using var process = Process.Start(start) ?? throw new IOException($"Could not start {command}.");
        process.StandardInput.Close();
        var stdout = output is null ? process.StandardOutput.ReadToEndAsync() : Drain(process.StandardOutput, output);
        var stderr = output is null ? process.StandardError.ReadToEndAsync() : Drain(process.StandardError, output);
        process.WaitForExit();
        var result = stdout.GetAwaiter().GetResult();
        var error = stderr.GetAwaiter().GetResult().Trim();
        if (required && process.ExitCode != 0) throw new IOException($"{Path.GetFileName(command)} exited with code {process.ExitCode}. {error}".TrimEnd());
        return (process.ExitCode, result);
    }

    private static async Task<string> Drain(StreamReader reader, Action<string> output)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line) output(line);
        return "";
    }

    private sealed class Scratch(string root, string prefix) : IDisposable
    {
        internal string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(root, prefix + Guid.NewGuid().ToString("N")),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
