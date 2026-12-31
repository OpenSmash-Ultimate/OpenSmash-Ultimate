// SPDX-License-Identifier: GPL-3.0-or-later
// A PC whose PATH lost Windows' own folders (a program that wrote PATH anew, or as plain text, so "%SystemRoot%\system32" stays
// unread): PowerShell, which sets OpenSmash up and builds it, "was not found", though it is there (0AD5509D).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenSmash.Core
{
    public static class WindowsPath
    {
        /// <summary>PATH with the folders it lacks at its end; as it was when it has them all</summary>
        public static string With(string path, IEnumerable<string> folders)
        {
            path ??= "";
            static string Plain(string folder) => folder.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
            var there = new HashSet<string>(path.Split(';').Select(Plain), StringComparer.OrdinalIgnoreCase);
            string[] missing = folders.Where(f => !there.Contains(Plain(f))).ToArray();
            return missing.Length == 0 ? path : string.Join(";", (path.Trim(';') == "" ? [] : new[] { path.TrimEnd(';') }).Concat(missing));
        }

        /// <summary>once, at the launcher's start: for it and for all it starts. The PC's own PATH is not touched.</summary>
        public static void Mend()
        {
            try
            {
                string system = Environment.SystemDirectory;
                string path = Environment.GetEnvironmentVariable("PATH");
                string mended = With(path, new[] { system, Path.Combine(system, "WindowsPowerShell", "v1.0") }.Where(Directory.Exists));
                if (mended != (path ?? "")) Environment.SetEnvironmentVariable("PATH", mended);
            }
            catch (Exception) { }   // (a PATH that takes no more: as it was)
        }
    }
}
