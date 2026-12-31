using System.Diagnostics;

// A program in the place of the game (build/ssbu.exe) and of SSBU-Arena.exe on Windows, where a script can't stand in: what is
// started there has to be a program. Made by the C# compiler that is part of Windows (.NET Framework 4, C# 5), in a second.
// It does what the file "game" in the project folder says, as the scripts of StartChecks.cs do elsewhere.
static class WindowsStandIn
{
    public static void Make(string program)
    {
        string source = program + ".cs", compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
        File.WriteAllText(source, Source);
        var info = new ProcessStartInfo(compiler) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "/nologo", "/target:exe", "/out:" + program, source }) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!; string said = p.StandardOutput.ReadToEnd(); p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("the stand-in was not made: " + said);
        File.Delete(source);
    }

    const string Source = """
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
[assembly: System.Reflection.AssemblyFileVersion("0.2.81.0")]

static class StandIn
{
    static string me = Process.GetCurrentProcess().MainModule.FileName, here = Path.GetDirectoryName(me);
    static void Say(string s) { Console.Out.WriteLine(s); Console.Out.Flush(); }

    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "child") { Thread.Sleep(61500); return 0; }
        return Path.GetFileNameWithoutExtension(me).ToLowerInvariant() == "ssbu" ? Game() : Arena();
    }

    static void Hang(string folder)
    {
        var i = new ProcessStartInfo(me, "child"); i.UseShellExecute = false; i.CreateNoWindow = true;
        var child = Process.Start(i); File.WriteAllText(Path.Combine(folder, "child"), child.Id.ToString()); child.WaitForExit();
    }

    static int Game()
    {
        string root = Path.GetDirectoryName(here), how = File.ReadAllText(Path.Combine(root, "game")).Trim();
        if (how.StartsWith("window ")) { Window(root, int.Parse(how.Substring(7))); return 0; }   // (for so many milliseconds)
        switch (how)
        {
            case "plays": Thread.Sleep(300); Say("[gfx] window ready (stand-in)"); Thread.Sleep(2000); return 0;
            case "held": Say("[gfx] window ready (stand-in)"); while (File.Exists(Path.Combine(root, "held"))) Thread.Sleep(100); return 0;
            case "crashes":
                Thread.Sleep(100); Say("[gfx] window ready (stand-in)"); Thread.Sleep(600);
                Directory.CreateDirectory(Path.Combine(root, "reports"));
                File.WriteAllText(Path.Combine(root, "reports", "crash_1.txt"), "*** host exception c0000005 at 1 - in plugin example (example+0x10)\n");
                return unchecked((int)0xC0000005);
            case "stops": Say("*** stopped during start: cannot open the game's RomFS at D:\\gone\\data.arc"); return 3;
            case "refuses": Say("Some libraries the game needs are not installed:"); Say("example.dll"); return 1;
            case "hangs": Hang(root); return 0;
            case "restarts":   // (as runtime/hle_settings.c settings_restart: a new process, then this one ends)
                Say("[gfx] window ready (stand-in)"); Thread.Sleep(800); File.WriteAllText(Path.Combine(root, "game"), "window");
                Say("[settings] starting the game again"); var i = new ProcessStartInfo(me); i.UseShellExecute = false; Process.Start(i); return 0;
            case "window": Window(root, 2500); return 0;
            case "long": Window(root, 9000); return 0;
        }
        return 9;
    }

    static int Arena()
    {
        Func<string, string> P = f => Path.Combine(here, f);
        Action<string, string> say = (ev, rest) => Say("{\"v\":2,\"ev\":\"" + ev + "\"," + rest + "}");
        say("start", "\"op\":\"play\",\"pid\":1");
        say("progress", "\"phase\":\"check\",\"title\":\"Checking the game files\",\"percent\":null");
        if (File.Exists(P("hang"))) Hang(here);
        if (File.Exists(P("fail"))) { say("error", "\"ok\":false,\"code\":54,\"error\":\"game_code\",\"msg\":\"x\",\"action\":\"repair-code\""); return 54; }
        if (File.Exists(P("shaders")))
        {
            say("progress", "\"phase\":\"shaders\",\"title\":\"Compiling the shaders\",\"percent\":10,\"eta_s\":729");
            while (File.Exists(P("shaders"))) Thread.Sleep(100);
            say("progress", "\"phase\":\"shaders\",\"title\":\"Compiling the shaders\",\"percent\":98.5,\"eta_s\":3"); Thread.Sleep(600);
        }
        say("progress", "\"phase\":\"launch\",\"title\":\"Starting SSBU Arena\",\"percent\":null"); Thread.Sleep(1200);
        while (File.Exists(P("hold"))) Thread.Sleep(100);
        say("play", "\"state\":\"game_started\",\"online\":false,\"pid\":1"); Thread.Sleep(2000);
        say("play", "\"state\":\"game_exited\",\"exit_code\":0"); Thread.Sleep(400);
        say("done", "\"ok\":true,\"code\":0,\"result\":\"played\",\"exit_code\":0,\"secs\":1");
        return 0;
    }

    // a window as the game's: of the class "ssbu", in front, over the whole screen; nothing is written to the log
    delegate IntPtr Proc(IntPtr w, uint m, IntPtr a, IntPtr b);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Class { public uint style; public Proc proc; public int a, b; public IntPtr instance, icon, cursor, back; public string menu, name; }
    [StructLayout(LayoutKind.Sequential)] struct Msg { public IntPtr w; public uint m; public IntPtr a, b; public uint t; public int x, y; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref Class c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(uint ex, string name, string title, uint style, int x, int y, int w, int h, IntPtr p, IntPtr m, IntPtr i, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProcW(IntPtr w, uint m, IntPtr a, IntPtr b);
    [DllImport("user32.dll")] static extern bool PeekMessageW(out Msg m, IntPtr w, uint a, uint b, uint r);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref Msg m);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr w);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(uint c);
    static Proc keep = (w, m, a, b) => DefWindowProcW(w, m, a, b);
    static void Window(string root, int lasts)
    {
        var c = new Class(); c.proc = keep; c.name = "ssbu"; c.back = CreateSolidBrush(0x804020); RegisterClassW(ref c);
        IntPtr w = CreateWindowExW(0, "ssbu", "Stand-in game", 0x90000000, 0, 0, GetSystemMetrics(0), GetSystemMetrics(1), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        // (another window in sight above it, as Windows puts one into a program for input languages: the launcher must not take it for the game's)
        c.name = "stand-in indicator"; RegisterClassW(ref c); CreateWindowExW(0x08000088, c.name, "", 0x90000000, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        // (the player's last input went to this window, not to the launcher: a key that does nothing)
        keybd_event(0x88, 0, 2, UIntPtr.Zero); SetForegroundWindow(w); File.WriteAllText(Path.Combine(root, "window"), Process.GetCurrentProcess().Id.ToString());
        var clock = Stopwatch.StartNew(); Msg m;
        while (clock.ElapsedMilliseconds < lasts) { while (PeekMessageW(out m, IntPtr.Zero, 0, 0, 1)) DispatchMessageW(ref m); Thread.Sleep(10); }
    }
}
""";
}
