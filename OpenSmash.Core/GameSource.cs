// SPDX-License-Identifier: GPL-3.0-or-later
// The game's own file that the game data is read from in place ("Save disk space", on by default since 0.6.4): the
// .xci / .nsp / .nca the player set up from. dump\modules\romfs.crypt names it (with the bytes of it that are encrypted),
// as do romfs.cfg, romfs_base.cfg and romfs_vanilla.cfg (tools/nca.py romfs-cfg --in-place, runtime/hle_fs.c). If the
// player moves, renames or deletes that file, or its drive is not connected, the game cannot read its data. The launcher
// then says so before a game starts and in Verify game files, and offers to pick where the file is now: Relink rewrites
// those lines to the new place - nothing is downloaded, set up or built again.
// A file picked is taken only when it holds the same game data: the RomFS header the install reads from it (romfs_base.cfg
// or romfs.cfg's offset, decrypted with romfs.crypt's key) must be one, and the file must reach as far as romfs.crypt
// says; the samples romfs.crypt has of it must be in it too. The files rewritten are kept as they were beside them (<name>.before-relink, the first time).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OpenSmash.Core
{
    public static class GameSource
    {
        public const string CryptName = "romfs.crypt";
        static readonly string[] Cfgs = { "romfs_base.cfg", "romfs_vanilla.cfg", "romfs.cfg" };   // (romfs.cfg last: Relink)

        static string Modules(string root) => Path.Combine(root, "dump", "modules");

        static bool Inside(string root, string path)
        {
            try
            {
                string a = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, b = Path.GetFullPath(path);
                return b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        }

        /// <summary>one place, by the game's own rule (runtime/hle_fs.c rom_same_path: either slash, either case, on every system)</summary>
        static bool Same(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a.Trim()).Replace('/', '\\'), Path.GetFullPath(b.Trim()).Replace('/', '\\'), StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        }

        sealed record CryptLine(string File, long From, long To, long Nca, byte[] Key, byte[] Counter);

        sealed record Sample(string File, long At, int Size, uint Crc);

        /// <summary>romfs.crypt's samples ("file\t=\tat\tsize\tcrc32", tools/update.py patch_samples): pieces of a file read in
        /// place, decrypted, that the same file has</summary>
        static List<Sample> ReadSamples(string root)
        {
            var list = new List<Sample>();
            try
            {
                foreach (string line in File.ReadAllLines(Path.Combine(Modules(root), CryptName)))
                {
                    var p = line.Split('\t');
                    if (p.Length == 5 && p[1] == "=" && long.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out long at)
                        && int.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out int size) && size <= 65536
                        && uint.TryParse(p[4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint crc)) list.Add(new Sample(p[0], at, size, crc));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return list;
        }

        static List<CryptLine> ReadCrypt(string root)
        {
            var list = new List<CryptLine>();
            try
            {
                foreach (string line in File.ReadAllLines(Path.Combine(Modules(root), CryptName)))
                {
                    var p = line.Split('\t');
                    if (p.Length != 6 || p[4].Length != 32 || p[5].Length != 16) continue;
                    if (!long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out long from)
                        || !long.TryParse(p[2], NumberStyles.None, CultureInfo.InvariantCulture, out long to)
                        || !long.TryParse(p[3], NumberStyles.None, CultureInfo.InvariantCulture, out long nca)) continue;
                    try { list.Add(new CryptLine(p[0], from, to, nca, Convert.FromHexString(p[4]), Convert.FromHexString(p[5]))); }
                    catch (FormatException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return list;
        }

        /// <summary>the game's own files the data is read from in place: the files romfs.crypt names (distinct, in its order)
        /// that romfs.cfg reads. A file the set-up was run from before keeps its line in romfs.crypt: not asked for any more
        /// (its line pointed at the new file as well had the game decrypt that one twice). Named as romfs.cfg has them, the names
        /// the game opens. Empty when the data is a copy of the installer's own (no romfs.crypt).</summary>
        public static List<string> Sources(string root)
        {
            string[] read = null;
            try { read = File.ReadAllLines(Path.Combine(Modules(root), "romfs.cfg")); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var out_ = new List<string>();
            foreach (string file in ReadCrypt(root).Select(c => c.File).Concat(ReadSamples(root).Select(s => s.File)).Distinct())
            {
                string name = read == null ? file : read.FirstOrDefault(l => l.Trim().Length > 2 && Same(l, file))?.Trim();
                if (name != null && !out_.Any(p => Same(p, name))) out_.Add(name);
            }
            return out_;
        }

        /// <summary>the in-place sources that are not there now (moved, renamed, deleted, or on a drive not connected)</summary>
        public static List<string> Missing(string root) => Sources(root).Where(p => !File.Exists(p)).ToList();

        /// <summary>`file` is named like the plain copy an install makes of an .nsz: ...\dump\nsz\name (of this install, or of where it was before)</summary>
        public static bool PlainCopy(string file)
        {
            var parts = file.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 4 && parts[^2].Equals("nsz", StringComparison.OrdinalIgnoreCase) && parts[^3].Equals("dump", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>the folder was moved, or copied from another PC, and its game is read from the plain copy OpenSmash made of an .nsz (dump/nsz),
        /// which came along: pointed at where it is now, so that nobody is asked for a file of ours. Only a file that lies in this install's own
        /// dump/nsz is ever taken, and only when it holds the same data. Never throws. The build does the same: tools/build_game.py
        /// relocate_plain_copies. Returns the files found.</summary>
        public static List<string> FollowFolder(string root)
        {
            var found = new List<string>();
            try
            {
                foreach (string old in Missing(root))
                {
                    if (!PlainCopy(old)) continue;
                    string here = Path.Combine(Path.GetFullPath(root), "dump", "nsz", old.Split('/', '\\')[^1]);
                    var file = new FileInfo(here);
                    if (!file.Exists || file.LinkTarget != null || Holds(root, old, here) != "") continue;
                    Relink(root, old, here);
                    found.Add(here);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }   // (the player is asked, as before)
            return found;
        }

        /// <summary>(cfg line) the RomFS image's offset in `file` by romfs_base.cfg or a one-image romfs.cfg ("file\noffset");
        /// -1 when no cfg says</summary>
        static long ImageOffset(string root, string file)
        {
            var names = Twins(root, file);
            foreach (string name in new[] { "romfs_base.cfg", "romfs.cfg" })
                try
                {
                    var lines = File.ReadAllLines(Path.Combine(Modules(root), name)).Select(l => l.Trim()).Where(l => l != "").ToArray();
                    if (lines.Length >= 2 && lines[0] != "layered" && names.Any(n => Same(lines[0], n))
                        && long.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out long off)) return off;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            return -1;
        }

        /// <summary>16 bytes of `f` at `pos` decrypted as runtime/hle_fs.c does (AES-128-CTR, the counter's first 8 bytes
        /// then the block number of pos - nca, big-endian)</summary>
        static byte[] Decrypt16(FileStream f, CryptLine c, long pos)
        {
            var data = new byte[16];
            f.Position = pos;
            int got = 0;
            while (got < 16) { int n = f.Read(data, got, 16 - got); if (n <= 0) throw new EndOfStreamException(); got += n; }
            ulong block = (ulong)(pos - c.Nca) >> 4;
            var iv = new byte[16];
            Array.Copy(c.Counter, iv, 8);
            for (int i = 0; i < 8; i++) iv[8 + i] = (byte)(block >> (56 - 8 * i));
            using var aes = Aes.Create();
            aes.Key = c.Key;
            var stream = aes.EncryptEcb(iv, PaddingMode.None);
            for (int i = 0; i < 16; i++) data[i] ^= stream[i];
            return data;
        }

        static uint Crc32(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++) crc = crc >> 1 ^ (0xEDB88320 & (0u - (crc & 1)));
            }
            return ~crc;
        }

        /// <summary>a sample's bytes of `f`, decrypted where a line of romfs.crypt says so</summary>
        static byte[] Read(FileStream f, IEnumerable<CryptLine> lines, long at, int size)
        {
            var data = new byte[size];
            f.Position = at;
            f.ReadExactly(data);
            foreach (var c in lines.Where(c => c.From < at + size && c.To > at))
            {
                long lo = Math.Max(at, c.From), hi = Math.Min(at + size, c.To), first = (lo - c.Nca) >> 4, last = (hi - 1 - c.Nca) >> 4;
                var stream = new byte[(last - first + 1) * 16];
                for (long b = first; b <= last; b++)
                {
                    int o = (int)(b - first) * 16;
                    Array.Copy(c.Counter, 0, stream, o, 8);
                    for (int i = 0; i < 8; i++) stream[o + 8 + i] = (byte)((ulong)b >> (56 - 8 * i));
                }
                using var aes = Aes.Create();
                aes.Key = c.Key;
                stream = aes.EncryptEcb(stream, PaddingMode.None);
                for (long k = lo; k < hi; k++) data[k - at] ^= stream[k - c.Nca - first * 16];
            }
            return data;
        }

        /// <summary>'' when `candidate` can stand for `old` (the same game data), else why not, in words</summary>
        public static string Fits(string root, string old, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate)) return "that file is not there";
            if (Inside(Path.Combine(root, "dump"), candidate)) return "that file is one of the install's own, not the game's";
            return Holds(root, old, candidate);
        }

        /// <summary>'' when `candidate`, which is there, holds the game data that the install reads from `old`, else why not</summary>
        static string Holds(string root, string old, string candidate)
        {
            var lines = ReadCrypt(root).Where(c => Same(c.File, old)).ToList();
            var samples = ReadSamples(root).Where(s => Same(s.File, old)).ToList();
            if (lines.Count == 0 && samples.Count == 0) return "the install does not read " + old;
            long length = new FileInfo(candidate).Length, need = lines.Select(c => c.To).Concat(samples.Select(s => s.At + s.Size)).Max();
            if (length < need) return "that file is smaller than the game's data the install reads (" + length.ToString("N0", CultureInfo.InvariantCulture)
                                       + " bytes, at least " + need.ToString("N0", CultureInfo.InvariantCulture) + " needed): another file, or a copy cut short";
            long image = ImageOffset(root, old);
            var at = image >= 0 ? lines.FirstOrDefault(c => image >= c.From && image + 16 <= c.To) : null;
            try
            {
                using var f = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (at != null)
                {
                    // (a RomFS image starts with its header's size, 0x50, as a 64-bit number)
                    var head = Decrypt16(f, at, image);
                    if (BitConverter.ToUInt64(head, 0) != 0x50) return "that file does not hold the same game data (another dump, version or game)";
                }
                if (samples.Any(s => Crc32(Read(f, lines, s.At, s.Size)) != s.Crc)) return "that file does not hold the same game data (another dump, version or game)";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException) { return "that file could not be read: " + e.Message; }
            return "";
        }

        /// <summary>`file` and the other names romfs.crypt has for the same data, line for line: the places it was moved to by a
        /// Relink that was cut short, or that an earlier set-up read it from</summary>
        static List<string> Twins(string root, string file)
        {
            var names = new List<string> { file };
            var all = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);   // (by name: an update read in place has thousands of lines)
            try
            {
                foreach (string line in File.ReadAllLines(Path.Combine(Modules(root), CryptName)))
                {
                    int tab = line.IndexOf('\t');
                    if (tab <= 0 || line.StartsWith(CryptHead, StringComparison.Ordinal)) continue;
                    if (!all.TryGetValue(line.Substring(0, tab), out var data)) all[line.Substring(0, tab)] = data = new SortedSet<string>(StringComparer.Ordinal);
                    data.Add(line.Substring(tab));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var own = all.Where(n => Same(n.Key, file)).SelectMany(n => n.Value).ToHashSet();
            if (own.Count > 0) names.AddRange(all.Where(n => !Same(n.Key, file) && own.SetEquals(n.Value)).Select(n => n.Key));
            return names;
        }

        const string CryptHead = "#romfs.crypt";

        /// <summary>romfs.crypt's lines changed, and its first line, which says how many there are and their sum without the names
        /// (tools/nca.py crypt_sum), written anew. A damaged one is not made to look whole: that throws.</summary>
        static void RewriteCrypt(string path, Func<List<string>, IEnumerable<string>> map) => RewriteLines(path, all =>
        {
            bool headed = all.Count > 0 && all[0].StartsWith(CryptHead, StringComparison.Ordinal);
            var lines = all.Skip(headed ? 1 : 0).Where(l => l.Trim() != "").ToList();
            string Head(List<string> of) => CryptHead + "\t" + of.Count + "\t"
                + Crc32(Encoding.UTF8.GetBytes(string.Concat(of.Select(l => l.Substring(l.IndexOf('\t') + 1) + "\n")))).ToString("x8", CultureInfo.InvariantCulture);
            if (headed && all[0] != Head(lines)) throw new IOException(path + " is damaged: set the game's data up again");
            var changed = map(lines).ToList();
            return headed ? changed.Prepend(Head(changed)) : changed;
        });

        /// <summary>the bytes of the file a line of romfs.crypt is about; none for another line</summary>
        static (long From, long To) Stretch(string line)
        {
            var p = line.Split('\t');
            long N(int i) => p.Length > i && long.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : 0;
            return p.Length == 5 && p[1] == "=" ? (N(2), N(2) + N(3)) : (N(1), N(2));
        }

        static void Rewrite(string path, Func<string, string> map) => RewriteLines(path, l => l.Select(map));

        static void RewriteLines(string path, Func<List<string>, IEnumerable<string>> map)
        {
            if (!File.Exists(path)) return;
            string text = File.ReadAllText(path);
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            bool trailing = lines.Count > 0 && lines[^1] == "";
            if (trailing) lines.RemoveAt(lines.Count - 1);
            var changed = map(lines).ToList();
            if (changed.SequenceEqual(lines)) return;
            string keep = path + ".before-relink";
            if (!File.Exists(keep)) File.Copy(path, keep);
            string tmp = path + ".tmp";
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            {
                f.Write(new UTF8Encoding(false).GetBytes(string.Join(nl, changed) + (trailing ? nl : "")));
                f.Flush(true);   // (really on the disk before it has the name: after a power cut an empty romfs.crypt has the game read encrypted bytes, with no word)
            }
            for (int i = 0; ; i++)
                try { File.Move(tmp, path, true); return; }
                catch (Exception e) when (i < 20 && (e is IOException or UnauthorizedAccessException)) { System.Threading.Thread.Sleep(50); }   // (a scanner has the file open for a moment)
        }

        /// <summary>every line naming `old` (the cfgs, romfs.crypt, and build_folders.txt's game folder when it was old's)
        /// pointed at `candidate`; the caller checked it with Fits first. Throws on a write that fails. Cut short anywhere, the
        /// data stays readable or the file is asked for again (Missing), and the next Relink ends the work: romfs.crypt first has the
        /// new place beside the old one, romfs.cfg, which the game reads, is the last to name it, and only then the old lines go.
        /// (Before 0.6.4 romfs.crypt came last: a stop before it, and the game read encrypted bytes as its data, with no word.)</summary>
        public static void Relink(string root, string old, string candidate)
        {
            string full = Path.GetFullPath(candidate);
            string crypt = Path.Combine(Modules(root), CryptName);
            // (a place that is still there keeps its lines in both: it is read as it is, and the cfg that names it stays right)
            var names = Twins(root, old).Where(n => Same(n, old) || !File.Exists(n)).ToList();
            static bool Of(string l, string file) { int tab = l.IndexOf('\t'); return tab > 0 && Same(l.Substring(0, tab), file); }
            // (the lines of the new place go: of a file that had that name before, or a move cut short. When a cfg reads that place now, as the
            // base in a package that holds the update too, only those about the same bytes)
            bool read = Cfgs.Any(name => { try { return File.ReadAllLines(Path.Combine(Modules(root), name)).Any(l => l.Trim().Length > 2 && Same(l, full)); } catch (IOException) { return false; } });
            RewriteCrypt(crypt, lines =>
            {
                var moved = lines.Where(l => Of(l, old)).Select(l => full + l.Substring(l.IndexOf('\t'))).Distinct().ToList();
                var over = moved.Select(Stretch).ToList();
                bool Stays(string l) { if (!Of(l, full)) return true; if (!read) return false; var s = Stretch(l); return !over.Any(o => s.From < o.To && s.To > o.From); }
                if (moved.Count > 0) return lines.Where(Stays).Concat(moved);
                if (lines.Any(l => Of(l, full))) return lines;   // (moved there already)
                throw new IOException("the install does not read " + old);   // (a cfg naming a file without lines: read as it is, encrypted)
            });
            foreach (string name in Cfgs)
                Rewrite(Path.Combine(Modules(root), name), l => l.Trim().Length > 2 && names.Any(n => Same(l, n)) ? full : l);
            try { RewriteCrypt(crypt, lines => lines.Where(l => Of(l, full) || !names.Any(n => Of(l, n)))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (lines nothing reads any more)
            // (the set-up's record: a repair or a set-up again then looks in the folder the file is in now)
            string folders = Path.Combine(root, "dump", "build_folders.txt");
            string oldDir = Path.GetDirectoryName(old) ?? "";
            Rewrite(folders, l => l.StartsWith("game=", StringComparison.OrdinalIgnoreCase) && oldDir != "" && Same(l.Substring(5), oldDir)
                                  ? "game=" + Path.GetDirectoryName(full) : l);
        }

        /// <summary>the player's update file when the update's data is read from it in place (tools/update.py left_where_it_is), else ""</summary>
        public static string Update(string root)
        {
            foreach (string name in new[] { "romfs.cfg", "romfs_vanilla.cfg" })   // (mods or not: the file has the same place in both)
                try
                {
                    var read = File.ReadAllLines(Path.Combine(Modules(root), name)).Select(l => l.Trim()).Where(l => l != "").ToArray();
                    if (read.Length > 3 && read[0] == "layered" && ReadSamples(root).Any(s => Same(s.File, read[3])))
                        return Same(read[2], read[3]) ? "" : read[3];   // (one package with the game and its update: the game's file)
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            return "";
        }

        /// <summary>the update file a copy can stand in for, so that the player may delete it: Update(), and nothing else reads that file;
        /// else "". A file that holds the game too, or that may (it can't be told), is never one.</summary>
        public static string Spare(string root)
        {
            string file = Update(root);
            return file != "" && OnlyTheUpdate(root, file) ? file : "";
        }

        /// <summary>whether nothing here names `file`, nor a file that may be the same one, but as the update's data (after the copy: nothing
        /// at all). What can't be told counts as no. The same rule as tools/update.py read_elsewhere.</summary>
        public static bool OnlyTheUpdate(string root, string file, bool copied = false)
        {
            try
            {
                string own = Path.Combine(Modules(root), "romfs_patch.bin");
                foreach (string cfg in Directory.GetFiles(Modules(root), "*.cfg"))
                {
                    var read = File.ReadAllLines(cfg).Select(l => l.Trim()).Where(l => l != "").ToArray();
                    for (int i = 0; i < read.Length; i++)
                    {
                        if (!Path.IsPathRooted(read[i]) || Same(read[i], own)) continue;
                        if (Same(read[i], file)) { if (copied || i != 3 || read[0] != "layered") return false; }
                        else if (Length(read[i]) == Length(file)) return false;   // (another name of one file: a link, a drive with two letters)
                    }
                }
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        }

        static long Length(string file) { using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return f.Length; }

        /// <summary>what is said once the copy is made: the file can go, or it has to stay</summary>
        public static string CopySaid(string root, string file, Func<string, string> t) =>
            t(OnlyTheUpdate(root, file, copied: true) ? CopyDone : KeepAfter) + "\n" + file;

        /// <summary>how many bytes "Make my own copy" writes (tools/update.py own_copy): from the first sample to the last</summary>
        public static long UpdateBytes(string root)
        {
            var samples = ReadSamples(root);
            return samples.Count == 0 ? 0 : samples.Max(s => s.At + s.Size) - samples.Min(s => s.At);
        }

        /// <summary>how much of it is written, 0 to 99; -1 before the first byte</summary>
        public static int CopyPercent(string root, long bytes)
        {
            try
            {
                var half = new FileInfo(Path.Combine(Modules(root), "romfs_patch.bin.partial"));
                long start = ReadSamples(root).Select(s => s.At).DefaultIfEmpty(0).Min();
                return !half.Exists || bytes <= 0 || half.Length < start ? -1 : (int)Math.Clamp((half.Length - start) * 99 / bytes, 0, 99);
            }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
        }

        /// <summary>why "Make my own copy" cannot start now, in the player's language, or ""</summary>
        public static string CopyProblem(string root, Func<string, string> t)
        {
            double need = (UpdateBytes(root) + (200L << 20)) / 1e9, free;
            try { free = new DriveInfo(Path.GetFullPath(Modules(root))).AvailableFreeSpace / 1e9; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }   // (tools/update.py looks again)
            return free >= need ? "" : string.Format(CultureInfo.CurrentCulture, t("Not enough free space: the copy needs {0:0.0} GB, {1:0.0} GB are free."), need, free);
        }

        public const string KeepTitle = "Keep your game files";
        /// <summary>said before an install that will read the player's files in place</summary>
        public const string KeepBefore = "OpenSmash reads the game from your own files, the game and its update. That saves a lot of disk space.\n\nDo not delete, move or rename these files after the install: the game does not start without them.";
        public const string KeepAfter = "The game needs these files to start. Do not delete, move or rename them:";
        public const string KeepCopy = "Do you want to delete the update file? First use Make my own copy in Settings > Storage.";
        public const string CopyTitle = "Update file";
        public const string CopyAbout = "The game needs this file: {0}. Do not delete or move it. With your own copy ({1:0.0} GB more) you can delete it.";
        public const string CopyAsk = "The update's data is copied into OpenSmash's folder ({0:0.0} GB). After that the game does not need the update file any more, and you can delete it.\n\nThis can take a few minutes. The game cannot be played meanwhile.";
        public const string CopyRuns = "Copying the update's data…";
        public const string CopyDone = "Done. You can delete the update file now.";
        public const string CopyFailed = "The copy was not made. Nothing was changed: keep the update file.";

        /// <summary>whether the next set-up will read the player's files in place, as far as can be said before it: "Save disk space" is on
        /// and no data is set up here yet. (Not on Linux and macOS, where the update's data is copied: tools/build_game.py SAVE_DISK. There the
        /// files the game reads are named after the set-up, KeepNow.)</summary>
        public static bool WillKeep(string root) => OperatingSystem.IsWindows() && DiskSpace.Saving(root) && !File.Exists(Path.Combine(Modules(root), "romfs.cfg"));

        /// <summary>what is said once after an install, for the files it reads now; "" when it reads none or it was said for them</summary>
        public static string KeepNow(string root, Func<string, string> t)
        {
            var files = Sources(root);
            if (files.Count == 0) return "";
            string said = Path.Combine(root, "dump", "keep_said.txt"), now = string.Join("\n", files);
            try
            {
                if (File.Exists(said) && File.ReadAllText(said).Trim() == now) return "";
                File.WriteAllText(said, now + "\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return t(KeepAfter) + "\n\n" + string.Join("\n", files) + (Spare(root) != "" ? "\n\n" + t(KeepCopy) : "");
        }

        public const string MissingGame = "The game cannot start: your game file is not where it was.";
        public const string MissingUpdate = "The game cannot start: your update file is not where it was.";
        public const string MissingWhat = "It was moved, renamed or deleted, or its drive is not connected. If you still have the file, show OpenSmash where it is: nothing is downloaded or built again.\n\nIf you do not have it any more, get the same file again, or run the set-up again with your game files.";
        public const string MissingPick = "Show where the file is now?";

        /// <summary>what the player is told when the source is missing</summary>
        public static string MissingText(string root, string missing, Func<string, string> t) =>
            t(Same(missing, Update(root)) ? MissingUpdate : MissingGame) + "\n\n  " + missing + "\n\n" + t(MissingWhat);
    }
}
