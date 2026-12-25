// A Windows PC without a usable graphics card (no driver, a virtual machine) still offers one: "Microsoft Basic Render Driver", where the
// processor does a card's work. The pages painted straight into the window by the processor come out faster than through that.
using System.Runtime.InteropServices;
namespace OpenSmash.Visuals;

static class NoCard
{
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(in Guid id, out IntPtr factory);
    delegate int EnumAdapters1(IntPtr factory, uint at, out IntPtr adapter);
    delegate int GetDesc1(IntPtr adapter, [Out] byte[] description);
    // (a method of a COM object by its place in dxgi.h: the trimmed launcher has no other way to call one)
    static T Method<T>(IntPtr of, int place) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(of), place * IntPtr.Size));

    // DXGI's list can take half a second to come (2 of 5 starts on a PC with a Radeon 780M). So it is only asked for where no screen hangs on
    // a card with a maker's own driver: Windows' own names for the others begin with its maker's, "Microsoft Basic Display Adapter".
    [DllImport("user32.dll")] static extern int EnumDisplayDevicesW(IntPtr device, uint at, [In, Out] byte[] about, uint flags);
    static IEnumerable<byte[]> Screens()
    {
        for (uint at = 0; at < 64; at++)
        {
            var about = new byte[840]; BitConverter.TryWriteBytes(about, about.Length);
            if (EnumDisplayDevicesW(0, at, about, 0) == 0) yield break;
            yield return about;
        }
    }
    /// <summary>DISPLAY_DEVICEW: its size, a name of 32 letters, the card's of 128, then the flags (1: part of the desktop, 8: only a copy of it)</summary>
    internal static bool RealCard(byte[] about)
    {
        string card = System.Text.Encoding.Unicode.GetString(about, 68, 256); card = card[..Math.Max(0, card.IndexOf('\0'))];
        return (BitConverter.ToUInt32(about, 324) & 9) == 1 && card.Length > 0 && !card.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>true when the first graphics card that Windows lists is that stand-in: it comes after every real one</summary>
    public static bool OnWindows()
    {
        if (!OperatingSystem.IsWindows() || Screens().Any(RealCard)) return false;
        IntPtr factory = 0, adapter = 0;
        try
        {
            if (CreateDXGIFactory1(new("770aae78-f26f-4dba-a829-253c83d1b387"), out factory) < 0) return false;
            if (Method<EnumAdapters1>(factory, 12)(factory, 0, out adapter) < 0) return true;   // (none at all)
            var about = new byte[312]; if (Method<GetDesc1>(adapter, 10)(adapter, about) < 0) return false;
            return Software(about);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
        finally { if (adapter != 0) Marshal.Release(adapter); if (factory != 0) Marshal.Release(factory); }
    }
    /// <summary>DXGI_ADAPTER_DESC1: a name of 128 letters, then the maker and the model, and at its end the flags (2: software)</summary>
    internal static bool Software(byte[] about) => BitConverter.ToUInt32(about, 256) == 0x1414 && BitConverter.ToUInt32(about, 260) == 0x8c || (BitConverter.ToUInt32(about, IntPtr.Size == 8 ? 304 : 292) & 2) != 0;
}
