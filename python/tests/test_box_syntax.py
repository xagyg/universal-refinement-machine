"""Box schemas with and without the '|' sidebars."""
from pathlib import Path

from zspec2py import load_spec
from zspec2py.checker import check_file

HERE = Path(__file__).parent

BARE = """
RESULT ::= tooLow | tooHigh | correct

+- Game --
secret:N
guesses:N
won:BOOL
---
1<=secret<=100
+-

+- InitGame
Game'
s?:N
---
1<=s?<=100
secret'=s?
guesses'=0
won'=FALSE
+-

+- Guess -
Delta Game
g?:N
r!:RESULT
---
won=FALSE
1<=g?<=100
secret'=secret
guesses'=guesses+1
(g?<secret and r!=tooLow and won'=FALSE) or
(g?>secret and r!=tooHigh and won'=FALSE) or
(g?=secret and r!=correct and won'=TRUE)
+-
"""


def summary(spec):
    return (spec.state.decls, spec.state.pred, spec.init.pred,
            [(o.name, o.decls, o.pred) for o in spec.operations])


def test_bare_boxes_match_barred_boxes():
    barred = load_spec((HERE.parent.parent / "examples" / "guess.z").read_text())
    bare = load_spec(BARE)
    assert summary(bare) == summary(barred)


def test_bare_spec_checks(tmp_path):
    (tmp_path / "g.z").write_text(BARE)
    assert check_file(tmp_path / "g.z", HERE / "impls" / "guess_good.py").ok


def test_mixed_styles_and_comments():
    spec = load_spec("""
[ITEM]
+-
| capacity : N1
---
capacity <= 5
+-

+-- Queue ---
| items : seq ITEM   -- a comment
|---
-- a comment line in the predicate part
#items <= capacity
+---
""")
    assert spec.constants[0][0] == "capacity"
    assert [n for n, _ in spec.schemas["Queue"].decls] == ["items"]


def test_double_hyphen_line_is_a_comment():
    spec = load_spec("""
+- S
x : N
--
y : N
---
x < y
--
+-
""")
    assert [n for n, _ in spec.schemas["S"].decls] == ["x", "y"]


def test_brace_style_matches_box_style(tmp_path):
    barred = load_spec((HERE.parent.parent / "examples" / "guess.z").read_text())
    braces = load_spec((HERE.parent.parent / "examples" / "guess_braces.z").read_text())
    assert summary(braces) == summary(barred)
    assert check_file(HERE.parent.parent / "examples" / "guess_braces.z",
                      HERE / "impls" / "guess_good.py").ok


def test_brace_style_with_set_braces_and_mixing():
    spec = load_spec("""
[NAME, DATE]
axdef {
  limit : N
  |
  limit = 3
}

+-- Book ---
| known : P NAME
| birthday : NAME -+> DATE
|---
| known = dom birthday
| #known <= limit
+---

schema Remind {
  Xi Book
  today? : DATE
  cards! : P NAME
  ---
  cards! = {n : known | birthday(n) = today?}
  cards! subseteq {m : NAME |
                   m in known}
}
""")
    r = spec.schemas["Remind"]
    assert {"cards!", "today?", "known'"} <= set(r.var_names)
    assert spec.constants[0][0] == "limit"
    assert "setcomp" in repr(r.pred)


def test_unclosed_brace_schema_is_an_error():
    import pytest
    from zspec2py.lexer import ZSyntaxError
    with pytest.raises(ZSyntaxError):
        load_spec("schema S {\n  x : N\n")


def test_closing_brace_anywhere_and_one_line_schemas():
    one_line = load_spec("""
RESULT ::= tooLow | tooHigh | correct
schema Game { secret : N; guesses : N; won : BOOL --- 1 <= secret <= 100 }
schema InitGame { Game'; s? : N | 1 <= s? <= 100
  secret' = s?; guesses' = 0; won' = FALSE }
schema Guess { Delta Game; g? : N; r! : RESULT
  ---
  won = FALSE; 1 <= g? <= 100; secret' = secret; guesses' = guesses + 1
  (g? < secret and r! = tooLow and won' = FALSE) or
  (g? > secret and r! = tooHigh and won' = FALSE) or
  (g? = secret and r! = correct and won' = TRUE) }
""")
    barred = load_spec((HERE.parent.parent / "examples" / "guess.z").read_text())
    assert summary(one_line) == summary(barred)


def test_set_braces_before_closing_brace():
    spec = load_spec("""
[NAME]
schema S { known : P NAME; seen : P NAME
  --- seen = {n : known | n in known} }
""")
    assert "setcomp" in repr(spec.schemas["S"].pred)


def test_text_after_closing_brace_is_an_error():
    import pytest
    from zspec2py.lexer import ZSyntaxError
    with pytest.raises(ZSyntaxError):
        load_spec("schema S { x : N } y")


def test_bar_divider_in_brace_schemas():
    spec = load_spec("""
[NAME]
schema Point { x : N; y : N | x <= y }
schema Multi {
  known : P NAME
  f : NAME -+> N
  |
  forall n : known | n in dom f @ f(n) > 0
  known = {n : NAME | n in dom f}
}
schema Q { s : P N | exists x : s | x > 1 @ x < 5 }
""")
    point = spec.schemas["Point"]
    assert [n for n, _ in point.decls] == ["x", "y"]
    assert point.pred == ("rel", "<=", ("name", "x"), ("name", "y"))
    multi = spec.schemas["Multi"]
    assert [n for n, _ in multi.decls] == ["known", "f"]
    assert multi.pred[1][0] == "quant" and multi.pred[2][3][0] == "setcomp"
    q = spec.schemas["Q"]
    assert [n for n, _ in q.decls] == ["s"] and q.pred[0] == "quant"


def test_bar_inside_declaration_brackets_is_not_a_divider():
    spec = load_spec("schema S { x : {n : N | n < 5} | x > 1 }")
    s = spec.schemas["S"]
    assert [n for n, _ in s.decls] == ["x"] and s.pred[0] == "rel"


def test_bar_divider_at_line_start():
    spec = load_spec("schema S {\n  x : N\n  | x > 1\n}")
    assert [n for n, _ in spec.schemas["S"].decls] == ["x"]
    assert spec.schemas["S"].pred[0] == "rel"


def test_where_is_not_a_divider():
    import pytest
    from zspec2py.lexer import ZSyntaxError
    with pytest.raises(ZSyntaxError):
        load_spec("schema S { x : N where x > 1 }")
