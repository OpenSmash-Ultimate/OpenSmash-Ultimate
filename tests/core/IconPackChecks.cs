// SPDX-License-Identifier: GPL-3.0-or-later
// (v0.5.5) The fighter icons from one zip (Fighters.cs, OPENSMASH_ICON_PACK): shipped beside the launcher, else the copy kept,
// else the release's asset downloaded once (a release in a folder: OPENSMASH_RELEASE_DIR). No network: nothing here may
// reach GitHub or ssbuarena.com, and the HttpClient handed to Fighters.Icon counts that it is never used.
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;

static class IconPackChecks
{
    static readonly byte[] Png = { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 1, 2, 3 };

    sealed class NoNetwork : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    static byte[] Zip(params (string name, byte[] data)[] files)
    {
        using var m = new MemoryStream();
        using (var z = new ZipArchive(m, ZipArchiveMode.Create, true))
            foreach (var (name, data) in files)
                using (var s = z.CreateEntry(name, CompressionLevel.NoCompression).Open()) s.Write(data);
        return m.ToArray();
    }

    static byte[] Pack(string tag) => Zip(("mario/1.png", Png.Concat(Encoding.ASCII.GetBytes(tag)).ToArray()),
                                          ("jack/1.png", Png), ("CREDITS.txt", Encoding.ASCII.GetBytes("Stock icons by Max_Hamm")));

    /// <summary>a fighter's icon as a launcher gets it: asked, and asked again once `changed` says the pack is read</summary>
    static async Task<byte[]> IconOf(HttpClient http, string fighter, int waitMs = 10000)
    {
        var there = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] b = Fighters.Icon(http, fighter, () => there.TrySetResult(true));
        if (b != null) return b;
        await Task.WhenAny(there.Task, Task.Delay(waitMs));
        return Fighters.Icon(http, fighter);
    }

    static void Release(string dir, byte[] icons, string sha = null, string file = Fighters.PackFile)
    {
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir)) File.Delete(f);
        if (icons != null) File.WriteAllBytes(Path.Combine(dir, Fighters.PackFile), icons);
        string listed = icons == null ? "" : ",\"icons\":{\"file\":\"" + file + "\",\"sha256\":\"" + (sha ?? Releases.Sha256(icons)) + "\"}";
        File.WriteAllText(Path.Combine(dir, Releases.ManifestName),
            "{\"schema\":1,\"version\":\"0.5.5\",\"commit\":\"" + new string('b', 40) + "\",\"channel\":\"stable\",\"launcher\":{}" + listed + "}");
    }

    public static async Task Run(Action<bool, string> check)
    {
        string[] names = { Fighters.PackVariable, "OPENSMASH_SETTINGS_DIR", Fighters.CacheVariable, "OPENSMASH_RELEASE_DIR", "OPENSMASH_FIGHTER_ICONS", "OPENSMASH_TEST_ICON_PACK" };
        var was = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        string root = Path.Combine(Path.GetTempPath(), "os-core-iconpack-" + Guid.NewGuid().ToString("N"));
        string shipped = Path.Combine(root, "install"), release = Path.Combine(root, "release"), settings = Path.Combine(root, "settings");
        string kept = Path.Combine(settings, "fighter-icons", Fighters.PackFile);
        var net = new NoNetwork();
        using var http = new HttpClient(net);
        try
        {
            Directory.CreateDirectory(shipped);
            Environment.SetEnvironmentVariable(Fighters.PackVariable, null);
            Environment.SetEnvironmentVariable(Fighters.CacheVariable, null);
            Environment.SetEnvironmentVariable("OPENSMASH_FIGHTER_ICONS", null);
            Environment.SetEnvironmentVariable("OPENSMASH_SETTINGS_DIR", settings);
            Environment.SetEnvironmentVariable("OPENSMASH_RELEASE_DIR", release);   // (never GitHub)
            Fighters.PackDirsOverride = new[] { shipped };

            // the switch
            check(Fighters.PackOn, "icon pack: on by default");
            Environment.SetEnvironmentVariable(Fighters.PackVariable, "0");
            check(!Fighters.PackOn, "icon pack: OPENSMASH_ICON_PACK=0 is 0.5.4's one PNG per fighter");
            Environment.SetEnvironmentVariable(Fighters.PackVariable, null);

            // what a pack may hold
            var read = Fighters.ReadPack(Zip(("mario/1.png", Png), ("fox/1.png", Encoding.ASCII.GetBytes("<html>")), ("../evil/1.png", Png),
                                             ("Link/1.png", Png), ("mario/2.png", Png), ("CREDITS.txt", Png), ("x/y/1.png", Png)));
            check(read.Count == 1 && read["mario"].SequenceEqual(Png), "icon pack: only <folder>/1.png entries that are PNGs are read");
            check(Fighters.ReadPack(Encoding.ASCII.GetBytes("not a zip")).Count == 0 && Fighters.ReadPack(null).Count == 0, "icon pack: not a zip, no icons");
            check(Fighters.ReadPack(Zip(("mario/1.png", new byte[600 * 1024].Select((_, i) => i < 8 ? Png[i] : (byte)0).ToArray()))).Count == 0,
                  "icon pack: an icon over 512 KiB is not read");

            // 1. shipped beside the launcher: used, nothing downloaded or written
            byte[] ship = Pack("shipped");
            File.WriteAllBytes(Path.Combine(shipped, Fighters.PackFile), ship);
            Release(release, Pack("release"));
            Fighters.ForgetIcons();
            byte[] got = await IconOf(http, "Mario");
            check(got != null && got.SequenceEqual(Png.Concat(Encoding.ASCII.GetBytes("shipped"))) && !File.Exists(kept), "icon pack: the one shipped beside the launcher is read");
            check(Fighters.Icon(http, "Joker")?.SequenceEqual(Png) == true, "icon pack: every fighter from the same read");
            check(Fighters.Icon(http, "Fox") == null && Fighters.Icon(http, "nobody") == null, "icon pack: a fighter not in it is drawn as its initial");

            // 2. none shipped: the release's asset, downloaded once and kept
            File.Delete(Path.Combine(shipped, Fighters.PackFile));
            Fighters.ForgetIcons();
            got = await IconOf(http, "Mario");
            check(got != null && got.SequenceEqual(Png.Concat(Encoding.ASCII.GetBytes("release"))) && File.Exists(kept)
                  && File.ReadAllBytes(kept).SequenceEqual(File.ReadAllBytes(Path.Combine(release, Fighters.PackFile)))
                  && Directory.GetFiles(Path.GetDirectoryName(kept)).Length == 1, "icon pack: the release's asset downloaded and kept (no temporary file left)");
            // 3. the next start: the kept one, the release not asked (gone)
            Release(release, null);
            Fighters.ForgetIcons();
            got = await IconOf(http, "Mario");
            check(got != null && got.SequenceEqual(Png.Concat(Encoding.ASCII.GetBytes("release"))), "icon pack: the kept one is used at the next start");
            // 4. a damaged kept one: removed, downloaded again
            File.WriteAllText(kept, "<html>not a zip</html>");
            Release(release, Pack("again"));
            Fighters.ForgetIcons();
            got = await IconOf(http, "Mario");
            check(got != null && got.SequenceEqual(Png.Concat(Encoding.ASCII.GetBytes("again"))) && Fighters.ReadPack(File.ReadAllBytes(kept)).Count == 2,
                  "icon pack: a damaged kept one is downloaded again");
            // 5. a download that does not match the manifest's SHA-256: not used, not kept
            File.Delete(kept);
            Release(release, Pack("tampered"), new string('0', 64));
            Fighters.ForgetIcons();
            got = await IconOf(http, "Mario", 3000);
            check(got == null && !File.Exists(kept), "icon pack: a wrong SHA-256 is refused: initials, nothing kept");
            // 6. a release without icons (before 0.5.5), or a listed name with a path: initials, no error
            Release(release, null);
            Fighters.ForgetIcons();
            check(await IconOf(http, "Mario", 3000) == null && !File.Exists(kept), "icon pack: no release lists it, the initials");
            Release(release, Pack("x"), null, "../" + Fighters.PackFile);
            Fighters.ForgetIcons();
            check(await IconOf(http, "Mario", 3000) == null, "icon pack: a listed file with a path is not downloaded");
            var parsed = Releases.ParseManifest(File.ReadAllText(Path.Combine(release, Releases.ManifestName)), n => "file:///" + n);
            check(parsed.Icons == null, "manifest: icons with a path are not listed");
            Release(release, Pack("x"));
            parsed = Releases.ParseManifest(File.ReadAllText(Path.Combine(release, Releases.ManifestName)), n => "https://example.invalid/" + n);
            check(parsed.Icons?.File == Fighters.PackFile && parsed.Icons.Url == "https://example.invalid/" + Fighters.PackFile && parsed.Icons.Sha256.Length == 64,
                  "manifest: the icons' zip read");
            // 7. OPENSMASH_FIGHTER_ICONS: the zip from that base instead of the release
            string mirror = Path.Combine(root, "mirror");
            Directory.CreateDirectory(mirror);
            File.WriteAllBytes(Path.Combine(mirror, Fighters.PackFile), Pack("mirror"));
            Environment.SetEnvironmentVariable("OPENSMASH_FIGHTER_ICONS", new Uri(mirror + Path.DirectorySeparatorChar).AbsoluteUri);
            Fighters.ForgetIcons();
            got = await IconOf(http, "Mario");
            check(got != null && got.SequenceEqual(Png.Concat(Encoding.ASCII.GetBytes("mirror"))), "icon pack: OPENSMASH_FIGHTER_ICONS names where it is downloaded from");
            Environment.SetEnvironmentVariable("OPENSMASH_FIGHTER_ICONS", null);
            // 8. OPENSMASH_ICON_CACHE=0: read from the release, nothing written
            File.Delete(kept);
            Environment.SetEnvironmentVariable(Fighters.CacheVariable, "0");
            Fighters.ForgetIcons();
            got = await IconOf(http, "Joker");
            check(got != null && got.SequenceEqual(Png) && !File.Exists(kept) && Fighters.PackCacheFile() == null, "icon pack: OPENSMASH_ICON_CACHE=0 keeps nothing");
            Environment.SetEnvironmentVariable(Fighters.CacheVariable, null);

            check(net.Calls == 0, "icon pack: nothing asked of ssbuarena.com (the launcher's HttpClient never used)");
            // a real release zip when given (tools/release/fighter_icons.py's output): every icon read
            if (was["OPENSMASH_TEST_ICON_PACK"] is { Length: > 0 } real && File.Exists(real))
                check(Fighters.ReadPack(File.ReadAllBytes(real)).Count >= 80, "icon pack: the real release zip (OPENSMASH_TEST_ICON_PACK) is read whole");
        }
        finally
        {
            foreach (var kv in was) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
            Fighters.PackDirsOverride = null;
            Fighters.ForgetIcons();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
