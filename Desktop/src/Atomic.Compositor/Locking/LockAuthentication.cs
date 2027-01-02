using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Atomic.Desktop.Compositor.Greeter;

namespace Atomic.Desktop.Compositor.Locking;

internal static class LockAuthentication
{
    private const int Success = 0;
    private const int ConversationError = 19;
    private const string Service = "atomic-lock";

    // The PIN verifier is still root-owned and rate-limited. An administrator
    // can opt one account into this exact command via sudoers; no generic PAM
    // bypass or read permission on the stored verifier is needed.
    internal static string PinHelper => File.Exists("/usr/lib/atomic-suite/current/pin/atomic-pin")
        ? "/usr/lib/atomic-suite/current/pin/atomic-pin" : "/usr/local/bin/atomic-pin";

    internal static async Task<bool> Verify(string username, GreeterMode mode, string secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Contains('\0')) return false;
        if (mode == GreeterMode.Password) return VerifyPassword(username, secret);
        var start = new ProcessStartInfo("/usr/bin/sudo")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-n", "-k", "--", PinHelper, "--greetd" },
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not open the PIN verifier.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            try { await process.StandardInput.WriteLineAsync(secret.AsMemory(), deadline.Token); process.StandardInput.Close(); }
            catch (IOException) { }
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, errors);
            return process.ExitCode == 0 && VerifyPassword(username, string.Empty, accountOnly: true);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    private static bool VerifyPassword(string username, string password, bool accountOnly = false)
    {
        var supplied = Encoding.UTF8.GetBytes(password);
        try
        {
            // The callback may be invoked by PAM more than once. Only an
            // echo-off password prompt is answered, never a clear-text one.
            ConversationCallback callback = (int count, IntPtr messages, out IntPtr replies, IntPtr _) =>
            {
                replies = IntPtr.Zero;
                if (count is < 1 or > 32 || messages == IntPtr.Zero) return ConversationError;
                for (var i = 0; i < count; i++)
                {
                    var msg = Marshal.ReadIntPtr(messages, i * IntPtr.Size);
                    if (msg == IntPtr.Zero || Marshal.ReadInt32(msg) is not (1 or 3 or 4) ||
                        (accountOnly && Marshal.ReadInt32(msg) == 1)) return ConversationError;
                }
                var size = Marshal.SizeOf<PamResponse>();
                var response = Calloc((nuint)count, (nuint)size);
                if (response == IntPtr.Zero) return ConversationError;
                for (var i = 0; i < count; i++)
                {
                    if (Marshal.ReadInt32(Marshal.ReadIntPtr(messages, i * IntPtr.Size)) != 1) continue;
                    var text = Calloc((nuint)(supplied.Length + 1), 1);
                    if (text == IntPtr.Zero)
                    {
                        for (var j = 0; j < i; j++)
                        {
                            var item = Marshal.ReadIntPtr(response, j * size);
                            if (item == IntPtr.Zero) continue;
                            for (var b = 0; b < supplied.Length; b++) Marshal.WriteByte(item, b, 0);
                            Free(item);
                        }
                        Free(response);
                        return ConversationError;
                    }
                    Marshal.Copy(supplied, 0, text, supplied.Length);
                    Marshal.WriteIntPtr(response, i * size, text);
                }
                // On success the caller (PAM) owns and frees these allocations.
                replies = response;
                return Success;
            };
            var conv = new PamConversation { Callback = callback };
            var result = PamStart(Service, username, in conv, out var handle);
            if (result != Success) return false;
            try
            {
                const int disallowNullToken = 1;
                if (!accountOnly) result = PamAuthenticate(handle, disallowNullToken);
                if (result == Success) result = PamAccount(handle, 0);
                return result == Success;
            }
            finally { PamEnd(handle, result); GC.KeepAlive(callback); }
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(supplied); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ConversationCallback(int count, IntPtr messages, out IntPtr replies, IntPtr data);
    [StructLayout(LayoutKind.Sequential)]
    private struct PamConversation { internal ConversationCallback Callback; internal IntPtr Data; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PamResponse { internal IntPtr Text; internal int Status; }
    [DllImport("libpam.so.0", EntryPoint = "pam_start")]
    private static extern int PamStart([MarshalAs(UnmanagedType.LPUTF8Str)] string service, [MarshalAs(UnmanagedType.LPUTF8Str)] string username, in PamConversation conv, out IntPtr handle);
    [DllImport("libpam.so.0", EntryPoint = "pam_authenticate")]
    private static extern int PamAuthenticate(IntPtr handle, int flags);
    [DllImport("libpam.so.0", EntryPoint = "pam_acct_mgmt")]
    private static extern int PamAccount(IntPtr handle, int flags);
    [DllImport("libpam.so.0", EntryPoint = "pam_end")]
    private static extern int PamEnd(IntPtr handle, int status);
    [DllImport("libc.so.6", EntryPoint = "calloc")]
    private static extern IntPtr Calloc(nuint count, nuint size);
    [DllImport("libc.so.6", EntryPoint = "free")]
    private static extern void Free(IntPtr allocation);
}
