// SPDX-License-Identifier: GPL-3.0-or-later
// The player's folders and game files out of a pre-release's logs and texts (BetaClean.cs), after SetupReport.Scrub. The same rules as the
// server's (beta-send paths.ts), held to the same examples: tests/core/paths.json.
//   D:\Games\My game.xci -> D:\<path>.xci     <home>\Desktop\x -> <home>\<path>     \\nas\share\x.nsp -> \\<path>.nsp     /mnt/x -> /mnt/<path>
//   a game file named without its folder -> <file>.xci
//   keys: <hidden> folder\x -> keys: <hidden> <path>   (a folder's name that a rule for secrets cut at its first space)
// Kept: the drive, a known extension, everything inside our own folder (<install>\..., tools\nca.py, build\...), and what follows a path
// where that is sure not to be a piece of its name. In doubt the rest of the line goes: a lost word is better than a sent one.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class BetaPaths
    {
        /// <summary>what is sent of a log, and of a short text, that could not be cleaned</summary>
        public const string Dropped = "<this log was dropped: it could not be cleaned>", Hidden = "<hidden>";

        const RegexOptions O = RegexOptions.CultureInvariant, I = O | RegexOptions.IgnoreCase;
        static readonly TimeSpan T = TimeSpan.FromSeconds(2);
        static Regex Rx(string p, RegexOptions o = O) => new Regex(p, o, T);

        const string Ext = @"xci|xcz|bmp|jpeg|webp|wav|nsp|nsz|nca|ncz|nro|nso|keys|exe|dll|bat|cmd|ps1|sh|py|txt|json|jsonl|ini|cfg|toml|yml|yaml|xml|csv|log|bin|dat|zip|7z|rar|" +
            @"tar|gz|tmp|partial|part|old|arc|lib|obj|o|c|h|cc|cpp|hpp|pdb|so|dylib|a|spv|cache|pipelines|app|appimage|dmp|png|jpg|ico|ttf|otf|url|lnk";
        const string Own = @"dump|build|tools|deps|config|media|mods|save|runtime|ssbu-recomp|cache|reports|docs|launchers|locales|notices|tests|third_party|skyline|" +
            @"OpenSmash\.(?:Avalonia|Core|Launcher)|obj|nro|modules|shadercache|exefs|include|src";
        // (the words our own programs write after a path: only these end one, a folder may be called "Games --old")
        const string Options = @"accept-license|add|app|apply|ask|base|build|bundle-all|by-game|channel|check|check-packages|check-ready|commit|container|convert-nsz|dlc|dry|dry-run|" +
            @"dump|exe|file|files|firmware|flat|force|frames|from|game|game-build|game-dll|image|in-place|inner|into|jobs|json|keep|key|keys|layout|log|match|merge|" +
            @"name|no-app|no-apply|no-build|no-firmware|no-merge|no-packages|no-update|no-wizard|only|out|output-root|pack|parts|pid|prepare-only|priority|redo|" +
            @"release|remove|root|save|shaders|skip-build|std-plugins|tag|target|title|tree|update-only|verify|verify-later|version|warm|warm-only|work|write-only|" +
            @"yes|zip";
        const string Switches = @"NoWizard|Game|Keys|Firmware|NoFirmware|OnlineName|Shortcut|Firewall|Shaders|DryRun|NoUpdate|AcceptLicense|Jobs|Recurse|File|ErrorAction|Dlc|Update";
        static readonly Regex ExtEnd = Rx(@"\.(" + Ext + @")$", I);
        static readonly Regex OwnPath = Rx(@"(?<![^\s""'(=])(?:" + Own + @")[\\/][^\s""']*");
        static readonly Regex Soft = Rx(@"(?<!\s)\s+(?:--(?:" + Options + @")(?=[\s=]|$)|-(?:" + Switches + @")(?=\s|$)|\([0-9][0-9.,]* ?(?:bytes|[KMGT]?i?B)\))|'(?=[\s,;:)\]}.]|$)");
        static readonly Regex GameFile = Rx(@"[^\s(]\.(?:xci|xcz|nsp|nsz|nca|ncz)(?![A-Za-z0-9])", I);
        static readonly Regex GameExt = Rx(@"\.(xci|xcz|nsp|nsz|nca|ncz)(?![A-Za-z0-9])", I);
        static readonly Regex NextUnix = Rx(@"\s/(?:home|Users|mnt|run/media|Volumes|media|root|srv|data|var|private|tmp|opt)/.*$");
        // the game's own content names: the same on every PC
        static readonly Regex Hashed = Rx(@"(?<![0-9A-Za-z])[0-9a-f]{32}(?:\.cnmt)?\.nc[az](?![A-Za-z0-9])", I);
        // where a folder of the player's begins: win = Windows (a name there holds no : " < > |), unix = Linux and macOS
        const string Drive = @"(?:(?<![A-Za-z])|(?<=(?:^|[\s""'])[-/][A-Za-z]{1,12}))[A-Za-z]:[\\/]+(?=[^\s,;.)""'<\\/]|\.[^\s\\/]|<(?:user|name|pc|home)>)";
        const string StartPattern = @"(?<win>" + Drive + @"|<home>[\\/]+(?=[^\s""'\\/])|%[A-Za-z0-9_]{1,40}%[\\/]+(?=[^\s""'\\/])|(?<![A-Za-z0-9_>:\\])\\{2,4}(?:[?.]\\{1,2}(?:[A-Za-z]:\\{1,2})?)?(?=[^\s""'\\/<])|(?<![A-Za-z0-9_\\/>.])(?:\.\.[\\/])+(?=[^\s""'\\/])(?!(?:" + Own + @")[\\/]))" +
            @"|(?<unix>(?:(?<![A-Za-z0-9_.>\\-])|(?<=\s-[A-Za-z]))/(?:home|Users|mnt|run/media|Volumes)/+(?=[^\s""'/])|(?:(?<![A-Za-z0-9_.>\\:-])|(?<=\s-[A-Za-z]))/(?:media|root|srv|data|var|private|tmp|opt)/+(?=[^\s""'/])|(?<![A-Za-z0-9_\\/.])~[A-Za-z0-9_.-]{0,40}/(?=[^\s""'/])|(?<![A-Za-z0-9_:/])//[^\s/""'<]{1,80}/(?=[^\s""'/]))";
        const string HiddenPattern = @"|(?<hid><hidden>(?<=[A-Za-z0-9_.-][""']?\s{0,3}[=:]\s{0,3}[""']?<hidden>)(?<![?&][A-Za-z0-9_.-]{1,40}=<hidden>)[ \t]+(?=\S))";
        static readonly Regex Start = Rx(StartPattern + HiddenPattern), StartHere = Rx(@"\G[""'(\[]?(?:" + StartPattern + ")");
        // (what is called "keys" is a folder in our logs: "<hidden> Rossi" is the rest of its name)
        static readonly Regex HiddenKeys = Rx(@"keys[A-Za-z0-9_.-]{0,20}[""']?\s{0,3}[=:]\s{0,3}[""']?$", I);
        static readonly Regex WinStop = Rx(@"[""|>]|<(?!(?:user|name|pc|text)>)|:(?![\\/])|(?<![A-Za-z])[A-Za-z]:[\\/]");
        static readonly Regex UnixStop = Rx(@"[""|]|<(?!(?:user|name|pc|text)>)|(?<=\.[A-Za-z0-9]{1,9}['"")]?):(?=\s|[0-9]|$)");
        static readonly Regex Placeholder = Rx(@"\G<(?:user|name|pc|text)>");
        static readonly Regex Tail = Rx(@"[)\].,;']*$"), Indented = Rx(@"^\s{2,}");
        // Names: before the extension, no name; a content's own name; a line's time and tag; between two files; our own folders
        static readonly Regex NoName = Rx(@"[\s(>*'""]$"), HashedEnd = Rx(@"(?:^|[^0-9A-Za-z])[0-9a-f]{32}(?:\.cnmt)?$", I);
        static readonly Regex LineHead = Rx(@"^(?:[0-9][0-9]:[0-9][0-9]:[0-9][0-9])?\s*(?:\[(?:boot|mods|fs|romfs|dlc|nsz|setup|fight|update)\] )?"), Joined = Rx(@"^(?:\s*(?:,|;|and|in|->)\s+|\s+)?");
        static readonly Regex OwnFolders = Rx(@"^(.*?(?:^|[\s'(=]|^[\\/])(?:" + Own + @")[\\/](?:[^\\/]*[\\/])*)[^\\/]*$");
        static readonly string[] NameStarts = { "\"", ">", "|", "\t", ": ", "  ", ".nca in ", ".ncz in " };

        // (the setup's own "prod.keys and title.keys found.")
        static readonly Regex KeysFound = Rx(@"^(?:and title\.keys found|found; no title\.keys \(needed for games bought from the eShop\))\.?\s*$");

        /// <summary>a folder of the player's, as Hide knows one, begins at i (after a quote or a bracket too)</summary>
        public static bool At(string t, int i) => StartHere.IsMatch(t, i);

        /// <summary>nothing in what follows a path, up to the next one, may be a piece of it: no folder but ours, no game file</summary>
        static bool Rest(string t)
        {
            string r = OwnPath.Replace(Hashed.Replace(NextUnix.Replace(t, ""), " "), " ");
            return r.IndexOf('\\') < 0 && r.IndexOf('/') < 0 && !GameFile.IsMatch(r);
        }

        /// <summary>the end of the path that begins at i. open: its quote was not closed on this line, or nothing ended it</summary>
        static (int At, string Open) End(string l, int from, int i, bool win)
        {
            char quote = from > 0 ? l[from - 1] : '\0';
            if (quote == '"') { int q = l.IndexOf('"', i); if (q >= 0) return (q, ""); }
            int hard = l.Length;
            for (Match m = (win ? WinStop : UnixStop).Match(l, i); m.Success; m = m.NextMatch())
            {
                if (l[m.Index] == '>') { int b = l.LastIndexOf('<', m.Index); if (b >= i && Placeholder.Match(l, b).Success) continue; }
                hard = m.Index; break;
            }
            int n = 0;
            for (Match m = Soft.Match(l, i); n < 20 && m.Success && m.Index < hard; m = m.NextMatch(), n++)
            {
                bool single = m.Value == "'";
                int after = m.Index + (single ? 1 : 0);
                if (single == (quote == '\'') && Rest(l.Substring(after, hard - after))) return (m.Index, "");
            }
            return (hard, hard < l.Length ? "" : quote == '"' || quote == '\'' ? quote.ToString() : " ");
        }

        /// <summary>"&lt;path&gt;" with the extension and the closing signs the text had</summary>
        static string Shown(string t)
        {
            t = t.TrimEnd();
            string tail = Tail.Match(t).Value;
            var e = ExtEnd.Match(t.Substring(0, t.Length - tail.Length));
            return "<path>" + (e.Success ? "." + e.Groups[1].Value.ToLowerInvariant() : "") + tail;
        }

        /// <summary>game files named without a folder, or inside ours: the name goes, back to a sign no file name has</summary>
        static string Names(string l)
        {
            var o = new System.Text.StringBuilder();
            int done = 0;
            for (Match m = GameExt.Match(l); m.Success; m = m.NextMatch())
            {
                string before = l.Substring(done, m.Index - done), kind = m.Groups[1].Value;
                int end = m.Index + m.Length;
                if (before.Length == 0 || NoName.IsMatch(before) || (HashedEnd.IsMatch(before) && kind.StartsWith("nc", StringComparison.OrdinalIgnoreCase))) { o.Append(before).Append(m.Value); done = end; continue; }
                int b = done == 0 ? LineHead.Match(before).Length : 0;
                foreach (string s in NameStarts) { int at = before.LastIndexOf(s, StringComparison.OrdinalIgnoreCase); if (at >= 0) b = Math.Max(b, at + s.Length); }
                if (done > 0 && b == 0) b = Joined.Match(before).Length;
                var ours = OwnFolders.Match(before.Substring(b));
                if (ours.Success) b += ours.Groups[1].Length;
                o.Append(before, 0, b).Append("<file>").Append(m.Value.ToLowerInvariant()); done = end;
            }
            return o.Append(l, done, l.Length - done).ToString();
        }

        /// <summary>t without the player's folders and game files. It throws when it takes longer than ms (or a line's search does): the caller drops the text.</summary>
        public static string Hide(string t, int ms = 20000)
        {
            var clock = Stopwatch.StartNew();
            string[] lines = t.Split('\n');
            string open = "";
            bool wide = false;   // (the last line ended inside a path: Windows PowerShell breaks long messages at the window's width)
            for (int n = 0; n < lines.Length; n++)
            {
                if (clock.ElapsedMilliseconds > ms) throw new TimeoutException("too slow");
                string l = lines[n], cr = l.EndsWith('\r') ? "\r" : "";
                if (cr.Length > 0) l = l.Substring(0, l.Length - 1);
                if (l.Length > 8000) { if (Start.IsMatch(l) || GameFile.IsMatch(l)) lines[n] = "<long line>" + cr; open = ""; continue; }
                string o = "";
                int at = 0;
                if (open.Length > 0 && wide && l.Length > 0 && !Indented.IsMatch(l))
                {
                    if (open != " ") { int q = l.IndexOf(open[0]); if (q >= 0) { o = Shown(l.Substring(0, q)).Substring(6); at = q; } }
                    else { int e = End(l, 0, 0, true).At; if (!Rest(l.Substring(0, e))) { o = Shown(l.Substring(0, e)); at = e; } }
                }
                open = "";
                for (int look = at; look <= l.Length;)
                {
                    var m = Start.Match(l, look);
                    if (!m.Success) break;
                    if (clock.ElapsedMilliseconds > ms) throw new TimeoutException("too slow");   // (one long line can hold hundreds of paths)
                    int i = m.Index + m.Length;
                    look = i;
                    if (string.CompareOrdinal(l, i, "<path>", 0, 6) == 0) continue;   // (cleaned already)
                    bool hid = m.Groups["hid"].Success;
                    var e = End(l, m.Index, i, hid || m.Groups["win"].Success);
                    if (hid && KeysFound.IsMatch(l.Substring(i))) continue;
                    if (hid && !HiddenKeys.IsMatch(l.Substring(Math.Max(0, m.Index - 40), Math.Min(40, m.Index))) && Rest(l.Substring(i, e.At - i))) continue;   // (a real secret, and words after it)
                    string head = hid ? "<hidden> " : m.Value;
                    if (head[0] == '\\') { int k = 0; while (k < head.Length && head[k] == '\\') k++; head = head.Substring(0, k); }
                    else if (head.StartsWith("//", StringComparison.Ordinal)) head = "//";
                    else if (head[0] == '~') head = "~/";
                    else if (head.StartsWith("..", StringComparison.Ordinal)) head = "";
                    o += l.Substring(at, m.Index - at) + head + Shown(l.Substring(i, e.At - i));
                    at = e.At; open = e.Open;
                    if (look < at) look = at;
                }
                if (open.Length > 0 && ExtEnd.IsMatch(l)) open = "";
                wide = l.Length >= 78;
                lines[n] = Names(o + l.Substring(at)) + cr;
            }
            return string.Join("\n", lines);
        }
    }
}
