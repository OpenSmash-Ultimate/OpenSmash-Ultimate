// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.2) What stopped installs, updates and starts on Windows that the player can do something about, said plainly
// (CRASH_REVIEW_1512 U1, U3):
//  - Smart App Control (Windows 11's "App Control" in Windows Security). It blocks programs it does not know: the game
//    dies in the loader with exit code 0xC0E90002 (STATUS_SYSTEM_INTEGRITY_POLICY_VIOLATION) and an empty play.log; a
//    program the launcher or the installer starts fails with Windows error 4551 ("An Application Control policy has
//    blocked this file": clang in the build, the updated OpenSmash.exe). It has no per-app exception: the only fix is to
//    turn it off. Its state: HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy, VerifiedAndReputablePolicyState
//    (0 off, 1 on, 2 evaluation - it watches and does not block yet, and may turn itself on).
//  - A folder just unpacked that cannot be moved at once ("Access to the path ... is denied": an antivirus scanning the
//    new files), and an install folder Windows does not let the launcher write to (Program Files).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace OpenSmash.Core
{
    public static class SmartAppControl
    {
        /// <summary>the game's exit code when Smart App Control / App Control blocked it or a library it loads</summary>
        public const uint BlockedExitCode = 0xC0E90002;
        /// <summary>ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION: Process.Start, CreateProcess or LoadLibrary refused</summary>
        public const int BlockedWin32Error = 4551;

        public const string Advice =
            "Windows' Smart App Control blocked a file of OpenSmash. It has no exception for one program, so OpenSmash cannot run while it is on: " +
            "open Windows Security > App & browser control > Smart App Control settings, choose Off, then start OpenSmash again " +
            "(Windows cannot turn it back on without a reset, so decide knowingly). An antivirus with its own \"application control\" can do the same: allow the OpenSmash folder there.";

        /// <summary>the same with the file it was, where a log names it (tools/patient.py says it so)</summary>
        public const string FileAdvice =
            "Windows' application control blocked {0}. Smart App Control has no exception for one program, so OpenSmash cannot run while it is on. " +
            "To turn it off: Windows Security > App & browser control > Smart App Control settings > Off (Windows cannot turn it back on without a reset). On a company's or a school's PC, ask its administrator.";

        static readonly System.Text.RegularExpressions.Regex Named = new(@"application control blocked (?<f>[^\r\n]+?) \(WinError ");

        /// <summary>the file these lines name, the last one; else Antivirus.SomeFile</summary>
        public static string File(System.Collections.Generic.IEnumerable<string> lines)
        {
            string file = Antivirus.SomeFile;
            foreach (string line in lines)
                if (line != null && Named.Match(line) is { Success: true } m) file = m.Groups["f"].Value;
            return file;
        }

        /// <summary>the policy state in the registry: 0 off, 1 on, 2 evaluation; null when not on Windows or not readable</summary>
        public static int? State()
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CI\Policy");
                return key?.GetValue("VerifiedAndReputablePolicyState") is int v ? v : null;
            }
            catch { return null; }
        }

        /// <summary>on and blocking (1); evaluation (2) blocks nothing yet</summary>
        public static bool On(int? state) => state == 1;

        /// <summary>the game's exit code says Smart App Control / App Control stopped it</summary>
        public static bool BlockedExit(int? exitCode) => exitCode is int c && unchecked((uint)c) == BlockedExitCode;

        /// <summary>an exception (or one inside it) is Windows' 4551</summary>
        public static bool Blocked(Exception e)
        {
            for (var x = e; x != null; x = x.InnerException)
            {
                if (x is Win32Exception w && w.NativeErrorCode == BlockedWin32Error) return true;
                if ((x.HResult & 0xFFFF) == BlockedWin32Error && (x.HResult >> 16 & 0x1FFF) == 7) return true;   // (HRESULT_FROM_WIN32)
                if (Mentions(x.Message)) return true;
            }
            return false;
        }

        /// <summary>a log or a message shows the block: "Application Control policy", WinError 4551, 0xC0E90002</summary>
        public static bool Mentions(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.Contains("Application Control policy", StringComparison.OrdinalIgnoreCase)
                || text.Contains("WinError 4551", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Win32Exception (4551)", StringComparison.OrdinalIgnoreCase)
                || text.Contains("error 4551", StringComparison.OrdinalIgnoreCase)
                || text.Contains("C0E90002", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>(0.6.5) an antivirus that holds a file of OpenSmash for a virus or unwanted software: Windows' errors 225 and 226. The player is
    /// told which file and where to give it back; nothing here tries again by itself, works around it or changes a setting of it.</summary>
    public static class Antivirus
    {
        public const string Advice = "An antivirus blocked {0}. If you trust OpenSmash, open Windows Security > Virus & threat protection > Protection history (or your antivirus's own list), restore the file, then try again.";
        /// <summary>in place of a file that nothing names</summary>
        public const string SomeFile = "a file of OpenSmash";

        static readonly System.Text.RegularExpressions.Regex Named = new(@"An antivirus blocked (?<f>[^\r\n]+?) \(");
        static readonly System.Text.RegularExpressions.Regex Words = new(@"WinError 22[56]\b|Win32Exception \(22[56]\)|0?x?800700E[12]\b|\ban antivirus blocked ", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        public static bool Mentions(string text) => !string.IsNullOrEmpty(text) && Words.IsMatch(text);

        /// <summary>an exception (or one inside it) is Windows' 225 or 226</summary>
        public static bool Blocked(Exception e)
        {
            for (var x = e; x != null; x = x.InnerException)
                if (x is Win32Exception { NativeErrorCode: 225 or 226 } || unchecked((uint)x.HResult) is 0x800700E1 or 0x800700E2 || Mentions(x.Message)) return true;
            return false;
        }

        /// <summary>the file these lines name (tools/patient.py says it so), the last one; the release's own program when only that could not be
        /// put in place; else SomeFile</summary>
        public static string File(System.Collections.Generic.IEnumerable<string> lines)
        {
            string file = null;
            foreach (string line in lines)
            {
                if (line == null || !Mentions(line)) continue;
                if (Named.Match(line) is { Success: true } m && m.Groups["f"].Value != SomeFile) file = m.Groups["f"].Value;
                else if (line.Contains("prebuilt runtime", StringComparison.OrdinalIgnoreCase)) file ??= @"build\ssbu.exe";
            }
            return file ?? SomeFile;
        }
    }

    public static class InstallFiles
    {
        /// <summary>attempts and the first wait of Move's retries (the wait doubles, at most 2 s): about 10 s in all</summary>
        public static int Attempts = 10, FirstWaitMs = 250;

        /// <summary>a file or a folder moved to "to" (which must not exist, but for a file with overwrite). A move refused for access or a file in use
        /// (an antivirus scanning what was just unpacked) is tried again with a growing wait; then the entry is copied and
        /// the original deleted as far as it can be (a copy that worked is what counts). Returns how it went: "moved",
        /// "moved after N tries", "copied". Throws the last error when the copy fails too.</summary>
        public static string Move(string from, string to, Action<string> log = null, CancellationToken ct = default, bool overwrite = false)
        {
            bool dir = Directory.Exists(from);
            Exception last = null;
            int wait = FirstWaitMs;
            for (int i = 1; i <= Math.Max(1, Attempts); i++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (dir) Directory.Move(from, to); else File.Move(from, to, overwrite);
                    return i == 1 ? "moved" : "moved after " + i + " tries";
                }
                catch (Exception e) when (e is UnauthorizedAccessException || e is IOException)
                {
                    if (e is DirectoryNotFoundException || e is FileNotFoundException) throw;
                    last = e;
                    log?.Invoke("move of " + Path.GetFileName(from) + " refused (" + e.Message + "), try " + i);
                    if (i < Attempts) { Thread.Sleep(wait); wait = Math.Min(wait * 2, 2000); }
                }
            }
            try
            {
                if (dir) CopyTree(from, to, ct); else File.Copy(from, to, overwrite);
            }
            catch (Exception e) when (e is UnauthorizedAccessException || e is IOException)
            {
                throw new IOException(e.Message + " (moving " + Path.GetFileName(from) + " was refused too: " + last?.Message + ")", e);
            }
            try { if (dir) Directory.Delete(from, true); else File.Delete(from); } catch { }   // (the copy is what counts)
            return "copied";
        }

        static void CopyTree(string from, string to, CancellationToken ct)
        {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.EnumerateFiles(from))
            {
                ct.ThrowIfCancellationRequested();
                string dst = Path.Combine(to, Path.GetFileName(f));
                Exception last = null;
                for (int i = 0; i < 5; i++)
                {
                    try { File.Copy(f, dst, true); last = null; break; }
                    catch (Exception e) when (e is UnauthorizedAccessException || e is IOException) { last = e; Thread.Sleep(200 << i); }
                }
                if (last != null) throw last;
            }
            foreach (string d in Directory.EnumerateDirectories(from)) CopyTree(d, Path.Combine(to, Path.GetFileName(d)), ct);
        }

        /// <summary>whether files can be made in folder (made when missing; what is made here is removed again). null when
        /// they can, else the sentence for the player: Program Files and other protected folders need another place.</summary>
        public static string CannotWrite(string folder)
        {
            string full;
            try { full = Path.GetFullPath(folder); } catch (Exception e) { return "The folder name is not usable (" + e.Message + ")."; }
            // the nearest folder that exists: the test file goes there, nothing is left behind
            string probeDir = full;
            while (!string.IsNullOrEmpty(probeDir) && !Directory.Exists(probeDir)) probeDir = Path.GetDirectoryName(probeDir);
            if (string.IsNullOrEmpty(probeDir)) return "The drive of " + full + " cannot be found.";
            // (0.6.7) A folder that is not there yet is tried by making a folder, as the setup does: Windows lets a player make
            // folders in C:\ but no files, so C:\OpenSmash was refused although it would have worked.
            string name = ".opensmash-write-test-" + Guid.NewGuid().ToString("N").Substring(0, 8), madeDir = null, probe = Path.Combine(probeDir, name);
            try
            {
                if (!Directory.Exists(full)) { Directory.CreateDirectory(probe); madeDir = probe; probe = Path.Combine(probe, "file"); }
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                if (madeDir != null) Directory.Delete(madeDir);
                return null;
            }
            catch (Exception e) when (e is UnauthorizedAccessException || e is IOException)
            {
                try { if (File.Exists(probe)) File.Delete(probe); if (madeDir != null && Directory.Exists(madeDir)) Directory.Delete(madeDir); } catch { }
                return "Windows does not let OpenSmash write to " + full + " (" + e.Message + ")" +
                       (Protected(full) ? ": folders like Program Files are only for installed programs." : ".") +
                       " Choose a folder of your own instead, for example " + Suggested() + ".";
            }
        }

        /// <summary>Program Files (both), Windows: folders a program may not write to without administrator rights</summary>
        public static bool Protected(string path)
        {
            foreach (var sf in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows })
            {
                string p;
                try { p = Environment.GetFolderPath(sf); } catch { continue; }
                if (string.IsNullOrEmpty(p)) continue;
                p = p.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                if ((path.TrimEnd('\\', '/') + Path.DirectorySeparatorChar).StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>(not Documents: OneDrive keeps that folder on many PCs, and would upload the game)</summary>
        public static string Suggested()
        {
            string home = "";
            try { home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } catch { }
            return string.IsNullOrEmpty(home) ? @"C:\Games\OpenSmash" : Path.Combine(home, "Games", "OpenSmash");
        }

        /// <summary>where the OpenSmash folder can go when Windows refuses the chosen place: the first of these that takes files
        /// and has needGb free (else the first that takes files): the same drive, the player's Games folder, C:\, the folder for a
        /// player's own programs. null: none of them. free: a drive's room in bytes, null when it cannot be told.</summary>
        public static string OtherPlace(string refused, double needGb, Func<string, long?> free, IEnumerable<string> places = null)
        {
            string first = null;
            if (places == null)
            {
                string Of(Environment.SpecialFolder f) { try { return Environment.GetFolderPath(f); } catch { return ""; } }
                string home = Of(Environment.SpecialFolder.UserProfile), local = Of(Environment.SpecialFolder.LocalApplicationData), root = "";
                try { root = Path.GetPathRoot(Path.GetFullPath(refused)); } catch { }
                places = new[] { root, home.Length > 0 ? Path.Combine(home, "Games") : "", @"C:\", local.Length > 0 ? Path.Combine(local, "Programs") : "" };
            }
            foreach (string at in places)
            {
                if (string.IsNullOrEmpty(at)) continue;
                string to = Path.Combine(at, "OpenSmash");
                try { if (File.Exists(to) || Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any()) continue; }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { continue; }
                if (CannotWrite(to) != null) continue;
                if (first == null) first = at;
                if (free(at) is long room && room / 1e9 >= needGb) return at;
            }
            return first;
        }
    }
}
