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
        if(atBoot)await AtOpening();
        else if(!_openingHolds||force)await LookAtMods(false,force);   // (held: the opening looks itself, a moment later)
    }

    // At every opening GitHub is asked for an update before anything else begins or asks: the shaders, the mods' questions, a test
    // version's message, a Play that was pressed. A release copy's update then begins by itself (CheckUpdates). Before, the question came
    // after all of them, and one message on screen (the shaders could not be prepared) left it out for that opening. A GitHub that takes
    // its time holds them no longer than OpeningPatience: they go on, and the update begins when its answer is there.
    internal static TimeSpan OpeningPatience=TimeSpan.FromSeconds(8);
    bool _openingHolds;   // (what begins or asks by itself waits)
    bool _updateBegins;   // (GitHub named one, and it is on its way in)
    int _openings;        // (another folder was opened meanwhile: the last one counts)
    int OpeningBegins()
    {
        _openingHolds=true;
        try{_updateFirst=_project is {IsBuilt:true}&&UpdateMayBeRequired();}catch(Exception error) when(error is IOException or UnauthorizedAccessException){_updateFirst=true;}   // (the check says what is wrong)
        return ++_openings;
    }
    async Task AtOpening()
    {
        int opening=OpeningBegins();bool first=_updateFirst;var check=Task.CompletedTask;
        try
        {
            if(_closed||_project is not {IsBuilt:true}||Surface.IsInstaller){_openingHolds=false;await QueuedPlay();return;}
            await Task.Delay(850);   // (the first page comes in)
            if(_closed||opening!=_openings)return;
            if(first)
            {
                check=UpdateAtOpening();await Task.WhenAny(check,Task.Delay(OpeningPatience));
                if(_updateBegins)await check;
                if(_closed||opening!=_openings)return;
                if(check.IsCompleted)_updateFirst=false;
            }
            _openingHolds=false;
            await LookAtMods(true);
            // (the shaders are not asked about here: MainWindow.ShaderGate.cs does it by itself, once a second)
            if(!first&&!_closed&&opening==_openings)check=UpdateAtOpening();
            await check;
        }
        finally{if(opening==_openings)_openingHolds=_updateFirst=false;}
        if(_questionWaits&&!_closed&&opening==_openings)await LookAtMods(false);   // (no update came, or something is left to build after it)
    }
    async Task UpdateAtOpening()
    {
        try
        {
            while(_updateBusy&&!Surface.OperationRunning&&!_closed)await Task.Delay(50);   // (one is out for the folder of before, or the player asked: this one still has to begin the update)
            await CheckUpdates(atBoot:true);
            // (an update that was stopped halfway goes on by itself: a GitHub that was too slow, or gone for a moment, is asked once more
            // before the player is, and its game built from what is here: a newer release may be out, and would be built instead)
            if(_updateUnknown&&!_closed&&_project is {} p&&UpdateMayBeRequired()&&await LeftUnbuilt(p,await LocalSourceCommit())){_askedBefore=true;try{await CheckUpdates(atBoot:true);}finally{_askedBefore=false;}}
            // (the new launcher is here, and what belongs to it could not be asked for: nothing on screen said so. _sayUpdated: it was updated, and only the look after it failed)
            if(AfterSwap&&_updateStatus=="error"&&_sayUpdated==null&&!_closed&&!Surface.HasPrompt&&!Surface.StartingGame&&!Surface.GameRunning)Surface.Alert("Update did not finish","GitHub did not answer, so this update may not be complete. You can play now. Open OpenSmash again later: it goes on by itself.");
        }
        catch(Exception error){if(!_closed)Surface.Alert("Startup check",error.Message);}
    }
    async Task LookAtMods(bool atBoot,bool force=false)
    {
        bool can=!(_closed||_checkingChanges||_playPreflight||_addingLocalMod||_project==null||!_project.IsBuilt||Surface.IsInstaller||Surface.HasPrompt||Surface.OperationRunning||Surface.GameRunning);
        if(!can&&!atBoot)return;
        if(can)
        {
            _checkingChanges=true;
            try{await Look();}
            catch(Exception error){if(!_closed)Surface.Alert("Could not check mods",error.Message);}
            finally{_checkingChanges=false;}
        }
        await QueuedPlay();
        async Task Look()
        {
            if(atBoot)
            {
                if(TryResumePendingLauncherBuild())return;
                await EnsureToolsPython();
            }
            if(_closed||Surface.IsInstaller||Surface.HasPrompt)return;
            await OwnModsHome();   // (after a preset was played by a launcher that is gone, or a game that outlived it: MainWindow.Presets.cs)
            if(_closed||Surface.HasPrompt)return;
            await PrepareExternalChanges(forPlay:false,force);
        }
    }
    async Task QueuedPlay()
    {
        string queued=_playQueued;_playQueued="";
        if(queued!=""&&!_closed&&!Surface.HasPrompt)await Action(queued);
        if(!_playPreflight&&!Surface.GameRunning&&!_arenaStarting)Surface.StartingGame=false;
    }
    async Task<bool> PrepareExternalChanges(bool forPlay,bool force=false)
    {
        if(forPlay&&!await FinishPendingGameUpdate())return false;
        bool hdr=forPlay&&Surface.HdrLaunch;   // (HDR runs alone: the player's own mods, new or waiting for a build, are not in it)
        if(forPlay&&!await HdrBeforePlay())return false;   // (MainWindow.Hdr.cs)
        if(hdr&&_hdrPluginsChecked)return true;
        var changes=new ModChanges(RequireProject());
        // (a download put in the mods folder as it is: unpacked now, so that it is in the list too. tools/mods.py take_in)
        if(!hdr&&changes.DownloadsInside()&&File.Exists(RequireProject().PathIn("dump","skyline","live_plugins.txt")))await InTheOpen(()=>ModCommand("apply"));
        if(_closed)return false;
        long mutationVersion=_modMutationVersion;   // (after the unpacking, which counts as a change itself)
        // Snapshot BEFORE Python status: its Tree.load can register newly found folders.
        string[] added=hdr?[]:changes.Scan();
        await RefreshMods();
        if(_closed)return false;
        if(!forPlay&&(_addingLocalMod||Surface.OperationRunning||mutationVersion!=_modMutationVersion))return false;
        if(!forPlay&&!force&&Surface.HasPrompt)return false;   // (one was opened while the mods were read: this one comes with the next visit, not over it)
        if(added.Length>0)
        {
            // (plugins that run live need no build: a mod put in the folder is on, and Play is all there is to press)
            string choice=Surface.LivePlugins?"enable":await Surface.ShowNewMods(added);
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
            try{await InTheOpen(()=>action=="build"?BuildGameOrPlugins():ModCommand(action));}
            catch(InvalidOperationException error) when(forPlay&&action=="build")
            {   // (the plugins are for mods: the game starts without them, and who reads why they failed has to know)
                throw new InvalidOperationException(error.Message+"\n"+(Surface.PluginMustUpdate&&!vanilla&&!hdr?"You can still play without mods. Choose Vanilla.":"You can still play. Press Play, then Play anyway."));
            }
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
