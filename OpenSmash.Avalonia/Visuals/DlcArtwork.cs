using System.Drawing;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

// Settings > DLC: how much DLC the game sees, and adding more (MainWindow.Dlc.cs). A card, a button under it and the main
// action in the corner, as Update and Storage (SettingsInstall.cs). The Windows launcher's page has a Refresh button too; here the list is read again when its file changes.
public sealed partial class ClassicSurface
{
    List<DlcList.Entry> _dlc = [];
    (string File, DateTime Stamp) _dlcRead;   // (the file _dlc was read from, and when that was written)
    string _dlcAnswer = "";                   // (what the last add did)
    bool _dlcFailed;
    internal bool DlcBusy { get; private set; }
    internal string DlcAnswer => _dlcAnswer;
    internal int DlcCount { get { ReadDlc(); return _dlc.Count; } }

    internal void BeginDlc() { DlcBusy = true; _dlcAnswer = ""; _dlcFailed = false; InvalidateVisual(); }
    internal void EndDlc(string answer, bool failed = false) { DlcBusy = false; _dlcAnswer = answer; _dlcFailed = failed; InvalidateVisual(); }

    void ReadDlc()
    {
        string file = Project == null ? "" : DlcList.File(Project.Root);
        DateTime stamp = default;
        try { if (file != "") stamp = File.GetLastWriteTimeUtc(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (_dlcRead == (file, stamp)) return;
        if (_dlcRead.File != file) { _dlcAnswer = ""; _dlcFailed = false; }   // (another project)
        _dlcRead = (file, stamp);
        _dlc = file == "" ? [] : DlcList.Read(file);
    }

    void PaintDlcSettings(Graphics g, int W, float x, float cw)
    {
        float s = _s, top = SettingsSide ? SideTop(W) : (W < TabsNarrow * s ? 184 : 172) * s, w = Math.Min(cw, 900 * s), bh = 46 * s; x += (cw - w) / 2;
        ReadDlc();
        int n = _dlc.Count; bool failed = _dlcFailed && !DlcBusy;
        string title = DlcBusy ? "Reading the DLC…" : failed ? "Could not read the DLC" : n == 0 ? "No DLC on" : n == 1 ? "1 DLC package on" : UiLocale.Format("{0} DLC packages on", n);
        var facts = new List<(string, string)>();
        if (n > 0) facts.Add(("Packages", DlcList.Ranges(_dlc.Select(e => e.Index))));
        string text = DlcBusy ? "" : _dlcAnswer != "" ? _dlcAnswer : n == 0
            ? "Add the DLC you dumped from your Switch: .nsp, .nsz or .xci files, or a folder of them. Nothing is copied." : "Got more? Add those files too. What is on stays on.";
        var st = PushIn(g, 0);
        float y = PaintInstallCard(g, x, top, w, "opt:more", title, facts.ToArray(), text, failed ? Color.FromArgb(255, 196, 40, 34) : null, DlcBusy ? "retry" : failed ? "opt:warn" : "opt:more") + 34 * s;
        PopFade(g, st);
        st = PushIn(g, 1);
        OptButton(g, "dlc:folder", "Add a folder", "folder", x + EdgeIn * s, y, Math.Min(250 * s, w - 2 * EdgeIn * s), bh, !DlcBusy);
        PopFade(g, st);
        _corner = ("dlc:files", DlcBusy ? "Reading…" : "Add DLC files", "add", !DlcBusy);
    }
}
