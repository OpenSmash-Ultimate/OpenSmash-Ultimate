"""Rollback netplay on Linux: on by default since 0.6.4 (0.6.1 had it off: 0.6.0's first rollback crashed there), off with
SSBU_RB_LINUX=0 or a kernel without its own write watch, the settings menu saying so, and the runtime's build kept going on compilers newer than CI's (Steam Deck, CachyOS)."""
import os
import re
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def read(*path):
    with open(os.path.join(ROOT, *path), encoding="utf-8") as f:
        return f.read()


class LinuxRollback(unittest.TestCase):
    def test_switch(self):
        k = read("runtime", "kernel.c")
        allowed = k[k.index("int kernel_rb_auto_allowed(void) {"):k.index("int kernel_rb_switch(void) {")]
        self.assertRegex(allowed, r"#if defined\(_WIN32\)[^\n]*\s+return 1;", "Windows unchanged")
        linux = allowed[allowed.index("defined(__linux__)"):allowed.index("#else")]
        self.assertIn('getenv("SSBU_RB_LINUX")', linux)
        self.assertIn("if (l && *l) return *l != '0';", linux, "set: 0 off, anything else on")
        self.assertIn("return rt_ww_mode()[0] == 'k';", linux, "not set: on where the kernel lists the written pages")
        w = read("runtime", "linux", "win32.c")
        self.assertIn('return ww_mode == WW_SCAN ? "kernel (userfaultfd + PAGEMAP_SCAN)" : "page protection (fallback)";', w)
        self.assertRegex(allowed, r"#if[^\n]*defined\(__APPLE__\)\s+return 1;", "macOS: by default too, since 0.6.4")
        switch = k[k.index("int kernel_rb_switch(void) {"):]
        switch = switch[:switch.index("\n}\n")]
        self.assertLess(switch.index('getenv("SSBU_RB")'), switch.index("kernel_rb_auto_allowed()"), "SSBU_RB=1 still turns it on")
        self.assertLess(switch.index("kernel_rb_auto_allowed()"), switch.index("kernel_rb_wanted || kernel_rb_online"))

    def test_log(self):
        c = read("runtime", "hle_rb_core.c")
        self.assertIn('"[rb] rollback netplay off: the game\'s own netcode (%s)\\n"', c)
        self.assertNotIn("off on Linux for now", c)

    def test_unwatched_memory(self):
        """An area whose registration failed after the start is watched by nobody: no rollback online then, nor a HERE for it."""
        w = read("runtime", "linux", "win32.c")
        reg = w[w.index("static void ww_register(u64 base, u64 size) {\n"):]
        reg = reg[:reg.index("\n}\n")]
        self.assertEqual(reg.count("ww_lost = 1;"), 2, "no room for it, or the kernel refused it")
        self.assertIn("int rt_ww_whole(void) { return !ww_lost; }", w)
        c = read("runtime", "hle_rb_core.c")
        here = c[c.index("static void online_here(void) {"):]
        self.assertIn("|| !rt_ww_whole()) return;", here[:here.index("\n}\n")])
        setup = c[c.index("static int online_setup_try(u64 st) {"):]
        self.assertLess(setup.index("if (!rt_ww_whole()) {"), setup.index("online_take("))

    def test_menu(self):
        m = read("runtime", "gpu_menu.c")
        self.assertIn("if (kernel_rb_auto_allowed()) {", m)
        self.assertIn('r = add(R_NET_ROLLBACK, K_INFO, W_NONE, "Rollback netcode",', m, "Linux where it is off: shown so, not a choice")
        self.assertIn("int kernel_rb_auto_allowed(void) { return 1; }", read("tools", "dev", "lobbymenutest.c"))

    def test_kernel_in_the_desync_report(self):
        core = read("runtime", "hle_rb_core.c")
        dump = core[core.index("static void net_desync_dump(void) {"):]
        self.assertIn("uname(&un)", dump[:dump.index("\n}\n")])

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
        self.assertIn("+ RUNTIME_LENIENT + CONST_KEPT + MARKS\n", b)
        self.assertEqual(b.count("RUNTIME_LENIENT"), 2, "the runtime's flags alone")
        self.assertNotIn("Wno-error", read("tools", "linux", "toolchain.py"), "the game's objects keep their command")

    def test_ci_strict(self):
        self.assertIn("python tools/linux/strict_c_check.py", read(".github", "workflows", "runtime-compile.yml"))
        s = read("tools", "linux", "strict_c_check.py")
        for w in ("incompatible-pointer-types", "int-conversion", "implicit-function-declaration"):
            self.assertIn('"-Werror=%s"' % w, s)


if __name__ == "__main__":
    unittest.main()
