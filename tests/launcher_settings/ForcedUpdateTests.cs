// (0.6.0) The forced update's start screen (LauncherForm.ForcedUpdate.cs): its switch and what it says before the game's update.
using OpenSmash.Launcher;

static partial class Tests
{
    static void ForcedUpdateChecks()
    {
        Check(LauncherForm.ForcedUpdateSwitch(null) && LauncherForm.ForcedUpdateSwitch("") && LauncherForm.ForcedUpdateSwitch("1"), "forced update: on unless OPENSMASH_FORCED_UPDATE=0");
        Check(!LauncherForm.ForcedUpdateSwitch("0") && !LauncherForm.ForcedUpdateSwitch(" 0 "), "forced update: 0 turns it off");
        Check(LauncherForm.GameBuildNote("recompile", 12).Contains("about 12 min"), "forced update: the manifest's minutes are said at once");
        Check(LauncherForm.GameBuildNote("recompile", 0).Contains("about 10 min"), "forced update: a recompile without minutes says about 10 min");
        Check(LauncherForm.GameBuildNote("runtime", 0).Length > 0 && LauncherForm.GameBuildNote("none", 0).Length > 0, "forced update: a short update says so");
        Check(LauncherForm.GameBuildNote(null, 0) == "" && LauncherForm.GameBuildNote("weird", 5) == "", "forced update: nothing said without the field");
    }
}
