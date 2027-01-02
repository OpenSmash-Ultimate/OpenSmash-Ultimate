"""The preparation makes the files of the card the game draws with, and of no other in the PC (tools/shaders/card.py): asked of the
game's own program (runtime/gpu_vk_card.c), kept, and guessed from the adapters only where no program can say it."""
from pathlib import Path
import json
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import shader_aot as S  # noqa: E402
from shaders import card as C  # noqa: E402

EXACT = not sys.platform.startswith("linux")   # (the guess for AMD's cards: Mesa's RADV reads the plain translation)
AMD, NVIDIA, INTEL = ("1002:7550", "32.0.21013.1000"), ("10de:2684", "32.0.16.2140"), ("8086:4680", "31.0.101.5186")


def says(card, **more):
    vendor, device = card[0].split(":")
    return {"vendor": vendor, "device": device, "driver": "0x1", "exact_f16": int(vendor == "1002"), "vertex_input": int(vendor == "10de"), "cards": 2, "name": "x", **more}


class DrawingCard(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.root = self.dir.name
        self.cache = os.path.join(self.root, "dump", "shadercache")
        os.makedirs(self.cache)
        os.makedirs(os.path.join(self.root, "config"))
        env = mock.patch.dict(os.environ)
        env.start()
        self.addCleanup(env.stop)
        for name in ("SSBU_GPU", "SSBU_DISPLAY", "SSBU_EXACT_F16", "SSBU_VK_VERTEX_INPUT"):
            os.environ.pop(name, None)

    def program(self, text=b"... --drawing-card ..."):
        exe = C.program(self.root)
        os.makedirs(os.path.dirname(exe), exist_ok=True)
        Path(exe).write_bytes(text)

    def drawing(self, adapters, said=None, again=False):
        with mock.patch.object(C, "ask", return_value=said) as asked:
            found = C.drawing(self.root, self.cache, adapters, again)
        self.asked = asked.call_count
        return found and tuple(found[:2])

    def test_the_only_card_is_asked_about_too(self):
        """Which translation it reads is the game's to say: a driver can lack what the card's kind has."""
        self.program()
        with mock.patch.object(C, "ask", return_value=says(NVIDIA, vertex_input=0)):
            self.assertEqual(C.drawing(self.root, self.cache, [NVIDIA]), C.Card(*NVIDIA, False, False))
        self.assertIsNone(self.drawing([]))

    def test_the_game_says_which(self):
        self.program()
        self.assertEqual(self.drawing([AMD, NVIDIA], says(AMD)), AMD)   # (against the guess)
        self.assertEqual(self.asked, 1)
        self.assertEqual(self.drawing([AMD, NVIDIA], says(NVIDIA)), AMD)   # (kept)
        self.assertEqual(self.asked, 0)

    def test_asked_again_when_something_it_depends_on_is_another(self):
        self.program()
        self.drawing([AMD, NVIDIA], says(AMD))
        Path(self.root, "config", "display.ini").write_text("[display]\ngpu = GeForce ; mine\n", encoding="utf-8")
        self.assertEqual(self.drawing([AMD, NVIDIA], says(NVIDIA)), NVIDIA)
        self.assertEqual(self.drawing([AMD, (NVIDIA[0], "33")], says(NVIDIA)), (NVIDIA[0], "33"))
        self.assertEqual(self.asked, 1)
        self.program(b"another program, --drawing-card")
        self.drawing([AMD, (NVIDIA[0], "33")], says(NVIDIA))
        self.assertEqual(self.asked, 1)

    def test_a_program_that_does_not_know_the_question_is_never_started(self):
        self.program(b"an older one")
        self.assertEqual(self.drawing([AMD, INTEL], says(INTEL)), AMD)
        self.assertEqual(self.asked, 0)

    def test_the_guess(self):
        self.assertEqual(self.drawing([AMD, NVIDIA]), NVIDIA)   # (an AMD processor's graphics beside an NVIDIA card)
        self.assertEqual(self.drawing([AMD, INTEL]), AMD)       # (an AMD card beside an Intel processor's graphics)
        self.assertEqual(self.drawing([("1414:008c", "1")]), ("1414:008c", "1"))
        self.assertEqual(C.of(AMD), C.Card(*AMD, EXACT, False))
        self.assertEqual(C.of(NVIDIA), C.Card(*NVIDIA, False, True))
        self.assertFalse(C.of((NVIDIA[0], "31.0.15.5222")).vertices)   # (552.22)
        self.assertTrue(C.of((NVIDIA[0], "580.196.11")).vertices)      # (Linux)
        self.assertFalse(C.of((NVIDIA[0], "550.163.01")).vertices)
        self.assertFalse(C.of((NVIDIA[0], "?")).vertices)
        self.assertFalse(C.of((NVIDIA[0], "23456789.1700000000")).vertices)   # (Mesa's for an NVIDIA card: a file's size and date)
        with mock.patch.object(sys, "platform", "linux"):
            self.assertFalse(C.of(AMD).exact)
        with mock.patch.object(sys, "platform", "win32"):
            self.assertTrue(C.of(AMD).exact)
        os.environ.update(SSBU_EXACT_F16="0", SSBU_VK_VERTEX_INPUT="1")
        self.assertEqual(C.of(AMD), C.Card(*AMD, False, True))

    def test_no_answer_is_not_waited_for_at_every_question(self):
        self.program()
        self.assertEqual(self.drawing([AMD, INTEL], None), AMD)
        self.drawing([AMD, INTEL], says(INTEL))
        self.assertEqual(self.asked, 0)
        self.assertEqual(self.drawing([AMD, INTEL], says(INTEL), again=True), INTEL)   # (a preparation asks once more)

    def test_the_cards_cannot_be_asked_for_a_moment(self):
        self.program()
        self.drawing([AMD, NVIDIA], says(NVIDIA, vertex_input=0))
        self.assertEqual(C.last(self.cache, NVIDIA), C.Card(*NVIDIA, False, False))   # (as the game last spoke of it)
        self.assertEqual(C.last(self.cache, AMD), C.of(AMD))

    def test_display_ini(self):
        ini = Path(self.root, "config", "display.ini")
        for text, value in (("gpu = auto   ; the fastest\n", "auto"), ("  GPU=Radeon RX 7900 # x\n", "Radeon RX 7900"), ("gpu_x = 1\n", "auto"), ("gpu =\n", "auto")):
            ini.write_text(text, encoding="utf-8")
            self.assertEqual(C.chosen(self.root), value)
        os.environ["SSBU_GPU"] = "Arc"
        self.assertEqual(C.chosen(self.root), "Arc")

    def test_what_a_program_prints(self):
        def run(out, code=0):
            with mock.patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], code, out.encode())):
                return C.ask(self.root, "x")
        self.assertEqual(run("[display] a line\n" + json.dumps(says(AMD)) + "\n")["vendor"], "1002")
        self.assertEqual(run('{"none": "no loader"}\n', 3), {"none": "no loader"})
        for bad in ("", "usage: ssbu\n", "[]\n", '{"vendor": "x", "device": "1"}\n'):
            self.assertIsNone(run(bad))


class WhatIsMadeForIt(unittest.TestCase):
    def setUp(self):
        for p in (mock.patch.dict(os.environ), mock.patch.object(S, "MADE_FOR", None), mock.patch("builtins.print")):
            p.start()
            self.addCleanup(p.stop)
        os.environ.pop("SSBU_EXACT_F16", None)
        os.environ.pop("SSBU_VK_VERTEX_INPUT", None)

    def test_the_translation_is_the_drawing_cards(self):
        with tempfile.TemporaryDirectory() as cache:
            for card, exact, vertices in ((AMD, EXACT, False), (NVIDIA, False, True), (INTEL, False, False)):
                self.assertEqual(S.state_parts(str(ROOT), cache, [card])["files"][2:], [exact, vertices])
        S.make_for([C.Card(*NVIDIA, False, True)])
        self.assertEqual((os.environ["SSBU_EXACT_F16"], os.environ["SSBU_VK_VERTEX_INPUT"]), ("0", "1"))
        S.make_for([C.Card(*AMD, True, False)])
        self.assertEqual((os.environ["SSBU_EXACT_F16"], os.environ["SSBU_VK_VERTEX_INPUT"]), ("1", "0"))

    def test_a_run_keeps_its_card_and_sees_a_new_driver(self):
        S.make_for([C.Card(*NVIDIA, False, True)])
        with mock.patch.object(S.R, "cards", return_value=[AMD, (NVIDIA[0], "33")]):
            self.assertEqual(S.cards_now("nowhere"), [C.Card(NVIDIA[0], "33", False, True)])
        with mock.patch.object(S.R, "cards", return_value=[]):
            self.assertEqual(S.cards_now("nowhere"), [C.Card(*NVIDIA, False, True)])

    def test_another_chip_in_the_pc_changes_nothing(self):
        """An AMD processor's graphics turned on beside an NVIDIA card, and its driver updated: what is prepared stays prepared."""
        with tempfile.TemporaryDirectory() as cache:
            def key(*adapters):
                with mock.patch.object(S.R, "cards", return_value=list(adapters)):
                    return S.R.key_of(S.state_parts(str(ROOT), cache))
            with mock.patch.object(C, "drawing", side_effect=lambda root, cache, adapters, again=False: C.of(next(a for a in adapters if a[0] == NVIDIA[0]))):
                alone = key(NVIDIA)
                self.assertEqual(key(AMD, NVIDIA), alone)
                self.assertEqual(key((AMD[0], "33"), NVIDIA), alone)
                self.assertNotEqual(key((NVIDIA[0], "33.0.16.2199")), alone)

    def test_the_names_of_every_translation(self):
        header = (ROOT / "runtime" / "gpu_shader_cache.h").read_text(encoding="utf-8")
        self.assertEqual(S.translations(header), {0, 50, 20, 70})

    def test_the_program_built_here_says_it(self):
        exe = next((p for p in (ROOT / "build" / "ssbu.exe", ROOT / "build" / "ssbu") if p.exists()), None)
        if exe is None or not C.can_say(exe):
            self.skipTest("no engine built with --drawing-card here")
        said = C.ask(str(ROOT), str(exe))
        self.assertIsNotNone(said)


if __name__ == "__main__":
    unittest.main()
