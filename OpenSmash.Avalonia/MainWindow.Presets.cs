using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash;

// Playing Modded with a preset. The game reads mods/mods.json, so its switches are the preset's while the game runs; the player's
// own are kept in config/launch_presets.json (LaunchPresets.Base) and put back as soon as it is over, however it ended. A launcher
// that was closed or died meanwhile does that when it opens the next time (ExternalChanges.cs).
public sealed partial class MainWindow
{
    Task<string?>? _ownModsBack;   // (under way: whoever asks meanwhile waits for the same)
    bool _ownModsTold;

    // Play Modded, before the plugin check (which reads the mods that are on): mods.json switched to the set of the preset in use.
    // Play's own apply follows. False: the game should not start.
    async Task<bool> SwitchPreset()
    {
        string root=RequireProject().Root;
        if(await OwnModsBack() is { } why){TellOwnMods(why);return false;}   // (from the game before)
        var presets=Surface.PresetsReload();
        if(presets.Find(presets.Default) is not { } preset)return true;   // (none in use, or a file this launcher does not read)
        var plan=presets.Plan(preset.Id,Surface.InstalledMods(),LaunchPresets.CodePatchesSetting(root));
        if(plan.Missing.Count>0){Surface.ShowPresetMissing(preset.Id,plan.Missing);return false;}
        // (the player's own set is written before the first switch, so a stop half way does not lose it)
        presets.Played(preset.Id);
        if(!SavePresets(presets,root)){Surface.PresetsReload();return false;}
        if(!plan.Changes)return true;
        string problem="";
        try{await SwitchMods(plan,root);}
        catch(Exception error){problem=FetchError(error.Message);}
        await RefreshMods();
        if(problem.Length>0){Surface.Alert("Could not switch mods",problem);return false;}
        return true;
    }
    async Task SwitchMods(PresetSwitch plan,string root)
    {
        if(plan.TurnOff.Count>0)await ModCommand("switch",[..plan.TurnOff,"off"],refresh:false);
        if(plan.TurnOn.Count>0)await ModCommand("switch",[..plan.TurnOn,"on"],refresh:false);
        if(plan.CodePatches is bool patches)await ModCommand("switch",[LaunchPresets.CodePatchesName,patches?"on":"off"],refresh:false);
        else if(plan.ClearCodePatches)LaunchPresets.ClearCodePatchesSetting(root);
    }

    /// <summary>the player's own mods on again after a preset was played. null: they are, or none was; "": not now, a game still
    /// runs; else why not. They stay kept until it worked.</summary>
    Task<string?> OwnModsBack()=>_ownModsBack is { IsCompleted: false } going?going:_ownModsBack=PutOwnModsBack();
    async Task<string?> PutOwnModsBack()
    {
        if(_project is not { } p||Surface.PresetsReload().Base==null)return null;
        try
        {
            // (one that this launcher did not start, or that outlived it, reads the switches too)
            if(Surface.GameRunning||Surface.RoomGameRunning||await Task.Run(()=>CompleteSave.GameRunning(p.Root)))return "";
            while(Surface.OperationRunning&&!_closed)await Task.Delay(20);
            if(_closed||_project!=p)return "";   // (the next launcher does it)
            await RefreshMods();   // (the game's own menu may have switched some, or some came or went)
            var plan=Surface.PresetsReload().Restore(Surface.InstalledMods(),LaunchPresets.CodePatchesSetting(p.Root));
            await SwitchMods(plan,p.Root);
            if(plan.Changes)await RefreshMods();
            if(_project!=p)return "";
            var presets=Surface.PresetsReload();presets.Restored();   // (as the file has them now: one may have been changed meanwhile)
            if(!presets.Save(p.Root)){Surface.PresetsReload();return UiLocale.Text("The presets could not be written to config/launch_presets.json.");}
            _ownModsTold=Surface.OwnModsStuck=false;Surface.InvalidateVisual();
            return null;
        }
        catch(Exception error)
        {
            string why=FetchError(error.Message);
            Updater.Log(p.Root,"presets: the player's own mods were not put back: "+why);
            Surface.OwnModsStuck=true;Surface.InvalidateVisual();
            return why.Length>0?why:error.GetType().Name;
        }
    }
    /// <summary>the same after a game and when the launcher opens; what goes wrong is told once</summary>
    async Task OwnModsHome()
    {
        if(await OwnModsBack() is not { Length: >0 } why||_ownModsTold||_closed)return;
        _ownModsTold=true;TellOwnMods(why);
    }
    // (beside what is told already, as why the game stopped: after it)
    void TellOwnMods(string why)=>Surface.TellAfter("Could not put your mods back",UiLocale.Text(why==""?"Close the game, then try again.":"The mods you had on before the preset are not back yet. OpenSmash tries again at the next start.")+(why==""?"":"\n\n"+UiLocale.Message(why)));
    bool SavePresets(LaunchPresets presets,string root)
    {
        if(presets.Save(root))return true;
        Surface.Alert("Could not save","The presets could not be written to config/launch_presets.json.");
        return false;
    }

    /// <summary>a mod of the preset that is played, which the game crashed in: out of that preset, and Your mods stays as it is</summary>
    void TakeOutAfterCrash(string id,string mod)
    {
        var presets=Surface.PresetsReload();
        if(presets.Find(id) is not { } preset||!preset.Mods.Remove(mod))return;
        SavePresets(presets,RequireProject().Root);Surface.InvalidateVisual();
    }
}
