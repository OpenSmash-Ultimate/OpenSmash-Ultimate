// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.4) Linux and macOS: the install's own launcher takes a newer release's and goes on in it, as OpenSmash.exe does on Windows
// (Updater.ReplaceLauncherAsync, StartUpdated, RestoreOld). There a release's launcher is an archive (tar.gz) with one program, or the
// .app, in it. It is unpacked beside the one that runs, has to run once without a window, and only then takes its place; the one of before
// stays beside it until the new one has shown its first page.
//   macOS: opened with `open -n`. Linux: the new program goes on in this same process (execve), so that what waits for it - the start
//   script, Steam in Game Mode, a container - sees no end.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class UnixLauncher
    {
        // (the names tools/launcher_fetch.py has too)
        const string Program = "OpenSmash-Launcher", App = "OpenSmash.Avalonia.app", Archived = "OpenSmash.Avalonia", Icons = "opensmash-fighter-icons.zip";
        const string Kept = ".OpenSmash-launcher.old", Stage = ".OpenSmash-take-";
        const long IconsMax = 16 << 20;

        /// <summary>what lies in the install's folder: the program, or the .app</summary>
        public static string Place(string root, bool mac) => Path.Combine(root, mac ? App : Program);
        static string Executable(string place, bool mac) => mac ? Path.Combine(place, "Contents", "MacOS", Archived) : place;

        /// <summary>program (this one) is the install's own launcher, also when a folder on the way to it is a link (/home on Fedora Atomic)</summary>
        public static bool IsOwn(string root, bool mac, string program) => program != null && string.Equals(Real(program), Real(Executable(Place(root, mac), mac)),
            mac || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        static string Real(string path)
        {
            string full = Path.GetFullPath(path), at = Path.GetPathRoot(full);
            foreach (string part in full.Substring(at.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                at = Path.Combine(at, part);
                try { at = (Directory.Exists(at) ? (FileSystemInfo)new DirectoryInfo(at) : new FileInfo(at)).ResolveLinkTarget(true)?.FullName ?? at; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return at;
        }

        /// <summary>r is of an older version than the folder's files (tools/release_version.txt, as launcher_fetch.py's older_than_sources): its
        /// launcher would put its own files back</summary>
        public static bool OlderThanFolder(string root, SemVer r)
        {
            try
            {
                string f = Path.Combine(root, "tools", "release_version.txt");
                return File.Exists(f) && SemVer.TryParse(File.ReadAllText(f).Trim().TrimStart('v'), out var mine)
                    && (r.Major, r.Minor, r.Patch).CompareTo((mine.Major, mine.Minor, mine.Patch)) < 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>(tests) in place of the new program's own first run (null, or why it does not run), and of its start</summary>
        public static Func<string, string> TestRun;
        public static Action<string> TestStart;

        /// <summary>the release's launcher in the place of the install's own (checked, unpacked, tried); throws when it cannot, with the old one in its
        /// place. The caller then starts it (Start) and closes</summary>
        public static async Task TakeAsync(Release r, string root, bool mac, CancellationToken cancel = default)
        {
            string stage = Path.Combine(root, Stage + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);   // (a folder that cannot be written to: known before anything is downloaded)
            try
            {
                var file = r.Launcher[Releases.Platform];
                byte[] archive = await Releases.DownloadCheckedAsync(file, cancel).ConfigureAwait(false);
                await Task.Run(() => Put(archive, stage, root, mac), cancel).ConfigureAwait(false);
                try
                {   // (tools/launcher_fetch.py: this release's launcher is here)
                    string stamp = Path.Combine(root, "build", "cache", "launcher_release.txt");
                    Directory.CreateDirectory(Path.GetDirectoryName(stamp));
                    File.WriteAllText(stamp, r.Version + " " + file.Sha256 + "\n");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            finally { Gone(stage); }
        }

        static void Put(byte[] archive, string stage, string root, bool mac)
        {
            string name = mac ? App : Archived, fresh = Path.Combine(stage, name), place = Place(root, mac), old = Path.Combine(root, Kept);
            Unpack(archive, stage, name);
            if (!File.Exists(Executable(fresh, mac))) throw new InvalidDataException("the archive has no " + name);
            // (what this program writes carries no quarantine mark, unless a system decides otherwise; the bytes are the ones the release names)
            if (mac && OperatingSystem.IsMacOS()) Run("/usr/bin/xattr", ["-dr", "com.apple.quarantine", fresh], 30, out _);
            if ((TestRun ?? Runs)(Executable(fresh, mac)) is { } why) throw new InvalidOperationException("The new launcher does not run on this computer: " + why);
            Gone(old);
            bool was = File.Exists(place) || Directory.Exists(place);
            if (was) Move(place, old);
            try { Move(fresh, place); }
            catch { if (was) Move(old, place); throw; }
            string icons = Path.Combine(stage, Icons);
            if (File.Exists(icons))
                try { File.Move(icons, Path.Combine(root, Icons), true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (else as before: Fighters.cs)
        }

        /// <summary>the archive's program or .app, and on Linux the fighters' icons beside it. Only plain files and folders, nothing outside</summary>
        static void Unpack(byte[] archive, string stage, string wanted)
        {
            bool icons = wanted == Archived && (Environment.GetEnvironmentVariable("OPENSMASH_ICON_PACK") ?? "").Trim().ToLowerInvariant() is not ("0" or "off" or "false");
            using var tar = new TarReader(new GZipStream(new MemoryStream(archive), CompressionMode.Decompress));
            while (tar.GetNextEntry() is { } e)
            {
                string name = (e.Name.StartsWith("./", StringComparison.Ordinal) ? e.Name.Substring(2) : e.Name).TrimEnd('/');
                if (name.StartsWith('/') || name.Contains('\\') || name.Contains(':') || name.Split('/').Contains("..")) throw new InvalidDataException("unsafe path in the download: " + e.Name);
                bool own = name == wanted || name.StartsWith(wanted + "/", StringComparison.Ordinal), pack = icons && name == Icons && e.Length <= IconsMax;
                if (!own && !pack) continue;
                string to = Path.Combine(stage, name.Replace('/', Path.DirectorySeparatorChar));
                if (e.EntryType == TarEntryType.Directory) { Directory.CreateDirectory(to); continue; }
                if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) throw new InvalidDataException("not a plain file in the download: " + e.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                using (var f = File.Create(to)) e.DataStream?.CopyTo(f);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(to, (UnixFileMode)((e.Mode & (UnixFileMode)0b001_001_001) != 0 ? 0b111_101_101 : 0b110_100_100));
            }
        }

        // (--source-info prints a few lines and ends: tools/publish_avalonia.py asks every published launcher the same)
        static string Runs(string program)
        {
            int exit = Run(program, ["--source-info"], 90, out string said);
            return exit == 0 ? null : (exit == int.MinValue ? "no answer" : "exit " + exit) + (said.Length > 0 ? ", " + said : "");
        }

        /// <summary>a program's exit code (int.MinValue: it did not end in time, and was ended) and the last line of its errors</summary>
        static int Run(string program, string[] args, int seconds, out string said)
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string a in args) info.ArgumentList.Add(a);
            using var p = Process.Start(info) ?? throw new IOException(program + " did not start");
            var error = p.StandardError.ReadToEndAsync(); _ = p.StandardOutput.ReadToEndAsync();
            bool ended = p.WaitForExit(seconds * 1000);
            if (!ended) try { p.Kill(true); } catch (InvalidOperationException) { }
            said = ended && error.Wait(2000) ? error.Result.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "" : "";
            return ended ? p.ExitCode : int.MinValue;
        }

        static string[] Arguments(string root) => ["--updated", "--project", root];
        static (string Root, string Program) s_next;

        /// <summary>the new launcher, which goes on with the update that was begun (--updated); the caller closes this one. Throws when it cannot be
        /// started. Linux: it starts where this one's window is gone (GoOn)</summary>
        public static void Start(string root, bool mac)
        {
            string place = Place(root, mac);
            if (TestStart != null) { TestStart(place); return; }
            if (!mac) { s_next = (root, place); return; }
            // (open gives a program none of this one's variables: ours are handed on. An `open` that does not know --env, or cannot open it: straight)
            var args = new List<string> { "-n" };
            foreach (System.Collections.DictionaryEntry v in Environment.GetEnvironmentVariables())
                if (v.Key is string k && (k.StartsWith("OPENSMASH_", StringComparison.Ordinal) || k.StartsWith("SSBU_", StringComparison.Ordinal))) { args.Add("--env"); args.Add(k + "=" + v.Value); }
            args.Add(place); args.Add("--args"); args.AddRange(Arguments(root));
            int exit = Run("/usr/bin/open", [.. args], 30, out string said);
            if (exit is 0 or int.MinValue) return;   // (no answer in 30 seconds: it is opening it)
            Updater.Log(root, "open: exit " + exit + " " + said);
            var straight = new ProcessStartInfo(Executable(place, true)) { UseShellExecute = false, WorkingDirectory = root };
            foreach (string a in Arguments(root)) straight.ArgumentList.Add(a);
            using var p = Process.Start(straight) ?? throw new IOException("the new launcher did not start");
        }

        /// <summary>(Linux, at the very end of the program) the new launcher in this same process. It does not come back; when that fails, it is started
        /// beside this one, which ends; when the system refuses it, the old one is put back and started. A player is never left with nothing open</summary>
        public static void GoOn()
        {
            if (s_next.Program == null) return;
            var (root, program) = s_next; s_next = default;
            string why;
            try { why = "error " + Become(program, [program, .. Arguments(root)]); }
            catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
            Updater.Log(root, "the new launcher could not go on in this process (" + why + "): started beside it");
            try { Beside(program, root); return; }
            catch (Exception e) { why = e.Message; }
            Updater.Log(root, "the new launcher did not start (" + why + "); old one " + (RestoreOld(root, false) ? "put back" : "NOT put back"));
            try { Beside(program, root); }
            catch (Exception e) { Updater.Log(root, "nor did that one: " + e.Message); }
        }
        static void Beside(string program, string root)
        {
            var info = new ProcessStartInfo(program) { UseShellExecute = false, WorkingDirectory = root };
            foreach (string a in Arguments(root)) info.ArgumentList.Add(a);
            using var p = Process.Start(info) ?? throw new IOException("it did not start");
        }

        /// <summary>(tests) the C library's name and its execve's: Windows' has one that does the same</summary>
        public static (string Library, string Execve) Native = ("libc.so.6", "execve");
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)] delegate int Execve(IntPtr path, IntPtr argv, IntPtr environment);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Signal(int signal, IntPtr handler);

        /// <summary>program in the place of this one; comes back only when the system refuses, with its error. The environment is .NET's copy, as every
        /// program started from here gets it (WebViewStart.cs sets a variable for the web view alone)</summary>
        static int Become(string program, string[] args)
        {
            IntPtr library = NativeLibrary.Load(Native.Library);
            var execve = Marshal.GetDelegateForFunctionPointer<Execve>(NativeLibrary.GetExport(library, Native.Execve));
            var environment = new List<string>();
            foreach (System.Collections.DictionaryEntry v in Environment.GetEnvironmentVariables()) environment.Add(v.Key + "=" + v.Value);
            IntPtr path = Marshal.StringToCoTaskMemUTF8(program), argv = Strings(args), envp = Strings(environment);
            // (.NET ignores SIGPIPE, and what a program ignores the next one goes on ignoring, down to the game and the setup's scripts)
            if (OperatingSystem.IsLinux()) Marshal.GetDelegateForFunctionPointer<Signal>(NativeLibrary.GetExport(library, "signal"))(13, IntPtr.Zero);
            execve(path, argv, envp);
            return Marshal.GetLastPInvokeError();
        }
        /// <summary>a C list of strings, ended by a null (never given back: the program ends here)</summary>
        static IntPtr Strings(IReadOnlyList<string> texts)
        {
            IntPtr list = Marshal.AllocCoTaskMem((texts.Count + 1) * IntPtr.Size);
            for (int i = 0; i < texts.Count; i++) Marshal.WriteIntPtr(list, i * IntPtr.Size, Marshal.StringToCoTaskMemUTF8(texts[i]));
            Marshal.WriteIntPtr(list, texts.Count * IntPtr.Size, IntPtr.Zero);
            return list;
        }

        /// <summary>the launcher of before in its place again; false: there is none, or it cannot be moved</summary>
        public static bool RestoreOld(string root, bool mac)
        {
            string old = Path.Combine(root, Kept), place = Place(root, mac), bad = Path.Combine(root, Stage + Guid.NewGuid().ToString("N"));
            try
            {
                if (!File.Exists(old) && !Directory.Exists(old)) return false;
                if (File.Exists(place) || Directory.Exists(place)) Move(place, bad);
                Move(old, place);
                Gone(bad);
                try { File.Delete(Path.Combine(root, "build", "cache", "launcher_release.txt")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>the launcher of before, and what a take that was cut off left (an hour old: another launcher may be at it)</summary>
        public static void DropOld(string root)
        {
            Gone(Path.Combine(root, Kept));
            try
            {
                foreach (string left in Directory.GetFileSystemEntries(root, Stage + "*"))
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(left) > TimeSpan.FromHours(1)) Gone(left);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        static void Move(string from, string to) { if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to); }
        static void Gone(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
