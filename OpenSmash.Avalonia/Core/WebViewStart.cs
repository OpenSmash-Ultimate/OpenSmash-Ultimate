// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;

namespace OpenSmash.Core;

/// <summary>Linux with NVIDIA's own driver: WebKitGTK hands its picture over in a way that driver does not take, and Browse mods stays
/// empty. WEBKIT_DISABLE_DMABUF_RENDERER=1 makes it take another. Set for the web view alone: WebKit's processes are started by the
/// system's libraries, which read the C library's environment. The game, the tools and a launcher started anew get .NET's own copy
/// (Process.Start), which is taken before and does not have it.</summary>
public static class WebViewStart
{
    public const string Variable = "WEBKIT_DISABLE_DMABUF_RENDERER", NvidiaDriver = "/proc/driver/nvidia/version";

    /// <summary>now: what the variable has. Whatever the player set, "0" and nothing too, stays</summary>
    public static bool Needed(bool nvidia, string? now) => nvidia && now == null;

    /// <summary>before the launcher's first window (nothing else runs yet that reads the environment); true when it was set</summary>
    public static bool Prepare(string driver = NvidiaDriver)
    {
        if (!Needed(File.Exists(driver), Environment.GetEnvironmentVariable(Variable))) return false;
        _ = Environment.GetEnvironmentVariables();   // (.NET's copy, as it is without it)
        try { return setenv(Variable, "1", 1) == 0; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    [DllImport("libc")] static extern int setenv(string name, string value, int over);
}
