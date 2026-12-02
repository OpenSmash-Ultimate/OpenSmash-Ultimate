using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // The PLAY page: PLAY (the header's and the home page's) opens it, and its cards start the game without or with
    // mods, hand over to SSBU Arena, or host / join a private room.
    public partial class LauncherForm
    {
        /// <summary>the cards shown, in reading order (two per row)</summary>
        static string[] PlayChoices => (CompetitiveOn
            ? new[] { "play:vanilla", "play:mods", "play:arena", "play:hostjoin" }
            : new[] { "play:vanilla", "play:mods", "play:hostjoin" })
            .Concat(CompetitivePreview ? new[] { "play:competitive" } : Array.Empty<string>()).ToArray();

        void OpenPlayPage()
        {
            if (Busy) return;
            if (!_built)
            {
                UiLocale.Message("The game is not built yet. Run the installer first.", "OpenSmash");
                return;
            }
            _arenaExe = ArenaEdition.Find();
            GoView("play");
            _sel = Math.Max(0, Array.IndexOf(PlayChoices, "play:" + _launchMode));   // (the last of the two started)
            Invalidate();
        }

        bool ActivatePlayHit(string id)
        {
            switch (id)
            {
                case "play:vanilla":
                case "play:mods":
                    if (!Busy) { SetLaunchMode(id == "play:vanilla" ? "vanilla" : "mods"); StartPlay(); }
                    return true;
                case "play:arena": Updater.Log(_repo, ArenaEdition.Open(url => OpenUrl(url))); return true;
                case "play:hostjoin": StartHostJoin(); return true;
                case "play:competitive": StartCompetitive(); return true;
            }
            return false;
        }

        // Remembered in build\launch_mode.txt.
        void SetLaunchMode(string mode)
        {
            if (_privatePlay != null || _competitivePlay) return;   // (Host / Join and Competitive start without mods, and the choice stays)
            _launchMode = mode;
            try
            {
                Directory.CreateDirectory(_buildDir);
                File.WriteAllText(Path.Combine(_buildDir, "launch_mode.txt"), _launchMode + "\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        bool PlayKey(KeyEventArgs e)
        {
            int n = PlayChoices.Length;
            if (e.KeyCode == Keys.Left) _sel = (_sel + n - 1) % n;
            else if (e.KeyCode == Keys.Right) _sel = (_sel + 1) % n;
            else if (e.KeyCode == Keys.Up) { if (_sel >= 2) _sel -= 2; }
            else if (e.KeyCode == Keys.Down) _sel = Math.Min(n - 1, _sel + 2);
            else if (e.KeyCode == Keys.Enter) ActivateHit(_hover.StartsWith("play:") ? _hover : PlayChoices[Math.Min(_sel, n - 1)]);
            else if (e.KeyCode == Keys.Escape || e.KeyCode == Keys.Back) GoBack();
            else return false;
            Invalidate();
            return true;
        }

        void PaintPlayPage(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, y = ContentTop * s;
            float gap = 18 * s, cw = (W - 2 * x - gap) / 2, ch = 160 * s;
            PaintSectionHead(g, "01 / PLAY", "PLAY");
            var choices = PlayChoices;
            for (int i = 0; i < choices.Length; i++)
            {
                string id = choices[i];
                var (badge, title, desc) = id switch
                {
                    "play:vanilla" => ("VANILLA", "PLAY VANILLA", "The game as it is: your mods stay off."),
                    "play:mods" => ("MODS", "PLAY MODDED", "The game with your enabled mods."),
                    "play:arena" => ("SSBU ARENA", "COMPETITIVE", _arenaExe != null
                        ? "Ranked and tournament play. Opens SSBU Arena."
                        : "Ranked and tournament play. Opens its download page."),
                    "play:competitive" => ("OPENSMASH", "COMPETITIVE", "Fixed rules, no items, no mods. Both players need it."),
                    _ => ("FRIENDS", "HOST / JOIN", "A private room by code, without mods."),
                };
                bool live = id == "play:arena" || !Busy;
                bool selected = _keys && i == _sel && !_hover.StartsWith("play:");
                PaintCard(g, live ? id : "", x + (i % 2) * (cw + gap), y + 16 * s + (i / 2) * (ch + gap), cw, ch, i, selected,
                    badge, id == "play:mods" ? Theme.Accent : Color.Empty, Theme.Text, title, desc);
            }
        }
    }
}
