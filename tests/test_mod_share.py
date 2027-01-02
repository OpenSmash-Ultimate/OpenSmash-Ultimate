"""A selected moveset in two Windows sharing peers, and the clean installer on its own."""
import hashlib
import os
from contextlib import ExitStack
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import mod_share as share  # noqa: E402
import mods  # noqa: E402

if os.name == "nt":
    import cc  # noqa: E402


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def fixture(root, version, plugin, name="Fighter"):
    folder = root / "mods" / name
    if version:
        write(folder / "info.toml", f'display_name = "Fighter"\nversion = "{version}"\n'.encode())
    write(folder / "plugin.nro", plugin)
    write(folder / "fighter/test/model/body/c80/skin.bin", b"common" * 3500)
    write(folder / "empty.marker", b"")
    write(root / "mods/Other/plugin.nro", b"unrelated")
    write(root / "skyline/plugins/other.nro", b"standalone")
    write(root / "dump/skyline/mods.txt", (name + "\nOther\n").encode())
    tree = mods.Tree(root)
    state = tree.load()
    state["mods"][name]["enabled"] = True
    tree.save(state)
    return folder


def bundle(folder, scratch):
    data = share.manifest(folder)
    scratch.mkdir(parents=True, exist_ok=True)
    share.package(folder, data, scratch / "data.part")
    return len(data), share.compare_hash(data)


class Install(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        root = Path(d.name)
        self.old = fixture(root, "1.0", b"old")
        self.new = fixture(root / "other", "1.1", b"new")
        self.tree = mods.Tree(root)
        self.scratch = root / "mods/.incoming/test"
        self.previous = share.compare_hash(share.manifest(self.old))
        self.args = (self.tree, self.scratch, "Fighter", *bundle(self.new, self.scratch), self.previous)

    def test_apply_failure_restores_the_old_folder_and_switches(self):
        state = self.tree.read_state()
        with patch.object(mods, "apply", side_effect=[mods.Error("failed"), None]) as apply:
            with self.assertRaises(mods.Error):
                share.install(*self.args)
            self.assertEqual(apply.call_count, 2)
        self.assertEqual((self.old / "plugin.nro").read_bytes(), b"old")
        self.assertEqual(self.tree.read_state(), state)

    def test_plugin_list_failure_rolls_back_an_otherwise_verified_update(self):
        state = self.tree.read_state()
        write(Path(self.tree.vanilla_cfg), b"synthetic")
        write(Path(self.tree.root) / "skyline/plugins/libarcropolis.nro", b"synthetic")
        with ExitStack() as stack:
            for name in ("vanilla_cfg", "characters_mod", "hide_shadowed_sources", "prcxml_redirects",
                         "missing_shares", "select_screen_arcropolis"):
                stack.enter_context(patch.object(mods, name))
            sync = stack.enter_context(patch("skyline.sync", side_effect=[OSError("unwritable"), []]))
            stack.enter_context(patch("skyline.cache_mod_plugins"))
            with self.assertRaisesRegex(mods.Error, "plugin list"):
                share.install(*self.args)
            self.assertEqual(sync.call_count, 2)
        self.assertEqual((self.old / "plugin.nro").read_bytes(), b"old")
        self.assertEqual(self.tree.read_state(), state)

    @unittest.skipIf(sys.version_info < (3, 11), "isolated Python requires tomllib")
    def test_launcher_isolated_python_can_import_install_helpers(self):
        root = Path(self.tree.root)
        tools = root / "tools"
        tools.mkdir()
        shutil.copy2(ROOT / "tools/mod_share.py", tools)
        # Isolated mode has the same script search path as the embedded Windows runtime.
        write(tools / "mods.py", b"class Tree:\n    def __init__(self, root): raise ValueError('installer reached')\n")
        scratch = root / "mods/.incoming/abc"
        scratch.mkdir()
        proc = subprocess.run([sys.executable, "-I", tools / "mod_share.py", "install", "abc",
                               "Fighter", "42", "digest", "new", ""], cwd=root, capture_output=True)
        self.assertNotEqual(proc.returncode, 0)
        self.assertEqual((scratch / "failure").read_text(), "installer reached")

    def test_disabled_matching_copy_is_enabled_without_replacing_it(self):
        root = Path(self.tree.root)
        state = self.tree.load()
        state["mods"]["Fighter"]["enabled"] = False
        self.tree.save(state)
        write(root / "dump/skyline/mods.txt", b"Other\n")
        with patch.object(mods, "apply") as apply:
            share.install(self.tree, self.scratch, "Fighter", *bundle(self.old, self.scratch), "new")
            apply.assert_called_once()
        self.assertTrue(self.tree.load()["mods"]["Fighter"]["enabled"])
        self.assertFalse((root / "mods/.share-backups").exists())

    def test_disabled_other_copy_is_replaced_only_when_agreed(self):
        root = Path(self.tree.root)
        state = self.tree.load()
        state["mods"]["Fighter"]["enabled"] = False
        self.tree.save(state)
        write(root / "dump/skyline/mods.txt", b"Other\n")
        with patch.object(mods, "apply"):
            with self.assertRaisesRegex(ValueError, "already has this name"):
                share.install(*self.args[:-1], "new")
            self.assertEqual((self.old / "plugin.nro").read_bytes(), b"old")
            share.install(*self.args[:-1], "off")
        self.assertEqual((self.old / "plugin.nro").read_bytes(), b"new")
        self.assertTrue(self.tree.load()["mods"]["Fighter"]["enabled"])
        self.assertEqual(next((root / "mods/.share-backups").glob("*/*/plugin.nro")).read_bytes(), b"old")

    def test_own_copy_that_is_turned_off_is_recognized(self):
        root = Path(self.tree.root)
        key = share.metadata(self.old)[0]
        want = share.compare_hash(share.manifest(self.old))
        self.assertIsNone(share.own_off(root, want, key, "Fighter"))   # (it runs)
        write(root / "dump/skyline/mods.txt", b"Other\n")
        self.assertEqual(share.own_off(root, want, key, "Fighter"), ("same", "Fighter"))
        self.assertEqual(share.own_off(root, want, key, "Fighter v2.0"), ("same", "Fighter"))
        self.assertEqual(share.own_off(root, "0" * 64, key, "Fighter"), ("differs", "Fighter"))
        self.assertIsNone(share.own_off(root, "0" * 64, key, "Fighter v2.0"))

    def test_comparison_counts_every_byte_the_game_reads_and_nothing_else(self):
        def now():
            return share.compare_hash(share.manifest(self.old))
        was = now()
        write(self.old / "info.toml", b"another note")
        write(self.old / "README.txt", b"read me")
        write(self.old / "Preview.PNG", b"picture")
        write(self.old / "ui/Thumbs.db", b"windows")
        self.assertEqual(now(), was)
        skin = self.old / "fighter/test/model/body/c80/skin.bin"
        skin = skin.rename(skin.with_name("x")).rename(skin.with_name("SKIN.bin"))
        self.assertEqual(now(), was)
        for path, data in ((skin, b"common" * 3499 + b"commoN"), (self.old / "config.json", b"{}"),
                           (self.old / "ui/readme.txt", b"x"), (self.old / "settings.toml", b"x"), (self.old / "list.txt", b"x")):
            before = now()
            write(path, data)
            self.assertNotEqual(now(), before, path)

    def test_an_edit_that_keeps_size_and_date_is_noticed(self):
        root = Path(self.tree.root)
        for path in self.old.rglob("*"):
            os.utime(path, ns=(10**18, 10**18))
        with patch.object(share, "settled", return_value=True):
            was = share.known_manifest(root, "Fighter")
            plugin = self.old / "plugin.nro"
            time.sleep(0.05)
            write(plugin, b"odl")
            os.utime(plugin, ns=(10**18, 10**18))
            self.assertNotEqual(share.known_manifest(root, "Fighter"), was)
            with patch.object(share, "file_hash", side_effect=AssertionError("read again")):
                share.known_manifest(root, "Fighter")

    @unittest.skipUnless(os.name == "nt", "session copies are Windows only")
    def test_session_copy_takes_the_place_of_the_players_own_until_the_game_ends(self):
        root = Path(self.tree.root)
        write(root / "mods/Same Costume/fighter/test/model/body/c80/x.bin", b"x")
        state = self.tree.load()
        for name in ("Fighter", "Other", "Same Costume"):
            state["mods"][name]["enabled"] = True
        self.tree.save(state)
        def on():
            return {n for n, m in self.tree.load()["mods"].items() if m["enabled"]}
        games = [subprocess.Popen([sys.executable, "-c", "input()"], stdin=subprocess.PIPE) for _ in range(3)]
        for g in games:
            self.addCleanup(g.stdin.close)
            self.addCleanup(g.wait, 5)
            self.addCleanup(g.kill)
        ids = [f"{g.pid:x}-0" for g in games]
        with patch.dict(os.environ, SSBU_SESSION_KEY="5a" * 32), patch.object(mods, "apply") as apply, \
                patch("subprocess.Popen"):
            for g in games:
                (root / "dump/skyline/run" / str(g.pid)).mkdir(parents=True)
            share.session_start(root, ids[0])
            base = share.session_dir(root, ids[0])
            plain = (self.scratch / "data.part").read_bytes()
            with (base / f"t_{ids[0]}.dat").open("r+b") as f:
                f.write(share.session_xor(b"\x5a" * 32, 0, plain))
            _, _, _, length, digest, previous = self.args
            share.borrow(root, ids[0], "Fighter", length, digest, previous, "1.1", "Fighter")
            self.assertEqual(on(), {"Fighter", "Other", "Same Costume"})
            share.main(root, "handoff", ids[0], "Fighter", "Fighter")
            self.assertEqual(on(), {"Fighter", "Other", "Same Costume"})   # (nothing before the next game starts)
            apply.assert_not_called()
            share.main(root, "adopt", ids[1], str(games[0].pid))
            self.assertEqual(on(), {"Other"})
            apply.assert_called_once()
            new = share.session_dir(root, ids[1])
            self.assertEqual((new / "adopted").read_text(), "Fighter\n")
            blob = share.borrow_file(share.borrow_dir(new, "Fighter"), "plugin.nro").read_bytes()
            self.assertEqual(share.session_xor(b"\x5a" * 32, 0, blob), b"new")
            self.assertEqual((self.old / "plugin.nro").read_bytes(), b"old")
            share.restore_off(root)   # (another start while that game is open)
            share.restore_off(root, games[0].pid)
            self.assertEqual(on(), {"Other"})
            # That game goes the same way once more, and ends: the last one's end turns them on.
            share.handoff(root, ids[1])
            share.adopt(root, ids[2], str(games[1].pid))
            self.assertEqual(on(), {"Other"})
            games[1].communicate(b"\n")
            share.expire(root, ids[1])
            self.assertFalse(new.exists())
            self.assertEqual(on(), {"Other"})
            games[2].communicate(b"\n")
            share.restore_off(root)
            self.assertEqual(on(), {"Fighter", "Other", "Same Costume"})
            self.assertFalse((root / "mods" / share.OFF_RECORD).exists())

    def test_local_change_during_transfer_stays(self):
        write(self.old / "plugin.nro", b"new local edit")
        with self.assertRaisesRegex(ValueError, "changed"):
            share.install(*self.args)
        self.assertEqual((self.old / "plugin.nro").read_bytes(), b"new local edit")

    def test_wrong_advertised_version_does_not_replace_the_folder(self):
        with self.assertRaisesRegex(ValueError, "offered version"):
            share.install(*self.args, version="9.99")
        self.assertEqual((self.old / "plugin.nro").read_bytes(), b"old")

    def test_roster_icon_and_card_are_independent(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            folder = fixture(root, "1", b"plugin")
            for kind in (3, 7, 1):
                write(folder / f"ui/replace/chara/chara_{kind}/chara_{kind}_custom_00.bntx", b"image")
            card, icon = next(share.catalog(root)).rstrip().split("\t")[-2:]
            self.assertIn("/chara_1/", card)
            self.assertIn("/chara_7/", icon)

    def test_catalog_skips_inactive_mods_and_whole_packs(self):
        root = Path(self.tree.root)
        write(root / "mods/Pack/fighter/test/model/body/c81/skin.bin", b"part")
        write(root / "mods/Pack/Second/fighter/test/model/body/c82/skin.bin", b"sibling")
        write(root / "mods/Off/fighter/test/model/body/c83/skin.bin", b"disabled")
        write(root / "dump/skyline/mods.txt", b"Fighter\nPack\nPack/Second\n")
        with patch.object(share, "file_hash", side_effect=AssertionError("hashed before selection")):
            lines = list(share.catalog(root))
        self.assertEqual(len(lines), 3)
        self.assertTrue(lines[0].startswith("M\tFighter\t"))
        self.assertTrue(lines[1].endswith("\t80\n"))
        self.assertTrue(lines[2].startswith("M\t@plugin_other.nro\t"))

    def test_session_xor_roundtrip(self):
        key = bytes(range(32))
        plain = bytes(i & 255 for i in range(9000))
        enc = share.session_xor(key, 0, plain)
        self.assertNotEqual(enc, plain)
        self.assertEqual(share.session_xor(key, 0, enc), plain)
        # Arbitrary sub-slice spanning 4096-byte page boundary
        self.assertEqual(share.session_xor(key, 4000, enc[4000:4300]), plain[4000:4300])

    def test_standalone_plugin_catalog_and_install(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            write(root / "skyline/plugins/libsmashline_plugin.nro", b"smashline-v2")
            write(root / "skyline/plugins/custom_hud.nro", b"v2-bytes")
            lines = list(share.catalog(root))
            self.assertEqual(len(lines), 2)
            names = [line.rstrip("\n").split("\t")[1] for line in lines]
            self.assertEqual(names, ["@plugin_custom_hud.nro", "@plugin_libsmashline_plugin.nro"])
            self.assertEqual(lines[0].rstrip("\n").split("\t")[3], "0")
            # Pack and install into a peer that has an older copy
            data = share.known_manifest(root, "@plugin_custom_hud.nro")
            scratch = root / "peer/mods/.incoming/s1"
            scratch.mkdir(parents=True)
            share.package(root / "skyline/plugins", data, scratch / "data.part")
            peer = root / "peer"
            write(peer / "skyline/plugins/custom_hud.nro", b"v1-old")
            prev = share.compare_hash(share.plugin_manifest(peer, "custom_hud.nro"))
            with patch.object(mods, "apply"):
                share.install(mods.Tree(peer), scratch, "@plugin_custom_hud.nro", len(data), share.compare_hash(data), prev)
            self.assertEqual((peer / "skyline/plugins/custom_hud.nro").read_bytes(), b"v2-bytes")
            backup = next((peer / "mods/.share-backups").glob("*/custom_hud.nro"))
            self.assertEqual(backup.read_bytes(), b"v1-old")

    def test_plugin_group_rolls_back_every_file_on_apply_failure(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            peer = root / "peer"
            write(root / "skyline/plugins/a.nro", b"new")
            write(root / "skyline/plugins/b.nro", b"v2")
            write(peer / "skyline/plugins/b.nro", b"v1")
            scratch = peer / "mods/.incoming/s1"
            scratch.mkdir(parents=True)
            name = "@plugins_" + f"{3:064x}"
            data = share.plugin_group_manifest(root, name)
            share.package(root / "skyline/plugins", data, scratch / "data.part")
            with patch.object(mods, "apply", side_effect=[mods.Error("failed"), None]), self.assertRaises(mods.Error):
                share.install(mods.Tree(peer), scratch, name, len(data), share.compare_hash(data), "new")
            self.assertFalse((peer / "skyline/plugins/a.nro").exists())
            self.assertEqual((peer / "skyline/plugins/b.nro").read_bytes(), b"v1")

    def test_linked_moveset_backs_up_only_link_and_preserves_external_files(self):
        external = Path(self.tree.root) / "developer"
        self.old.rename(external)
        try:
            mods.make_link(str(self.old), str(external))
        except (OSError, mods.Error) as e:
            self.skipTest(str(e))
        with patch.object(mods, "apply"):
            share.install(*self.args)
        self.assertEqual((external / "plugin.nro").read_bytes(), b"old")
        self.assertEqual((self.old / "plugin.nro").read_bytes(), b"new")
        backup = next((self.old.parent / ".share-backups").glob("*/Fighter"))
        self.assertTrue(share.linked(backup))
        self.assertTrue(backup.samefile(external))

    def test_manifest_is_deterministic_and_covers_same_size_edits(self):
        original = share.manifest(self.old)
        os.utime(self.old / "plugin.nro", (1, 1))
        self.assertEqual(original, share.manifest(self.old))
        write(self.old / "plugin.nro", b"NEW")
        self.assertNotEqual(original, share.manifest(self.old))
        write(self.old / "plugin.nro", b"old")
        write(self.old / "fighter/test/model/body/c80/skin.bin", b"change" * 3500)
        self.assertNotEqual(original, share.manifest(self.old))

    def test_background_index_reuses_unchanged_files(self):
        root = Path(self.tree.root)
        for f in self.old.rglob("*"):
            if f.is_file():
                os.utime(f, (1, 1))
        settled = patch.object(share, "settled", return_value=True)   # (as if written long ago)
        settled.start()
        self.addCleanup(settled.stop)
        first = share.known_manifest(root, "Fighter")
        with patch.object(share, "file_hash", wraps=share.file_hash) as read:
            self.assertEqual(first, share.known_manifest(root, "Fighter"))
            read.assert_not_called()
            write(self.old / "plugin.nro", b"NEW")
            self.assertNotEqual(first, share.known_manifest(root, "Fighter"))
            read.assert_called_once_with(self.old / "plugin.nro")

    def test_compressed_bundle_round_trip(self):
        data = share.manifest(self.new)
        part = self.scratch / "data.part"
        self.assertLess(part.stat().st_size, (self.new / "fighter/test/model/body/c80/skin.bin").stat().st_size)
        stage = self.scratch / "unpacked"
        share.unpack(part, len(data), share.compare_hash(data), stage)
        self.assertEqual(share.manifest(stage), data)

    def test_repeat_transfer_reuses_verified_compressed_data(self):
        data = share.manifest(self.new)
        out, cache = self.scratch / "repeat", self.scratch / "cache"
        share.package(self.new, data, out, cache)
        expected = out.read_bytes()
        with patch.object(share.zlib, "compress", wraps=share.zlib.compress) as pack:
            share.package(self.new, data, out, cache)
            self.assertTrue(all(len(call.args[0]) < share.PACK_CACHE_MIN for call in pack.call_args_list))
        self.assertEqual(out.read_bytes(), expected)
        path, = cache.glob("*.deflate")
        path.write_bytes(b"damaged")
        share.package(self.new, data, out, cache)
        self.assertEqual(out.read_bytes(), expected)
        write(self.new / "fighter/test/model/body/c80/skin.bin", b"edited" * 3500)
        with self.assertRaisesRegex(ValueError, "changed"):
            share.package(self.new, data, out, cache)
        share.trim_packages(cache, 0)
        self.assertFalse(path.exists())

    def test_name_from_message_files_with_a_wrong_encoding_in_their_head(self):
        text = ('<?xml version="1.0" encoding="utf-16 be"?>\r\n<xmsbt><entry label="nam_chr0_00_emperte"><text>Empoleon</text></entry>'
                '<entry label="nam_chr2_00_dossun"><text>THWOMP</text></entry></xmsbt>')
        for raw in (text.encode("utf-16"), b"\xfe\xff" + text.encode("utf-16-be"), text.encode("utf-16-le"), text.encode("utf-16-be"),
                    text.encode(), text.encode("utf-8-sig")):
            self.assertEqual(share.fighter_label_from_bytes("emperte", [None, raw]), "Empoleon")
            self.assertEqual(share.fighter_label_from_bytes("dossun", [raw]), "Thwomp")
        self.assertEqual(share.fighter_label_from_bytes("paper_mario", [b"<broken"]), "Paper Mario")

    def test_paths_and_duplicate_files(self):
        for bad in ["../plugin.nro", "a/.git/b", "x.dll", "a//b", "a:b", "x/COM1.txt", "x\\plugin.nro", "a/../b"]:
            self.assertFalse(share.valid(bad), bad)
        def entry(name):
            return struct.pack("<H", len(name)) + name + struct.pack("<Q32s", 0, hashlib.sha256(b"").digest())
        data = struct.pack("<I", 2) + entry(b"x") + entry(b"X")
        with self.assertRaisesRegex(ValueError, "duplicate"):
            list(share.entries(data, bytes(16), share.BLOCK))

    def test_metadata_and_fallback(self):
        write(self.old / "info.toml", b'version = 1.10 # trailing zero matters\n')
        self.assertEqual(share.metadata(self.old)[1], "1.10")
        write(self.old / "info.toml", b'bad toml')
        key, version = share.metadata(self.old)
        self.assertEqual(version, "")
        self.assertEqual(key, share.metadata(self.old.parent / "Fighter Release v1.21")[0])
        self.assertEqual(key, share.metadata(self.old.parent / "Fighter 1.10")[0])
        self.assertNotEqual(key, share.metadata(self.old.parent / "Fighter 2")[0])


@unittest.skipUnless(os.name == "nt" and (os.path.isfile(cc.CLANG) or shutil.which(cc.CLANG)), "Windows clang")
class Peers(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        d = tempfile.TemporaryDirectory()
        cls.addClassCleanup(d.cleanup)
        cls.exe = Path(d.name) / "peer.exe"
        cmd = [cc.CLANG, *cc.CFLAGS, *cc.LINK_FLAGS, "/O2", str(ROOT / "tools/dev/modsharetest.c"),
               str(ROOT / "ssbu-recomp/runtime/tex_decode.c"),
               "/Fo" + d.name + os.sep, "/Fe" + str(cls.exe), "/link", *cc.LINK_OPTIONS]
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)

    def setUp(self):
        d = tempfile.TemporaryDirectory(prefix="mod share ")
        self.addCleanup(d.cleanup)
        self.a, self.b = [Path(d.name) / name for name in ("A", "B")]

    def exchange(self, responses=("1", "1"), damage=False, both=False, later_pick=None, check_both=False, from_grid=False, plugins=False, schedule=None, ticks=35):
        peers, logs = [], []
        for i, root in enumerate((self.a, self.b)):
            root.mkdir(parents=True, exist_ok=True)
            (root / "helper.py").write_text(
                f"import sys\nsys.path.insert(0, {str(ROOT / 'tools')!r})\nsys.stdout=sys.stderr\n"
                "from pathlib import Path\nimport mod_share, mods\n"
                "def apply(tree, *a, **kw):\n"
                "    path=Path(tree.root)/'dump/skyline/mods.txt'\n"
                "    path.parent.mkdir(exist_ok=True,parents=True)\n"
                "    path.write_text(''.join(n+'\\n' for n,m in tree.load()['mods'].items() if m.get('enabled')))\n"
                "mods.apply=apply\n"
                "mod_share.main(Path.cwd(), *sys.argv[1:])\n", encoding="utf-8")
            log = (root / "log").open("w+b")
            logs.append(log)
            self.addCleanup(log.close)
            p = subprocess.Popen([self.exe, str(i + 1), responses[i], sys.executable], cwd=root,
                                 env=dict(os.environ, SSBU_SHARE_STAY="1"), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                 stderr=log, text=True)
            peers.append(p)
            self.addCleanup(p.stdout.close)
            self.addCleanup(p.stdin.close)
            self.addCleanup(p.wait, 5)
            self.addCleanup(p.kill)
        installed, sent = [], [[], []]
        for tick in range(ticks):
            for i, p in enumerate(peers):
                if schedule is not None:
                    cmd = schedule(tick, i) or "tick"
                else:
                    cmd = "pick 0" if not tick and (not i or both) else "tick"
                    if plugins:
                        cmd = "plugins" if not tick else "tick"
                    if from_grid:
                        cmd = {(0, 0): "list", (4, 1): "request"}.get((tick, i), "tick")
                    if tick == 15 and later_pick:
                        cmd = later_pick(i) or cmd
                    if tick == 34 and check_both:
                        cmd = "check"
                p.stdin.write(cmd + "\n")
                p.stdin.flush()
                for line in p.stdout:
                    if line == ".\n":
                        break
                    if line.startswith("installed "):
                        installed.append(i)
                        continue
                    packet = bytearray.fromhex(line)
                    if packet[3] == 7:
                        block, = struct.unpack_from("<I", packet, 40)
                        sent[i].append(block)
                        if (damage == "manifest" and block == 0) or (damage == "plugin" and block > 0):
                            packet[44] ^= 1
                    peers[1-i].stdin.write(packet.hex() + "\n")
                else:
                    self.fail((self.a if not i else self.b).joinpath("log").read_text(errors="replace"))
        for p in peers:
            p.stdin.write("quit\n")
            p.stdin.flush()
            self.assertEqual(p.wait(5), 0)
        for log in logs:
            log.seek(0)
        return installed, sent, [log.read().decode(errors="replace") for log in logs]

    def test_missing_dependencies_stop_before_request_or_download(self):
        write(self.a / "skyline/plugins/extra.nro", b"new")
        write(self.b / "no-packages", b"")
        installed, sent, logs = self.exchange(plugins=True, responses=("", ""))
        self.assertEqual((installed, sent), ([], [[], []]), logs)
        self.assertIn("Missing Python packages", logs[1])

    def test_declining_a_plugin_group_skips_all_files(self):
        for name in ("a.nro", "b.nro", "c.nro"):
            write(self.a / "skyline/plugins" / name, b"new")
        installed, sent, logs = self.exchange(plugins=True, responses=("", "0"))
        self.assertEqual(installed, [], logs)
        self.assertEqual(sent, [[], []])
        self.assertEqual(logs[1].count("Request 3 Skyline plugins"), 1, logs)
        self.assertFalse((self.b / "skyline/plugins").exists())

    def test_request_all_plugin_differences_once(self):
        for root in self.a, self.b:
            write(root / "skyline/plugins/same.nro", b"same")
        write(self.a / "skyline/plugins/a.nro", b"new")
        write(self.a / "skyline/plugins/b.nro", b"v2")
        write(self.b / "skyline/plugins/b.nro", b"v1")
        installed, sent, logs = self.exchange(plugins=True)
        self.assertEqual(installed, [1], logs)
        self.assertEqual(len(sent[0]), 3, sent)
        self.assertEqual(logs[1].count("Request 2 Skyline plugins"), 1, logs)
        self.assertEqual(logs[0].count("wants your Skyline plugins"), 1, logs)
        self.assertEqual((self.b / "skyline/plugins/a.nro").read_bytes(), b"new")
        self.assertEqual((self.b / "skyline/plugins/b.nro").read_bytes(), b"v2")
        self.assertEqual(next((self.b / "mods/.share-backups").glob("*/b.nro")).read_bytes(), b"v1")

    def test_only_changed_files_and_clean_replacement(self):
        a = fixture(self.a, "1.10", b"new", "Fighter v1.10")
        b = fixture(self.b, "1.9", b"old", "Fighter v1.9")
        write(b / "stale.nro", b"obsolete")
        write(a / "bonus.dat", b"extra")
        installed, sent, logs = self.exchange()
        self.assertEqual(installed, [1], logs)
        self.assertIn("P2 wants your moveset", logs[0])
        self.assertEqual(len(sent[0]), 4, sent)  # manifest, info, plugin, bonus. The 21 KB skin stays local.
        self.assertEqual(share.manifest(b), share.manifest(a))
        self.assertFalse((b / "stale.nro").exists())
        self.assertEqual(next((self.b / "mods/.share-backups").glob("*/*/plugin.nro")).read_bytes(), b"old")
        self.assertEqual((self.b / "mods/Other/plugin.nro").read_bytes(), b"unrelated")
        self.assertEqual((self.b / "skyline/plugins/other.nro").read_bytes(), b"standalone")
        self.assertFalse((self.b / "mods/Fighter v1.10").exists())

    def test_non_picker_has_newer_copy(self):
        a = fixture(self.a, "1.9", b"old")
        b = fixture(self.b, "1.10", b"new")
        installed, sent, logs = self.exchange()
        self.assertEqual(installed, [0], logs)
        self.assertFalse(sent[0])
        self.assertEqual(share.manifest(a), share.manifest(b))

    def test_only_a_deletion_needs_no_payload(self):
        a = fixture(self.a, "1", b"same")
        b = fixture(self.b, "1", b"same")
        write(b / "plugins/obsolete.nro", b"retired")
        installed, sent, logs = self.exchange()
        self.assertEqual(installed, [1], logs)
        self.assertEqual(sent, [[0], []])  # only the manifest
        self.assertEqual(share.manifest(a), share.manifest(b))

    def test_multiple_manifest_blocks_and_nested_plugin(self):
        a = fixture(self.a, "2", b"same")
        b = fixture(self.b, "1", b"same")
        for i in range(30):
            write(a / f"settings/part_{i}.txt", b"config")
        write(a / "plugins/extra.nro", b"nested" * 9000)
        installed, _, logs = self.exchange()
        self.assertEqual(installed, [1], logs)
        self.assertEqual(share.manifest(a), share.manifest(b))

    def test_fresh_pick_rechecks_files_and_version_after_a_match(self):
        a = fixture(self.a, "1.0", b"one")
        b = fixture(self.b, "1.0", b"one")

        def again(i):
            if not i:
                write(b / "info.toml", b'display_name = "Fighter"\nversion = "1.1"\n')
                write(b / "plugin.nro", b"two")
                return "pick 0"

        installed, _, logs = self.exchange(later_pick=again)
        self.assertIn("already matches", logs[1])
        self.assertEqual(installed, [0], logs)
        self.assertEqual(share.manifest(a), share.manifest(b))

    def test_declined_offer_does_not_hide_a_different_fighter_pick(self):
        a = fixture(self.a, "1.0", b"one")
        fixture(self.b, "2.0", b"two")
        write(self.b / "mods/Second/fighter/second/model/body/c01/skin.bin", b"second")
        write(self.b / "dump/skyline/mods.txt", b"Fighter\nSecond\n")
        installed, _, logs = self.exchange(("01", "11"), later_pick=lambda i: "pick 1" if i else None)
        self.assertEqual(installed, [0], logs)
        self.assertEqual((a / "plugin.nro").read_bytes(), b"one")
        self.assertEqual((self.a / "mods/Second/fighter/second/model/body/c01/skin.bin").read_bytes(), b"second")

    def test_missing_version_can_choose_own_copy(self):
        a = fixture(self.a, "", b"one")
        fixture(self.b, "", b"two")
        installed, _, logs = self.exchange(("1", "01"))
        self.assertEqual(installed, [0], logs)
        self.assertEqual((a / "plugin.nro").read_bytes(), b"two")

    def test_equal_version_different_plugin_both_picked(self):
        a = fixture(self.a, "1", b"one")
        b = fixture(self.b, "1", b"two")
        installed, sent, logs = self.exchange(both=True)
        self.assertEqual(installed, [0], logs)
        self.assertEqual(share.manifest(a), share.manifest(b))
        self.assertEqual(len(sent[1]), 2)

    def test_equal_no_prompt(self):
        for root in (self.a, self.b):
            fixture(root, "1", b"same")
        installed, sent, logs = self.exchange(("", ""))
        self.assertEqual((installed, sent), ([], [[], []]), logs)
        self.assertIn("already matches", logs[1])

    def test_bad_block_keeps_old_copy(self):
        fixture(self.a, "", b"new")
        b = fixture(self.b, "", b"old")
        installed, _, logs = self.exchange(damage="plugin")
        self.assertEqual(installed, [], logs)
        self.assertIn("wrong contents", logs[1])
        self.assertEqual((b / "plugin.nro").read_bytes(), b"old")

    def test_bad_manifest_stops_before_file_transfer(self):
        fixture(self.a, "2", b"new")
        b = fixture(self.b, "1", b"old")
        installed, sent, logs = self.exchange(damage="manifest")
        self.assertEqual(installed, [], logs)
        self.assertEqual(sent[0], [0])
        self.assertIn("wrong file list", logs[1])
        self.assertEqual((b / "plugin.nro").read_bytes(), b"old")

    def test_new_moveset(self):
        a = fixture(self.a, "2.0", b"new")
        # The sender's original press completes, and the recipient's first pick
        # after loading works without a second prompt or transfer.
        installed, _, logs = self.exchange(later_pick=lambda i: "pick 0" if i else None, check_both=True)
        self.assertEqual(installed, [1], logs)
        self.assertIn("loaded, telling the room it matches", logs[1])
        self.assertEqual(share.manifest(a), share.manifest(self.b / "mods/Fighter"))

    def test_owner_declines(self):
        fixture(self.a, "2.0", b"new")
        installed, sent, logs = self.exchange(("0", "1"))
        self.assertEqual((installed, sent), ([], [[], []]), logs)
        self.assertIn("declined", logs[1])

    def test_session_copy_never_installed(self):
        fixture(self.a, "1.0", b"new")
        installed, _, logs = self.exchange(("2", "1"))
        self.assertFalse((self.b / "mods/Fighter").exists())
        self.assertFalse((self.b / "mods/mods.json").exists())
        if "encrypted session storage unavailable" in logs[1]:
            self.skipTest("EFS unavailable")
        self.assertEqual(installed, [1], logs)
        self.assertIn("verified encrypted session mod Fighter", logs[1])
        for _ in range(100):
            if not list(self.b.glob("dump/skyline/run/*/borrowed")):
                break
            time.sleep(0.05)
        self.assertFalse(list(self.b.glob("dump/skyline/run/*/borrowed")))

    def turned_off(self, root, name="Fighter"):
        state = mods.Tree(root).load()
        state["mods"][name]["enabled"] = False
        mods.Tree(root).save(state)
        write(root / "dump/skyline/mods.txt", b"Other\n")

    def test_same_copy_that_is_turned_off_is_turned_on_without_a_request(self):
        fixture(self.a, "1.0", b"new")
        fixture(self.b, "1.0", b"new")
        self.turned_off(self.b)
        installed, sent, logs = self.exchange(("", "1"))
        self.assertEqual((installed, sent), ([1], [[], []]), logs)
        self.assertIn("You already have this mod!", logs[1])
        self.assertTrue(mods.Tree(self.b).load()["mods"]["Fighter"]["enabled"])
        self.assertIn("all players have Fighter", logs[0])

    def test_session_copy_beside_another_that_is_turned_off(self):
        fixture(self.a, "1.0", b"new")
        b = fixture(self.b, "1.0", b"old")
        self.turned_off(self.b)
        installed, sent, logs = self.exchange(("2", "1"))
        self.assertEqual(installed, [1], logs)
        self.assertEqual(len(sent[0]), 2, sent)   # the list, the plugin
        self.assertIn("verified encrypted session mod Fighter", logs[1])
        self.assertEqual((b / "plugin.nro").read_bytes(), b"old")
        self.assertFalse(mods.Tree(self.b).load()["mods"]["Fighter"]["enabled"])

    def test_turned_off_copy_is_backed_up_and_replaced_for_good(self):
        a = fixture(self.a, "1.0", b"new")
        b = fixture(self.b, "1.0", b"old")
        self.turned_off(self.b)
        installed, sent, logs = self.exchange(("1", "1"))
        self.assertEqual(installed, [1], logs)
        self.assertEqual(len(sent[0]), 2, sent)
        self.assertEqual(share.manifest(a), share.manifest(b))
        self.assertTrue(mods.Tree(self.b).load()["mods"]["Fighter"]["enabled"])
        self.assertEqual(next((self.b / "mods/.share-backups").glob("*/*/plugin.nro")).read_bytes(), b"old")

    def test_session_copy_replaces_the_one_that_runs_in_the_next_game(self):
        fixture(self.a, "1.0", b"new")
        b = fixture(self.b, "1.0", b"old")
        installed, sent, logs = self.exchange(("2", "1"))
        self.assertEqual(installed, [1], logs)
        self.assertNotIn("cannot", logs[1])
        self.assertIn("off for them: Fighter", logs[1])
        self.assertEqual(len(sent[0]), 2, sent)   # the list, the plugin: what is the same here is not sent
        self.assertEqual((b / "plugin.nro").read_bytes(), b"old")
        self.assertTrue(mods.Tree(self.b).load()["mods"]["Fighter"]["enabled"])

    def test_both_games_compute_the_same_comparison(self):
        folder = fixture(self.a, "1.0", b"new")
        for name in ("README", "readme.txt", "Changes.txt", "Preview.webp", "UI/B.bin", "ui/a_b.bin", "ui/a-b.bin", "x/info.toml", "x/Desktop.ini",
                     "caf\u00c9.bin", "credits.bin", "noext"):
            write(folder / name, name.encode())
        data = share.manifest(folder)
        (self.a / "list").write_bytes(data)
        out = subprocess.run([self.exe, "hash", self.a / "list"], capture_output=True, text=True)
        self.assertEqual(out.stdout.strip(), share.compare_hash(data))

    def test_same_files_under_another_name_are_the_same_mod(self):
        fixture(self.a, "", b"new", "Fighter")
        fixture(self.b, "", b"new", "Something Else")
        installed, sent, logs = self.exchange(("", ""), schedule=lambda tick, i: {(0, 1): "list", (2, 0): "pick 0"}.get((tick, i)))
        self.assertEqual((installed, sent), ([], [[], []]), logs)
        self.assertIn("all players have Fighter", logs[0])

    def test_session_copy_allows_host_repick_while_guest_in_waiting_room(self):
        fixture(self.a, "1.0", b"new")
        # P1 sends Fighter temporarily to P2; P2 enters the waiting room (fight=1);
        # P1 then picks Fighter again and must still receive M_OK and unlock.
        def action(i):
            return "pick 0" if i == 0 else "fight 1"
        installed, _, logs = self.exchange(("2", "1"), later_pick=action, check_both=False)
        self.assertEqual(installed, [1], logs)
        self.assertIn("verified encrypted session mod Fighter", logs[1])
        self.assertGreaterEqual(logs[0].count("all players have Fighter"), 2, logs)

    def test_session_copy_can_be_picked_in_the_game_that_took_it_over(self):
        # The next game knows a session copy only from its file: without its size the other game took the pick for none,
        # and the player waited for it forever.
        fixture(self.a, "1.0", b"new")
        cmds = {(0, 0): "pick 0", (26, 1): "fresh", (27, 1): "pick 0"}
        installed, _, logs = self.exchange(("2", "1"), schedule=lambda t, i: cmds.get((t, i)), ticks=48)
        self.assertEqual(installed, [1], logs)
        self.assertIn("all players have Fighter", logs[1])

    def test_start_stays_start_after_the_others_are_asked(self):
        # It came back as A, which opens the costumes of a fighter that is taken already.
        for root in (self.a, self.b):
            fixture(root, "1.0", b"new")
        cmds = {(0, 0): "plus", (20, 0): "plus done"}
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=22)
        self.assertEqual(installed, [], logs)

    def test_start_during_a_download_says_why_it_waits(self):
        write(fixture(self.a, "1.0", b"new") / "ui/replace/chara/chara_7/chara_7_custom_00.bntx", b"tile")
        other = self.b / "mods/Other"
        write(other / "fighter/other/model/body/c80/skin.bin", b"other")
        write(other / "ui/replace/chara/chara_7/chara_7_other_00.bntx", b"tile")
        write(self.b / "dump/skyline/mods.txt", b"Other\n")
        cmds = {(0, 0): "pick 0", (2, 1): "plus waits"}
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=35)
        self.assertEqual(installed, [1], logs)

    def named(self):
        a = fixture(self.a, "1.0", b"new")
        write(a / "ui/replace/chara/chara_7/chara_7_custom_00.bntx", b"tile")
        write(a / "ui/message/msg_name.xmsbt", ('<?xml version="1.0" encoding="utf-16 be"?>\n<xmsbt><entry label="nam_chr0_00_custom">'
                                                '<text>Its Name</text></entry></xmsbt>').encode("utf-16"))

    def picture(self, size, srgb):
        # A chara_1 as some mods have it: not compressed, and here of a size of its own. mod_share_art.h makes the game's of it.
        head = bytearray(0x200)
        head[0:4], head[0x80:0x84] = b"BNTX", b"BRTI"
        struct.pack_into("<I", head, 0x9c, 0x0b06 if srgb else 0x0b01)
        struct.pack_into("<II", head, 0xa4, size, size)
        struct.pack_into("<Q", head, 0xf0, 0x180)
        struct.pack_into("<Q", head, 0x180, 0x200)
        out = bytearray(size * size * 4)   # (rows of 64x8 bytes, one under the other, then the next column: a block height of one)
        for y in range(size):
            for x in range(size):
                # where a texel is in a 64x8 GOB (the console's own order)
                bx, by = x * 4 & 63, y & 7
                at = (y // 8 * (size * 4 // 64) + x * 4 // 64) * 512 + ((bx & 32) << 3 | (by & 6) << 5 | (bx & 16) << 1 | (by & 1) << 4 | bx & 15)
                out[at:at + 4] = bytes((x * 256 // size, y * 256 // size, 128, 0 if x < size // 4 else 255))
        return bytes(head) + bytes(out)

    def test_the_whole_picture_comes_for_the_cards_own_slot(self):
        for size, srgb in ((512, 0), (1024, 1)):
            with self.subTest(size=size):
                self.setUp()
                self.named()
                write(self.a / "mods/Fighter/ui/replace/chara/chara_1/chara_1_custom_00.bntx", self.picture(size, srgb))
                cmds = {(0, 0): "list", (4, 1): "no art", (80, 1): "art"}
                _, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=81)
                self.assertIn("the picture of Fighter is here", logs[1])
                self.assertIn(f"colours as {srgb}", logs[1])

    def test_without_a_picture_the_card_is_drawn_as_before(self):
        self.named()
        write(self.a / "mods/Fighter/ui/replace/chara/chara_1/chara_1_custom_00.bntx", b"no texture")
        cmds = {(0, 0): "list", (30, 1): "no art"}
        self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=31)

    def test_tiles_of_a_player_who_left_stay_until_the_screen_closes(self):
        self.named()
        cmds = {(0, 0): "list", (4, 1): "due", (5, 1): "tiles", (6, 0): "leave", (6, 1): "leave", (7, 1): "ghosts",
                (8, 0): "rejoin", (8, 1): "rejoin", (9, 0): "list", (12, 1): "back", (13, 0): "leave", (13, 1): "leave",
                (14, 1): "ghosts", (15, 1): "closed"}
        self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=17)

    def test_native_popup_keeps_controller_buttons_when_hovering_missing_fighter(self):
        fixture(self.a, "1.0", b"new")
        installed, _, logs = self.exchange(("0", "0"), later_pick=lambda i: "popup_check" if i == 0 else None)
        self.assertEqual(installed, [], logs)

    def test_queued_press_during_failed_download_does_not_prompt_again(self):
        a = fixture(self.a, "1.0", b"new")
        write(a / "ui/replace/chara/chara_1/chara_1_test_00.bntx", b"portrait")
        write(self.b / "repeat-request", b"")
        installed, _, logs = self.exchange(from_grid=True, damage="plugin")
        self.assertEqual(installed, [], logs)
        self.assertEqual(logs[1].count("Ask P1 for this moveset"), 1, logs)
        self.assertFalse((self.b / "mods/Fighter").exists())

    def stage(self, root, name="Heart", contents=b"model"):
        path = root / "mods" / name
        write(path / "stage/battlefield/normal/model/heart.numdlb", contents)
        write(root / "dump/skyline/mods.txt", (name + "\n").encode())
        return path

    def test_stage_request_then_match(self):
        a = self.stage(self.a)
        cmds = {(0, 0): "list", (5, 1): "stage", (32, 1): "matched"}
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)))
        self.assertEqual(installed, [1], logs)
        self.assertIn("wants your stage", logs[0])
        self.assertIn("Request this stage", logs[1])
        self.assertEqual(share.manifest(a), share.manifest(self.b / "mods/Heart"))

    def test_stage_for_this_session_only(self):
        a = self.stage(self.a)
        cmds = {(0, 0): "list", (5, 1): "stage"}
        installed, sent, logs = self.exchange(("2", "1"), schedule=lambda t, i: cmds.get((t, i)))
        self.assertFalse((self.b / "mods/Heart").exists())
        if "encrypted session storage unavailable" in logs[1]:
            self.skipTest("EFS unavailable")
        self.assertEqual(installed, [1], logs)
        self.assertTrue(a.exists())

    def movesets(self, *names):
        for i, name in enumerate(names):
            folder = fixture(self.a, "", b"code of " + name.encode(), name)
            write(folder / f"ui/replace/chara/chara_7/chara_7_{name.lower()}_00.bntx", b"tile")
        write(self.a / "dump/skyline/mods.txt", "".join(n + "\n" for n in names).encode())

    def test_more_asked_for_during_a_download_come_after_it(self):
        self.movesets("First", "Second", "Third", "Fourth")
        cmds = {(0, 0): "lists", (5, 1): "press First", (6, 1): "press Second", (7, 1): "press Third", (8, 1): "press Fourth", (9, 1): "press Third"}
        installed, _, logs = self.exchange(("1111", "111"), schedule=lambda t, i: cmds.get((t, i)), ticks=110)
        self.assertEqual(installed, [1, 1, 1], logs)
        self.assertEqual({p.name for p in (self.b / "mods").iterdir() if p.is_dir() and p.name[0] != "."}, {"First", "Second", "Fourth"})
        lines = [line for line in logs[1].splitlines() if line.startswith(("hover: ", "note: "))]
        self.assertIn("A: ask for it", lines[0])
        self.assertEqual(lines[1:], ["hover: You don't have Second  A: add it to the list", "note: Second comes next, after the one on its way",
                                     "hover: You don't have Third  A: add it to the list", "note: Third is on the list: 2 before it",
                                     "hover: You don't have Fourth  A: add it to the list", "note: Fourth is on the list: 3 before it",
                                     "hover: Third is on the list  A: take it off", "note: Third is off the list again"], logs[1])

    def test_the_tile_of_one_that_came_keeps_its_picture(self):
        # It was Mario's until the screen opened anew, which waits for all that are on the list.
        self.movesets("First")
        cmds = {(0, 0): "lists", (5, 1): "press First", (39, 1): "landed"}
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=41)
        self.assertEqual(installed, [1], logs)

    def test_one_on_the_list_that_is_declined_does_not_stop_the_rest(self):
        self.movesets("First", "Second", "Third")
        cmds = {(0, 0): "lists", (5, 1): "press First", (6, 1): "press Second", (7, 1): "press Third"}
        installed, _, logs = self.exchange(("101", "111"), schedule=lambda t, i: cmds.get((t, i)), ticks=110)
        self.assertEqual(installed, [1, 1], logs)
        here = {p.name for p in (self.b / "mods").iterdir() if p.is_dir() and p.name[0] != "."}
        self.assertEqual((len(here), "First" in here), (2, True), here)   # (which of the two they said no to is a matter of timing)
        self.assertIn("declined", logs[1])

    def test_a_player_who_is_ready_and_waits_gets_the_question(self):
        fixture(self.a, "1.0", b"new")
        cmds = {(0, 1): "waits", (1, 0): "pick 0"}
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=40)
        self.assertEqual(installed, [1], logs)

    def test_a_player_in_a_match_is_asked_after_it(self):
        fixture(self.a, "1.0", b"new")
        cmds = {(0, 1): "fight 1", (1, 0): "pick 0"}
        installed, _, logs = self.exchange(("1", ""), schedule=lambda t, i: cmds.get((t, i)), ticks=25)
        self.assertEqual(installed, [], logs)

    def test_stage_difference_by_slot_keeps_backup(self):
        a = self.stage(self.a)
        b = self.stage(self.b, "Other", b"old")
        cmds = {(0, 0): "list", (0, 1): "list", (5, 1): "stage", (32, 1): "matched"}
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)))
        self.assertEqual(installed, [1], logs)
        self.assertIn("Differs", logs[1])
        self.assertEqual(share.manifest(a), share.manifest(b))
        backup = next((b.parent / ".share-backups").glob("*/Other"))
        self.assertEqual(next(backup.rglob("*.numdlb")).read_bytes(), b"old")

    def test_stage_declined(self):
        self.stage(self.a)
        cmds = {(0, 0): "list", (5, 1): "stage"}
        installed, sent, logs = self.exchange(responses=("0", "1"), schedule=lambda t, i: cmds.get((t, i)))
        self.assertEqual(installed, [], logs)
        self.assertFalse(any(sent))
        self.assertIn("wants your stage", logs[0])

    def test_stage_skips_mixed_packs_and_foreign_config(self):
        a = self.stage(self.a)
        self.assertIn("\tt\tbattlefield\t", "".join(share.catalog(self.a)))
        for path, data in [("stage/end/file", b"x"), ("plugin.nro", b"code"),
                           ("config.json", b'{"new-dir-files":{"fighter/mario":[]}}')]:
            write(a / path, data)
            self.assertFalse(list(share.catalog(self.a)))
            (a / path).unlink()

    def test_tile_is_framed_by_its_fighters_layout_row(self):
        # A whole-red 454x300 texture: at scale 0.5 it covers 113.5x75 of the 142x80 tile, moved right 10 and up 5.
        w, h = 454, 300
        head = bytearray(0x200)
        head[0:4], head[0x80:0x84] = b"BNTX", b"BRTI"
        struct.pack_into("<I", head, 0x9c, 0x0b01)
        struct.pack_into("<II", head, 0xa4, w, h)
        struct.pack_into("<Q", head, 0xf0, 0x180)
        struct.pack_into("<Q", head, 0x180, 0x200)
        self.a.mkdir()
        source, out = self.a / "tile.bntx", self.a / "tile.bin"
        source.write_bytes(bytes(head) + b"\xff\0\0\xff" * (512 * 304))
        subprocess.run([self.exe, "frame", source, "10", "5", "0.5", out], check=True)
        pixels = struct.unpack("<30720H", out.read_bytes())
        solid = [(i % 240, i // 240) for i, p in enumerate(pixels) if p == 0xf00f]
        left, right = [min(max((71 + 10 + s * 56.75) * 240 / 142, 0), 240) for s in (-1, 1)]
        top, bottom = [min(max((40 - 5 + s * 37.5) * 128 / 80, 0), 128) for s in (-1, 1)]
        for got, want in ((min(x for x, _ in solid), left), (max(x for x, _ in solid) + 1, right),
                          (min(y for _, y in solid), top), (max(y for _, y in solid) + 1, bottom)):
            self.assertAlmostEqual(got, want, delta=1)

        # The sheet tiles are drawn from is read as sRGB: an sRGB texture's colours go as they are, the others' are written so.
        for form, grey in ((0x0b06, 7), (0x0b01, 11)):
            struct.pack_into("<I", head, 0x9c, form)
            source.write_bytes(bytes(head) + b"\x7f\x7f\x7f\xff" * (512 * 304))
            subprocess.run([self.exe, "frame", source, "0", "0", "1", out], check=True)
            self.assertEqual(struct.unpack("<30720H", out.read_bytes())[64 * 240 + 120], 0xf000 | grey * 0x111)

    def test_request_from_guest_tile_without_owner_picking(self):
        a = fixture(self.a, "1.0", b"new")
        write(a / "ui/replace/chara/chara_7/chara_7_custom_00.bntx", b"tile")
        installed, _, logs = self.exchange(from_grid=True)
        self.assertEqual(installed, [1], logs)
        self.assertIn("Ask P1 for this moveset", logs[1])
        self.assertEqual(share.manifest(a), share.manifest(self.b / "mods/Fighter"))

    def test_leave_and_rejoin_new_room_restores_extras_and_sharing(self):
        a = fixture(self.a, "1.0", b"new")
        write(a / "ui/replace/chara/chara_7/chara_7_custom_00.bntx", b"tile")
        # Room 1: exchange list, leave both sides, rejoin Room 2 with relay T_PEERS empty
        # (LDN-only peer discovery), check guest sees missing fighter & keeps extras_changed armed,
        # then host picks Fighter in Room 2 and shares it cleanly.
        cmds = {
            (0, 0): "list",
            (4, 0): "leave",
            (4, 1): "leave",
            (5, 0): "rejoin",
            (5, 1): "rejoin",
            (6, 0): "list",
            (10, 1): "check_extras",
            (11, 0): "pick 0",
        }
        installed, _, logs = self.exchange(schedule=lambda t, i: cmds.get((t, i)), ticks=48)
        self.assertEqual(installed, [1], logs)
        self.assertEqual(share.manifest(a), share.manifest(self.b / "mods/Fighter"))


if __name__ == "__main__":
    unittest.main()
