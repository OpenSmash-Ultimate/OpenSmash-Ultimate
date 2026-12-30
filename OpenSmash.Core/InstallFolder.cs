// SPDX-License-Identifier: GPL-3.0-or-later
// The OpenSmash folder this PC's launcher set up (or was shown), for a launcher started somewhere else, such as the
// Downloads folder: %LOCALAPPDATA%\OpenSmash\project_folder.txt
// (macOS: ~/Library/Application Support/OpenSmash, Linux: ~/.local/share/OpenSmash). OPENSMASH_SETTINGS_DIR moves it (tests). Both Windows
// launchers read and write it, so either one opens the install the other one made.
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenSmash.Core
{
    public static class InstallFolder
    {
        static string RememberFile()
        {
            string dir = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "OpenSmash");
            return Path.Combine(dir, "project_folder.txt");
        }

        /// <summary>the remembered folder, "" when there is none (it may be gone: the caller checks)</summary>
        public static string Remembered()
        {
            try
            {
                string file = RememberFile();
                if (!File.Exists(file)) return "";
                return File.ReadLines(file, Encoding.UTF8).FirstOrDefault()?.Trim().Trim('"') ?? "";
            }
            catch { return ""; }
        }

        public static void Remember(string dir)
        {
            string file = RememberFile();
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, Path.GetFullPath(dir) + Environment.NewLine, new UTF8Encoding(false));
        }
    }
}
