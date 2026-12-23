using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The pictures of mods installed from GameBanana: mods.json keeps each one's image address ("image", from the install),
/// but os_mods.py status makes a thumbnail only from a preview file in the mod's folder. These are downloaded once, small
/// (GameBanana's 220-wide copy), into build\work\modthumbs\gb-&lt;file&gt;, and read from there after that.
/// Only images.gamebanana.com over https. OPENSMASH_MOD_ART=0 downloads none (the test harness: only cached ones show).
/// </summary>
internal static partial class ModArt
{
    static readonly HttpClient Http = MakeClient();
    static readonly SemaphoreSlim Gate = new(3);
    static readonly ConcurrentDictionary<string, Task<string?>> Running = new();

    static HttpClient MakeClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenSmash");
        return http;
    }

    static bool Downloads => Environment.GetEnvironmentVariable("OPENSMASH_MOD_ART") != "0";

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex Unsafe();

    /// <summary>The address, when it is a GameBanana picture.</summary>
    static Uri? Address(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("images.gamebanana.com", StringComparison.OrdinalIgnoreCase) ? uri : null;

    /// <summary>Where its picture is kept (it may not be there yet); "" when the address is not GameBanana's.</summary>
    public static string CachePath(string root, string url)
    {
        if (Address(url) is not { } uri) return "";
        string file = Unsafe().Replace(Path.GetFileName(uri.AbsolutePath), "_");
        return file.Length == 0 ? "" : Path.Combine(root, "build", "work", "modthumbs", "gb-" + file);
    }

    /// <summary>The kept picture's path, downloading it first when it is not kept yet; null when there is none.</summary>
    public static Task<string?> GetAsync(string root, string url)
    {
        string path = CachePath(root, url);
        if (path.Length == 0) return Task.FromResult<string?>(null);
        if (File.Exists(path)) return Task.FromResult<string?>(path);
        if (!Downloads) return Task.FromResult<string?>(null);
        return Running.GetOrAdd(path, _ => DownloadAsync(Address(url)!, path));
    }

    static async Task<string?> DownloadAsync(Uri uri, string path)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // (GameBanana keeps 530- and 220-wide copies: "530-90_x.jpg" → "220-90_x.jpg"; the address as given if not)
            string small = uri.AbsoluteUri.Replace("/530-90_", "/220-90_", StringComparison.Ordinal);
            byte[]? bytes = await TryGet(small).ConfigureAwait(false);
            if (bytes == null && small != uri.AbsoluteUri) bytes = await TryGet(uri.AbsoluteUri).ConfigureAwait(false);
            if (bytes == null || bytes.Length == 0) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            await File.WriteAllBytesAsync(temporary, bytes).ConfigureAwait(false);
            File.Move(temporary, path, true);
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("mods: picture " + uri + ": " + e.Message);
            return null;
        }
        finally { Gate.Release(); }
    }

    static async Task<byte[]?> TryGet(string url)
    {
        try
        {
            using var answer = await Http.GetAsync(url).ConfigureAwait(false);
            if (!answer.IsSuccessStatusCode) return null;
            // (a picture, and not a huge one)
            if (answer.Content.Headers.ContentType?.MediaType is not { } type || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            if (answer.Content.Headers.ContentLength is > 4_000_000) return null;
            return await answer.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }
}
