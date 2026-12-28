namespace Atomic.Piano;

/// <summary>Separates attacks on opposite sides of a seek without disconnecting the input.</summary>
internal sealed class InputSeekGate
{
    // Only the UI writes. The capture worker takes a snapshot before consuming input.
    private int epoch;
    public int Epoch => Volatile.Read(ref epoch);
    public static bool IsListening(int epoch) => (epoch & 1) == 0;
    public bool Accepts(int capturedEpoch) => IsListening(capturedEpoch) && capturedEpoch == Epoch;

    public void Suspend()
    {
        if (IsListening(Epoch))
            Interlocked.Increment(ref epoch);
    }

    public void Resume()
    {
        if (!IsListening(Epoch))
            Interlocked.Increment(ref epoch);
    }
}
