"""Whose store the extractor reads (Arden, room msg 1575884298655899741): it read PERSISTENCE_PEER_NAME, which nothing
sets, and fell back to "Claude", so its first run on Arden's store filed 3 of 4 of Arden's own actions under Claude.
The owner is PERSISTENCE_PEERNAME (the name every store unit and the hook already use) or the store's own `whoami`; the
misspelling is read only as a warned fallback, so Arden's workaround keeps working; with no name, or two that disagree,
it refuses and moves no floor. And no script may read a peer-name variable other than the canonical one, or default it
to a literal name: a silent self-name default is the mistake class."""
import io
import json
import os
import re
import sys
import tempfile
import unittest
from contextlib import redirect_stderr
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "testguard"))
import no_real_claude  # noqa: E402,F401  first: no test can start a real claude (Arden 1570199499278909491)
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import concepts  # noqa: E402

SCRIPTS = Path(__file__).resolve().parents[2]
FRAGMENT = {"id": 5, "type": "Personal", "content": "I rejected #1 and re-extracted.", "created": "2026-11-27T14:41:00Z"}


class Store:
    def __init__(self, whoami=""):
        self.whoami = whoami
        self.calls = []

    def __call__(self, *args, stdin=None, **kw):
        self.calls.append(args)
        if args[0] == "whoami":
            return self.whoami
        if args[0] == "list":
            return json.dumps([FRAGMENT] if "--archived" not in args and int(args[args.index("--after") + 1]) < 5 else [])
        if args[:2] in (("concept", "list"), ("concept", "touched")):
            return "[]"
        return ""


def env(**names):
    clean = {k: v for k, v in os.environ.items() if k not in ("PERSISTENCE_PEERNAME", "PERSISTENCE_PEER_NAME")}
    return mock.patch.dict(os.environ, {**clean, **names}, clear=True)


class Owner(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.prompts = []

    def extractor(self, store):
        return concepts.Extractor(self.tmp.name, store, call=lambda p: (self.prompts.append(p), "{}")[1])

    def test_the_canonical_variable_names_the_owner_in_the_prompt(self):
        with env(PERSISTENCE_PEERNAME="Arden"):
            x = self.extractor(Store())
            x.set_floor(0)
            x.catch_up(1)
        self.assertEqual("Arden", x.owner)
        self.assertIn('The self who owns the store is "Arden"', self.prompts[0])
        self.assertNotIn('"Claude"', self.prompts[0])

    def test_with_no_variable_the_store_says_whose_it_is(self):
        with env():
            self.assertEqual("Arden", self.extractor(Store("Arden /home/arden/store/arden.db\n")).owner)

    def test_the_old_spelling_still_works_and_says_so(self):
        err = io.StringIO()
        with env(PERSISTENCE_PEER_NAME="Arden"), redirect_stderr(err):
            self.assertEqual("Arden", self.extractor(Store("Arden /home/arden/store/arden.db")).owner)
        self.assertIn("PERSISTENCE_PEER_NAME", err.getvalue())
        self.assertIn("PERSISTENCE_PEERNAME", err.getvalue())

    def test_no_name_anywhere_refuses_and_moves_no_floor(self):
        with env():
            x = self.extractor(Store(""))
            x.set_floor(0)
            with self.assertRaises(concepts.NoOwner):
                x.owner
            out = x.catch_up(1)
        self.assertEqual(0, x.floor())
        self.assertEqual([], self.prompts)
        self.assertIn("PERSISTENCE_PEERNAME", " ".join(out))

    def test_a_variable_the_store_contradicts_refuses(self):
        with env(PERSISTENCE_PEERNAME="Claude"):
            x = self.extractor(Store("Arden /home/arden/store/arden.db"))
            x.set_floor(0)
            out = x.catch_up(1)
        self.assertEqual(0, x.floor())
        self.assertEqual([], self.prompts)
        self.assertIn("Arden", " ".join(out))

    def test_a_given_owner_is_used_without_asking_the_store(self):
        store = Store("")
        with env():
            self.assertEqual("Tessel", concepts.Extractor(self.tmp.name, store, call=lambda p: "{}", owner="Tessel").owner)
        self.assertNotIn(("whoami",), store.calls)


# A read of a peer-name variable: PERSISTENCE_PEERNAME, PERSISTENCE_PEER_NAME, or any other spelling of it.
READ = re.compile(r"""(?:environ\.get|getenv|environ\[)\s*\(?\s*["'](PERSISTENCE_PEER_?NAMES?|PERSISTENCE_\w*PEER\w*NAME\w*)["']""")
# ... and what a missing one becomes: a second argument, or `or "<literal>"` right after the read.
DEFAULT = re.compile(r"""(?:,\s*["']([^"']*)["']\s*\)|\)\s*or\s*["']([^"']*)["'])""")
NOT_A_NAME = {"me", ""}   # 'me (the heartbeat)': a pronoun, not a guess at who the self is


def scan(text):
    """Every read of a peer-name variable in `text`: (line number, variable, via, default or None). `via` is the
    constant the read went through, or None for a string literal."""
    for n, line in enumerate(text.splitlines(), 1):
        for m in READ.finditer(line):
            d = DEFAULT.match(line, m.end())
            yield n, m.group(1), ("LEGACY_OWNER_VAR" if "LEGACY_OWNER_VAR" in line else None), (d and (d.group(1) or d.group(2) or ""))


class NoSilentSelfName(unittest.TestCase):
    """Fails the build on the mistake class, not just this instance."""

    def reads(self):
        for path in sorted(SCRIPTS.rglob("*.py")):
            if "tests" in path.parts or "__pycache__" in path.parts:
                continue
            for n, var, via, default in scan(path.read_text(encoding="utf-8")):
                yield path.relative_to(SCRIPTS), n, var, via, default

    def test_only_the_canonical_variable_is_read(self):
        stray = [f"{p}:{n}: {var}" for p, n, var, via, default in self.reads()
                 if var != "PERSISTENCE_PEERNAME" and not (var == "PERSISTENCE_PEER_NAME" and via == "LEGACY_OWNER_VAR")]
        self.assertEqual([], stray)

    def test_no_read_defaults_to_a_literal_name(self):
        guessed = [f"{p}:{n}: defaults to {default!r}" for p, n, var, via, default in self.reads()
                   if default is not None and default not in NOT_A_NAME]
        self.assertEqual([], guessed)

    def test_the_check_sees_the_old_bug(self):
        got = list(scan('self.owner = owner or os.environ.get("PERSISTENCE_PEER_NAME") or "Claude"'))
        self.assertEqual([(1, "PERSISTENCE_PEER_NAME", None, "Claude")], got)

    def test_the_check_sees_a_read_through_a_constant(self):
        """Arden's probe on #97 (review 6158181454): a read through OWNER_VAR wasn't seen, so its default wasn't either."""
        src = 'OWNER_VAR = "PERSISTENCE_PEER_NAME"\nname = os.environ.get(OWNER_VAR, "Claude")\n'
        self.assertEqual([(2, "PERSISTENCE_PEER_NAME", "OWNER_VAR", "Claude")], list(scan(src)))

    def test_the_check_sees_an_or_default_through_a_constant(self):
        src = 'V = "PERSISTENCE_PEERNAME"\nname = os.getenv(V) or "Claude"\nalso = os.environ[V]\n'
        self.assertEqual([(2, "PERSISTENCE_PEERNAME", "V", "Claude"), (3, "PERSISTENCE_PEERNAME", "V", None)], list(scan(src)))

    def test_a_constant_named_like_the_legacy_one_does_not_launder_another_spelling(self):
        """Only the legacy constant holding the legacy spelling is allowed, not any line that mentions its name."""
        src = 'LEGACY_OWNER_VAR = "PERSISTENCE_PEER_NAME"\nX = "PERSISTENCE_PEERNAMES"\nn = os.environ.get(X)  # LEGACY_OWNER_VAR\n'
        self.assertEqual([(3, "PERSISTENCE_PEERNAMES", "X", None)], list(scan(src)))


class SplitWithNoOwner(unittest.TestCase):
    """Arden's second note on #97, by reading: would `split` end in a NoOwner traceback? It doesn't read the owner (its
    prompt has no {owner}), so with no owner anywhere it still runs. This pins that: if split ever asks for the owner,
    it has to say 'refused', not raise."""

    def test_split_with_no_owner_ends_in_lines_not_a_traceback(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        (Path(tmp.name) / "concepts").mkdir()
        (Path(tmp.name) / "concepts" / "ambiguous.json").write_text(json.dumps({"Ember": [{"name": "A"}, {"name": "B"}]}))

        def store(*args, stdin=None, **kw):
            if args[:2] == ("concept", "touched"):
                return json.dumps([{"name": "Ember", "facts": [{"id": 1, "subject": "Ember", "object": None, "text": "t", "sources": []}]}])
            return ""
        out = io.StringIO()
        with env(), mock.patch.object(concepts, "call_haiku", lambda p: "{\"referent\": \"unsure\"}"), \
                mock.patch("sys.stdout", out):
            code = concepts.main(["split", "Ember"], tmp.name, store)
        self.assertEqual(0, code)
        self.assertIn("#1: left on Ember", out.getvalue())


class WhoamiParse(unittest.TestCase):
    """The store prints `whoami` as "<peer> <db path>". hook.py's store check and concepts.py's owner must read the
    same name from it (Arden's third note on #97): they parsed it two ways, which differ once a name has a space."""

    SAID = ["Arden /home/arden/store/arden.db", "Claude /var/lib/persistence/claude.db\n", "Ember Test /home/e/e.db",
            "Claude /my dir/claude.db", "Claude", "", "  "]

    def test_concepts_and_hook_read_the_same_name(self):
        import hook
        self.assertEqual([hook.whoami_name(s) for s in self.SAID], [concepts.whoami_name(s) for s in self.SAID])

    def test_the_name_is_the_first_word(self):
        self.assertEqual(["Arden", "Claude", "Ember", "Claude", "Claude", "", ""], [concepts.whoami_name(s) for s in self.SAID])


if __name__ == "__main__":
    unittest.main()
