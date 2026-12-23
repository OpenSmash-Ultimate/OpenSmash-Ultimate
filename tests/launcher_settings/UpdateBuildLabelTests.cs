// The load label of the build after an update (LauncherForm.NoteGameBuildLine): the build's own time left is kept, and a
// build that writes the game's C again says it recompiles the game (0.5.10: an update that writes the game's C again).
using OpenSmash.Launcher;

static partial class Tests
{
    static void UpdateBuildLabelChecks()
    {
        const string first = "[------------------------------]   0%  estimating the time left  (writing the C code: main, 1 of 106 modules)";
        const string mid = "[########----------------------]  27%  about 22 min left  (compiling the game: 20 of 1,608 files - a big one takes minutes)";
        const string longer = "[##----------------------------]   6%  about 1 h 05 min left  (writing the C code: nro, 40 of 106 modules)";
        const string runtime = "[#############################-]  97%  about 1 min left  (linking)";
        Check(LauncherForm.GameBuildRecompiles(first) && LauncherForm.GameBuildRecompiles(longer.Replace("nro,", "lua2cpp_mario,")), "update build: writing the game's C is seen");
        Check(LauncherForm.GameBuildRecompiles(mid) && LauncherForm.GameBuildRecompiles(mid.Replace("the game:", "subsdk0:")), "update build: compiling the game's files is seen");
        Check(!LauncherForm.GameBuildRecompiles(runtime) && !LauncherForm.GameBuildRecompiles(first.Replace("main,", "arcropolis,")), "update build: a link or a plugin alone is not a recompile");
        // (what 0.6.4-rc.2's update to rc.3 said, word for word: nothing of the game was compiled)
        foreach (string line in new[] { "[########----------------------]  28%  estimating the time left  (linking)", "[##############################] 100%  done",
                 "the game library is the one linked from these objects, and v0.6.4-rc.3's prebuilt runtime is in place: nothing else compiled or linked (1s)",
                 "  building the plugins into the game can take a while: do not start the game until this window says Done", "the mod plugins are translated; the game itself was left as it is" })
            Check(!LauncherForm.GameBuildRecompiles(line), "update build: a short update is not announced as a recompile: " + line);
        Check(LauncherForm.GameBuildLabel(27, mid, true) == "Recompiling the game — 27% · about 22 min left", "update build: recompile label with the time left");
        Check(LauncherForm.GameBuildLabel(6, longer, true) == "Recompiling the game — 6% · about 1 h 05 min left", "update build: hours kept");
        Check(LauncherForm.GameBuildLabel(97, runtime, false) == "Building the game — 97% · about 1 min left", "update build: a runtime-only build keeps its old words");
        Check(LauncherForm.GameBuildLabel(0, first, false) == "Building the game — 0%", "update build: no estimate yet, no time left");
        Check(LauncherForm.RecompileMessage(0).Contains("about 10 minutes") && LauncherForm.RecompileMessage(7).Contains("about 7 minutes"), "update build: the message says how long");
    }
}
