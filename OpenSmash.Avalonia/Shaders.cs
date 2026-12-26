using System.Text.RegularExpressions;
using Avalonia.Threading;
using OpenSmash.Core;
namespace OpenSmash;
public sealed partial class MainWindow
{
    CancellationTokenSource? _shaderCancel;
    // Linux: the shaders are compiled, but the warm pass after it (tools/shader_aot.py warm_state: DXVK's and the driver's
    // code, which a match's first draws otherwise wait for) was cut short: this launcher closed, or the PC turned off.
    // An install from before warm.state has only warm.done, written when a pass had ended.
    bool WarmPending()
    {
        if(!OperatingSystem.IsLinux())return false;
        var p=RequireProject();string state=p.PathIn("dump","shadercache","warm.state");
        try{return Core.ShaderWarm.Pending(File.Exists(state)?File.ReadAllText(state):null,File.Exists(p.PathIn("dump","shadercache","warm.done")));}
        catch(IOException){return false;}
    }
    bool ShadersDone()=>ShadersCompiled()&&!WarmPending();
    bool ShadersCompiled()
    {
        // macOS draws with Metal, which makes its own cache as it plays: tools/shader_aot.py prepares Direct3D 11 / Vulkan
        // programs (fxc on Windows, vkd3d-shader on Linux) and has nothing to do there (#542).
        if(OperatingSystem.IsMacOS())return true;
        var p=RequireProject();string marker=p.PathIn("dump","shadercache","complete.txt"),header=p.PathIn("runtime","gpu_shader_cache.h");
        if(!File.Exists(marker)||!File.Exists(header))return false;
        string source,text;
        try{source=File.ReadAllText(header);text=File.ReadAllText(marker);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){return false;}   // (just being written: asked while painting, where it would end the launcher)
        var version=Regex.Match(source,@"#define SHADER_CACHE_VERSION (\d+)");
        if(!version.Success||!Regex.IsMatch(text,@"\bversion "+version.Groups[1].Value+@"\b"))return false;
        // An older SPIR-V version's files have other names (#330), so only this version's "spirv g<version>." counts.
        var spv=Regex.Match(source,@"#define SHADER_CACHE_SPV_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
        string want=spv.Success?"\nspirv g"+(int.Parse(version.Groups[1].Value)*100+int.Parse(spv.Groups[1].Value))+".":"\nspirv ";
        string renderer=Surface.GetSetting("renderer");
        // Auto may fall back from Vulkan to Direct3D 11 on Windows: its programs must be this DXBC revision's too (#567),
        // so only an explicit Vulkan, or a system with no Direct3D, asks for the SPIR-V alone.
        if(renderer!="direct3d11"&&File.Exists(p.PathIn("build","ssbu_glslang.dll")))
        {
            if(!text.Contains(want))return false;
            if(renderer=="vulkan"||!OperatingSystem.IsWindows())return true;
        }
        var dxbc=Regex.Match(source,@"#define SHADER_CACHE_DXBC_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
        return !dxbc.Success||Regex.IsMatch(text,@"(?m)^dxbc v"+(int.Parse(version.Groups[1].Value)*100+int.Parse(dxbc.Groups[1].Value))+@"\r?$");
    }
    async Task AskShaders()
    {
        if(_closed||_project?.IsBuilt!=true||ShadersDone()||_shaderCancel!=null)return;
        // As the Windows launcher (LauncherForm.AskShadersIfNeeded): prepared in the background at low priority, not asked -
        // a player who answered "later" played with every shader made at its first draw (menus and first matches stutter).
        // tools/shader_aot.py pauses while the game runs and resumes where it stopped. OPENSMASH_SHADERS_AUTO=0: asked, as before.
        if(Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO")!="0"){_=CompileShaders("low");return;}
        if(Surface.HasPrompt)return;
        string priority=await Surface.ShowShaderPrompt();
        if(priority is "low" or "medium" or "high")_=CompileShaders(priority);
    }
    async Task CompileShaders(string priority)
    {
        if(_shaderCancel!=null||_closed)return;
        if(_project?.IsBuilt!=true){Surface.Alert("Build the game first","Finish installing the game before compiling shaders.");return;}
        var p=RequireProject();using var cancel=new CancellationTokenSource();_shaderCancel=cancel;Surface.ShaderActivity(true);
        try
        {
            int exit=await ProcessRunner.Run(new Command(p.Python,[p.PathIn("tools","shader_aot.py"),"--priority",priority,..(ShadersCompiled()&&WarmPending()?new[]{"--warm-only"}:[])],p.Root),
                line=>Dispatcher.UIThread.Post(()=>
                {
                    if(!_closed&&ReferenceEquals(_shaderCancel,cancel))Surface.ShaderActivity(true,line);
                }),cancel.Token,logPath:p.PathIn("build","logs","shader_window.log"));
            if(exit!=0&&!_closed)Surface.Alert("Shader compile stopped","What finished is kept. Compile again to go on, or see build/logs/shader_window.log.");
        }
        catch(OperationCanceledException){}
        catch(Exception error){if(!_closed)Surface.Alert("Shader compile stopped",error.Message);}
        finally{_shaderCancel=null;Surface.ShaderActivity(false);}
    }

    // Settings > Storage > Rebuild shaders: this install's compiled shaders deleted (ShaderCache.cs, shared with the Windows
    // launcher), then all prepared again.
    void AskRebuildShaders()
    {
        if(_shaderCancel!=null){Surface.Alert("Rebuild shaders","The shaders are still being prepared. Try again when they are done.");return;}
        if(Surface.GameRunning||Surface.RoomGameRunning){Surface.Alert("Close the game","Close the game before rebuilding the shaders.");return;}
        if(Surface.OperationRunning||Surface.IsInstalling||_project?.IsBuilt!=true)return;
        Surface.Confirm("Rebuild the shaders?","The shaders are deleted and compiled again. This takes a while, and the next start is slower.",()=>_=RebuildShaders(),"Rebuild");
    }
    async Task RebuildShaders()
    {
        if(_shaderCancel!=null||Surface.GameRunning||_closed)return;
        var failed=await Task.Run(()=>OpenSmash.Launcher.ShaderCache.Clear(RequireProject().Root));
        if(_closed)return;
        if(failed.Count>0){Surface.Alert("Some shaders could not be deleted",OpenSmash.Launcher.UiLocale.Text("Close the game, then try again.")+"\n\n"+string.Join("\n",failed.Take(8)));return;}
        await CompileShaders("medium");
    }
}
