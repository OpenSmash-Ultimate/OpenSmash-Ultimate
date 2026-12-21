using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // Settings > Theme, as OpenSmash.Avalonia's (Visuals/LauncherTheme.cs, Visuals/ThemePresetControls.cs): one list of the
    // built-in palettes (OpenSmash.Avalonia/Core/ThemePresets.cs, linked into this project). The same file as that
    // launcher's, so both show the same colors: launcher.ini [theme] theme_accent / theme_background / theme_text / preset.
    // Colors that match no palette (picked by hand or from a saved preset in an earlier version) stay in use and are listed
    // as "Your earlier colors" until another palette is chosen.
    partial class LauncherForm
    {
        static (string Key, string Value)[] ThemeDefaults() =>
            new[] { ("theme_accent", "#FF3B30"), ("theme_background", "#050505"), ("theme_text", "#F4F4F2") };

        static bool ValidThemeColor(string? value) => value != null && value.Length == 7 && value[0] == '#'
            && int.TryParse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);

        Image? _logoSource;
        Color _logoAccent, _logoText;

        string LauncherIni => GameFolder.ConfigFile(_repo, "launcher.ini");

        // At start (before the first paint) and whenever the Settings page reads its files: the colors launcher.ini keeps.
        void LoadTheme()
        {
            foreach (var (key, fallback) in ThemeDefaults())
            {
                string? value = null;
                try { value = IniValue(LauncherIni, "theme", key); } catch { }
                _iniValues[key] = ValidThemeColor(value) ? value!.ToUpperInvariant() : fallback;
            }
            string? saved = null;
            try { saved = IniValue(LauncherIni, "theme", "preset"); } catch { }
            if (saved != null && FindThemePreset(Uri.UnescapeDataString(saved)) is { } preset)
            {
                _iniValues["theme_accent"] = preset.Accent.ToUpperInvariant();
                _iniValues["theme_background"] = preset.Background.ToUpperInvariant();
                _iniValues["theme_text"] = preset.Text.ToUpperInvariant();
            }
            RefreshThemePresets();
            ApplyTheme();
        }

        static ThemePreset? FindThemePreset(string id) => ThemePresets.BuiltIns().FirstOrDefault(p => id == "builtin:" + p.Name);

        // The list: the built-in palettes, and "custom" only while the colors in use match none of them.
        void RefreshThemePresets()
        {
            string Get(string key) => _iniValues.GetValueOrDefault(key, "");
            var builtIns = ThemePresets.BuiltIns();
            string current = builtIns.Where(p => p.Accent.Equals(Get("theme_accent"), StringComparison.OrdinalIgnoreCase)
                && p.Background.Equals(Get("theme_background"), StringComparison.OrdinalIgnoreCase)
                && p.Text.Equals(Get("theme_text"), StringComparison.OrdinalIgnoreCase)).Select(p => "builtin:" + p.Name).FirstOrDefault() ?? "custom";
            var setting = _settings?.FirstOrDefault(s => s.Key == "theme_preset");
            if (setting != null)
            {
                var values = builtIns.Select(p => "builtin:" + p.Name);
                var labels = builtIns.Select(p => p.Name);
                if (current == "custom") { values = values.Append("custom"); labels = labels.Append("Your earlier colors"); }
                setting.Values = values.ToArray();
                setting.Labels = labels.ToArray();
            }
            _iniValues["theme_preset"] = current;
        }

        // A choice in the list (WriteSetting): its colors written and shown.
        void ApplyThemePreset(string id)
        {
            if (FindThemePreset(id) is { } preset) SaveThemeColors(preset, id);
            else Invalidate();
        }

        void SaveThemeColors(ThemePreset preset, string selection)
        {
            string path = LauncherIni, temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path)) File.Copy(path, temporary);
                foreach (var (key, value) in new[] { ("theme_accent", preset.Accent), ("theme_background", preset.Background), ("theme_text", preset.Text) })
                    SetIni(temporary, "theme", key, value.ToUpperInvariant());
                SetIni(temporary, "theme", "preset", Uri.EscapeDataString(selection));
                if (File.Exists(path)) File.Copy(path, path + ".theme-backup", true);
                File.Move(temporary, path, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { UiLocale.Message(UiLocale.Format("Could not save the theme: {0}", error.Message), "OpenSmash"); return; }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
            _iniValues["theme_accent"] = preset.Accent.ToUpperInvariant();
            _iniValues["theme_background"] = preset.Background.ToUpperInvariant();
            _iniValues["theme_text"] = preset.Text.ToUpperInvariant();
            _settingsStamp = SettingsFilesStamp();   // (written here: the page does not read it back as an outside change)
            RefreshThemePresets();
            ApplyTheme();
        }

        // The colors in use: Theme's palette (the shades between them mixed as OpenSmash.Avalonia mixes them), the window,
        // the emblem, the mod browser's page.
        void ApplyTheme()
        {
            Color Read(string key, string fallback)
            {
                string v = _iniValues.GetValueOrDefault(key, fallback);
                if (!ValidThemeColor(v)) v = fallback;
                return Color.FromArgb(255, Color.FromArgb(int.Parse(v.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            }
            Color oldBg = Theme.Bg;
            bool defaults = ThemeDefaults().All(d => string.Equals(_iniValues.GetValueOrDefault(d.Key, d.Value), d.Value, StringComparison.OrdinalIgnoreCase));
            Theme.SetPalette(Read("theme_accent", "#FF3B30"), Read("theme_background", "#050505"), Read("theme_text", "#F4F4F2"), defaults);
            BackColor = Theme.Bg;
            foreach (Control c in Controls)
                if (c.BackColor.ToArgb() == oldBg.ToArgb()) c.BackColor = Theme.Bg;
            if (_settingEdit != null) { _settingEdit.BackColor = defaults ? Color.FromArgb(18, 18, 20) : Theme.Bg2; _settingEdit.ForeColor = Theme.Text; }
            ApplyLogoTheme();
            ClearScaleCaches();
            _slashCache?.Dispose(); _slashCache = null;
            _ = PushTheme();
            Invalidate(true);
        }

        // The white emblem with its red cross: the mark in the text color, the cross in the accent (OpenSmash.Avalonia's way).
        void ApplyLogoTheme()
        {
            if (_logoSource == null && _logo != null) _logoSource = _logo;
            if (_logoSource == null || (_logoAccent == Theme.Accent && _logoText == Theme.Text && _logo != _logoSource)) return;
            try
            {
                using var source = new Bitmap(_logoSource);
                var rect = new Rectangle(0, 0, source.Width, source.Height);
                var themed = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(themed)) g.DrawImage(source, rect);
                var data = themed.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
                try
                {
                    var px = new byte[data.Stride * data.Height];
                    Marshal.Copy(data.Scan0, px, 0, px.Length);
                    Color text = Theme.Text, accent = Theme.Accent;
                    for (int i = 0; i + 3 < px.Length; i += 4)
                    {
                        int b = px[i], gr = px[i + 1], r = px[i + 2];
                        int white = Math.Min(r, Math.Min(gr, b)), red = r - white;
                        byte Ch(byte t, byte a) => (byte)Math.Min(255, (white * t + red * a + 127) / 255);
                        px[i] = Ch(text.B, accent.B); px[i + 1] = Ch(text.G, accent.G); px[i + 2] = Ch(text.R, accent.R);
                    }
                    Marshal.Copy(px, 0, data.Scan0, px.Length);
                }
                finally { themed.UnlockBits(data); }
                if (_logo != null && _logo != _logoSource) _logo.Dispose();
                _logo = themed;
                _logoAccent = Theme.Accent; _logoText = Theme.Text;
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine("emblem theme: " + error.Message); }
        }

        static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

        string ThemeScript()
        {
            var colors = new Dictionary<string, string>
            {
                ["--bg"] = Hex(Theme.Bg), ["--bg-2"] = Hex(Theme.Bg2), ["--bg-3"] = Hex(Theme.Bg3),
                ["--text"] = Hex(Theme.Text), ["--muted"] = Hex(Theme.Muted), ["--dim"] = Hex(Theme.Dim),
                ["--accent"] = Hex(Theme.Accent), ["--accent2"] = Hex(Theme.Accent2)
            };
            return "Object.entries(" + JsonSerializer.Serialize(colors) + ").forEach(([key,value])=>document.documentElement.style.setProperty(key,value));";
        }

        async Task PushTheme()
        {
            var core = _marketplaceWebView?.CoreWebView2;
            if (core == null) return;
            try { await core.ExecuteScriptAsync(ThemeScript()); } catch { }
        }
    }
}
