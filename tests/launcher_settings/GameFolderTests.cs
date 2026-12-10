// The setup window's game folder (InstallerForm.PickGameFolder, EmulatorGameDirs, GameEntries): Ryujinx's
// bis\user\Contents\registered exists on every PC Ryujinx ran on but never holds a game, so a folder Ryujinx's or
// yuzu's configuration lists, holding the game, is filled in before it (reports E73C5777).
using OpenSmash.Launcher;

static partial class Tests
{
    static void GameFolderChecks(string root)
    {
        string app = Path.Combine(root, "AppData");
        string ryuNand = Path.Combine(app, "Ryujinx", "bis", "user", "Contents", "registered");
        Directory.CreateDirectory(ryuNand);
        string games = Path.Combine(root, "My Games");
        Directory.CreateDirectory(Path.Combine(games, "Updates"));
        File.WriteAllText(Path.Combine(games, "Super Smash Bros. Ultimate [01006A800016E000][v0].nsp"), "");
        File.WriteAllText(Path.Combine(games, "Updates", "SSBU [01006A800016E800][v2031616].nsp"), "");
        File.WriteAllText(Path.Combine(app, "Ryujinx", "Config.json"),
            "{\"version\": 60, \"game_dirs\": [\"" + games.Replace("\\", "\\\\") + "\", \"Z:/gone\"]}");
        var dirs = InstallerForm.EmulatorGameDirs(app);
        Check(dirs.Contains(games), "game folder: Ryujinx's game_dirs read");
        Check(InstallerForm.GameEntries(games).Count() == 2, "game folder: the game and its update one level down");
        Check(!InstallerForm.GameEntries(ryuNand).Any(), "game folder: Ryujinx's own folder holds no game");
        var nand = new[] { ryuNand };
        Check(InstallerForm.PickGameFolder(dirs, nand) == games, "game folder: Ryujinx's game folder before its empty bis folder");
        Check(InstallerForm.PickGameFolder(new string[0], nand) == ryuNand, "game folder: the empty folder still when there is nothing else");

        string eden = Path.Combine(app, "eden");
        string edenNand = Path.Combine(eden, "nand", "user", "Contents", "registered");
        Directory.CreateDirectory(Path.Combine(edenNand, "000000000000000A"));
        File.WriteAllText(Path.Combine(edenNand, "000000000000000A", "0123456789abcdef0123456789abcdef.nca"), "");
        Directory.CreateDirectory(Path.Combine(eden, "config"));
        string other = Path.Combine(root, "Other Games");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "Some Other Game.xci"), "");
        File.WriteAllText(Path.Combine(eden, "config", "qt-config.ini"),
            "[UI]\n" + @"Paths\gamedirs\size=4" + "\n" + @"Paths\gamedirs\1\path=SDMC" + "\n" + @"Paths\gamedirs\4\path=" + other.Replace('\\', '/') + "\n");
        var both = InstallerForm.EmulatorGameDirs(app);
        Check(both.Contains(other) && !both.Contains("SDMC"), "game folder: qt-config.ini's game folders, not SDMC");
        Check(InstallerForm.PickGameFolder(new[] { other }, new[] { ryuNand, edenNand }) == edenNand,
              "game folder: an installed-content folder with content before a game folder of other games");
    }
}
