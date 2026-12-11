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
    # these bugs only show for large inputs (thousands, billions) or for 1.00
    ("numbers_to_words.z", "numbers_good.py", True, None),
    ("numbers_to_words.z", "numbers_no_and.py", False, "postcondition"),
    ("numbers_to_words.z", "numbers_one_dollars.py", False, "postcondition"),
    ("numbers_to_words.z", "numbers_no_billion.py", False, "postcondition"),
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


def test_failure_shows_expected_value():
    # for a false 'x! = e' the report says what e evaluated to and what x! was
    rep = check_file(EX / "bounded_queue.z", HERE / "impls" / "queue_lifo.py", runs=30, steps=20)
    failed = rep.failures[0]["failed"]
    line = next(l for l in failed if l.startswith("expected x! = "))
    assert ", but it is " in line and "'" not in line, line    # Z notation: no Python quotes


def test_expected_value_in_z_notation():
    from zspec2py.checker import zshow
    from zspec2py.evaluator import Seq
    assert zshow(Seq(["ZERO", "DOLLARS"])) == "<ZERO, DOLLARS>"
    assert zshow(frozenset({("a", 1)})) == "{a |-> 1}"
    assert zshow(True) == "TRUE"
