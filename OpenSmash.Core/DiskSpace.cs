// "Save disk space" (the launcher's Settings > Storage): one setting, config\save_disk.txt ("on" / "off"), kept with the
// other settings so the installer and every update read the same copy. No file is on, the default since 0.6.4 (tools/save_disk.py,
// the same rule in every reader), after an update from an older version too. A decrypted copy of the game's data that is
// there (dump\modules\romfs.cfg without romfs.crypt) goes once the player's own game file is proven to do instead of it
// (CopyCleanup.cs, tools/free_copy.py); else it stays. OPENSMASH_SAVE_DISK_DEFAULT=off: no file is off, as 0.6.3.
//
// On, the build is run as with SSBU_DATA_IN_PLACE=1 and SSBU_TRIM=c,nsp,map,img (tools/build_game.py save_disk_apply,
// tools/install_opensmash.ps1): the game's data is read from the game's own file instead of a decrypted copy
// (about 14 GB less: the game files must stay where they are), and the disk a finished build no longer needs is given
// back (the generated C, the plain copy of a compressed package, the map file, SSBU_LINK_MAP=0, the generator's images), and the objects, the
// compiler and the prepared shaders are stored compressed by Windows (tools/compact.py: SSBU_COMPACT=obj,deps,shaders,nro,images,dll).
// A variable set by hand wins over it.
// The data part counts when the game's data is set up (a new install, or the set-up run again); the trim after the
// next build.
using System;
using System.IO;

namespace OpenSmash.Core
{
    public static class DiskSpace
    {
        public const string SettingFile = "save_disk.txt";
        /// <summary>what the build is run with when the setting is on (the installer's own names)</summary>
        public const string DataInPlace = "SSBU_DATA_IN_PLACE", Trim = "SSBU_TRIM", TrimWhat = "c,nsp,map,img";

        public static bool Saving(string root)
        {
            try
            {
                string f = Path.Combine(root, "config", SettingFile);
                if (File.Exists(f)) return File.ReadAllText(f).Trim().StartsWith("on", StringComparison.OrdinalIgnoreCase);
                return !(Environment.GetEnvironmentVariable("OPENSMASH_SAVE_DISK_DEFAULT") ?? "").Trim().Equals("off", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>the free space a new install asks for, in GB, with the setting off (tools\install_opensmash.ps1 $NeedDiskGb)</summary>
        public const double CopyNeedGb = 45;

        /// <summary>the same with it on (Get-SetupNeedGb there, the same four figures): 8 when Windows stores the build's files
        /// compressed and OpenSmash's own compiler makes most of the game; more without either</summary>
        public static double SetupNeedGb(bool compresses, bool slow) => compresses ? (slow ? 11 : 8) : (slow ? 18 : 11);

        /// <summary>whether Windows can store files of this folder's drive compressed: NTFS alone (Test-DriveCompresses)</summary>
        public static bool Compresses(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? "").DriveFormat == "NTFS"; }
            catch { return false; }
        }

        /// <summary>the file system's name when it is slow with the shaders' tens of thousands of files in one folder (exFAT, FAT32: about 5 times
        /// NTFS' time in the installs of our testers), else "". Windows; the Mac's installer says it itself (tools/mac/install_mac.py).
        /// tools/shader_aot.py slow_drive has the same names.</summary>
        public static string SlowForMany(string path)
        {
            if (!OperatingSystem.IsWindows()) return "";
            try { return SlowFormat(new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)) ?? "").DriveFormat); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
        }
        public static string SlowFormat(string format) => format.ToUpperInvariant() is "EXFAT" or "FAT32" or "FAT" ? format : "";

        /// <summary>whether OpenSmash's own compiler is known not to run here (Test-SlowCompiler)</summary>
        public static bool SlowCompiler(string root) =>
            SmartAppControl.On(SmartAppControl.State()) || File.Exists(Path.Combine(root, "build", "occ", "blocked.txt"));

        public static void SetSaving(string root, bool on)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", SettingFile), on ? "on\n" : "off\n");
        }

        /// <summary>the game data is read from the decrypted copy a set-up made (dump/modules/program-....nca, tools/build_game.py
        /// decrypt_once) - not from the player's own file, encrypted (romfs.crypt) or plain (a romfs.bin, a decrypted game file)</summary>
        static bool ReadsOwnCopy(string root)
        {
            try
            {
                if (GameSource.Sources(root).Count > 0) return false;
                string modules = Path.Combine(root, "dump", "modules");
                foreach (string raw in File.ReadAllLines(Path.Combine(modules, "romfs.cfg")))
                {
                    string name = raw.Trim().Split('/', '\\')[^1];
                    if (name.EndsWith(".nca", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(modules, name))) return true;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return false;
        }

        static readonly string[] Kinds = { "xci", "nsp", "nsz", "xcz", "nca" };

        /// <summary>for a report: why this install is as big as it is, in three words and no path. "save_disk on|off, game file
        /// xci|nsp|nsz|xcz|nca|romfs.bin|not known, 14 GB copy yes|no". Two seconds at most (the game's folder may be on a slow drive)</summary>
        public static string Facts(string root)
        {
            string kind = "not known";
            try { var look = System.Threading.Tasks.Task.Run(() => GameKind(root)); if (look.Wait(2000)) kind = look.Result; }
            catch (AggregateException) { }
            return "save_disk " + (Saving(root) ? "on" : "off") + ", game file " + kind + ", 14 GB copy " + (CopyCleanup.HasCopy(root) ? "yes" : "no");
        }

        static string GameKind(string root)
        {
            string Kind(string file) => Array.Find(Kinds, k => file.EndsWith("." + k, StringComparison.OrdinalIgnoreCase));
            string dump = Path.Combine(root, "dump");
            foreach (string cfg in new[] { "romfs_base.cfg", "romfs.cfg" })   // (the game's own data, below an update's)
            {
                string path = Path.Combine(dump, "modules", cfg);
                if (!File.Exists(path)) continue;
                var lines = File.ReadAllLines(path);
                string file = lines.Length == 0 ? "" : lines[0].Trim() == "layered" ? lines.Length > 2 ? lines[2].Trim() : "" : lines[0].Trim();
                var parts = file.Split('/', '\\');
                string folder = parts.Length > 1 ? parts[^2].ToLowerInvariant() : "";
                if (folder == "nsz" && parts.Length > 2 && parts[^3].Equals("dump", StringComparison.OrdinalIgnoreCase)) return "nsz";   // (our plain copy of it)
                if (folder == "modules") break;   // (our decrypted copy: what it was made from is in the game's folder)
                if (parts[^1].Equals("romfs.bin", StringComparison.OrdinalIgnoreCase)) return "romfs.bin";
                if (Kind(file) is string read) return read;
            }
            string list = Path.Combine(dump, "build_folders.txt"), said = File.Exists(list) ? Array.Find(File.ReadAllLines(list), l => l.StartsWith("game=", StringComparison.Ordinal)) : null;
            if (said == null || !Directory.Exists(said[5..].Trim())) return "not known";
            FileInfo most = null;   // (the game itself is the biggest of them)
            foreach (var f in new DirectoryInfo(said[5..].Trim()).EnumerateFiles())
                if (Kind(f.Name) != null && (most == null || f.Length > most.Length)) most = f;
            return most == null ? "not known" : Kind(most.Name);
        }

        /// <summary>what the switch's row says (locales/*.json hold both): nothing removes a copy that is read, so that the data is
        /// read from the game's file would not be true there</summary>
        public static string About(string root) => ReadsOwnCopy(root)
            ? "This install reads the game data from its own copy of 14 GB in dump, made by an earlier set-up. The copy stays: do not delete it by hand. What the build no longer needs is removed, and the rest is stored compressed. Counts from the next update."
            : "About 30 GB less: the game data is read from your own game files (keep them where they are: if one moves, the launcher asks where it went), what the build no longer needs is removed, and the rest is stored compressed. Counts from the next set-up or update.";
    }
}
