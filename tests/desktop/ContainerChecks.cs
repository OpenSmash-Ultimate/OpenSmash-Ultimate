using OpenSmash.Core;
using OpenSmash.Visuals;

/// <summary>The installer's question about OpenSmash's container on Linux systems that come as an image: ContainerPrompt.cs</summary>
static class ContainerChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}

    public static void Run(Project project)
    {
        var surface=new ClassicSurface();surface.SetProject(project,forceInstaller:true);
        var answers=new List<string>();surface.InputRequested+=answers.Add;
        surface.BeginInstall();
        surface.ReceiveInstallLine("  $ distrobox create --yes --name opensmash");
        Check(!surface.HasPrompt,"the installer's other lines ask nothing");
        surface.ReceiveInstallLine("CONTAINER? distrobox");
        Check(surface.HasPrompt&&answers.Count==0,"the container question is shown and waits");
        surface.Confirm("STOP THE BUILD?","",()=>{});surface.Activate("modal:no");
        Check(surface.HasPrompt&&answers.Count==0,"a message closed over the question brings it back");
        surface.Alert("WORKING","");
        Check(surface.HasPrompt&&answers.Count==0,"an alert waits until the question is answered");
        surface.Activate("modal:yes");
        Check(surface.HasPrompt&&answers.SequenceEqual(new[]{"yes"}),"Yes answers the installer, and the alert is told then");
        surface.Activate("modal:yes");
        Check(!surface.HasPrompt&&answers.Count==1,"closing the alert answers nothing more");
        surface.Confirm("STOP THE BUILD?","",()=>{});surface.Activate("modal:no");
        Check(!surface.HasPrompt,"an answered question does not come back");
        surface.ReceiveInstallLine("CONTAINER? toolbox");surface.Activate("modal:no");
        Check(answers.Last()=="no","NO answers the installer");
        surface.EndInstall(130);
        Check(surface.InstallFailureInfo().Error.Contains("Press Resume"),"after NO the window says how to go on");
        surface.BeginInstall();surface.ReceiveInstallLine("CONTAINER? distrobox");surface.EndInstall(1);
        Check(!surface.HasPrompt,"an installer that ended takes its question along");
        Check(Commands.GuiEnvironment(new Project(project.Root,DesktopPlatform.Linux)).ContainsKey("SSBU_CONTAINER_GUI")
            &&!Commands.GuiEnvironment(new Project(project.Root,DesktopPlatform.MacOS)).ContainsKey("SSBU_CONTAINER_GUI"),"only Linux's installer may ask");
    }
}
