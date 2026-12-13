using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // ---------------------------------------------------------------------------
    // HDR (HewDraw Remix), Settings > Mods > "HDR (HewDraw Remix)": a checkbox, kept in config\hdr.txt (on / off).
    // HDR changes every fighter, so it runs alone: while the box is ticked, PLAY with mods makes ARCropolis' "HDR"
    // workspace (HDR's folders only: tools/hdr.py set_only, tools/arc_workspace.py) the active one, and with the box
    // clear the workspace from before comes back. Every mod's switch and every plugin the game is built with stays as
    // it is, so neither switches an apply or a build. Ticking it while HDR isn't installed downloads HDR's newest
    // prerelease from GitHub and installs it, then makes the HDR workspace (os_mods.py hdr-setup) - there to pick in
    // ARCropolis' own menu as well (ARCropolis > Workspaces).
    public partial class LauncherForm
    {
        string ModsJsonPath => Path.Combine(_repo, "mods", "mods.json");
        string HdrSettingPath => Path.Combine(_repo, "config", "hdr.txt");
        bool HdrInstalled => File.Exists(Path.Combine(_repo, "dump", "hdr", "installed.json")) && Directory.Exists(Path.Combine(_repo, "mods", "hdr"));
        bool _hdrBusy;

        bool HdrSettingOn
        {
            get
            {
                try { return File.Exists(HdrSettingPath) && File.ReadAllText(HdrSettingPath).Trim().Equals("on", StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            }
        }

        void WriteHdrSetting(bool on)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(HdrSettingPath)!);
                File.WriteAllText(HdrSettingPath, on ? "on\n" : "off\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                UiLocale.Message(UiLocale.Text("Could not save the HDR setting: ") + e.Message, "OpenSmash");
            }
        }

        // (the checkbox: WriteSetting("hdr", ...)) On: installed first when it isn't, then its workspace made. What the
        // box shows is what config\hdr.txt says once this ends - off again when the install was cancelled or failed.
        async Task SetHdrSetting(bool on)
        {
            if (_hdrBusy) return;
            _hdrBusy = true;
            try
            {
                if (on)
                {
                    if (!HdrInstalled && !await InstallHdr()) { on = false; return; }
                    SetLoad("MAKING THE HDR WORKSPACE", -1);
                    await Task.Run(() => OsMods(new[] { "hdr-setup" }));
                    _modsModded = true;   // (an apply, if one was due, ran with it)
                }
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("HDR couldn't be set up: ") + ex.Message, "OpenSmash");
                on = on && HdrInstalled;   // (installed but no workspace yet: kept on, made at PLAY)
            }
            finally
            {
                ClearLoad();
                WriteHdrSetting(on);
                _iniValues["hdr"] = on ? "on" : "off";
                _hdrBusy = false;
                Invalidate();
            }
        }

        bool HdrOnlyNow()
        {
            try
            {
                if (!File.Exists(ModsJsonPath)) return false;
                using var doc = JsonDocument.Parse(File.ReadAllText(ModsJsonPath));
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("hdr_only", out var only)
                    && only.ValueKind == JsonValueKind.Object;
            }
            catch { return false; }
        }

        // PLAY: ARCropolis' HDR workspace made the active one (the box ticked, PLAY with mods), or the one from before
        // again (any other start). Before the plugin check, which reads what is on. False: don't start.
        async Task<bool> SwitchHdrMode()
        {
            if (_privatePlay != null) return true;   // (Host / Join starts without mods: nothing switched)
            bool want = _launchMode == "mods" && HdrSettingOn;
            if (want && !HdrInstalled)
            {
                if (!await InstallHdr()) return false;
            }
            if (want == HdrOnlyNow()) return true;
            try
            {
                SetLoad(want ? "PREPARING HDR" : "LEAVING HDR", -1);
                await Task.Run(() => OsMods(new[] { "hdr-only", want ? "on" : "off" }));
                _modsModded = true;   // (an ARCropolis workspace switched: nothing to apply; hdr-only applies when it must)
                return true;
            }
            catch (Exception ex)
            {
                UiLocale.Message(ex.Message, "OpenSmash");
                return false;
            }
            finally { ClearLoad(); }
        }

        // PLAY with HDR: HDR's releases page asked for a newer prerelease (tools/hdr.py check; offline or the page not
        // answering: nothing, the game starts). Yes: its upgrade package over the release before it, or the whole
        // package, then applied (os_mods.py hdr-update).
        async Task OfferHdrUpdate()
        {
            if (_privatePlay != null || _launchMode != "mods" || !HdrSettingOn || !HdrInstalled) return;
            JsonElement? found = null;
            try
            {
                SetLoad("CHECKING FOR HDR UPDATES", -1);
                await Task.Run(() =>
                {
                    RunPython(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "hdr-check" }, out string output);
                    found = OsModsResult(output);
                });
            }
            catch { return; }
            finally { ClearLoad(); }
            if (found is not JsonElement r || !r.TryGetProperty("newer", out var newer) || newer.ValueKind != JsonValueKind.True) return;
            string latest = r.TryGetProperty("latest", out var l) ? l.GetString() ?? "" : "";
            string have = r.TryGetProperty("installed", out var h) ? h.GetString() ?? "" : "";
            long size = r.TryGetProperty("size", out var sz) && sz.TryGetInt64(out long n) ? n : 0;
            bool delta = r.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.True;
            string mb = size > 0 ? $"{size / (1024.0 * 1024.0):0} MB" : "";
            var answer = UiLocale.Message(this,
                UiLocale.Interpolate($"HDR {latest} is out (you have {have}).\n\n") +
                (delta ? UiLocale.Interpolate($"Update now? Only the files that changed are downloaded ({mb}).")
                       : UiLocale.Interpolate($"Update now? The whole package is downloaded ({mb}).")) +
                UiLocale.Text("\n\nNo: play this version for now."),
                "OpenSmash", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (answer != DialogResult.Yes) return;
            try
            {
                SetLoad("UPDATING HDR", 0);
                await Task.Run(() => OsMods(new[] { "hdr-update" }, line =>
                {
                    var pct = Regex.Match(line, @"^LOG percent (\d+)");
                    if (pct.Success) SetLoad("UPDATING HDR", int.Parse(pct.Groups[1].Value) / 100f);
                }));
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("HDR's update didn't go through: ") + ex.Message + UiLocale.Text("\n\nThe version you have starts."), "OpenSmash");
            }
            finally { ClearLoad(); }
        }

        // HDR's newest prerelease from GitHub (HDR-PreReleases' switch-package.zip), downloaded and installed: asked
        // first, it is about 1.5 GB. Whether HDR is installed afterwards.
        async Task<bool> InstallHdr()
        {
            var answer = UiLocale.Message(this,
                UiLocale.Text("HDR (HewDraw Remix) isn't installed yet.\n\n") +
                UiLocale.Text("Download HDR's newest release from its GitHub page and install it now? It is about 1.5 GB.\n\n") +
                UiLocale.Text("With HDR on, PLAY with mods plays HDR alone. Your other mods stay installed and come back when you turn HDR off."),
                "OpenSmash", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return false;
            try
            {
                SetLoad("DOWNLOADING HDR", 0);
                await Task.Run(() => OsMods(new[] { "hdr-download" }, line =>
                {
                    var pct = Regex.Match(line, @"^LOG percent (\d+)");
                    if (pct.Success) SetLoad("DOWNLOADING HDR", int.Parse(pct.Groups[1].Value) / 100f);
                }));
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("HDR couldn't be downloaded: ") + ex.Message, "OpenSmash");
            }
            finally { ClearLoad(); }
            return HdrInstalled;
        }
    }
}
