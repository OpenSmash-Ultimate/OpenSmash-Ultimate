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
        Finish(Call<Task>(window,"Action","storage:save_disk"));
        check(DiskSpace.Saving(project.Root)==!on&&File.ReadAllText(file)==(on?"off\n":"on\n"),"Save disk space's switch writes config/save_disk.txt");
        capture("launcher-settings-storage-"+(on?"off":"on"));
        Finish(Call<Task>(window,"Action","storage:save_disk"));
        check(DiskSpace.Saving(project.Root)==on,"and turns it back");
        string language=UiLocale.Preference;   // (the row is as high as its text: pictures of the longer languages)
        foreach(string code in new[]{"de","fr","ja"}){UiLocale.Select(code);capture("launcher-settings-storage-"+code);}
        UiLocale.Select(language);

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
            // (the shaders' preparation in the background stops with a message just then: Play waited for an answer for good)
            ready=Call<Task<bool>>(window,"GameSourceReady",project);surface.Alert("SHADER COMPILE STOPPED","x");
            check(!Finish(ready)&&surface.HasPrompt,"a message in the question's place answers it with No, and is itself shown");
            surface.Activate("modal:yes");
            ready=Call<Task<bool>>(window,"GameSourceReady",project);string view=surface.CurrentView;surface.Navigate("home");
            check(!Finish(ready)&&!surface.HasPrompt,"so does another page");
            var clock=surface.FrozenTime;surface.FrozenTime=10;surface.Navigate(view);surface.Activate("tab:6");surface.FrozenTime=clock;   // (its fade-in over, as before)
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
}
