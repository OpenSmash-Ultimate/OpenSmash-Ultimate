using System.Reflection;
using System.Security.Cryptography;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;

// Settings > Storage's "Save disk space" switch, and Play when the game's own file was moved (MainWindow.GameSource.cs).
static class StorageChecks
{
    // (the window's thread is this one: nothing runs on it by itself in the tests)
    static T Finish<T>(Task<T> task){Finish((Task)task);return task.Result;}
    static void Finish(Task task)
    {
        var deadline=DateTime.UtcNow.AddSeconds(20);
        while(!task.IsCompleted){Dispatcher.UIThread.RunJobs();if(DateTime.UtcNow>deadline)throw new TimeoutException("storage checks: the window did not answer");Thread.Sleep(10);}
        task.GetAwaiter().GetResult();
    }
    static T Call<T>(MainWindow window,string method,params object[] arguments)where T:Task=>(T)typeof(MainWindow).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,arguments)!;

    public static void Run(MainWindow window,Project project,Action<bool,string> check,Action<string> capture)
    {
        var surface=window.Surface;string file=project.PathIn("config","save_disk.txt"),modules=project.PathIn("dump","modules");
        string? before=File.Exists(file)?File.ReadAllText(file):null;
        bool on=DiskSpace.Saving(project.Root);
        surface.Activate("storage:save_disk");
        check(DiskSpace.Saving(project.Root)==!on&&File.ReadAllText(file)==(on?"off\n":"on\n"),"Save disk space's switch writes config/save_disk.txt");
        capture("launcher-settings-storage-"+(on?"off":"on"));
        surface.Activate("storage:save_disk");
        check(DiskSpace.Saving(project.Root)==on,"and turns it back");
        string language=UiLocale.Preference;   // (the row is as high as its text: pictures of the longer languages)
        foreach(string code in new[]{"de","fr","ja"}){UiLocale.Select(code);capture("launcher-settings-storage-"+code);}
        UiLocale.Select(language);

        OwnCopy(window,project,check,capture);
        // a made-up game file: 64 KB before its data, the RomFS header (0x50) at 0x10000 as AES-CTR has it
        bool had=Directory.Exists(modules);
        if(had&&File.Exists(Path.Combine(modules,"romfs.crypt")))return;
        Directory.CreateDirectory(modules);
        string games=Path.Combine(project.Root,"_games");Directory.CreateDirectory(games);
        string old=Path.Combine(games,"old.nsp"),now=Path.Combine(games,"now.nsp"),wrong=Path.Combine(games,"wrong.nsp");
        byte[] key=new byte[16],counter=new byte[8],iv=new byte[16];iv[14]=0x10;
        using var aes=Aes.Create();aes.Key=key;byte[] stream=aes.EncryptEcb(iv,System.Security.Cryptography.PaddingMode.None);
        byte[] data=new byte[0x20000];data[0x10000]=0x50;for(int i=0;i<16;i++)data[0x10000+i]^=stream[i];
        File.WriteAllBytes(now,data);File.WriteAllBytes(wrong,new byte[0x20000]);
        string cfg=Path.Combine(modules,"romfs.cfg"),crypt=Path.Combine(modules,"romfs.crypt");
        string? cfgBefore=File.Exists(cfg)?File.ReadAllText(cfg):null;
        File.WriteAllText(cfg,old+"\n65536\n");
        File.WriteAllText(crypt,old+"\t65536\t131072\t0\t"+Convert.ToHexString(key)+"\t"+Convert.ToHexString(counter)+"\n");
        try
        {
            var ready=Call<Task<bool>>(window,"GameSourceReady",project);
            check(!ready.IsCompleted&&surface.HasPrompt,"a game file that is not where it was is asked for before the game starts");
            capture("launcher-game-file-missing");
            surface.Activate("modal:no");
            check(!Finish(ready),"without it the game does not start");
            // (the shaders' preparation in the background stops with a message just then: the question keeps its place, Play does not wait for good)
            ready=Call<Task<bool>>(window,"GameSourceReady",project);surface.Alert("SHADER COMPILE STOPPED","x");
            check(!ready.IsCompleted&&surface.HasPrompt,"a message that comes meanwhile waits until the question is answered");surface.Activate("modal:no");
            check(!Finish(ready)&&surface.HasPrompt,"and is shown after it");
            surface.Activate("modal:yes");
            ready=Call<Task<bool>>(window,"GameSourceReady",project);string view=surface.CurrentView;int tab=(int)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settingsTab",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;surface.Navigate("play");
            check(!Finish(ready)&&!surface.HasPrompt,"so does another page");
            var clock=surface.FrozenTime;surface.FrozenTime=10;surface.Navigate(view);surface.Activate("tab:"+tab);surface.FrozenTime=clock;   // (its fade-in over, as before)
            int yes=0,no=0;surface.Choose("T","B","YES","NO",()=>yes++,()=>no++,waits:true);surface.Activate("modal:yes");
            check(yes==1&&no==0,"YES is only a yes");
            surface.Choose("T","B","YES","NO",()=>yes++,()=>no++,waits:true);surface.Activate("modal:no");
            check(yes==1&&no==1,"NO is said once");
            check(GameSource.Fits(project.Root,old,wrong)!=""&&GameSource.Fits(project.Root,old,now)=="","another file is not taken, the moved one is");
            GameSource.Relink(project.Root,old,now);
            check(Finish(Call<Task<bool>>(window,"GameSourceReady",project))&&!surface.HasPrompt,"once relinked nothing is asked");
        }
        finally
        {
            foreach(string f in new[]{old,now,wrong,crypt,crypt+".before-relink",cfg+".before-relink"})if(File.Exists(f))File.Delete(f);
            if(cfgBefore!=null)File.WriteAllText(cfg,cfgBefore);else File.Delete(cfg);
            Directory.Delete(games);if(!had)Directory.Delete(modules);
            if(before!=null)File.WriteAllText(file,before);else File.Delete(file);
        }
    }

    // MAKE MY OWN COPY's row, its question, the tool's answer (a made-up tools/own_copy.py), and what is said before and after an install
    static void OwnCopy(MainWindow window,Project project,Action<bool,string> check,Action<string> capture)
    {
        var surface=window.Surface;string modules=project.PathIn("dump","modules"),tool=project.PathIn("tools","own_copy.py"),games=Path.Combine(project.Root,"_update");
        if(Directory.Exists(modules)&&File.Exists(Path.Combine(modules,"romfs.cfg"))||File.Exists(tool))return;
        bool had=Directory.Exists(modules);var hits=(System.Collections.IEnumerable)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        bool Row(){surface.ReadSaveRow();capture("launcher-settings-storage-now");return hits.Cast<object>().Any(h=>h.ToString()!.Contains("storage:own_copy")||h.GetType().GetFields().Any(f=>f.GetValue(h) as string=="storage:own_copy")||h.GetType().GetProperties().Any(f=>f.GetValue(h) as string=="storage:own_copy"));}
        try
        {
            if(OperatingSystem.IsWindows())   // (elsewhere the update's data is copied: the files are named after the set-up only)
            {
            var said=Call<Task<bool>>(window,"KeepSaid",project);
            check(!said.IsCompleted&&surface.HasPrompt,"before an install the player is told to keep the game files");
            capture("launcher-keep-files-before");surface.Activate("modal:no");
            check(!Finish(said),"CANCEL: no install");
            said=Call<Task<bool>>(window,"KeepSaid",project);surface.Activate("modal:yes");
            check(Finish(said)&&Finish(Call<Task<bool>>(window,"KeepSaid",project)),"INSTALL: said once");
            }
            else check(Finish(Call<Task<bool>>(window,"KeepSaid",project)),"nothing to say before the install");
            check(!Row(),"no row for the update's file while nothing reads it");
            var (_,update)=OwnCopyChecks.MakeInstall(project.Root,games,200_000_000);
            check(Row(),"Storage has the update file's row and MAKE MY OWN COPY");
            string language=UiLocale.Preference;
            foreach(string code in new[]{"en","de","fr","ja"}){UiLocale.Select(code);surface.ReadSaveRow();capture("launcher-settings-own-copy-"+code);}
            UiLocale.Select(language);
            surface.SayKeep();check(surface.HasPrompt,"after the install the files are named");capture("launcher-keep-files-after");
            surface.Activate("modal:yes");surface.SayKeep();check(!surface.HasPrompt,"once");
            // the tool: it fails, then it does what tools/update.py own_copy does to the list
            string own=Path.Combine(modules,"romfs_patch.bin"),cfg=Path.Combine(modules,"romfs.cfg");
            string Said()=>(string)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_storageText",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
            File.WriteAllText(tool,"import sys\nprint('own copy 5 %')\nprint('No room.')\nsys.exit(1)\n");
            var copy=Call<Task>(window,"MakeOwnCopy");check(!copy.IsCompleted&&surface.HasPrompt,"asked before the copy");
            capture("launcher-own-copy-ask");surface.Activate("modal:no");Finish(copy);check(GameSource.Update(project.Root)==update,"CANCEL: nothing");
            copy=Call<Task>(window,"MakeOwnCopy");surface.Activate("modal:yes");Finish(copy);
            check(Said().Contains(UiLocale.Text(GameSource.CopyFailed))&&Said().EndsWith("No room.")&&!surface.OperationRunning,"a copy that failed says why, and that nothing changed: "+Said());
            File.WriteAllText(tool,"import time\np,o,u="+string.Join(",",new[]{cfg,own,update}.Select(f=>System.Text.Json.JsonSerializer.Serialize(f)))+"\nopen(o,'w').write('o')\nt=open(p,encoding='utf-8').read().replace(u,o)\nopen(p,'w',encoding='utf-8').write(t)\ntime.sleep(1)\n");   // (the test's folder has a ' in its name)
            copy=Call<Task>(window,"MakeOwnCopy");surface.Activate("modal:yes");
            // (the answer goes on in the window's next turn; the tool above then takes a second)
            for(int i=0;i<200&&!surface.OperationRunning&&!copy.IsCompleted;i++){Avalonia.Threading.Dispatcher.UIThread.RunJobs();Thread.Sleep(5);}
            check(surface.OperationRunning,"no game starts while it is copied");Finish(copy);
            check(Said().Contains(UiLocale.Text(GameSource.CopyDone))&&!surface.OperationRunning,"done is said: "+Said());
            check(!Row(),"and the row goes");
        }
        finally
        {
            foreach(string f in new[]{tool,project.PathIn("dump","keep_said.txt"),Path.Combine(games,"Game.xci"),Path.Combine(games,"Update 13.0.5.nsp")}.Concat(new[]{"romfs.cfg","romfs.crypt","romfs_patch.bin","romfs_inplace_00000001.layers"}.Select(n=>Path.Combine(modules,n))))if(File.Exists(f))File.Delete(f);
            if(Directory.Exists(games))Directory.Delete(games);if(!had&&Directory.Exists(modules))Directory.Delete(modules);
            surface.SetStorageResult("");surface.ReadSaveRow();
        }
    }
}
