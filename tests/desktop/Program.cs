using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

if (args.Length == 2 && args[0] == "--go-on") { OddAnswerChecks.GoOnHere(args[1]); return; }
if (args.Length == 1 && args[0] == SoundPlayerChecks.Stuck) { Thread.Sleep(60000); return; }   // (this program as a player that never ends)
if (args.Length == 1 && args[0] == SoundPlayerChecks.Leaves) { SoundPlayerChecks.LeavesOne(); return; }
if (args.Contains("--updated") && Environment.GetEnvironmentVariable(OddAnswerChecks.GoOnFile) is { } goesOn) { File.WriteAllText(goesOn, Environment.ProcessId + "|" + string.Join("|", args)); return; }   // (this program as the new launcher)
MainWindow.AsksForController = MainWindow.AsksAboutRooms = false;   // (NewPlayerChecks.cs asks for them)
MenuSounds.Heard = _ => { };   // (never start real afplay/pw-play during desktop tests)
ClassicSurface.EmulatorsIn = (Path.Combine(Path.GetTempPath(), "opensmash-no-emulators"), Path.Combine(Path.GetTempPath(), "opensmash-no-emulators"));   // (not this PC's own: SetupChecks.cs)
ClassicSurface.Motion = "full";   // (Pace.cs: --frame-rate leaves it to the launcher)
if (args.Contains("--native-window-check") || args.Contains("--native-taskbar-check")) { NativeWindowChecks.Run(args.Contains("--native-taskbar-check")); return; }

if (args.Contains("--real-window")) { if (OperatingSystem.IsWindowsVersionAtLeast(6, 1)) RealWindowChecks.Run(); else UnixWindowChecks.Run(); return; }
if (args.Contains("--screen-edges") && args.Contains("real")) { ScreenEdgeChecks.Real(args); return; }
if (args.Length == 4 && args[0] == "--screen-edges" && args[1] == "one") { ScreenEdgeChecks.One(args[2], args[3]); return; }
if (args.Contains("--screen-edges"))
{   // (only unusual screens, ScreenEdgeChecks.cs; "real" before: on made-up screens)
    string only=Directory.CreateTempSubdirectory("opensmash-screens-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{ScreenEdgeChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if (args.Contains("--real-pad")) { if (OperatingSystem.IsWindowsVersionAtLeast(6, 1)) RealPadChecks.Run(); return; }
if (args.Contains("--frame-rate")) { FrameRateChecks.Run(args); return; }
if (args.Contains("--handover")) { HandoverChecks.Run(args); return; }
if (args.Contains("--memory")) { MemoryChecks.Run(args); return; }
if (args.Contains("--page-change") && args.Contains("real")) { PageChangeChecks.Real(args); return; }
if (args.Contains("--setup-weight")) { SetupWeight.Run(); return; }
if (args.Contains("--process-fixture"))
{
    Console.WriteLine("stdout fixture");
    Console.Error.WriteLine("stderr fixture");
    Console.WriteLine(args[^1]);
    Environment.ExitCode = 7;
    return;
}
if(args.Contains("--moves"))
{   // (only where the arrows lead, MoveChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-moves-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{MoveChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--pad-faults"))
{   // (only a controller while something else happens, PadFaultChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-pad-faults-").FullName;
    Directory.CreateDirectory(Path.Combine(only,"runtime"));Directory.CreateDirectory(Path.Combine(only,"tools"));File.WriteAllText(Path.Combine(only,"tools","os_mods.py"),"");
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PadFaultChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--odd-pads"))
{   // (only controllers that are not one healthy one, OddPadChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-odd-pads-").FullName;
    Directory.CreateDirectory(Path.Combine(only,"runtime"));Directory.CreateDirectory(Path.Combine(only,"tools"));File.WriteAllText(Path.Combine(only,"tools","os_mods.py"),"");
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OddPadChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--option-edges"))
{   // (only Settings against files edited by hand, held or changed meanwhile, OptionEdgeChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-option-edges-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OptionEdgeChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--odd-rooms"))
{   // (only rooms, servers and names with unusual input, OddRoomChecks.cs, then the usual ones)
    string only=Directory.CreateTempSubdirectory("opensmash-odd-rooms-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OddRoomChecks.Run(only);PlayRoomChecks.Run(only,null);RoomsChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--pad-menu"))
{   // (only the launcher's menus with a controller, PadMenuChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-pad-menu-").FullName;
    Directory.CreateDirectory(Path.Combine(only,"runtime"));Directory.CreateDirectory(Path.Combine(only,"tools"));File.WriteAllText(Path.Combine(only,"tools","os_mods.py"),"");
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PadMenuChecks.Run(only);SettingsChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--profile"))
{   // (only the Profile page, ProfileChecks.cs; a folder after it: its pictures)
    string only=Directory.CreateTempSubdirectory("opensmash-profile-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{ProfileChecks.Run(only,args[^1]=="--profile"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--notice"))
{   // (only the test version's message, NoticeChecks.cs; a folder after it: its pictures. And the controllers before a folder is chosen)
    string only=Directory.CreateTempSubdirectory("opensmash-notice-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{RemapChecks.NoFolder(only);NoticeChecks.Run(only,args[^1]=="--notice"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--row-states"))
{   // (only the rows of Settings that depend on another one, RowStateChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-row-states-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{RowStateChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--cant-use"))
{   // (only what is there but cannot be used now, CantUseChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-cant-use-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{CantUseChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--cards"))
{   // (only Play's cards on the three systems, CardsEverywhereChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-cards-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{CardsEverywhereChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--same"))
{   // (only whether the same button does the same on every page, SameEverywhereChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-same-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{SameEverywhereChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--page-change"))
{   // (only what a change from page to page gives the graphics card, PageChangeChecks.cs; "real" before: what each costs)
    string only=Directory.CreateTempSubdirectory("opensmash-page-change-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PageChangeChecks.Run(only);WindowFrameChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--layout-dates"))
{   // (only the dates of the scripts written into an older install, LayoutDateChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-layout-").FullName;
    try{LayoutDateChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--place-edges"))
{   // (only unusual folders, other regions and a clock that is set back, PlaceEdgeChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-places-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PlaceEdgeChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--setup"))
{   // (only setup's pages with keys, pad and pointer, SetupChecks.cs, and the first download, BootstrapChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-setup-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{Task.Run(()=>BootstrapChecks.Run(only,(ok,what)=>{if(!ok)throw new Exception("FAIL "+what);Console.WriteLine("PASS "+what);})).GetAwaiter().GetResult();SetupChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--odd-files"))
{   // (only unusual folders handed to setup, OddFilesChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-odd-files-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{if(args.Length==5&&args[1]=="one"){Directory.Delete(only);OddFilesChecks.One(args[2],args[3],args[4]);}else OddFilesChecks.Run(only);}finally{if(Directory.Exists(only))Directory.Delete(only,true);}
    return;
}
if(args.Contains("--long-run"))
{   // (only a launcher that stays open for days, and games started and ended in unusual order, LongRunChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-long-run-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{LongRunChecks.Run(only,args);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--setup-reports"))
{   // (only the setup error reports, written to a file and never sent, SetupReportChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-setup-reports-").FullName;
    Environment.SetEnvironmentVariable(SetupReport.TestVariable,Path.Combine(only,"setup_report_test.json"));
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{SetupReportChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--comfort"))
{   // (only the small comforts of someone who comes back every evening, ComfortChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-comfort-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{ComfortChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--keyboard"))
{   // (only the keyboard on Controls, KeyboardChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-keyboard-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    foreach(string folder in new[]{"tools","runtime","build","mods","config"})Directory.CreateDirectory(Path.Combine(only,folder));
    File.WriteAllText(Path.Combine(only,"tools","os_mods.py"),"");
    try{KeyboardChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--touch"))
{   // (only a finger or a pen in place of the mouse, TouchChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-touch-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{TouchChecks.Run(only,args.Contains("sizes"));}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--signs"))
{   // (only the signs of the buttons in the help bar, PadSignChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-signs-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PadSignChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--start-sign"))
{   // (only the yellow button that Start presses, StartSignChecks.cs; a folder after it gets a picture of every place)
    string only=Directory.CreateTempSubdirectory("opensmash-start-sign-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{StartSignChecks.Run(only,args[^1]=="--start-sign"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if (args.Length == 5 && args[0] == "--replay-match") { ReplayModelChecks.Match(args[1..]); return; }
if (args.Length == 4 && args[0] == "--replay-models") { ReplayModelChecks.Paint(args[1..]); return; }
if (args.Length == 4 && args[0] == "--replay-page") { ReplayModelChecks.Page(args[1..]); return; }
if (args.Length == 4 && args[0] == "--replay-poses") { ReplayModelChecks.Poses(args[1..]); return; }
if(args.Contains("--replays"))
{   // (only SSBU Arena's replays, ReplayPageChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-replays-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{ReplayPageChecks.Run(only,Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT")));}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--old-launcher"))
{   // (only a player's files from the Windows launcher and back, OldLauncherChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-old-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OldLauncherChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--progress"))
{   // (only the Progress view and background task strip, ProgressChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-progress-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{ProgressChecks.Run(only,args.Length>1&&args[^1]!="--progress"?args[^1]:Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT")));}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--access"))
{   // (only less motion and what a screen reader is told, AccessChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-access-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{AccessChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--arena"))
{   // (only SSBU Arena's pages, ArenaChecks.cs; its pictures go to the folder named after it)
    string only=Directory.CreateTempSubdirectory("opensmash-arena-").FullName;
    Directory.CreateDirectory(Path.Combine(only,"runtime"));Directory.CreateDirectory(Path.Combine(only,"tools"));File.WriteAllText(Path.Combine(only,"tools","os_mods.py"),"");
    var built=new Project(only,Project.CurrentPlatform);Directory.CreateDirectory(Path.GetDirectoryName(built.GameExecutable)!);File.WriteAllText(built.GameExecutable,"synthetic test fixture");
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{ArenaChecks.Run(only,args[^1]=="--arena"?null:args[^1]);SettingsChecks.HeadingsLeave(only,args[^1]=="--arena"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--ranked"))
{   // (only the player's rank on Ranked's page, RankChecks.cs; its pictures go to the folder named after it)
    string only=Directory.CreateTempSubdirectory("opensmash-ranked-").FullName;
    Directory.CreateDirectory(Path.Combine(only,"runtime"));Directory.CreateDirectory(Path.Combine(only,"tools"));File.WriteAllText(Path.Combine(only,"tools","os_mods.py"),"");
    var built=new Project(only,Project.CurrentPlatform);Directory.CreateDirectory(Path.GetDirectoryName(built.GameExecutable)!);File.WriteAllText(built.GameExecutable,"synthetic test fixture");
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{RankChecks.Run(only,args[^1]=="--ranked"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--voices")){VoiceChecks.Run();return;}
if(args.Contains("--sounds"))
{   // (only what a press sounds and looks like, MenuFeelChecks.cs, and how loud, GameSoundChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-moves-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{SoundPlayerChecks.Run();Task.Run(()=>GameSoundChecks.Run(only)).GetAwaiter().GetResult();MenuFeelChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--new-player"))
{   // (only what a first-time player meets, NewPlayerChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-new-player-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{NewPlayerChecks.Run(only);NewPlayerChecks.NoController(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Length==3&&args[0]=="--odd-answers"&&args[1]=="dates")
{   // (a program of its own: which roots .NET trusts is read once, from the environment it was started with)
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    OddAnswerChecks.Dates(args[2]);return;
}
if(args.Contains("--ranked-asks"))
{   // (only how often the ranked board and the player's matches are asked for, OddAnswerChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-ranked-asks-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OddAnswerChecks.Ranked(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--odd-answers"))
{   // (only answers that are wrong instead of missing, OddAnswerChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-odd-answers-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OddAnswerChecks.Run(only,Path.GetDirectoryName(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT")));}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--offline"))
{   // (only without a connection, or with a bad one, OfflineChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-offline-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{OfflineChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--starts"))
{   // (only from Play to the game and back, StartChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-starts-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{StartChecks.Run(only,Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is { } to?Path.GetDirectoryName(to):null);}
    catch(Exception error){Console.WriteLine(error);Environment.ExitCode=1;return;}   // (Windows: what still runs holds the folder, and that would be said instead)
    Directory.Delete(only,true);return;
}
if(args.Contains("--stress"))
{   // (longer than the suite's own round: StressChecks.cs)
    Environment.SetEnvironmentVariable("OPENSMASH_SETUP_REPORTS","0");WindowFrame.UseCard(false);
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    if(args.Contains("known")){string only=Directory.CreateTempSubdirectory("opensmash-stability-").FullName;try{StabilityChecks.Run(only);}finally{Directory.Delete(only,true);}return;}   // (only what was found before: StabilityChecks.cs)
    if(args.Contains("memory")){string only=Directory.CreateTempSubdirectory("opensmash-memory-").FullName;try{StabilityChecks.Memory(only,args.Select(a=>int.TryParse(a,out int n)?n:0).Append(60).First(n=>n>15));}finally{Directory.Delete(only,true);}return;}
    StressChecks.Longer(args);return;
}
if(args.Contains("--setup-pad"))
{   // (only setup and the pages under Manage install with a controller, SetupPadChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-setup-pad-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{SetupPadChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--hdr"))
{   // (only the HDR menu, HdrChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-hdr-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{HdrChecks.Run(only,null);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--presets"))
{   // (only Mods > Presets and Modded with one, PresetChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-presets-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PresetChecks.Run(only,args[^1]=="--presets"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--downloads"))
{   // (only Mods > Downloads and the queue of installs, DownloadsChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-downloads-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{DownloadsChecks.Run(only,args[^1]=="--downloads"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--browse"))
{   // (only what the launcher and Browse mods tell each other with a controller, BrowseChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-browse-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{BrowseChecks.Run(only,args[^1]=="--browse"?null:args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--pad-tour"))
{   // (only the walk over every page with a controller, PadTourChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-pads-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PadTourChecks.Run(only,args[^1]=="--pad-tour"?"":args[^1]);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--play-tries"))
{   // (only Play pressed at random with a controller, for longer, PlayTriesChecks.cs)
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    PlayTriesChecks.Longer(args);
    return;
}
if(args.Contains("--play-pad"))
{   // (only Play and what it opens with a controller, PlayPadChecks.cs)
    string only=Directory.CreateTempSubdirectory("opensmash-play-pad-").FullName;
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions{UseHeadlessDrawing=false}).SetupWithoutStarting();
    try{PlayPadChecks.Run(only);}finally{Directory.Delete(only,true);}
    return;
}
if(args.Contains("--input-fixture"))
{
    Console.WriteLine("PROMPT");Console.WriteLine(Console.ReadLine());Console.WriteLine(Environment.GetEnvironmentVariable("SSBU_GUI_INSTALL"));return;
}
if(args.Contains("--wait-fixture")){await Task.Delay(TimeSpan.FromSeconds(30));return;}
// (a process whose parent ends at once: what a stop has to find all the same)
if(args.Contains("--orphan-fixture"))
{
    var next=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false};next.ArgumentList.Add(typeof(App).Assembly.Location.Replace("OpenSmash.Avalonia.dll","OpenSmash.Tests.dll"));next.ArgumentList.Add("--orphan-middle");
    using(var middle=System.Diagnostics.Process.Start(next)!)middle.WaitForExit();
    Console.WriteLine("middle ended");await Task.Delay(TimeSpan.FromSeconds(30));return;
}
if(args.Contains("--orphan-middle"))
{
    var next=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false};next.ArgumentList.Add(typeof(App).Assembly.Location.Replace("OpenSmash.Avalonia.dll","OpenSmash.Tests.dll"));next.ArgumentList.Add("--wait-fixture");
    using var left=System.Diagnostics.Process.Start(next)!;Console.WriteLine("left "+left.Id);return;
}
if(args.Length==3&&args[0]=="--game-launch-fixture")
{
    Console.WriteLine(args[2]);Console.WriteLine("RENDERER="+(Environment.GetEnvironmentVariable("SSBU_RENDERER")??"cleared"));Console.Error.WriteLine("[gfx] window ready (synthetic fixture)");
    var deadline=DateTime.UtcNow.AddSeconds(30);
    while(!File.Exists(args[1]+".release")&&DateTime.UtcNow<deadline)await Task.Delay(30);
    Console.WriteLine("after launcher handoff");File.WriteAllText(args[1],"survived");return;
}
if(args.Contains("--game-crash-fixture"))
{
    Console.WriteLine("[gfx] window ready");
    var deadline=DateTime.UtcNow.AddSeconds(30);
    while(!File.Exists(args[^1])&&DateTime.UtcNow<deadline)await Task.Delay(30);
    Console.Error.WriteLine("[error] synthetic renderer failure");Environment.ExitCode=23;return;
}
if(args.Contains("--ticket-fixture")){Console.Error.WriteLine("[gfx] window ready (synthetic fixture)");Console.WriteLine("TICKET_FILE="+Environment.GetEnvironmentVariable("SSBU_ONLINE_TICKET_FILE"));return;}
if(args.Contains("--game-fail-fixture")){Console.Error.WriteLine("synthetic startup failure");Environment.ExitCode=9;return;}

if(args.Length==1&&args[0]=="--source-info"){Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(BootstrapSource.Bundled()));return;}

if(args.Length==3&&args[0]=="--bootstrap-live")
{
    using var http=new System.Net.Http.HttpClient{Timeout=TimeSpan.FromMinutes(30)};
    var clock=System.Diagnostics.Stopwatch.StartNew();string phase="";
    var result=await new ProjectBootstrap(http).Install(args[1],BootstrapSource.Bundled(),new LauncherDeployment(Path.GetFullPath(args[2]),Project.CurrentPlatform),p=>
    {if(p.Phase!=phase||clock.ElapsedMilliseconds>1000){Console.WriteLine($"{p.Phase}: {p.Done} / {p.Total}");phase=p.Phase;clock.Restart();}},CancellationToken.None);
    Console.WriteLine("PASS live project download/extraction: "+result.ProjectFolder);
    Console.WriteLine("Installed launcher: "+result.Launcher);return;
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

string root = Path.Combine(Path.GetTempPath(), "OpenSmash desktop test ' & space " + Guid.NewGuid().ToString("N"));
// (v0.5.5) a setup error report made by a check is written beside the test's folders, never sent (SetupReportChecks.cs)
Environment.SetEnvironmentVariable(SetupReport.TestVariable,Path.Combine(root,"setup_report_test.json"));
Directory.CreateDirectory(Path.Combine(root, "runtime"));
Directory.CreateDirectory(Path.Combine(root, "tools"));
File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
try
{
    foreach (var platform in Enum.GetValues<DesktopPlatform>())
    {
        var p = new Project(root, platform);
        Check(!p.IsBuilt, $"{platform}: absent game is not reported ready");
        var play = Commands.Play(p, true);
        var offline = Commands.Play(p, false);
        Check(play.WorkingDirectory == root, $"{platform}: launches from project root");
        Check(play.Arguments.SequenceEqual(play.StartInfo().ArgumentList), $"{platform}: arguments preserve spaces and shell characters");
        Check(!play.Arguments.SequenceEqual(offline.Arguments), $"{platform}: offline has a distinct command");
        Check(Commands.Mods(p).Arguments.Contains(root), $"{platform}: mod manager uses selected tree");
        Directory.CreateDirectory(Path.GetDirectoryName(p.GameExecutable)!);
        File.WriteAllText(p.GameExecutable, "synthetic test fixture");
        Check(p.IsBuilt, $"{platform}: detects correct platform build");
        File.Delete(p.GameExecutable);
    }
    ChangeChecks.Tracker(root);
    // (v0.5.7) a copy on main after the release (an older installer took main) is offered the release, as on Windows;
    // main's channel and a git checkout keep "newer than main" up to date (stale_game 00183F10, 02-03/12)
    Check(MainWindow.UpdateDecision("v0.5.6","behind",0,false)==("available","OpenSmash v0.5.6 is ready to install.",1),"update: a copy ahead of the release is offered the release");
    Check(MainWindow.UpdateDecision("v0.5.6","diverged",3,false).State=="available","update: a copy on another line than the release is offered the release");
    Check(MainWindow.UpdateDecision("v0.5.6","ahead",4,false)==("available","A newer OpenSmash is ready to install.",4),"update: a newer release, as before");
    foreach(var (update,forced,begins) in new[]{((string?)null,(string?)null,true),("off",null,false),(" OFF ",null,false),(null,"0",false),("force","1",true)})
    {   // (OPENSMASH_UPDATE=off: a copy made to test with stays what it is)
        var before=(Environment.GetEnvironmentVariable("OPENSMASH_UPDATE"),Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE"));
        Environment.SetEnvironmentVariable("OPENSMASH_UPDATE",update);Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE",forced);
        try{Check(MainWindow.ForcedUpdateAtBoot("available",true)==begins&&!MainWindow.ForcedUpdateAtBoot("available",false)&&!MainWindow.ForcedUpdateAtBoot("uptodate",true),$"update: at the start with OPENSMASH_UPDATE={update}, OPENSMASH_FORCED_UPDATE={forced}: {(begins?"begins":"left to Settings")}");}
        finally{Environment.SetEnvironmentVariable("OPENSMASH_UPDATE",before.Item1);Environment.SetEnvironmentVariable("OPENSMASH_FORCED_UPDATE",before.Item2);}
    }
    Check(MainWindow.UpdateDecision("v0.5.6","identical",0,false).State=="uptodate","update: the release's own tree");
    Check(MainWindow.UpdateDecision("v0.5.6","behind",0,false,newer:true).State=="uptodate","update: a launcher newer than the release is never taken back to it");
    Check(MainWindow.UpdateDecision("main","behind",0,false).State=="uptodate","update: the main channel ahead of main: up to date, as before");
    Check(MainWindow.UpdateDecision("v0.5.6","behind",0,true).State=="uptodate","update: a git checkout ahead of the release is left alone");
    Check(MainWindow.UpdateDecision("main","diverged",2,false).State=="error","update: main's channel on another branch: error, as before");
    var project = new Project(root, Project.CurrentPlatform);
    Check(Project.AtLauncherLocation(root)==root,"launcher uses the project beside its executable");
    string empty=Path.Combine(root,"empty-launcher-folder");Directory.CreateDirectory(empty);
    Check(Project.AtLauncherLocation(empty)==null,"an empty folder inside another project does not inherit its parent project");
    string appBinary=Path.Combine(root,"OpenSmash.app","Contents","MacOS");Directory.CreateDirectory(appBinary);
    Check(Project.AtLauncherLocation(appBinary)==root,"macOS app resolves only the folder containing its bundle");
    string appFiles=Path.Combine(root,"OpenSmash.app","Contents","Resources","app");Directory.CreateDirectory(appFiles);
    Check(Project.AtLauncherLocation(appFiles)==root&&Project.AtLauncherLocation(appFiles+Path.DirectorySeparatorChar)==root,"macOS app: the same from the folder of its files");
    string notApp=Path.Combine(root,"other","Resources","app");Directory.CreateDirectory(notApp);
    Check(Project.AtLauncherLocation(notApp)==null,"a folder Resources/app outside an app is no launcher's place");
    Check(project.ConfigFile("display.ini") == Path.Combine(root, "display.ini"), "unmigrated configuration stays at root");
    Directory.CreateDirectory(Path.Combine(root, "config"));
    File.WriteAllText(Path.Combine(root, "config", "version.ini"), "1");
    Check(project.ConfigFile("display.ini") == Path.Combine(root, "config", "display.ini"), "migrated settings use config directory");
    Check(project.ConfigFile("online_server.txt") == Path.Combine(root, "online_server.txt"), "lobby fallback preserved during migration");
    File.WriteAllText(Path.Combine(root, "config", "online_server.txt"), "off");
    Check(project.ConfigFile("online_server.txt") == Path.Combine(root, "config", "online_server.txt"), "migrated lobby takes precedence");
    var lines = new List<string>();
    string marker = "argument with ' quotes & spaces";
    int exit = await ProcessRunner.Run(new Command("dotnet",
        [typeof(App).Assembly.Location.Replace("OpenSmash.Avalonia.dll", "OpenSmash.Tests.dll"), "--process-fixture", marker], root),
        lines.Add, CancellationToken.None, logPath: Path.Combine(root, "process.log"));
    Check(exit == 7, "process runner propagates nonzero exit code");
    Check(lines.Contains(marker) && lines.Contains("stderr fixture") && lines.Contains("stdout fixture"), "process runner drains both output streams and preserves arguments");
    Check(File.ReadAllText(Path.Combine(root, "process.log")).Contains(marker), "captured output is persisted to game log");
    string fixture=typeof(App).Assembly.Location.Replace("OpenSmash.Avalonia.dll","OpenSmash.Tests.dll");
    lines.Clear();
    int inputExit=await ProcessRunner.Run(new Command("dotnet",[fixture,"--input-fixture"],root),lines.Add,CancellationToken.None,
        inputReady:writer=>writer.WriteLine("high"),environment:new Dictionary<string,string>{{"SSBU_GUI_INSTALL","1"}});
    Check(inputExit==0&&lines.Contains("high")&&lines.Contains("1"),"installer input stays open and GUI environment reaches child processes");
    using(var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
    {
        bool stopped=false;try{await ProcessRunner.Run(new Command("dotnet",[fixture,"--wait-fixture"],root),_=>{},cancel.Token);}catch(OperationCanceledException){stopped=true;}
        Check(stopped,"Stop cancels an installer process without waiting for completion");
    }
    if(OperatingSystem.IsWindows())
    {
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(20));int left=0;bool stopped=false,ready=false;
        try{await ProcessRunner.Run(new Command("dotnet",[fixture,"--orphan-fixture"],root),line=>{if(line.StartsWith("left "))left=int.Parse(line[5..]);else if(line=="middle ended"){ready=true;cancel.Cancel();}},cancel.Token);}catch(OperationCanceledException){stopped=true;}
        bool gone=false;try{using var process=System.Diagnostics.Process.GetProcessById(left);gone=process.WaitForExit(2000);if(!gone)process.Kill();}catch(ArgumentException){gone=true;}
        Check(stopped&&ready&&left!=0&&gone,"Stop also ends what a process that has already ended had started");
    }
    foreach(var platform in Enum.GetValues<DesktopPlatform>())
    {
        var p=new Project(root,platform);var install=Commands.Install(p,new Commands.InstallOptions("game with ' & spaces","keys","","Player",2,Updates:false));
        Check(install.Arguments.Contains("game with ' & spaces")&&install.Arguments.Contains(platform==DesktopPlatform.Windows?"-NoWizard":"--yes"),$"{platform}: installer receives literal folder arguments without another wizard");
        bool Told(bool shortcuts)=>Commands.Install(p,new Commands.InstallOptions("game","keys","","Player",2,Shortcuts:shortcuts)).Arguments.Contains("--no-launcher");
        Check(!Told(true)&&Told(false)==(platform==DesktopPlatform.MacOS),$"{platform}: the Mac's setup is told when no shortcut is wanted");
        bool Keeps(){var after=Commands.BuildAfterUpdate(p).Arguments;return after.Contains("--yes")&&after.Contains("--no-update")&&after.Contains("--no-wizard")==(platform==DesktopPlatform.MacOS)&&after.Contains("--keep-launcher");}
        Check(platform==DesktopPlatform.Windows||Commands.BuildAfterUpdate(p,["--game","my games"]).Arguments.TakeLast(2).SequenceEqual(["--game","my games"]),$"{platform}: the build after an update is given the folder it stopped for");
        Check(Keeps()==(platform==DesktopPlatform.MacOS),$"{platform}: the build after an update brings no shortcut back on the Mac");
        string macSetup=p.PathIn("tools","mac","install_mac.py");Directory.CreateDirectory(Path.GetDirectoryName(macSetup)!);
        File.WriteAllText(macSetup,"ap.add_argument(\"--no-wizard\", action=\"store_true\")\n");Check(!Told(true)&&!Told(false)&&!Keeps(),$"{platform}: a folder of 0.6.3 or older is not told, since its setup stops at an option it does not know");
        File.AppendAllText(macSetup,"ap.add_argument(\"--no-launcher\", action=\"store_true\")\n");Check(!Told(true)&&Told(false)==(platform==DesktopPlatform.MacOS),$"{platform}: one whose setup knows it is told");
        Check(!Keeps(),$"{platform}: --keep-launcher is not given to a setup of before it");File.AppendAllText(macSetup,"ap.add_argument(\"--keep-launcher\", action=\"store_true\")\n");Check(Keeps()==(platform==DesktopPlatform.MacOS),$"{platform}: and is to one that knows it");Directory.Delete(Path.GetDirectoryName(macSetup)!,true);
        string jobs=platform==DesktopPlatform.Windows?"-Jobs":"--jobs";var auto=Commands.Install(p,new Commands.InstallOptions("game","keys","","Player",0)).Arguments;var five=Commands.Install(p,new Commands.InstallOptions("game","keys","","Player",5)).Arguments.ToList();
        Check((platform==DesktopPlatform.Windows||!auto.Contains(jobs))&&!auto.Contains("0")&&five.IndexOf(jobs) is >0 and var at&&five[at+1]=="5"&&five.Count(one=>one==jobs)==1,$"{platform}: the player's number of compiler jobs is passed, and on Linux and the Mac no other");
        Check(Commands.AutoJobs(12,31.9)==10&&Commands.AutoJobs(64,128)==24&&Commands.AutoJobs(16,7.9)==8&&Commands.AutoJobs(4,15.9)==4&&Commands.AutoJobs(5,15.9)==4&&Commands.AutoJobs(8,15.9)==6&&Commands.AutoJobs(2,15.9)==2&&Commands.AutoJobs(1,16)==1&&Commands.AutoJobs(12,6)==0,"Windows: Auto leaves two processors, by the memory, and little memory to the setup");
    }

    Check(BootstrapSource.Bundled().Revision.Length>=40,"launcher contains valid embedded project download information");
    await BootstrapChecks.Run(root,Check);
    WindowsStartChecks.Run(root,Check);
    string gameMarker=Path.Combine(root,"game-survived.txt"),gameLog=Path.Combine(root,"game %PATH% & log.txt");
    string ReadGameLog(){using var input=new FileStream(gameLog,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);using var reader=new StreamReader(input);return reader.ReadToEnd();}
    string literal="literal %PATH% & quotes \" and trailing slash\\";
    string? oldRenderer=Environment.GetEnvironmentVariable("SSBU_RENDERER");
    try{Environment.SetEnvironmentVariable("SSBU_RENDERER","direct3d11");await GameLaunch.StartAndWait(new Command("dotnet",[fixture,"--game-launch-fixture",gameMarker,literal],root),Project.CurrentPlatform,gameLog);}
    finally{Environment.SetEnvironmentVariable("SSBU_RENDERER",oldRenderer);}
    Check(ReadGameLog().Contains("RENDERER=cleared"),"game launch clears inherited renderer overrides so the saved renderer is used");
    Check(!File.Exists(gameMarker)&&ReadGameLog().Contains(literal),"game handoff waits for readiness and preserves literal Windows arguments");
    File.WriteAllText(gameMarker+".release","");
    for(int attempt=0;attempt<100&&!File.Exists(gameMarker);attempt++)await Task.Delay(50);
    Check(File.Exists(gameMarker)&&ReadGameLog().Contains("after launcher handoff"),"game and file logging survive disposal of the launcher's process handles");
    bool failedBeforeWindow=false;
    try{await GameLaunch.StartAndWait(new Command("dotnet",[fixture,"--game-fail-fixture"],root),Project.CurrentPlatform,Path.Combine(root,"failed-game.log"));}
    catch(InvalidOperationException error){failedBeforeWindow=error.Message.Contains("exit 9");}
    Check(failedBeforeWindow,"startup failure is reported instead of closing the launcher");

    int readyCount=0;
    string crashLog=Path.Combine(root,"crash-game.log");
    string crashRelease=Path.Combine(root,"release-crash");
    int crashExit=await GameLaunch.Monitor(new Command("dotnet",[fixture,"--game-crash-fixture",crashRelease],root),crashLog,()=>{readyCount++;File.WriteAllText(crashRelease,"");});
    Check(readyCount==1&&crashExit==23,"game monitor waits beyond readiness and captures abnormal exit exactly once");
    string noLog=Path.Combine(root,"missing.log");
    Check(GameExitReport.Describe(crashExit,crashLog,true)!.Small.Contains("synthetic renderer failure"),"crash report includes the actual logged error");
    Check(GameExitReport.Describe(unchecked((int)0xC0000005),noLog,true,windows:true)! is{Body:"The game crashed."}fault&&fault.Small.Contains("0xC0000005"),"a Windows crash is called one, and has its code even without a log");
    Check(GameExitReport.Describe(23,noLog,true)!.Body=="Something went wrong in the game.","unknown crash reasons are not invented");
    foreach(int code in new[]{0,129,130,143})Check(GameExitReport.Describe(code,noLog,true,windows:false)==null,$"macOS and Linux: exit {code} (a normal close, or an end that was asked for) is not told as a crash");
    foreach(int code in new[]{1,3,5,6,134,137,139})Check(GameExitReport.Describe(code,noLog,true,windows:false)!=null,$"macOS and Linux: exit {code} is told to the player");
    Check(GameExitReport.Describe(139,noLog,true,windows:false)! is{Body:"The game crashed."}segv&&segv.Small.Contains("139 (signal 11 SIGSEGV)")&&GameExitReport.Describe(5,noLog,true,windows:false)!.Body=="The game crashed.","a crash on Linux is named");
    Check(GameExitReport.Describe(137,noLog,true,windows:false)!.Body is{}ended&&ended.Contains("out of memory")&&!ended.Contains("crashed"),"a game ended by the system is not called a crash");
    string stoppedLog=Path.Combine(root,"stopped-game.log");File.WriteAllText(stoppedLog,"[gfx] window ready\n*** stopped during plugin hdr_launcher: it gave up\nregisters\nan exception of no use\n");
    Check(GameExitReport.Describe(3,stoppedLog,true,windows:false)!.Body=="Plugin hdr_launcher: it gave up.","the game's own reason comes first, with the plugin's name");
    string normalMarker=Path.Combine(root,"normal-game-marker");
    int normalExit=await GameLaunch.Monitor(new Command("dotnet",[fixture,"--game-launch-fixture",normalMarker,"normal"],root),Path.Combine(root,"normal-game.log"),()=>File.WriteAllText(normalMarker+".release",""));
    Check(normalExit==0,"normal game exit is distinguished from a crash");
    int earlyReady=0;
    int earlyExit=await GameLaunch.Monitor(new Command("dotnet",[fixture,"--game-fail-fixture"],root),Path.Combine(root,"early-game.log"),()=>earlyReady++);
    Check(earlyExit==9&&earlyReady==0,"startup crashes retain their exit code without hiding the launcher");

    OpenSmash.Visuals.WindowFrame.UseCard(false);   // (no window opens on a black frame to ask for one: WindowFrameChecks.cs)
    AppBuilder.Configure<App>().With(OpenSmash.Program.OwnFont).UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions {
        UseHeadlessDrawing = false }).SetupWithoutStarting();
    File.WriteAllText(project.ConfigFile("display.ini"),"renderer = auto\nwindow = windowed\nwidth = 1280\nheight = 720\npacing = clock\n");
    var window = new MainWindow(["--project", root], root,enableBackgroundActions:false);
    window.Show(); window.Width=1440;window.Height=810;
    var surface=window.Surface;surface.FrozenTime=5;surface.HdrSupported=surface.ArenaSupported=true;   // (every panel, as on Windows, whatever this test runs on)
    var restoreAfterGame=typeof(MainWindow).GetMethod("RestoreAfterGame",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
    surface.GameRunning=true;window.Hide();
    restoreAfterGame.Invoke(window,[normalExit,crashLog,root,true,DateTime.UtcNow]);
    Check(window.IsVisible&&window.WindowState==WindowState.Normal&&!surface.GameRunning&&!surface.StartingGame,"normal game exit restores the hidden launcher instead of closing it");
    Check(!surface.HasPrompt,"normal close such as Alt+F4 does not show a false crash warning");
    surface.GameRunning=true;window.Hide();
    restoreAfterGame.Invoke(window,[crashExit,crashLog,root,true,DateTime.UtcNow]);
    Check(window.IsVisible&&surface.HasPrompt&&!surface.GameRunning,"abnormal game exit restores the launcher with a crash popup");
    surface.Activate("modal:no");
    bool openedCrashLogs=false;
    var crashed=new GameEnd("The game stopped","Synthetic crash","");
    surface.ShowGameFailure(crashed,()=>openedCrashLogs=true);
    Check(surface.HasPrompt,"unexpected game exit opens a popup");
    surface.Activate("modal:no");
    Check(!surface.HasPrompt&&!openedCrashLogs,"Close dismisses the crash popup without opening logs");
    surface.ShowGameFailure(crashed,()=>openedCrashLogs=true);
    surface.Activate("modal:yes");
    Check(!surface.HasPrompt&&openedCrashLogs,"Open logs opens logs and dismisses the crash popup");
    Check(window.WindowDecorations==(OperatingSystem.IsWindows()?WindowDecorations.Full:WindowDecorations.None),"Windows uses native shell decorations while other platforms keep borderless mode");
    if(OperatingSystem.IsWindows())
    {
        Check(window.ExtendClientAreaToDecorationsHint&&window.ExtendClientAreaTitleBarHeightHint==0,"custom header uses the supported extended client area");
        var decoration=window.WindowDecorationsTheme?.Setters.OfType<Avalonia.Styling.Setter>().Single(setter=>setter.Property==Avalonia.Controls.Chrome.WindowDrawnDecorations.TemplateProperty).Value as Avalonia.Controls.Chrome.IWindowDrawnDecorationsTemplate;
        Check(decoration?.Build().Result.Overlay is Panel { IsHitTestVisible:false, Height:0 } overlay&&overlay.Children.Count==0,"custom chrome supplies an explicit empty caption template instead of falling back to standard buttons");
    }
    typeof(MainWindow).GetMethod("MinimizeWindow",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(window,null);
    Check(window.WindowState==WindowState.Minimized,"non-native platforms retain the normal minimize fallback");
    window.WindowState=WindowState.Normal;
    Check(surface.IsInstaller && surface.CurrentView=="installer:setup", "unbuilt projects open the original installer screen");
    string? screenshot = Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT");
    void Capture(string name)
    {
        surface.InvalidateVisual();
        using var frame=window.CaptureRenderedFrame();
        Check(frame!=null&&frame.PixelSize.Width==1440, "renders original artwork: "+name);
        if(screenshot!=null){Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,name+".png"));}
        using(var png=new MemoryStream()){frame!.Save(png);ReferenceImages.Compare(name,png.ToArray());}
    }
    void NarrowSetup(string name)
    {
        foreach(var (w,h) in new[]{(960,1040),(800,1000),(1280,720)})
        {
            window.Width=w;window.Height=h;surface.InvalidateVisual();
            using(var frame=window.CaptureRenderedFrame())if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,$"{name}-{w}x{h}.png"));
            var hits=((List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!).Where(x=>x.Id.Contains(':')&&!x.Id.StartsWith("win:")).ToList();
            Check(hits.Count>1&&hits.All(a=>a.R.Left>=0&&a.R.Right<=w&&a.R.Bottom<=h&&hits.All(b=>a.Id==b.Id||!System.Drawing.RectangleF.Inflate(a.R,-1,-1).IntersectsWith(b.R))),$"{name}: everything clickable stays in the window and clear of the rest at {w}x{h}");
        }
        window.Width=1440;window.Height=810;
    }
    Capture("installer-setup");
    ContainerChecks.Run(project);
    if(screenshot!=null)
    {
        surface.BeginInstall();surface.ReceiveInstallLine("CONTAINER? distrobox");surface.InvalidateVisual();
        using(var frame=window.CaptureRenderedFrame())frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"installer-container.png"));
        surface.Activate("modal:no");surface.EndInstall(130);surface.InvalidateVisual();
        using(var frame=window.CaptureRenderedFrame())frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"installer-container-no.png"));
    }
    {   // (stopped at the player's files: what is wrong, and the way back to the folders)
        surface.BeginInstall();
        surface.ReceiveInstallLine("[6/8] Your game files");
        surface.ReceiveInstallLine("ERROR: The game folder cannot be used. Problem: there is the game's update here, but not the game itself (its .nsp or .xci, or its program .nca): OpenSmash needs both in one folder. Copy the game's .nsp or .xci into this folder.");
        surface.EndInstall(1);
        Check(surface.StoppedAtFiles&&surface.InstallFailureInfo().Error.Contains("not the game itself"),"setup stopped at the game files: said, and known as that");
        Capture("installer-stopped-files");
        surface.Activate("act:back");
        Check(surface.CurrentView!="installer:build"&&!surface.IsInstalling,"setup stopped at the game files: the button leads to the folders: "+surface.CurrentView);
        surface.BeginInstall();
        surface.ReceiveInstallLine("[5/8] Python");surface.ReceiveInstallLine("ERROR: x");surface.EndInstall(1);
        Check(!surface.StoppedAtFiles,"setup stopped elsewhere: Resume stays first");
    }
    if(OperatingSystem.IsWindows())
    {   // (0.6.5: an antivirus took the program away, and the page said "Setup stopped (exit 0)")
        string Shown()=>(string)typeof(ClassicSurface).GetField("_errShown",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        surface.BeginInstall();surface.ReceiveInstallLine("[9/10] Build the game");
        surface.ReceiveInstallLine("the prebuilt runtime of v0.6.4 could not be put in place ([WinError 225] De bewerking is niet voltooid omdat het bestand een virus bevat): the runtime is compiled here");
        surface.ReceiveInstallLine("OSError: [WinError 225] De bewerking is niet voltooid");surface.EndInstall(0);
        Check(Shown()==OpenSmash.Core.Antivirus.Advice.Replace("{0}","build\\ssbu.exe"),"setup stopped by an antivirus: the file and what to do: "+Shown());
        Capture("installer-antivirus");
        surface.BeginInstall();surface.ReceiveInstallLine("[9/10] Build the game");surface.EndInstall(0);string said=surface.InstallFailureInfo().Error;
        Check(!said.Contains("exit")&&said.Contains("is not there"),"setup ended with 0 and no game: said in words: "+said);
    }
    NarrowSetup("installer-setup");
    surface.BeginInstall();
    string[] titles=["Check the tools","Install the Python packages","Your folders","Copy the game's program","The fonts: your firmware's","Connect your game data","Turn on your DLC","Take out the fighters","Build the game"];
    for(int n=0;n<titles.Length;n++)surface.ReceiveInstallLine($"[{n+1}/9] {titles[n]}");
    surface.ReceiveInstallLine("[-------------------------]  2% estimating the time left (writing the C code: synthetic_module, 54 of 101 modules)");
    Check(surface.CurrentView=="installer:build"&&surface.Progress>0 && surface.Progress<1,"installer progress uses real module counts and original step parser");
    surface.ReceiveInstallLine("[#------------------------]  4% about 25 min left (writing the C code: synthetic_module, 54 of 101 modules)");
    Check(((List<string>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_log",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!).Count(x=>x.Contains("synthetic_module"))==1,"the build log keeps only the newest of the console's bars");
    Capture("installer-build");
    NarrowSetup("installer-build");
    surface.BeginInstall();
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"plan\",\"steps\":[{\"id\":\"build\",\"title\":\"Build the game\",\"est_s\":100}]}");
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"build\",\"state\":\"start\"}");
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"progress\",\"id\":\"build\",\"done\":5,\"total\":10}");
    Check(surface.Progress>0 && surface.Progress<=.5,"installer consumes structured progress events as well as plain output");
    double previousProgress = surface.Progress;
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"progress\",\"id\":\"build\",\"done\":0,\"total\":100}");
    Check(surface.Progress==previousProgress,"nested operations do not reset overall progress");
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"build\",\"state\":\"done\"}");
    Check(surface.Progress>=previousProgress && surface.Progress<1,"100 percent waits for game-ready completion");
    {   // (the shaders' question: a minute, then Low, once; and none left when the setup ends)
        var answers=new List<string>();Action<string> note=answers.Add;surface.InputRequested+=note;
        surface.ReceiveInstallLine("SHADER_PRIORITY?");
        surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(30));
        Check(surface.HasPrompt&&answers.Count==0,"the shaders' question waits half a minute");
        Capture("installer-shaders");
        surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(61));surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(62));
        Check(!surface.HasPrompt&&answers.SequenceEqual(["low"]),"the shaders' question: Low by itself after a minute, once");
        surface.ReceiveInstallLine("SHADER_PRIORITY?");surface.EndInstall(1);surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(61));
        Check(!surface.HasPrompt&&answers.Count==1,"the shaders' question goes when the setup ends");
        surface.InputRequested-=note;
    }
    Check(surface.IsInstaller,"failed installation stays in installer for resume");
    Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!);File.WriteAllText(project.GameExecutable,"synthetic fixture");
    surface.Navigate("setup");surface.SetProject(project);
    Check(!surface.IsInstaller&&surface.CurrentView=="play","built projects open the regular launcher");
    surface.FrozenTime=10;
    Capture("launcher-play-first");
    foreach(string mode in new[]{"mods","vanilla"})
    {
        surface.InvalidateVisual();
        using(var frame=window.CaptureRenderedFrame()){}
        var hits=(List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface)
            .GetField("_hits",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        var minimize=hits.Single(hit=>hit.Id=="min").R;
        Check(hits.Where(hit=>hit.Id.StartsWith("nav:")).All(hit=>hit.R.Right<minimize.Left),
            mode+": header navigation leaves the minimize button clear");
    }
    // Play in the header opens its page and starts nothing; the cards start the game.
    string? asked=null;surface.ActionRequested+=Asked;void Asked(string id){if(id is "play" or "arena:install")asked=id;}
    surface.Navigate("mods");surface.Activate("nav:play");
    Check(surface.CurrentView=="play"&&asked==null,"Play opens the Play page without starting the game");
    surface.FrozenTime=14;Capture("launcher-play");
    void Key(Avalonia.Input.Key key){surface.RaiseEvent(new Avalonia.Input.KeyEventArgs{RoutedEvent=Avalonia.Input.InputElement.KeyDownEvent,Key=key});}
    string Playing()=>(string)surface.GetType().GetField("_playOpen",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
    surface.Activate("play:open:vanilla");Check(asked==null,"a panel opens its own menu and starts nothing");
    surface.FrozenTime=16;Capture("launcher-play-menu");
    Key(Avalonia.Input.Key.Down);Key(Avalonia.Input.Key.Enter);Check(Playing()=="vanilla/room","the arrows and Enter reach a menu's choices");Key(Avalonia.Input.Key.Escape);
    Key(Avalonia.Input.Key.Escape);surface.Activate("play:open:mods");Key(Avalonia.Input.Key.Enter);Check(asked=="play"&&surface.LaunchMode=="mods","Esc goes back to the panels; Modded and Enter plays with mods");asked=null;
    surface.Activate("play:back");
    surface.Activate("play:vanilla");Check(asked=="play"&&surface.LaunchMode=="vanilla"&&File.ReadAllText(project.PathIn("build","launch_mode.txt")).Trim()=="vanilla","Play vanilla starts without mods and is remembered");
    asked=null;surface.Activate("play:mods");Check(asked=="play"&&surface.LaunchMode=="mods","Play modded starts with mods");
    asked=null;surface.Activate("play:vanilla:room");Check(asked==null&&Playing()=="vanilla/room"&&surface.LaunchMode=="mods","VANILLA's Private room opens its menu, Play's choice kept");
    surface.Activate("play:mods:room");Check(asked==null&&Playing()=="mods/room","MODDED's Private room opens its own");
    surface.PrivatePlay=new();surface.PrivatePlayMods=false;Check(surface.LaunchMode=="vanilla","a VANILLA private room starts without mods");
    surface.PrivatePlayMods=true;Check(surface.LaunchMode=="mods","a MODDED private room starts with mods");surface.PrivatePlay=null;
    asked=null;surface.ArenaSupported=false;surface.Activate("play:arena");Check(asked==null,"SSBU Arena is not opened on a system without it");
    surface.Navigate("play");surface.FrozenTime=19;Capture("launcher-play-no-arena");Check(((List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!).Any(hit=>hit.Id=="play:open:arena"),"Ranked is on the Play page where SSBU Arena does not run too");
    surface.ArenaSupported=true;surface.ActionRequested-=Asked;
    surface.FrozenTime=10;
    surface.Navigate("play");surface.FrozenTime=14;surface.GameRunning=true;surface.StartingGame=true;Capture("launcher-starting");
    Check(surface.StartingGame,"Play exposes the Starting game state while readiness is pending");
    surface.GameRunning=false;surface.StartingGame=false;
    surface.Navigate("settings");surface.FrozenTime=15;
    surface.ChangeSetting("volume","45");surface.ChangeSetting("window","borderless");
    Check(surface.GetSetting("volume")=="45"&&File.ReadAllText(project.ConfigFile("display.ini")).Contains("volume = 45"),"original settings controls persist game configuration");
    Capture("launcher-settings");
    ShaderGateDesktopChecks.Run(window,project,Check,Capture);
    // (the tabs by name: Game, Display & Graphics, Controls, Online, Manage Install's Update and Storage)
    var tabNames=((Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settingsTabs",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!)
        .Cast<object>().Select(t=>(string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
    foreach(var (tabName,name) in new[]{("Display & Graphics","graphics"),("Controls","controllers"),("Online","online"),("Update","update"),("Storage","storage")})
    {
        int tab=Array.IndexOf(tabNames,tabName);if(tab<0)continue;
        if(tabName=="Storage")surface.SetStorageResult("Synthetic storage fixture: game files stay on this computer.");
        if(tabName=="Storage")surface.SaveDiskSupported=true;   // (the Windows reference has the row; macOS has none)
        surface.Activate("tab:"+tab);Capture("launcher-settings-"+name);
        if(tabName!="Storage")continue;
        StorageChecks.Run(window,project,Check,Capture);
    }
    // (the Window dropdown open on Display & Graphics: the settings page's dropdown list, as the original reference)
    var settingKeys=((Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settings",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!)
        .Cast<object>().Select(t=>(string)t.GetType().GetField("Key")!.GetValue(t)!).ToArray();
    string windowRow="set:"+Array.IndexOf(settingKeys,"window");
    surface.Activate("tab:"+Array.IndexOf(tabNames,"Display & Graphics"));surface.Activate(windowRow);surface.FrozenTime=16;
    var hover=(Dictionary<string,float>)surface.GetType().GetField("_hov",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;hover[windowRow]=1;hover[windowRow+":dd"]=1;
    Capture("launcher-settings-dropdown");surface.Activate(windowRow);
    Check(OpenSmash.Visuals.ClassicSurface.MarketplaceHtml().Contains("invokeCSharpAction(JSON.stringify(value))"),"original marketplace page uses the portable host transport");
    surface.SetMods("{\"mods\":[{\"name\":\"example\",\"gamebanana\":\"123\",\"enabled\":false}]}");
    Check(surface.InstalledModIds.Contains("123"),"marketplace recognizes installed mods even when switched off");
    surface.SetMods("{\"mods\":[{\"name\":\"bell\",\"gamebanana_item\":\"Sound/123\",\"enabled\":true}]}");
    Check(surface.InstalledModIds.SequenceEqual(["Sound/123"]),"a sound is not taken for the mod with its number");
    surface.SetMods("{\"mods\":[{\"name\":\"example\",\"gamebanana\":\"123\",\"enabled\":false}]}");
    string savedMods=surface.SavedModsFile(project),savedA=Path.Combine(root,"mods","Saved A"),savedB=Path.Combine(root,"mods","Saved B");
    string[] Rows(){var rows=new List<string>();for(int i=0;surface.ModNames(i).Length>0;i++)rows.AddRange(surface.ModNames(i));return rows.Order().ToArray();}
    Directory.CreateDirectory(savedA);Directory.CreateDirectory(Path.GetDirectoryName(savedMods)!);
    File.WriteAllText(savedMods,"{\"mods\":[{\"name\":\"Saved A\",\"gamebanana\":\"77\"},{\"name\":\":code_patches\"}]}");
    surface.SetProject(project);
    Check(surface.InstalledModIds.Contains("77")&&Rows().Contains("Saved A"),"mods list shows the last status at once, before Python answers");
    Directory.CreateDirectory(savedB);surface.SetProject(project);
    Check(!surface.InstalledModIds.Contains("77")&&Rows().SequenceEqual(new[]{"Saved A","Saved B"}),"a saved list that no longer matches the folders falls back to their names, with rows");
    Directory.Delete(savedA);Directory.Delete(savedB);File.Delete(savedMods);

    surface.FrozenTime=15;surface.Navigate("mods");surface.SetMods("{\"mods\":[]}");surface.FrozenTime=20;
    Capture("launcher-mods");
    surface.ShowSharePrompt();surface.FrozenTime=21;Capture("launcher-share");surface.Activate("share_prompt:cancel");
    // Share mods: each of the box's buttons asks for its own action and closes the box (ModDialogs.cs)
    foreach(var (button,action) in new[]{("copy","mods:copycode"),("share","mods:export"),("paste","mods:pastecode"),("install","mods:import")})
    {
        string? shared=null;void Shared(string id){if(id.StartsWith("mods:")&&id!="mods:refresh")shared=id;}
        surface.ActionRequested+=Shared;surface.ShowSharePrompt();surface.Activate("share_prompt:"+button);surface.ActionRequested-=Shared;
        Check(shared==action&&!surface.HasPrompt,"share mods: "+button+" asks for "+action+" and closes the box");
    }
    surface.ShowModCheck("No file is changed by two turned-on mods.\n\nEvery GameBanana mod is up to date.",[]);surface.FrozenTime=22;Capture("launcher-check");surface.Activate("check_prompt:close");surface.FrozenTime=20;
    // the Mods page's search and its ALL / ON / OFF / WARNINGS (ClassicDetails.cs, ModGroups.cs): made-up mods
    surface.SetMods("{\"mods\":[{\"name\":\"blue-suit\",\"title\":\"Blue Suit\",\"enabled\":true,\"author\":\"Ann\"},{\"name\":\"night-stage\",\"title\":\"Night Stage\",\"enabled\":false,\"online\":\"unsafe\"},{\"name\":\"pack-a\",\"group\":\"pack\",\"group_title\":\"Stage Pack\",\"part\":\"Dawn\",\"enabled\":true},{\"name\":\"pack-b\",\"group\":\"pack\",\"group_title\":\"Stage Pack\",\"part\":\"Dusk\",\"enabled\":false}]}");
    string[] Found()=>Rows().Distinct().ToArray();
    void TypeText(string text)=>surface.RaiseEvent(new Avalonia.Input.TextInputEventArgs{RoutedEvent=Avalonia.Input.InputElement.TextInputEvent,Text=text});
    Check(Found().Length==4,"mods search: every mod is listed before a letter is typed");
    surface.FrozenTime=24;Capture("launcher-mods-list");surface.FrozenTime=20;
    {   // (the keys on the Mods page: the actions are one row of tiles, the list is under them)
        int Picked()=>(int)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_sel",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        void Go(Avalonia.Input.Key key)=>surface.RaiseEvent(new Avalonia.Input.KeyEventArgs{RoutedEvent=Avalonia.Input.InputElement.KeyDownEvent,Key=key,Source=surface});
        string At(){surface.InvalidateVisual();window.CaptureRenderedFrame()?.Dispose();return (string)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_modBar",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;}
        surface.Navigate("play");At();surface.Navigate("mods");
        Check(At()==""&&Picked()==2,"mods keys: the page opens on its first mod");
        Go(Avalonia.Input.Key.Up);Check(At()=="modshow:all","mods keys: Up from the first mod goes to the line over the list");
        Go(Avalonia.Input.Key.Left);Check(At()=="modfind","mods keys: Left there goes to the search");
        Go(Avalonia.Input.Key.Up);Check(At()==""&&Picked()==0,"mods keys: Up again goes to the actions");
        Go(Avalonia.Input.Key.Right);Check(Picked()==1,"mods keys: Right goes to the next action");
        Go(Avalonia.Input.Key.Down);Go(Avalonia.Input.Key.Down);Go(Avalonia.Input.Key.Down);Check(At()==""&&Picked()==3,"mods keys: Down goes through the line over the list to the mods");
        surface.Navigate("setup_modding");At();surface.Navigate("mods");Check(At()==""&&Picked()==3,"mods keys: back from Plugins, the mod chosen last is picked");
        typeof(OpenSmash.Visuals.ClassicSurface).GetField("_openDropdownKey",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(surface,"modpick:pack");
        Go(Avalonia.Input.Key.Escape);Check(surface.CurrentView=="mods","mods keys: Esc closes an open list of colors and stays on the page");
    }
    TypeText("blue");Check(Found().SequenceEqual(new[]{"blue-suit"}),"mods search: typing keeps the mods whose name holds the text");
    surface.Activate("modfind:clear");TypeText("ann");Check(Found().SequenceEqual(new[]{"blue-suit"}),"mods search: an author's name finds the mod");
    surface.Activate("modfind:clear");TypeText("dusk");Check(Found().SequenceEqual(new[]{"pack-a","pack-b"}),"mods search: a part's name keeps its whole group");
    surface.Activate("modfind:clear");Check(Found().Length==4,"mods search: its x brings every mod back");
    surface.Activate("modshow:on");Check(Found().SequenceEqual(new[]{"blue-suit","pack-a","pack-b"}),"mods filter: ON keeps the mods on and a group with a part on");
    surface.Activate("modshow:off");Check(Found().SequenceEqual(new[]{"night-stage","pack-a","pack-b"}),"mods filter: OFF keeps the mods off and a group with a part off");
    surface.Activate("modshow:warn");Check(Found().SequenceEqual(new[]{"night-stage"}),"mods filter: WARNINGS keeps the mods with a warning");
    TypeText("zzz");Check(Found().Length==0,"mods search: no row when nothing fits");
    surface.Navigate("play");surface.Navigate("mods");Check(Found().Length==4,"mods search: the text and the filter do not outlive the page");
    surface.SetMods("{\"mods\":[]}");surface.FrozenTime=20;

    surface.Navigate("play");surface.FrozenTime=30;
    var prompt=surface.ShowNewMods(["Synthetic mod"]);surface.FrozenTime=31;Capture("launcher-new-mod");
    surface.Activate("nav:play");Check(!prompt.IsCompleted,"new-mod prompt blocks background actions");
    surface.Activate("newmods:build");Check(prompt.Result=="enable","original new-mod button enables the discovered mod");
    prompt=surface.ShowPluginPrompt(true,"Synthetic moveset has a new plugin file. Refresh rebuilds just that plugin, not the game.");surface.FrozenTime=32;Capture("launcher-plugin-refresh");surface.Activate("plugin_prompt:build");Check(prompt.Result=="refresh","refresh prompt routes to DLL-only rebuild");
    prompt=surface.ShowPluginPrompt(false,"Synthetic plugin was added. Update once so it can run.");surface.FrozenTime=33;Capture("launcher-plugin-update");surface.Activate("plugin_prompt:build");Check(prompt.Result=="build","update prompt routes to game relink");
    prompt=surface.ShowRebuildPrompt();surface.FrozenTime=34;Capture("launcher-rebuild");surface.Activate("rebuild_prompt:refresh");Check(prompt.Result=="refresh","manual rebuild retains original refresh/update choice");
    prompt=surface.ShowShaderPrompt();surface.FrozenTime=35;Capture("launcher-shader-prompt");surface.Activate("shader_prompt:later");Check(prompt.Result=="later","unfinished shaders can be postponed");
    Check(surface.UpdatePromptEnabled,"update notifications default to enabled with no preference file");
    surface.SetUpdateResult("available","Synthetic update available.");prompt=surface.ShowUpdatePrompt();surface.FrozenTime=36;Capture("launcher-update-prompt");surface.Activate("update_prompt:dont");surface.Activate("update_prompt:later");Check(prompt.Result=="later"&&!surface.UpdatePromptEnabled,"original update opt-out persists in project configuration");
    var importChoice=surface.ChooseModImport();surface.Activate("modal:mid");Check(importChoice.Result=="link","Add mod preserves symbolic-link option");
    importChoice=surface.ChooseModImport();surface.FrozenTime=36.5;Capture("launcher-add-mod");surface.Activate("modal:also");Check(importChoice.Result=="copy","Add mod takes a folder");
    importChoice=surface.ChooseModImport();surface.Activate("modal:yes");Check(importChoice.Result=="file","Add mod takes a downloaded file");
    surface.Navigate("play");surface.PluginBuildActivity(true,"Compiling plugin 42%, about 3 min left");surface.FrozenTime=37;Capture("launcher-plugin-progress");surface.PluginBuildActivity(false);

    surface.FrozenTime=20;surface.Navigate("mods_browser");surface.FrozenTime=25;Capture("launcher-marketplace-heading");surface.Activate("nav:back");
    Check(surface.CurrentView=="mods_home","marketplace Back returns to the Mods menu");
    surface.FrozenTime=20;surface.Navigate("setup_modding");surface.FrozenTime=25;Capture("launcher-plugins");
    {   // (what a download says stands on the page in words; the log only opens when it is asked for)
        void Frame(double at){surface.FrozenTime=at;surface.InvalidateVisual();using var drawn=window.CaptureRenderedFrame();}
        surface.PluginActivity(true);surface.PluginActivity(true,"libsmashline_hook.nro 2.1: fetched");surface.PluginActivity(false,"Check your internet connection, then try again.",true);
        Frame(26);Capture("launcher-plugins-stopped");
        Key(Avalonia.Input.Key.Down);Frame(27);Check((string?)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_help",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)=="See what the download wrote.","plugins: Down picks the log button");
        Key(Avalonia.Input.Key.Enter);Frame(28);Check(surface.HasPrompt,"plugins: the log opens in a box");Capture("launcher-plugins-log");
        surface.Activate("modal:yes");Frame(29);Check(!surface.HasPrompt,"plugins: the log closes again");
    }
    surface.Navigate("play");surface.FrozenTime=30;surface.InvalidateVisual();using(var frame=window.CaptureRenderedFrame()){}
    // Avalonia reads DrawImage's source rect in pixels; a DPI-scaled frame was cropped and magnified on a 175% monitor.
    var frameDpi=((OpenSmash.Visuals.WindowFrame)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_frame",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!).Pixels.Dpi;
    Check(frameDpi==new Vector(96,96),"the launcher frame is drawn 1:1 at every monitor scaling");
    {   // (the header's Settings, wherever it is)
        var hits=(List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_hits",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        var link=hits.Single(hit=>hit.Id=="nav:settings").R;var at=new Avalonia.Point(link.X+link.Width/2,link.Y+link.Height/2);
        window.MouseDown(at,Avalonia.Input.MouseButton.Left);window.MouseUp(at,Avalonia.Input.MouseButton.Left);
    }
    Check(surface.CurrentView=="settings","header hit targets navigate through real pointer events");
    {
        var settingRows=(Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settings",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        int gameRow=-1;for(int i=0;i<settingRows.Length;i++)if((string?)settingRows.GetValue(i)!.GetType().GetField("Key")!.GetValue(settingRows.GetValue(i))=="game_files")gameRow=i;
        string? requested=null;void Seen(string id)=>requested=id;surface.ActionRequested+=Seen;
        surface.Navigate("settings");surface.Activate($"set:{gameRow}");surface.ActionRequested-=Seen;
        Check(gameRow>=0&&requested=="settings:game","Settings offers changing a built game's files");
        surface.Navigate("setup");
        Check(surface.IsInstaller&&surface.CurrentView=="installer:setup","changing the game files reopens setup for a built game");
        {   // game files an update left unconfirmed: told once after the install, and under the buttons of this page
            string list=project.PathIn("dump","modules","romfs.unverified.txt");
            void Shot(string name){surface.InvalidateVisual();using var frame=window.CaptureRenderedFrame();if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,name+".png"));}
            bool Noted()=>(bool)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_unconfirmed",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
            surface.SayUnconfirmed();Check(!surface.HasPrompt&&!Noted(),"no word about unconfirmed game files when all are confirmed");
            Directory.CreateDirectory(Path.GetDirectoryName(list)!);File.WriteAllText(list,"613780 0x257650000\n");
            surface.SayUnconfirmed();Check(surface.HasPrompt&&Noted(),"unconfirmed game files are told after the install");
            Shot("unconfirmed-told");
            surface.Activate("modal:yes");surface.SayUnconfirmed();Check(!surface.HasPrompt&&Noted(),"told once, and the game files' page goes on saying it");
            Shot("unconfirmed-page");OpenSmash.Launcher.UiLocale.Select("de");Shot("unconfirmed-page-de");OpenSmash.Launcher.UiLocale.Select("en");
            File.Delete(list);surface.SayUnconfirmed();Check(!surface.HasPrompt&&!Noted(),"and no longer once they are confirmed");
        }
        surface.Activate("act:home");
        Check(!surface.IsInstaller&&surface.CurrentView=="settings","setup opened from Settings leads back there");
    }
    surface.SetProject(project,forceInstaller:true);
    Check(surface.IsInstaller,"explicit installer mode still opens setup for built projects");
    window.Close();
    var firstRun=new MainWindow(["--first-run"],root,enableBackgroundActions:false);
    firstRun.Show();firstRun.Width=1440;firstRun.Height=810;var onboarding=firstRun.Surface;onboarding.FrozenTime=5;
    Check(onboarding.IsFirstRun,"a standalone first run opens location selection before the installer");
    string sampleParent=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Games");
    onboarding.SetBootstrapParent(sampleParent);
    Check(onboarding.BootstrapTarget==Path.Combine(sampleParent,"OpenSmash"),"first-run location always shows the OpenSmash child folder");
    using(var frame=firstRun.CaptureRenderedFrame()){Check(frame!=null,"renders the styled first-run location screen");if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"bootstrap-choose.png"));}
    onboarding.StartBootstrap();onboarding.BootstrapProgress(new BootstrapProgress("download",25,100));
    using(var frame=firstRun.CaptureRenderedFrame()){Check(frame!=null,"renders first-run download progress");if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"bootstrap-download.png"));}
    onboarding.FinishBootstrap("Synthetic connection failure. Retry the download.");
    using(var frame=firstRun.CaptureRenderedFrame()){Check(frame!=null,"renders retryable first-run errors");if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"bootstrap-error.png"));}
    firstRun.Close();
    var moved=new MainWindow([],empty,enableBackgroundActions:false);
    Check(moved.Surface.IsFirstRun,"moving the launcher to an empty folder shows download setup, regardless of working directory");moved.Close();
    var local=new MainWindow([],root,enableBackgroundActions:false);
    Check(local.Surface.CurrentView=="play","placing the launcher beside a built game shows the regular launcher");local.Close();
    string fresh=Path.Combine(root,"new-project");Directory.CreateDirectory(Path.Combine(fresh,"runtime"));Directory.CreateDirectory(Path.Combine(fresh,"tools"));File.WriteAllText(Path.Combine(fresh,"tools","os_mods.py"),"");
    var unbuilt=new MainWindow([],fresh,enableBackgroundActions:false);
    Check(unbuilt.Surface.CurrentView=="installer:setup","placing the launcher beside an unbuilt project shows the installer");unbuilt.Close();
    ChangeChecks.Controller(root);
    UpstreamChecks.Run(root);
    LookChecks.Run(root);
    MoveChecks.Run(root);
    WindowChecks.Run(root);ScreenEdgeChecks.Run(root);TouchChecks.Run(root);
    RandomChecks.Run(root);
    StabilityChecks.Run(root);
    StressChecks.Run(root);
    SettingsChecks.Run(root);
    OptionEdgeChecks.Run(root);
    RowStateChecks.Run(Directory.CreateDirectory(Path.Combine(root,"row-states")).FullName);   // (its own folder: it leaves Window mode and Complete save changed, and the next checks count rows)
    CantUseChecks.Run(root);   // (its own folder there)
    OldLauncherChecks.Run(root);
    DlcChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    RemapChecks.Run(root);
    CommunityChecks.TestLabel(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    StickChecks.Run(root);
    KeyboardChecks.Run(root);
    PadMenuChecks.Run(root);
    PadFaultChecks.Run(root);
    OddPadChecks.Run(root);
    PadSignChecks.Run(root);
    StartSignChecks.Run(root);
    SameEverywhereChecks.Run(root);
    BrowseChecks.Run(root,null);
    DownloadsChecks.Run(root,null);
    ProgressChecks.Run(root,null);
    PlayPadChecks.Run(root);
    CardsEverywhereChecks.Run(root);
    ComfortChecks.Run(root);
    PlayTriesChecks.Run(root);
    PlayTriesChecks.Starts(root);
    PadTourChecks.Run(root,"tasks");   // (the walk over every page takes minutes: --pad-tour)
    SetupChecks.Run(root);
    {   // (a folder of its own outside the run's: that one is an OpenSmash itself, and these look for one around a chosen folder)
        string own=Directory.CreateTempSubdirectory("opensmash-odd-files-").FullName;
        try{OddFilesChecks.Run(own);}finally{Directory.Delete(own,true);}
    }
    SetupPadChecks.Run(root);
    CommunityChecks.Run(root);
    CommunityChecks.Render(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    NoticeChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    ProfileChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    ReplayPageChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    NewsChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    ArenaChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    HdrChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    FeelChecks.Run(root);
    MenuFeelChecks.Run(root);
    AccessChecks.Run(root);
    NewPlayerChecks.Run(root);NewPlayerChecks.NoController(root);
    SoundPlayerChecks.Run();
    Task.Run(() => GameSoundChecks.Run(root)).GetAwaiter().GetResult();   // (away from the window's thread, which waits here)
    VoiceChecks.Run();
    ModsChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    PresetChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    PlayRoomChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    OddRoomChecks.Run(Directory.CreateDirectory(Path.Combine(root,"odd-rooms")).FullName);
    WindowFrameChecks.Run(root);
    PageChangeChecks.Run(Directory.CreateDirectory(Path.Combine(root,"page-change-checks")).FullName);
    PaceChecks.Run(root);
    StartChecks.Run(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    AccountChecks.Run(root,fixture);
    OfflineChecks.Run(root);
    AccountChecks.Region(root);
    RoomsChecks.Run(root);
    PlaceEdgeChecks.Run(Directory.CreateDirectory(Path.Combine(root,"places")).FullName);
    LayoutDateChecks.Run(Directory.CreateDirectory(Path.Combine(root,"layout-dates")).FullName);
    LongRunChecks.Run(Directory.CreateDirectory(Path.Combine(root,"long run")).FullName);
    SetupReportChecks.Run(root);   // (v0.5.5)
    Console.WriteLine("All desktop launcher checks passed.");
}
finally
{
    // Release any owned startup fixture before removing its unique test folder.
    if(Directory.Exists(root)){File.WriteAllText(Path.Combine(root,"game-survived.txt.release"),"");await Task.Delay(150).ConfigureAwait(false);}
    // root is a freshly-created, unique temp directory owned only by this test. (2026-12-20) A helper the checks started can
    // still hold a folder for a moment on Windows: a few tries, then left to the OS, so that a failure above is the one shown
    // (an IOException here used to replace it).
    for(int attempt=0;Directory.Exists(root);attempt++)
    {
        try{Directory.Delete(root, recursive: true);}
        catch(IOException e) when(attempt<9){await Task.Delay(300).ConfigureAwait(false);_=e;}
        catch(IOException e){Console.WriteLine("note: test folder left behind: "+e.Message);break;}
        catch(UnauthorizedAccessException e){Console.WriteLine("note: test folder left behind: "+e.Message);break;}
    }
}
