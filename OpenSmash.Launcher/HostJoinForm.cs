using System.Drawing;
using System.Windows.Forms;

namespace OpenSmash.Launcher;

// The Host / Join button's window: Host, or a friend's room code and Join. What is chosen is carried out by
// LauncherForm.HostJoin.cs; the room code is made by the game (it copies it to the clipboard).
internal sealed class HostJoinForm : Form
{
    public bool Host { get; private set; }
    public bool JoinWithDifferentMods => differ.Checked && !Host;
    public string Code => OpenSmash.Core.PrivatePlay.CleanCode(code.Text);
    readonly CheckBox differ = new() { Name = "join-differ", Text = "Join even if my mods differ", AutoSize = true };
    readonly TextBox code = new() { Name = "room-code", MaxLength = 16, CharacterCasing = CharacterCasing.Upper, PlaceholderText = "XXXXX-XXXXX" };

    public HostJoinForm(string lastCode, float scale)
    {
        Text = "Host / Join";
        Name = "host-join";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Theme.Bg2;
        ForeColor = Theme.Text;
        AutoScaleMode = AutoScaleMode.None;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        int width = (int)(460 * scale), pad = (int)(20 * scale), gap = (int)(8 * scale);
        var rows = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Padding = new Padding(pad) };

        Label Line(string text, Color color, float size = 15, bool bold = false, int above = 0) => new()
        {
            Text = text, ForeColor = color, Font = Theme.Body(size * scale, bold), AutoSize = true,
            MaximumSize = new Size(width, 0), Margin = new Padding(0, above, 0, gap)
        };
        Button Big(string name, string text)
        {
            var b = new Button
            {
                Name = name, Text = text, Width = width, Height = (int)(40 * scale), FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent2,
                ForeColor = Theme.Text, Font = Theme.Body(15 * scale, true), Margin = new Padding(0, gap, 0, 0), UseVisualStyleBackColor = false
            };
            b.FlatAppearance.BorderSize = 0;
            return b;
        }

        rows.Controls.Add(Line("Both sides may need the same mods. If yours differ, the match may desync. Your mod list and settings stay as they are.", Theme.Muted));

        rows.Controls.Add(Line("HOST", Theme.Text, 18, true, gap));
        rows.Controls.Add(Line("In the game: Local Wireless > Create a Room. The game copies your room code to give to friends.", Theme.Muted));
        rows.Controls.Add(Line("The code contains your internet address: share it only with people you trust.", Theme.Warn));
        var host = Big("host", "HOST");
        host.Click += (_, _) => { Host = true; DialogResult = DialogResult.OK; };
        rows.Controls.Add(host);

        rows.Controls.Add(Line("JOIN", Theme.Text, 18, true, pad));
        rows.Controls.Add(Line("Type or paste the host's room code. In the game: Local Wireless > Rooms List, then the host's room.", Theme.Muted));
        code.Font = Theme.Body(20 * scale);
        code.BackColor = Theme.Bg3;
        code.ForeColor = Theme.Text;
        code.BorderStyle = BorderStyle.FixedSingle;
        code.Margin = new Padding(0);
        code.Text = lastCode;
        var paste = new Button
        {
            Name = "paste", Text = "", AccessibleName = "Paste code", Width = code.PreferredHeight, Height = code.PreferredHeight, FlatStyle = FlatStyle.Flat, BackColor = Theme.Accent2,
            ForeColor = Theme.Text, Font = new Font("Segoe MDL2 Assets", 17 * scale, GraphicsUnit.Pixel), Margin = new Padding(gap, 0, 0, 0), UseVisualStyleBackColor = false
        };
        paste.FlatAppearance.BorderSize = 0;
        var tip = new ToolTip();
        tip.SetToolTip(paste, UiLocale.Text("Paste code"));
        var glyphs = paste.Font;
        Disposed += (_, _) => { tip.Dispose(); glyphs.Dispose(); };
        paste.Click += (_, _) =>
        {
            string copied = "";
            try { copied = OpenSmash.Core.PrivatePlay.CleanCode(Clipboard.GetText()); } catch (System.Runtime.InteropServices.ExternalException) { }
            if (copied != "") code.Text = copied.Length > code.MaxLength ? copied[..code.MaxLength] : copied;
            code.Focus();
            code.SelectionStart = code.TextLength;
        };
        code.Width = width - paste.Width - gap;
        var entry = new FlowLayoutPanel { WrapContents = false, AutoSize = true, Margin = new Padding(0) };
        entry.Controls.Add(code);
        entry.Controls.Add(paste);
        rows.Controls.Add(entry);
        differ.ForeColor = Theme.Text;
        differ.Font = Theme.Body(15 * scale);
        differ.Margin = new Padding(0, gap, 0, 0);
        rows.Controls.Add(differ);
        var join = Big("join", "JOIN");
        join.Click += (_, _) =>
        {
            if (!OpenSmash.Core.OnlineSettings.IsRoomCode(Code))
            {
                UiLocale.Message("That is not a room code: it has 10 letters and digits, like XXXXX-XXXXX.", "OpenSmash");
                code.Focus();
                code.SelectAll();
                return;
            }
            Host = false;
            DialogResult = DialogResult.OK;
        };
        rows.Controls.Add(join);

        Controls.Add(rows);
        // (Enter in the code box joins; Esc closes)
        code.Enter += (_, _) => AcceptButton = join;
        code.Leave += (_, _) => AcceptButton = null;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) DialogResult = DialogResult.Cancel; };
        Shown += (_, _) =>
        {
            if (code.TextLength > 0) { code.Focus(); code.SelectAll(); }
            else host.Focus();
        };
        UiLocale.Attach(this);
    }
}
