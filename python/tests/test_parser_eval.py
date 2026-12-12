from zspec2py import load_spec
from zspec2py.evaluator import Env, Seq, holds
from zspec2py.parser import Parser
from zspec2py.lexer import tokenize

SPEC = """
[P_]
COLOR ::= red | green
"""


def pred(text, **b):
    spec = load_spec(SPEC)
    p = Parser(tokenize(text)).predicate_block()
    return holds(p, Env(spec, b, {"P_": ["a", "b", "c"]}))


def f(d):
    return frozenset(d.items())


def test_sets_and_relations():
    assert pred("{1, 2} union {3} = 1 .. 3")
    assert pred("#({1, 2, 3} \\ {2}) = 2")
    assert pred("dom f = {1, 2} and ran f = {red}", f=f({1: "red", 2: "red"}))
    assert pred("f ++ {2 |-> green} = {1 |-> red, 2 |-> green}", f=f({1: "red", 2: "red"}))
    assert pred("{1} <-| f = {2 |-> red}", f=f({1: "red", 2: "red"}))
    assert pred("f(| {1} |) = {red}", f=f({1: "red", 2: "red"}))
    assert pred("f~ = {red |-> 1}", f=f({1: "red"}))
    assert pred("f in N -+> COLOR and not (f in N >+> COLOR) and not (f in N --> COLOR)", f=f({1: "red", 2: "red"}))


def test_quantifiers_and_comprehension():
    assert pred("forall x : P_ @ x in s", s=frozenset("abc"))
    assert pred("exists x : s | x /= a @ x = b", s=frozenset("ab"), a="a", b="b")
    assert pred("exists1 x : 1 .. 5 @ x * x = 9")
    assert pred("{x : 1 .. 6 | x mod 2 = 0 @ x * 10} = {20, 40, 60}")
    assert pred("forall x : 1 .. 3\n@ x < 4")


def test_sequences():
    s = Seq(["a", "b"])
    assert pred("s ^ <c> = <a, b, c> and head s = a and tail s = <b>",
                s=s, a="a", b="b", c="c")
    assert pred("#s = 2 and s(2) = b and dom s = {1, 2} and s in seq P_", s=s, b="b")
    assert pred("s in iseq P_ and not (<a, a> in iseq P_)", s=s, a="a")


def test_multiline_and_undefined():
    assert pred("x = 1\ny = 2", x=1, y=2)
    assert pred("x = 1 and\n  y = 2", x=1, y=2)
    assert not pred("f(3) = red", f=f({1: "red"}))  # outside the domain: false
    assert pred("(if x > 0 then x else -x) = 3", x=-3)


def test_birthday_book_structure():
    from pathlib import Path
    spec = load_spec((Path(__file__).parent.parent.parent / "examples" / "birthday_book.z").read_text())
    assert spec.state.name == "BirthdayBook"
    assert spec.init.name == "InitBirthdayBook"
    assert [o.name for o in spec.operations] == ["RAddBirthday", "RFindBirthday", "RRemind"]
    add = spec.schemas["RAddBirthday"]
    assert set(add.var_names) >= {"known", "birthday'", "name?", "date?", "result!"}


def test_bang_equals_is_not_not_equals():
    import pytest
    from zspec2py.lexer import ZSyntaxError
    with pytest.raises(ZSyntaxError, match="/="):
        load_spec("schema S { x : N; y : N | x != y }")
    with pytest.raises(ZSyntaxError, match="/="):
        load_spec("schema S { x : N; y : N | x!=y }")
    spec = load_spec("schema S { r! : N | r!=1 }")
    assert spec.schemas["S"].pred == ("rel", "=", ("name", "r!"), ("num", 1))
    assert pred("x /= 2", x=1)


def test_sequence_literal_at_line_end_ends_the_line():
    """A '>' that closes <x?> ends the conjunct; only a greater-than '>' continues."""
    from zspec2py.unparse import conjuncts, unparse
    spec = load_spec("""[ITEM]
+-- Bag ---
| items : seq ITEM
| n : N
+--
+-- Add ---
| Delta Bag
| x? : ITEM
|---
| items' = items ^ <x?>
| n' = n + 1
| n >
|   0
| items' = <x?,
|   x?> ^ items
+--
""")
    got = [unparse(c) for c in conjuncts(spec.schemas["Add"].pred)]
    assert got[-4:] == ["items' = (items ^ <x?>)", "n' = (n + 1)", "n > 0",
                        "items' = (<x?, x?> ^ items)"]
