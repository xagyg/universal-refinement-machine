"""Object-Z dialect: class parsing and the class model, objects and the heap-based
checker, and the operators ||, ||! and ;;."""
from pathlib import Path

import pytest

from zspec2py import load_spec
from zspec2py.checker import check_file
from zspec2py.lexer import ZSyntaxError
from zspec2py.spec import load_spec_file

HERE = Path(__file__).parent
EX = HERE.parent.parent / "examples"


def oz(text):
    return load_spec(text, "objectz")


# -- the regression gate: one class with no references is plain Z ------------------

def test_queue_class_matches_bounded_queue():
    z = load_spec_file(EX / "bounded_queue.z")
    o = load_spec_file(EX / "queue.oz")
    assert o.dialect == "objectz" and o.system == "Queue"
    assert o.state.name == z.state.name == "Queue"
    assert o.state.decls == z.state.decls
    assert o.state.pred == z.state.pred
    assert o.given == z.given
    assert o.constants == z.constants
    assert [op.name for op in o.operations] == [op.name for op in z.operations]
    for a, b in zip(o.operations, z.operations):
        assert sorted(a.decls) == sorted(b.decls), a.name
        assert a.inputs() == b.inputs() and a.outputs() == b.outputs()
    assert sorted(o.init.decls) == sorted(z.init.decls)


@pytest.mark.parametrize("impl,ok,kind", [
    ("queue_good.py", True, None),
    ("queue_lifo.py", False, "postcondition"),
    ("queue_strict.py", False, "refusal"),
])
def test_queue_class_checks_like_bounded_queue(impl, ok, kind):
    for spec in ("bounded_queue.z", "queue.oz"):
        rep = check_file(EX / spec, HERE / "impls" / impl, runs=30, steps=20)
        assert rep.ok == ok, (spec, rep.summary())
        if kind:
            assert rep.failures[0]["kind"] == kind


# -- dialect selection ------------------------------------------------------------

def test_class_needs_the_objectz_dialect():
    text = (EX / "queue.oz").read_text()
    with pytest.raises(ZSyntaxError, match="dialect objectz"):
        load_spec(text)
    assert load_spec(text, "objectz").state.name == "Queue"


def test_dialect_flag_overrides_extension(tmp_path):
    p = tmp_path / "q.z"
    p.write_text((EX / "queue.oz").read_text())
    assert load_spec_file(p, "objectz").system == "Queue"


def test_plain_z_still_loads_in_objectz_dialect():
    for name in ("bounded_queue.z", "birthday_book.z", "guess_braces.z"):
        z = load_spec_file(EX / name)
        o = load_spec_file(EX / name, "objectz")
        assert [s.name for s in o.operations] == [s.name for s in z.operations]


def test_class_words_are_names_in_plain_z():
    spec = load_spec("schema S { state : N; op : N; visible : N }")
    assert spec.schemas["S"].var_names == ["state", "op", "visible"]


def test_delta_list_outside_a_class():
    with pytest.raises(ZSyntaxError, match="belongs in an operation"):
        load_spec("schema S { x : N }\nschema T { Delta(x) | x' = x }")


# -- the class model --------------------------------------------------------------

COUNTER = """
class Counter {
  visible (n, INIT, Inc, Get)
  state { n : N; hits : N }
  INIT { n = 0; hits = 0 }
  op Inc { Delta(n, hits) | n' = n + 1; hits' = hits + 1 }
  op Reset { Delta(n) | n' = 0 }
  op Get { v! : N | v! = n }
}
"""


def test_delta_list_frames_the_rest():
    spec = oz(COUNTER)
    ops = {o.name: o for o in spec.operations}
    assert list(ops) == ["Inc", "Get"]  # Reset is not visible
    reset = spec.classes["Counter"].op_schemas["Reset"]
    from zspec2py.unparse import unparse
    text = unparse(reset.pred)
    assert "hits' = hits" in text and "n' = n " not in text + " "
    get = unparse(ops["Get"].pred)
    assert "n' = n" in get and "hits' = hits" in get


def test_init_is_over_the_primed_state():
    spec = oz(COUNTER)
    assert [n for n, _ in spec.init.decls] == ["n'", "hits'"]
    from zspec2py.unparse import unparse
    assert "n' = 0" in unparse(spec.init.pred)


def test_init_inputs_become_constructor_inputs():
    spec = oz("class G { state { s : N } INIT { s? : N | 1 <= s? <= 9; s = s? } }")
    assert spec.init.inputs() == [("s?", ("name", "N"))]


def test_init_may_declare_only_inputs():
    with pytest.raises(ZSyntaxError, match="only inputs"):
        oz("class G { state { s : N } INIT { t : N | s = t } }")


def test_delta_must_name_primary_state():
    with pytest.raises(ZSyntaxError, match="not a state variable"):
        oz("class C { state { n : N } op Bad { Delta(m) | true } }")


def test_secondary_variables_are_not_framed():
    spec = oz("""
class Box {
  state {
    w : N
    Delta
    area : N
    ---
    area = w * w
  }
  INIT { w = 0 }
  op Grow { Delta(w) | w' = w + 1 }
}
""")
    cls = spec.classes["Box"]
    assert [n for n, _ in cls.secondary] == ["area"]
    from zspec2py.unparse import unparse
    assert "area' = area" not in unparse(cls.op_schemas["Grow"].pred)
    with pytest.raises(ZSyntaxError, match="secondary"):
        oz("class B { state {\n w : N\n Delta\n a : N\n }\n op G { Delta(a) | a' = 1 } }")


def test_visible_must_name_something_real():
    with pytest.raises(ZSyntaxError, match="doesn't define"):
        oz("class C { visible (Nope) state { n : N } }")


def test_inheritance_merges_and_conjoins():
    spec = oz(COUNTER + """
class Bounded {
  inherit Counter
  visible (n, INIT, Inc, Get)
  state { | n <= 3 }
  op Inc { | n < 3 }
}
""")
    cls = spec.classes["Bounded"]
    assert spec.system == "Bounded"
    assert [n for n, _ in cls.primary] == ["n", "hits"]
    from zspec2py.unparse import unparse
    inc = unparse(cls.op_schemas["Inc"].pred)
    assert "n' = (n + 1)" in inc and "n < 3" in inc  # parent's and child's, conjoined
    assert "n <= 3" in unparse(cls.state.pred)
    assert cls.ops["Inc"].delta == {"n", "hits"}


def test_inheritance_with_renaming():
    spec = oz(COUNTER + "class Tally { inherit Counter[count/n, Bump/Inc] }")
    cls = spec.classes["Tally"]
    assert [n for n, _ in cls.primary] == ["count", "hits"]
    assert "Bump" in cls.ops and "Inc" not in cls.ops
    assert cls.ops["Bump"].delta == {"count", "hits"}
    with pytest.raises(ZSyntaxError, match="nothing called"):
        oz(COUNTER + "class T { inherit Counter[a/zzz] }")


def test_parent_must_come_first():
    with pytest.raises(ZSyntaxError, match="not a class defined above"):
        oz("class A { inherit B }\nclass B { state { n : N } }")


def test_system_annotation_picks_the_class():
    spec = oz(COUNTER + "class Other { state { m : N } INIT { m = 1 } }\n%% system: Counter")
    assert spec.system == "Counter" and spec.state.name == "Counter"
    assert oz(COUNTER + "class Other { state { m : N } }").system == "Other"


def test_operation_expressions_over_the_class():
    spec = oz(COUNTER.replace("}\n\"\"\"", "") .rstrip().rstrip("}") +
              "  IncOrGet == Inc or Get\n}\n")
    cls = spec.classes["Counter"]
    assert "IncOrGet" in cls.op_schemas
    names = [n for n, _ in cls.op_schemas["IncOrGet"].decls]
    assert "v!" in names and "n'" in names


PIPE = """
class Pipe {
  state { n : N }
  INIT { n = 0 }
  op Put { Delta(n); x? : N | n' = x? }
  op Out { x! : N | x! = n }
  op Bump { Delta(n) | n' = n + 1 }
  op Give { Delta(n); x! : N | x! = n; n' = 0 }
"""


def pipe_op(expr):
    from zspec2py.unparse import unparse
    sch = oz(PIPE + f"  Op == {expr}\n}}\n").classes["Pipe"].op_schemas["Op"]
    return [n for n, _ in sch.decls if n not in ("n", "n'")], unparse(sch.pred)


def test_parallel_passes_and_hides_the_value():
    assert pipe_op("Out || Put") == ([], "n' = n")


def test_parallel_bang_keeps_the_output():
    assert pipe_op("Out ||! Put") == (["x!"], "(x! = n and n' = x!)")


def test_sequence_goes_through_the_middle_state():
    assert pipe_op("Bump ;; Bump") == ([], "n' = ((n + 1) + 1)")
    assert pipe_op("Bump ;; Out") == (["x!"], "(x! = (n + 1) and n' = (n + 1))")
    assert pipe_op("Give ;; Put") == ([], "n' = n")


def test_operator_binding():
    # and, then || and ||!, then [], then ;; : (Bump [] Out) ;; Bump
    decls, text = pipe_op("Bump [] Out ;; Bump")
    assert decls == ["x!"]
    assert text.startswith("(exists n'' : N @ ((n'' = (n + 1) or (x! = n and n'' = n))")


def test_distributed_sequence_not_supported_yet():
    with pytest.raises(ZSyntaxError, match="not supported yet"):
        oz(COUNTER + "class Many { state { cs : F own Counter } INIT { cs = {} } "
                     "All == ;; c : cs @ c.Inc }")


def test_sequence_of_promotions_not_supported_yet():
    with pytest.raises(ZSyntaxError, match="not supported yet"):
        oz(COUNTER + "class Pair { state { a : own Counter } INIT { a.INIT } "
                     "Two == a.Inc ;; a.Inc }")


def test_choice_keeps_each_side_framed():
    spec = oz(COUNTER.rstrip().rstrip("}") + "  IncOrReset == Inc [] Reset\n}\n")
    from zspec2py.unparse import unparse
    text = unparse(spec.classes["Counter"].op_schemas["IncOrReset"].pred)
    assert "hits' = hits" in text  # Reset leaves hits, which Inc may change


def test_box_parts_inside_a_class_can_be_one_liners():
    spec = oz("[T]\nclass S { state { xs : seq T | #xs <= 2 } INIT { xs = <> } "
              "op Push { Delta(xs); x? : T | #xs < 2; xs' = xs ^ <x?> } }")
    assert [o.name for o in spec.operations] == ["Push"]


def test_generic_class_parameters_are_given_sets():
    spec = oz("class Stack[X] { state { xs : seq X } INIT { xs = <> } }")
    assert "X" in spec.given


def test_box_classes_point_to_the_brace_form():
    box = "+== Account ===\n| visible (bal)\n+=="
    with pytest.raises(ZSyntaxError, match="brace form: class Name"):
        oz(box)
    with pytest.raises(ZSyntaxError, match="in a .oz file"):
        load_spec(box)


def test_box_schemas_still_work_in_objectz_files():
    spec = oz("+-- Pt ---\n| x : N\n+--\nclass C { state { Pt } INIT { x = 0 } }")
    assert spec.state.var_names == ["x"]


# -- objects -------------------------------------------------------------------------

@pytest.mark.parametrize("impl,ok,kind", [
    ("bank_good.py", True, None),
    ("bank_partial_transfer.py", False, "refusal"),
    ("bank_pay_some.py", False, "postcondition"),
    ("bank_bonus.py", False, "frame"),
    ("bank_shared_vault.py", False, "containment"),
    ("bank_no_limit.py", False, "postcondition"),
])
def test_bank(impl, ok, kind):
    rep = check_file(EX / "bank.oz", HERE / "impls" / impl, runs=30, steps=20)
    assert rep.ok == ok, rep.summary()
    if kind:
        assert rep.failures[0]["kind"] == kind, rep.summary()


def test_bank_checks_each_class_then_the_system():
    rep = check_file(EX / "bank.oz", HERE / "impls" / "bank_good.py", runs=15, steps=20)
    assert list(rep.stats) == ["Account", "Savings", "Bank"]
    assert rep.stats["Bank"]["calls"]["Transfer"] > rep.stats["Bank"]["refusals"]["Transfer"]


def test_savings_failure_is_found_in_its_own_class():
    rep = check_file(EX / "bank.oz", HERE / "impls" / "bank_no_limit.py", runs=30, steps=20)
    assert rep.failures[0]["operation"] == "Savings.Withdraw"


def test_promotion_brings_in_inputs():
    spec = load_spec_file(EX / "bank.oz")
    ops = {o.name: o for o in spec.operations}
    assert [n for n, _ in ops["Transfer"].inputs()] == ["from?", "to?", "amt?"]
    assert [n for n, _ in ops["PayAll"].inputs()] == ["amt?"]
    assert spec.classes["Savings"].parents == ["Account"]


def test_promoting_an_invisible_operation():
    with pytest.raises(ZSyntaxError, match="not visible"):
        oz(COUNTER + "class Pair { state { c : own Counter } INIT { c.INIT } "
                     "Clear == c.Reset }")


def test_promotion_needs_an_object():
    with pytest.raises(ZSyntaxError, match="can't tell the class"):
        oz(COUNTER + "class Pair { state { n : N } Go == n.Inc }")


def test_type_modifiers_parse():
    spec = oz(COUNTER + "class Pair { state { a : own Counter; bs : F poly Counter } "
                        "INIT { a.INIT; bs = {} } }")
    from zspec2py.unparse import unparse
    types = {n: unparse(t) for n, t in spec.classes["Pair"].primary}
    assert types == {"a": "own Counter", "bs": "F poly Counter"}


def test_object_words_are_names_in_plain_z():
    spec = load_spec("schema S { own : N; poly : N | own < poly }")
    assert spec.schemas["S"].var_names == ["own", "poly"]


# -- shapes.oz: inheritance, a redefined operation, poly, ||, ||! and ;; ------------

@pytest.mark.parametrize("impl,ok,kind,op", [
    ("shapes_good.py", True, None, None),
    ("shapes_pinned_slides.py", False, "postcondition", "Pinned.Hop"),
    ("shapes_hop_once.py", False, "postcondition", "Shape.Hop"),
    ("shapes_square_overgrows.py", False, "invariant", "Square.Grow"),
    ("shapes_move_all_partial.py", False, "refusal", "Canvas.MoveAll"),
    ("shapes_diagonal_swapped.py", False, "postcondition", "Shape.Diagonal"),
])
def test_shapes(impl, ok, kind, op):
    rep = check_file(EX / "shapes.oz", HERE / "impls" / impl, runs=30, steps=20)
    assert rep.ok == ok, rep.summary()
    if kind:
        # the failure may not be the first one reported: which bug the random
        # sequence trips over first depends on the inputs drawn
        assert (kind, op) in [(f["kind"], f["operation"]) for f in rep.failures], \
            rep.summary()


def test_redefined_operation_is_conjoined():
    from zspec2py.unparse import unparse
    spec = load_spec_file(EX / "shapes.oz")
    assert "dx? = 0" in unparse(spec.classes["Pinned"].op_schemas["Move"].pred)
    # Hop, inherited, uses Pinned's Move
    assert "dx? = 0" in unparse(spec.classes["Pinned"].op_schemas["Hop"].pred)


def test_interface_lists_every_missing_class(tmp_path):
    src = (HERE / "impls" / "shapes_good.py").read_text()
    src = src.replace("class Circle(Shape):", "class Round(Shape):")
    src = src.replace("class Pinned(Shape):", "class Pinned:")
    impl = tmp_path / "shapes_missing.py"
    impl.write_text(src)
    rep = check_file(EX / "shapes.oz", impl, runs=5, steps=5)
    messages = [f["message"] for f in rep.failures]
    assert "module has no class Circle" in messages
    assert any("Pinned must inherit from Shape" in m for m in messages)
    assert all(f["kind"] == "interface" for f in rep.failures)
