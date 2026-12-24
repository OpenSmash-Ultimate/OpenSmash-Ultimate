"""0.6.1's Linux hotfix: rollback netplay off on Linux unless SSBU_RB_LINUX=1 (0.6.0's first rollback crashed there),
the settings menu saying so, and the runtime's build kept going on compilers newer than CI's (Steam Deck, CachyOS)."""
import os
import re
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def read(*path):
    with open(os.path.join(ROOT, *path), encoding="utf-8") as f:
        return f.read()


class LinuxRollbackOff(unittest.TestCase):
    def test_switch(self):
        k = read("runtime", "kernel.c")
        allowed = k[k.index("int kernel_rb_auto_allowed(void) {"):k.index("int kernel_rb_switch(void) {")]
        self.assertRegex(allowed, r"#if defined\(_WIN32\)[^\n]*\s+return 1;", "Windows unchanged")
        self.assertIn('getenv("SSBU_RB_LINUX")', allowed)
        self.assertRegex(allowed, r"#if[^\n]*defined\(__APPLE__\)\s+return 1;", "macOS: by default too, since 0.6.4")
        switch = k[k.index("int kernel_rb_switch(void) {"):]
        switch = switch[:switch.index("\n}\n")]
        self.assertLess(switch.index('getenv("SSBU_RB")'), switch.index("kernel_rb_auto_allowed()"), "SSBU_RB=1 still turns it on")
        self.assertLess(switch.index("kernel_rb_auto_allowed()"), switch.index("kernel_rb_wanted || kernel_rb_online"))

    def test_menu(self):
        m = read("runtime", "gpu_menu.c")
        self.assertIn("if (kernel_rb_auto_allowed()) {", m)
        self.assertIn('r = add(R_NET_ROLLBACK, K_INFO, W_NONE, "Rollback netcode",', m, "Linux: shown off, not a choice")
        self.assertIn("int kernel_rb_auto_allowed(void) { return 1; }", read("tools", "dev", "lobbymenutest.c"))

    def test_mac_folder_first(self):
        """macOS: `open` starts the app in /, and the settings files are looked for once: the folder is set before the first is read."""
        core = read("runtime", "hle_rb_core.c")
        init = core[core.index("static void rb_init(void) {"):]
        self.assertLess(init.index("mac_folder();"), init.index("display_runahead() > 0"))
        self.assertLess(init.index("mac_folder();"), init.index("net_rollback_default()"))
        host = read("runtime", "host.c")
        start = host[host.index("static void mac_start("):]
        self.assertLess(start.index("mac_folder();"), start.index("rt_guest_window()"), "main's own start too")


class NewerCompilers(unittest.TestCase):
    def test_types(self):
        self.assertIn("static LONG64 ph_n[4];", read("runtime", "hle_rb_state.c"), "InterlockedAdd64's own type")

    def test_lenient_runtime_only(self):
        b = read("tools", "linux", "build_linux.py")
        lenient = re.search(r"RUNTIME_LENIENT = \[(.*?)\]", b, re.S).group(1)
        for w in ("incompatible-pointer-types", "int-conversion", "implicit-function-declaration"):
            self.assertIn('"-Wno-error=%s"' % w, lenient)
        self.assertIn("+ RUNTIME_LENIENT\n", b)
        self.assertNotIn("Wno-error", read("tools", "linux", "toolchain.py"), "the game's objects keep their command")

    def test_ci_strict(self):
        self.assertIn("python tools/linux/strict_c_check.py", read(".github", "workflows", "runtime-compile.yml"))
        s = read("tools", "linux", "strict_c_check.py")
        for w in ("incompatible-pointer-types", "int-conversion", "implicit-function-declaration"):
            self.assertIn('"-Werror=%s"' % w, s)


if __name__ == "__main__":
    unittest.main()
