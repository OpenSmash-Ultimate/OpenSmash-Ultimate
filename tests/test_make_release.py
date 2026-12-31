#!/usr/bin/env python3
"""Tests for tools/release/make_release.py: the manifest the launcher reads, and the audit that keeps game data out
of a release.

    python -I tests/test_make_release.py [-v]"""
import json
import os
import sys
import tempfile
import unittest
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "tools", "release"))
import make_release as M   # noqa: E402

COMMIT = "0123456789abcdef0123456789abcdef01234567"


class Release(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.dist = self.tmp.name
        with open(os.path.join(self.dist, "OpenSmash.exe"), "wb") as f:
            f.write(b"MZ not a real launcher")
        self.zip("opensmash-runtime-windows-avx2.zip", {"ssbu.exe": b"MZ", "isa.txt": b"avx2"})
        self.zip(M.SOURCE, {"OpenSmash/tools/source_version.txt": COMMIT.encode() + b" 2026-12-26\n"})

    def tearDown(self):
        self.tmp.cleanup()

    def zip(self, name, entries):
        with zipfile.ZipFile(os.path.join(self.dist, name), "w") as z:
            for n, data in entries.items():
                z.writestr(n, data)

    def test_versions(self):
        self.assertEqual(M.version("v0.5.0"), "0.5.0")
        self.assertEqual(M.version("v0.5.0-rc.1"), "0.5.0-rc.1")
        for bad in ("main", "v0.4", "v04.0.0", "0.5.0.1"):
            with self.assertRaises(SystemExit):
                M.version(bad)

    def test_sources_are_for_the_tag(self):
        os.makedirs(os.path.join(self.dist, "tools"))
        with self.assertRaisesRegex(SystemExit, "no such file"):
            M.sources("v0.6.4", self.dist)
        with open(os.path.join(self.dist, "tools", "release_version.txt"), "w") as f:
            f.write("0.6.4\n")
        for tag in ("v0.6.4", "v0.6.4-rc.5"):
            self.assertEqual(M.sources(tag, self.dist), "0.6.4")
        for tag in ("v0.6.3", "v0.6.5", "v0.6.5-rc.1", "v0.6.40", "main"):
            with self.assertRaises(SystemExit, msg=tag):
                M.sources(tag, self.dist)
        with open(os.path.join(M.ROOT, "tools", "release_version.txt")) as f:   # (this folder's own file is one the check can take)
            own = f.read().strip()
        self.assertEqual(M.sources("v" + own), own)
        with open(os.path.join(M.ROOT, ".github", "workflows", "release.yml"), encoding="utf-8") as f:
            self.assertIn('make_release.py sources "$tag"', f.read().split("  runtime:")[0])   # (in the first job: all others need it)

    def test_manifest(self):
        m = M.manifest(self.dist, "v0.5.0", COMMIT, lobby="lobby.example.org:39010", min_level=1)
        with open(os.path.join(self.dist, M.MANIFEST)) as f:
            self.assertEqual(json.load(f), m)
        self.assertEqual(m["version"], "0.5.0")
        self.assertEqual(m["launcher"]["windows-x64"]["file"], "OpenSmash.exe")
        self.assertEqual(m["runtime"]["windows-avx2"]["sha256"], M.sha256(os.path.join(self.dist, "opensmash-runtime-windows-avx2.zip")))
        self.assertEqual((m["lobby"], m["min_client_level"]), ("lobby.example.org:39010", 1))
        for numbers in ("192.0.2.7:39421", "3232235777:39421", "localhost:39421"):   # (the official lobby is a DNS name)
            with self.assertRaises(SystemExit):
                M.manifest(self.dist, "v0.5.0", COMMIT, lobby=numbers)
        with open(os.path.join(self.dist, "SHA256SUMS")) as f:
            self.assertEqual(len(f.read().splitlines()), 3)

    def test_source(self):   # (0.6.4) the project's files for a first install: listed with their SHA-256, of this commit, never left out
        path = os.path.join(self.dist, M.SOURCE)
        self.assertEqual(M.manifest(self.dist, "v0.6.4", COMMIT)["source"], {"file": M.SOURCE, "sha256": M.sha256(path)})
        self.zip(M.SOURCE, {"OpenSmash/tools/source_version.txt": b"0" * 40 + b" 2026-12-26\n"})
        with self.assertRaisesRegex(SystemExit, "not the archive of"):
            M.manifest(self.dist, "v0.6.4", COMMIT)
        os.remove(path)
        with self.assertRaisesRegex(SystemExit, "could install nothing"):
            M.manifest(self.dist, "v0.6.4", COMMIT)
        root = os.path.join(HERE, "..")
        with open(os.path.join(root, ".github", "workflows", "release.yml"), encoding="utf-8") as f:   # (the workflow makes it, before the manifest)
            draft = f.read().split("  draft:")[1]
        self.assertLess(draft.index("git archive --format=zip --prefix=OpenSmash/ -o dist/" + M.SOURCE), draft.index("make_release.py manifest"))

    def test_game_build(self):   # (0.6.0) optional: what the game's update does, said at once by the launcher
        self.assertNotIn("game_build", M.manifest(self.dist, "v0.6.0", COMMIT))
        m = M.manifest(self.dist, "v0.6.0", COMMIT, game_build="recompile:10")
        self.assertEqual((m["game_build"], m["game_build_minutes"]), ("recompile", 10))
        m = M.manifest(self.dist, "v0.6.0", COMMIT, game_build="runtime")
        self.assertEqual(m["game_build"], "runtime")
        self.assertNotIn("game_build_minutes", m)
        for bad in ("rebuild", "recompile:0", "recompile:x", "recompile:1000", "none:5:5"):
            with self.assertRaises(SystemExit):
                M.manifest(self.dist, "v0.6.0", COMMIT, game_build=bad)
        with open(os.path.join(HERE, "..", "tools", "release", "game_build.txt")) as f:   # (the workflow's)
            M.game_build_arg(f.readline().strip())

    def tar(self, name, entries, link=None):
        import io
        import tarfile
        with tarfile.open(os.path.join(self.dist, name), "w:gz") as t:
            for n, data in entries.items():
                info = tarfile.TarInfo(n)
                info.size, info.mode = len(data), 0o755
                t.addfile(info, io.BytesIO(data))
            if link:
                info = tarfile.TarInfo(link)
                info.type, info.linkname = tarfile.SYMTYPE, "/etc/passwd"
                t.addfile(info)

    def test_unix_launchers(self):
        """(v0.5.0) the Linux and macOS launchers (OpenSmash.Avalonia) are listed beside OpenSmash.exe, audited inside"""
        self.tar("OpenSmash-linux-x64.tar.gz", {"./OpenSmash.Avalonia": b"ELF"})
        self.tar("OpenSmash-macos-arm64.tar.gz", {"./OpenSmash.Avalonia.app/Contents/MacOS/OpenSmash.Avalonia": b"Mach-O"})
        self.tar("OpenSmash-macos-x64.tar.gz", {"./OpenSmash.Avalonia.app/Contents/MacOS/OpenSmash.Avalonia": b"Mach-O x64"})
        m = M.manifest(self.dist, "v0.5.0", COMMIT)
        self.assertEqual(sorted(m["launcher"]), ["linux-x64", "macos-arm64", "macos-x64", "windows-x64"])
        self.assertEqual(m["launcher"]["linux-x64"], {"file": "OpenSmash-linux-x64.tar.gz",
                                                      "sha256": M.sha256(os.path.join(self.dist, "OpenSmash-linux-x64.tar.gz"))})
        self.tar("OpenSmash-linux-x64.tar.gz", {"./OpenSmash.Avalonia": b"ELF", "./prod.keys": b"x"})
        with self.assertRaises(SystemExit):
            M.manifest(self.dist, "v0.5.0", COMMIT)
        self.tar("OpenSmash-linux-x64.tar.gz", {"./OpenSmash.Avalonia": b"ELF"}, link="./OpenSmash.Avalonia.lnk")
        self.assertTrue(any("not a plain file" in p for p in M.audit([os.path.join(self.dist, "OpenSmash-linux-x64.tar.gz")])))
        os.remove(os.path.join(self.dist, "OpenSmash.exe"))
        self.tar("OpenSmash-linux-x64.tar.gz", {"./OpenSmash.Avalonia": b"ELF"})
        with self.assertRaises(SystemExit):   # (the Windows launcher is still required: v0.4.x launchers update from it)
            M.manifest(self.dist, "v0.5.0", COMMIT)

    def test_prerelease_only_testing(self):
        with self.assertRaises(SystemExit):
            M.manifest(self.dist, "v0.5.0-rc.1", COMMIT)
        self.assertEqual(M.manifest(self.dist, "v0.5.0-rc.1", COMMIT, channel="testing")["channel"], "testing")

    def test_unknown_file_refused(self):
        with open(os.path.join(self.dist, "notes.txt"), "w") as f:
            f.write("x")
        with self.assertRaises(SystemExit):
            M.manifest(self.dist, "v0.5.0", COMMIT)

    def test_recomplauncher_zip(self):
        """RecompLauncher's OpenSmash-vV-Windows-x64.zip: in SHA256SUMS and audited, not in the manifest; only this
        version's (v0.5.1 had none, and RecompLauncher's update took the project out of the players' folders)"""
        self.zip("OpenSmash-v0.5.1-Windows-x64.zip", {"OpenSmash.exe": b"MZ", "recomplauncher.json": b"{}",
                                                      "tools/install_opensmash.ps1": b"#"})
        m = M.manifest(self.dist, "v0.5.1", COMMIT)
        self.assertNotIn("OpenSmash-v0.5.1-Windows-x64.zip", json.dumps(m))
        with open(os.path.join(self.dist, "SHA256SUMS")) as f:
            self.assertIn(M.sha256(os.path.join(self.dist, "OpenSmash-v0.5.1-Windows-x64.zip")) + "  OpenSmash-v0.5.1-Windows-x64.zip",
                          f.read().splitlines())
        with self.assertRaises(SystemExit):   # (another release's zip)
            M.manifest(self.dist, "v0.5.2", COMMIT)
        self.zip("OpenSmash-v0.5.1-Windows-x64.zip", {"OpenSmash.exe": b"MZ", "keys/prod.keys": b"x"})
        with self.assertRaises(SystemExit):   # (audited inside like the runtime's zips)
            M.manifest(self.dist, "v0.5.1", COMMIT)

    def test_audit_finds_game_data(self):
        self.zip("opensmash-runtime-windows-x86-64-v2.zip", {"main.nso": b"NSO0", "keys/prod.keys": b"x",
                                                           "a.txt": b"header_key = " + b"0" * 64})
        bad = M.audit([os.path.join(self.dist, "opensmash-runtime-windows-x86-64-v2.zip")])
        self.assertEqual(len(bad), 3, bad)
        with self.assertRaises(SystemExit):
            M.manifest(self.dist, "v0.5.0", COMMIT)

    def test_service(self):
        out = os.path.join(self.dist, "svc.json")
        os.environ["OPENSMASH_SUPABASE_URL"] = "https://example.supabase.co"
        os.environ["OPENSMASH_SUPABASE_KEY"] = "sb_publishable_test"
        try:
            self.assertEqual(M.service(out)["url"], "https://example.supabase.co")
            os.environ["OPENSMASH_SUPABASE_KEY"] = "sb_secret_nope"
            with self.assertRaises(SystemExit):
                M.service(out)
        finally:
            del os.environ["OPENSMASH_SUPABASE_URL"], os.environ["OPENSMASH_SUPABASE_KEY"]

    def test_service_committed_and_required(self):
        out = os.path.join(self.dist, "svc2.json")
        with open(out, "w", encoding="utf-8") as f:
            f.write('{"url": "https://committed.supabase.co", "publishable_key": "sb_publishable_c", "sign_in_page": "", "account_page": ""}')
        self.assertEqual(M.service(out)["publishable_key"], "sb_publishable_c")   # (the committed values, no variables)
        with open(out, "w", encoding="utf-8") as f:
            f.write('{"url": "", "publishable_key": ""}')
        with self.assertRaises(SystemExit):   # (a release without the accounts service is refused)
            M.service(out)

    def test_repository_service_file(self):
        with open(os.path.join(os.path.dirname(__file__), "..", "OpenSmash.Core", "account_service.json"), encoding="utf-8") as f:
            s = json.load(f)
        self.assertTrue(s["url"].startswith("https://") and s["publishable_key"].startswith("sb_publishable_"))



# ---- (v0.5.5) the fighter icons of a release: tools/release/fighter_icons.py, the manifest's "icons", the archives -----
import hashlib   # noqa: E402
import importlib.util   # noqa: E402
import io   # noqa: E402
import pathlib   # noqa: E402
import subprocess   # noqa: E402

import fighter_icons as FI   # noqa: E402

PNG = bytes([0x89]) + b"PNG" + bytes([13, 10, 26, 10]) + bytes(8)
KEYS = [f"f{i:02d}" for i in range(90)]


def arena_pack(keys=KEYS, extra=None, png=PNG):
    """a pack as SSBU Arena serves it (scripts/fighter_icons.py there): <key>/1.png, stored"""
    out = io.BytesIO()
    with zipfile.ZipFile(out, "w") as z:
        for k in keys:
            z.writestr(f"{k}/1.png", png + k.encode())
        for n, d in (extra or {}).items():
            z.writestr(n, d)
    return out.getvalue()


class FighterIcons(unittest.TestCase):
    def test_pack_checked_and_written_the_same_way(self):
        icons = FI.icons_of(arena_pack(extra={"notes.txt": b"x"}))
        self.assertEqual(sorted(icons), KEYS)
        a, b = FI.pack(icons), FI.pack(dict(reversed(list(icons.items()))))
        self.assertEqual(a, b)   # (the same bytes for the same icons: the same SHA-256 release after release)
        with zipfile.ZipFile(io.BytesIO(a)) as z:
            self.assertEqual(z.namelist(), ["CREDITS.txt"] + [f"{k}/1.png" for k in KEYS])
            self.assertTrue(all(i.compress_type == zipfile.ZIP_STORED for i in z.infolist()))
        self.assertEqual(FI.icons_of(a), icons)

    def test_bad_packs_refused(self):
        for bad in (b"not a zip", arena_pack(KEYS[:10]), arena_pack(png=b"<html>"), arena_pack(extra={"../x/1.png": PNG})):
            with self.assertRaises(SystemExit):
                FI.icons_of(bad)

    def test_fetch_checks_pack_json(self):
        data = arena_pack()
        info = {"version": 1, "file": "pack-0123456789abcdef.zip", "sha256": hashlib.sha256(data).hexdigest(), "size": len(data), "count": 90}
        asked = []

        def get(url, limit):
            asked.append(url)
            return json.dumps(info).encode() if url.endswith("pack.json") else data
        self.assertEqual(sorted(FI.fetch("https://site.example", get)), KEYS)
        self.assertEqual(asked, ["https://site.example/fighters/pack.json", "https://site.example/fighters/pack-0123456789abcdef.zip"])
        for change in ({"sha256": "0" * 64}, {"size": 1}, {"file": "../evil.zip"}, {"version": 2}):
            with self.assertRaises(SystemExit):
                FI.fetch("https://site.example", lambda url, limit, c=change: json.dumps({**info, **c}).encode() if url.endswith("pack.json") else data)
        with self.assertRaises(SystemExit):
            FI.fetch("http://site.example", get)   # (https only, but for a local test server)

    def test_manifest_lists_the_icons(self):
        with tempfile.TemporaryDirectory() as dist:
            with open(os.path.join(dist, "OpenSmash.exe"), "wb") as f:
                f.write(b"MZ not a real launcher")
            with open(os.path.join(dist, FI.NAME), "wb") as f:
                f.write(FI.pack(FI.icons_of(arena_pack())))
            with zipfile.ZipFile(os.path.join(dist, M.SOURCE), "w") as z:
                z.writestr("OpenSmash/tools/source_version.txt", COMMIT)
            m = M.manifest(dist, "v0.5.5", COMMIT)
            self.assertEqual(m["icons"], {"file": FI.NAME, "sha256": M.sha256(os.path.join(dist, FI.NAME))})
            with open(os.path.join(dist, "SHA256SUMS")) as f:
                self.assertIn(f"{m['icons']['sha256']}  {FI.NAME}", f.read().splitlines())
            self.assertEqual(M.ICONS, FI.NAME)

    def test_recomplauncher_zip_holds_them(self):
        spec = importlib.util.spec_from_file_location("make_recomplauncher_zip", os.path.join(HERE, "..", "tools", "make_recomplauncher_zip.py"))
        R = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(R)
        self.assertEqual(R.ICONS, FI.NAME)
        with tempfile.TemporaryDirectory() as tmp:
            exe, icons = os.path.join(tmp, "OpenSmash.exe"), os.path.join(tmp, FI.NAME)
            with open(exe, "wb") as f:
                f.write(b"MZ")
            with open(icons, "wb") as f:
                f.write(FI.pack(FI.icons_of(arena_pack())))
            try:
                out = R.build("v0.5.5", exe, os.path.join(tmp, "out"), rev="HEAD", icons=icons)
            except (subprocess.CalledProcessError, FileNotFoundError):
                self.skipTest("no git checkout here")
            with zipfile.ZipFile(out) as z, open(icons, "rb") as f:
                self.assertEqual(z.read(FI.NAME), f.read())
                self.assertIn("OpenSmash.exe", z.namelist())

    def test_avalonia_archives_put_them_where_the_launcher_looks(self):
        spec = importlib.util.spec_from_file_location("publish_avalonia", os.path.join(HERE, "..", "tools", "publish_avalonia.py"))
        P = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(P)
        out = pathlib.Path("o")
        self.assertEqual(P.icons_folder("linux-x64", out), out)   # (beside the single-file program: AppContext.BaseDirectory)
        self.assertEqual(P.icons_folder("osx-arm64", out), out / "OpenSmash.Avalonia.app" / "Contents" / "Resources")
        self.assertEqual(P.ICONS, FI.NAME)


if __name__ == "__main__":
    unittest.main()
