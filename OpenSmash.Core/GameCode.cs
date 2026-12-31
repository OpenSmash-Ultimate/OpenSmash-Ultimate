// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.4) Is a crashed game's code the code everybody else has? The game's library, build\ssbu_game.dll, is made on each PC, and the
// same version should give the same code everywhere: its file still differs from PC to PC in its link time and commit, so the file's own
// checksum says nothing, and the code's does. Sent with a crash of a pre-release (BetaReport.cs, fault_code_sum), it tells whether an
// offset in the library can be looked up in ours, and whether a file went wrong on that PC. Of the code only: no path, no name.
//
// The whole code is read for it (about 0.9 GB): only when a crash is reported, never at a start, never while a game runs; after Limit
// seconds it is given up and the crash goes without it. tools/dev/code_sum.py makes the same sum of our own library.
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace OpenSmash.Core
{
    static class GameCode
    {
        public const string Library = "ssbu_game.dll";
        const int Limit = 20;

        /// <summary>the first 16 hex digits of the SHA-256 of the library's .text section, as the file has it. stamp: only if the library was linked then
        /// (8 hex digits, as FaultEvent.Stamp: a crash of before an update was another file's); null: whatever is there. Null: no
        /// such file, not of this form, another stamp, or too slow a disk. Never throws.</summary>
        public static string Sum(string root, string stamp = null, int limit = Limit)
        {
            try
            {
                // (several crashes of one library are found at once, BetaReport.LookBack: read once)
                var file = new FileInfo(Path.Combine(root, "build", Library));
                if (!file.Exists) return null;
                string key = file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks + "|" + stamp;
                lock (_last)
                {
                    if (_last[0] != key) { _last[1] = Read(file.FullName, stamp, limit); _last[0] = key; }
                    return _last[1];
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }
        static readonly string[] _last = new string[2];

        static string Read(string path, string stamp, int limit)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
                var head = new byte[4096];
                int n = f.ReadAtLeast(head, head.Length, false), pe = n >= 64 ? BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(0x3C)) : -1;
                if (pe < 64 || pe > n - 24 || head[0] != 'M' || head[1] != 'Z' || BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(pe)) != 0x4550) return null;
                if (stamp != null && BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(pe + 8)).ToString("x8") != stamp) return null;
                int sections = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(pe + 6)), at = pe + 24 + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(pe + 20));
                for (int i = 0; i < sections && at + 40 <= n; i++, at += 40)
                {
                    if (Encoding.ASCII.GetString(head, at, 8).TrimEnd('\0') != ".text") continue;
                    long left = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(at + 16));
                    f.Position = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(at + 20));
                    using var sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var part = new byte[1 << 20];
                    var clock = Stopwatch.StartNew();
                    while (left > 0)
                    {
                        int got = f.Read(part, 0, (int)Math.Min(left, part.Length));
                        if (got <= 0 || clock.Elapsed.TotalSeconds >= limit) return null;
                        sum.AppendData(part, 0, got);
                        left -= got;
                    }
                    return Convert.ToHexString(sum.GetHashAndReset(), 0, 8).ToLowerInvariant();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or CryptographicException) { }
            return null;
        }
    }
}
