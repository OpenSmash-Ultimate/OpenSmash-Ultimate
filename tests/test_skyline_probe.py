"""Skyline discovery must not use player data or silently accept a failed boot."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc
import skyline
import mods
import os_mods


class ProbeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="skyline probe test ")
        self.addCleanup(self.tmp.cleanup)
        self.tree = Path(self.tmp.name)
        self.sky = self.tree / "dump/skyline"
        self.sky.mkdir(parents=True)
        (self.sky / "plugins.txt").write_text("example\n", encoding="utf-8")
        self.enterContext(mock.patch.object(skyline, "program", return_value=str(self.tree / "game")))

    def probe(self):
        return skyline.probe(str(self.tree), lambda _line: None)

    def test_quick_refresh_rediscovers_slots_after_translation(self):
        calls = mock.Mock()
        with mock.patch.object(os_mods, "ROOT", str(self.tree)),              mock.patch.object(skyline, "sync", calls.sync),              mock.patch.object(skyline, "cache_mod_plugins", calls.cache),              mock.patch.object(skyline, "probe_and_apply", calls.probe),              mock.patch.object(skyline, "build_jobs", return_value=1),              mock.patch.object(os_mods, "result", return_value=0):
            self.assertEqual(os_mods.main(["os_mods.py", "refresh"]), 0)
        self.assertEqual(calls.mock_calls, [
            mock.call.sync(str(self.tree), os_mods.log, 1),
            mock.call.cache(str(self.tree), 1, os_mods.log),
            mock.call.probe(str(self.tree), os_mods.log),
        ])

    def test_empty_list_does_not_start_a_probe(self):
        (self.sky / "plugins.txt").write_text("", encoding="utf-8")
        with mock.patch.object(subprocess, "run") as run:
            self.assertFalse(self.probe())
        run.assert_not_called()

    def legacy_mod_view(self, arcropolis=True):
        modules = self.tree / "dump/modules"
        modules.mkdir()
        (modules / "romfs.cfg").write_text("layered\nromfs_mods.layers\nbase.nca\n", encoding="utf-8")
        (modules / "romfs_vanilla.cfg").write_text("layered\nromfs.layers\nbase.nca\n", encoding="utf-8")
        (self.tree / "dump/mods").mkdir()
        (self.tree / "dump/mods/applied.json").write_text(json.dumps({"mods": ["Enabled"], "files": 1}))
        for name in ("Enabled", "Disabled"):
            (self.tree / "mods" / name).mkdir(parents=True)
        view = mods.Tree(str(self.tree))
        state = view.load()
        state["mods"]["Enabled"]["enabled"] = True
        view.save(state)
        if arcropolis:
            plugin = self.tree / "skyline/plugins/libarcropolis.nro"
            plugin.parent.mkdir(parents=True)
            plugin.write_bytes(b"synthetic standard plugin")
        return view

    def test_legacy_archive_is_migrated_before_the_real_arcropolis_probe(self):
        view = self.legacy_mod_view()
        before = view.load()
        # The actual apply path restores the archive and records ARCropolis mode;
        # character/resource preparation is independent of this migration.
        for name in ("characters_mod", "hide_shadowed_sources", "missing_shares",
                     "select_screen_arcropolis", "sync_plugins"):
            self.enterContext(mock.patch.object(mods, name))
        def boot(command, **kwargs):
            self.assertEqual(Path(view.cfg).read_bytes(), Path(view.vanilla_cfg).read_bytes())
            self.assertTrue(view.applied()["arcropolis"])
            self.assertEqual(view.load(), before)
            return subprocess.CompletedProcess(command, 0)
        with mock.patch.object(subprocess, "run", side_effect=boot) as run:
            self.assertFalse(self.probe())
        run.assert_called_once()

    def test_native_mod_archive_is_kept_without_arcropolis(self):
        view = self.legacy_mod_view(arcropolis=False)
        before = Path(view.cfg).read_bytes()
        with mock.patch.object(mods, "apply") as apply, \
             mock.patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0)):
            self.assertFalse(self.probe())
        apply.assert_not_called()
        self.assertEqual(Path(view.cfg).read_bytes(), before)

    def test_already_migrated_archive_is_not_applied_again(self):
        view = self.legacy_mod_view()
        shutil.copyfile(view.vanilla_cfg, view.cfg)
        (self.tree / "dump/mods/applied.json").write_text(json.dumps({"mods": ["Enabled"], "arcropolis": True}))
        with mock.patch.object(mods, "apply") as apply, \
             mock.patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0)):
            self.assertFalse(self.probe())
        apply.assert_not_called()

    def test_failed_archive_migration_does_not_start_the_game(self):
        self.legacy_mod_view()
        with mock.patch.object(mods, "apply", side_effect=RuntimeError("synthetic preparation failure")), \
             mock.patch.object(subprocess, "run") as run, \
             self.assertRaisesRegex(RuntimeError, "synthetic preparation failure"):
            self.probe()
        run.assert_not_called()

    def test_it_leaves_no_mark_of_a_start_that_failed(self):
        cache = self.tree / "dump/shadercache"
        cache.mkdir(parents=True)
        one, two = cache / "vulkan_1002_73bf.warm.warming", cache / "vulkan_10de_2684.warm.warming"
        two.write_text("2")   # (the player's own, of a start that did fail)
        code = 0
        def boot(command, **kwargs):
            for f in (one, two, cache / "vulkan_1002_73bf.warm.at-driver"):
                f.write_text("3")
            return subprocess.CompletedProcess(command, code)
        with mock.patch.object(subprocess, "run", side_effect=boot):
            self.assertFalse(self.probe())
            self.assertEqual({f.name: f.read_text() for f in cache.iterdir()}, {two.name: "2"})
            code = 5   # (a crash: what it noted stays)
            with self.assertRaises(RuntimeError):
                self.probe()
            self.assertEqual(one.read_text(), "3")

    @unittest.skipUnless(sys.platform == "win32", "Windows' short names")
    def test_the_shader_folder_is_listed_without_short_names(self):
        """27/12: an update stood still for 11 minutes, twice, in os.listdir of dump/shadercache (27,207 files; tools/bigdir.py: 0.1 s)."""
        cache = self.tree / "dump/shadercache"
        cache.mkdir(parents=True)
        mark, real = cache / "vulkan_1002_73bf.warm.warming", os.listdir
        def slow(path="."):
            self.assertNotEqual(os.path.normcase(os.path.abspath(path)), os.path.normcase(str(cache.absolute())))
            return real(path)
        def boot(command, **kwargs):
            mark.write_text("3")
            return subprocess.CompletedProcess(command, 0)
        with mock.patch.object(subprocess, "run", side_effect=boot), mock.patch.object(os, "listdir", side_effect=slow):
            self.assertFalse(self.probe())
        self.assertFalse(mark.exists())

    def test_data_is_fresh_plugin_free_and_removed_after_each_boot(self):
        roots = []
        def boot(command, **kwargs):
            env = kwargs["env"]
            data = Path(env["SSBU_DATA_ROOT"])
            roots.append(data)
            self.assertTrue(data.is_dir())
            self.assertEqual(list(data.iterdir()), [])
            self.assertNotEqual(data, self.tree / "save")
            self.assertEqual(command[1], str(self.tree / "dump/modules"))
            for name in ("SSBU_MODS", "SSBU_CHARACTERS", "SSBU_INPUT", "SSBU_SEQ", "SSBU_NET_HOST",
                         "SSBU_CRASH_TEST", "SSBU_DEBUG_MATCH", "SSBU_SKYLINE_LOG"):
                self.assertNotIn(name, env)
            self.assertEqual(env["SSBU_HEADLESS"], "1")
            self.assertEqual(env["SSBU_RB"], "0")
            self.assertEqual(env["SSBU_RUNAHEAD"], "0")
            self.assertEqual(env["SSBU_SKYLINE_PROBE"], "1")
            self.assertEqual(env["PATH"], os.environ["PATH"])
            (data / "plugins").mkdir()
            (data / "plugins/unexpected.dll").write_bytes(b"synthetic prior probe artifact")
            return subprocess.CompletedProcess(command, 0)
        inherited = {name: "player value" for name in (
            "SSBU_MODS", "SSBU_CHARACTERS", "SSBU_INPUT", "SSBU_SEQ", "SSBU_NET_HOST",
            "SSBU_DATA_ROOT", "SSBU_CRASH_TEST", "SSBU_DEBUG_MATCH", "SSBU_SKYLINE_LOG")}
        with mock.patch.dict(os.environ, inherited), mock.patch.object(subprocess, "run", side_effect=boot):
            self.assertFalse(self.probe())
            self.assertFalse(self.probe())
        self.assertNotEqual(roots[0], roots[1])
        self.assertTrue(all(not path.exists() for path in roots))

    def test_failed_runtime_boot_is_an_error_with_persistent_diagnostics(self):
        data = []
        def boot(command, **kwargs):
            data.append(Path(kwargs["env"]["SSBU_DATA_ROOT"]))
            kwargs["stdout"].write("[skyline] probe failed: 1 plugins could not load\n")
            return subprocess.CompletedProcess(command, 1)
        with mock.patch.object(subprocess, "run", side_effect=boot), \
             self.assertRaisesRegex(RuntimeError, "code 1; dump/skyline/probe.log"):
            self.probe()
        self.assertFalse(data[0].exists())
        self.assertIn("could not load", (self.sky / "probe.log").read_text(encoding="utf-8"))

    def test_timeout_is_an_error_and_cleans_temporary_data(self):
        data = []
        def boot(command, **kwargs):
            data.append(Path(kwargs["env"]["SSBU_DATA_ROOT"]))
            raise subprocess.TimeoutExpired(command, kwargs["timeout"])
        with mock.patch.object(subprocess, "run", side_effect=boot), \
             self.assertRaisesRegex(RuntimeError, "probe timed out"):
            self.probe()
        self.assertFalse(data[0].exists())

    def test_launch_error_also_cleans_temporary_data(self):
        data = []
        def boot(command, **kwargs):
            data.append(Path(kwargs["env"]["SSBU_DATA_ROOT"]))
            raise OSError("synthetic launch failure")
        with mock.patch.object(subprocess, "run", side_effect=boot), \
             self.assertRaisesRegex(OSError, "synthetic launch failure"):
            self.probe()
        self.assertFalse(data[0].exists())

    def test_character_entries_and_callbacks_still_detect_changes(self):
        (self.sky / "csk.json").write_text("[]", encoding="utf-8")
        def boot(command, **kwargs):
            (self.sky / "csk.json").write_text(json.dumps([{"name": "synthetic"}]), encoding="utf-8")
            (self.sky / "callbacks.txt").write_text("synthetic callback", encoding="utf-8")
            return subprocess.CompletedProcess(command, 0)
        with mock.patch.object(subprocess, "run", side_effect=boot):
            self.assertTrue(self.probe())

    def test_unchanged_character_entries_do_not_reapply_resources(self):
        (self.sky / "csk.json").write_text("[]", encoding="utf-8")
        with mock.patch.object(subprocess, "run", return_value=mock.Mock(returncode=0)):
            self.assertFalse(self.probe())
        self.assertEqual((self.sky / "csk.json").read_text(encoding="utf-8"), "[]")


@unittest.skipUnless(os.name == "nt" and (os.path.isfile(cc.CLANG) or shutil.which(cc.CLANG)),
                     "needs Windows clang-cl")
class DeviceIdTests(unittest.TestCase):
    def test_application_error_uses_the_sdk_message_offsets(self):
        text = (ROOT / "runtime/hle_skyline.c").read_text(encoding="utf-8")
        start = text.index("static void show_application_error(Cpu *c) {")
        function = text[start:text.index("\n}", start) + 2]
        source = r"""
#include <stdint.h>
#include <stdio.h>
#include <string.h>
typedef uint64_t u64;
typedef struct { u64 x[31]; } Cpu;
static unsigned char memory[0x1000];
#define P(type, address) ((type *)(memory + (address)))
""" + function + r"""
int main(void) {
    Cpu c = {0};
    c.x[0] = 32;
    memcpy(memory + 32 + 0x10, "BAD", 4);
    memcpy(memory + 32 + 0x810, "BAD", 4);
    strcpy((char *)memory + 32 + 0x14, "Synthetic plugin failure");
    strcpy((char *)memory + 32 + 0x814, "range end index 42 out of range for slice of length 12");
    show_application_error(&c);
    return 0;
}
"""
        with tempfile.TemporaryDirectory(prefix="skyline error ") as folder:
            path = Path(folder) / "test.c"
            exe = Path(folder) / "test.exe"
            path.write_text(source, encoding="utf-8")
            command = [cc.CLANG, "/nologo", "/O1", *cc.BASE_CFLAGS, str(path), "/Fe" + str(exe),
                       *cc.LINK_FLAGS, "/link", *cc.LINK_OPTIONS]
            ran = subprocess.run(command, cwd=folder, capture_output=True, text=True)
            self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)
            ran = subprocess.run([str(exe)], capture_output=True, text=True)
            self.assertEqual(ran.returncode, 0)
            self.assertIn("Synthetic plugin failure", ran.stderr)
            self.assertIn("range end index 42 out of range for slice of length 12", ran.stderr)
            self.assertNotIn("BAD", ran.stderr)

    def test_actual_shim_writes_one_stable_uuid_and_returns_success(self):
        # Compile the actual function, not a Python reimplementation, with a synthetic
        # guest mapping so using the raw guest pointer would fail this test.
        text = (ROOT / "runtime/hle_skyline.c").read_text(encoding="utf-8")
        start = text.index("static void pseudo_device_id(Cpu *c) {")
        end = text.index("\n}", start) + 2
        function = text[start:end]
        self.assertIn('{"_ZN2nn2oe17GetPseudoDeviceIdEPNS_4util4UuidE", pseudo_device_id}', text)
        source = r"""
#include <stdint.h>
#include <string.h>
typedef uint8_t u8;
typedef uint64_t u64;
typedef struct { u64 x[31]; } Cpu;
static unsigned char memory[64];
#define G2H(address) (memory + (address))
#define G2W(address, bytes) G2H(address)
""" + function + r"""
int main(void) {
    Cpu c = {0};
    unsigned char first[16];
    memset(memory, 0xA5, sizeof memory);
    c.x[0] = 8;
    c.x[1] = 0x12345678;
    pseudo_device_id(&c);
    if (c.x[0] != 0 || c.x[1] != 0x12345678) return 1;
    memcpy(first, memory + 8, sizeof first);
    int changed = 0;
    for (int i = 0; i < 16; i++) changed |= first[i] != 0xA5;
    if (!changed) return 2;
    for (int i = 0; i < 64; i++)
        if ((i < 8 || i >= 24) && memory[i] != 0xA5) return 3;
    c.x[0] = 32;
    pseudo_device_id(&c);
    if (c.x[0] || memcmp(first, memory + 32, 16)) return 4;
    c.x[0] = 0;
    pseudo_device_id(&c);
    return c.x[0] != 0;
}
"""
        with tempfile.TemporaryDirectory(prefix="skyline UUID ") as folder:
            path = Path(folder) / "test.c"
            exe = Path(folder) / "test.exe"
            path.write_text(source, encoding="utf-8")
            command = [cc.CLANG, "/nologo", "/O1", *cc.BASE_CFLAGS, str(path), "/Fe" + str(exe),
                       *cc.LINK_FLAGS, "/link", *cc.LINK_OPTIONS]
            ran = subprocess.run(command, cwd=folder, capture_output=True, text=True)
            self.assertEqual(ran.returncode, 0, ran.stdout + ran.stderr)
            ran = subprocess.run([str(exe)], capture_output=True)
            self.assertEqual(ran.returncode, 0)


if __name__ == "__main__":
    unittest.main()
