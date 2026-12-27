"""tools/linux/container.sh: an image-based system gets OpenSmash in a container, never packages of its own accord. The
scripts run in bash with a made-up toolbox, distrobox and podman that write down what they were asked."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
SILVERBLUE = 'NAME="Fedora Linux"\nVERSION_ID=45\nID=fedora\nPRETTY_NAME="Fedora Linux 45 (Silverblue)"\n'
BAZZITE = 'NAME="Bazzite"\nVERSION_ID="45"\nID=bazzite\nID_LIKE="fedora"\nPRETTY_NAME="Bazzite"\n'
STEAMOS = 'NAME="SteamOS"\nVERSION_ID=3.9\nID=steamos\nID_LIKE=arch\nPRETTY_NAME="SteamOS"\n'
ARCH = 'NAME="Arch Linux"\nID=arch\nPRETTY_NAME="Arch Linux"\n'


def bash():
    if os.name != "nt":
        return shutil.which("bash")
    for base in (os.environ.get("ProgramFiles", r"C:\Program Files"), os.environ.get("LOCALAPPDATA", "") + r"\Programs"):
        p = os.path.join(base, "Git", "bin", "bash.exe")   # (not System32's, which is WSL's)
        if os.path.isfile(p):
            return p
    return None


@unittest.skipUnless(bash(), "no bash here")
class ContainerTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.top = Path(tmp.name)
        self.root, self.probe, self.bin = self.top / "Open Smash", self.top / "system", self.top / "bin"
        for d in (self.root / "tools" / "linux", self.probe / "etc", self.probe / "run", self.bin):
            d.mkdir(parents=True)
        for rel in ("install-opensmash.sh", "play-ssbu.sh", "tools/linux/container.sh"):
            shutil.copy(ROOT / rel, self.root / rel)
        # (the installer proper: says it ran; --check-packages: what FAKE_READY says)
        (self.root / "tools/linux/install_linux.py").write_text(
            "import os, sys\nif '--check-packages' in sys.argv: sys.exit(0 if os.environ.get('FAKE_READY') else 1)\n"
            "if '--check-kit' in sys.argv: sys.exit(0 if os.environ.get('FAKE_KIT') else 1)\n"
            "print('INSTALLER', *sys.argv[1:])\n", newline="\n")
        self.tool("python3", f'exec "{Path(sys.executable).as_posix()}" "$@"')

    def tool(self, name, body='echo "$(basename "$0") $*" >>"$FAKE_LOG"'):
        p = self.bin / name
        p.write_text("#!/usr/bin/env bash\n" + body + "\n", newline="\n")
        p.chmod(0o755)

    def system(self, os_release, ostree=False, inside=None):
        (self.probe / "etc/os-release").write_text(os_release, newline="\n")
        if ostree:
            (self.probe / "run/ostree-booted").touch()
        if inside:
            (self.probe / "run/.containerenv").write_text(f'engine="podman"\nname="{inside}"\n', newline="\n")

    def run_script(self, script, *args, answer=None, there=False, env=None):
        log = self.top / "log.txt"
        log.write_text("")
        self.tool("podman", f"exit {0 if there else 1}")
        e = {k: v for k, v in os.environ.items() if not k.startswith(("SSBU_", "CONTAINER", "FAKE_"))}
        e.update(FAKE_LOG=log.as_posix(), SSBU_CONTAINER_PROBE=self.probe.as_posix(), BASH_ENV="", **(env or {}))
        if answer is not None:
            e["SSBU_CONTAINER_ASK"] = "1"   # (the question, though no terminal is here)
        # (the made-up tools first, whatever the shell puts before PATH as it starts)
        line = 'export PATH="$(cd "$1" && pwd):$PATH"; shift; exec bash "$@"'
        r = subprocess.run([bash(), "-c", line, "x", self.bin.as_posix(), (self.root / script).as_posix(), *args], env=e,
                           input=(answer or "").encode(), capture_output=True, timeout=60)   # (bytes: no \r of Windows' in the answer)
        return r.returncode, (r.stdout + r.stderr).decode("utf-8", "replace").replace("\r\n", "\n"), log.read_text(encoding="utf-8").splitlines()

    def noted(self):
        p = self.root / "build/container.txt"
        return p.read_text().strip() if p.exists() else None

    def test_bazzite_asks_then_uses_distrobox(self):
        self.system(BAZZITE, ostree=True)
        self.tool("distrobox")
        self.tool("toolbox")
        code, out, ran = self.run_script("install-opensmash.sh", "--jobs", "4", answer="y\n", env={"SSBU_X": "a b", "PRIVATE": "no"})
        self.assertEqual(code, 0, out)
        self.assertEqual(ran[0], "distrobox create --yes --name opensmash --image registry.fedoraproject.org/fedora-toolbox:45")
        self.assertTrue(ran[1].startswith("distrobox enter opensmash -- env "), ran)
        self.assertIn("SSBU_X=a b", ran[1])
        self.assertNotIn("PRIVATE", ran[1])
        self.assertTrue(ran[1].endswith("install-opensmash.sh --jobs 4"), ran)
        self.assertEqual(self.noted(), "distrobox opensmash")
        self.assertIn("4 GB of disk", out)           # (said before the question)
        self.assertNotIn("INSTALLER", out)

    def test_says_its_python(self):
        """OPENSMASH_FIND_PYTHON=1 (the launcher's check of the game files): the Python the set-up would use, nothing asked or
        installed; none where a container is still to be made, which has its own."""
        (self.root / "tools/linux/install.sh").write_bytes((ROOT / "OpenSmash.Avalonia/Layout/linux/install.sh").read_bytes())
        self.tool("python3", "exit 1")   # (3.9)
        self.tool("python3.14", f'exec "{Path(sys.executable).as_posix()}" "$@"')
        for system, env, there in (('ID=ubuntu\n', {}, True), (BAZZITE, {}, False), (BAZZITE, {"FAKE_KIT": "1"}, True)):
            self.system(system, ostree=system == BAZZITE)
            for script in ("install-opensmash.sh", "tools/linux/install.sh"):
                code, out, ran = self.run_script(script, env={"OPENSMASH_FIND_PYTHON": "1", **env})
                self.assertEqual((code, ran), (0 if there else 1, []), out)
                self.assertRegex(out, r"^PYTHON /.*/bin/python3\.14\n$" if there else "^$")
        self.assertIsNone(self.noted())

    def test_silverblue_uses_its_toolbox(self):
        if shutil.which("distrobox"):
            self.skipTest("a real distrobox is here, and it comes first")
        self.system(SILVERBLUE, ostree=True)
        self.tool("toolbox")
        _code, _out, ran = self.run_script("install-opensmash.sh", answer="yes\n")
        self.assertEqual(ran[0], "toolbox --assumeyes create --image registry.fedoraproject.org/fedora-toolbox:45 opensmash")
        self.assertTrue(ran[1].startswith("toolbox run --container opensmash env "), ran)
        self.assertEqual(self.noted(), "toolbox opensmash")

    def test_no_means_nothing_is_made(self):
        self.system(BAZZITE, ostree=True)
        self.tool("distrobox")
        self.tool("sudo")
        for answer in ("n\n", "\n", ""):
            code, out, ran = self.run_script("install-opensmash.sh", answer=answer)
            self.assertEqual((code, ran, self.noted()), (1, [], None), out)

    def test_the_launcher_makes_none_by_itself(self):
        # (--yes is about the folders; there is no terminal to ask in)
        self.system(BAZZITE, ostree=True)
        self.tool("distrobox")
        self.tool("sudo")
        code, out, ran = self.run_script("install-opensmash.sh", "--yes")
        self.assertEqual((code, ran, self.noted()), (1, [], None), out)
        # (the launcher shows the ERROR line alone: what to run is on it)
        self.assertRegex(out, r'ERROR: one step needs you: open a terminal, run  bash ".*/install-opensmash.sh"')
        code, _out, ran = self.run_script("install-opensmash.sh", "--yes", "--container")
        self.assertEqual((code, len(ran)), (0, 2))

    def test_the_launcher_asks_in_its_window(self):
        # (SSBU_CONTAINER_GUI: the "CONTAINER?" line is the question; the answer comes on the input)
        self.system(BAZZITE, ostree=True)
        self.tool("distrobox")
        for answer, code_, made in (("yes\n", 0, 2), ("no\n", 130, 0), ("", 130, 0), ("y\n", 130, 0)):
            code, out, ran = self.run_script("install-opensmash.sh", "--yes", answer=answer, env={"SSBU_CONTAINER_GUI": "1"})
            self.assertEqual((code, len(ran)), (code_, made), out)
            self.assertIn("CONTAINER? distrobox", out.splitlines())
            self.assertNotIn("ERROR", out)
        code, out, ran = self.run_script("install-opensmash.sh", "--yes", "--container", env={"SSBU_CONTAINER_GUI": "1"})
        self.assertEqual((code, len(ran)), (0, 2), out)
        self.assertNotIn("CONTAINER?", out)

    def test_the_launcher_says_when_there_is_no_tool(self):
        if shutil.which("distrobox") or shutil.which("toolbox"):
            self.skipTest("a real one is here")
        self.system(BAZZITE, ostree=True)
        code, out, ran = self.run_script("install-opensmash.sh", "--yes", env={"SSBU_CONTAINER_GUI": "1"})
        self.assertEqual((code, ran), (1, []), out)
        self.assertEqual(sum(line.startswith("ERROR: ") and "Install distrobox" in line for line in out.splitlines()), 1, out)

    def test_install_log_is_written_once(self):
        self.system(ARCH)
        self.run_script("install-opensmash.sh", "--one")
        self.assertEqual((self.root / "install.log").read_text().strip(), "INSTALLER --one")
        code, out, _ran = self.run_script("install-opensmash.sh", "--two", env={"SSBU_INSTALL_LOG": "0"})
        self.assertEqual((code, out.strip()), (0, "INSTALLER --two"))
        self.assertEqual((self.root / "install.log").read_text().strip(), "INSTALLER --one")

    def test_the_build_kit_needs_no_container(self):
        self.tool("distrobox")
        for system in (BAZZITE, STEAMOS):
            self.system(system, ostree=system is BAZZITE)
            code, out, ran = self.run_script("install-opensmash.sh", "--yes", env={"FAKE_KIT": "1"})
            self.assertEqual((code, ran, self.noted()), (0, [], None), out)
            self.assertIn("INSTALLER --yes", out)
        # (a container asked for is made all the same)
        code, _out, ran = self.run_script("install-opensmash.sh", "--container", env={"FAKE_KIT": "1"})
        self.assertEqual((code, len(ran)), (0, 2))

    def test_steamos_gets_arch(self):
        self.system(STEAMOS)
        self.tool("distrobox")
        _code, _out, ran = self.run_script("install-opensmash.sh", answer="y\n")
        self.assertEqual(ran[0], "distrobox create --yes --name opensmash --image docker.io/library/archlinux:latest")

    def test_no_tool_is_not_installed_for_you(self):
        if shutil.which("distrobox") or shutil.which("toolbox"):
            self.skipTest("a real one is here")
        self.system(BAZZITE, ostree=True)
        self.tool("sudo")
        code, out, ran = self.run_script("install-opensmash.sh", answer="y\n")
        self.assertEqual((code, ran), (1, []), out)
        self.assertIn("neither distrobox nor toolbox", out)
        self.assertIn("ERROR: this system needs distrobox first", out)

    def test_no_container_where_none_is_needed(self):
        self.tool("distrobox")
        self.system(ARCH)
        self.assertIn("INSTALLER", self.run_script("install-opensmash.sh")[1])
        self.system(BAZZITE, ostree=True)
        for args, env in (((), {"FAKE_READY": "1"}), (("--host-packages",), {}), ((), {"SSBU_CONTAINER": "0"})):
            code, out, ran = self.run_script("install-opensmash.sh", *args, env=env)
            self.assertEqual((code, ran), (0, []), out)
            self.assertIn("INSTALLER", out)

    def test_a_container_of_your_own_is_remembered(self):
        self.system(ARCH, inside="my-arch")
        code, out, ran = self.run_script("install-opensmash.sh", env={"CONTAINER_ID": "my-arch"})
        self.assertEqual((code, ran, self.noted()), (0, [], "distrobox my-arch"), out)
        self.assertIn("INSTALLER", out)
        # outside, from the applications menu: on in it
        (self.probe / "run/.containerenv").unlink()
        self.tool("distrobox")
        _code, out, ran = self.run_script("play-ssbu.sh", "--x", there=True)
        self.assertEqual(len(ran), 1, out)
        self.assertTrue(ran[0].startswith("distrobox enter my-arch -- env "), ran)
        self.assertTrue(ran[0].endswith("play-ssbu.sh --x"), ran)
        # (a container that was removed: said)
        _code, out, ran = self.run_script("play-ssbu.sh", there=False)
        self.assertEqual(ran, [])
        self.assertIn("not there any more", out)

    def test_every_script_that_starts_something_goes_on_in_it(self):
        names = ["play-ssbu.sh", "opensmash-launcher.sh", "tools/linux/rebuild-all.sh", "OpenSmash.Avalonia/Layout/linux/play.sh"]
        names += [f"launchers/{p.name}" for p in (ROOT / "launchers").glob("*.sh")]
        for name in names:
            own = "tools/linux/play.sh" if "Layout" in name else name
            self.assertIn(f'container_run "$root" bash "$root/{own}" "$@"', (ROOT / name).read_text(encoding="utf-8"), name)

    def test_the_command_the_launcher_wraps(self):
        self.system(ARCH)
        code, out, _ = self.run_script("tools/linux/container.sh", self.root.as_posix(), "echo", "as it is")
        self.assertEqual((code, out.strip()), (0, "as it is"))


@unittest.skipIf(os.name == "nt", "the Linux installer")
class ThroughInstallShTests(unittest.TestCase):
    """install_linux.py started without install-opensmash.sh (an older installer that updated itself, an older
    tools/linux/install.sh): it goes on through the script, once."""

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name) / "Open Smash"
        for rel in ("tools/linux/install_linux.py", "tools/linux/container.sh", "tools/linux/kit.py", "install-opensmash.sh",
                    "OpenSmash.Avalonia/Layout/linux/install.sh", "OpenSmash.Avalonia/Layout/linux/play.sh"):
            (self.root / rel).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(ROOT / rel, self.root / rel)

    def run_main(self, *args, env=None, updated=False, image=True):
        code = ("import sys, os; sys.path[:0] = [sys.argv[1] + '/tools/linux', sys.argv[2]]\n"
                "import install_linux as i\n"
                "i.ROOT = sys.argv[1]; i.image_system = lambda: %r; i.step_update = lambda a: %r\n"
                "i.os.execvp = lambda f, c: (print('EXEC', *c[2:], os.environ['SSBU_INSTALL_LOG']), sys.exit(0))\n"
                "i.step_check_pc = lambda: (print('STEP 2'), sys.exit(0))\n"
                "i.main(sys.argv[3:])" % (image, updated))
        e = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_")}
        r = subprocess.run([sys.executable, "-c", code, str(self.root), str(ROOT / "tools"), *args],
                           env={**e, **(env or {})}, capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout.splitlines()[-1]

    def test_started_directly(self):
        self.assertEqual(self.run_main("--yes", "--no-update"), "EXEC --yes --no-update 0")

    def test_only_when_there_is_something_to_ask(self):
        self.assertEqual(self.run_main("--yes", env={"SSBU_INSTALL_SH": "1"}), "STEP 2")
        self.assertEqual(self.run_main("--yes", image=False), "STEP 2")
        self.assertEqual(self.run_main("--yes", env={"SSBU_CONTAINER": "0"}), "STEP 2")
        for option in ("--host-packages", "--no-packages"):
            self.assertEqual(self.run_main(option), "STEP 2")

    def test_after_an_update(self):
        for image in (True, False):
            self.assertEqual(self.run_main("--yes", env={"SSBU_INSTALL_SH": "1"}, updated=True, image=image), "EXEC --yes --no-update 0")

    def test_the_launchers_old_script_is_replaced(self):
        own = self.root / "tools/linux/install.sh"
        own.write_text("#!/bin/sh\n# 0.6.2's: knows no container\n")
        self.run_main("--yes")
        self.assertEqual(own.read_text(), (ROOT / "OpenSmash.Avalonia/Layout/linux/install.sh").read_text())
        self.assertTrue(os.access(own, os.X_OK))
        self.assertFalse((self.root / "tools/linux/play.sh").exists())   # (not there: not made)


if __name__ == "__main__":
    unittest.main()
