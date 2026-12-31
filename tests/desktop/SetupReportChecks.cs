// (v0.5.5) The shared launcher's setup error reports (MainWindow.SetupReports.cs, Visuals/SetupReportNotes.cs): the failed step
// an install's report is made from (install_error or build_error), the code shown where the error is, a game that could not
// start, a game not rebuilt after an update, the expected errors of LauncherCrash. Nothing is sent: OPENSMASH_SETUP_REPORT_TEST
// writes the request to a file, which is checked against logs-send's schema (its fields and kinds).
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;

// (an error of Windows with a stack of its own: the web view's own comes from inside its package)
sealed class WebViewSize(string stack,uint code):System.Runtime.InteropServices.COMException("x",unchecked((int)code)){public override string? StackTrace=>stack;}

static class SetupReportChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static void Until(Func<bool> condition,string message){var until=DateTime.UtcNow.AddSeconds(30);while(!condition()&&DateTime.UtcNow<until){Dispatcher.UIThread.RunJobs();Thread.Sleep(20);}Check(condition(),message);}
    static readonly string[] Kinds=["install_error","update_error","build_error","launcher_crash","stale_game","game_start_error"];

    static JsonElement Request(string file)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(file));var b=doc.RootElement.Clone();
        Check(b.GetProperty("product").GetString()=="opensmash"&&Kinds.Contains(b.GetProperty("kind").GetString())&&b.GetProperty("text").GetString()!.Trim().Length>0
              &&b.GetProperty("exception").GetString()!.Length<=400&&b.GetProperty("windows").GetString()!.Length<=100,"setup report: the request has logs-send's fields");
        return b;
    }

    public static void Run(string temporary)
    {
        string repo=Path.Combine(temporary,"setup-reports");Directory.CreateDirectory(Path.Combine(repo,"tools"));Directory.CreateDirectory(Path.Combine(repo,"runtime"));
        File.WriteAllText(Path.Combine(repo,"tools","os_mods.py"),"");
        File.WriteAllText(Path.Combine(repo,"tools","source_version.txt"),"cab62fe"+new string('1',33)+" 2026-11-27\n");
        string request=Path.Combine(temporary,"setup-report-request.json");
        string? was=Environment.GetEnvironmentVariable(SetupReport.TestVariable);
        Environment.SetEnvironmentVariable(SetupReport.TestVariable,request);
        SetupReport.UseLimiter(new SetupReport.Limiter(null,100));   // (more than a run's 3 here; the limits are tests/core's)
        try
        {
            Check(LauncherCrash.Expected(new WebViewSize("   at Avalonia.Controls.Win.WebView2.WebView2BaseAdapter.SizeChangedCore(PixelSize)",0x8007139F))&&!LauncherCrash.Expected(new WebViewSize("   at OpenSmash.Visuals.ClassicSurface.Render()",0x8007139F))
                &&!LauncherCrash.Expected(new WebViewSize("   at Avalonia.Controls.Win.WebView2.WebView2BaseAdapter.SizeChangedCore(PixelSize)",0x80004005)),"launcher crash: the web view that ends while the window changes its size is no crash, any other error there is");
            Check(LauncherCrash.Expected(new HttpRequestException("x"))&&LauncherCrash.Expected(new System.Runtime.InteropServices.COMException("x",unchecked((int)0x80004004)))&&!LauncherCrash.Expected(new System.Runtime.InteropServices.COMException("x",unchecked((int)0x80004005)))&&LauncherCrash.Expected(new AggregateException(new OperationCanceledException()))&&!LauncherCrash.Expected(new NullReferenceException()),
                  "launcher crash: a lost connection or a cancel is not reported, the rest is");
            var window=new MainWindow(["--project",repo],repo,enableBackgroundActions:false);
            var surface=window.Surface;var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            // an install whose build step failed: build_error, its code under the error
            surface.BeginInstall();
            surface.ReceiveInstallLine("##ssbu {\"ev\":\"plan\",\"steps\":[{\"id\":\"game\",\"title\":\"Your game files\",\"est_s\":10},{\"id\":\"build\",\"title\":\"Build the game\",\"est_s\":100}]}");
            surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"game\",\"state\":\"done\"}");
            surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"build\",\"state\":\"start\"}");
            surface.ReceiveInstallLine("error: arcropolis/src/lib.c:12: 'x' undeclared");
            surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"build\",\"state\":\"fail\",\"msg\":\"the build stopped (code 2)\"}");
            surface.ReceiveInstallLine("##ssbu {\"ev\":\"error\",\"msg\":\"The game could not be built.\",\"hint\":\"See the log.\"}");
            surface.EndInstall(1);
            var (error,step)=surface.InstallFailureInfo();
            Check(error=="The game could not be built."&&step=="build Build the game"&&SetupReport.KindFor("install",step,error)=="build_error","setup report: the install's failed step makes it a build_error");
            var project=new Project(repo,Project.CurrentPlatform);
            typeof(MainWindow).GetMethod("ReportInstallStop",flags)!.Invoke(window,[project,1]);
            string hint()=>(string)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_errHint",flags)!.GetValue(surface)!;
            Until(()=>File.Exists(request)&&hint().Contains("test mode"),"setup report: the install's report written, its line under the error: "+hint());
            var b=Request(request);
            Check(b.GetProperty("kind").GetString()=="build_error"&&b.GetProperty("text").GetString()!.Contains("'x' undeclared")&&b.GetProperty("exception").GetString()!.Contains("Build the game"),
                  "setup report: the compile error's line is in the report");
            Check(!b.GetProperty("text").GetString()!.Contains(repo),"setup report: no install folder in it");
            File.Delete(request);
            // the line shown at once replaced by the result in an open message
            surface.Alert("UPDATE DID NOT FINISH","Update step stopped (exit 1).\n\nError code ABCD1234 — sending it to the developers…");
            surface.ShowReportLine("Error code ABCD1234 — sending it to the developers…","Error code ABCD1234 — this was sent to the developers.");
            var modal=typeof(OpenSmash.Visuals.ClassicSurface).GetField("_modalShown",flags)!.GetValue(surface)!;
            string body=(string)modal.GetType().GetField("Body")!.GetValue(modal)!;
            Check(body.EndsWith("this was sent to the developers.")&&!body.Contains("sending"),"setup report: the message's line becomes the result");
            surface.Activate("modal:yes");
            // an update that stopped: update_error with the step's own error line
            string line=(string)typeof(MainWindow).GetMethod("ReportUpdateStop",flags)!.Invoke(window,[project,new InvalidOperationException("Update step stopped (exit 1).\nRemove-Item : Access to the path is denied.\nnothing else"),"sources"])!;
            Until(()=>File.Exists(request),"setup report: the update's report written");
            b=Request(request);
            Check(line.StartsWith("Error code ")&&b.GetProperty("kind").GetString()=="update_error"&&b.GetProperty("exception").GetString()!.Contains("Access to the path is denied"),"setup report: an update stopped by access denied");
            File.Delete(request);
            // ... ended from outside, or without a word: the first line says so, not whatever stood last in the output
            var own=typeof(MainWindow).Assembly;var kind=own.GetType("OpenSmash.UpdateStepStopped")!;
            Exception Ended(int exit,string at,params string[] lines)=>(Exception)Activator.CreateInstance(kind,flags|BindingFlags.Public,null,[exit,at,lines],null)!;
            string Told(Exception? e)=>SetupReport.FirstLine((string)typeof(MainWindow).GetMethod("UpdateWrong",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[e])!);
            string Says(Exception e)=>(string)typeof(MainWindow).GetMethod("StepSays",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[e.Message,null])!;
            var outside=Ended(-1,"Build the game","[9/9] Build the game","mod cache has none of it: could not be read","a line");var silent=Ended(3,"","one","two");var named=Ended(1,"Build the game","one","ERROR: The build stopped","two");
            Check(Told(outside)=="ended from outside (exit -1), no error text; last step: Build the game","update stop: ended from outside: "+Told(outside));
            Check(Told(silent)=="exit 3, no error text; last step: none"&&Told(named)=="ERROR: The build stopped","update stop: another exit code: "+Told(silent)+" | "+Told(named));
            Check(Told(new OperationCanceledException("The operation was canceled."))=="stopped"&&Told(new TaskCanceledException("too long"))=="too long"&&Told(null)=="","update stop: only the player's own stop is \"stopped\"");
            Check(Says(outside)=="Another program ended the build, perhaps an antivirus. Try again."&&Says(named).Contains("The build stopped")&&!Says(silent).Contains("antivirus"),"update stop: what the player reads: "+Says(outside));
            // (0.6.7) Linux' loader and Steam's overlay: said once for every program, and nothing that stops an update
            const string steam="ERROR: ld.so: object '/home/x/.local/share/Steam/steamrt32/gameoverlayrenderer.so' from LD_PRELOAD cannot be preloaded (wrong ELF class: ELFCLASS32): ignored.";
            Check(Told(Ended(125,"","one",steam,"Error: unable to start container \"opensmash\"",steam))=="Error: unable to start container \"opensmash\""&&Told(Ended(3,"","one",steam)).StartsWith("exit 3, no error text"),"update stop: Steam's overlay is not the error");
            var virus=Ended(1,"Build the game","[9/9] Build the game","ERROR: An antivirus blocked build\\ssbu.exe (Windows error 225: a virus or unwanted software). Look in it.","ERROR: An antivirus blocked a file of OpenSmash (the message above names it).");
            Check(Says(virus)==OpenSmash.Core.Antivirus.Advice.Replace("{0}","build\\ssbu.exe"),"update stop: an antivirus, and its file: "+Says(virus));
            var policy=Ended(1,"Build the game","[1/9] Check the tools","OSError: [WinError 4551] Una directiva de Control de aplicaciones bloqueó este archivo","ERROR: Windows' application control blocked build\\checks\\check.exe (WinError 4551). With Smart App Control on.","ERROR: The build stopped (the message above says why).");
            Check(Says(policy)==OpenSmash.Core.SmartAppControl.FileAdvice.Replace("{0}","build\\checks\\check.exe"),"update stop: Windows' application control, and its file: "+Says(policy));
            // (0.6.5) the setup's closing words are the same for every stop: the code is made of the error before them
            var caused=Ended(1,"Build the game","two","ERROR: The build stopped (the message above says why). Fix that, then run OpenSmash.exe again.");
            kind.GetProperty("Cause")!.SetValue(caused,"zlib.error: Error -3 while decompressing data");
            Check(Told(caused)=="zlib.error: Error -3 while decompressing data"&&((string)typeof(MainWindow).GetMethod("StepSays",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[caused.Message,caused])!).EndsWith("zlib.error: Error -3 while decompressing data"),"update stop: the error itself, not the closing words: "+Told(caused));
            typeof(MainWindow).GetMethod("ReportUpdateStop",flags)!.Invoke(window,[project,caused,"rebuild"]);
            Until(()=>File.Exists(request),"setup report: the report of a build with a known cause written");
            string first=Request(request).GetProperty("exception").GetString()!;
            Check(first.Contains("update: rebuild: zlib.error: Error -3"),"setup report: a build's own error first: "+first);   // ("[code] where: error")
            File.Delete(request);
            // (0.6.4) ended with 1 as Task Manager does, or as Windows shuts down: said the same, with the place it had got to
            string Full(Exception e)=>(string)typeof(MainWindow).GetMethod("StepSays",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[e.Message,e])!;
            bool Outside(Exception e)=>(bool)kind.GetProperty("FromOutside")!.GetValue(e)!;
            var tasks=Ended(1,"Build the game","[9/9] Build the game"," 26%  (writing the C code: a_mod)");var signedOut=Ended(0x40010004,"Build the game","[9/9] Build the game");bool here=OperatingSystem.IsWindows();
            Check(Outside(tasks)==here&&Outside(signedOut)==here&&!Outside(named)&&!Outside(silent)&&Outside(outside),"update stop: ended by Task Manager or a shutdown is from outside, an error of its own is not");
            Check(Full(outside).EndsWith("It stopped here: a line")&&(!here||Full(tasks).EndsWith("(writing the C code: a_mod)"))&&!Full(named).Contains("stopped here"),"update stop: where it stopped: "+Full(tasks));
            Check(!here||Told(tasks)=="ended from outside (exit 1), no error text; last step: Build the game","update stop: ended with 1: "+Told(tasks));
            typeof(MainWindow).GetMethod("ReportUpdateStop",flags)!.Invoke(window,[project,outside,"rebuild"]);
            Until(()=>File.Exists(request),"setup report: the report of a build ended from outside written");
            Check(Request(request).GetProperty("exception").GetString()!.Contains("ended from outside (exit -1)"),"setup report: ended from outside");
            File.Delete(request);
            // ... and stopped by closing the launcher: its data is in the queue before the window closes, sent then or at the next start
            var had=new[]{BetaReport.Variable,SetupReport.Variable,"OPENSMASH_SUPABASE_URL"}.ToDictionary(n=>n,Environment.GetEnvironmentVariable);string queue=Path.Combine(repo,"beta");
            try
            {
                Environment.SetEnvironmentVariable(BetaReport.Variable,null);Environment.SetEnvironmentVariable(SetupReport.Variable,null);Environment.SetEnvironmentVariable("OPENSMASH_SUPABASE_URL","http://127.0.0.1:9");
                SemVer.TryParse("0.6.4-rc.9",out BetaReport.TestVersion);BetaReport.TestFolder=queue;
                var beta=typeof(MainWindow).GetField("_beta",flags)!;beta.SetValue(window,BetaInstall.Start(repo,"update","0.6.3"));Check(beta.GetValue(window)!=null,"update stop: a pre-release collects it");
                var stop=(CancellationToken)typeof(MainWindow).GetMethod("BuildStoppable",flags)!.Invoke(window,null)!;var waits=OperatingSystem.IsWindows()?new Command("powershell.exe",["-NoProfile","-Command","'[9/9] Build the game'; Start-Sleep 60"],repo):new Command("/bin/sh",["-c","echo '[9/9] Build the game'; sleep 60"],repo);
                bool began=false;var run=(Task)typeof(MainWindow).GetMethod("RunUpdateStep",flags)!.Invoke(window,[waits,"update_game_build.log",stop,(Action<string>)(l=>began|=l.Contains("Build the game"))])!;
                Until(()=>began,"update stop: the build runs");typeof(MainWindow).GetMethod("Action",flags)!.Invoke(window,["close"]);Check(surface.HasPrompt&&!run.IsCompleted,"update stop: closing the launcher asks first");surface.Activate("modal:yes");Until(()=>run.IsCompleted,"update stop: the build is stopped");
                typeof(MainWindow).GetMethod("KeepBetaData",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,null);
                var kept=Directory.Exists(Path.Combine(queue,"queue"))?Directory.GetFiles(Path.Combine(queue,"queue"),"*.gz").Select(f=>{using var z=new System.IO.Compression.GZipStream(File.OpenRead(f),System.IO.Compression.CompressionMode.Decompress);return new StreamReader(z).ReadToEnd();}).ToList():[];
                Check(run.IsCanceled&&beta.GetValue(window)==null&&kept.Count(k=>k.Contains("\"error_code\":\"stopped\"")&&k.Contains("\"failed_step\":\"rebuild\""))==1,"update stop: closing the launcher keeps the data: "+string.Join(" ",kept.Select(k=>k[..Math.Min(400,k.Length)])));
                // ... with who asked for it
                using(var sent=JsonDocument.Parse(kept.Single(k=>k.Contains("\"error_code\":\"stopped\""))))
                {
                    var row=sent.RootElement.GetProperty("item").GetProperty("data");
                    string by=row.TryGetProperty("error_line",out var l)?l.GetString()!:"";
                    Check(System.Text.RegularExpressions.Regex.IsMatch(by,@"^asked with the launcher's x or its Close question, answered after \d+ s, \d+ s after the build began$"),"update stop: the data says who asked for it: "+by);
                }
                string Asker(bool button,Avalonia.Controls.WindowCloseReason why,bool code)=>(string)typeof(MainWindow).GetMethod("StopAsker",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[button,why,code])!;
                Check(Asker(false,Avalonia.Controls.WindowCloseReason.WindowClosing,false).StartsWith("from outside the launcher")&&Asker(false,Avalonia.Controls.WindowCloseReason.WindowClosing,true)=="by the launcher itself"&&Asker(false,Avalonia.Controls.WindowCloseReason.OSShutdown,false).StartsWith("by the system")&&Asker(false,Avalonia.Controls.WindowCloseReason.ApplicationShutdown,false).StartsWith("by Quit")&&Asker(false,Avalonia.Controls.WindowCloseReason.ApplicationShutdown,true)=="by the launcher itself","update stop: the window, the launcher and the system told apart");
                typeof(MainWindow).GetField("_buildStop",flags)!.SetValue(window,null);typeof(MainWindow).GetField("_closeAfterBuild",flags)!.SetValue(window,false);   // (the window stays for the checks below)
            }
            finally{BetaReport.TestVersion=null;BetaReport.TestFolder=null;foreach(var (n,v) in had)Environment.SetEnvironmentVariable(n,v);}
            // a game that could not use its game library
            string log=Path.Combine(repo,"build","opensmash-play.log");Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.WriteAllText(log,"[boot] cannot use the game library "+Path.Combine(repo,"build","ssbu_game.dll")+": it could not be loaded (error 126)\nThis OpenSmash's game library is missing.\n");
            line=(string)typeof(MainWindow).GetMethod("ReportGameStart",flags)!.Invoke(window,[repo,1,log])!;
            Until(()=>File.Exists(request),"setup report: the game start's report written");
            b=Request(request);
            Check(line.StartsWith("Error code ")&&b.GetProperty("kind").GetString()=="game_start_error"&&b.GetProperty("exception").GetString()!.Contains("LoadLibrary error 126"),"setup report: the game library's error 126");
            File.Delete(request);
            File.WriteAllText(log,"[gfx] window ready\n");
            string none=(string)typeof(MainWindow).GetMethod("ReportGameStart",flags)!.Invoke(window,[repo,1,log])!;
            Check(none.Length==0,"setup report: a game that wrote its log is not a start error");
            // a game not rebuilt after an update (the build's record names other sources): said, reported, Play stopped once
            File.WriteAllText(Path.Combine(repo,"build","build_commit.txt"),"commit b5724b2"+new string('2',33)+"\n");
            var task=(Task<bool>)typeof(MainWindow).GetMethod("CheckStaleGame",flags)!.Invoke(window,[project])!;
            Until(()=>task.IsCompleted,"stale game: the check ends");
            Check(task.Result&&surface.HasPrompt,"stale game: told before Play");
            Until(()=>File.Exists(request),"stale game: its report written");
            Check(Request(request).GetProperty("kind").GetString()=="stale_game","stale game: reported as stale_game");
            surface.Activate("modal:yes");
            var again=(Task<bool>)typeof(MainWindow).GetMethod("CheckStaleGame",flags)!.Invoke(window,[project])!;
            Until(()=>again.IsCompleted,"stale game: the second check ends");
            Check(!again.Result,"stale game: said once a run, the next Play starts the game as it is");
            File.Delete(request);
            window.Close();
        }
        finally{Environment.SetEnvironmentVariable(SetupReport.TestVariable,was);}
    }
}
