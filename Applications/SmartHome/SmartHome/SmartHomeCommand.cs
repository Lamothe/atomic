using System.Text.Json;
using Atomic.SmartHome.Services;

namespace Atomic.SmartHome;

internal static class SmartHomeCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string[] args, ISmartHomeService home, CancellationToken cancellationToken)
    {
        if (args is ["list"])
        {
            foreach (var device in await home.GetDevicesAsync(cancellationToken))
            {
                Console.WriteLine($"{device.Id}\t{device.Name}\t{device.DeviceType}\t{device.RoomName}");
            }
            return 0;
        }

        var check = args[0] == "check";
        var actions = args switch
        {
            ["run" or "check", var file] => JsonSerializer.Deserialize<DeviceAction[]>(
                await File.ReadAllTextAsync(file, cancellationToken), JsonOptions)
                ?? throw new ArgumentException("Expected an array of device actions."),
            ["on" or "off" or "dim", var device] => [new(device, args[0], null)],
            ["on" or "dim", var device, var level] when int.TryParse(level, out var brightness)
                => [new(device, args[0], brightness)],
            _ => throw new ArgumentException("Invalid command. Run smart-home --help."),
        };
        if (actions.Length == 0)
            throw new ArgumentException("The job contains no actions.");

        var devices = await home.GetDevicesAsync(cancellationToken);
        var targets = actions.Select(action =>
        {
            if (string.IsNullOrWhiteSpace(action.DeviceName) || action.Action is not ("on" or "off" or "dim")
                || action.Brightness is < 0 or > 100
                || (action.Action == "dim" && action.Brightness is null)
                || (action.Action == "off" && action.Brightness is not null))
                throw new ArgumentException("Invalid action or brightness. Use on, off, or dim with 0–100 brightness.");

            var byId = devices.FirstOrDefault(device => device.Id == action.DeviceName);
            var matches = byId is null
                ? devices.Where(device => device.Name.Equals(action.DeviceName, StringComparison.OrdinalIgnoreCase)).ToArray()
                : [byId];
            if (matches.Length != 1)
                throw new InvalidOperationException($"Expected one match for '{action.DeviceName}', found {matches.Length}. Use the device ID from list.");
            return (Action: action, Device: matches[0]);
        }).ToArray();

        var failed = false;
        foreach (var (action, device) in targets)
        {
            if (check)
            {
                Console.WriteLine($"{action.Action}\t{device.Name}\t{device.Id}\t{action.Brightness}");
                continue;
            }
            try
            {
                var status = action.Action switch
                {
                    "on" => await home.TurnOnAsync(device.Id, action.Brightness, cancellationToken),
                    "off" => await home.TurnOffAsync(device.Id, cancellationToken),
                    _ => await home.DimAsync(device.Id, action.Brightness!.Value, cancellationToken),
                };
                if ((action.Action == "on" && !status.IsOn) || (action.Action == "off" && status.IsOn)
                    || (action.Brightness is int level && status.Brightness != level))
                    throw new InvalidOperationException("The hub did not confirm the requested state.");
                Console.WriteLine($"{action.Action}: {device.Name}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                failed = true;
                Console.Error.WriteLine($"{device.Name}: {error.Message}");
            }
        }
        return failed ? 1 : 0;
    }

    private sealed record DeviceAction(string DeviceName, string Action, int? Brightness);
}
