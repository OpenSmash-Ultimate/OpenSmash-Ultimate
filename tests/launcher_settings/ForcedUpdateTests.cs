// (0.6.0) The forced update's start screen (LauncherForm.ForcedUpdate.cs): its switch and what it says before the game's update.
using OpenSmash.Launcher;

static partial class Tests
{
    static void ForcedUpdateChecks()
    {
        Check(LauncherForm.ForcedUpdateSwitch(null) && LauncherForm.ForcedUpdateSwitch("") && LauncherForm.ForcedUpdateSwitch("1"), "forced update: on unless OPENSMASH_FORCED_UPDATE=0");
        Check(!LauncherForm.ForcedUpdateSwitch("0") && !LauncherForm.ForcedUpdateSwitch(" 0 "), "forced update: 0 turns it off");
        Check(LauncherForm.GameBuildNote("recompile", 12, true).Contains("about 12 min"), "forced update: the manifest's minutes are said when the build compiles the game");
        Check(LauncherForm.GameBuildNote("recompile", 0, true).Contains("about 10 min"), "forced update: a recompile without minutes says about 10 min");
        string before = LauncherForm.GameBuildNote("recompile", 12, false);
        Check(before.Length > 0 && !before.Contains("12") && !before.Contains("recompiles the game once"), "forced update: before that no minutes are promised");
        Check(LauncherForm.GameBuildNote("runtime", 0, true).Contains("recompiles the game once") && LauncherForm.GameBuildNote(null, 0, true).Contains("recompiles the game once"), "forced update: the build is believed, not the release");
        Check(LauncherForm.GameBuildNote("runtime", 0, false).Length > 0 && LauncherForm.GameBuildNote("none", 0, false).Length > 0, "forced update: a short update says so");
        Check(LauncherForm.GameBuildNote(null, 0, false) == "" && LauncherForm.GameBuildNote("weird", 5, false) == "", "forced update: nothing said without the field");
    }
}
