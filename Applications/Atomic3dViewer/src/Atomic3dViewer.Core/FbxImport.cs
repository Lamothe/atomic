using System.ComponentModel;
using System.Diagnostics;

namespace Atomic3dViewer.Core;

internal static class FbxImport
{
    internal static bool IsFbx(string path) =>
        string.Equals(Path.GetExtension(path), ".fbx", StringComparison.OrdinalIgnoreCase);

    internal static GltfModel Load(string path)
    {
        var source = Path.GetFullPath(path);
        if (!File.Exists(source))
            throw new FileNotFoundException("FBX file not found.", source);

        var temp = Directory.CreateTempSubdirectory("atomic-3d-viewer-fbx-");
        try
        {
            var destination = Path.Combine(temp.FullName, "model.glb");
            var startInfo = new ProcessStartInfo("assimp")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(source)!,
            };
            string[] arguments = ["export", source, destination, "-fglb2", "-embtex"];
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = StartAssimp(startInfo);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(300_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new InvalidDataException("FBX conversion timed out after five minutes.");
            }

            if (process.ExitCode != 0 || !File.Exists(destination))
            {
                var details = stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult();
                var error = details.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(line => line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("failed", StringComparison.OrdinalIgnoreCase))
                    ?? $"Assimp exited with code {process.ExitCode}.";
                throw new InvalidDataException($"FBX conversion failed. {error}");
            }

            return GltfModel.Load(destination);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Process StartAssimp(ProcessStartInfo startInfo)
    {
        try
        {
            return Process.Start(startInfo) ?? throw new IOException("Assimp did not start.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new IOException("FBX import requires Assimp. Install assimp on Fedora and make sure it is on PATH.", ex);
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"Could not start Assimp for FBX import. {ex.Message}", ex);
        }
    }
}
