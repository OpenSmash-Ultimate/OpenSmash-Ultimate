// SPDX-License-Identifier: GPL-3.0-or-later
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

// Play shut while the shaders are prepared: the cards of the Play page, the strip at the bottom, and what is said when it failed
// (MainWindow.ShaderGate.cs; the Windows launcher's LauncherForm.ShaderGate.cs).
public sealed partial class ClassicSurface
{
    /// <summary>the open project's gate, or null: nothing is waited for</summary>
    public Func<ShaderGate?> ShaderGate {get;set;}=()=>null;

    bool PlayShut=>ShaderGate() is {Open:false};

    bool ShadersFailed=>ShaderGate() is {Open:false,Now:OpenSmash.Core.ShaderGate.Phase.Failed};

    /// <summary>the choices that start OpenSmash's own game (not Ranked's: SSBU Arena is another program)</summary>
    static bool StartsGame(string id)=>id is "play:vanilla" or "play:mods" or "play:vanilla:room" or "play:mods:room" or "hdr:play" or "hdr:skip" or "hdr:room" or "play:room:host" or "play:room:go";

    /// <summary>a Play menu as it is while Play is shut: what starts the game is grey and says why; after a failure it can be pressed, and tells more</summary>
    PlayMenu WhileShut(PlayMenu menu)
    {
        if(!PlayShut||ShutCard() is not { } shut)return PlayShut?menu with{Items=[..menu.Items.Select(i=>StartsGame(i.Id)?i with{On=false}:i)]}:menu;
        return menu with{Items=[..menu.Items.Select(i=>!StartsGame(i.Id)?i:i with{Label=i.Id is "play:vanilla" or "play:mods" or "hdr:play"?shut.Title:i.Label,Help=shut.Line,On=i.On&&ShadersFailed})]};
    }

    /// <summary>a choice that starts the game, pressed while Play is shut: true, and why is said if the preparation failed</summary>
    bool StartShut()
    {
        if(!PlayShut)return false;
        if(ShadersFailed&&!Busy)ActionRequested?.Invoke("shaders:why");
        return true;
    }

    /// <summary>the title and the line of a card that starts the game, while it cannot</summary>
    (string Title,string Line)? ShutCard()
    {
        if(ShaderGate() is not {Open:false} gate)return null;
        return gate.Now switch
        {
            OpenSmash.Core.ShaderGate.Phase.Failed=>("Try again","The shaders could not be prepared. Press to see why."),
            OpenSmash.Core.ShaderGate.Phase.Preparing=>("Preparing shaders",gate.What.StartsWith("Direct3D 11",StringComparison.Ordinal)?"Direct3D 11's shaders take longer than Vulkan's.":SlowDrive(Project!.Root)!=""?"This drive is not NTFS: the shaders take longer on it.":"Play opens when they are done."),
            _=>null,   // (being asked, under a second at the start: only grey)
        };
    }

    (bool? Open,OpenSmash.Core.ShaderGate.Phase? Now) _gateShown;
    /// <summary>said once a second while they are prepared, which takes minutes: the page wakes when it begins, ends or fails (Pace.cs);
    /// a new percent or time is painted once, and where nothing on it changed nothing is</summary>
    public void ShowShaderProgress()
    {
        var gate=ShaderGate();var was=(_gateShown,(int)Math.Round(_shaderFrac*100),_shaderEta);_gateShown=(gate?.Open,gate?.Now);
        _fileAnswers=null;   // (Settings: whether there are shaders left to prepare is looked up again)
        _shaderUi=gate is {Open:false,Now:OpenSmash.Core.ShaderGate.Phase.Preparing};
        if(_shaderUi)
        {
            _shaderFrac=gate!.Fraction;_shaderDetail="Preparing shaders";
            var (left,args)=gate.Left();_shaderEta=left==""?"":UiLocale.Format(left,args);
            if(ActiveShaderProgressId is int jobId)
                ProgressJobs.Step(jobId,gate.What!=""?gate.What:_shaderDetail,_shaderFrac,_shaderEta);
        }
        if(was._gateShown!=_gateShown||FrozenTime!=null)InvalidateVisual();
        else if(SetupBusy)SetupTold();
        else if(was!=(_gateShown,(int)Math.Round(_shaderFrac*100),_shaderEta))base.InvalidateVisual();
    }

    const string ShaderFailure="The shaders could not be prepared.";
    /// <summary>an update begins, and they are prepared again after it: nothing to try again until then</summary>
    public void ShaderFailureOver(){if(_modal?.Title!=ShaderFailure)return;_modal=null;UpdateNativeControls();InvalidateVisual();}
    public void ShowShaderFailure(ShaderGate gate,Action again,Action anyway)
    {
        string body=UiLocale.Text(gate.Cause);
        if(gate.Why!="")body+="\n\n"+gate.Why;
        bool offered=gate.CanPlayAnyway;
        _modal=new Prompt{Title=ShaderFailure,Body=body,Small=offered?"Play anyway: missing shaders are made on the loading screens, which take longer then.":"",Yes="Try again",Mid=offered?"Play anyway":"",No="Close",OnYes=again,OnMid=offered?anyway:null};
        UpdateNativeControls();InvalidateVisual();
    }
}
