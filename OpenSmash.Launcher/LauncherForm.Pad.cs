using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace OpenSmash.Launcher
{
    // A controller drives the launcher as the keyboard does: the D-pad or left stick = the arrows, the bottom face button
    // (A on an Xbox pad) = Enter, the right one = Esc, the shoulder buttons = PageUp / PageDown (the header's pages). Read
    // through the game's own SDL3.dll (PadProbe.cs), only while this window is in front and not on the remap page (which
    // reads the pad itself) or a page with text fields, and never while the game runs or the launcher is busy (an update
    // rewrites build\SDL3.dll): the pads are let go as soon as the
    // window goes to the back. A held direction repeats as a held key does.
    public partial class LauncherForm
    {
        SdlPadSource? _pad;
        double _padTryAt = -100, _padListAt = -100, _padFrontAt = -1;
        bool _padPressing;   // (a key coming from the pad: B on HOME does not close the launcher)
        IReadOnlyList<PadDevice> _padList = Array.Empty<PadDevice>();
        readonly HashSet<Keys> _padHeld = new();
        Keys _padRepeatKey;
        bool _padSkip;   // (the first read after coming back: what is held then was pressed elsewhere, not here)
        double _padRepeatAt;

        static readonly (string Source, Keys Key)[] PadKeys =
        {
            ("dpup", Keys.Up), ("dpdown", Keys.Down), ("dpleft", Keys.Left), ("dpright", Keys.Right),
            ("south", Keys.Enter), ("east", Keys.Escape), ("leftshoulder", Keys.PageUp), ("rightshoulder", Keys.PageDown),
            ("west", Keys.Delete),   // (0.6.0: X on an Xbox pad, Y on a Switch one: MODS' remove, as the Delete key)
        };

        void PadTick()
        {
            if (ActiveForm != this || OpenSmashGameRunning || Busy || _view == "remap" || _view == "sticks" || _view == "yuzu" || _view == "mods_browser" || (_settingEdit?.Focused ?? false))
            {
                _padHeld.Clear();
                _padRepeatKey = Keys.None;
                _padFrontAt = -1;
                // (let go of the pads at once: SDL may hold a device - the GameCube adapter - so the game could not open it)
                if (_pad != null) { PadDispose(); _padTryAt = -100; _padListAt = -100; _padList = Array.Empty<PadDevice>(); }
                return;
            }
            double now = Now;
            if (_pad == null)
            {
                if (_padFrontAt < 0) _padFrontAt = now;
                if (now - _padFrontAt < 0.5) return;   // (just back in front: SDL's start waits a moment, the window first)
                if (now - _padTryAt < 10) return;   // (no SDL3.dll yet: the game not built; asked again now and then)
                _padTryAt = now;
                var src = new SdlPadSource(_buildDir, _repo);
                if (src.Problem.Length > 0) { src.Dispose(); return; }
                _pad = src;
                _padSkip = true;   // (a button held as it opens was pressed for something else)
            }
            if (now - _padListAt > 1) { _padList = _pad.Pads(); _padListAt = now; }   // (plugged in / out)
            if (_padList.Count == 0) { _padHeld.Clear(); return; }

            var down = new HashSet<Keys>();
            foreach (var p in _padList)
            {
                var held = _pad.Pressed(p.Id);
                foreach (var (src, key) in PadKeys) if (held.Contains(src)) down.Add(key);
                var (x, y) = _pad.LeftStick(p.Id);
                const int dead = 20000;
                if (Math.Abs(x) > Math.Abs(y)) { if (x < -dead) down.Add(Keys.Left); else if (x > dead) down.Add(Keys.Right); }
                else { if (y < -dead) down.Add(Keys.Up); else if (y > dead) down.Add(Keys.Down); }
            }

            if (_padSkip) { _padSkip = false; _padHeld.Clear(); _padHeld.UnionWith(down); return; }
            foreach (var key in down)
                if (!_padHeld.Contains(key))
                {
                    PadPress(key);
                    if (key is Keys.Up or Keys.Down or Keys.Left or Keys.Right) { _padRepeatKey = key; _padRepeatAt = now + 0.4; }
                }
            if (_padRepeatKey != Keys.None && !down.Contains(_padRepeatKey)) _padRepeatKey = Keys.None;
            if (_padRepeatKey != Keys.None && now >= _padRepeatAt) { PadPress(_padRepeatKey); _padRepeatAt = now + 0.12; }
            _padHeld.Clear();
            _padHeld.UnionWith(down);
        }

        // (as the key would come: through OnKeyDown, which turns the home page's Left / Right into Up / Down)
        void PadPress(Keys key)
        {
            if (IsDisposed) return;
            _padPressing = true;
            try { OnKeyDown(new KeyEventArgs(key)); }
            finally { _padPressing = false; }
        }

        void PadDispose()
        {
            _pad?.Dispose();
            _pad = null;
        }
    }
}
