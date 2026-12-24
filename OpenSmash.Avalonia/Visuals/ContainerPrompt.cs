// Linux systems that come as an image (Bazzite, Silverblue, SteamOS): the installer's question about OpenSmash's container
// (tools/linux/container.sh writes "CONTAINER? <distrobox or toolbox>" and waits for "yes" or "no"), in an install and in an
// update's rebuild. The installer waits for the answer: another message over the question brings it back when it is closed.
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    Prompt? _containerPrompt;

    /// <summary>true: line was the question, and it is shown</summary>
    public bool AskContainer(string line)
    {
        line=line.Trim();
        if(!line.StartsWith("CONTAINER? ",StringComparison.Ordinal))return false;
        string tool=line[11..]=="toolbox"?"toolbox":"distrobox";
        void Answer(string answer){_containerPrompt=null;InputRequested?.Invoke(answer);}
        _containerPrompt=_modal=new Prompt{Title="MAKE A CONTAINER?",
            Body="This system comes as an image, so OpenSmash does not add packages to it. It is built and runs in a container of its own, made with "+tool+"."
                +"\n\nAbout 500 MB are downloaded first, then the container's packages. In all it takes about 4 GB of disk, besides the game."
                +"\n\nNothing is added to the system itself. To remove it later: "+tool+" rm --force opensmash",
            Yes="YES",No="NO",OnYes=()=>Answer("yes"),
            OnNo=()=>{_errMsg="Nothing was made. Press Resume to be asked about the container again.";Answer("no");}};
        UpdateNativeControls();InvalidateVisual();return true;
    }

    /// <summary>what CANCEL of a message shown over the question does: the question again (null: none is open)</summary>
    Action? ContainerAskedAgain()
    {
        if(_containerPrompt is not { } open)return null;
        return ()=>{if(_containerPrompt==open){_modal=open;UpdateNativeControls();InvalidateVisual();}};
    }

    /// <summary>the installer ended: nothing waits for an answer any more</summary>
    public void ContainerOver()
    {
        if(_containerPrompt!=null&&_modal==_containerPrompt)_modal=null;
        _containerPrompt=null;
    }
}
