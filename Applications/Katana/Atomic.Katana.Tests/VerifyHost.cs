using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

if (args is not [var assembly, var webRoot] || !File.Exists(assembly))
{
    Console.Error.WriteLine("Pass the path to the built Atomic.Katana.Web.dll and its content root.");
    return 2;
}
assembly = Path.GetFullPath(assembly);
var settings = Directory.CreateTempSubdirectory("katana-host-test-");
var listeners = Enumerable.Range(0, 3).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
try
{
    foreach (var listener in listeners) listener.Start();
    var ports = listeners.Select(listener => ((IPEndPoint)listener.LocalEndpoint).Port).ToArray();
    var start = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetFullPath(webRoot), UseShellExecute = false,
        RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(assembly);
    start.Environment["XDG_DATA_HOME"] = settings.FullName;
    start.Environment.Remove("AtomicKatana__PresetDirectory");
    var legacyPresets = Directory.CreateDirectory(Path.Combine(settings.FullName, "Katana", "presets"));
    const string marker = "legacy-preset-marker";
    const string markerContents = "Legacy preset data";
    File.WriteAllText(Path.Combine(legacyPresets.FullName, marker), markerContents);
    start.Environment["AtomicKatana__MidiPort"] = "unused-test-port";
    start.Environment["AtomicKatana__Port"] = ports[0].ToString();
    start.Environment["Kestrel__Endpoints__Injected__Url"] = $"http://0.0.0.0:{ports[1]}";
    start.Environment["ASPNETCORE_PREFERHOSTINGURLS"] = "true";
    start.Environment["ASPNETCORE_URLS"] = $"http://0.0.0.0:{ports[2]}";
    foreach (var listener in listeners) listener.Stop();
    using var host = Process.Start(start) ?? throw new IOException("Could not start Atomic.Katana.Web.");
    var stdout = host.StandardOutput.ReadToEndAsync();
    var stderr = host.StandardError.ReadToEndAsync();
    try
    {
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ports[0]}"), Timeout = TimeSpan.FromSeconds(3) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            if (host.HasExited) throw new IOException("Standalone exited during startup.");
            try
            {
                using var device = JsonDocument.Parse(await http.GetStringAsync("/api/device", deadline.Token));
                if (device.RootElement.GetProperty("connected").GetBoolean()) throw new IOException("An amp was connected in the test host.");
                break;
            }
            catch (HttpRequestException) when (!deadline.IsCancellationRequested) { await Task.Delay(100, deadline.Token); }
        }
        var sockets = IPGlobalProperties().Where(endpoint => ports.Contains(endpoint.Port)).ToArray();
        if (sockets is not [var socket] || socket.Port != ports[0] || !socket.Address.Equals(IPAddress.Loopback))
            throw new IOException($"Expected one loopback listener; found {string.Join<IPEndPoint>(", ", sockets)}.");
        using var parameters = JsonDocument.Parse(await http.GetStringAsync("/api/parameters"));
        if (parameters.RootElement.GetArrayLength() == 0) throw new IOException("No Katana parameters were served.");
        using var response = await http.GetAsync("/");
        response.EnsureSuccessStatusCode();
        var migrated = Path.Combine(settings.FullName, "atomic-katana", "presets", marker);
        if (Directory.Exists(legacyPresets.FullName) || !File.Exists(migrated) || File.ReadAllText(migrated) != markerContents)
            throw new IOException("The legacy presets were not migrated intact into the previously missing ATOMIC Katana folder.");
        Console.WriteLine("PASS: loopback listener, UI/API, disconnected amp and legacy preset migration");
        return 0;
    }
    catch
    {
        await Stop();
        Console.Error.WriteLine(await stdout);
        Console.Error.WriteLine(await stderr);
        throw;
    }
    finally { await Stop(); }

    async Task Stop()
    {
        if (!host.HasExited) host.Kill(entireProcessTree: true);
        await host.WaitForExitAsync();
    }
}
finally
{
    foreach (var listener in listeners) listener.Stop();
    settings.Delete(recursive: true);
}

static IPEndPoint[] IPGlobalProperties() => System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
