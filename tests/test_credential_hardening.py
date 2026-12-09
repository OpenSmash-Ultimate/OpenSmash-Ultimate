"""Regression tests for Discord token file permissions and official-lobby-only token posting."""
import os
import stat
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, "tools", "weblauncher"))

import discord_account as da  # noqa: E402
import server_region  # noqa: E402


class CredentialHardeningTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="cred_sec_")
        os.makedirs(os.path.join(self.tmp, "config"), exist_ok=True)
        with open(os.path.join(self.tmp, "netplay_id.txt"), "w", encoding="utf-8") as f:
            f.write("0123456789abcdef fedcba9876543210\n")

    @unittest.skipIf(os.name == "nt", "Unix permissions only")
    def test_token_file_saved_with_0600_mode(self):
        da.save(self.tmp, {"access_token": "secret-token", "refresh_token": "r", "expires_at": 9999999999})
        mode = stat.S_IMODE(os.stat(da.token_path(self.tmp)).st_mode)
        self.assertEqual(mode, 0o600)

    def test_official_only_never_posts_token_to_custom_lobby(self):
        official = server_region.official_lobbies(self.tmp)
        self.assertTrue(official)
        sent = []

        def fake_send(url, body):
            sent.append(url)
            return 200, {"ok": True}

        da.set_shown(
            self.tmp,
            {"access_token": "secret-discord-token"},
            True,
            [official[0], "evil.custom.example:39420"],
            send=fake_send,
            official_only=True,
        )
        self.assertEqual(sent, [f"http://{official[0]}/gsp/link"])


if __name__ == "__main__":
    unittest.main()
