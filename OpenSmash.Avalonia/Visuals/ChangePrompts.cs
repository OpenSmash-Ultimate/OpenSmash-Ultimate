using OpenSmash.Core;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    bool _pluginPrompt,_pluginPromptMust,_newModsPrompt,_rebuildPrompt,_shaderPrompt,_updatePrompt,_updateDontShow;
    bool _pluginPromptPlays=true;
    string _pluginPromptKind="update",_pluginPromptText="";
    readonly List<string> _newMods=[];
    TaskCompletionSource<string>? _changeChoice;
    public bool HasPrompt => _modal!=null||OtherPrompt;
    bool OtherPrompt => _board!=null||_folders!=null||_sharePrompt||_checkModsPrompt||_pluginPrompt||_newModsPrompt||_rebuildPrompt||_shaderPrompt||_updatePrompt||_presetAsk!="";
    /// <summary>on screen is something that the player answers, or has opened: not a message that only tells, nor the one that the shaders could not be prepared (an update prepares them again)</summary>
    public bool AnswerOwed => OtherPrompt||_modal is {Asks:true} asked&&asked.Title!=ShaderFailure;
    public string PluginBuildReason {get;private set;}="";
    public string VanillaBuildReason {get;private set;}="";
    public bool PluginMustUpdate {get;private set;}
    /// <summary>the game runs plugins from their own files (os_mods status: live): nothing is built for a mod</summary>
    public bool LivePlugins {get;private set;}
    public string PluginRefreshReason {get;private set;}="";
    public string[] WaitingPlugins => _mods.Where(m=>m.Enabled&&m.Code=="waiting").Select(m=>m.Title).Distinct().ToArray();
    public Task<string> ShowNewMods(string[] names)
    {_newMods.Clear();_newMods.AddRange(names);_newModsPrompt=true;return ChangeChoice();}
    /// <param name="game">the game itself changed, no mod's plugin</param>
    /// <param name="play">it holds up a start, which can go on without it</param>
    /// <param name="must">a hook of a plugin that's on isn't in the game yet (os_mods status: must_update): no "Play anyway"</param>
    public Task<string> ShowPluginPrompt(bool refresh,string text,bool game=false,bool play=true,bool must=false)
    {_pluginPromptMust=must&&!refresh;_pluginPromptKind=refresh?"refresh":game?"game":"update";_pluginPromptPlays=play;_pluginPromptText=text;_pluginPrompt=true;return ChangeChoice();}
    public Task<string> ShowRebuildPrompt()
    {_rebuildPrompt=true;return ChangeChoice();}
    public Task<string> ShowShaderPrompt()
    {_shaderPrompt=true;return ChangeChoice();}
    public bool UpdatePromptEnabled=>Project!=null&&!string.Equals(Reading(()=>IniValue(Project.ConfigFile("launcher.ini"),"opensmash","update_prompt"),""),"off",StringComparison.OrdinalIgnoreCase);
    public Task<string> ShowUpdatePrompt()
    {_updateDontShow=false;_updatePrompt=true;return ChangeChoice();}
    Task<string> ChangeChoice()
    {
        _changeChoice=new(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateNativeControls();InvalidateVisual();return _changeChoice.Task;
    }
    TaskCompletionSource<string>? _importChoice;
    public Task<string> ChooseModImport()
    {
        _importChoice=new(TaskCreationOptions.RunContinuationsAsynchronously);
        _modal=new Prompt{Title="Add mod",Body="Add a mod you downloaded, as it is (.zip, .7z or .rar) or unpacked in a folder. A linked folder stays where it is, and what you change in it changes here too.",Yes="Choose file",Also="Choose folder",Mid="Link folder",No="Cancel",OnYes=()=>_importChoice?.TrySetResult("file"),OnAlso=()=>_importChoice?.TrySetResult("copy"),OnMid=()=>_importChoice?.TrySetResult("link"),OnNo=()=>_importChoice?.TrySetResult("cancel")};
        UpdateNativeControls();InvalidateVisual();return _importChoice.Task;
    }
    public void CancelChangePrompt(){_importChoice?.TrySetResult("cancel");FinishChangeChoice("cancel");}
    void FinishChangeChoice(string choice)
    {
        // (what could not be written is asked again next time; the question itself goes, or it would be there for good)
        if(_updatePrompt&&_updateDontShow&&Project!=null)
            try{SetIni(Project.ConfigFile("launcher.ini"),"opensmash","update_prompt","off");}catch(Exception error) when(error is IOException or UnauthorizedAccessException){}
        _pluginPrompt=_newModsPrompt=_rebuildPrompt=_shaderPrompt=_updatePrompt=false;
        var completion=_changeChoice;_changeChoice=null;
        UpdateNativeControls();InvalidateVisual();completion?.TrySetResult(choice);
    }
    bool ActivateChangePrompt(string id)
    {
        if(!_pluginPrompt&&!_newModsPrompt&&!_rebuildPrompt&&!_shaderPrompt&&!_updatePrompt)return false;
        if(id=="close"){ActionRequested?.Invoke(id);return true;}
        if(_pluginPrompt&&id.StartsWith("plugin_prompt:"))
        {if(id=="plugin_prompt:build")FinishChangeChoice(_pluginPromptKind=="refresh"?"refresh":"build");else if(id.EndsWith(":play")&&!_pluginPromptMust)FinishChangeChoice("play");else if(id.EndsWith(":cancel"))FinishChangeChoice("cancel");}
        else if(_newModsPrompt&&id=="newmods:build")FinishChangeChoice("enable");
        else if(_rebuildPrompt&&id.StartsWith("rebuild_prompt:")&&!id.EndsWith(":block"))FinishChangeChoice(id.Split(':')[1]=="update"?"build":id.Split(':')[1]);
        else if(_shaderPrompt&&id.StartsWith("shader_prompt:")&&!id.EndsWith(":block"))FinishChangeChoice(id.Split(':')[1]);
        else if(_updatePrompt&&id=="update_prompt:dont"){_updateDontShow=!_updateDontShow;InvalidateVisual();}
        else if(_updatePrompt&&id.StartsWith("update_prompt:")&&!id.EndsWith(":block"))FinishChangeChoice(id.Split(':')[1]);
        return true;
    }
}
