using System.ComponentModel;
using System.Text.Json;

namespace Atomic.Updater;

internal enum UpdateAction { Check, Install }
internal sealed record UpdateInfo(string Revision, string State, string[] Untracked, string[] Local, Change[] Commits);
internal sealed record Change(string Subject, string Body, string[] Components);
internal sealed record UpdateResult(int ExitCode, UpdateInfo? Info = null);
internal delegate Task<UpdateResult> RunUpdate(UpdateAction action, string? revision, Action<string> log);

internal sealed class UpdateWorkflow(string assets)
{
    internal async Task<UpdateResult> Run(UpdateAction action, string? revision, Action<string> log)
    {
        try
        {
            return await Task.Run(() =>
            {
                var suite = new SuiteUpdate(assets, line => log(line + "\n"));
                if (action is UpdateAction.Check)
                    return new UpdateResult(0, suite.Check());
                suite.Install([], revision);
                return new UpdateResult(0);
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            log($"Update failed: {ex.Message}\n");
            return new(1);
        }
    }

    internal static int CommandLine(string assets, string[] args)
    {
        const string usage = "Usage: atomic-updater [--remote URL] [--branch BRANCH] list | check [--json] | update (--all | TARGET...) [--revision REV] | install-launcher";
        if (args is ["--help" or "-h"])
        {
            Console.WriteLine(usage);
            return 0;
        }
        var remote = SuiteUpdate.Origin;
        var branch = "main";
        var i = 0;
        while (i + 1 < args.Length && args[i] is "--remote" or "--branch")
        {
            if (args[i] == "--remote") remote = args[i + 1];
            else branch = args[i + 1];
            i += 2;
        }
        var command = args.Skip(i).ToArray();
        var json = command is ["check", "--json"];
        Action<string> log = json ? Console.Error.WriteLine : Console.WriteLine;
        try
        {
            var suite = new SuiteUpdate(assets, log, remote, branch);
            switch (command)
            {
                case ["list"]:
                    foreach (var (id, name, revision) in suite.List())
                        log($"{id,-12} {name,-25} {revision ?? "—"}");
                    break;
                case ["check"] or ["check", "--json"]:
                    var info = suite.Check();
                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(info, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                        break;
                    }
                    log(info.State switch
                    {
                        "current" => "ATOMIC is up to date.",
                        "available" => "An ATOMIC update is available.",
                        _ => "The current installation could not be compared with upstream."
                    });
                    foreach (var change in info.Commits)
                        log($"  {change.Subject}" + (change.Components.Length == 0 ? "" : " · " + string.Join(", ", change.Components)));
                    if (info.Untracked.Length > 0) log("No comparable source revision for " + string.Join(", ", info.Untracked));
                    if (info.Local.Length > 0) log("This update replaces local builds of " + string.Join(", ", info.Local));
                    break;
                case ["install-launcher"]:
                    suite.InstallLauncher(assets);
                    break;
                case ["update", .. var options]:
                    var targets = new List<string>();
                    var all = false;
                    string? requested = null;
                    for (var j = 0; j < options.Length; j++)
                    {
                        if (options[j] == "--all") all = true;
                        else if (options[j] == "--revision" && j + 1 < options.Length && requested is null) requested = options[++j];
                        else if (!options[j].StartsWith('-')) targets.Add(options[j]);
                        else throw new ArgumentException(usage);
                    }
                    if (all == (targets.Count > 0)) throw new ArgumentException("Select target IDs or use --all.");
                    suite.Install(targets.ToArray(), requested);
                    break;
                default:
                    throw new ArgumentException(usage);
            }
            return 0;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            log($"Update failed: {ex.Message}");
            return 1;
        }
    }
}
