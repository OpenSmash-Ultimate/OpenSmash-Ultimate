// The mods' own pictures, beside the list on Mods: read away from the window's thread and only for the mod that is picked and the
// ones next to it, at the size they are shown. (All of them used to be read whenever the list was, at 128 points a side.)
#nullable disable
using System.Collections.Concurrent;
using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using SkiaSharp;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <summary>where a mod's picture is: the file in its folder, the one on GameBanana, or the small one os_mods.py keeps</summary>
    readonly record struct ModPicture(string File, string Url, string Small, long Written)
    {
        public bool None => File == "" && Url == "" && Small == "";
    }
    readonly Dictionary<string, ModPicture> _modPictures = [];
    // What was read, by picture and size; null while it is on its way, an empty one where there is nothing to show.
    readonly Dictionary<(ModPicture, int, int), (Bitmap Image, bool Ready, long Used)> _picturesRead = [];
    long _pictureUse;
    const int PicturesKept = 12;

    /// <summary>which picture stands for a row: its own, for a pack or a mod with colors the part that is chosen, else the pack's</summary>
    string PictureKey(ModLine m)
    {
        if (!m.Pick && !m.Child) return m.Thumb;
        string own = m.Names[m.Pick ? Math.Clamp(m.Active, 0, m.Names.Length - 1) : 0];
        if (_modPictures.TryGetValue(own, out var of) && of.File != "") return own;
        return m.Pick ? m.Thumb : "g:" + ModByName(own)?.Group;
    }

    /// <summary>a mod's picture for a place of this size: whether it is known yet, and what it is (null: it has none)</summary>
    (bool Ready, Bitmap Image) PictureOf(string key, float w, float h)
    {
        if (string.IsNullOrEmpty(key) || !_modPictures.TryGetValue(key, out var of) || of.None) return (true, null);
        var at = (of, Math.Max(1, (int)MathF.Ceiling(w)), Math.Max(1, (int)MathF.Ceiling(h)));
        if (_picturesRead.TryGetValue(at, out var read)) { _picturesRead[at] = read with { Used = ++_pictureUse }; return (read.Ready, read.Image); }
        // (the window is being resized: the one there is does until it has been read again, one size after the other)
        Bitmap other = null;
        foreach (var (key2, value) in _picturesRead) if (key2.Item1 == of) { if (!value.Ready) return (false, other ?? value.Image); other = value.Image ?? other; }
        while (_picturesRead.Count >= PicturesKept && _picturesRead.Where(p => p.Value.Ready).OrderBy(p => p.Value.Used).Where(p => p.Value.Image == null || p.Value.Image != other).Select(p => ((ModPicture, int, int)?)p.Key).FirstOrDefault() is { } old)
        { _picturesRead[old].Image?.Dispose(); _picturesRead.Remove(old); }
        _picturesRead[at] = (null, false, ++_pictureUse);
        string cache = Project?.PathIn("build", "work", "modthumbs");
        _ = Task.Run(async () =>
        {
            SKBitmap image = null;
            try { image = await ReadPicture(of, cache, at.Item2, at.Item3); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }   // (a damaged file: the mod shows its kind's shape)
            Dispatcher.UIThread.Post(() =>
            {
                if (!_picturesRead.ContainsKey(at)) { image?.Dispose(); return; }
                _picturesRead[at] = (image == null ? null : new Bitmap(image), true, ++_pictureUse); InvalidateVisual();
            });
        });
        return (false, other);
    }

    static async Task<SKBitmap> ReadPicture(ModPicture of, string cache, int w, int h)
    {
        if (of.File != "" && FitPicture(of.File, w, h) is { } own) return own;
        if (of.Url != "" && cache != null && await FetchPicture(of.Url, cache) is { } fetched && FitPicture(fetched, w, h) is { } sent) return sent;
        return of.Small != "" ? FitPicture(of.Small, w, h) : null;
    }

    /// <summary>a picture that fills w x h, its sides or its top and bottom cut off; a tall one stands whole in the middle</summary>
    internal static SKBitmap FitPicture(string file, int w, int h)
    {
        if (!File.Exists(file)) return null;
        using var codec = SKCodec.Create(file);
        if (codec == null || codec.Info.Width < 1 || codec.Info.Height < 1 || (long)codec.Info.Width * codec.Info.Height > 64_000_000) return null;
        using var whole = SKBitmap.Decode(codec);
        if (whole == null) return null;
        float across = w / (float)whole.Width, down = h / (float)whole.Height, k = whole.Height > whole.Width * 1.1f ? Math.Min(across, down) : Math.Max(across, down);
        var fit = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul); fit.Erase(SKColors.Transparent);
        using var canvas = new SKCanvas(fit); using var image = SKImage.FromBitmap(whole);
        float iw = whole.Width * k, ih = whole.Height * k, x = (w - iw) / 2, y = (h - ih) / 2;
        canvas.DrawImage(image, new SKRect(x, y, x + iw, y + ih), k < 1 ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKCubicResampler.Mitchell));
        return fit;
    }

    // A mod from Browse mods has its picture on GameBanana, and none in its folder: fetched once, then kept with the small ones.
    static readonly HttpClient PictureHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    static readonly ConcurrentDictionary<string, Task<string>> _fetches = new();   // (once a run, so that a missing one is not asked for again and again)
    internal static bool PictureHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && (u.Host == "gamebanana.com" || u.Host.EndsWith(".gamebanana.com", StringComparison.Ordinal));
    static readonly ConcurrentDictionary<string, bool> _fetchesFailed = new();
    /// <summary>pictures that did not come</summary>
    internal bool PicturesMissing => !_fetchesFailed.IsEmpty;
    /// <summary>they are asked for once more, when their mod is looked at</summary>
    internal void PicturesAgain()
    {
        if (_fetchesFailed.IsEmpty) return;
        foreach (string gone in _fetchesFailed.Keys) { _fetches.TryRemove(gone, out _); _fetchesFailed.TryRemove(gone, out _); }
        foreach (var none in _picturesRead.Where(p => p.Value.Ready && p.Value.Image == null).Select(p => p.Key).ToList()) _picturesRead.Remove(none);
    }
    static Task<string> FetchPicture(string url, string cache) => !PictureHost(url) ? Task.FromResult<string>(null) : _fetches.GetOrAdd(cache + "|" + url, async _ =>
    {
        string file = Path.Combine(cache, "gb-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..24].ToLowerInvariant());
        if (File.Exists(file)) return file;
        const int most = 12_000_000;
        try
        {
            using var ask = new HttpRequestMessage(HttpMethod.Get, url); ask.Headers.UserAgent.ParseAdd("OpenSmash");
            using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(60));   // (the client's own limit ends where the picture begins)
            using var answer = await PictureHttp.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, quiet.Token);
            if ((int)answer.StatusCode >= 500) { _fetchesFailed[cache + "|" + url] = true; return null; }
            if (!answer.IsSuccessStatusCode || answer.Content.Headers.ContentLength > most) return null;
            using var body = await answer.Content.ReadAsStreamAsync(quiet.Token); using var bytes = new MemoryStream();
            var part = new byte[81920]; int n;
            while ((n = await body.ReadAsync(part, quiet.Token)) > 0) { bytes.Write(part, 0, n); if (bytes.Length > most) return null; }
            Directory.CreateDirectory(cache); string half = file + "." + Environment.ProcessId;
            await File.WriteAllBytesAsync(half, bytes.ToArray()); File.Move(half, file, true);   // (never half a picture)
            return file;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException) { if (OpenSmash.Internet.Passing(error) || error is IOException) _fetchesFailed[cache + "|" + url] = true; return null; }
    });
}
