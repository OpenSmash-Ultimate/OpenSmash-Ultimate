using System.Reflection;
using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Browse mods with a controller, on the launcher's side: which of its buttons reach the page and as what, the hints that the page
// asks for, the fighters offered on the keyboard, and what the page is told about installed files. The page itself is not opened.
static class BrowseChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    // Linux with NVIDIA's driver (OpenSmash.Avalonia/Core/WebViewStart.cs): the web view gets its variable, what the launcher starts does not.
    static void Nvidia(string temporary)
    {
        Check(OpenSmash.Core.WebViewStart.Needed(true, null) && !OpenSmash.Core.WebViewStart.Needed(false, null) && !OpenSmash.Core.WebViewStart.Needed(true, "0") && !OpenSmash.Core.WebViewStart.Needed(true, ""),
              "browse: WebKit's other way is for NVIDIA's driver, and what the player set stays");
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(OpenSmash.Core.WebViewStart.Variable) != null) return;
        string driver = Path.Combine(temporary, "nvidia-version");
        Check(!OpenSmash.Core.WebViewStart.Prepare(driver), "browse: no such driver, nothing is set");
        File.WriteAllText(driver, "");
        string Child(bool game)
        {
            var said = new List<string>();
            Task.Run(() => OpenSmash.Core.ProcessRunner.Run(new OpenSmash.Core.Command("/bin/sh", ["-c", "echo \"it has ${" + OpenSmash.Core.WebViewStart.Variable + "-none}\""], temporary), said.Add, default, game: game)).GetAwaiter().GetResult();   // (Task.Run: waited for on the window's own thread, which its end would need)
            return string.Join(" ", said);
        }
        bool set = OpenSmash.Core.WebViewStart.Prepare(driver);
        try
        {
            Check(set && System.Runtime.InteropServices.Marshal.PtrToStringUTF8(getenv(OpenSmash.Core.WebViewStart.Variable)) == "1", "browse: the system's libraries read it");
            Check(Child(true) == "it has none" && Child(false) == "it has none", "browse: the game and the tools do not get it (" + Child(true) + ")");
        }
        finally { unsetenv(OpenSmash.Core.WebViewStart.Variable); }
    }
    [System.Runtime.InteropServices.DllImport("libc")] static extern IntPtr getenv(string name);
    [System.Runtime.InteropServices.DllImport("libc")] static extern int unsetenv(string name);

    /// <param name="pictures">a folder for pictures of the launcher around the page and of the keyboard with its offers, or null</param>
    public static void Run(string temporary, string? pictures)
    {
        Nvidia(temporary);
        string root = Path.Combine(temporary, "browse");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config", "skyline/plugins" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var project = new OpenSmash.Core.Project(root, OpenSmash.Core.Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720;
            var s = window.Surface; s.FrozenTime = 5;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            object? Get(string field) => typeof(ClassicSurface).GetField(field, any)!.GetValue(s);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, any)!.SetValue(s, value);
            string Hover() => (string)Get("_hover")!;
            PadMenuChecks.FakePads pads = new(); var told = new List<string>(); s.MarketplaceTold = told.Add;
            void Frame() { s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
            void Step(double t = 1 / 60.0) { s.FrozenTime += t; Frame(); s.PollMenuPads(); Frame(); }
            void Press(string control) { pads.Held.Add(control); Step(); pads.Held.Remove(control); Step(); }
            string Hints() => string.Join(",", s.Hints().Select(h => h.What));
            void With(PadDevice pad)
            {
                pads = new(); pads.List.Add(pad); s.PadSourceFactory = () => pads;
                typeof(ClassicSurface).GetMethod("DropMenuPads", any)!.Invoke(s, []);
                s.Navigate("mods_browser"); Set("_marketplaceReady", true); Set("_marketplaceSigns", ""); Step(.5); Step(); Step(); told.Clear();
            }

            void Picture(string name)
            {
                if (pictures == null) return;
                Directory.CreateDirectory(pictures); s.FrozenTime += 1; Frame(); using var picture = window.CaptureRenderedFrame(); picture!.Save(Path.Combine(pictures, name));
            }

            With(new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801"));
            Press("dpdown"); Check(told.Any(t => t.Contains("__osm.signs(") && t.Contains("aria-label=\\u0022RT\\u0022")) && told.Last().Contains("key('ArrowDown',true)"), "browse: the page is told the controller's signs with its first press");
            told.Clear(); Press("dpdown"); Check(told.Count == 1, "browse: and only then");
            foreach (var (control, call) in new[] { ("righttrigger", "jump(1)"), ("lefttrigger", "jump(-1)"), ("north", "act()"), ("start", "start()"), ("west", "find()"), ("south", "key('Enter',true)"), ("east", "key('Escape',true)") })
            { told.Clear(); Press(control); Check(told.Count == 1 && told[0].Contains("__osm." + call), $"browse: {control} is {call} ({string.Join(" ", told)})"); }

            s.MarketplacePad("Install", ""); Check(Hints() == "Select,Back,Install", "browse: the help bar says what the page asks for: " + Hints()); Picture("browse-install.png");
            s.MarketplacePad("Remove", "Clear"); Check(Hints() == "Select,Clear,Remove", "browse: an installed mod, with a search: " + Hints()); Picture("browse-remove.png");
            s.MarketplacePad("<b>x", "x"); Check(Hints() == "Select,Back", "browse: and nothing else: " + Hints());

            // installing with the upper button is asked first, and starts on Install; only a yes reaches the page
            void Ask(string id) { s.MarketplacePad("Install", ""); typeof(MainWindow).GetMethod("AskMarketplaceInstall", any)!.Invoke(window, [id, "Shadow Knight Marth", "22 MB"]); Step(.5); Step(); }
            Ask("742455"); Check(s.HasPrompt && Hover() == "modal:yes", "browse: Y asks before it installs, on Install (" + Hover() + ")"); Picture("browse-ask.png");
            told.Clear(); Press("east"); Check(!s.HasPrompt && !told.Any(t => t.Contains("sure")), "browse: back installs nothing");
            Ask("742455"); told.Clear(); Press("south"); Check(!s.HasPrompt && told.Any(t => t.Contains("__osm.sure(\"742455\")")), "browse: Install does: " + string.Join(" ", told));
            Ask("x\");alert(1"); Check(!s.HasPrompt, "browse: no question for an odd number");
            s.Navigate("mods"); Step(); Ask("742455"); Check(!s.HasPrompt, "browse: nor on another page"); s.Navigate("mods_browser"); Step(.5); Step(); Step();

            // the right stick, as far as it is pushed
            told.Clear(); pads.R = (0, 32000); Step(); Check(told.Count == 1 && told[0].Contains("stick(1)"), "browse: the right stick goes to the page: " + string.Join(" ", told));
            Step(); Step(); Check(told.Count == 1, "browse: once while it is held still"); Step(.3); Check(told.Count == 2, "browse: and again now and then, so that the page knows");
            pads.R = (0, -14000); Step(); Check(told[^1].Contains("stick(-0.35)"), "browse: half way is slower: " + told[^1]);
            pads.R = (0, 0); Step(); Step(); Check(told[^1].Contains("stick(0)") && told.Count == 4, "browse: let go, once");
            pads.R = (30000, 9000); Step(); Check(told.Count == 4, "browse: sideways is nothing"); pads.R = (0, 32000); Step(); s.Navigate("mods"); Step(); Check(told[^1].Contains("stick(0)"), "browse: another page lets it go"); pads.R = (0, 0); Step();

            // only the web view's own start is passed over, not another error of Windows
            static Exception? Thrown(Action what) { try { what(); return null; } catch (Exception e) { return e; } }
            Check(!ClassicSurface.IsWebViewStart(Thrown(() => throw new System.Runtime.InteropServices.COMException("x", unchecked((int)0x80004004)))!), "browse: an error from somewhere else is still an error");

            // Windows does not let the web view have the keyboard as the window comes back: the launcher stays open (it closed)
            foreach (var (no, what) in new[] { (0x80070718, "not enough quota"), (0x80040154, "class not registered") })
            {
                bool asked = false; var web = new BrowseView { PassingFocus = () => { asked = true; throw new System.Runtime.InteropServices.COMException(what, unchecked((int)no)); } };
                var error = Thrown(() => web.RaiseEvent(new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.GotFocusEvent)));
                Check(asked && error == null && web.IsFocused, $"browse: the web view without the keyboard ({what}) is no crash: asked {asked}, {error?.GetType().Name ?? "no error"}");
            }
            Check(((Func<Exception?>)(() => Thrown(() => new BrowseView { PassingFocus = () => throw new NullReferenceException() }.RaiseEvent(new Avalonia.Input.FocusChangedEventArgs(Avalonia.Input.InputElement.GotFocusEvent)))))() is NullReferenceException, "browse: a fault of the launcher's own there is still an error");

            // the keyboard on the screen offers fighters
            s.Navigate("mods_browser"); Step(); s.MarketplaceType(""); Step(); string[] Offers() => ((List<(string Id, System.Drawing.RectangleF R)>)Get("_hits")!).Where(h => h.Id.StartsWith("key:offer:")).Select(h => h.Id).ToArray();
            Check(s.BoardText == "" && Offers().Length == 0, "browse: the search opens the keyboard"); s.Activate("key:m"); s.Activate("key:a"); Step();
            Check(ClassicSurface.FightersFor("ma").SequenceEqual(["Mario", "Marth", "Dr. Mario", "Mega Man"]) && Offers().Length == 4, "browse: ma offers " + string.Join(", ", ClassicSurface.FightersFor("ma")));
            Check(ClassicSurface.FightersFor("fal").SequenceEqual(["Falco", "Captain Falcon"]) && ClassicSurface.FightersFor("").Length == 0 && ClassicSurface.FightersFor("mario").All(n => n != "Mario"), "browse: a later word counts too: " + string.Join(", ", ClassicSurface.FightersFor("fal")));
            Set("_hover", "key:3"); Press("dpup"); Check(Hover().StartsWith("key:offer:"), "browse: up from the numbers is on them (" + Hover() + ")"); Set("_hover", "key:offer:1"); Step();
            Set("_hover", "key:a"); Press("righttrigger"); Press("righttrigger"); Check(Hover() == "key:offer:1", "browse: the triggers go along them from any letter (" + Hover() + ")");
            Picture("browse-keyboard.png");
            told.Clear(); Press("south"); Check(s.BoardText == null && told.Any(t => t.Contains("type(\"Marth\")")), "browse: one of them is the search: " + string.Join(" ", told));

            // a GameCube controller: its two triggers change the page, the C-stick is the right stick
            With(new(4, "GameCube Controller Adapter", "gamecube", "030000007e0500003703000000016800"));
            Press("dpdown"); Check(told.Any(t => t.Contains("\"next\":\"\"") && t.Contains("aria-label=\\u0022X\\u0022")), "browse, GameCube: no signs for triggers that do something else");
            told.Clear(); pads.R = (0, 32000); Step(); Check(told[^1].Contains("stick(1)"), "browse, GameCube: the C-stick reaches the page"); pads.R = (0, 0); Step();

            // which files are here: a number in mods.json, and folders by their file
            s.SetMods("{\"mods\":[{\"name\":\"a\",\"gamebanana\":\"7\",\"file_id\":11},{\"name\":\"b\",\"gamebanana\":\"7\",\"file_id\":11},{\"name\":\"c\",\"gamebanana\":\"7\",\"file_id\":12},{\"name\":\"mine\"}]}");
            Check(s.InstalledModFiles.Count == 1 && s.InstalledModFiles["7"].SequenceEqual(["11", "12"]) && s.ModFoldersOf("7", "11").SequenceEqual(["a", "b"]) && s.ModFoldersOf("7", "").Length == 0, "browse: an update is for the folders of its old file");

            // the system's web view is not kept for good after the page is left (Marketplace.cs; here one that never started stands in for it)
            var rest = ClassicSurface.MarketplaceRest; ClassicSurface.MarketplaceRest = TimeSpan.FromMilliseconds(60);
            try
            {
                void Wait(int ms) { using var over = new CancellationTokenSource(ms); Avalonia.Threading.Dispatcher.UIThread.MainLoop(over.Token); }   // (timers go off only in the loop)
                bool Gone() { for (int i = 0; i < 200 && Get("_marketplace") != null; i++) Wait(50); return Get("_marketplace") == null; }   // (10 s at most: a busy PC is late with it)
                void Web() { Set("_marketplace", new Avalonia.Controls.NativeWebView()); s.Navigate("mods_browser"); }
                Web(); Wait(250); Check(Get("_marketplace") != null, "browse: the web view stays while the page is open");
                // (here the minute is a second: with 60 ms, a slow Mac came back after it was over)
                bool Counts() => Get("_marketplaceRest") is Avalonia.Threading.DispatcherTimer { IsEnabled: true };
                ClassicSurface.MarketplaceRest = TimeSpan.FromSeconds(1);
                s.Navigate("mods"); bool counted = Counts(); Wait(20); s.Navigate("mods_browser"); bool stopped = !Counts(); Wait(1500);
                Check(Get("_marketplace") != null, "browse: and when the page is back before a minute is over");
                Check(counted && stopped, $"browse: the minute begins when the page is left ({counted}), and coming back ends it ({stopped})");
                ClassicSurface.MarketplaceRest = TimeSpan.FromMilliseconds(60);
                s.OperationRunning = true; s.Navigate("mods"); Wait(250); Check(Get("_marketplace") != null, "browse: and while something is being installed");
                s.OperationRunning = false; Check(Gone(), "browse: a minute after the page was left it goes");
                Web(); s.Navigate("play"); Check(Gone(), "browse: and again the next time");
            }
            finally { ClassicSurface.MarketplaceRest = rest; }
        }
        finally { window.Close(); }
    }
}
