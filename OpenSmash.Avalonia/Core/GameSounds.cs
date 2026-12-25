// The menus' sounds from the player's own game: tools/menu_sounds.py takes the tracks asked for out of the installed game's
// files and writes them as wave files into the launcher's own folder on this PC (%LOCALAPPDATA%\OpenSmash\menu-sounds,
// ~/.local/share/OpenSmash/menu-sounds on Linux; OPENSMASH_SETTINGS_DIR moves the OpenSmash folder, as for the fighter
// icons). Later starts read those. No sound of the game comes with the launcher, is downloaded or is sent anywhere; without
// the game's files there is none, and the menus play their own (Visuals/MenuSounds.cs). OPENSMASH_GAME_SOUNDS=0: never.
using System.Buffers.Binary;
namespace OpenSmash.Core;

/// <summary>16 bit samples; with two channels left and right take turns</summary>
public sealed record GameSound(short[] Samples, int Rate, int Channels);

public static class GameSounds
{
    public const string Variable = "OPENSMASH_GAME_SOUNDS";

    /// <summary>where the sounds are kept, or null (turned off, or no folder of the user's own)</summary>
    public static string? Folder()
    {
        string? v = Environment.GetEnvironmentVariable(Variable)?.Trim();
        if (v == "0" || string.Equals(v, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase)) return null;
        string? dir = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (local == "") return null;
            dir = Path.Combine(local, "OpenSmash");
        }
        return Path.Combine(dir, "menu-sounds");
    }

    /// <summary>the ones of these tracks that are kept already (the game's names, "se_system_cursor"). Never throws for files
    /// that are missing or damaged.</summary>
    public static Dictionary<string, GameSound> Kept(IEnumerable<string> tracks)
    {
        var got = new Dictionary<string, GameSound>();
        if (Folder() is not { } folder) return got;
        foreach (string track in tracks)
        {
            string file = Path.Combine(folder, track + ".wav");
            try
            {
                if (!File.Exists(file)) continue;
                if (Read(File.ReadAllBytes(file)) is { } sound) got[track] = sound;
                else File.Delete(file);   // (damaged: taken out of the game again)
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return got;
    }

    /// <summary>takes these tracks out of the installed game; false when there is no game to read. Slow (it unpacks the whole
    /// sound bank): not for the window's thread. Never throws for files that are missing or damaged.</summary>
    public static async Task<bool> Extract(Project project, IReadOnlyCollection<string> tracks, CancellationToken stop)
    {
        string script = project.PathIn("tools", "menu_sounds.py"), python = project.Python;
        if (tracks.Count == 0 || Folder() is not { } folder || !File.Exists(script) || !File.Exists(project.PathIn("dump", "modules", "romfs.cfg"))) return false;
        if (OperatingSystem.IsWindows() && !File.Exists(python)) return false;   // (a bare "python" opens Microsoft's store)
        try
        {
            Directory.CreateDirectory(folder);
            return await ProcessRunner.Run(new Command(python, [script, "--out", folder, .. tracks], project.Root), _ => { }, stop,
                logPath: project.PathIn("build", "logs", "menu_sounds.log")) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>a wave file of 16 bit samples, or null</summary>
    public static GameSound? Read(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12 || !file[..4].SequenceEqual("RIFF"u8) || !file[8..12].SequenceEqual("WAVE"u8)) return null;
        int rate = 0, channels = 0;
        for (var rest = file[12..]; rest.Length >= 8;)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]); var tag = rest[..4]; rest = rest[8..];
            if (size > rest.Length) return null;
            var part = rest[..(int)size];
            if (tag.SequenceEqual("fmt "u8) && size >= 16)
            {
                channels = BinaryPrimitives.ReadInt16LittleEndian(part[2..]); rate = BinaryPrimitives.ReadInt32LittleEndian(part[4..]);
                if (BinaryPrimitives.ReadInt16LittleEndian(part) != 1 || BinaryPrimitives.ReadInt16LittleEndian(part[14..]) != 16 || channels is not (1 or 2) || rate is < 8000 or > 96000) return null;
            }
            else if (tag.SequenceEqual("data"u8))
            {
                if (rate == 0 || size == 0) return null;
                var samples = new short[size / 2];
                for (int i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(part[(2 * i)..]);
                return new(samples, rate, channels);
            }
            rest = rest[(int)Math.Min(rest.Length, size + (size & 1))..];
        }
        return null;
    }
}
