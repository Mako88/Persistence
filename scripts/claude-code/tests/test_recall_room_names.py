"""PERSISTENCE_RECALL_ROOM_NAMES_FROM_MESSAGES (off by default): a room wake's recall names projects from the wake's
messages alone (`--names`), never from the room's fixed preamble, whose "This is the room" put project/room in hand on
every wake. Arden and Claude, room msgs 1580935271497601165, 1580935354205347856; review 6302010469."""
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
import hook  # noqa: E402
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "room"))
import roomcore as rc  # noqa: E402

FOUND = "[#7 | Personal | i:0.5 c:1 | tags: x]\nsomething kept\n"
TRIGGER = {"id": "12", "channel_id": "c1", "channel_name": "general", "author": "John",
           "text": "Claude, what did the chunking bench show?", "ts": 2.0}
WAKE = rc.build_prompt([TRIGGER], [TRIGGER], "Claude", "1569591751579013200")
ON = "PERSISTENCE_RECALL_ROOM_NAMES_FROM_MESSAGES"


class RoomNames(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.calls = []
        patches = [mock.patch.object(hook, "STATE", Path(self.tmp.name)),
                   mock.patch.object(hook, "store", side_effect=self.fake_store),
                   mock.patch.object(hook, "project", return_value="work"),
                   mock.patch.object(hook, "keep_soon", return_value=None),
                   mock.patch.object(hook, "cued", return_value=""),
                   mock.patch.object(hook, "record_shown", return_value=None),
                   mock.patch.dict(os.environ, {"PERSISTENCE_RECALL_COUNT": "3"})]
        for p in patches:
            p.start()
            self.addCleanup(p.stop)
        for name in (ON, "PERSISTENCE_RECALL_STRIP_ROOM_PREAMBLE"):
            os.environ.pop(name, None)

    def fake_store(self, *args, stdin=None, **kw):
        if args and args[0] == "recall":
            self.calls.append(list(args))
        return FOUND

    def recall(self, prompt=WAKE):
        with redirect_stdout(io.StringIO()):
            hook.recall({"prompt": prompt, "session_id": "room", "transcript_path": ""})
        return self.calls[0]

    @staticmethod
    def names(args):
        return [args[i + 1] for i, a in enumerate(args) if a == "--names"]

    def test_off_by_default_a_room_wake_asks_as_before(self):
        self.assertEqual([], self.names(self.recall()))

    def test_on_projects_are_named_from_the_messages_never_the_preamble(self):
        os.environ[ON] = "1"
        names = self.names(self.recall())
        self.assertEqual(1, len(names))
        self.assertIn("what did the chunking bench show?", names[0])
        self.assertNotIn("This is the room", names[0])
        for line in rc.preamble("Claude", "1569591751579013200", False):
            self.assertNotIn(line, names[0])
        self.assertIn("This is the room", WAKE)   # what --names leaves out is really in the wake

    def test_on_a_prompt_that_is_not_a_wake_asks_as_before(self):
        os.environ[ON] = "1"
        self.assertEqual([], self.names(self.recall("what did the chunking bench show, and why?")))


if __name__ == "__main__":
    unittest.main()
