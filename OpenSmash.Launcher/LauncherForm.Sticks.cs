using System.Drawing;
using System.Windows.Forms;

namespace OpenSmash.Launcher;

// Settings > Controls > Sticks > Calibrate (StickPage.cs), shown like the remap page: a page of real controls in the
// view's area. SDL is open only while the page is shown, so the game finds the pads free.
public partial class LauncherForm
{
    StickPage? _stickPage;

    void OpenSticks()
    {
        if (_stickPage == null)
        {
            _stickPage = new StickPage(_repo, () => new SdlPadSource(_buildDir, _repo)) { Visible = false };
            _stickPage.BackRequested += GoBack;
            Controls.Add(_stickPage);
        }
        GoView("sticks");
        _stickPage.Start();
    }

    void LeaveSticks()
    {
        if (_stickPage == null) return;
        _stickPage.Visible = false;
        _stickPage.Stop();
    }

    void PaintSticks(Graphics g, int width, int height)
    {
        PaintSectionHead(g, "05 / SETTINGS", "CALIBRATE STICKS");
        if (_stickPage == null) return;
        var bounds = new Rectangle((int)(Gutter * _s), (int)(212 * _s), width - (int)(2 * Gutter * _s), (int)(450 * _s));
        if (_stickPage.Bounds != bounds) { _stickPage.Bounds = bounds; _stickPage.LayoutPage(_s); }
        bool modal = _shaderPrompt || _pluginPrompt || _newModsPrompt || BootScreenOn || _rebuildPrompt || _sharePrompt || _checkModsPrompt;
        _stickPage.Visible = !modal;
    }
}
