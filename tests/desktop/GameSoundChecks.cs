using OpenSmash.Core;
using OpenSmash.Visuals;

// The menus' sounds from the player's own game (Core/GameSounds.cs, tools/menu_sounds.py): kept files, damaged ones, and which
// sound is heard before and after. Every sound here is made up.
static class GameSoundChecks
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    // a wave file of these samples as they are
    static byte[] Plain(GameSound s)
    {
        var to = new MemoryStream(); using var w = new BinaryWriter(to);
        w.Write("RIFF"u8); w.Write(36 + s.Samples.Length * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)s.Channels); w.Write(s.Rate); w.Write(s.Rate * s.Channels * 2); w.Write((short)(s.Channels * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write(s.Samples.Length * 2); foreach (short v in s.Samples) w.Write(v); w.Flush(); return to.ToArray();
    }

    // How loud each is beside the others: measured on what is played, not on what was asked for.
    static void Levels()
    {
        GameSound Hum(double loud, int rate, int channels, double ms = 300) => new([.. Enumerable.Range(0, (int)(rate * ms / 1000)).SelectMany(i => Enumerable.Repeat((short)(32767 * loud * Math.Sin(2 * Math.PI * 997 * i / rate)), channels))], rate, channels);
        // (BS.1770: a tone of 997 Hz at full scale on one channel has a loudness of -3.01, which is 0.69 more before its constant)
        foreach (int rate in new[] { 44100, 48000 }) Check(Math.Abs(SoundLevel.Loudness(Hum(1, rate, 1)) + 2.32) < .1, $"loudness of a known tone at {rate} Hz ({SoundLevel.Loudness(Hum(1, rate, 1)):0.00})");
        Check(Math.Abs(SoundLevel.Loudness(Hum(.1, 48000, 1)) - SoundLevel.Loudness(Hum(1, 48000, 1)) + 20) < .1 && Math.Abs(SoundLevel.Loudness(Hum(.5, 48000, 2)) - SoundLevel.Loudness(Hum(.5, 48000, 1)) - 3.01) < .1, "a tenth is 20 dB less, a second channel 3 dB more");
        var at = Enum.GetValues<MenuSound>().ToDictionary(s => s, s => SoundLevel.Loudness(MenuSounds.Leveled(s, 1)));
        foreach (var (s, loud) in at) Console.WriteLine($"  {s,-9}{MenuSounds.Leveled(s, 1).Samples.Length * 1000 / MenuSounds.Rate,5} ms  made {SoundLevel.Loudness(new(MenuSounds.Samples(s), MenuSounds.Rate, 1)),6:0.0} dB  heard {loud,6:0.0} dB  peak {MenuSounds.Leveled(s, 1).Samples.Max(v => Math.Abs((int)v)) / 32768.0:0.00}");
        Check(at.All(s => Math.Abs(s.Value - SoundLevel.Wanted(s.Key)) < .3), "every sound made here is as loud as it is meant to be (" + string.Join(" ", at.Where(s => Math.Abs(s.Value - SoundLevel.Wanted(s.Key)) >= .3).Select(s => s.Key)) + ")");
        MenuSound[] often = [MenuSound.Move, MenuSound.Step, MenuSound.Type, MenuSound.Erase];
        Check(at.All(s => s.Key == MenuSound.Edge || s.Value > at[MenuSound.Edge] + 5) && at.All(s => s.Key == MenuSound.Edge || often.Contains(s.Key) || often.All(o => at[o] < s.Value - 2)), "the end of a list is the softest, then what is heard again and again");
        Check(at[MenuSound.Bump] < at[MenuSound.Choose] - 3, "a refusal is softer than a choice");
        // a sound of any loudness comes out the same, never cut off, and next to nothing is not blown up
        foreach (double loud in new[] { .05, .2, .9 }) Check(Math.Abs(SoundLevel.Loudness(Times(Hum(loud, 48000, 2), MenuSound.Choose)) - SoundLevel.Wanted(MenuSound.Choose)) < .3, $"a sound of the game's at {loud} is brought to the same level");
        Check(SoundLevel.Gain(MenuSound.Choose, Hum(.001, 48000, 1)) == 4 && SoundLevel.Gain(MenuSound.Choose, new([0, 0], 48000, 1)) == 0, "next to nothing stays soft, and silence is silence");
        var click = new GameSound([32767, -32768, .. new short[4000]], 48000, 1); Check(Times(click, MenuSound.Start).Samples.Max(v => Math.Abs((int)v)) <= 29492, "a click is not cut off to make it louder");
        GameSound late = new([.. new short[4800], .. Hum(.5, 48000, 2).Samples], 48000, 2), prompt = SoundLevel.Prompt(late);
        Check(prompt.Samples.Length % 2 == 0 && late.Samples.Length - prompt.Samples.Length is > 4600 and <= 4800 && ReferenceEquals(SoundLevel.Prompt(click), click), "the silence before a sound is left out");
        static GameSound Times(GameSound s, MenuSound as_) { double by = SoundLevel.Gain(as_, s); return s with { Samples = [.. s.Samples.Select(v => (short)Math.Round(v * by))] }; }
    }

    public static async Task Run(string temporary)
    {
        string root = Path.Combine(temporary, "game-sounds"), settings = Path.Combine(root, "own"), folder = Path.Combine(settings, "menu-sounds");
        string? was = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR"), off = Environment.GetEnvironmentVariable(GameSounds.Variable);
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", settings); Environment.SetEnvironmentVariable(GameSounds.Variable, null);
            var tracks = MenuSounds.GameTracks;
            Check(Enum.GetValues<MenuSound>().All(s => tracks.ContainsKey(s) == (s != MenuSound.Edge)), "every menu sound has a track of the game's, but the end of a list");
            Levels();
            Check(GameSounds.Kept(tracks.Values).Count == 0, "without the game's files there are none of its sounds");
            byte[] made = MenuSounds.Wave(MenuSound.Move, 1);
            Check(GameSounds.Read(made) is { Rate: MenuSounds.Rate, Channels: 1 } own && own.Samples.SequenceEqual(MenuSounds.Leveled(MenuSound.Move, 1).Samples), "and the launcher's own is heard");

            var sound = new GameSound([100, -200, 3000, -32768], 48000, 2); string move = tracks[MenuSound.Move], back = tracks[MenuSound.Back];
            MenuSounds.UseGame(new Dictionary<string, GameSound> { [move] = sound });
            byte[] file = Plain(sound); double gain = SoundLevel.Gain(MenuSound.Move, sound);
            foreach (double loud in new[] { 1, .5 })
                Check(GameSounds.Read(MenuSounds.Wave(MenuSound.Move, loud)) is { Rate: 48000, Channels: 2 } same && same.Samples.SequenceEqual(sound.Samples.Select(v => (short)Math.Round(v * gain * loud))), $"the game's sound is heard at its own rate, with both channels, at a volume of {loud}");
            Check(MenuSounds.FromGame(MenuSound.Back) == null && GameSounds.Read(MenuSounds.Wave(MenuSound.Back, 1))!.Rate == MenuSounds.Rate, "one the game's files lack stays the launcher's own");

            Directory.CreateDirectory(folder); File.WriteAllBytes(Path.Combine(folder, move + ".wav"), file); File.WriteAllBytes(Path.Combine(folder, back + ".wav"), file[..^3]);
            var kept = GameSounds.Kept(tracks.Values);
            Check(kept.Count == 1 && kept[move].Samples.SequenceEqual(sound.Samples) && !File.Exists(Path.Combine(folder, back + ".wav")), "kept sounds are read again, a damaged one is thrown away");
            Check(GameSounds.Read([]) == null && GameSounds.Read(new byte[100]) == null, "what is no wave file is no sound");
            Environment.SetEnvironmentVariable(GameSounds.Variable, "0");
            Check(GameSounds.Kept(tracks.Values).Count == 0, "OPENSMASH_GAME_SOUNDS=0 turns them off"); Environment.SetEnvironmentVariable(GameSounds.Variable, null);

            // a stand-in for the tool, which says what it was asked for
            foreach (string d in new[] { "tools", "runtime", "build", "dump/modules" }) Directory.CreateDirectory(Path.Combine(root, d));
            File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
            var project = new Project(root, Project.CurrentPlatform);
            Check(!await GameSounds.Extract(project, [back], default), "without an installed game nothing is asked of it");
            string python = OperatingSystem.IsWindows() ? "" : new[] { "/usr/bin/python3", "/usr/local/bin/python3" }.FirstOrDefault(File.Exists) ?? "";
            if (python != "")
            {
                File.WriteAllText(Path.Combine(root, "build", "python_path.txt"), python); File.WriteAllText(Path.Combine(root, "dump", "modules", "romfs.cfg"), "");
                File.WriteAllText(Path.Combine(root, "tools", "menu_sounds.py"), "import shutil, sys\nout, names = sys.argv[2], sys.argv[3:]\nfor n in names: shutil.copy(out + '/" + move + ".wav', out + '/' + n + '.wav')\n");
                Check(await GameSounds.Extract(project, [back], default) && GameSounds.Kept([back]).Count == 1, "a missing sound is taken out of the installed game and kept");
                File.WriteAllText(Path.Combine(root, "tools", "menu_sounds.py"), "raise SystemExit(2)\n");
                Check(!await GameSounds.Extract(project, [back], default), "a game that cannot be read changes nothing");
            }
        }
        finally
        {
            MenuSounds.UseGame(new Dictionary<string, GameSound>());
            Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", was); Environment.SetEnvironmentVariable(GameSounds.Variable, off);
        }
    }
}
