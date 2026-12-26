using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The fighters drawn as silhouettes behind the Play page (Controls/FighterStage.cs), from the player's own game: each
/// fighter's full-body render, ui/replace/chara/chara_3/chara_3_&lt;key&gt;_00.bntx in data.arc (a DLC fighter's is under
/// ui/replace_patch, in every updated game whether the DLC is owned or not), is taken out with the folder's
/// tools/arc.py, read (Bntx.cs), and kept as its shape alone: a white picture with the render's coverage, cut to its edges,
/// in build\work\fighter_art\&lt;game data version&gt;\&lt;key&gt;.png. A mode's backdrop is kept the same way: a stage preview's
/// light alone (stage.&lt;name&gt;.png). Nothing of the game's is in this repository or downloaded.
///
/// A folder that cannot run its tools (a settings-only copy), a game that is not set up, a fighter missing from the
/// archive (marked &lt;key&gt;.none and not asked again), or any error gives no picture, and the stage draws
/// its own placeholder figures. All of it runs off the UI thread; nothing waits for it. OPENSMASH_FIGHTER_ART=0: only the
/// pictures already kept are used.
/// </summary>
internal static class FighterArt
{
    // (chara_3: the same full-body render as the roster's chara_5, at two to four times its size; brought down to
    // MaxHeight with an area filter, its edges come out smooth at any size the stage draws them)
    const string Set = "chara_3";
    const int MaxHeight = 640;
    // (raise when the kept pictures should be made again: a change to how a shape is cut)
    const string Revision = "m3";
    const string StagePrefix = "stage.";

    /// <summary>The stage previews a mode's backdrop can be (ui/replace/stage/stage_2/stage_2_&lt;name&gt;.bntx): the base
    /// game's.</summary>
    public static readonly string[] Stages = ["end", "battlefield", "poke_stadium2", "zelda_skyward", "animal_city", "fe_siege"];

    // (where a picture can be in the archive: the base game's folder, then the updates' one, where the DLC fighters are;
    // the same file name in each)
    static string[] ArchivePaths(string key) => key.StartsWith(StagePrefix, StringComparison.Ordinal)
        ? [$"ui/replace/stage/stage_2/stage_2_{key[StagePrefix.Length..]}.bntx"]
        : [$"ui/replace/chara/{Set}/{Set}_{ArtName(key)}_00.bntx", $"ui/replace_patch/chara/{Set}/{Set}_{ArtName(key)}_00.bntx"];

    // (Pyra and Mythra are one fighter, and their render together is under Pyra's name)
    static string ArtName(string key) => key == "element" ? "eflame_first" : key;

    /// <summary>The fighter that stands on the stage for this one: Pyra or Mythra alone, however the game or SSBU Arena
    /// names them, is the two together.</summary>
    public static string Stands(string key) =>
        key.StartsWith("eflame", StringComparison.Ordinal) || key.StartsWith("elight", StringComparison.Ordinal) ? "element" : key;

    /// <summary>Fighters for the modes that do not show the player's own: distinct in outline, the DLC's among them.</summary>
    public static readonly string[] Pool =
    [
        "mario", "pikachu", "link", "samus", "kirby", "fox", "donkey", "yoshi", "marth", "ike", "inkling", "koopa", "sonic",
        "snake", "cloud", "captain", "lucario", "gekkouga", "ness", "pit", "peach", "bayonetta", "ridley", "wolf", "shulk",
        "lucina", "roy", "zelda", "ganon", "metaknight", "rockman", "sheik", "ryu", "simon", "krool", "gaogaen", "palutena",
        "falco", "luigi", "wario", "dedede", "diddy", "mewtwo", "kamui", "chrom", "richter", "ken", "littlemac", "robot",
        "packun", "jack", "brave", "buddy", "dolly", "master", "tantan", "pickel", "edge", "element", "demon", "trail",
    ];

    /// <summary>The player's ranked fighters as last seen, kept beside the pictures (mains.txt): the stage starts with
    /// them, before SSBU Arena has answered. Empty when none are kept.</summary>
    public static IReadOnlyList<string> KeptMains(string? root)
    {
        if (string.IsNullOrEmpty(root)) return [];
        try
        {
            string file = Path.Combine(root, "build", "work", "fighter_art", "mains.txt");
            return File.Exists(file) ? File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length is > 0 and < 40).Take(12).ToList() : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public static void KeepMains(string? root, IReadOnlyList<string> keys)
    {
        if (string.IsNullOrEmpty(root) || !Extracts) return;
        try
        {
            string folder = Path.Combine(root, "build", "work", "fighter_art");
            if (!Directory.Exists(Path.Combine(root, "build"))) return;
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "mains.txt"), keys);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static readonly ConcurrentDictionary<string, Bitmap> Loaded = new();
    static readonly SemaphoreSlim Gate = new(1);
    static volatile bool _toolsFailed;

    static bool Extracts => Environment.GetEnvironmentVariable("OPENSMASH_FIGHTER_ART") != "0";

    /// <summary>The kept pictures' folder: per game data version, so an update of the game makes them again.</summary>
    static string Folder(string root)
    {
        string version = "unknown";
        try
        {
            string file = Path.Combine(root, "version.txt");
            if (File.Exists(file))
                foreach (string line in File.ReadLines(file))
                    if (line.StartsWith("data.arc ", StringComparison.Ordinal)) { version = line[9..].Trim(); break; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (char c in Path.GetInvalidFileNameChars()) version = version.Replace(c, '_');
        return Path.Combine(root, "build", "work", "fighter_art", version + "-" + Revision);
    }

    /// <summary>A stage's preview as a backdrop (Stages): its light alone, as the coverage of a white picture. Null when
    /// it cannot be had. Never throws.</summary>
    public static async Task<Bitmap?> LoadStageAsync(string? root, string stage)
    {
        string key = StagePrefix + stage;
        return (await LoadAsync(root, [key]).ConfigureAwait(false)).GetValueOrDefault(key);
    }

    /// <summary>The pictures of these fighters that can be had (a fighter without one is left out), taking out the ones
    /// not kept yet. Never throws.</summary>
    public static async Task<IReadOnlyDictionary<string, Bitmap>> LoadAsync(string? root, IReadOnlyList<string> keys)
    {
        var found = new Dictionary<string, Bitmap>();
        if (string.IsNullOrEmpty(root) || keys.Count == 0) return found;
        try
        {
            string folder = Folder(root);
            await Task.Run(async () =>
            {
                var missing = keys.Distinct().Where(k => !Loaded.ContainsKey(Path.Combine(folder, k + ".png"))
                                                         && !File.Exists(Path.Combine(folder, k + ".png"))
                                                         && !File.Exists(Path.Combine(folder, k + ".none"))).ToList();
                if (missing.Count > 0 && Extracts && !_toolsFailed) await ExtractAsync(root, folder, missing).ConfigureAwait(false);
                foreach (string key in keys.Distinct())
                {
                    string path = Path.Combine(folder, key + ".png");
                    if (Loaded.TryGetValue(path, out var kept)) { found[key] = kept; continue; }
                    if (!File.Exists(path)) continue;
                    try { found[key] = Loaded.GetOrAdd(path, _ => new Bitmap(path)); }
                    catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or NotSupportedException)
                    {
                        AppLog.Write("fighter art: " + key + ": " + e.Message);
                        TryDelete(path);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("fighter art: " + e.Message);
        }
        return found;
    }

    static async Task ExtractAsync(string root, string folder, List<string> keys)
    {
        if (Tools.Project(root) is not { } project) return;
        await Gate.WaitAsync().ConfigureAwait(false);
        string temporary = Path.Combine(folder, "tmp-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(temporary);
            Prune(folder);
            string[] arguments = ["get", .. keys.SelectMany(ArchivePaths), "--out", temporary];
            var absent = new ConcurrentBag<string>();
            var (exit, last) = await Tools.RunAsync(project, Tools.Python(project, "arc.py", arguments), "fighter_art.log",
                line => { if (line.EndsWith(": not in the archive", StringComparison.Ordinal)) absent.Add(line); })
                .ConfigureAwait(false);
            if (exit != 0)
            {
                // (no game set up yet, or no Python: the placeholders, and no new try until the launcher starts again)
                _toolsFailed = true;
                AppLog.Write("fighter art: arc.py exit " + exit + ": " + Tools.Tail(last, 2));
                return;
            }
            foreach (string key in keys)
            {
                string[] paths = ArchivePaths(key);
                string name = Path.GetFileName(paths[0]);
                string bntx = Path.Combine(temporary, name);
                string png = Path.Combine(folder, key + ".png");
                if (!File.Exists(bntx))
                {
                    // (arc.py names what the archive does not have, in none of its places; anything else may be passing,
                    // so it is asked again)
                    if (paths.All(p => absent.Any(l => l.Contains(p + ": not in the archive", StringComparison.Ordinal))))
                        await File.WriteAllTextAsync(Path.Combine(folder, key + ".none"), "").ConfigureAwait(false);
                    continue;
                }
                var image = Bntx.Decode(await File.ReadAllBytesAsync(bntx).ConfigureAwait(false));
                var shaped = image == null ? null : key.StartsWith(StagePrefix, StringComparison.Ordinal) ? Light(image) : Shape(image);
                if (shaped is not { } shape)
                {
                    AppLog.Write("fighter art: " + key + ": not read");
                    await File.WriteAllTextAsync(Path.Combine(folder, key + ".none"), "").ConfigureAwait(false);
                    continue;
                }
                using var bitmap = ToBitmap(shape);
#pragma warning disable CS0618   // (the PNG default; the newer overload wants encoder options it does not need)
                bitmap.Save(png + ".tmp");
#pragma warning restore CS0618
                File.Move(png + ".tmp", png, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or System.ComponentModel.Win32Exception)
        {
            AppLog.Write("fighter art: " + e.Message);
        }
        finally
        {
            try { Directory.Delete(temporary, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Gate.Release();
        }
    }

    /// <summary>The render as its shape: white, its coverage a little firmer (the soft shadow some renders carry is left
    /// out), cut to the figure's edges. Null when there is nothing in it.</summary>
    internal static Bntx.Image? Shape(Bntx.Image image)
    {
        int w = image.Width, h = image.Height;
        var alpha = new byte[w * h];
        int left = w, top = h, right = -1, bottom = -1;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int a = Math.Clamp((image.Rgba[(y * w + x) * 4 + 3] - 64) * 255 / (255 - 64), 0, 255);
                alpha[y * w + x] = (byte)a;
                if (a <= 8) continue;
                left = Math.Min(left, x); right = Math.Max(right, x);
                top = Math.Min(top, y); bottom = Math.Max(bottom, y);
            }
        if (right < 0) return null;
        int cw = right - left + 1, ch = bottom - top + 1;
        var cut = new byte[cw * ch];
        for (int y = 0; y < ch; y++) Array.Copy(alpha, (y + top) * w + left, cut, y * cw, cw);
        if (ch > MaxHeight) (cut, cw, ch) = Shrink(cut, cw, ch, MaxHeight);
        return White(cut, cw, ch);
    }

    /// <summary>A stage preview as its light: the luminance, stretched to its own darkest and brightest, as coverage.</summary>
    internal static Bntx.Image? Light(Bntx.Image image)
    {
        int n = image.Width * image.Height;
        var light = new byte[n];
        int low = 255, high = 0;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4, l = (image.Rgba[o] * 54 + image.Rgba[o + 1] * 183 + image.Rgba[o + 2] * 19) >> 8;
            light[i] = (byte)l;
            low = Math.Min(low, l); high = Math.Max(high, l);
        }
        if (high - low < 16) return null;
        for (int i = 0; i < n; i++) light[i] = (byte)((light[i] - low) * 255 / (high - low));
        return White(light, image.Width, image.Height);
    }

    static Bntx.Image White(byte[] alpha, int w, int h)
    {
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < alpha.Length; i++)
        {
            rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = 255;
            rgba[i * 4 + 3] = alpha[i];
        }
        return new Bntx.Image(w, h, rgba);
    }

    /// <summary>Brought down to this height by averaging each pixel's whole footprint (an area filter: no stair-steps
    /// at the edges, as plain sampling leaves).</summary>
    static (byte[], int, int) Shrink(byte[] alpha, int w, int h, int height)
    {
        double f = (double)h / height;
        int nw = Math.Max(1, (int)Math.Round(w / f)), nh = height;
        var result = new byte[nw * nh];
        Parallel.For(0, nh, y =>
        {
            double y0 = y * f, y1 = Math.Min(h, (y + 1) * f);
            for (int x = 0; x < nw; x++)
            {
                double x0 = x * f, x1 = Math.Min(w, (x + 1) * f), sum = 0, area = 0;
                for (int sy = (int)y0; sy < y1; sy++)
                {
                    double wy = Math.Min(sy + 1, y1) - Math.Max(sy, y0);
                    for (int sx = (int)x0; sx < x1; sx++)
                    {
                        double wx = Math.Min(sx + 1, x1) - Math.Max(sx, x0);
                        sum += alpha[sy * w + sx] * wx * wy;
                        area += wx * wy;
                    }
                }
                result[y * nw + x] = (byte)Math.Clamp(Math.Round(sum / Math.Max(area, 1e-9)), 0, 255);
            }
        });
        return (result, nw, nh);
    }

    public static WriteableBitmap ToBitmap(Bntx.Image image)
    {
        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96),
            PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        for (int y = 0; y < image.Height; y++)
            Marshal.Copy(image.Rgba, y * image.Width * 4, buffer.Address + y * buffer.RowBytes, image.Width * 4);
        return bitmap;
    }

    // (the pictures of an earlier game version or an earlier way of making them: let go)
    static void Prune(string folder)
    {
        try
        {
            if (Path.GetDirectoryName(folder) is not { } parent) return;
            foreach (string other in Directory.GetDirectories(parent))
                if (!string.Equals(Path.GetFullPath(other), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase)
                    && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(other), @"-m\d+$"))
                    Directory.Delete(other, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
