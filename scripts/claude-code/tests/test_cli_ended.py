"""`pstore` (hook.py cli) passes the sessions the harness saw end, as the core call does. Without them, a session that
ended within the store's 3-hour window still counted as running, so `pstore note` in a session with no note of its own
skipped that session's note and printed an older one than the core had loaded (Arden #1155, 2026-11-10; seen again
2026-12-06: a 12-03 note from the CLI against the core's 12-06 05:28Z one)."""
import sys
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "testguard"))
import no_real_claude  # noqa: E402,F401  first: no test can start a real claude (Arden 1570199499278909491)
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import hook  # noqa: E402

ENDED = {"8d6489d3-a8e5-4fb7-a983-ee7cf9a8dabc": "2026-12-06T05:28:37+00:00"}
WANT = ["--ended", "8d6489d3-a8e5-4fb7-a983-ee7cf9a8dabc|2026-12-06T05:28:37+00:00"]


class CliEnded(unittest.TestCase):
    def setUp(self):
        p = mock.patch.object(hook, "ended", return_value=ENDED)
        p.start()
        self.addCleanup(p.stop)

    def local(self, *args):
        with mock.patch.object(hook, "remote", return_value=None), \
                mock.patch.object(hook.subprocess, "run", return_value=mock.Mock(returncode=0)) as run:
            hook.cli(list(args))
        return run.call_args.args[0][1:]

    def test_the_local_cli_passes_the_ended_sessions(self):
        self.assertEqual(self.local("note"), ["note", *WANT])

    def test_the_remote_cli_passes_the_ended_sessions(self):
        with mock.patch.object(hook, "remote", return_value={"host": "home", "port": 8095}), \
                mock.patch.object(hook, "served_remote", return_value=(0, "", "")) as served:
            hook.cli(["note"])
        call = served.call_args.args[1]
        at = call.index("--ended")
        self.assertEqual(call[at:at + 2], WANT)

    def test_a_written_note_keeps_its_text_and_gets_the_sessions_after_it(self):
        self.assertEqual(self.local("note", "where", "I", "am"), ["note", "where", "I", "am", *WANT])

    def test_an_ended_the_caller_gave_is_not_added_to(self):
        self.assertEqual(self.local("note", "--ended", "x|2026-12-06T00:00:00Z"), ["note", "--ended", "x|2026-12-06T00:00:00Z"])


if __name__ == "__main__":
    unittest.main()
