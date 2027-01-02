// What is on a page but cannot be used now: a grey button, a choice of Play, a row of Settings. It is a thing like the others: the
// pointer, the keys and a controller can stand on it (the arrows pass over Settings' rows), the help bar says why it cannot be used,
// a press is a refusal and not nothing, and a screen reader is told both (Readers.cs).
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // What was painted so in this frame, and why ("": the page says it already).
    readonly Dictionary<string, string> _cant = [];
    void AddCant(string id, string why, float x, float y, float w, float h) { _cant[id] = why; AddHit(id, x, y, w, h); }

    // Why a grey button cannot be pressed. (Play's choices: WhyNot in PlayArtwork.cs; Settings' rows: SettingsWhyOff.cs)
    string WhyCant(string id)
    {
        if (id == "act:install" && VerdictHere is { Ok: false } v) return v.Told;
        if (IsInstaller || id == "sticks:done") return "";   // (setup says it itself; the sticks: what to do is there)
        if (id.StartsWith("remap:") || id.StartsWith("sticks:")) return "Connect a controller.";
        if (id == "storage:shaders" && Project?.IsBuilt != true) return "Set up the game first";
        if (id == "prog:copy") return "No log output yet.";
        if (id == "prog:openlog") return "This task has not written a log file.";
        if (id == "prog:stop") return "This task cannot be stopped right now.";
        return GameRunning || RoomGameRunning ? "Close the game first." : "OpenSmash is busy: wait for it to finish.";
    }

    // The help bar, once the page is painted. (The corner's button comes after the bar, so it is asked for here.)
    void CantHelp()
    {
        if (_corner is { On: false } corner && !HasPrompt) _cant[corner.Id] = WhyCant(corner.Id);
        string at = _hover != "" || !_keys ? _hover : OnPadPage && !InColumn ? _remapFocus : "";
        if (_keys && at.StartsWith("set:")) return;   // (a row that the pointer was left on, while the arrows are on another)
        if (_cant.GetValueOrDefault(at, "") is { Length: > 0 } why) _help = OpenSmash.Launcher.UiLocale.Text(why);
    }
}
