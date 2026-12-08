from pathlib import Path

import pytest

from zspec2py.checker import check_file

HERE = Path(__file__).parent
EX = HERE.parent.parent / "examples"


@pytest.mark.parametrize("spec,impl,ok,kind", [
    ("birthday_book.z", "birthday_good.py", True, None),
    ("birthday_book.z", "birthday_bad.py", False, "postcondition"),
    ("birthday_book.z", "birthday_invented_date.py", False, "type"),
    ("birthday_book.z", "birthday_omits_found_date.py", False, "postcondition"),
    ("guess.z", "guess_good.py", True, None),
    ("guess.z", "guess_string_bool.py", False, "type"),
    ("guess.z", "guess_never_wins.py", False, "postcondition"),
    ("bounded_queue.z", "queue_good.py", True, None),
    ("bounded_queue.z", "queue_lifo.py", False, "postcondition"),
    ("bounded_queue.z", "queue_strict.py", False, "refusal"),
])
def test_examples(spec, impl, ok, kind):
    rep = check_file(EX / spec, HERE / "impls" / impl, runs=30, steps=20)
    assert rep.ok == ok, rep.summary()
    if kind:
        assert rep.failures[0]["kind"] == kind


def test_missing_method(tmp_path):
    p = tmp_path / "m.py"
    p.write_text("class BirthdayBook:\n    def abstract_state(self): return {}\n")
    rep = check_file(EX / "birthday_book.z", p)
    assert not rep.ok and rep.failures[0]["kind"] == "interface"


def test_type_failure_explains_given_sets():
    rep = check_file(EX / "birthday_book.z", HERE / "impls" / "birthday_invented_date.py")
    f = rep.failures[0]
    assert "'date'" in f["message"] and "DATE" in f["message"]
    assert any("given set" in line for line in f["failed"])


def test_declared_bool_free_type(tmp_path):
    spec = (EX / "guess.z").read_text().replace(
        "RESULT ::=", "BOOL ::= TRUE | FALSE\n\nRESULT ::=")
    (tmp_path / "g.z").write_text(spec)
    assert check_file(tmp_path / "g.z", HERE / "impls" / "guess_good.py").ok
    rep = check_file(tmp_path / "g.z", HERE / "impls" / "guess_string_bool.py")
    assert not rep.ok and any("True" in x for x in rep.failures[0]["failed"])
