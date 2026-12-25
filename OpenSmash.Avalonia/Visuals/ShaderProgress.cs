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

    /// <summary>a card that starts the game, pressed while Play is shut: true, and why is said if the preparation failed</summary>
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
            OpenSmash.Core.ShaderGate.Phase.Failed=>("TRY AGAIN","The shaders could not be prepared. Press to see why."),
            OpenSmash.Core.ShaderGate.Phase.Preparing=>("PREPARING SHADERS","Play opens when they are done."),
            _=>null,   // (being asked, under a second at the start: only grey)
        };
    }

    public void ShowShaderProgress()
    {
        var gate=ShaderGate();
        _shaderUi=gate is {Open:false,Now:OpenSmash.Core.ShaderGate.Phase.Preparing};
        if(_shaderUi)
        {
            _shaderFrac=gate!.Fraction;_shaderDetail="PREPARING SHADERS  ·  Play opens when they are done";
            var (left,args)=gate.Left();_shaderEta=left==""?"":UiLocale.Format(left,args);
        }
        InvalidateVisual();
    }

    public void ShowShaderFailure(ShaderGate gate,Action again,Action anyway)
    {
        string body=UiLocale.Text(gate.Cause);
        if(gate.Why!="")body+="\n\n"+gate.Why;
        bool offered=gate.CanPlayAnyway;
        if(offered)body+="\n\n"+UiLocale.Text("PLAY ANYWAY: missing shaders are made on the loading screens, which take longer then.");
        _modal=new Prompt{Title="The shaders could not be prepared.",Body=body,Yes="TRY AGAIN",Mid=offered?"PLAY ANYWAY":"",No="CLOSE",OnYes=again,OnMid=offered?anyway:null};
        UpdateNativeControls();InvalidateVisual();
    }
}
