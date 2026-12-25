using OpenSmash.Visuals;

// Windows: one sound of the menus does not end the one before (Visuals/MenuVoices.cs). Plays silence, so nothing is heard. `--voices`
// runs only this. On a PC without a sound device it only shows that nothing breaks.
static class VoiceChecks
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run()
    {
        if (!OperatingSystem.IsWindows()) { Console.WriteLine("(the voices are Windows' only)"); return; }
        static (bool Ok, double Took) Quiet(int ms, int rate, int channels) { var at = System.Diagnostics.Stopwatch.StartNew(); bool ok = MenuVoices.Play(new short[rate * ms / 1000 * channels], rate, channels); return (ok, at.Elapsed.TotalMilliseconds); }
        MenuVoices.Rest(); var first = Quiet(500, 48000, 1);
        if (!first.Ok) { MenuVoices.Rest(); Check(!MenuVoices.Open, "without a sound device there is silence, and nothing stays open"); return; }
        Thread.Sleep(60); var second = Quiet(100, 48000, 1); int both = MenuVoices.Playing;
        Check(second.Ok && both == 2, "a second sound plays beside the first");
        Thread.Sleep(250); Check(MenuVoices.Playing == 1, "and ends by itself while the first goes on");
        var again = Quiet(100, 48000, 1); Check(again.Ok && MenuVoices.Playing == 2, "a voice that has ended is used again");
        Console.WriteLine($"  handed over in {first.Took:0.0} ms with the device to open, {again.Took:0.0} ms in a voice that was open");
        for (int i = 0; i < 6; i++) Quiet(400, 44100, 2); Check(MenuVoices.Playing <= 4, "no more than four at once");
        Thread.Sleep(900); Check(MenuVoices.Playing == 0 && MenuVoices.Open, "all come to their end"); MenuVoices.Rest(); Check(!MenuVoices.Open, "and the device is given back");
    }
}
