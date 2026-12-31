using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using OpenSmash.Core;

static class BootstrapChecks
{
    // What a first install downloads and what the installer is told, with releases of this test's own server: a pre-release's
    // launcher takes its own release's files, never an older version's (0.6.4-rc.1 fetched v0.6.3's), and nothing without a checksum.
    static async Task FirstInstall(string temporary, Action<bool,string> check)
    {
        string old=new('3',40),rc=new('5',40),rc3=new('6',40),man=Releases.ManifestName,repo=Releases.Repo,none="";
        var published=new Dictionary<string,string>{["0.6.3"]=old,["0.6.4-rc.2"]=rc};bool api=true,web=true;
        var listener=new System.Net.Sockets.TcpListener(IPAddress.Loopback,0);listener.Start();string at="http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;
        string Dl(string v)=>"/"+repo+"/releases/download/v"+v+"/"+man;
        string Rel(string v)=>"{\"tag_name\":\"v"+v+"\",\"prerelease\":"+(v.Contains('-')?"true":"false")+",\"assets\":[{\"name\":\""+man+"\",\"browser_download_url\":\""+at+Dl(v)+"\"},{\"name\":\"opensmash-source.zip\",\"browser_download_url\":\"https://github.com/"+repo+"/releases/download/v"+v+"/opensmash-source.zip\"}]}";
        (int,string,string) Answer(string path)
        {
            if(path.StartsWith("/repos/"))return !api?(403,"","{}"):path.EndsWith("/releases/latest")?(200,"",Rel("0.6.3")):(200,"","["+string.Join(",",published.Keys.Reverse().Select(Rel))+"]");
            if(!web)return(503,"","");
            if(path=="/"+repo+"/releases/latest")return(302,"/"+repo+"/releases/tag/v0.6.3","");
            foreach(var (v,c) in published)if(path==Dl(v))return(200,"","{\"schema\":1,\"version\":\""+v+"\",\"commit\":\""+c+"\""+(v==none?"":",\"source\":{\"file\":\"opensmash-source.zip\",\"sha256\":\""+new string('a',64)+"\"}")+"}");
            return(404,"","");
        }
        _=Task.Run(async()=>
        {
            while(true)
            {
                System.Net.Sockets.TcpClient c;try{c=await listener.AcceptTcpClientAsync();}catch{return;}
                _=Task.Run(()=>
                {
                    using(c)
                    {
                        var s=c.GetStream();var rd=new StreamReader(s);string first=rd.ReadLine()??"";while(!string.IsNullOrEmpty(rd.ReadLine())){}
                        var (code,to,body)=Answer(first.Split(' ').ElementAtOrDefault(1)??"/");
                        s.Write(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 "+code+" X\r\nContent-Length: "+body.Length+"\r\nConnection: close\r\n"+(to!=""?"Location: "+to+"\r\n":"")+"\r\n"+body));s.Flush();
                    }
                });
            }
        });
        async Task<string> Fetch(string v)
        {
            Updater.TestCurrent=SemVer.Parse(v);
            // (the files' address is github.com's: without the API it is made from this test's server, which Of refuses, as it should)
            try{var release=await BootstrapSource.ReleaseToInstall(CancellationToken.None);if(release.Source is {} file)file.Url="https://github.com/"+repo+"/releases/download/"+release.Tag+"/"+file.File;var source=BootstrapSource.Of(release);return source.Sha256==new string('a',64)?source.Revision:"no checksum";}
            catch(Exception e) when(e is InvalidOperationException or InvalidDataException or HttpRequestException){return OpenSmash.MainWindow.DownloadTrouble(e);}
        }
        string dir=Path.Combine(temporary,"first-install");Directory.CreateDirectory(Path.Combine(dir,"tools"));
        async Task<(string,string)> Told(string v,string files,bool first)
        {
            Updater.TestCurrent=SemVer.Parse(v);File.WriteAllText(Path.Combine(dir,"tools","source_version.txt"),files+" 2026-12-23\n");
            var said=await Updater.ForInstallerAsync(dir,first);return(said.GetValueOrDefault("OPENSMASH_RELEASE_TAG",""),said.GetValueOrDefault("OPENSMASH_UPDATE_COMMIT",""));
        }
        int retry=Releases.PageRetryMs;Releases.PageRetryMs=10;
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_API",at);Environment.SetEnvironmentVariable("OPENSMASH_GITHUB_WEB",at);string got;
            check(await Fetch("0.6.3")==old,"first install, 0.6.3: the stable release's files");
            check((got=await Fetch("0.6.4-rc.2"))==rc,"first install, 0.6.4-rc.2: its own files ("+got+")");
            check(await Told("0.6.4-rc.2",rc,true)==("v0.6.4-rc.2",""),"... and its own ready-made runtime");
            check(await Told("0.6.4-rc.2",old,true)==("v0.6.4-rc.2",rc),"rc.2's launcher in a v0.6.3 folder never built: the installer brings the files to rc.2 first");
            check((await Told("0.6.4-rc.2",old,false)).Item2=="","a folder with a built game is never moved by that: its update asks");
            check(await Told("0.6.3",old,true)==("v0.6.3",""),"0.6.3's own folder: its release is named");
            check(await Told("0.6.3",new string('7',40),true)==("",""),"0.6.3 in a folder of other files: no release named");
            // (Linux: what the set-up is told of this launcher's own version, Updater.OwnSourcesAsync)
            async Task<string> Own(string v,string files,string? says=null)
            {
                Updater.TestCurrent=SemVer.Parse(v);File.WriteAllText(Path.Combine(dir,"tools","source_version.txt"),files+" 2026-12-23\n");
                string file=Path.Combine(dir,"tools","release_version.txt");if(says==null)File.Delete(file);else File.WriteAllText(file,says+"\n");
                try{return await Updater.OwnSourcesAsync(dir)??"";}catch(InvalidOperationException e){return e.Message;}
            }
            string november=new('d',40);
            check(await Own("0.6.4-rc.2",november)==rc&&await Own("0.6.4-rc.2",old)==rc,"rc.2's launcher in an older folder: its own files, not the latest stable ones");
            check(await Own("0.6.4-rc.2",rc,"0.6.4")==rc,"in its own folder: they stay");
            check(await Own("0.6.3",november)=="","a final version's launcher: as before");
            check(await Own("0.6.4-rc.9",old)=="","one that is not published: as before");
            published["0.6.4-rc.3"]=rc3;check(await Own("0.6.4-rc.2",rc3,"0.6.4")==""&&await Own("0.6.4-rc.2",rc,"0.6.4")==rc&&await Own("0.6.4-rc.2",november)==rc,"rc.3 out too: its folder is not taken back, rc.2's stays rc.2's");
            // (a folder between this launcher's version and the newest one: it was brought back to rc.2)
            string rc4=new('8',40),next=new('9',40);published["0.6.4-rc.4"]=rc4;check((got=await Own("0.6.4-rc.2",rc3,"0.6.4"))==""&&await Own("0.6.4-rc.2",november)==rc,"rc.4 out as well: a folder at rc.3 is not taken back either ("+got+")");
            published["0.6.4"]=rc3;published["0.6.5"]=next;check(await Own("0.6.4-rc.2",rc3,"0.6.4")==""&&await Own("0.6.4-rc.2",next,"0.6.5")=="","nor one at the final 0.6.4 with 0.6.5 out, nor at 0.6.5");
            api=false;check(await Own("0.6.4-rc.2",rc3,"0.6.4")==""&&await Own("0.6.4-rc.2",november)==rc&&await Own("0.6.4-rc.2",old,"0.6.3")==rc,"the API at its limit: one of the same version stays, an older one gets rc.2's files");api=true;
            foreach(string v in new[]{"0.6.4-rc.3","0.6.4-rc.4","0.6.4","0.6.5"})published.Remove(v);
            api=web=false;check(await Own("0.6.4-rc.2",rc,"0.6.4")=="","GitHub not answering: this version's own folder goes on");
            check((got=await Own("0.6.4-rc.2",november)).Contains("GitHub did not answer"),"an older one is not built as it is ("+got+")");api=web=true;
            Directory.CreateDirectory(Path.Combine(dir,"runtime"));File.WriteAllText(Path.Combine(dir,"tools","os_mods.py"),"");var linux=new Project(dir,DesktopPlatform.Linux);string installer=Path.Combine(dir,"tools","linux","install_linux.py");Directory.CreateDirectory(Path.GetDirectoryName(installer)!);
            await Own("0.6.4-rc.2",november);check(OldInstaller.SourcesFirst(linux,rc)==null,"a folder without the Linux installer: nothing to run");
            bool Goes(DesktopPlatform on)=>OldInstaller.GoesToCommit(new Project(dir,on));
            check(Goes(DesktopPlatform.Linux)&&!Goes(DesktopPlatform.MacOS)&&!Goes(DesktopPlatform.Windows),"no installer there: Linux alone asks for its own version's files");
            File.WriteAllText(installer,"BRANCH = 'main'");check(Goes(DesktopPlatform.Linux)&&!Goes(DesktopPlatform.MacOS),"a Mac's folder older than 0.5.6: as before");
            check(OldInstaller.SourcesFirst(linux,rc) is {Executable:"/bin/bash"} first1&&first1.Arguments[^1]==rc&&first1.Arguments[1].Contains("update_from_zip"),"an installer that cannot be told the commit: the launcher brings the files first");
            check(OldInstaller.SourcesFirst(new Project(dir,DesktopPlatform.Windows),rc)==null&&OldInstaller.SourcesFirst(new Project(dir,DesktopPlatform.MacOS),rc)==null&&OldInstaller.SourcesFirst(linux,november)==null,"only on Linux, and only for another commit");
            File.WriteAllText(installer,"commit = env.get(\"OPENSMASH_UPDATE_COMMIT\")");check(OldInstaller.SourcesFirst(linux,rc)==null,"one that can be told does it itself");check(Goes(DesktopPlatform.MacOS)&&!Goes(DesktopPlatform.Windows)&&OldInstaller.SourcesFirst(new Project(dir,DesktopPlatform.MacOS),november)==null,"a Mac's folder from 0.5.6 on: told, and nothing runs before its installer");
            // (a folder of 0.6.3 never built: its installer can be told, but its container.sh stops before that on SteamOS and Bazzite)
            check(OldInstaller.SourcesFirst(linux,rc,setup:true)!=null&&OldInstaller.SourcesFirst(new Project(dir,DesktopPlatform.MacOS),rc,setup:true)==null&&OldInstaller.SourcesFirst(new Project(dir,DesktopPlatform.Windows),rc,setup:true)==null,"a set-up from before the build kit: the launcher brings the files first, on Linux only");
            async Task<string> Newest(string v){Updater.TestCurrent=SemVer.Parse(v);try{return await Updater.NewestSourcesAsync(dir)??"";}catch(InvalidOperationException e){return e.Message;}}
            check(await Newest("0.6.3")==old&&await Newest("0.0.0")=="","a final version's launcher: the newest release's files; a build of one's own: nothing is said");
            published["0.6.4"]=rc3;check(await Newest("0.6.4")==rc3,"one that is newer than what GitHub calls the latest: its own release's");published.Remove("0.6.4");
            api=web=false;check((await Newest("0.6.3")).Contains("GitHub did not answer"),"GitHub not answering: said, and not built as it is");api=web=true;
            File.WriteAllText(installer,"OPENSMASH_UPDATE_COMMIT --check-kit");check(OldInstaller.SourcesFirst(linux,rc,setup:true)==null,"a set-up with the build kit does it itself");Directory.Delete(Path.GetDirectoryName(installer)!,true);
            none="0.6.4-rc.2";check((got=await Fetch("0.6.4-rc.2")).Contains("does not say how to check"),"a release without a checksum for its files: nothing is downloaded ("+got+")");none="";
            api=false;check(await Told("0.6.4-rc.2",rc,true)==("v0.6.4-rc.2",""),"the API at its limit: rc.2's own runtime all the same");
            web=false;got=await Fetch("0.6.4-rc.2");check(got.Contains("GitHub answered with an error"),"GitHub not answering: a message, nothing older ("+got+")");
            api=web=true;published["0.6.4-rc.3"]=rc3;check(await Fetch("0.6.4-rc.2")==rc,"rc.3 out too: rc.2's launcher installs rc.2");
            published.Remove("0.6.4-rc.2");check(await Fetch("0.6.4-rc.2")==rc3,"rc.2 taken back, rc.3 out: rc.3's files");
            published.Remove("0.6.4-rc.3");check((got=await Fetch("0.6.4-rc.2")).Contains("no longer published"),"rc.2 taken back, nothing newer: a message, not v0.6.3 ("+got+")");
            var me=SemVer.Parse("0.6.4-rc.2");
            check(Updater.TakesOver(me,"0.6.3")&&Updater.TakesOver(me,"")&&!Updater.TakesOver(me,"0.6.4-rc.2")&&!Updater.TakesOver(me,"0.6.4")&&!Updater.TakesOver(SemVer.Parse("0.6.4"),"0.6.3"),"a test version started elsewhere asks to take an older launcher's place, and only then");
            string there=Path.Combine(dir,"OpenSmash.exe"),self=Path.Combine(dir,"download.exe");check(Updater.LauncherVersion(dir)==null,"a folder without a launcher has no version");
            File.WriteAllText(there,"old");File.WriteAllText(self,"new");check(Updater.LauncherVersion(dir)=="","one that says none");
            Updater.PutLauncher(dir,self);check(File.ReadAllText(there)=="new"&&File.ReadAllText(there+".old")=="old"&&!File.Exists(there+".new"),"the folder's launcher replaced, the old one kept beside it");
            if(OperatingSystem.IsWindows())
            {
                using(new FileStream(there,FileMode.Open,FileAccess.Read,FileShare.Read)){bool refused=false;File.WriteAllText(self,"newer");try{Updater.PutLauncher(dir,self);}catch(IOException){refused=true;}check(refused&&File.ReadAllText(there)=="new"&&!File.Exists(there+".new"),"in use: said, and the one of before is still there");}
            }
        }
        finally
        {
            Updater.TestCurrent=null;Releases.PageRetryMs=retry;listener.Stop();
            foreach(string v in new[]{"OPENSMASH_GITHUB_API","OPENSMASH_GITHUB_WEB"})Environment.SetEnvironmentVariable(v,null);
        }
    }

    public static async Task Run(string temporary, Action<bool,string> check)
    {
        await FirstInstall(temporary,check);
        string root=Path.Combine(temporary,"bootstrap-cases");Directory.CreateDirectory(root);
        string launcher=Path.Combine(root,"launcher.exe");File.WriteAllText(launcher,"synthetic launcher");
        byte[] Zip(string prefix="",string? bad=null,bool symlink=false,bool incomplete=false,bool legacy=false)
        {
            using var bytes=new MemoryStream();
            using(var zip=new ZipArchive(bytes,ZipArchiveMode.Create,true))
            {
                string[] files=incomplete?["readme.txt"]:["runtime/fixture.txt","tools/os_mods.py","tools/recomp.py","tools/install_opensmash.ps1","tools/linux/install.sh","tools/mac/install.sh","tests/desktop/NativeWindowChecks.cs","ssbu-recomp/tests/plat_selftest.c"];
                if(legacy)files=files.Select(f=>f.Replace("tools/install_opensmash.ps1","tools/install_windowsmash.ps1").Replace("tools/linux/install.sh","install-windowsmash.sh").Replace("tools/mac/install.sh","Install WindowSmash.command")).ToArray();
                if(legacy)files=files.Concat(["tools/linux/install_linux.py","tools/mac/install_mac.py","opensmash-launcher.sh","OpenSmash Launcher.command","OpenSmash Launcher.desktop"]).ToArray();
                foreach(string file in files)
                {
                    var entry=zip.CreateEntry(prefix+file);using var writer=new StreamWriter(entry.Open());
                    writer.Write(file.EndsWith("install_linux.py")?"import os, sys, shutil, posixpath\nLAUNCHERS = [\"opensmash-launcher.sh\", \"install-windowsmash.sh\"]\ndef sentinel():\n    return 9\ndef desktop_entry(root):\n    return 'old'\ndef sudo_run(cmd, dry):\n    return False\ndef step_launchers(a):\n    return None\ndef tail():\n    return 4\n":file.EndsWith("install_mac.py")?"LAUNCHERS = [\"Install WindowSmash.command\", \"OpenSmash Launcher.command\"]\ndef sentinel():\n    return 9\ndef step_launchers(a, files):\n    return None\ndef tail():\n    return 4\n":"synthetic fixture");
                }
                if(bad!=null){var entry=zip.CreateEntry(bad);if(symlink)entry.ExternalAttributes=unchecked((int)0xa1ff0000);using var writer=new StreamWriter(entry.Open());writer.Write("outside");}
            }
            return bytes.ToArray();
        }
        BootstrapSource Source(byte[] zip)=>new("OpenSmash-Ultimate/OpenSmash-Ultimate",new string('a',40),"https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/download/test/OpenSmash-Source.zip",Convert.ToHexString(SHA256.HashData(zip)));
        var deployment=new LauncherDeployment(launcher,DesktopPlatform.Windows);
        string alongside=Path.Combine(root,"alongside");Directory.CreateDirectory(alongside);
        check(deployment.CopyInto(alongside)==Path.Combine(alongside,"OpenSmash.exe"),"a new install on Windows gets the launcher as OpenSmash.exe, the name its shortcuts and updates use");
        int index=0;
        string Parent()=>Path.Combine(root,"case "+(++index)+" ' & spaces");
        foreach(var (prefix,legacy) in new[]{("",false),("OpenSmash-test/",false),("Legacy-source/",true)})
        {
            byte[] zip=Zip(prefix,legacy:legacy);var handler=new ArchiveHandler(zip);using var http=new HttpClient(handler);
            string parent=Parent();var progress=new List<BootstrapProgress>();
            var result=await new ProjectBootstrap(http).Install(parent,Source(zip),deployment,progress.Add,CancellationToken.None);
            check(result.ProjectFolder==Path.Combine(parent,"OpenSmash")&&Project.IsProject(result.ProjectFolder),"bootstrap accepts "+(prefix==""?"release":"GitHub")+" archive layout into the selected OpenSmash folder");
            check(File.ReadAllText(result.Launcher!)=="synthetic launcher"&&progress.Any(p=>p.Phase=="extract"),"bootstrap copies the launcher and reports real download/extract progress");
            check(File.Exists(Path.Combine(result.ProjectFolder,"tools","linux","install.sh"))&&File.Exists(Path.Combine(result.ProjectFolder,"tools","mac","install.sh")),"downloaded source uses internal setup scripts");
            check(!Directory.Exists(Path.Combine(result.ProjectFolder,"tests"))&&File.Exists(Path.Combine(result.ProjectFolder,"ssbu-recomp","tests","plat_selftest.c")),"the project's own tests stay in the archive, and only they");
            check(File.Exists(Path.Combine(result.ProjectFolder,"install-windowsmash.sh"))==legacy&&File.Exists(Path.Combine(result.ProjectFolder,"Install WindowSmash.command"))==legacy,"legacy downloaded setup wrappers are preserved");
            if(legacy)
            {
                string linux=File.ReadAllText(Path.Combine(result.ProjectFolder,"tools","linux","install_linux.py")),mac=File.ReadAllText(Path.Combine(result.ProjectFolder,"tools","mac","install_mac.py"));
                check(linux.Contains("return 'old'")&&mac.Contains("return 9"),"downloaded installer backends remain unchanged");
                check(new[]{"opensmash-launcher.sh","OpenSmash Launcher.command","OpenSmash Launcher.desktop"}.All(n=>File.ReadAllText(Path.Combine(result.ProjectFolder,n))=="synthetic fixture"),"existing browser entry points are preserved byte for byte");
                check(File.Exists(Path.Combine(result.ProjectFolder,"tools","linux","askpass.sh")),"older archives receive the internal authorization helper");
                ProjectLayout.Normalize(result.ProjectFolder);check(File.ReadAllText(Path.Combine(result.ProjectFolder,"tools","linux","install_linux.py"))==linux,"layout adaptation is idempotent");
            }
            check(!Directory.GetDirectories(parent,".OpenSmash-download-*").Any(),"successful bootstrap cleans only its staging folder");
            var again=await new ProjectBootstrap(http).Install(parent,Source(zip),deployment,_=>{},CancellationToken.None);
            check(again.Existing&&handler.Requests==1,"existing projects are reused without another download");
        }
        async Task Rejected(byte[] zip,string title,bool wrongHash=false,Action<BootstrapProgress>? observe=null,CancellationToken ct=default)
        {
            string parent=Parent();using var http=new HttpClient(new ArchiveHandler(zip));bool rejected=false;
            try{var source=Source(zip);if(wrongHash)source=source with{Sha256=new string('0',64)};await new ProjectBootstrap(http).Install(parent,source,deployment,observe??(_=>{}),ct);}
            catch(Exception error)when(error is IOException or InvalidDataException or OperationCanceledException){rejected=true;}
            check(rejected&&!Directory.Exists(Path.Combine(parent,"OpenSmash"))&&!Directory.GetDirectories(parent,".OpenSmash-download-*").Any(),title);
        }
        await Rejected(Zip(),"checksum failures leave no installed project or partial download",wrongHash:true);
        foreach(string none in new[]{"","abc"})
        {   // (0.6.4: no checksum, no install; not even asked for)
            var handler=new ArchiveHandler(Zip());using var http=new HttpClient(handler);string parent=Parent();bool refused=false;
            try{await new ProjectBootstrap(http).Install(parent,Source(Zip()) with{Sha256=none},deployment,_=>{},CancellationToken.None);}catch(InvalidDataException){refused=true;}
            check(refused&&handler.Requests==0&&!Directory.Exists(Path.Combine(parent,"OpenSmash")),"a download without a whole checksum (\""+none+"\") is not begun");
        }
        await Rejected(Zip(incomplete:true),"incomplete archives do not become installations");
        await Rejected(Zip(bad:"../escape.txt"),"archive traversal cannot write outside staging");
        await Rejected(Zip(bad:"C:\\escape.txt"),"Windows rooted archive paths are rejected on every platform");
        await Rejected(Zip(bad:"linked",symlink:true),"archive symlinks are rejected before installation");
        {
            byte[] zip=Zip();using var http=new HttpClient(new ArchiveHandler(zip,unknownLength:true));var updates=new List<BootstrapProgress>();
            var result=await new ProjectBootstrap(http).Install(Parent(),Source(zip),deployment,updates.Add,CancellationToken.None);
            check(Project.IsProject(result.ProjectFolder)&&updates.Any(p=>p.Phase=="download"&&p.Total==-1),"downloads without Content-Length report bytes and still install correctly");
            updates.Clear();await new ProjectBootstrap(http).Install(Parent(),Source(zip) with{Size=zip.Length},deployment,updates.Add,CancellationToken.None);
            check(updates.First(p=>p.Phase=="download").Total==zip.Length,"and the release's own size says how far they are");
            check(BootstrapSource.Bundled().Size>0,"the launcher knows how large its own download is");
        }
        {
            string parent=Parent();byte[] zip=Zip();using var http=new HttpClient(new ArchiveHandler(zip,status:HttpStatusCode.ServiceUnavailable));bool failed=false;
            try{await new ProjectBootstrap(http).Install(parent,Source(zip),deployment,_=>{},CancellationToken.None);}catch(HttpRequestException){failed=true;}
            check(failed&&!Directory.Exists(Path.Combine(parent,"OpenSmash"))&&!Directory.GetDirectories(parent,".OpenSmash-download-*").Any(),"network failures clean staging and remain retryable");
        }
        {
            string parent=Parent();byte[] zip=Zip();using var http=new HttpClient(new SilentHandler());bool gaveUp=false;var clock=System.Diagnostics.Stopwatch.StartNew();
            try{await new ProjectBootstrap(http){Silence=TimeSpan.FromMilliseconds(200)}.Install(parent,Source(zip),deployment,_=>{},CancellationToken.None);}catch(OperationCanceledException){gaveUp=true;}
            check(gaveUp&&clock.Elapsed.TotalSeconds<20&&!Directory.GetDirectories(parent,".OpenSmash-download-*").Any(),"a connection that says nothing is given up and leaves nothing behind");
        }
        {   // (what a launcher that was ended in the middle left behind)
            string parent=Parent();string Left(string name,bool mark,int hours){string d=Path.Combine(parent,name);Directory.CreateDirectory(d);File.WriteAllText(Path.Combine(d,"source.zip"),"part");if(mark)File.WriteAllText(Path.Combine(d,"in-use"),"");Directory.SetLastWriteTimeUtc(d,DateTime.UtcNow.AddHours(-hours));return d;}
            string ended=Left(".OpenSmash-download-"+Guid.NewGuid().ToString("N"),true,0),older=Left(".OpenSmash-download-"+Guid.NewGuid().ToString("N"),false,30),recent=Left(".OpenSmash-download-"+Guid.NewGuid().ToString("N"),false,1),busy=Left(".OpenSmash-download-"+Guid.NewGuid().ToString("N"),true,30),other=Left(".OpenSmash-download-mine",false,30);
            byte[] zip=Zip();using var http=new HttpClient(new ArchiveHandler(zip));
            using(new FileStream(Path.Combine(busy,"in-use"),FileMode.Open,FileAccess.Write,FileShare.None))await new ProjectBootstrap(http).Install(parent,Source(zip),deployment,_=>{},CancellationToken.None);
            check(!Directory.Exists(ended)&&!Directory.Exists(older),"a download clears away what one that was cut off left behind");
            check(Directory.Exists(recent)&&Directory.Exists(busy)&&Directory.Exists(other),"but not one that may still be going, nor a folder of the player's");
        }
        {
            using var answer=GameFileCheck.Answer("warning: synthetic\n{\n \"problem\": \"\",\n \"summary\": []\n}\nlast words\n");
            check(answer!=null&&answer.RootElement.GetProperty("problem").GetString()==""&&GameFileCheck.Answer("Traceback\nModuleNotFoundError: synthetic")==null,"the file check's answer is found between other lines, and its absence noticed");
        }
        // (the check's Python is the installer's: its own script says which, and one that does not know the question is not started)
        if((OperatingSystem.IsWindows()?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","bin","bash.exe"):"/bin/bash") is var bash&&File.Exists(bash))
            foreach(var platform in new[]{DesktopPlatform.MacOS,DesktopPlatform.Linux})
            {
                string folder=Parent(),script=Path.Combine(folder,"tools",platform==DesktopPlatform.MacOS?"mac":"linux","install.sh");Directory.CreateDirectory(Path.GetDirectoryName(script)!);Directory.CreateDirectory(Path.Combine(folder,"runtime"));File.WriteAllText(Path.Combine(folder,"tools","os_mods.py"),"");
                async Task<string?> Asked(string text){File.WriteAllText(script,text);return await GameFileCheck.InstallersPython(new Project(folder,platform),new(),CancellationToken.None,bash);}
                check(await Asked("[ -n \"$OPENSMASH_FIND_PYTHON\" ] || exit 1\necho downloading\necho PYTHON /own/3.14\n")=="/own/3.14","the file check uses the Python the installer names");
                check(await Asked("# OPENSMASH_FIND_PYTHON\necho PYTHON /half/3.14\nexit 1\n")==null&&await Asked("# OPENSMASH_FIND_PYTHON\necho none\n")==null,"and none when it has none");
                check(await Asked("echo PYTHON /x\necho ran > ran.txt\n")==null&&!File.Exists(Path.Combine(folder,"ran.txt")),"an installer that does not know the question is not started by it");
            }
        if(!OperatingSystem.IsWindows())
        {
            using var stop=new CancellationTokenSource();var clock=System.Diagnostics.Stopwatch.StartNew();bool stopped=false;
            try{await ProcessRunner.Run(new Command("/bin/bash",["-c","(setsid sleep 20 &); echo ready; sleep 20"],root),line=>{if(line=="ready"){clock.Restart();stop.Cancel();}},stop.Token);}catch(OperationCanceledException){stopped=true;}
            check(stopped&&clock.Elapsed.TotalSeconds<12,"a stop does not wait for a helper that left and keeps the output open");
        }
        using(var cancel=new CancellationTokenSource())
            await Rejected(Zip(),"cancelling extraction removes the partial download",observe:p=>{if(p.Phase=="extract")cancel.Cancel();},ct:cancel.Token);
        {
            string parent=Parent(),destination=Path.Combine(parent,"OpenSmash");Directory.CreateDirectory(destination);File.WriteAllText(Path.Combine(destination,"keep.txt"),"keep");
            byte[] zip=Zip();var handler=new ArchiveHandler(zip);using var http=new HttpClient(handler);bool rejected=false;
            try{await new ProjectBootstrap(http).Install(parent,Source(zip),deployment,_=>{},CancellationToken.None);}catch(IOException){rejected=true;}
            check(rejected&&handler.Requests==0&&File.ReadAllText(Path.Combine(destination,"keep.txt"))=="keep","unrelated nonempty destinations remain untouched and are never downloaded over");
        }
        {
            string source=Path.Combine(root,"Original.app","Contents","MacOS","OpenSmash");Directory.CreateDirectory(Path.GetDirectoryName(source)!);File.WriteAllText(source,"mac launcher");File.WriteAllText(Path.Combine(Path.GetDirectoryName(source)!,"library.dylib"),"native library");
            string resources=Path.Combine(root,"Original.app","Contents","Resources");Directory.CreateDirectory(resources);File.WriteAllText(Path.Combine(resources,"notice.txt"),"notice");
            string destination=Parent();Directory.CreateDirectory(destination);string installed=new LauncherDeployment(source,DesktopPlatform.MacOS).CopyInto(destination);
            check(File.Exists(installed)&&File.Exists(Path.Combine(Path.GetDirectoryName(installed)!,"library.dylib"))&&File.Exists(Path.Combine(destination,"OpenSmash.Avalonia.app","Contents","Resources","notice.txt")),"macOS handoff copies the complete app bundle, including native libraries and resources");
            string left=Path.Combine(destination,"OpenSmash.Avalonia.app","Contents","MacOS","left.dll");File.WriteAllText(left,"of an older version");new LauncherDeployment(source,DesktopPlatform.MacOS).CopyInto(destination);
            check(!File.Exists(left)&&File.Exists(installed),"macOS handoff leaves nothing of an app that was there");
        }
    }

    sealed class ArchiveHandler(byte[] archive,bool unknownLength=false,HttpStatusCode status=HttpStatusCode.OK):HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {Requests++;return Task.FromResult(new HttpResponseMessage(status){Content=unknownLength?new StreamContent(new ForwardStream(archive)):new ByteArrayContent(archive)});}
    }
    sealed class SilentHandler:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StreamContent(new SilentStream())});
    }
    sealed class SilentStream:MemoryStream
    {
        public override bool CanSeek=>false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken cancellationToken=default){await Task.Delay(Timeout.Infinite,cancellationToken);return 0;}
    }
    sealed class ForwardStream(byte[] bytes):MemoryStream(bytes) { public override bool CanSeek=>false; }
}
