using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    /// <summary>the HDR card's state (LauncherForm.HdrStatus)</summary>
    enum HdrPhase { NotInstalled, Installing, Ready, UpdateAvailable, Error, Incomplete }

    /// <summary>HdrStatus(): the phase, the installed and the pinned version, the download the card's button starts
    /// (bytes: the whole package, or the delta package of an update), the progress while installing, the last error</summary>
    sealed record HdrInfo(HdrPhase Phase, string? InstalledVersion, string? PinnedVersion, long DownloadBytes, int Percent, string? Error);

    // ---------------------------------------------------------------------------
    // HDR (HewDraw Remix), the PLAY page's HDR card (0.6.0). HDR changes every fighter, so it runs alone: an ARCropolis
    // workspace of its own (tools/hdr.py set_only, tools/arc_workspace.py; PR #751). HdrPlay makes that workspace the
    // active one and starts the game; every other start (Vanilla, Modded, a private room without HDR, Ranked) puts the
    // workspace from before back first (HdrRestoreNormalWorkspace, StartPlayCore), so nothing of HDR leaks into them.
    // Every mod's switch and every plugin the game is built with stay as they are: no apply and no build to switch.
    // The version is OpenSmash's, not HDR's newest: tools/hdr_pin.json (version, url, size, sha256), so every player
    // online has the same HDR. It is downloaded from HDR's GitHub page (OpenSmash doesn't ship it) and checked against
    // the pin; an update of HDR is offered only when the pin changes with an update of OpenSmash.
    public partial class LauncherForm
    {
        string HdrPinPath => Path.Combine(_repo, "tools", "hdr_pin.json");
        string HdrInstalledPath => Path.Combine(_repo, "dump", "hdr", "installed.json");
        /// <summary>tools/hdr.py's journal while it swaps HDR's folders (hdr.JOURNAL): Cancel waits for it to go; there with no
        /// job running, or installed.json without HDR's folders, HDR is incomplete (the card offers REPAIR)</summary>
        string HdrJournalPath => Path.Combine(_repo, "dump", "hdr", "replace.json");
        string ModsJsonPath => Path.Combine(_repo, "mods", "mods.json");

        /// <summary>this start is an HDR start (HdrPlay, HdrPrivateRoom): StartPlayCore makes HDR's workspace active,
        /// else it puts the one from before back</summary>
        bool _hdrLaunch;
        volatile bool _hdrBusy;
        volatile int _hdrPercent;
        (int From, int To) _hdrPercentSpan = (0, 100);   // (the part of the bar the running step fills)
        string? _hdrError;
        Process? _hdrProcess;
        bool _hdrCancelled;
        HdrInfo? _hdrCached;
        HdrInfo? _hdrJobBase;   // (the state an install / update started from: its versions and size while it runs)
        DateTime _hdrCachedAt;
        (string Version, long Size, string? DeltaFrom, long DeltaSize)? _hdrPin;
        string? _hdrPinSha;

        // ---- status: cheap, called while painting ----

        /// <summary>The HDR card's state. From a cache (files read again at most every 2 s, or after an HDR job): no
        /// process started, no network.</summary>
        HdrInfo HdrStatus()
        {
            if (_hdrBusy) return new HdrInfo(HdrPhase.Installing, _hdrJobBase?.InstalledVersion, HdrPinned()?.Version, _hdrJobBase?.DownloadBytes ?? 0, _hdrPercent, null);
            if (_hdrCached != null && (DateTime.UtcNow - _hdrCachedAt).TotalSeconds < 2) return _hdrCached;
            var pin = HdrPinned();
            string? have = HdrInstalledVersion();
            HdrPhase phase;
            long bytes = 0;
            if (_hdrError != null) phase = HdrPhase.Error;
            else if (File.Exists(HdrJournalPath) || (have == null && File.Exists(HdrInstalledPath))) phase = HdrPhase.Incomplete;
            else if (have == null) phase = HdrPhase.NotInstalled;
            else if (pin != null && !HdrIsPinned(have)) phase = HdrPhase.UpdateAvailable;
            else phase = HdrPhase.Ready;
            if (pin != null && (have == null || !HdrIsPinned(have)))
                bytes = have != null && pin.Value.DeltaFrom != null && HdrSameVersion(have, pin.Value.DeltaFrom) ? pin.Value.DeltaSize : pin.Value.Size;
            _hdrCached = new HdrInfo(phase, have, pin?.Version, bytes, 0, _hdrError);
            _hdrCachedAt = DateTime.UtcNow;
            return _hdrCached;
        }

        void HdrStatusChanged()
        {
            _hdrCached = null;
            if (IsHandleCreated) BeginInvoke(new Action(() =>
            {
                Invalidate();
                if (!IsDisposed && !_hdrBusy && RestToStore && ShadersReady) StoreTheRest();   // (HdrRun stopped it)
            }));
        }

        /// <summary>tools/hdr_pin.json, read once (an update of OpenSmash restarts the launcher)</summary>
        (string Version, long Size, string? DeltaFrom, long DeltaSize)? HdrPinned()
        {
            if (_hdrPin != null) return _hdrPin;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(HdrPinPath));
                var root = doc.RootElement;
                string version = root.GetProperty("version").GetString() ?? "";
                long size = root.GetProperty("package").GetProperty("size").GetInt64();
                _hdrPinSha = root.GetProperty("package").TryGetProperty("sha256", out var sha) ? sha.GetString() : null;
                string? from = null;
                long deltaSize = 0;
                if (root.TryGetProperty("deltas", out var deltas) && deltas.ValueKind == JsonValueKind.Array)
                    foreach (var d in deltas.EnumerateArray())
                    {   // (the first one: the card shows one size; hdr.py picks the delta matching the install)
                        from = d.TryGetProperty("from", out var f) ? f.GetString() : null;
                        deltaSize = d.TryGetProperty("size", out var s) && s.TryGetInt64(out long n) ? n : 0;
                        break;
                    }
                if (version.Length == 0) return null;
                _hdrPin = (version, size, from, deltaSize);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { }
            return _hdrPin;
        }

        /// <summary>dump/hdr/installed.json's version, with HDR's three mods folders there (tools/hdr.py installed), or null</summary>
        string? HdrInstalledVersion()
        {
            try
            {
                if (!File.Exists(HdrInstalledPath)) return null;
                foreach (var m in new[] { "hdr", "hdr-assets", "hdr-stages" })
                    if (!Directory.Exists(Path.Combine(_repo, "mods", m))) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(HdrInstalledPath));
                return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }

        /// <summary>The version the card shows: HDR's own label (mods/hdr/ui/hdr_version.txt, what the game's title shows:
        /// "v0.50.12-beta") when it is the installed release's number, else installed.json's (the release tag, "v0.50.12").
        /// The release on HDR-Releases is tagged without "-beta" while HDR's build calls itself beta: the card showed the tag
        /// and the game the label (E2E 0.6.0, 13/12).</summary>
        string? HdrShownVersion(string? installed)
        {
            if (installed == null) return null;
            if (_hdrLabelFor == installed && (DateTime.UtcNow - _hdrLabelAt).TotalSeconds < 10) return _hdrLabel;
            string shown = installed;
            try
            {
                string file = Path.Combine(_repo, "mods", "hdr", "ui", "hdr_version.txt");
                if (File.Exists(file))
                {
                    string label = (File.ReadLines(file).FirstOrDefault() ?? "").Trim().TrimStart('\uFEFF');
                    if (label.Length is > 0 and <= 32 && HdrSameVersion(label, installed)) shown = label;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            (_hdrLabelFor, _hdrLabel, _hdrLabelAt) = (installed, shown, DateTime.UtcNow);
            return shown;
        }
        string? _hdrLabelFor, _hdrLabel;
        DateTime _hdrLabelAt;

        /// <summary>The installed HDR is the pinned one (tools/hdr.py check): the same version number and, when the install
        /// kept it (installed.json "pin"), the same package - HDR-PreReleases' v0.50.12 is not HDR-Releases' v0.50.12.</summary>
        bool HdrIsPinned(string have)
        {
            var pin = HdrPinned();
            if (pin == null || !HdrSameVersion(have, pin.Value.Version)) return false;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(HdrInstalledPath));
                if (doc.RootElement.TryGetProperty("pin", out var p) && p.ValueKind == JsonValueKind.String && _hdrPinSha != null)
                    return string.Equals(p.GetString(), _hdrPinSha, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return true;
        }

        /// <summary>as tools/hdr.py version_key: the first four numbers ("v0.50.12-beta" = "v0.50.12"); none: never the same</summary>
        static bool HdrSameVersion(string a, string b)
        {
            static string Key(string v) => string.Join(".", Regex.Matches(v ?? "", @"\d+").Take(4).Select(m => int.Parse(m.Value)));
            string ka = Key(a);
            return ka.Length > 0 && ka == Key(b);
        }

        bool HdrInstalled => HdrInstalledVersion() != null;

        /// <summary>mods.json's "hdr_only": the HDR workspace is the active one (tools/mods.py hdr_mode)</summary>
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

        // ---- install, update, uninstall ----

        /// <summary>HDR installed at the pinned version, or brought to it (its delta package when one applies). Progress:
        /// HdrStatus().Percent; an error: HdrStatus().Phase == Error with the reason. HdrCancel stops it (the download
        /// carries on from where it stopped next time).</summary>
        async Task HdrInstallOrUpdateAsync()
        {
            if (_hdrBusy) return;
            if (_gameProcess != null && !_gameProcess.HasExited) { _hdrError = UiLocale.Text("Close the game first."); HdrStatusChanged(); return; }
            var before = HdrStatus();
            if (before.Phase == HdrPhase.Ready) return;
            if (before.Phase == HdrPhase.Incomplete && File.Exists(HdrJournalPath))
            {   // (a replace that was stopped: tools/hdr.py puts it right - the HDR from before, or the new one finished -
                // with no download; only what is still missing after it is downloaded)
                try { await Task.Run(() => HdrRun(new[] { Path.Combine(_repo, "tools", "hdr.py"), "status" }, plainExit: true)); }
                catch (Exception ex) { Updater.Log(_repo, "HDR: repair of a stopped replace: " + ex.Message); }
                _hdrCached = null;
                before = HdrStatus();
                if (before.Phase == HdrPhase.Ready) { HdrStatusChanged(); return; }
            }
            bool update = before.InstalledVersion != null && before.Phase != HdrPhase.Incomplete;
            _hdrError = null;
            _hdrCancelled = false;
            _hdrPercent = 0;
            _hdrJobBase = before;
            _hdrBusy = true;
            HdrStatusChanged();
            try
            {
                // the download (and unpacking) is the bar's first 60%; then HDR's plugins built into the game (its own,
                // and its stage plugins: a few minutes), the rest - so the first GIOCA HDR starts at once
                _hdrPercentSpan = (0, 60);
                await Task.Run(() => HdrRun(new[] { Path.Combine(_repo, "tools", "os_mods.py"), update ? "hdr-update" : "hdr-download" }));
                if (HdrInstalledVersion() == null) throw new InvalidOperationException(UiLocale.Text("HDR isn't there after the install."));
                _modsModded = false;   // (HDR's files changed: the next start with mods applies)
                _hdrPercentSpan = (60, 100);
                _hdrPercent = 60;
                try { await Task.Run(() => HdrRun(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "build" })); }
                catch (Exception ex) when (!_hdrCancelled)
                {   // (HDR is installed: a build that stopped - its probe, say - is asked for again at GIOCA, StartPlayCore's
                    // plugin check, so the card doesn't say the install failed)
                    Updater.Log(_repo, "HDR: the plugin build after the install stopped: " + ex.Message);
                }
            }
            catch (Exception ex)
            {
                if (!_hdrCancelled) _hdrError = ex.Message;
                Updater.Log(_repo, "HDR: " + (update ? "update" : "install") + (_hdrCancelled ? " cancelled" : " failed: " + ex.Message));
            }
            finally
            {
                _hdrBusy = false;
                _hdrProcess = null;
                HdrStatusChanged();
            }
        }

        /// <summary>The running HDR download / install stopped (its partial download is kept, the next try carries on).</summary>
        void HdrCancel()
        {
            if (!_hdrBusy || _hdrCancelled) return;
            _hdrCancelled = true;
            // (while tools/hdr.py swaps HDR's folders - its journal there - it is let finish: a few seconds of renames;
            // stopped there anyway, its next run puts it right, but never half way by our hand)
            _ = Task.Run(async () =>
            {
                for (int i = 0; i < 1200 && File.Exists(HdrJournalPath); i++) await Task.Delay(250);
                try { _hdrProcess?.Kill(entireProcessTree: true); } catch { }
            });
        }

        /// <summary>HDR removed (tools/hdr.py remove): its mods, its stage plugins, its workspace; the standard plugins it
        /// replaced put back. Then an apply, so the plugins' list and ARCropolis' folders are the ones without it.</summary>
        async Task HdrUninstallAsync()
        {
            if (_hdrBusy || Busy) return;
            if (_gameProcess != null && !_gameProcess.HasExited) { _hdrError = UiLocale.Text("Close the game first."); HdrStatusChanged(); return; }
            _hdrJobBase = HdrStatus() with { DownloadBytes = 0 };
            _hdrBusy = true;
            _hdrPercent = 0;
            _hdrError = null;
            HdrStatusChanged();
            try
            {
                await Task.Run(() =>
                {
                    HdrRun(new[] { Path.Combine(_repo, "tools", "hdr.py"), "remove" }, plainExit: true);
                    HdrRun(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "apply" });
                });
                _modsModded = true;
            }
            catch (Exception ex) { _hdrError = ex.Message; }
            finally
            {
                _hdrBusy = false;
                _hdrProcess = null;
                HdrStatusChanged();
            }
        }

        /// <summary>A python tool for HDR, its process kept for HdrCancel; "LOG percent N" lines are the progress.
        /// plainExit: a tool without os_mods.py's RESULT line (hdr.py): its exit code and stderr say.</summary>
        void HdrRun(string[] args, bool plainExit = false)
        {
            StopStoring();   // (as OsMods: it may build and link)
            var sb = new StringBuilder();
            var psi = new ProcessStartInfo
            {
                FileName = _pythonExe,
                WorkingDirectory = _repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("python did not start");
            using var noted = new AtEnd(() => NoteMods(args));   // (LauncherForm.ShaderGate.cs; a cancelled one may have changed some too)
            _hdrProcess = p;
            void Take(string? line)
            {
                if (line == null) return;
                lock (sb) sb.AppendLine(line);
                // "LOG percent N" (hdr-download, hdr-update) or a build line's "... N%, about M min left" (os_mods.py build)
                var pct = Regex.Match(line, @"^LOG percent (\d+)");
                if (!pct.Success) pct = Regex.Match(line, @"^LOG .*?(\d+)%");
                if (pct.Success && int.TryParse(pct.Groups[1].Value, out int n))
                {
                    var (from, to) = _hdrPercentSpan;
                    int at = from + (to - from) * Math.Clamp(n, 0, 100) / 100;
                    if (at > _hdrPercent)   // (never back: the build's steps each count from 0 again)
                    {
                        _hdrPercent = at;
                        if (IsHandleCreated) BeginInvoke(new Action(Invalidate));
                    }
                }
            }
            p.OutputDataReceived += (_, e) => Take(e.Data);
            p.ErrorDataReceived += (_, e) => Take(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.WaitForExit();
            string output;
            lock (sb) output = sb.ToString();
            if (_hdrCancelled) throw new OperationCanceledException();
            if (plainExit)
            {
                if (p.ExitCode != 0)
                {
                    string why = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("error: ")) ?? Tail(output);
                    throw new InvalidOperationException(why.StartsWith("error: ") ? why.Substring(7) : why);
                }
                return;
            }
            ModManagerProcess.ValidateResult(p.ExitCode, output);
        }

        // ---- the workspace: HDR's, or the one from before ----

        /// <summary>(StartPlayCore, an HDR start) ARCropolis' HDR workspace made the active one (os_mods.py hdr-only on:
        /// an apply only the first time or after HDR's files changed). False: don't start.</summary>
        async Task<bool> HdrEnterAsync()
        {
            if (!HdrInstalled)
            {
                UiLocale.Message("HDR (HewDraw Remix) isn't installed yet: install it from its card first.", "OpenSmash");
                return false;
            }
            try
            {
                SetLoad("PREPARING HDR", -1);
                await Task.Run(() => OsMods(new[] { "hdr-only", "on" }));
                _modsModded = true;   // (an ARCropolis workspace switched: nothing to apply; hdr-only applied when it had to)
                return true;
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("HDR couldn't be prepared: ") + ex.Message, "OpenSmash");
                return false;
            }
            finally { ClearLoad(); }
        }

        /// <summary>(StartPlayCore, every start but HDR's) the workspace from before HDR's made active again. Nothing to do -
        /// the usual case - costs one small file read. False: don't start (HDR's workspace could not be left).</summary>
        async Task<bool> HdrLeaveAsync()
        {
            if (!HdrOnlyNow() && !HdrQueue.Set(_repo) && !HdrLeftovers()) return true;   // (HDR's lobby code still set: taken back too)
            try
            {
                SetLoad("LEAVING HDR", -1);
                await Task.Run(() => OsMods(new[] { "hdr-only", "off" }));
                _modsModded = true;
                return true;
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("HDR's workspace couldn't be left: ") + ex.Message, "OpenSmash");
                return false;
            }
            finally { ClearLoad(); }
        }

        /// <summary>Back to the normal workspace (ARCropolis' from before HDR's, the plugins' list without HDR's). Safe and
        /// fast before any start that isn't HDR's: without HDR's workspace active it only reads mods/mods.json. The starts
        /// through StartPlayCore (Vanilla, Modded, Host / Join) do it themselves; Ranked (SSBU Arena) calls it.</summary>
        void HdrRestoreNormalWorkspace()
        {
            if (_hdrBusy || (!HdrOnlyNow() && !HdrQueue.Set(_repo) && !HdrLeftovers())) return;
            try
            {
                Cursor = Cursors.WaitCursor;
                OsMods(new[] { "hdr-only", "off" });
                _modsModded = true;
            }
            catch (Exception ex) { Updater.Log(_repo, "HDR: the normal workspace not put back: " + ex.Message); }
            finally { Cursor = Cursors.Default; }
        }

        static readonly string[] HdrFolders = { "hdr", "hdr-assets", "hdr-stages", "hdr-motion", ".hdr-shares" };

        /// <summary>(0.6.2) Something of HDR's that a start without HDR must not have, outside HDR mode: the netplay version
        /// HDR set (dump/hdr/protocol.json), HDR switched on among the mods (mods.json "hdr_in_play": an install from
        /// before, or the Mods app's switch), or HDR's folders in the list the game mounts (dump/skyline/mods.txt, an apply
        /// from before 0.6.2). Then "hdr-only off" runs first, which takes them away (tools/hdr.py set_only). Cheap: three
        /// small files.</summary>
        bool HdrLeftovers()
        {
            try
            {
                if (File.Exists(Path.Combine(_repo, "dump", "hdr", "protocol.json"))) return true;
                if (!HdrInstalled) return false;
                if (File.Exists(ModsJsonPath))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(ModsJsonPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("hdr_in_play", out var p)
                        && p.ValueKind == JsonValueKind.True) return true;
                }
                string listed = Path.Combine(_repo, "dump", "skyline", "mods.txt");
                if (File.Exists(listed))
                    foreach (string line in File.ReadLines(listed))
                        if (HdrFolders.Contains(line.Trim().Split('/')[0], StringComparer.OrdinalIgnoreCase)) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return false;
        }

        /// <summary>this HDR start's plugins were checked (and built when they had to be): StartPlayCore's plugin prompt,
        /// with its PLAY ANYWAY, is not shown for it</summary>
        bool _hdrPluginsChecked;

        /// <summary>(0.6.2, StartPlayCore, an HDR start, in HDR mode) HDR's plugins checked before the game starts
        /// (os_mods.py hdr-ready: Smashline 2.0 there, HDR's stage plugins and its own plugin built for this game, the
        /// game linked with them) and, when not, built at once (os_mods.py build: Smashline 2.0 fetched again first) - not
        /// a prompt after PLAY with a PLAY ANYWAY: HDR on plugins from before an update showed every stage crossed out and
        /// went back to the menu (Discord 15/12, E1); on Smashline 1.6 it stopped as "plugin probe failed code 3" (E2).
        /// False: don't start (the build failed: said, with why).</summary>
        async Task<bool> HdrPluginsReadyAsync()
        {
            _hdrPluginsChecked = false;
            string reason;
            try
            {
                SetLoad("CHECKING HDR'S PLUGINS", -1);
                var (known, ready, why) = await Task.Run(() =>
                {
                    int code = RunPython(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "hdr-ready" }, out string output);
                    string line = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
                    if (code != 0 || line.Length == 0) return (false, true, "");
                    using var doc = JsonDocument.Parse(line.Substring("RESULT ".Length));
                    var r = doc.RootElement;
                    bool ok = !(r.TryGetProperty("ready", out var rd) && rd.ValueKind == JsonValueKind.False);
                    string w = r.TryGetProperty("reason", out var rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString() ?? "" : "";
                    return (true, ok, w);
                });
                if (!known) return true;   // (the check itself did not run: StartPlayCore's plugin prompt still asks)
                if (ready) { _hdrPluginsChecked = true; return true; }
                reason = why;
            }
            catch (JsonException) { return true; }
            finally { ClearLoad(); }
            Updater.Log(_repo, "HDR: its plugins aren't ready (" + reason + "): updating them before the start");
            _hdrError = null;
            _hdrCancelled = false;
            _hdrPercent = 0;
            _hdrPercentSpan = (0, 100);
            _hdrJobBase = HdrStatus();
            _hdrBusy = true;
            HdrStatusChanged();
            try
            {
                SetLoad("UPDATING HDR'S PLUGINS", -1);
                await Task.Run(() => HdrRun(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "build" }));
                _hdrPluginsChecked = true;
                return true;
            }
            catch (Exception ex)
            {
                Updater.Log(_repo, "HDR: the plugin update before the start failed: " + ex.Message);
                if (!_hdrCancelled)
                    UiLocale.Message(UiLocale.Text("HDR's plugins couldn't be updated, so HDR wasn't started (it would show every stage crossed out or stop at once).\n\n")
                        + reason + "\n\n" + ex.Message, "OpenSmash");
                return false;
            }
            finally
            {
                ClearLoad();
                _hdrBusy = false;
                _hdrProcess = null;
                HdrStatusChanged();
            }
        }

        string? _hdrQueueLine;
        DateTime _hdrQueueAt;

        /// <summary>The HDR card's Quickplay line ("Quickplay: HDR queue (EU, code hdr2)"): HDR mode plays Quickplay on HDR's
        /// own lobby code, hdr1 NA, hdr2 EU, hdr3 SA (zigzagulouszagger's convention; tools/hdr_queue.py sets it at HDR's
        /// start and puts the lobby from before back at any other start). Files read again at most every 2 s.</summary>
        string HdrQueueLine()
        {
            if (_hdrQueueLine == null || (DateTime.UtcNow - _hdrQueueAt).TotalSeconds >= 2)
            {
                _hdrQueueLine = HdrQueue.CardLine(_repo);
                _hdrQueueAt = DateTime.UtcNow;
            }
            return _hdrQueueLine;
        }

        // ---- play ----

        /// <summary>The HDR card's PLAY: HDR's workspace and the game started (the launch mode remembered for Play stays
        /// as it is). The pinned HDR differing from the installed one: updated first, unless skipUpdate.</summary>
        async void HdrPlay(bool skipUpdate)
        {
            if (Busy || _hdrBusy || !ShadersOpen) return;
            if (!await HdrReadyToStart(skipUpdate)) return;
            string mode = _launchMode;
            _launchMode = "mods";   // (not written to launch_mode.txt)
            _hdrLaunch = true;
            _startingPlay = true;
            Invalidate();
            try { await StartPlayCore(); }
            finally
            {
                _launchMode = mode;
                _hdrLaunch = false;
                _startingPlay = false;
                Invalidate();
            }
        }

        /// <summary>The HDR card's private room: Host / Join by code (LauncherForm.HostJoin.cs) with HDR. Both players need
        /// the same HDR - the pinned one - as the online mod set is HDR's.</summary>
        async void HdrPrivateRoom()
        {
            if (Busy || _hdrBusy || !ShadersOpen) return;
            if (!await HdrReadyToStart(skipUpdate: false)) return;
            await StartHostJoinCore(hdr: true);
        }

        async Task<bool> HdrReadyToStart(bool skipUpdate)
        {
            if (YuzuGameRunning() || (_gameProcess != null && !_gameProcess.HasExited))
            {
                UiLocale.Message("Close the game first.", "OpenSmash");
                return false;
            }
            if (ArenaGameRunningNow()) { UiLocale.Message("Close SSBU Arena's game first.", "OpenSmash"); return false; }
            var st = HdrStatus();
            if (st.Phase is HdrPhase.NotInstalled or HdrPhase.Incomplete || (st.Phase == HdrPhase.Error && st.InstalledVersion == null))
            {
                await HdrInstallOrUpdateAsync();
                if (HdrStatus().Phase != HdrPhase.Ready) return false;
            }
            else if (st.Phase == HdrPhase.UpdateAvailable && !skipUpdate)
            {
                await HdrInstallOrUpdateAsync();
                if (HdrStatus().Phase != HdrPhase.Ready) return false;
            }
            if (_hdrError != null) { _hdrError = null; HdrStatusChanged(); }
            return HdrInstalled;
        }
    }
}
