// A row of Settings that cannot be changed as things are is grey, and the arrows pass over it. With the mouse on it the help bar
// says why, in the words of the row it depends on (CantUse.cs).
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    string WhyOff(Setting s)
    {
        if (s.Key.StartsWith("arena")) return "Close SSBU Arena's game first.";
        switch (s.Key)
        {
            case "window_size": return "Only in windowed mode.";
            case "game_files" or "preload_shaders":
                return Project?.IsBuilt != true ? "Set up the game first" : GameRunning ? "Close the game first." : "OpenSmash is busy: wait for it to finish.";
            case "unlock_fighters": return "Complete save already unlocks them.";
            case "name" or "net_ping" or "online_delay":
                if (s.Key == "name" && AccountName != "") return "Your account's name is used while you are signed in.";
                return RoomMode ? "Not used in Yuzu rooms." : "Not used offline.";
            case "setup_reports": return "Only with crash reports on.";
            default: return "";
        }
    }
}
