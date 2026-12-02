using System.Windows.Forms;

namespace OpenSmash.Launcher;

public partial class LauncherForm
{
    // Competitive (SSBU_COMPETITIVE=1, runtime/hle_competitive.c): this start only, never saved, and without the user's mods, only the six-stage mod (os_mods.py competitive; the
    // handshake hash does not cover mod data, and the stage list is not part of the rules). Hidden from players until the competitive stage list is in: the Play page
    // shows the card only with OPENSMASH_COMPETITIVE_PREVIEW=1 in the launcher's environment.
    static readonly Dictionary<string, string> CompetitiveEnv = new() { ["SSBU_COMPETITIVE"] = "1", ["SSBU_CODE_PATCHES"] = "0" };   // (code patches off: every competitive player runs the same game code)
    static bool CompetitivePreview => Environment.GetEnvironmentVariable("OPENSMASH_COMPETITIVE_PREVIEW") == "1";
    bool _competitivePlay;

    async void StartCompetitive()
    {
        if (Busy) return;
        if (YuzuGameRunning() || (_gameProcess != null && !_gameProcess.HasExited))
        {
            UiLocale.Message("Close the game first.", "OpenSmash");
            return;
        }
        string mode = _launchMode;
        _competitivePlay = true;
        _launchMode = "vanilla";   // (not written to launch_mode.txt: Play stays as it was)
        _startingPlay = true;   // (the Play page stays shut while the start runs, as Host / Join does)
        Invalidate();
        try { await StartPlayCore(); }
        finally
        {
            _launchMode = mode;
            _competitivePlay = false;
            _startingPlay = false;
            Invalidate();
        }
    }
}
