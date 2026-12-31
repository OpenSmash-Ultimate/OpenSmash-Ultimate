// Windows: the menus' sounds through waveOut, each in a voice of its own, so that a new one does not cut off the one before
// (PlaySound knows only one at a time: Choose lost its end to the next step). Windows mixes them. Only the thread of the menu
// sounds calls this (MenuSounds.cs).
using System.Runtime.InteropServices;
namespace OpenSmash.Visuals;

static class MenuVoices
{
    [StructLayout(LayoutKind.Sequential, Pack = 2)] struct Format { public ushort Tag, Channels; public uint Rate, Bytes; public ushort Block, Bits, More; }
    [StructLayout(LayoutKind.Sequential)] struct Header { public IntPtr Data; public uint Length, Recorded; public nuint User; public uint Flags, Loops; public IntPtr Next; public nuint Reserved; }
    [DllImport("winmm.dll", ExactSpelling = true)] static extern uint waveOutOpen(out IntPtr device, uint id, in Format format, nuint call, nuint instance, uint how);
    [DllImport("winmm.dll", ExactSpelling = true)] static extern uint waveOutPrepareHeader(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)] static extern uint waveOutUnprepareHeader(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)] static extern uint waveOutWrite(IntPtr device, IntPtr header, uint size);
    [DllImport("winmm.dll", ExactSpelling = true)] static extern uint waveOutReset(IntPtr device);
    [DllImport("winmm.dll", ExactSpelling = true)] static extern uint waveOutClose(IntPtr device);

    sealed record Voice(IntPtr Device, IntPtr Header, IntPtr Data, int Rate, int Channels)
    {
        internal bool Done => (Marshal.PtrToStructure<Header>(Header).Flags & 1) != 0;   // (WHDR_DONE)
    }
    const int Most = 4;   // (so many at once: past that the oldest ends)
    static readonly List<Voice> Voices = [];   // (the oldest first)
    static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();

    /// <summary>some are open still: Rest wants to be called a while after the last sound</summary>
    internal static bool Open => Voices.Count > 0;
    /// <summary>how many are heard at this moment</summary>
    internal static int Playing => Voices.Count(v => !v.Done);

    /// <summary>false: there is nothing to play it on now</summary>
    internal static bool Play(short[] samples, int rate, int channels)
    {
        // (one that has ended is taken over, which saves opening the device again)
        var free = Voices.FirstOrDefault(v => v.Done && v.Rate == rate && v.Channels == channels); IntPtr device = 0;
        if (free != null) { Empty(free); device = free.Device; }
        else
        {
            foreach (var done in Voices.Where(v => v.Done).ToArray()) End(done);
            while (Voices.Count >= Most) End(Voices[0]);
            var format = new Format { Tag = 1, Channels = (ushort)channels, Rate = (uint)rate, Bytes = (uint)(rate * channels * 2), Block = (ushort)(channels * 2), Bits = 16 };
            if (waveOutOpen(out device, uint.MaxValue, format, 0, 0, 0) != 0) return false;   // (WAVE_MAPPER: what Windows plays on)
        }
        IntPtr data = Marshal.AllocHGlobal(samples.Length * 2), header = Marshal.AllocHGlobal((int)HeaderSize);
        Marshal.Copy(samples, 0, data, samples.Length); Marshal.StructureToPtr(new Header { Data = data, Length = (uint)samples.Length * 2 }, header, false);
        var voice = new Voice(device, header, data, rate, channels);
        if (waveOutPrepareHeader(device, header, HeaderSize) == 0 && waveOutWrite(device, header, HeaderSize) == 0) { Voices.Add(voice); return true; }
        waveOutUnprepareHeader(device, header, HeaderSize); waveOutClose(device); Marshal.FreeHGlobal(data); Marshal.FreeHGlobal(header);   // (its device was unplugged)
        return false;
    }

    /// <summary>closes those that have ended: a device that is left open keeps Windows' sound awake</summary>
    internal static void Rest() { foreach (var done in Voices.Where(v => v.Done).ToArray()) End(done); }

    static void End(Voice voice) { waveOutReset(voice.Device); Empty(voice); waveOutClose(voice.Device); }
    static void Empty(Voice voice) { waveOutUnprepareHeader(voice.Device, voice.Header, HeaderSize); Marshal.FreeHGlobal(voice.Header); Marshal.FreeHGlobal(voice.Data); Voices.Remove(voice); }
}
