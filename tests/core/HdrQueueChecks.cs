// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.0) The HDR card's Quickplay line (OpenSmash.Core HdrQueue.cs) on made-up folders: it reads what tools/hdr_queue.py
// writes (tests/test_hdr.py HdrQueue checks the writing): hdr1 NA, hdr2 EU, hdr3 SA, a private code of the player's own,
// another lobby, Quickplay turned off.
using System;
using System.IO;
using OpenSmash.Core;

static class HdrQueueChecks
{
    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "os-hdrq-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", "version.ini"), "[v]\n");
            string server = Path.Combine(root, "config", "online_server.txt");
            File.WriteAllText(server, "# lobby\nauto\n");
            check(HdrQueue.CardLine(root) == "Quickplay: HDR queue (EU, code hdr2)", "HDR queue: no region known is EU, hdr2");
            File.WriteAllText(Path.Combine(root, "config", "server_region_auto.txt"), "na-east 40 1765700000\n");
            check(HdrQueue.CardLine(root) == "Quickplay: HDR queue (NA, code hdr1)", "HDR queue: Auto's pick NA East, hdr1");
            File.WriteAllText(Path.Combine(root, "config", "server_region.txt"), "sa\n");
            check(HdrQueue.CardLine(root) == "Quickplay: HDR queue (SA, code hdr3)", "HDR queue: a region picked wins, hdr3");
            // set by hdr_queue.py: the code in the file is the one shown
            string line = OfficialLobby.Default + " hdr3";
            File.WriteAllText(server, line + "\n");
            Directory.CreateDirectory(Path.Combine(root, "dump", "hdr"));
            File.WriteAllText(Path.Combine(root, "dump", "hdr", "queue.json"), "{\"before\": \"auto\", \"set\": \"" + line + "\"}");
            check(HdrQueue.Set(root) && HdrQueue.State(root).Kind == HdrQueue.Kind.Queue && HdrQueue.State(root).Code == "hdr3", "HDR queue: set, as hdr_queue.py wrote it");
            check(HdrQueue.PlayersLine(root, line) == "auto" && HdrQueue.PlayersLine(root, "lan") == "lan", "HDR queue: the player's own line is the one from before; one chosen since is the player's");
            File.Delete(Path.Combine(root, "dump", "hdr", "queue.json"));
            check(HdrQueue.PlayersLine(root, line) == line, "HDR queue: HDR's code without its mark is the player's");
            File.WriteAllText(server, OfficialLobby.Default + " friends\n");
            check(!HdrQueue.Set(root) && HdrQueue.CardLine(root) == "Quickplay: your private code friends", "HDR queue: the player's own private code is kept and shown");
            File.WriteAllText(server, "myserver.example:39420\n");
            check(HdrQueue.State(root).Kind == HdrQueue.Kind.None, "HDR queue: a server of one's own is not the official lobby");
            File.WriteAllText(server, "auto\n");
            File.WriteAllText(Path.Combine(root, "dump", "hdr", "quickplay.txt"), "off\n");
            check(HdrQueue.State(root).Kind == HdrQueue.Kind.Off, "HDR queue: hdr.py quickplay off");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
