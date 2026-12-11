"""What note_worked_in records, from real repositories in a temp folder (Arden, room msg 1580954783848599574):
a bare repository is named for its own folder, a session started in a repository records that repository, and the
name cache is one that never held the wrong names. Each test fails without its fix."""
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "testguard"))
import no_real_claude  # noqa: E402,F401  first: no test can start a real claude (Arden 1570199499278909491)
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import hook  # noqa: E402


class WorkedInNames(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name)
        self.state = root / "state"
        self.state.mkdir()
        self.bare = root / "srv" / "persistence.git"
        self.checkout = root / "work" / "Persistence"
        self.scratch = root / "work"
        subprocess.run(["git", "init", "-q", "--bare", str(self.bare)], check=True)
        subprocess.run(["git", "init", "-q", str(self.checkout)], check=True)
        p = mock.patch.object(hook, "STATE", self.state)
        p.start()
        self.addCleanup(p.stop)

    def worked(self, session):
        return json.loads((self.state / f"{session}.worked-in").read_text())

    def test_a_bare_repository_is_named_for_its_own_folder_not_its_parent(self):
        # /srv/persistence.git was recorded as 'srv'.
        self.assertEqual("persistence", hook.repo_of(self.bare / "hooks"))
        self.assertEqual("persistence", hook.repo_of(self.checkout / "README.md"))

    def test_a_session_started_in_a_repository_records_that_repository(self):
        # It skipped its own home, so a session in ~/work/Persistence added nothing for persistence.
        hook.note_worked_in({"session_id": "s", "cwd": str(self.checkout), "tool_input": {"command": "git status"}})
        self.assertIn("persistence", self.worked("s"))

    def test_a_session_in_a_folder_that_is_no_repository_records_only_the_repositories_it_reaches(self):
        hook.note_worked_in({"session_id": "s", "cwd": str(self.scratch),
                             "tool_input": {"file_path": str(self.checkout / "README.md")}})
        self.assertEqual(["persistence"], list(self.worked("s")))
        hook.note_worked_in({"session_id": "t", "cwd": str(self.scratch), "tool_input": {"command": "ls"}})
        self.assertFalse((self.state / "t.worked-in").exists())

    def test_the_old_cache_with_the_wrong_name_is_not_read(self):
        # repo-of.json on every account holds /srv/persistence.git as 'srv'; reading it would keep the wrong name.
        (self.state / "repo-of.json").write_text(json.dumps({str(self.bare): "srv"}))
        self.assertEqual("persistence", hook.repo_of(self.bare))


if __name__ == "__main__":
    unittest.main()
