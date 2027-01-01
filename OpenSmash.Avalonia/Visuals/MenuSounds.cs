// The menus' sounds: short ones for moving, choosing, going back, changing page, a switch, a value, a question, a refusal and the
// end of a list, one when the launcher opens and one when the game starts. How loud each is: SoundLevel.cs. Once the player's own game is installed they are the game's own menu sounds, read from its files on
// this PC (Core/GameSounds.cs); until then, and for any the game's files lack, they are made here from plain tones and noise.
// None of the game's comes with the launcher.
using Avalonia.Input;
namespace OpenSmash.Visuals;

/// <summary>Move: the selection goes on; Choose: a choice is confirmed; Back; Page: along the top bar; Bump: not possible now;
/// Edge: nothing further that way; Land: the launcher opens; Start: the game starts; Done: a piece of work got to its end;
/// On, Off: a switch; Edit: a setting is taken hold of, Step: its value goes on (Choose keeps it, Back puts the old one back);
/// Reset: back to the default; Question: a box asks or tells something; Delete; Type, Erase: a letter on the launcher's own keyboard</summary>
enum MenuSound { Move, Choose, Back, Page, Bump, Edge, Land, Start, Done, On, Off, Edit, Step, Reset, Question, Delete, Type, Erase }

static class MenuSounds
{
    public const int Rate = 44100;
    /// <summary>the track of the game's that is heard for each, by the game's name for it. Chosen by those names: the cursor,
    /// "fixed" (a choice confirmed), a page change, the beep of a refusal, a panel sliding in, Ready to Fight, a save, a check mark
    /// set and taken away, a palette that opens, a number that changes, and so on. Of several that fit, the one that is over soonest.
    /// Edge has none: it comes often, and has to stay softer than any of the game's.</summary>
    internal static readonly IReadOnlyDictionary<MenuSound, string> GameTracks = new Dictionary<MenuSound, string>
    {
        [MenuSound.Move] = "se_system_cursor", [MenuSound.Choose] = "se_system_fixed", [MenuSound.Back] = "se_system_cancel", [MenuSound.Page] = "se_system_page_change",
        [MenuSound.Bump] = "se_system_beep", [MenuSound.Land] = "se_system_slide_in", [MenuSound.Start] = "se_system_r2f_fixed", [MenuSound.Done] = "se_system_save",
        [MenuSound.On] = "se_system_check_on", [MenuSound.Off] = "se_system_check_off", [MenuSound.Edit] = "se_system_pallet_open", [MenuSound.Step] = "se_system_number_change",
        [MenuSound.Reset] = "se_system_position_reset", [MenuSound.Question] = "se_system_infowindow_open", [MenuSound.Delete] = "se_system_delete_trush", [MenuSound.Type] = "se_system_word_input", [MenuSound.Erase] = "se_system_word_erase",
    };
    static volatile IReadOnlyDictionary<string, OpenSmash.Core.GameSound> _game = new Dictionary<string, OpenSmash.Core.GameSound>();
    /// <summary>from now on these tracks of the game's (by name) are heard in place of the sounds made here</summary>
    internal static void UseGame(IReadOnlyDictionary<string, OpenSmash.Core.GameSound> tracks) => _game = tracks;
    internal static OpenSmash.Core.GameSound? FromGame(MenuSound sound) => GameTracks.TryGetValue(sound, out var track) ? _game.GetValueOrDefault(track) : null;
    static readonly Dictionary<MenuSound, short[]> Made = [];
    /// <summary>the samples of the sound made here, one channel</summary>
    public static short[] Samples(MenuSound sound)
    {
        lock (Made) { if (Made.TryGetValue(sound, out var known)) return known; }
        double length = sound switch { MenuSound.Move => .07, MenuSound.Choose => .34, MenuSound.Back => .2, MenuSound.Page => .26, MenuSound.Bump => .1, MenuSound.Edge => .07, MenuSound.Land => 1.3, MenuSound.Done => .9,
            MenuSound.On or MenuSound.Off => .16, MenuSound.Edit => .18, MenuSound.Step => .08, MenuSound.Reset => .34, MenuSound.Question => .3, MenuSound.Delete => .42, MenuSound.Type => .06, MenuSound.Erase => .08, _ => 1.5 };
        var mix = new double[(int)(length * Rate)];
        // a tone that starts at once and rings out: `ring` is the time in which it falls to a third, `to` where its pitch ends up
        void Tone(double at, double hz, double loud, double ring, double to = 0, double bright = .25)
        {
            double turn = 0;
            for (int i = (int)(at * Rate); i < mix.Length; i++)
            {
                double t = (double)i / Rate - at, f = to > 0 ? to + (hz - to) * Math.Exp(-t / (ring * .6)) : hz;
                turn += 2 * Math.PI * f / Rate;
                double body = Math.Sin(turn) + bright * Math.Sin(2 * turn) * Math.Exp(-t / (ring * .5)) + bright * .5 * Math.Sin(3 * turn) * Math.Exp(-t / (ring * .3));
                mix[i] += loud * Math.Min(1, t / .002) * Math.Exp(-t / ring) * body;
            }
        }
        // air: noise through a narrow band that moves from one pitch to another, loudest at `peak`
        void Air(double at, double lasts, double from, double to, double loud, double peak = .4)
        {
            var noise = new Random(7); double low = 0, band = 0;
            for (int i = 0; i < (int)(lasts * Rate) && (int)(at * Rate) + i < mix.Length; i++)
            {
                double p = i / (lasts * Rate), f = 2 * Math.Sin(Math.PI * (from * Math.Pow(to / from, p)) / Rate), shape = p < peak ? p / peak : (1 - p) / (1 - peak);
                double high = noise.NextDouble() * 2 - 1 - low - .7 * band; band += f * high; low += f * band;
                mix[(int)(at * Rate) + i] += loud * shape * shape * band;
            }
        }
        switch (sound)
        {
            case MenuSound.Move: Tone(0, 1480, .3, .014, 1100); Air(0, .012, 5000, 3000, .25, .1); break;
            case MenuSound.Choose: Tone(0, 880, .3, .05, bright: .4); Tone(.05, 1318.5, .34, .09, bright: .35); Tone(.05, 1760, .14, .08); Air(0, .02, 6000, 3000, .3, .1); break;
            case MenuSound.Back: Tone(0, 880, .28, .04, bright: .3); Tone(.045, 587.3, .3, .06, bright: .3); break;
            case MenuSound.Page: Air(0, .2, 700, 4200, .5, .5); Tone(.1, 1174.7, .2, .05); break;
            case MenuSound.Bump: Tone(0, 230, .42, .025, 130, .1); break;
            case MenuSound.Edge: Tone(0, 340, .1, .016, 240, 0); break;
            case MenuSound.On: Tone(0, 1046.5, .22, .02, bright: .3); Tone(.035, 1568, .3, .035, bright: .3); break;
            case MenuSound.Off: Tone(0, 1046.5, .26, .02, bright: .3); Tone(.035, 698.5, .28, .035, bright: .3); break;
            case MenuSound.Edit: Air(0, .015, 5000, 3000, .2, .1); Tone(0, 1174.7, .3, .045, bright: .35); break;
            case MenuSound.Step: Tone(0, 1760, .26, .016, 1568, .15); break;
            case MenuSound.Reset: Air(0, .16, 3600, 900, .35, .3); Tone(.06, 880, .26, .04, bright: .3); Tone(.12, 659.3, .26, .06, bright: .3); break;
            case MenuSound.Question: Air(0, .09, 900, 3000, .3, .6); Tone(.03, 784, .24, .06, bright: .3); Tone(.075, 1174.7, .26, .07, bright: .3); break;
            case MenuSound.Delete: Air(0, .22, 2600, 320, .5, .25); Tone(.04, 311.1, .34, .07, 155.6, .25); break;
            case MenuSound.Type: Tone(0, 1318.5, .26, .012, bright: .2); Air(0, .01, 5000, 3500, .2, .1); break;
            case MenuSound.Erase: Tone(0, 740, .26, .018, 560, .2); break;
            case MenuSound.Land:
                Tone(0, 190, .55, .12, 62, .15); Air(0, .05, 2500, 700, .4, .05);
                foreach (var (hz, at) in new[] { (659.3, .16), (987.8, .2), (1318.5, .24), (1975.5, .28) }) Tone(at, hz, .13, .3, bright: .2);
                Air(.45, .3, 600, 3600, .28, .6); break;
            case MenuSound.Done:
                foreach (var (hz, at) in new[] { (784.0, 0.0), (1046.5, .08), (1318.5, .16), (1568, .24) }) Tone(at, hz, .22, at < .2 ? .09 : .24, bright: .3);
                break;
            default:
                Tone(0, 880, .24, .06, bright: .4); Tone(.06, 1318.5, .28, .1, bright: .35); Air(.05, .42, 3200, 260, .55, .5); Tone(.4, 120, .5, .16, 52, .1);
                foreach (var (hz, at) in new[] { (440.0, .44), (659.3, .47), (880, .5), (1318.5, .53) }) Tone(at, hz, .13, .34, bright: .2);
                break;
        }
        int fade = Rate / 100;
        var done = mix.Select((v, i) => (short)(Math.Tanh(v) * 26000 * Math.Min(1, (mix.Length - i) / (double)fade))).ToArray();
        lock (Made) return Made[sound] = done;
    }
    static readonly Dictionary<(MenuSound, OpenSmash.Core.GameSound?), (OpenSmash.Core.GameSound At, double Gain)> Ready = [];
    /// <summary>the sound as it is heard at this volume (0 to 1): the game's where there is one, else the one made here</summary>
    internal static OpenSmash.Core.GameSound Leveled(MenuSound sound, double loud)
    {
        var key = (sound, FromGame(sound)); (OpenSmash.Core.GameSound At, double Gain) one;   // (the game's may come after the one made here was heard)
        lock (Ready) if (!Ready.TryGetValue(key, out one)) { var at = SoundLevel.Prompt(key.Item2 ?? new(Samples(sound), Rate, 1)); Ready[key] = one = (at, SoundLevel.Gain(sound, at)); }
        double gain = one.Gain * loud; var from = one.At.Samples; var to = new short[from.Length];
        for (int i = 0; i < to.Length; i++) to[i] = (short)Math.Clamp(Math.Round(from[i] * gain), short.MinValue, short.MaxValue);
        return one.At with { Samples = to };
    }
    /// <summary>the same as a wave file</summary>
    public static byte[] Wave(MenuSound sound, double loud)
    {
        var (at, rate, channels) = Leveled(sound, loud); var to = new MemoryStream(); using var w = new BinaryWriter(to);
        w.Write("RIFF"u8); w.Write(36 + at.Length * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write("data"u8); w.Write(at.Length * 2); foreach (short v in at) w.Write(v);
        w.Flush(); return to.ToArray();
    }

    // ---- played ----
    /// <summary>for the tests: called instead of playing, and at what volume</summary>
    public static Action<MenuSound>? Heard; internal static double HeardAt;
    static readonly System.Collections.Concurrent.BlockingCollection<(MenuSound Sound, double Loud, long At)> Asked = [];
    static bool _started, _broken;
    public static void Play(MenuSound sound, double loud)
    {
        if (Heard != null) { HeardAt = loud; Heard(sound); return; }
        if (loud <= 0 || _broken) return;
        if (!_started) { _started = true; new Thread(Run) { IsBackground = true, Name = "menu sounds" }.Start(); }
        Asked.Add((sound, loud, Environment.TickCount64));
    }
    // On a thread of its own: neither making a sound nor a slow sound system holds the window up. Without a way to play one there is silence.
    static void Run()
    {
        try
        {
            while (true)
            {
                // (opening the device takes about 50 ms, a voice that is open 1: it stays open while the menus are being used)
                if (!Asked.TryTake(out var next, OperatingSystem.IsWindows() && MenuVoices.Open ? 20000 : Timeout.Infinite)) { MenuVoices.Rest(); continue; }
                if (Asked.Count > 0 && Environment.TickCount64 - next.At > 150) continue;   // (the sound system was slow: what is long past is not made up for)
                if (OperatingSystem.IsWindows()) { var (at, rate, channels) = Leveled(next.Sound, next.Loud); MenuVoices.Play(at, rate, channels); }
                else PlayFile(next.Sound, next.Loud);
            }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { _broken = true; }
    }
    // (a sound's own length and this much more: starting the sound system can take a second or two. The longest of the game's lasts 3.3 s)
    static readonly TimeSpan Spare = TimeSpan.FromSeconds(3);
    static SoundPlayers? _players; static readonly Dictionary<string, TimeSpan> Lasts = [];
    static string? _folder, _player;
    // (gone again when the launcher closes: each run that made a sound left one behind)
    static string SoundFolder()
    {
        string folder = Directory.CreateTempSubdirectory("opensmash-sounds").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(folder, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } };
        return folder;
    }
    // (macOS and Linux; only the thread of the menu sounds calls this)
    static void PlayFile(MenuSound sound, double loud)
    {
        _players ??= new(4);   // (before the folder: at the end the players go first)
        _folder ??= SoundFolder();
        _player ??= (OperatingSystem.IsMacOS() ? ["/usr/bin/afplay"] : new[] { "/usr/bin/pw-play", "/usr/bin/paplay", "/usr/bin/aplay" }).FirstOrDefault(File.Exists) ?? "";
        if (_player == "") { _broken = true; return; }
        int level = (int)Math.Ceiling(loud * 25); string file = Path.Combine(_folder, $"{sound}-{level}{(FromGame(sound) == null ? "" : "-game")}.wav");
        if (!File.Exists(file)) { byte[] wave = Wave(sound, level / 25.0); File.WriteAllBytes(file, wave); Lasts[file] = TimeSpan.FromSeconds((wave.Length - 44) / (double)BitConverter.ToInt32(wave, 28)); }
        var how = new System.Diagnostics.ProcessStartInfo(_player) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true }; how.ArgumentList.Add(file);
        _players.Start(how, Lasts[file] + Spare);
    }
}

public sealed partial class ClassicSurface
{
    bool? _sounds;
    /// <summary>the menus' sounds, on until they are switched off; remembered in build/menu_sounds.txt</summary>
    internal bool SoundsOn
    {
        get
        {
            if (_sounds is { } known) return known;
            if (Project == null) return true;
            try { string file = Project.PathIn("build", "menu_sounds.txt"); _sounds = !File.Exists(file) || File.ReadAllText(file).Trim() != "off"; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _sounds = true; }
            return _sounds.Value;
        }
        set
        {
            _sounds = value; if (Project == null) return;
            try { Directory.CreateDirectory(Project.PathIn("build")); File.WriteAllText(Project.PathIn("build", "menu_sounds.txt"), value ? "on\n" : "off\n"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (not remembered)
        }
    }
    /// <summary>as loud as the game's Volume, and quiet beside it (SoundLevel.cs). A new install starts at 25 (Core/FirstVolume.cs). One made
    /// before that has the 100 the game wrote itself, loud for a menu: a quarter there, until the player has set Volume here once</summary>
    double SoundVolume => _volumeUnset && !_changedSettings.Contains("volume") ? .25 : int.TryParse(GetSetting("volume"), out int v) ? Math.Clamp(v, 0, 100) / 100.0 : 1;
    bool _volumeUnset = true;   // (no volume in display.ini, or 100 and never set here: launcher.ini's volume_set)
    internal void Sound(MenuSound sound)
    {
        _sounded = true; if (sound != MenuSound.Edge) _edge = "";
        double held = Held(sound); if (held == 0 || !Awake || !SoundsOn || GameRunning && !StartingGame) return;
        _soundedAt = Now; MenuSounds.Play(sound, held * SoundVolume);
    }
    double _soundedAt = -9;
    // A direction, a value or a key that is held down comes about 12 (a pad) to 30 times a second: too much to hear each. What comes
    // that quickly is heard some seven times a second at most, and more softly each time, down to a half (6 dB). Pressed by hand, every
    // step is heard. How loud: 0 to 1, 0 is not at all.
    const double HeldWithin = .13, HeldEvery = .13;
    double _stepAsked = -9, _stepHeard = -9, _stepLoud = 1;
    double Held(MenuSound sound)
    {
        if (sound is not (MenuSound.Move or MenuSound.Step or MenuSound.Type or MenuSound.Erase)) return 1;
        bool held = Now - _stepAsked < HeldWithin; _stepAsked = Now;
        if (!held) _stepLoud = 1; else if (Now - _stepHeard < HeldEvery) return 0; else _stepLoud = Math.Max(.5, _stepLoud * .85);
        _stepHeard = Now; return _stepLoud;
    }
    string _edge = "";   // (the end that was heard last: where, and which way)
    /// <summary>nothing further that way: a soft tick, once until something else was done</summary>
    void EdgeSound(Key way)
    {
        string edge = $"{way}|{SoundPage}|{SoundAt}"; if (edge == _edge) return;
        Sound(MenuSound.Edge); _edge = edge;
    }
    bool _sounded;   // (something was heard since the page was last painted)

    // Moving makes its sound on every page alike: when what is selected changed right after a key or a move of the pointer.
    double _inputAt = -9, _backAt = -9, _movedAt = -9, _heardPageAt = -9; string _heardAt = "", _heardPage = "", _backFrom = "";
    string SoundPage => IsInstaller ? SetupPage + ":" + HasPrompt : _view + ":" + _newsOpen + ":" + _playOpen + ":" + _settingsOpen + ":" + (_settingsOpen && !SettingsSide ? _settingsTab : 0) + ":" + HasPrompt;
    /// <summary>what is chosen on a page that keeps it elsewhere than in _sel</summary>
    string _soundAt = "";
    string SoundAt => HasPrompt ? Inert(_hover) ? "" : _hover : IsInstaller ? _setupSel : _view switch
    {
        "play" or ModsHome => _playSel,
        "news" => _soundAt,   // (the help bar's line comes and goes with the wall, which a post slides over)
        // (the buttons of the pages without rows count as well)
        "settings" => $"{_settingsTab}|{InColumn}|{_sel}|{_soundAt}|{_help}|{_openDropdownKey}{(_openDropdownKey != null ? _dropdownHoverIndex : 0)}|{ButtonAt("update:", "dlc:", "storage:")}",
        "rooms" => ButtonAt("rooms:"),
        "friends" => ButtonAt("friends:"),
        "replay" => _keys ? "" : ButtonAt("replay:"),
        "profile" => $"{_profSel}|{_fighterPickOpen}{(_fighterPickOpen ? _fighterSel : 0)}",
        _ => _sel + "|" + _soundAt + "|" + _help,
    };
    string ButtonAt(params string[] of) => of.Any(_hover.StartsWith) ? _hover : "";
    // A value that the arrows or the pointer change: a sound of its own. While a level is dragged it keeps still, and is heard where it is let go.
    string _heardValue = "";
    string SelectedValue => !_settingsLoaded || InColumn || GetVisibleSettings() is var rows && (_sel < 0 || _sel >= rows.Length) ? "" : HeldValue(rows[_sel]);
    void SelectionSound()
    {
        string page = SoundPage, now = SoundAt, was = _heardAt, value = _pressed != "" ? _heardValue : _view == "settings" && !HasPrompt ? SelectedValue : ""; bool same = page == _heardPage;
        if (!same) _heardPageAt = Now;
        bool changed = same && now != "" && now != was && (was != "" || _inputAt > _heardPageAt);   // (a new page chooses its first one by itself)
        object? asks = AskedNow; if (asks != null && asks != _heardAsk && !_sounded && Now - _soundedAt > .15) Sound(MenuSound.Question);   // (one that comes by itself, or a moment after the press)
        if (_backFrom != "" && Now - _backAt < .1 && (page != _backFrom || changed)) { if (!_sounded) Sound(MenuSound.Back); }   // (Escape left a page, a menu, a list or a question)
        else if (changed && !_sounded && Now - _inputAt < .1 && Now - _firedAt > .05 && Now - _movedAt > .04) { _movedAt = Now; Sound(MenuSound.Move); }
        else if (same && now == was && value != _heardValue && !_sounded && Now - _inputAt < .1 && Now - _firedAt > .05) Sound(MenuSound.Step);
        _backFrom = ""; (_heardPage, _heardAt, _heardValue, _heardAsk) = (page, now, value, asks); _sounded = false;
    }
    void BackSound() => (_backFrom, _backAt, _sounded) = (SoundPage, Now, false);   // (what was heard before does not stand for it)

    // The question that is open, or null. (The keyboard on the screen and the list of folders are places to go to, not questions.)
    object? _heardAsk;
    object? AskedNow => (object?)_modal ?? (_presetAsk != "" ? "preset" : _sharePrompt ? "share" : _checkModsPrompt ? "check" : _pluginPrompt ? "plugin" : _newModsPrompt ? "new" : _rebuildPrompt ? "rebuild" : _shaderPrompt ? "shader" : _updatePrompt ? "update" : null);

    // A choice is heard once it has been carried out, and only if nothing that came of it had a sound of its own: a refusal is the
    // bump alone, a game that starts its own sound alone, a question that opens its own alone, and one choice that makes another is one choice.
    bool _choosing;
    void Choose(string id, Action<string> carryOut)
    {
        if (_choosing) { carryOut(id); return; }
        string place = ChoicePlace; bool starting = StartingGame, loses = id == "modal:yes" && _modal?.Loses == true; bool? was = TurnedOn(id); object? asked = AskedNow;
        (_choosing, _sounded) = (true, false);
        try { carryOut(id); } finally { _choosing = false; }
        if (_sounded || StartingGame && !starting && !HasPrompt) return;
        if (AskedNow is { } asks && asks != asked) Sound(MenuSound.Question);
        else if (loses) Sound(MenuSound.Delete);
        else if (was != null && TurnedOn(id) is { } on && on != was) Sound(on ? MenuSound.On : MenuSound.Off);
        else ChoiceSound(id, ChoicePlace != place);
    }
    /// <summary>whether the switch with this id is on; null: it is none</summary>
    bool? TurnedOn(string id)
    {
        string[] of = id.Split(':'); int n = of.Length > 1 && int.TryParse(of[1], out int at) ? at : -1;
        if (IsInstaller) return of[0] == "opt" && id != "opt:jobs" ? SetupOption(id) : null;
        switch (of[0])
        {
            case "set" when of.Length is 2 or 4 && n >= 0 && n < _settings.Length && IsSwitch(_settings[n]): return SwitchedOn(_settings[n]);
            case "modrow" or "modtoggle" when (of[0] == "modrow" ? n - ModActionCount : n) is var row && row >= 0 && row < _modLines.Count: return ModShownOn(_modLines[row]);
            case "ps" when _presets.Find(_presetEdit) is { } p:
                return of[1] == "use" ? _presets.Default == p.Id : null;
        }
        return id switch { "storage:save_disk" => SaveDiskOn, "community:shown" => Community.Shown, "update_prompt:dont" => _updateDontShow, _ => null };
    }
    string ChoicePlace => SoundPage + ":" + (_boardTab == "" ? _profTab : _boardTab) + ":" + InColumn + (IsInstaller ? _setupTab + ":" + _logTab : "");
    static bool Inert(string id) => id.EndsWith(":block") || id.StartsWith("ps:mod:") || id is "modscroll" or "setscroll" or "comp:fighter:panel" or "replay:line" or "replay:bar" || id.StartsWith("comp:bar:");   // (the dark round a question, a bar that was dragged)
    void ChoiceSound(string id, bool elsewhere)
    {
        if (id is "close" or "min" or "max" || Inert(id)) return;
        if (_backFrom != "") { _backFrom = ""; Sound(MenuSound.Back); return; }   // (Escape, on a page where that is one of its buttons)
        if (id.StartsWith("setup:tab:") || id.StartsWith("comp:tab:") || id.StartsWith("nav:") && id != "nav:back" || id == "brand") { if (elsewhere) Sound(MenuSound.Page); return; }   // (the page that is open already: nothing happens)
        if (id.StartsWith("vol:") || id.StartsWith("sticks:dz:") || id.StartsWith("sticks:range:") || id is "keys:player" or "keys:less" or "jobs:-" or "jobs:+") { Sound(MenuSound.Step); return; }
        if (id.StartsWith("remap:clear:") || id.StartsWith("keys:clear:")) { Sound(MenuSound.Reset); return; }
        Sound(id is "news:before" or "news:after" ? MenuSound.Move : id.EndsWith(":back") || id.EndsWith(":no") || id.EndsWith(":cancel") || id.EndsWith(":later") || id.EndsWith(":close") ? MenuSound.Back : MenuSound.Choose);
    }
}
