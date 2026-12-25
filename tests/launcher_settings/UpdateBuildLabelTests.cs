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
        Check(LauncherForm.GameBuildWritesC(first), "update build: writing the game's C is seen");
        Check(!LauncherForm.GameBuildWritesC(mid) && !LauncherForm.GameBuildWritesC(runtime), "update build: compiling or linking alone is not a recompile");
        Check(LauncherForm.GameBuildLabel(27, mid, true) == "Recompiling the game — 27% · about 22 min left", "update build: recompile label with the time left");
        Check(LauncherForm.GameBuildLabel(6, longer, true) == "Recompiling the game — 6% · about 1 h 05 min left", "update build: hours kept");
        Check(LauncherForm.GameBuildLabel(97, runtime, false) == "Building the game — 97% · about 1 min left", "update build: a runtime-only build keeps its old words");
        Check(LauncherForm.GameBuildLabel(0, first, false) == "Building the game — 0%", "update build: no estimate yet, no time left");
        Check(LauncherForm.RecompileMessage.Contains("about 10 minutes"), "update build: the message says how long");
    }
}
