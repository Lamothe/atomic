using System.Buffers.Binary;

namespace Atomic.Desktop.Pin;

/// <summary>Serializes and limits PIN guesses across greetd authentication workers.</summary>
internal static class PinAttempts
{
    private const int MaxAttempts = 5;
    private const long QuietPeriod = 5 * 60 * 1000;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static int Verify(string path, Func<int> verify, long now)
    {
        using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = PrivateFile,
        });

        Span<byte> record = stackalloc byte[sizeof(long) + sizeof(int)];
        var attempts = 0;
        if (file.Length > 0)
        {
            file.ReadExactly(record);
            var lastAttempt = BinaryPrimitives.ReadInt64LittleEndian(record);
            if (now - lastAttempt < QuietPeriod)
            {
                attempts = BinaryPrimitives.ReadInt32LittleEndian(record[sizeof(long)..]);
            }
        }

        if (attempts >= MaxAttempts)
        {
            return 1;
        }

        // Record the attempt before checking the PIN, so an interrupted
        // verifier cannot drop a guess from the tally.
        BinaryPrimitives.WriteInt64LittleEndian(record, now);
        BinaryPrimitives.WriteInt32LittleEndian(record[sizeof(long)..], attempts + 1);
        file.Position = 0;
        file.Write(record);
        file.Flush();

        var result = verify();
        if (result == 0)
        {
            file.SetLength(0);
        }

        return result;
    }
}
