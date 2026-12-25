using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace OpenSmash.Launcher;

// What a controller is called on the page. Windows' XInput has no names, only "XInput Controller #1": there it is the name
// the controller itself gave when it was plugged in. Only to be read: controllers.ini goes by SDL's name, as the game does.
internal static partial class PadNames
{
    static readonly ConcurrentDictionary<string, string?> known = new();
    internal static Func<int, int, string?> Ask = (vendor, product) => OperatingSystem.IsWindows() ? FromWindows(vendor, product) : null;   // (tests: a made-up one)
    internal static void Forget() => known.Clear();

    public static string Of(PadDevice pad, IEnumerable<PadDevice> all)
    {
        if (Own(pad) is not { } name) return Shown(pad.Name);
        // (two of the same: with SDL's number again)
        return all.Count(p => Own(p) == name) > 1 ? name + pad.Name[pad.Name.IndexOf(" #", StringComparison.Ordinal)..] : name;
    }

    // (some give no name, one of hundreds of letters, or line breaks and other signs that cannot be drawn)
    static string Shown(string name)
    {
        const int most = 40;
        string clean = string.Join(' ', string.Concat(name.Select(c => char.IsControl(c) || c == '\ufffd' ? ' ' : c)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var letters = new System.Globalization.StringInfo(clean);
        return clean == "" ? UiLocale.Text("Controller") : letters.LengthInTextElements > most ? letters.SubstringByTextElements(0, most).TrimEnd() + "\u2026" : clean;
    }

    static string? Own(PadDevice pad) => !Nameless().IsMatch(pad.Name) || Ids(pad.Guid) is not { } id ? null
        : known.GetOrAdd(pad.Guid, _ =>
        {
            try { return Ask(id.Vendor, id.Product)?.Trim() is { Length: > 0 and <= 60 } name ? name : null; }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        });

    [GeneratedRegex(@"^XInput Controller #\d+$")] private static partial Regex Nameless();

    // SDL's GUID: bus, checksum, vendor, 0, product, 0..., two bytes each, the low one first.
    internal static (int Vendor, int Product)? Ids(string guid)
    {
        if (guid.Length != 32 || !guid.All(char.IsAsciiHexDigit)) return null;
        int Word(int at) => Convert.ToInt32(guid.Substring(at + 2, 2) + guid.Substring(at, 2), 16);
        return (Word(8), Word(16)) is var ids && ids.Item1 != 0 ? ids : null;
    }

    const uint OnlyPresentUsb = 0x101;   // (CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT)
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Set; public uint Id; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_DevNode_PropertyW(uint node, in PropertyKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);

    [SupportedOSPlatform("windows")]
    static string? FromWindows(int vendor, int product)
    {
        if (CM_Get_Device_ID_List_SizeW(out uint length, "USB", OnlyPresentUsb) != 0 || length == 0) return null;
        var ids = new char[length];
        if (CM_Get_Device_ID_ListW("USB", ids, length, OnlyPresentUsb) != 0) return null;
        // (the device itself, not one of its interfaces: those have "&MI_00" behind the numbers)
        string start = $@"USB\VID_{vendor:X4}&PID_{product:X4}\";
        foreach (string id in new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(i => i.StartsWith(start, StringComparison.OrdinalIgnoreCase)))
        {
            if (CM_Locate_DevNodeW(out uint node, id, 0) != 0) continue;
            var text = new byte[512]; uint size = (uint)text.Length;
            var key = new PropertyKey { Set = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), Id = 4 };   // (DEVPKEY_Device_BusReportedDeviceDesc)
            const uint isText = 0x12;   // (DEVPROP_TYPE_STRING)
            if (CM_Get_DevNode_PropertyW(node, key, out uint type, text, ref size, 0) != 0 || type != isText || size > text.Length) continue;
            string name = System.Text.Encoding.Unicode.GetString(text, 0, (int)size).TrimEnd('\0').Trim();
            if (name != "") return name;
        }
        return null;
    }
}
