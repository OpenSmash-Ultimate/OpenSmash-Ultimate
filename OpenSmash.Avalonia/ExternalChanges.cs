using Avalonia.Platform.Storage;
using OpenSmash.Core;

namespace OpenSmash;
public sealed partial class MainWindow
{
    bool _opened,_closed,_checkingChanges,_playPreflight;
    string _playQueued="";   // (the start that was pressed meanwhile)
    string _dismissedPluginState="";
    bool _addingLocalMod;
    long _modMutationVersion;
    bool _updateFirst,_questionWaits;   // (at the start: a question about a build waits for GitHub's answer, and there is one)
    async Task CheckExternalChanges(bool atBoot=false,bool force=false)
    {
        if(_closed||_checkingChanges||_playPreflight||_addingLocalMod||_project==null||!_project.IsBuilt||Surface.IsInstaller||Surface.HasPrompt||Surface.OperationRunning||Surface.GameRunning)return;
        _checkingChanges=true;
        try
        {
            if(atBoot)
            {
                await Task.Delay(850);
                if(TryResumePendingLauncherBuild())return;
                await EnsureToolsPython();
            }
            if(_closed||Surface.IsInstaller||Surface.HasPrompt)return;
            await OwnModsHome();   // (after a preset was played by a launcher that is gone, or a game that outlived it: MainWindow.Presets.cs)
            if(_closed||Surface.HasPrompt)return;
            if(atBoot)_updateFirst=UpdateMayBeRequired();
            await PrepareExternalChanges(forPlay:false,force);
        }
        catch(Exception error){if(!_closed)Surface.Alert("Could not check mods",error.Message);}
        finally{_checkingChanges=false;}
        string queued=_playQueued;_playQueued="";
        if(queued!=""&&!_closed&&!Surface.HasPrompt)await Action(queued);
        if(!_playPreflight&&!Surface.GameRunning&&!_arenaStarting)Surface.StartingGame=false;
        if(atBoot&&!_closed&&!Surface.IsInstaller&&!Surface.HasPrompt)
        {
            // (the shaders are not asked about here: MainWindow.ShaderGate.cs does it by itself, once a second)
            try
            {
                try{await CheckUpdates(atBoot:true);}finally{_updateFirst=false;}
                if(_questionWaits&&!_closed)await CheckExternalChanges();   // (no update came, or something is left to build after it)
            }
            catch(Exception error){if(!_closed)Surface.Alert("Startup check",error.Message);}
        }
        else if(atBoot)_updateFirst=false;
    }
    async Task<bool> PrepareExternalChanges(bool forPlay,bool force=false)
    {
        if(forPlay&&!await FinishPendingGameUpdate())return false;
        bool hdr=forPlay&&Surface.HdrLaunch;   // (HDR runs alone: the player's own mods, new or waiting for a build, are not in it)
        if(forPlay&&!await HdrBeforePlay())return false;   // (MainWindow.Hdr.cs)
        if(hdr&&_hdrPluginsChecked)return true;
        long mutationVersion=_modMutationVersion;
        var changes=new ModChanges(RequireProject());
        // Snapshot BEFORE Python status: its Tree.load can register newly found folders.
        string[] added=hdr?[]:changes.Scan();
        await RefreshMods();
        if(_closed)return false;
        if(!forPlay&&(_addingLocalMod||Surface.OperationRunning||mutationVersion!=_modMutationVersion))return false;
        if(!forPlay&&!force&&Surface.HasPrompt)return false;   // (one was opened while the mods were read: this one comes with the next visit, not over it)
        if(added.Length>0)
        {
            string choice=await Surface.ShowNewMods(added);
            if(choice!="enable"||_closed)return false;
            await InTheOpen(()=>ModCommand("enable",added)); // Acknowledge only once the backend succeeds.
        }
        bool vanilla=forPlay&&Surface.LaunchMode=="vanilla";
        if(forPlay&&!vanilla&&!hdr&&!await SwitchPreset())return false;   // (MainWindow.Presets.cs; after the new mods, so a preset turns them off too)
        string buildReason=vanilla?Surface.VanillaBuildReason:Surface.PluginBuildReason;
        bool full=buildReason.Length>0;
        if(!forPlay&&added.Length>0)return true;
        if(vanilla&&!full)return true;
        var waiting=vanilla||hdr?new List<string>():Surface.WaitingPlugins.ToList();
        string why=full?PluginUpdateWhy(waiting,buildReason):PluginRefreshWhy(waiting,Surface.PluginRefreshReason);
        if(why.Length==0){_dismissedPluginState="";return true;}
        string state=PluginPromptState();
        if(!forPlay&&!force&&_dismissedPluginState==state)return true;
        // (an update that begins by itself builds the game too: "Later", answered just before it, was no answer. Play asks as always)
        _questionWaits=_updateFirst&&!forPlay&&!force;if(_questionWaits)return true;
        string action=await Surface.ShowPluginPrompt(!full,why,game:full&&waiting.Count==0&&GameChanged(buildReason),play:forPlay,must:full&&!vanilla&&!hdr&&Surface.PluginMustUpdate);
        if(_closed)return false;
        if(action is "build" or "refresh")
        {
            await InTheOpen(()=>action=="build"?BuildGameOrPlugins():ModCommand(action));
            _dismissedPluginState="";
            return false; // Original launcher returns to Play after a successful rebuild.
        }
        if(action=="cancel")_playQueued="";
        _dismissedPluginState=state;
        return action=="play";
    }
    string PluginPromptState()
    {
        bool full=Surface.PluginBuildReason.Length>0;
        var waiting=Surface.WaitingPlugins.ToList();
        string why=full?PluginUpdateWhy(waiting,Surface.PluginBuildReason):PluginRefreshWhy(waiting,Surface.PluginRefreshReason);
        return RequireProject().Root+"\n"+full+"\n"+Surface.PluginBuildReason+"\n"+Surface.PluginRefreshReason+"\n"+why;
    }
    async Task AddPluginFiles()
    {
        if(Surface.FoldersHere){if(await PickFolder("","Add plugins") is { } one)await ImportPlugins([one]);return;}
        var folders=await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions{Title=OpenSmash.Launcher.UiLocale.Text("Add plugins from a folder"),AllowMultiple=true});
        await ImportPlugins(folders.Select(f=>f.TryGetLocalPath()).OfType<string>());
    }
    async Task ImportPlugins(IEnumerable<string> sources)
    {
        var list=sources.ToList();if(list.Count==0)return;
        var result=await Task.Run(()=>PluginImport.Import(list,RequireProject().PathIn("skyline","plugins")));
        Surface.PluginActivity(false,PluginImport.Summary(result),result.Added.Count==0&&result.Errors.Count>0);
        if(result.Added.Count>0)await CheckExternalChanges(force:true);
    }
}
