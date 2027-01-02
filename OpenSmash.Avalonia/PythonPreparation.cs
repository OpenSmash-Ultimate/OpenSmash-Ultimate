using OpenSmash.Core;
namespace OpenSmash;
public sealed partial class MainWindow
{
    Task? _pythonPreparation;
    CancellationTokenSource? _pythonStop;   // (while Python is set up by itself, not as a part of an update: closing the launcher stops it, and the next start goes on)
    Task EnsureToolsPython(bool force=false,bool quiet=false)
    {
        if(_pythonPreparation is {IsCompleted:false})return _pythonPreparation;
        return _pythonPreparation=PrepareToolsPython(force,quiet);
    }
    async Task PrepareToolsPython(bool force,bool quiet)
    {
        var p=RequireProject();if(p.Platform!=DesktopPlatform.Windows)return;
        string script=p.Installer;
        if(!File.Exists(script)||!File.ReadAllText(script).Contains("[switch]$PythonOnly"))return;
        string own=p.PathIn("deps","venv","Scripts","python.exe");
        string selected=File.Exists(p.PathIn("deps","venv",".opensmash-ready"))&&File.Exists(own)
            ? own : p.PathIn("deps","python","python.exe");
        if(!force&&File.Exists(selected))
        {
            // Packages can go missing after the ready marker was written.
            try
            {
                int ready=await ProcessRunner.Run(new Command(selected,["-c","from Cryptodome.Cipher import AES"],p.Root),_=>{},CancellationToken.None);
                if(ready==0)return;
            }
            catch(System.ComponentModel.Win32Exception) { }  // Broken interpreter. Let setup repair it.
        }
        bool ownsBusy=!Surface.OperationRunning&&!quiet;   // (quiet: for a check that runs by itself; the page stays as it is, and a build that is asked for stops it)
        using var stop=new CancellationTokenSource();
        if(ownsBusy||quiet)_pythonStop=stop;
        if(ownsBusy){Surface.SetOperationLabel("Setting up Python");Surface.OperationRunning=true;}
        if(quiet)Surface.PreparingCheck=true;
        try
        {
            int code=await ProcessRunner.Run(new Command("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",script,"-PythonOnly"],p.Root),_=>{},stop.Token,logPath:p.PathIn("build","logs","python_setup.log"));
            if(code!=0)throw new InvalidOperationException("Python setup stopped. See build/logs/python_setup.log; try again when the connection is available.");
        }
        finally{if(_pythonStop==stop)_pythonStop=null;if(quiet)Surface.PreparingCheck=false;if(ownsBusy){Surface.OperationRunning=false;Surface.InvalidateVisual();}}
    }
}
