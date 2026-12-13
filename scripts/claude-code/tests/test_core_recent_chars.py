"""The conversation's part of the core has room of its own (Arden's #8595). The hook asked the store for WHOLE characters
and 60 exchanges; the store gave the conversation only what the fragments left, and on both stores the fragments alone
filled WHOLE, so part 5 was empty while parts past the fourth were thrown away. The hook now reserves the conversation's
part with --recent-chars, sized to what core_parts keeps whole, and asks again without it of a store too old to know it."""
import io
import os
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "testguard"))
import no_real_claude  # noqa: E402,F401  first: no test can start a real claude (Arden 1570199499278909491)
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import hook

CLEAN_ENV = {k: v for k, v in os.environ.items() if not k.startswith("PERSISTENCE_")}
CORE = "[#1 | Identity | i:1 c:1]\nwho\n\n## The conversation so far (the most recent of it)\n\n[#9 | Said]\nhello\n"


class CoreRecentChars(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.called, self.stored, self.code = [], [], 0
        patches = [mock.patch.object(hook, "STATE", Path(self.tmp.name)),
                   mock.patch.object(hook, "call_store", side_effect=self.fake_call_store),
                   mock.patch.object(hook, "store", side_effect=self.fake_store),
                   mock.patch.object(hook, "project", return_value="work"),
                   mock.patch.dict(os.environ, CLEAN_ENV, clear=True)]
        for p in patches:
            p.start()
            self.addCleanup(p.stop)

    def fake_call_store(self, *args, **kw):
        self.called.append(args)
        return (self.code, CORE if self.code == 0 else "", "")

    def fake_store(self, *args, **kw):
        self.stored.append(args)
        return CORE

    def start(self, part):
        out = io.StringIO()
        with redirect_stdout(out), mock.patch.object(hook, "record_speaker"), mock.patch.object(hook, "note_room_session"), \
                mock.patch.object(hook, "ensure_embedding_server"), mock.patch.object(hook, "ensure"):
            hook.session_start({"session_id": "s1", "source": "startup"}, part=part)
        return out.getvalue()

    def test_the_hook_reserves_the_conversations_part(self):
        self.start(part=2)
        args = list(self.called[0])
        self.assertEqual(args[args.index("--max-chars") + 1], str(hook.WHOLE))
        self.assertEqual(args[args.index("--recent-chars") + 1], str(hook.TALK))
        self.assertEqual(self.stored, [])  # asked once

    def test_the_reserve_is_what_core_parts_keeps_whole(self):
        # A conversation of exactly TALK characters is one part, uncut; one more and core_parts cuts it.
        head = "## The conversation so far (the most recent of it)\n\n"
        talk = head + "x" * (hook.TALK - len(head))
        self.assertEqual(hook.core_parts("[#1 | Identity]\nwho\n\n" + talk)[-1], talk)
        self.assertNotEqual(hook.core_parts("[#1 | Identity]\nwho\n\n" + talk + "x")[-1], talk + "x")
        self.assertLessEqual(hook.TALK, hook.CAP - 300)

    def test_a_store_that_does_not_know_the_option_is_asked_without_it(self):
        self.code = 1  # usage error: --recent-chars is not an option of any command
        out = self.start(part=1)
        self.assertIn("--recent-chars", self.called[0])
        self.assertEqual(len(self.stored), 1)
        self.assertNotIn("--recent-chars", self.stored[0])
        self.assertIn("who", out)


if __name__ == "__main__":
    unittest.main()
