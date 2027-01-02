using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash;

public sealed partial class MainWindow
{
    // The controller's upper button installs a mod right from the list: asked first. The page keeps what a yes goes on with.
    void AskMarketplaceInstall(string id, string name, string size)
    {
        if (!Regex.IsMatch(id, @"^(?:(?:Sound|Tool|Wip)/)?\d{1,12}$") || !Surface.MarketplaceOpen || Surface.GameRunning) return;
        Surface.Confirm("Install this mod?", size.Length is 0 or > 12 ? name : name + " (" + size + ")",
            () => _ = Surface.MarketplaceScript($"window.__osm&&window.__osm.sure({JsonSerializer.Serialize(id)})"), "Install", main: true);
    }

    async Task MarketplaceMessage(string message, bool sure = false, bool queued = false)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            string Get(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            string type = Get("type"), id = Get("modId"), name = Get("name");
            switch (type)
            {
                case "ready":
                    Surface.MarketplaceLoaded();
                    // (the page starts unseen while the Mods menu is shown, perhaps while Python is still being set up: what the mods
                    // tool can't say yet is no message over a page the player did not open. The mods are read again when setup is done.)
                    try { if (_pythonStop == null) await PushMarketplaceState(); }
                    catch (Exception error) when (Surface.CurrentView != "mods_browser" && error is InvalidOperationException or IOException or JsonException) { OpenSmash.Core.Updater.Log(RequireProject().Root, "mods for Browse mods: " + error.Message); }
                    await TellMarketplaceJobs(); return;
                case "escape": Surface.MarketplaceLeave(); return;
                case "sound": Surface.MarketplaceSound(Get("name")); return;
                case "detail": return;
                case "type": Surface.MarketplaceType(Get("text")); return;
                case "pad": Surface.MarketplacePad(Get("act"), Get("back")); return;
                case "ask_install": AskMarketplaceInstall(id, name, Get("size")); return;
                case "help": Surface.MarketplaceHelp(Get("text")); return;
                case "open_external": OpenExternal(Get("url")); return;
            }
            if (type is not ("install" or "update" or "remove" or "install_component" or "install_plugin")) return;
            string[] arguments;
            string script = "os_mods.py", file = "";
            bool installs = type is "install" or "update";
            if (type is "install" or "update" or "remove")
            {
                if (!Regex.IsMatch(id, @"^(?:(?:Sound|Tool|Wip)/)?\d{1,12}$")) return;
                file = Get("fileId");
                if (file.Length > 0 && !Regex.IsMatch(file, @"^\d{1,12}$")) return;
                string[] old = type == "update" ? Surface.ModFoldersOf(id, Get("oldFile")) : [];
                if (type == "update" && (file.Length == 0 || old.Length == 0))
                {
                    // (it was removed while its update waited, or while the page was being read)
                    if (queued) { Surface.ModBegins(new(id, file, name)); Surface.ModEnds("This mod is no longer installed.", false); }
                    await MarketplaceStatus(id, "error", "This mod is no longer installed.", 0, name); return;
                }
                arguments = type == "update" ? ["update", file, .. old] : type == "remove" ? ["remove-id", id] : file.Length > 0 ? ["install", id, file] : ["install", id];
            }
            else
            {
                string component = Get("component");
                id = type == "install_component" ? "component:" + component : "plugin:" + name;
                string plugin = component == "arcropolis" ? "libarcropolis.nro" : "";
                if (component == "skyline")
                {
                    // The native runtime already supplies Skyline's loader APIs.
                    await MarketplaceStatus(id, "done", "OpenSmash has its own Skyline. There is nothing to install.", 100);
                    await PushMarketplaceState(); return;
                }
                if (type == "install_plugin")
                {
                    if (!Uri.TryCreate(Get("url"), UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return;
                    string repo = string.Join('/', uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(2)).ToLowerInvariant();
                    plugin = repo switch { "hdr-development/smashline" => "libsmashline_plugin.nro", "ultimate-research/nro-hook-plugin" => "libnro_hook.nro", "raytwo/arcropolis" => "libarcropolis.nro", "csharpm7/lib_paramconfig" => "native", _ => "" };
                    if (plugin == "native") { await MarketplaceStatus(id, "done", "OpenSmash has its own ParamConfig. There is nothing to install.", 100); return; }
                }
                if (plugin.Length == 0) { await MarketplaceStatus(id, "error", "OpenSmash does not have this plugin yet.", 0); return; }
                script = "std_plugins.py";
                arguments = ["fetch", "--tree", RequireProject().Root, plugin];
            }
            bool waited = _checkingChanges && !queued && !installs;
            if (waited)
            {   // (the mods are being looked at, a second or two: a mod to be installed waits in the queue, the rest here)
                await MarketplaceStatus(id, "waiting", "Waiting", 0);
                while (_checkingChanges && !Surface.HasPrompt && !_closed) await Task.Delay(100);
            }
            bool elsewhere = _playPreflight || Surface.HasPrompt || Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning;
            if (installs && !queued && !elsewhere && (_checkingChanges || Surface.ModNow != null || Surface.ModQueue.Count > 0)) { await QueueMod(new(id, file, name, message)); return; }
            if (elsewhere || _checkingChanges || Surface.OperationRunning)
            { await MarketplaceStatus(id, "error", "Close the game and wait for the current operation to finish.", 0); return; }
            if (type == "remove" && !sure)
            {   // (asked as on the Mods page. One that waited is no longer waiting: Cancel tells the page nothing)
                if (waited) _ = MarketplaceStatus(id, "gone", "", 0);
                Surface.Confirm("Remove mod?", OpenSmash.Launcher.UiLocale.Format("Remove {0} from your mods?", name), () => _ = MarketplaceMessage(message, true), "Remove");
                return;
            }
            string opLabel = type=="remove"?"Removing mod":OpenSmash.Launcher.UiLocale.Format("Installing {0}",name);
            Surface.SetOperationLabel(opLabel);
            Surface.OperationRunning = true;
            string outcome = ""; bool ok = false, over = false, stopped = false; if (installs) Surface.ModBegins(new(id, file, name, message));
            string jobKind = script == "std_plugins.py" ? "plugins" : "mods";
            string? logPath = _project?.PathIn("build", "logs", jobKind == "plugins" ? "plugin_build.log" : "mods.log");
            var stop = script == "os_mods.py" && type != "remove" ? ModStoppable(name) : default;
            int trackedId = BeginTrackedJob(jobKind, name.Length > 0 ? name : opLabel, logPath, stop.CanBeCanceled ? StopMod : null, opLabel);
            try
            {
                await MarketplaceStatus(id, "downloading", OpenSmash.Launcher.UiLocale.Format(type == "remove" ? "Removing {0}" : "Installing {0}", name), 0);
                string result = await Python(script, arguments, line =>
                {
                    ProgressLine(trackedId, line);
                    if (script == "os_mods.py" && type != "remove") ModProgress(line, name, trackedId);
                    if (!line.StartsWith("LOG ")) return;
                    string text = line[4..].Trim();
                    var percent = Regex.Match(text, @"^percent (\d+)$");
                    int progress = percent.Success ? Math.Clamp(int.Parse(percent.Groups[1].Value), 0, 100) : 92;
                    Dispatcher.UIThread.Post(async () => { if (!over) await MarketplaceStatus(id, progress < 85 ? "downloading" : "installing", percent.Success ? OpenSmash.Launcher.UiLocale.Format("Installing {0}", name) : text, progress); });
                }, stop, logPath: logPath);
                over = true;   // (its last line may come only now: said after "done", the page would show it as going on for ever)
                if (script == "os_mods.py")
                {
                    var response = ModResult(result);   // (ModLists.cs)
                    if(type!="remove"&&response.TryGetProperty("names",out var added))
                        new ModChanges(RequireProject()).Remember(added.EnumerateArray().Select(n=>n.GetString()!));
                }
                (outcome, ok) = ("Installed", true);
                await PushMarketplaceState();
                await MarketplaceStatus(id, "done", OpenSmash.Launcher.UiLocale.Format(type == "remove" ? "{0} removed." : "{0} installed.", name), 100);
            }
            catch (Exception) when (_modStopped && !ok)
            {
                stopped = true;
                (outcome, ok, over) = ("Stopped", false, true); await ClearStoppedMod();
                await MarketplaceStatus(id, "gone", "", 0);
            }
            catch (Exception error)
            {
                over = true; string why = PlainCause(FetchError(error.Message));
                if (type != "remove" && why.StartsWith("HTTP Error")) why = "GameBanana has a problem. Try again in a few minutes.";
                if (!ok) outcome = why;   // (else it is installed, and only the list could not be read)
                await MarketplaceStatus(id, "error", why, 0, name);
            }
            finally { EndTrackedJob(trackedId, ok ? ProgressStatus.Done : stopped ? ProgressStatus.Stopped : ProgressStatus.Failed, ok || stopped ? "" : outcome, recordUnseen: !installs); ModStoppableDone(); if (installs) Surface.ModEnds(outcome, ok); if (!_closingAnyway) Surface.OperationRunning = false; Surface.InvalidateVisual(); LookAtModQueue(NextMod); }
        }
        catch (JsonException) { /* Malformed web messages must not close the launcher. */ }
        catch (Exception error) { Surface.Alert("Mod browser", error.Message); }
    }

    // ---- the mods that wait (Visuals/DownloadsArtwork.cs keeps and shows them) ----
    // One mod is installed at a time: tools/os_mods.py changes one list of mods. The next begins a moment after the one before,
    // so that a mod switched on or off meanwhile gets its turn; while something else has the launcher (a game, a question) the
    // queue is looked at again every other second.
    static readonly TimeSpan NextMod = TimeSpan.FromMilliseconds(100), ModQueuePace = TimeSpan.FromSeconds(2);
    DispatcherTimer? _modQueueLook;
    bool ModQueueWaits => _checkingChanges || _playPreflight || _addingLocalMod || _updateBusy || Surface.HasPrompt || Surface.StartingGame || Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning;

    async Task QueueMod(Visuals.ClassicSurface.ModJob job)
    {
        if (Surface.ModNow is { } now && now.Id == job.Id && now.File == job.File) return;   // (asked for twice)
        if (!Surface.ModQueue.Any(j => j.Id == job.Id && j.File == job.File)) { Surface.ModQueue.Add(job); Surface.InvalidateVisual(); }
        if (_modQueueLook?.IsEnabled != true) LookAtModQueue(ModQueuePace);
        await MarketplaceStatus(job.Id, "waiting", "Waiting", 0);
    }

    void LookAtModQueue(TimeSpan after)
    {
        _modQueueLook?.Stop();
        if (_closed || _closingAnyway || Surface.ModQueue.Count == 0) return;
        if (_modQueueLook == null) { _modQueueLook = new DispatcherTimer(); _modQueueLook.Tick += async (_, _) => await NextFromModQueue(); }
        _modQueueLook.Interval = after; _modQueueLook.Start();
    }

    async Task NextFromModQueue()
    {
        _modQueueLook?.Stop();
        if (_closed || _closingAnyway || Surface.ModQueue.Count == 0) return;
        if (ModQueueWaits) { LookAtModQueue(ModQueuePace); return; }
        var job = Surface.ModQueue[0]; Surface.ModQueue.RemoveAt(0);
        await MarketplaceMessage(job.Message, queued: true);
        if (_modQueueLook?.IsEnabled != true) LookAtModQueue(NextMod);   // (one that could not even begin)
    }

    // The page was opened anew while mods were installed: it says so on their cards.
    async Task TellMarketplaceJobs()
    {
        if (Surface.ModNow is { Id.Length: > 0 } now) await MarketplaceStatus(now.Id, "downloading", UiLocale.Format("Installing {0}", now.Name), 0);
        foreach (var job in Surface.ModQueue.ToArray()) await MarketplaceStatus(job.Id, "waiting", "Waiting", 0);
    }

    static void OpenExternal(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") Commands.OpenPath(uri.AbsoluteUri);
    }

    Task PushMarketplaceState() => RefreshMods();

    /// <summary>what is installed, for the page's badges and buttons: after every change, also one made on the Mods page</summary>
    async Task TellMarketplace(Project p)
    {
        if (!Surface.MarketplaceIsReady) return;
        string folder = p.PathIn("skyline", "plugins");
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.nro").Select(Path.GetFileNameWithoutExtension) : [];
        var plugins = files.Append("libparam_config").Distinct().ToArray();
        var inventory = new { moddingReady = plugins.Contains("libarcropolis"), plugins, mods = Surface.InstalledModFolders, loaders = new { skyline = p.IsBuilt, arcropolis = plugins.Contains("libarcropolis") } };
        await Surface.MarketplaceScript($"window.__osm && (window.__osm.setInstalled({JsonSerializer.Serialize(Surface.InstalledModIds)}, {JsonSerializer.Serialize(Surface.InstalledModFiles)}), window.__osm.setInventory({JsonSerializer.Serialize(inventory)}));");
    }

    Task MarketplaceStatus(string modId, string state, string message, double percent, string detail = "") =>
        Surface.MarketplaceScript($"window.__osm && window.__osm.status({JsonSerializer.Serialize(new { modId, state, message, percent, detail })});");
}
