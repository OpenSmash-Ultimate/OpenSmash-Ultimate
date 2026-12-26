"""OpenSmash.Avalonia/Layout/linux/sources.sh: a folder whose installer is older than 0.5.6 (it does not know
OPENSMASH_UPDATE_COMMIT and goes to the main branch) is brought to the commit the launcher names, by that installer's own
update step. The real installers of that time, with GitHub's addresses changed to a server of this test."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
import zipfile

ROOT = Path(__file__).resolve().parent.parent
SCRIPT = (ROOT / "OpenSmash.Avalonia" / "Layout" / "linux" / "sources.sh").read_text(encoding="utf-8")
OWN = "tools/linux/install_linux.py"
OLD = {"the first one": "1ed8fa21", "of 25 October": "a533b1da", "of November": "df947945", "the last one": "b84c5791",
       "0.6.3, which knows it (a set-up: its container.sh would stop first)": "8bf99afd"}
BEFORE, WANTED = "a" * 40, "c" * 40


def old_file(commit, path):
    r = subprocess.run(["git", "show", f"{commit}:{path}"], cwd=ROOT, capture_output=True)
    return r.stdout if r.returncode == 0 else None


@unittest.skipUnless(sys.platform.startswith("linux") and shutil.which("git") and all(old_file(c, OWN) for c in OLD.values()),
                     "needs Linux and the repository's history")
class OldFolderTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / "my games é"
        self.asked = asked = []
        self.zip_ok = True
        test = self
        new = {OWN: b"# the new installer: OPENSMASH_UPDATE_COMMIT\n", "tools/linux/kit.py": b"# new part\n", "tools/recomp.py": b"# new\n",
               "tools/source_version.txt": WANTED.encode() + b" 2026-12-26\n", "online_server.txt": b"new.example:1\n"}
        data = io.BytesIO()
        with zipfile.ZipFile(data, "w") as z:
            for name, body in new.items():
                z.writestr("OpenSmash-Ultimate-" + WANTED + "/" + name, body)

        class GitHub(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def do_GET(self):
                path = self.path.partition("?")[0]
                asked.append(path)
                body = None
                if path.endswith("/OpenSmash-Ultimate/OpenSmash-Ultimate/commits/" + WANTED):
                    body = json.dumps({"sha": WANTED, "commit": {"message": "", "committer": {"date": "2026-12-26T00:00:00Z"}}}).encode()
                elif path.endswith("/git/trees/" + BEFORE):
                    body = json.dumps({"truncated": False, "tree": [{"type": "blob", "path": p} for p in ("dropped.txt", OWN)]}).encode()
                elif path == "/OpenSmash-Ultimate/OpenSmash-Ultimate/zip/" + WANTED and test.zip_ok:
                    body = data.getvalue()
                self.send_response(200 if body is not None else 404)
                self.send_header("Content-Length", str(len(body or b"")))
                self.end_headers()
                self.wfile.write(body or b"")
        server = ThreadingHTTPServer(("127.0.0.1", 0), GitHub)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        self.at = f"http://127.0.0.1:{server.server_port}"

    def folder(self, commit):
        shutil.rmtree(self.root, ignore_errors=True)
        (self.root / "tools" / "linux").mkdir(parents=True)
        text = old_file(commit, OWN)
        for host in (b"https://api.github.com", b"https://codeload.github.com", b"https://raw.githubusercontent.com"):
            self.assertIn(host, text)
            text = text.replace(host, self.at.encode())
        self.installer = text
        (self.root / OWN).write_bytes(text)
        isa = old_file(commit, "tools/isa.py")
        if isa:
            (self.root / "tools" / "isa.py").write_bytes(isa)
        for name, body in (("tools/recomp.py", "# old\n"), ("tools/source_version.txt", BEFORE + " 2026-11-12\n"), ("dropped.txt", "x"),
                           ("save/system_data.bin", "a save"), ("dump/mine", "a game")):
            (self.root / name).parent.mkdir(parents=True, exist_ok=True)
            (self.root / name).write_text(body)

    def run_it(self, extra=""):
        return subprocess.run(["bash", "-c", SCRIPT.replace("local = old.local_commit()", extra + "\nlocal = old.local_commit()"), "opensmash", WANTED],
                              cwd=self.root, capture_output=True, text=True, stdin=subprocess.DEVNULL, timeout=60)

    def says(self, name):
        return (self.root / name).read_text()

    def test_brought_to_the_launchers_commit(self):
        for what, commit in OLD.items():
            with self.subTest(what):
                self.asked.clear()
                self.folder(commit)
                r = self.run_it()
                self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                self.assertTrue(r.stdout.startswith("[1/8] "), r.stdout)
                self.assertTrue(self.says("tools/source_version.txt").startswith(WANTED))
                self.assertIn("OPENSMASH_UPDATE_COMMIT", self.says(OWN))
                self.assertEqual(self.says("tools/linux/kit.py"), "# new part\n")
                self.assertFalse((self.root / "dropped.txt").exists())
                self.assertEqual((self.says("save/system_data.bin"), self.says("dump/mine")), ("a save", "a game"))
                self.assertFalse([p for p in self.asked if p.endswith("/main")], self.asked)

    def test_stopped_in_the_middle(self):
        # stopped before its last two files: the old installer is still there, so that Resume does it again
        self.folder(OLD["of November"])
        r = self.run_it("real = write\ndef write(path, data):\n    if path == own: raise KeyboardInterrupt\n    real(path, data)")
        self.assertNotEqual(r.returncode, 0)
        self.assertEqual(self.says("tools/linux/kit.py"), "# new part\n")
        self.assertEqual((self.root / OWN).read_bytes(), self.installer)
        self.assertTrue(self.says("tools/source_version.txt").startswith(BEFORE))
        self.assertEqual(self.run_it().returncode, 0)
        self.assertTrue(self.says("tools/source_version.txt").startswith(WANTED))

    def test_no_download(self):
        self.zip_ok = False
        self.folder(OLD["of November"])
        r = self.run_it()
        self.assertEqual(r.returncode, 1)
        self.assertIn("ERROR: ", r.stdout)
        self.assertEqual((self.root / OWN).read_bytes(), self.installer)
        self.assertTrue(self.says("tools/source_version.txt").startswith(BEFORE))


if __name__ == "__main__":
    unittest.main()
