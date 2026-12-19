using System.ComponentModel;
using System.Diagnostics;

namespace Atomic.CentreStage.Core;

internal static class FbxImport
{
    private const string ConvertToGlb = """
        import bpy
        import sys

        source, destination = sys.argv[sys.argv.index("--") + 1:]
        bpy.ops.wm.read_factory_settings(use_empty=True)
        if "FINISHED" not in bpy.ops.import_scene.fbx(filepath=source):
            raise RuntimeError("FBX import failed")
        if "FINISHED" not in bpy.ops.export_scene.gltf(filepath=destination, export_format="GLB"):
            raise RuntimeError("GLB export failed")
        """;

    internal static bool IsFbx(string path) =>
        string.Equals(Path.GetExtension(path), ".fbx", StringComparison.OrdinalIgnoreCase);

    internal static GltfModel Load(string path)
    {
        var source = Path.GetFullPath(path);
        if (!File.Exists(source))
            throw new FileNotFoundException("FBX file not found.", source);

        var temp = Directory.CreateTempSubdirectory("centrestage-fbx-");
        try
        {
            var destination = Path.Combine(temp.FullName, "model.glb");
            var startInfo = new ProcessStartInfo("blender")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(source)!,
            };
            string[] arguments = ["--background", "--factory-startup", "--disable-autoexec",
                "--python-exit-code", "1", "--python-expr", ConvertToGlb, "--", source, destination];
            foreach (var argument in arguments)
                startInfo.ArgumentList.Add(argument);

            using var process = StartBlender(startInfo);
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
                    .FirstOrDefault(line => line.StartsWith("Error:", StringComparison.Ordinal))
                    ?? $"Blender exited with code {process.ExitCode}.";
                throw new InvalidDataException($"FBX conversion failed. {error}");
            }

            return GltfModel.Load(destination);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Process StartBlender(ProcessStartInfo startInfo)
    {
        try
        {
            return Process.Start(startInfo) ?? throw new IOException("Blender did not start.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new IOException("FBX import requires Blender. Install Blender and make sure it is on PATH.", ex);
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"Could not start Blender for FBX import. {ex.Message}", ex);
        }
    }
}
