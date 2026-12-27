using System.Runtime.InteropServices;

namespace Atomic.Piano;

/// <summary>Writes into a small server-side buffer. The audio device clocks the render loop.</summary>
internal sealed class PulseOutput : IDisposable
{
    private const string Library = "libpulse-simple.so.0";
    private nint stream;

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferAttributes
    {
        public uint Maximum;
        public uint Target;
        public uint Prebuffer;
        public uint MinimumRequest;
        public uint Fragment;
    }

    public PulseOutput()
    {
        const int bytesPerMs = PianoVoiceMixer.SampleRate * sizeof(short) / 1000;
        var sample = new SampleSpec { Format = 3, Rate = PianoVoiceMixer.SampleRate, Channels = 1 }; // PA_SAMPLE_S16LE
        var buffer = new BufferAttributes
        {
            Maximum = uint.MaxValue,
            Target = 60 * bytesPerMs,
            Prebuffer = 20 * bytesPerMs,
            MinimumRequest = 10 * bytesPerMs,
            Fragment = uint.MaxValue,
        };
        stream = Open(0, "ATOMIC Piano", 1, 0, "Piano playback", ref sample, 0, ref buffer, out var error); // PA_STREAM_PLAYBACK
        if (stream == 0)
            throw new IOException($"Could not open system audio output ({error}).");
    }

    public void Write(byte[] pcm)
    {
        if (Write(stream, pcm, (nuint)pcm.Length, out var error) < 0)
            throw new IOException($"Could not write piano samples ({error}).");
    }

    public void Dispose()
    {
        if (stream != 0)
        {
            Free(stream);
            stream = 0;
        }
    }

    [DllImport(Library, EntryPoint = "pa_simple_new")]
    private static extern nint Open(nint server, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int direction,
        nint device, [MarshalAs(UnmanagedType.LPUTF8Str)] string description, ref SampleSpec spec, nint channelMap,
        ref BufferAttributes buffer, out int error);

    [DllImport(Library, EntryPoint = "pa_simple_write")]
    private static extern int Write(nint stream, [In] byte[] data, nuint length, out int error);

    [DllImport(Library, EntryPoint = "pa_simple_free")]
    private static extern void Free(nint stream);
}
