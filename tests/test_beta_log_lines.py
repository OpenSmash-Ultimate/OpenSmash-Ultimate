# SPDX-License-Identifier: GPL-3.0-or-later
"""play.log as a pre-release sends it (OpenSmash.Core/BetaClean.cs) hides players' names by the line that says them, so every "[tag]" the
runtime prints must be listed there: Closed (kept only in a known form: whatever talks of other players) or Open. A new tag fails here
until somebody has decided which one it is; and the files that know other players' names may print closed tags only."""
import os
import re
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RUNTIME = os.path.join(ROOT, "runtime")
# the files that handle other players' names, room codes or addresses: (file, open tags allowed there)
CLOSED_FILES = {"net_relay.c": (), "hle_net.c": (), "hle_online.c": (), "net_yuzu.c": (), "net_discord.c": (), "net_results.c": (), "hle_mod_share.c": (),
                "hle_friend_bridge.c": ()}
NEX_FILES = ("net_nex_core.c", "net_nex_match.c")
PRINT = re.compile(r'(?:fprintf\s*\(\s*stderr\s*,|(?<![a-z_])printf\s*\(|\bLOG\w*\s*\()\s*"(?:\\n)?\[([^\]"%\\]{1,24})\]')


def lists():
    with open(os.path.join(ROOT, "OpenSmash.Core", "BetaClean.cs"), encoding="utf-8") as f:
        text = f.read()
    got = {}
    for name in ("Closed", "Open", "OpenStarts"):
        body = re.search(r"string\[\] " + name + r" =\s*\{(.*?)\};", text, re.S).group(1)
        got[name] = re.findall(r'"([^"]+)"', body)
    return got


def printed():
    for name in sorted(os.listdir(RUNTIME)):
        if name.endswith((".c", ".cpp", ".h", ".mm", ".m")):
            with open(os.path.join(RUNTIME, name), encoding="utf-8", errors="replace") as f:
                for m in PRINT.finditer(f.read()):
                    yield name, m.group(1)


class BetaLogLines(unittest.TestCase):
    def test_every_tag_is_listed(self):
        l = lists()
        known = set(l["Closed"]) | set(l["Open"])
        new = sorted({f"{f}: [{t}]" for f, t in printed() if t not in known and not t.lower().startswith(tuple(l["OpenStarts"]))})
        self.assertEqual(new, [], "say in BetaClean.cs whether these lines can name a player (Closed, with their forms) or not (Open)")

    def test_no_tag_in_both(self):
        l = lists()
        self.assertEqual(set(l["Closed"]) & set(l["Open"]), set())

    def test_files_with_names_print_closed_tags(self):
        l = lists()
        seen = set()
        for f, t in printed():
            if f in CLOSED_FILES:
                seen.add(f)
                self.assertTrue(t in l["Closed"] or t in CLOSED_FILES[f], f"{f} prints [{t}], an open tag")
        for f in NEX_FILES:   # (they print through nex_log alone: hle_online.c's nex_log_line puts "[nex]" before each line)
            with open(os.path.join(RUNTIME, f), encoding="utf-8", errors="replace") as src:
                text = src.read()
            self.assertIn("nex_log(", text, f)
            self.assertNotRegex(text, r"fprintf\s*\(\s*stderr", f"{f} prints past nex_log")
            seen.add(f)
        self.assertEqual(sorted(seen), sorted((*CLOSED_FILES, *NEX_FILES)), "a file of the list prints nothing (renamed?)")


if __name__ == "__main__":
    unittest.main()
