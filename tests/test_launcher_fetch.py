"""tools/launcher_fetch.py: the OpenSmash launcher (OpenSmash.Avalonia) for Linux and macOS put beside the game, from
the newest release's build (named with its SHA-256 in opensmash-release.json) or built here. Made-up archives and a
made-up release only: no network, no .NET. Runs on Windows, Linux and macOS."""
import hashlib
import io
import json
import os
import sys
import tarfile
import tempfile
import unittest
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools"))
import launcher_fetch as lf  # noqa: E402

lf.AGAIN = (0, 0)   # (a release that is not found: asked again at once here)


def archive(entries):
    """a .tar.gz as tools/publish_avalonia.py makes it: entries (name, bytes or None for a folder, mode)"""
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:gz") as t:
        for name, data, mode in entries:
            info = tarfile.TarInfo(name)
            info.mode = mode
            if data is None:
                info.type = tarfile.DIRTYPE
                t.addfile(info)
            else:
                info.size = len(data)
                t.addfile(info, io.BytesIO(data))
    return buf.getvalue()


LINUX = archive([(".", None, 0o755), ("./OpenSmash.Avalonia", b"ELF launcher", 0o755), ("./LICENSE", b"gpl", 0o644),
                 ("./NOTICE.md", b"notices", 0o644)])
MAC = archive([(".", None, 0o755), ("./OpenSmash.Avalonia.app", None, 0o755), ("./OpenSmash.Avalonia.app/Contents", None, 0o755),
               ("./OpenSmash.Avalonia.app/Contents/Info.plist", b"plist", 0o644),
               ("./OpenSmash.Avalonia.app/Contents/MacOS", None, 0o755),
               ("./OpenSmash.Avalonia.app/Contents/MacOS/OpenSmash.Avalonia", b"Mach-O", 0o755),
               ("./OpenSmash.Avalonia.app/Contents/MacOS/libSkiaSharp.dylib", b"dylib", 0o644)])


class LauncherFetch(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = self.tmp.name
        for name in ("LICENSE", "NOTICE.md"):
            with open(os.path.join(self.root, name), "w") as f:
                f.write("the repository's own")

    def tearDown(self):
        self.tmp.cleanup()

    def read(self, *parts):
        with open(os.path.join(self.root, *parts), "rb") as f:
            return f.read()

    def test_platform_keys(self):
        self.assertEqual(lf.platform_key("Linux", "x86_64"), "linux-x64")
        self.assertEqual(lf.platform_key("Darwin", "arm64"), "macos-arm64")
        self.assertEqual(lf.platform_key("Darwin", "x86_64"), "macos-x64")
        self.assertIsNone(lf.platform_key("Linux", "aarch64"))   # (no build for it: the web launcher)
        self.assertIsNone(lf.platform_key("Windows", "AMD64"))   # (Windows has OpenSmash.exe)
        self.assertEqual(set(lf.KEYS), {"linux-x64", "macos-arm64", "macos-x64"})

    def test_linux_program_only(self):
        path = lf.unpack(LINUX, "linux-x64", self.root)
        self.assertEqual(path, os.path.join(self.root, "OpenSmash-Launcher"))
        self.assertEqual(self.read("OpenSmash-Launcher"), b"ELF launcher")
        self.assertEqual(self.read("LICENSE"), b"the repository's own")   # (nothing else of the archive)
        if os.name != "nt":
            self.assertEqual(os.stat(path).st_mode & 0o777, 0o755)
        lf.unpack(archive([("./OpenSmash.Avalonia", b"newer", 0o755)]), "linux-x64", self.root)
        self.assertEqual(self.read("OpenSmash-Launcher"), b"newer")
        self.assertEqual([n for n in os.listdir(self.root) if n.startswith(".OpenSmash")], [])

    def test_linux_icons_beside_the_program(self):
        """(v0.5.5) the release's fighter icons are put beside the program, where the launcher looks; none in the archive
        (an older release) or OPENSMASH_ICON_PACK=0: nothing written"""
        lf.unpack(LINUX, "linux-x64", self.root)
        self.assertFalse(os.path.exists(os.path.join(self.root, lf.ICONS)))
        with_icons = archive([(".", None, 0o755), ("./OpenSmash.Avalonia", b"ELF launcher", 0o755), ("./" + lf.ICONS, b"PK zip", 0o644)])
        lf.unpack(with_icons, "linux-x64", self.root)
        self.assertEqual(self.read(lf.ICONS), b"PK zip")
        self.assertEqual([n for n in os.listdir(self.root) if n.startswith(".")], [])
        os.remove(os.path.join(self.root, lf.ICONS))
        self.assertFalse(lf.unpack_icons(with_icons, self.root, {"OPENSMASH_ICON_PACK": "0"}))
        self.assertFalse(os.path.exists(os.path.join(self.root, lf.ICONS)))

    def test_linux_source_folder_kept(self):
        src = os.path.join(self.root, "OpenSmash.Avalonia")
        os.makedirs(src)
        with open(os.path.join(src, "OpenSmash.csproj"), "w") as f:
            f.write("<Project/>")
        lf.unpack(LINUX, "linux-x64", self.root)
        self.assertEqual(self.read("OpenSmash.Avalonia", "OpenSmash.csproj"), b"<Project/>")
        self.assertEqual(self.read("OpenSmash-Launcher"), b"ELF launcher")
        os.remove(os.path.join(self.root, "OpenSmash-Launcher"))
        os.makedirs(os.path.join(self.root, "OpenSmash-Launcher", "keep"))
        with self.assertRaises(lf.Error):
            lf.unpack(LINUX, "linux-x64", self.root)
        self.assertTrue(os.path.isdir(os.path.join(self.root, "OpenSmash-Launcher", "keep")))

    def test_mac_app_replaced_whole(self):
        old = os.path.join(self.root, "OpenSmash.Avalonia.app", "Contents", "stale.txt")
        os.makedirs(os.path.dirname(old))
        with open(old, "w") as f:
            f.write("old")
        path = lf.unpack(MAC, "macos-arm64", self.root)
        self.assertEqual(path, os.path.join(self.root, "OpenSmash.Avalonia.app"))
        self.assertEqual(self.read("OpenSmash.Avalonia.app", "Contents", "MacOS", "OpenSmash.Avalonia"), b"Mach-O")
        self.assertFalse(os.path.exists(old))
        if os.name != "nt":
            self.assertEqual(os.stat(os.path.join(path, "Contents", "MacOS", "OpenSmash.Avalonia")).st_mode & 0o777, 0o755)
            self.assertEqual(os.stat(os.path.join(path, "Contents", "Info.plist")).st_mode & 0o777, 0o644)
        self.assertEqual([n for n in os.listdir(self.root) if n.startswith(".OpenSmash")], [])

    def test_unsafe_archives_refused(self):
        for bad in (archive([("./OpenSmash.Avalonia/../../evil", b"x", 0o644)]), archive([("/OpenSmash.Avalonia", b"x", 0o755)])):
            with self.assertRaises(lf.Error):
                lf.unpack(bad, "linux-x64", self.root)
        buf = io.BytesIO()
        with tarfile.open(fileobj=buf, mode="w:gz") as t:
            link = tarfile.TarInfo("./OpenSmash.Avalonia")
            link.type, link.linkname = tarfile.SYMTYPE, "/bin/sh"
            t.addfile(link)
        with self.assertRaises(lf.Error):
            lf.unpack(buf.getvalue(), "linux-x64", self.root)
        with self.assertRaises(lf.Error):
            lf.unpack(archive([("./README.md", b"x", 0o644)]), "linux-x64", self.root)   # (no program in it)
        self.assertFalse(os.path.exists(os.path.join(self.root, "OpenSmash-Launcher")))

    def release(self, data, sha=None, key="linux-x64", name="OpenSmash-linux-x64.tar.gz"):
        manifest = {"schema": 1, "version": "0.5.0", "commit": "0" * 40, "channel": "stable",
                    "launcher": {"windows-x64": {"file": "OpenSmash.exe", "sha256": "1" * 64},
                                 key: {"file": name, "sha256": sha or hashlib.sha256(data).hexdigest()}}}
        asked = []

        def get(url):
            asked.append(url)
            if url == lf.LATEST:
                return json.dumps(manifest).encode()
            self.assertEqual(url, f"https://github.com/{lf.REPO}/releases/download/v0.5.0/{name}")
            return data
        return get, asked

    def test_release_checked_and_kept(self):
        get, asked = self.release(LINUX)
        logs = []
        path = lf.fetch_release(self.root, "linux-x64", get, log=logs.append)
        self.assertEqual(self.read("OpenSmash-Launcher"), b"ELF launcher")
        self.assertEqual(path, os.path.join(self.root, "OpenSmash-Launcher"))
        self.assertEqual(len(asked), 2)
        self.assertIsNone(lf.fetch_release(self.root, "linux-x64", get, log=logs.append))   # (already this release)
        self.assertEqual(len(asked), 3)   # (only the manifest asked again)
        self.assertIsNotNone(lf.fetch_release(self.root, "linux-x64", get, force=True, log=logs.append))

    def test_pre_release_order_and_choice(self):
        order = ["v0.6.3", "v0.6.4-osopt.2", "v0.6.4-rc.2", "v0.6.4-rc.10", "v0.6.4", "v0.6.5-rc.1"]
        self.assertEqual(sorted(reversed(order), key=lf.version_key), order)
        self.assertEqual([lf.version_key(t) for t in ("test-os-opt.2", "glslang-16.6.0-e6", "launcher-main", "sr/llvm-9.0.0")], [None] * 4)
        tags = {t: f"{i:040x}" for i, t in enumerate(["test-os-opt.2", "glslang-16.6.0-e6", "launcher-main", *order])}
        out = set(tags)

        def get(url):
            if url == lf.REFS:   # (as git's answer: the first line with the capabilities, an annotated tag's own object and its commit)
                return b"001e# service=git-upload-pack\n0000" + b"".join(
                    b"003d" + b"9" * 40 + b" refs/tags/" + t.encode() + b"\n003f" + c.encode() + b" refs/tags/" + t.encode() + b"^{}\n" for t, c in tags.items())
            tag = url.split("/download/")[1].split("/")[0]
            if tag not in out:
                raise lf.Error("HTTP Error 404: Not Found")
            return json.dumps({"schema": 1, "commit": tags[tag]}).encode()

        def goes(tag):
            found = lf.test_release(self.root, tags[tag], get)
            return found and found[0]
        self.assertIsNone(goes("v0.6.3"))
        self.assertEqual(goes("v0.6.4-rc.2"), "v0.6.4")           # (never 0.6.5-rc.1)
        out -= {"v0.6.4"}                                         # (still a draft)
        self.assertEqual(goes("v0.6.4-rc.2"), "v0.6.4-rc.10")
        out -= {"v0.6.4-rc.10"}
        self.assertEqual(goes("v0.6.4-rc.2"), "v0.6.4-rc.2")
        os.makedirs(os.path.join(self.root, "config"))
        with open(os.path.join(self.root, "config", "update_channel.txt"), "w") as f:
            f.write("testing\n")
        self.assertEqual(goes("v0.6.3"), "v0.6.5-rc.1")           # (chosen by the player)
        out -= {"v0.6.5-rc.1", "v0.6.4-rc.2"}
        with self.assertRaises(lf.Error):
            goes("v0.6.4-rc.2")                                   # (taken back: said, never v0.6.3)

    def test_not_found_once_is_not_taken_back(self):
        # (0.6.4-rc.5, two minutes after it was published: "not published any more", and then found every time)
        rc = "b" * 40
        os.makedirs(os.path.join(self.root, "tools"))
        with open(os.path.join(self.root, "tools", "source_version.txt"), "w") as f:
            f.write(rc + " 2026-12-26\n")
        found, gone = json.dumps({"schema": 1, "commit": rc}).encode(), lf.Error("x: HTTP Error 404: Not Found")

        def asked(*answers):
            left = list(answers)

            def get(url):
                if url == lf.REFS:
                    return f"003d{rc} refs/tags/v0.6.4-rc.5\n".encode()
                answer = left.pop(0)
                if isinstance(answer, Exception):
                    raise answer
                return answer
            waited = []
            with mock.patch.object(lf, "AGAIN", (5, 10)), mock.patch.object(lf.time, "sleep", waited.append):
                try:
                    return lf.test_release(self.root, rc, get)[0], waited
                except lf.Error as e:
                    return str(e), waited
        self.assertEqual(asked(found), ("v0.6.4-rc.5", []))
        self.assertEqual(asked(gone, found), ("v0.6.4-rc.5", [5]))
        self.assertEqual(asked(gone, gone, found), ("v0.6.4-rc.5", [5, 10]))
        self.assertIn("not published any more", asked(gone, gone, gone)[0])
        for other in (lf.Error("x: HTTP Error 503: 404 of them"), lf.Error("x: timed out"), b"<html>404</html>", b"{}", json.dumps({"schema": 1, "commit": "a" * 40}).encode()):   # (not asked, so nothing is said about the release)
            for answers in ((other,), (gone, other)):
                said = asked(*answers)[0]
                self.assertNotEqual(said, "v0.6.4-rc.5")
                self.assertNotIn("published", said)

    def test_pre_release_gets_its_own_launcher(self):
        # (0.6.4-rc.1: a tester's folder got the latest stable release's launcher)
        rc, old = "b" * 40, "a" * 40
        os.makedirs(os.path.join(self.root, "tools"))
        with open(os.path.join(self.root, "tools", "source_version.txt"), "w") as f:
            f.write(rc + " 2026-12-23\n")
        out = {"v0.6.3": ("0.6.3", old, b"old"), "v0.6.4-rc.2": ("0.6.4-rc.2", rc, LINUX)}

        def get(url):
            if url == lf.REFS:
                return f"003d{old} refs/tags/v0.6.3\n003d{rc} refs/tags/v0.6.4-rc.2\n".encode()
            tag = "v0.6.3" if url == lf.LATEST else url.split("/download/")[1].split("/")[0]
            if tag not in out:
                raise lf.Error("HTTP Error 404: Not Found")
            version, commit, data = out[tag]
            if not url.endswith(".json"):
                return data
            return json.dumps({"schema": 1, "version": version, "commit": commit, "launcher": {"linux-x64": {
                "file": "OpenSmash-linux-x64.tar.gz", "sha256": hashlib.sha256(data).hexdigest()}}}).encode()
        logs = []
        self.assertIsNotNone(lf.fetch_release(self.root, "linux-x64", get, log=logs.append))
        self.assertIn("0.6.4-rc.2", logs[-1])
        self.assertEqual(self.read("OpenSmash-Launcher"), b"ELF launcher")
        del out["v0.6.4-rc.2"]
        with self.assertRaises(lf.Error):   # (taken back: the one here stays, not v0.6.3's)
            lf.fetch_release(self.root, "linux-x64", get, force=True, log=logs.append)
        self.assertEqual(self.read("OpenSmash-Launcher"), b"ELF launcher")

    def test_never_an_older_launcher(self):
        # (a folder of 0.6.4 not released yet: its setup took 0.6.3's launcher, which put 0.6.3's files back by itself)
        mine, latest = "c" * 40, {"version": "0.6.3", "commit": "a" * 40}
        os.makedirs(os.path.join(self.root, "tools"))
        for name, text in (("source_version.txt", mine + " 2026-12-25\n"), ("release_version.txt", "0.6.4\n")):
            with open(os.path.join(self.root, "tools", name), "w") as f:
                f.write(text)

        def get(url):
            if url == lf.REFS:
                return f"003d{'a' * 40} refs/tags/v0.6.3\n".encode()
            if url != lf.LATEST:
                return LINUX
            return json.dumps({"schema": 1, **latest, "launcher": {"linux-x64": {
                "file": "OpenSmash-linux-x64.tar.gz", "sha256": hashlib.sha256(LINUX).hexdigest()}}}).encode()
        logs = []
        for force in (False, True):
            with self.assertRaisesRegex(lf.Error, "0.6.3.*older"):
                lf.fetch_release(self.root, "linux-x64", get, force=force, log=logs.append)
        self.assertEqual([n for n in os.listdir(self.root) if "aunch" in n], [])   # (nothing put here)
        latest["version"] = "0.6.4"                                  # (its own release, or a newer one: taken)
        self.assertIsNotNone(lf.fetch_release(self.root, "linux-x64", get, log=logs.append))

    def test_older_than_sources(self):
        os.makedirs(os.path.join(self.root, "tools"))
        self.assertFalse(lf.older_than_sources(self.root, "0.6.3"))   # (a folder of before 0.6.4 says nothing: as before)
        with open(os.path.join(self.root, "tools", "release_version.txt"), "w") as f:
            f.write("0.6.4\n")
        for text, old in ((None, True), ("", True), ("0.6.3", True), ("v0.6.3-rc.9", True), ("0.6.4-rc.5", False), ("0.6.4\n", False),
                          ("v0.6.10", False), ("0.10.0", False), ("1.0.0", False)):
            self.assertEqual(lf.older_than_sources(self.root, text), old, text)
        with open(os.path.join(lf.ROOT, "tools", "release_version.txt")) as f:
            self.assertIsNotNone(lf.read_version(f.read()))

    def test_release_sha_mismatch_refused(self):
        get, _ = self.release(LINUX, sha="f" * 64)
        with self.assertRaises(lf.Error):
            lf.fetch_release(self.root, "linux-x64", get, log=lambda s: None)
        self.assertFalse(os.path.exists(os.path.join(self.root, "OpenSmash-Launcher")))

    def line(self, *rates, body=b"x" * (20 << 20), ranges=True):
        """a server and a clock for lf.steady: rates, for each connection, bytes a second, or (rate, bytes after which it
        stands still)"""
        clock, asked, rates = [0.0], [], list(rates)

        class Answer:
            def __init__(self, req, timeout):
                at = int(req.headers["Range"][6:-1]) if ranges and "Range" in req.headers else 0
                asked.append(req.headers.get("Range"))
                rate = rates.pop(0) if len(rates) > 1 else rates[0]
                if isinstance(rate, Exception):
                    raise rate
                if at >= len(body):
                    raise lf.urllib.error.HTTPError(req.full_url, 416, "Range Not Satisfiable", {}, None)
                self.rate, self.stop = rate if isinstance(rate, tuple) else (rate, None)
                self.rest, self.timeout, self.given = memoryview(body)[at:], timeout, 0
                self.status = 206 if at else 200
                self.headers = {"Content-Length": str(len(self.rest)), "Content-Range": f"bytes {at}-{len(body) - 1}/{len(body)}"}

            def __enter__(self):
                return self

            def __exit__(self, *a):
                return False

            def read1(self, n):
                if self.stop is not None and self.given >= self.stop:
                    clock[0] += self.timeout
                    if self.timeout < 1:
                        raise AssertionError(self.timeout)
                    raise TimeoutError("The read operation timed out")
                out, self.rest = self.rest[:min(n, self.rate)], self.rest[min(n, self.rate):]
                self.given += len(out)
                clock[0] += len(out) / self.rate
                return out
        logs = []

        parts = lambda r, timeout: Answer(r, timeout), lambda: clock[0], lambda s: clock.__setitem__(0, clock[0] + s)

        def run():
            return lf.steady("https://github.com/x", logs.append, opened=parts[0], now=parts[1], sleep=parts[2])
        run.parts = parts
        return run, logs, asked, clock, body

    def test_steady_good_line(self):
        run, logs, asked, clock, body = self.line(1 << 20)
        self.assertEqual(run(), body)
        self.assertEqual(asked, [None])
        self.assertEqual(logs[-1], "the OpenSmash launcher: 20.0 MB in 20s")   # (BetaInstall.cs reads this one)
        self.assertRegex(logs[0], r"^the OpenSmash launcher: 10 of 20 MB, 1,024 KB/s$")

    def test_steady_crawling_connection_replaced(self):
        run, logs, asked, clock, body = self.line(20 << 10, 4 << 20)   # (the tester's 20 KB/s, then a good one)
        self.assertEqual(run(), body)
        self.assertEqual(len(asked), 2)
        self.assertRegex(asked[1], r"^bytes=\d+-$")
        self.assertLess(clock[0], 45)
        self.assertTrue(any("only 20 KB/s; going on over a new connection" in l for l in logs))

    def test_steady_stopped_connection_and_no_ranges(self):
        run, logs, asked, clock, body = self.line((4 << 20, 8 << 20), 4 << 20)
        self.assertEqual(run(), body)
        self.assertEqual(asked, [None, f"bytes={8 << 20}-"])
        run, logs, asked, clock, body = self.line((4 << 20, 8 << 20), 4 << 20, ranges=False)
        self.assertEqual(run(), body)   # (sent from its start again: not joined to the first part)

    def test_steady_slow_line_kept_until_the_limit(self):
        run, logs, asked, clock, body = self.line(80 << 10)   # (slow, but it arrives: 256 s)
        self.assertEqual(run(), body)
        self.assertEqual(len(asked), 1 + lf.RECONNECTS)
        run, logs, asked, clock, body = self.line(180 << 10, body=b"x" * (49 << 20))   # (the launcher's size: 279 s)
        self.assertEqual(run(), body)
        run, logs, asked, clock, body = self.line(20 << 10)
        with self.assertRaises(lf.Error) as e:
            run()
        self.assertIn("not complete after 5 minutes", str(e.exception))
        self.assertLess(clock[0], lf.LIMIT + lf.STALL)

    def test_steady_standing_still(self):
        run, logs, asked, clock, body = self.line((1 << 20, 0))
        with self.assertRaises(lf.Error):
            run()
        self.assertEqual(clock[0], lf.STALL * (1 + lf.RECONNECTS) + 17)

    def test_steady_errors_of_the_server(self):
        def http(code):
            return lf.urllib.error.HTTPError("https://github.com/x", code, "no", {}, None)
        run, logs, asked, clock, body = self.line((4 << 20, 8 << 20), http(503), 4 << 20)
        self.assertEqual(run(), body)
        self.assertEqual(asked[-1], f"bytes={8 << 20}-")
        run, logs, asked, clock, body = self.line(http(404))
        with self.assertRaises(lf.Error) as e:
            run()
        self.assertIn("404", str(e.exception))
        self.assertEqual(len(asked), 1)

    def test_steady_line_cut_every_few_mb(self):
        run, logs, asked, clock, body = self.line((4 << 20, 3 << 20))   # (each connection brings 4 MB, then nothing)
        self.assertEqual(run(), body)
        self.assertGreater(len(asked), 1 + lf.RECONNECTS)

    def test_steady_used_for_the_real_download(self):
        get, _ = self.release(LINUX)
        said = []
        with mock.patch.object(lf, "download", get), \
                mock.patch.object(lf, "kept", lambda url, root, sha, log: said.append(url) or get(url)):
            self.assertIsNotNone(lf.fetch_release(self.root, "linux-x64", get, force=True, log=lambda s: None))
        self.assertEqual([u.rsplit("/", 1)[1] for u in said], ["OpenSmash-linux-x64.tar.gz"])

    def test_part_kept_for_the_next_try(self):
        body, sha = b"y" * (20 << 20), hashlib.sha256(b"y" * (20 << 20)).hexdigest()
        cache = os.path.join(self.root, "build", "cache")
        part = os.path.join(cache, f"launcher_{sha}.partial")

        def go(*rates, body=body):
            """one update's try over a line like that: (the file or None, the Range of each connection)"""
            clock_run, logs, asked, clock, _ = self.line(*rates, body=body)
            opened, now, sleep = clock_run.parts
            get = lambda url, log, data: lf.steady(url, log, opened=opened, now=now, sleep=sleep, data=data)
            try:
                return lf.kept("https://github.com/x", self.root, sha, logs.append, get), asked
            except lf.Error:
                return None, asked
        got, asked = go(45 << 10)   # (45 KB/s: 13 MB in 5 minutes)
        self.assertIsNone(got)
        size = os.path.getsize(part)
        self.assertGreater(size, 10 << 20)
        got, asked = go(4 << 20)
        self.assertEqual((got, asked), (body, [f"bytes={size}-"]))   # (only the rest)
        self.assertFalse(os.path.exists(part))
        for damaged in (b"z" * (5 << 20), b"z" * (30 << 20)):   # (other bytes; more of them than the file has)
            os.makedirs(cache, exist_ok=True)
            with open(part, "wb") as f:
                f.write(damaged)
            self.assertEqual(go(4 << 20)[0], body)
            self.assertFalse(os.path.exists(part))
        other = os.path.join(cache, "launcher_" + "0" * 64 + ".partial")   # (another release's)
        with open(other, "wb") as f:
            f.write(b"z" * (5 << 20))
        half = part + ".new"   # (stopped while a part was written)
        with open(half, "wb") as f:
            f.write(b"z" * 100)
        self.assertEqual(go(4 << 20), (body, [None]))
        self.assertFalse(os.path.exists(other))
        self.assertFalse(os.path.exists(half))

    def test_part_on_a_full_disk(self):
        """The part can't be kept: what stopped the download is still the error said, and no half part is left."""
        logs, sha = [], "1" * 64

        def get(url, log, data):
            data += b"y" * (2 << 20)
            raise lf.Error("the line")
        with mock.patch.object(lf.os, "replace", side_effect=OSError(28, "No space left on device")):
            with self.assertRaisesRegex(lf.Error, "the line"):
                lf.kept("https://github.com/x", self.root, sha, logs.append, get)
        self.assertIn("No space left on device", logs[-1])
        self.assertEqual(os.listdir(os.path.join(self.root, "build", "cache")), [])

    def test_release_without_this_platform(self):
        get, _ = self.release(MAC, key="macos-arm64", name="OpenSmash-macos-arm64.tar.gz")
        with self.assertRaises(lf.Error):
            lf.fetch_release(self.root, "linux-x64", get, log=lambda s: None)
        with self.assertRaises(lf.Error):
            lf.pick({"schema": 1, "version": "0.5.0", "launcher": {"linux-x64": {"file": "../x", "sha256": "0" * 64}}}, "linux-x64")

    def test_build_again_only_when_sources_change(self):
        src = os.path.join(self.root, "OpenSmash.Avalonia")
        os.makedirs(os.path.join(src, "obj"))
        with open(os.path.join(src, "OpenSmash.csproj"), "w") as f:
            f.write("<Project/>")
        with open(os.path.join(src, "obj", "noise"), "w") as f:
            f.write("1")
        runs = []

        class Done:
            returncode = 0

        def run(cmd):
            runs.append(cmd)
            return Done()
        before = lf.sources_hash(self.root)
        with open(os.path.join(src, "obj", "noise"), "w") as f:
            f.write("2")
        self.assertEqual(lf.sources_hash(self.root), before)   # (build output is not a source)
        lf.build(self.root, "macos-arm64", log=lambda s: None, run=run)
        self.assertEqual(runs[0][-2:], ["--rid", "osx-arm64"])
        os.makedirs(os.path.join(self.root, "OpenSmash.Avalonia.app"))
        self.assertIsNone(lf.build(self.root, "macos-arm64", log=lambda s: None, run=run))
        with open(os.path.join(src, "MainWindow.cs"), "w") as f:
            f.write("changed")
        lf.build(self.root, "macos-arm64", log=lambda s: None, run=run)
        self.assertEqual(len(runs), 2)

    def test_dry_run_asks_nothing(self):
        from unittest import mock

        def get(url):
            raise AssertionError("a dry run asked the network: " + url)
        logs = []
        with mock.patch.object(lf, "platform_key", return_value="linux-x64"), mock.patch.object(lf, "can_build", return_value=False):
            self.assertFalse(lf.ensure(self.root, dry_run=True, log=logs.append, get=get))
        self.assertIn("the newest release's", logs[0])
        self.assertFalse(os.path.exists(os.path.join(self.root, "OpenSmash-Launcher")))
        with mock.patch.object(lf, "platform_key", return_value=None):   # (no build for this computer: the web launcher)
            self.assertFalse(lf.ensure(self.root, log=logs.append, get=get))

    def test_a_players_folder_never_builds(self):
        # (0.6.4: with the .NET SDK on the computer every setup and update built the launcher, minutes of it)
        built, logs, program = [], [], os.path.join(self.root, "OpenSmash-Launcher")

        def build(root, key, *a, **k):
            built.append(key)

        def offline(url):
            raise lf.Error("no network here")

        def go(how="auto", get=None):
            return lf.ensure(self.root, how, log=logs.append, get=get or self.release(LINUX)[0])
        with mock.patch.object(lf, "platform_key", return_value="linux-x64"), mock.patch.object(lf, "can_build", return_value=True), \
                mock.patch.object(lf, "build", build), mock.patch.dict(os.environ, {"OPENSMASH_LAUNCHER_REBUILDS": ""}):
            self.assertFalse(go(get=offline))             # (nothing there, no network: said in one line, no error)
            self.assertEqual(len(logs), 1)
            self.assertRegex(logs[0], "no network here.*goes on without it.*setup again later.*/releases")
            self.assertTrue(go())
            self.assertEqual(self.read("OpenSmash-Launcher"), b"ELF launcher")
            with open(program, "wb") as f:
                f.write(b"an older one")
            for get in (offline, self.release(LINUX, sha="f" * 64)[0], self.release(b"no archive")[0]):
                logs.clear()
                os.remove(lf.stamp(self.root, "launcher_release.txt")) if os.path.exists(lf.stamp(self.root, "launcher_release.txt")) else None
                self.assertTrue(go(get=get))              # (the one here stays, whatever goes wrong)
                self.assertEqual(self.read("OpenSmash-Launcher"), b"an older one")
                self.assertRegex(logs[-1], "already here stays")
            self.assertEqual(built, [])
            go("build")                                   # (asked for by name)
            self.assertEqual(built, ["linux-x64"])
            with open(os.path.join(self.root, ".git"), "w") as f:   # (a worktree's is a file)
                f.write("gitdir: x")
            go()
            self.assertEqual(len(built), 2)

    def test_nothing_done_when_it_is_this_version(self):
        commit = "b" * 40
        os.makedirs(os.path.join(self.root, "tools"))
        with open(os.path.join(self.root, "tools", "source_version.txt"), "w") as f:
            f.write(commit + " 2026-12-29\n")
        with open(os.path.join(self.root, "OpenSmash-Launcher"), "w") as f:
            f.write("here")

        class Said:
            def __init__(self, text, returncode=0):
                self.stdout, self.returncode = text, returncode

        def ours(said):
            def run(cmd, **k):
                self.assertEqual(cmd, [os.path.join(self.root, "OpenSmash-Launcher"), "--source-info"])
                if isinstance(said, Exception):
                    raise said
                return said
            return lf.is_ours(self.root, "linux-x64", run)
        self.assertTrue(ours(Said(json.dumps({"Repository": "x", "Revision": commit.upper()}))))
        for other in (Said(json.dumps({"Revision": "c" * 40})), Said("{}"), Said("[]"), Said(""), Said(json.dumps({"Revision": commit}), 1),
                      OSError("not a program"), lf.subprocess.TimeoutExpired("x", 20)):
            self.assertFalse(ours(other), other)
        self.assertFalse(lf.is_ours(self.root, "macos-arm64"))   # (none there: nothing is run)

        def get(url):
            raise AssertionError("asked the network: " + url)
        for how in ("auto", "release"):
            with mock.patch.object(lf, "platform_key", return_value="linux-x64"), mock.patch.object(lf, "can_build", return_value=True), \
                    mock.patch.object(lf, "is_ours", return_value=True), mock.patch.dict(os.environ, {"OPENSMASH_LAUNCHER_REBUILDS": ""}):
                self.assertTrue(lf.ensure(self.root, how, log=lambda s: None, get=get))

    def test_left_alone_while_it_replaces_itself(self):
        # (0.6.4: an update begun by the launcher, which has taken the release's already: not built or fetched a second time)
        from unittest import mock
        asked = []

        def get(url):
            asked.append(url)
            raise lf.Error("no network here")
        program = os.path.join(self.root, "OpenSmash-Launcher")
        with mock.patch.object(lf, "platform_key", return_value="linux-x64"), mock.patch.object(lf, "can_build", return_value=False):
            with mock.patch.dict(os.environ, {"OPENSMASH_LAUNCHER_REBUILDS": "1"}):
                self.assertFalse(lf.ensure(self.root, log=lambda s: None, get=get))   # (none there: fetched as ever)
                self.assertEqual(len(asked), 1)
                with open(program, "w") as f:
                    f.write("the new one")
                self.assertTrue(lf.ensure(self.root, log=lambda s: None, get=get))
                self.assertEqual(len(asked), 1)
                lf.ensure(self.root, "release", log=lambda s: None, get=get)          # (asked for by name)
                self.assertEqual(len(asked), 2)
            with mock.patch.dict(os.environ, {"OPENSMASH_LAUNCHER_REBUILDS": ""}):
                lf.ensure(self.root, log=lambda s: None, get=get)                     # (the setup in a terminal)
                self.assertEqual(len(asked), 3)

    def test_launch_scripts_prefer_it(self):
        for path, needle in (("opensmash-launcher.sh", '"$launcher" --project "$root"'),
                             ("OpenSmash Launcher.command", 'open "$root/OpenSmash.Avalonia.app" --args --project "$root"')):
            with open(os.path.join(ROOT, path), encoding="utf-8") as f:
                text = f.read()
            self.assertIn(needle, text, path)
            if path == "opensmash-launcher.sh":   # (the new name first; an older install's program file as the fallback)
                self.assertIn('launcher="$root/OpenSmash-Launcher"', text)
                self.assertIn('[ ! -f "$launcher" ] && [ -f "$root/OpenSmash.Avalonia" ]', text)
            self.assertIn("--web", text, path)                       # (the web launcher stays, as the fallback)
            self.assertIn("tools/weblauncher/launcher.py", text, path)
        for path in (os.path.join("tools", "linux", "install_linux.py"), os.path.join("tools", "mac", "install_mac.py")):
            with open(os.path.join(ROOT, path), encoding="utf-8") as f:
                self.assertIn("launcher_fetch.ensure(ROOT", f.read(), path)


if __name__ == "__main__":
    unittest.main()
