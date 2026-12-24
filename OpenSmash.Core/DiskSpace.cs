// "Save disk space" (the launcher's Settings > Storage): one setting, config\save_disk.txt ("on" / "off"), kept with the
// other settings so the installer and every update read the same copy. On by default since 0.6.4 (tools/save_disk.py,
// the same rule in every reader): no file is on, except in an install whose game data was set up as a decrypted copy
// before (dump\modules\romfs.cfg without romfs.crypt: 0.6.3 or older, with it off) - that one stays off, and "off" is
// written so: nothing of it changes, and it never starts to need the game's own file. OPENSMASH_SAVE_DISK_DEFAULT=off:
// no file is off, as 0.6.3.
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
                if ((Environment.GetEnvironmentVariable("OPENSMASH_SAVE_DISK_DEFAULT") ?? "").Trim().Equals("off", StringComparison.OrdinalIgnoreCase)) return false;
                if (!CopySetUp(root)) return true;
                try { SetSaving(root, false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return false;
            }
            catch { return false; }
        }

        /// <summary>the game data was set up as a decrypted copy (romfs.cfg without romfs.crypt): an install from before
        /// Save disk space was the default, which keeps it off</summary>
        public static bool CopySetUp(string root)
        {
            string modules = Path.Combine(root, "dump", "modules");
            return File.Exists(Path.Combine(modules, "romfs.cfg")) && !File.Exists(Path.Combine(modules, "romfs.crypt"));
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

        /// <summary>whether OpenSmash's own compiler is known not to run here (Test-SlowCompiler)</summary>
        public static bool SlowCompiler(string root) =>
            SmartAppControl.On(SmartAppControl.State()) || File.Exists(Path.Combine(root, "build", "occ", "blocked.txt"));

        public static void SetSaving(string root, bool on)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", SettingFile), on ? "on\n" : "off\n");
        }
    }
}
