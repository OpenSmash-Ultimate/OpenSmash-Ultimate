using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using OpenSmash.Core;

static class BootstrapChecks
{
    public static async Task Run(string temporary, Action<bool,string> check)
    {
        string root=Path.Combine(temporary,"bootstrap-cases");Directory.CreateDirectory(root);
        string launcher=Path.Combine(root,"launcher.exe");File.WriteAllText(launcher,"synthetic launcher");
        byte[] Zip(string prefix="",string? bad=null,bool symlink=false,bool incomplete=false,bool legacy=false)
        {
            using var bytes=new MemoryStream();
            using(var zip=new ZipArchive(bytes,ZipArchiveMode.Create,true))
            {
                string[] files=incomplete?["readme.txt"]:["runtime/fixture.txt","tools/os_mods.py","tools/recomp.py","tools/install_opensmash.ps1","tools/linux/install.sh","tools/mac/install.sh"];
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
