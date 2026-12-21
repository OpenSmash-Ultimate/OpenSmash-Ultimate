// SPDX-License-Identifier: GPL-3.0-or-later
// The settings files' reader and writer (display.ini, controllers.ini, launcher.ini and the one-line files such as
// online_server.txt), shared by both launchers. Each launcher had its own copy; the Windows one was the careful one
// and is this, moved: edits made as the game's settings menu makes them (runtime/hle_settings.c settings_ini_set), so
// a file the launcher and the Esc menu both write keeps its comments, its unknown keys and its line ends, and a crash
// in the middle of a save leaves the old file rather than half a new one.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenSmash.Core
{
    public static class IniFile
    {
        /// <summary>The value of key in section ("": the keys before any section), its trailing comment cut; null when
        /// the file or the key is missing.</summary>
        public static string Value(string path, string section, string key)
        {
            if (!File.Exists(path)) return null;
            bool inSection = section == "";
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                if (line[0] == '[')
                {
                    int end = line.IndexOf(']');
                    string name = end > 1 ? line.Substring(1, end - 1).Trim() : "";
                    inSection = section != "" && name.Equals(section, StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inSection) continue;
                int eq = line.IndexOf('=');
                if (eq < 1) continue;
                if (!line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                string v = line.Substring(eq + 1).Trim();
                int cut = v.Length;
                for (int i = 1; i < v.Length; i++)
                    if ((v[i] == ';' || v[i] == '#') && (v[i - 1] == ' ' || v[i - 1] == '\t')) { cut = i; break; }
                return v.Substring(0, cut).Trim();
            }
            return null;
        }

        /// <summary>The first line that is not blank or a # comment ("" when there is none).</summary>
        public static string FirstLine(string path)
        {
            if (!File.Exists(path)) return "";
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length > 0 && line[0] != '#') return line;
            }
            return "";
        }

        // The file's lines and its line end (CRLF or LF, kept as the game's writer keeps it: runtime/hle_settings.c).
        static (List<string> Lines, string NewLine, string Before) ReadForEdit(string path)
        {
            string text = File.Exists(path) ? File.ReadAllText(path) : "";
            string nl = text.Contains("\r\n") ? "\r\n" : text.Contains('\n') ? "\n" : Environment.NewLine;
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
            return (lines, nl, File.Exists(path) ? string.Join("\n", lines) : null);
        }

        // Written only when it changed (the file's date then says who wrote last), through a .tmp file.
        static void WriteForEdit(string path, List<string> lines, string nl, string before)
        {
            if (before != null && string.Join("\n", lines) == before) return;
            string text = lines.Count == 0 ? "" : string.Join(nl, lines) + nl;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }

        /// <summary>key = value in the section ("": the keys before any section), as the game's settings menu writes it
        /// (runtime/hle_settings.c settings_ini_set): the line changed in place with its comment kept, every other line
        /// (comments, keys the launcher does not know) left as it is, nothing written when the value is already there.</summary>
        public static void Set(string path, string section, string key, string value)
        {
            var (lines, nl, before) = ReadForEdit(path);
            bool inSection = section == "";
            int sectionAt = section == "" ? 0 : -1;
            int keyAt = -1, lastAt = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("["))
                {
                    int end = line.IndexOf(']');
                    string name = end > 1 ? line.Substring(1, end - 1).Trim() : "";
                    inSection = section != "" && name.Equals(section, StringComparison.OrdinalIgnoreCase);
                    if (inSection) { sectionAt = i; lastAt = i; }
                    continue;
                }
                if (inSection && line.Length > 0) lastAt = i;
                if (!inSection || line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { keyAt = i; break; }
            }
            string row = key + " = " + value;
            if (keyAt >= 0)
            {
                // (as settings_ini_set: what is before the '=' kept, then " value", then the comment with its spaces)
                string raw = lines[keyAt];
                int eq = raw.IndexOf('=');
                string rest = raw.Substring(eq + 1).TrimStart(' ', '\t');
                int cut = rest.Length;
                for (int i = 1; i < rest.Length; i++)
                    if ((rest[i] == ';' || rest[i] == '#') && (rest[i - 1] == ' ' || rest[i - 1] == '\t')) { cut = i; break; }
                int ws = cut;
                if (cut < rest.Length) while (ws > 0 && (rest[ws - 1] == ' ' || rest[ws - 1] == '\t')) ws--;
                lines[keyAt] = raw.Substring(0, eq + 1) + " " + value + rest.Substring(ws);
            }
            else if (section == "")
            {
                int insertAt = lines.Count;
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i].TrimStart().StartsWith("[")) { insertAt = i; break; }
                while (insertAt > 0 && lines[insertAt - 1].Trim() == "" && insertAt < lines.Count) insertAt--;   // (before the blank line above a section)
                lines.Insert(insertAt, row);
            }
            else if (sectionAt >= 0) lines.Insert(lastAt + 1, row);   // (after the section's last line, as the game adds)
            else
            {
                if (lines.Count > 0 && lines[lines.Count - 1].Trim() != "") lines.Add("");
                lines.Add("[" + section + "]");
                lines.Add(row);
            }
            WriteForEdit(path, lines, nl, before);
        }

        /// <summary>Replaces the first line that is not blank or a # comment (the one FirstLine reads), keeping the
        /// comments around it; an empty value removes that line.</summary>
        public static void SetFirstLine(string path, string value)
        {
            var (lines, nl, before) = ReadForEdit(path);
            int at = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                string t = lines[i].Trim();
                if (t.Length > 0 && t[0] != '#') { at = i; break; }
            }
            if (string.IsNullOrEmpty(value)) { if (at >= 0) lines.RemoveAt(at); }
            else if (at >= 0) lines[at] = value;
            else lines.Add(value);
            WriteForEdit(path, lines, nl, before);
        }
    }
}
