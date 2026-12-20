// SPDX-License-Identifier: GPL-3.0-or-later
// "Save disk space" (on by default since 0.6.4) reads the game's data straight from the player's own game file
// (OpenSmash.Core GameSource.cs). When that file was moved, renamed or deleted, or its drive is not connected, the game
// could not read its data: the launcher says so at its start, before a game starts and in Verify game files, and asks
// where the file is now. The file picked is checked (the same game data) and the install's lines are pointed at it.
// Nothing is downloaded, set up or built again; with no file, the player is told to run the set-up.
using OpenSmash.Core;

namespace OpenSmash.Launcher;

public partial class LauncherForm
{
    bool _sourceAsking;

    /// <summary>true when every game file the data is read from in place is there (asked for and relinked if one is not);
    /// false when one is still missing: no game may start then.</summary>
    bool GameSourceReady(bool atStart = false)
    {
        List<string> missing;
        try { missing = GameSource.Missing(_repo); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        if (missing.Count == 0) return true;
        if (_sourceAsking) return false;
        _sourceAsking = true;
        try
        {
            foreach (string old in missing)
            {
                if (File.Exists(old)) continue;   // (back meanwhile: a drive connected)
                var answer = UiLocale.Message(this, GameSource.MissingText(new[] { old }) + "\n\nPick the file now?",
                                              "Game file not found", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes)
                {
                    if (!atStart) UiLocale.Message("The game can't start without its data file. Pick it from Verify game files, or run the set-up again.", "Game file not found");
                    return false;
                }
                if (!PickGameSource(old)) return false;
            }
            return GameSource.Missing(_repo).Count == 0;
        }
        finally { _sourceAsking = false; Invalidate(); }
    }

    /// <summary>the file dialog for where `old` is now; true when the install reads the file picked from now on</summary>
    bool PickGameSource(string old)
    {
        while (true)
        {
            using var d = new OpenFileDialog
            {
                Title = "Where is " + Path.GetFileName(old) + " now?",
                Filter = "Switch game files|*.xci;*.nsp;*.nca;*.xcz;*.nsz|All files|*.*",
                CheckFileExists = true,
                FileName = Path.GetFileName(old),
            };
            try
            {
                string dir = Path.GetDirectoryName(old) ?? "";
                if (dir != "" && Directory.Exists(dir)) d.InitialDirectory = dir;
            }
            catch (Exception e) when (e is ArgumentException or IOException) { }
            if (d.ShowDialog(this) != DialogResult.OK) return false;
            string why = GameSource.Fits(_repo, old, d.FileName);
            if (why == "")
            {
                try
                {
                    GameSource.Relink(_repo, old, d.FileName);
                    Updater.Log(_repo, "game data file relinked: " + old + " -> " + d.FileName);
                    UiLocale.Message("Found. The game reads its data from\n" + d.FileName + "\nfrom now on. Keep the file there.", "Game file found");
                    return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    UiLocale.Message("The install's files could not be written: " + e.Message, "Game file not found");
                    return false;
                }
            }
            if (UiLocale.Message(this, d.FileName + ": " + why + ".\n\nPick another file?", "Not the same game file",
                                 MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
        }
    }
}
