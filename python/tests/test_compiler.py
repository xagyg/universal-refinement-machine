"""The deterministic compiler (--backend compile): every example compiles completely
and passes the conformance checker, the output is the same every time, and what it
can't translate is reported and handed to the fallback LLM."""
from pathlib import Path

import pytest

from zspec2py.checker import check, check_file
from zspec2py.compiler import compile_file, compile_spec
from zspec2py.generator import compile_generate
from zspec2py.spec import load_spec

from test_generator import FakeClient

HERE = Path(__file__).parent
EX = HERE.parent.parent / "examples"
EXAMPLES = sorted(p.name for p in EX.iterdir() if p.suffix in (".z", ".oz"))


def load_code(code, name="compiled"):
    import types
    mod = types.ModuleType(name)
    exec(compile(code, name, "exec"), mod.__dict__)
    return mod


@pytest.mark.parametrize("name", EXAMPLES)
def test_examples_compile_and_conform(name, tmp_path):
    result = compile_file(EX / name)
    assert result.complete, result.summary()
    impl = tmp_path / (Path(name).stem + ".py")
    impl.write_text(result.code)
    for seed in range(3):
        rep = check_file(EX / name, impl, runs=30, steps=20, seed=seed)
        assert rep.ok, rep.summary()


@pytest.mark.parametrize("name", EXAMPLES)
def test_compiling_is_deterministic(name):
    assert compile_file(EX / name).code == compile_file(EX / name).code


def test_numbers_to_words_reads_like_the_spec():
    code = compile_file(EX / "numbers_to_words.z").code
    mod = load_code(code)
    p = mod.Printer()
    assert p.convert(12665)["words"] == ("ONE HUNDRED AND TWENTY SIX DOLLARS AND SIXTY "
                                         "FIVE CENTS").split()
    assert p.convert(100000500)["words"][:4] == ["ONE", "MILLION", "AND", "FIVE"]
    assert p.abstract_state() == {"printed": 2}
    with pytest.raises(mod.PreconditionError):
        p.convert(10 ** 14)
    assert p.abstract_state() == {"printed": 2}  # a refusal changes nothing
    # no LLM involved: the module has no stubs
    assert "NotImplementedError" not in code


SEARCH = """
[ITEM]

+-- Bag ---
| items : seq ITEM
| total : N
+--

+-- InitBag ---
| Bag'
|---
| items' = <>
+--

-- exists with an equation for its variable (one-point), and a choice from a set.
-- (The checker takes a precondition only from conjuncts without outputs, so the
-- preconditions are written out.)
+-- Root ---
| Xi Bag
| x? : N
| r! : N
|---
| x? in {k : 0 .. 10 @ k * k}
| exists k : 0 .. 10 @ k * k = x? and r! = k
+--

+-- Pick ---
| Xi Bag
| e! : ITEM
|---
| items /= <>
| e! in ran items
+--

+-- Add ---
| Delta Bag
| x? : ITEM
| big? : BOOL
|---
| big? = TRUE => total' = total + 10
| big? = FALSE => total' = total + 1
| items' = items ^ <x?>
+--
"""


def test_exists_choice_implies_and_defaults():
    spec = load_spec(SEARCH)
    result = compile_spec(spec)
    assert result.complete, result.summary()
    assert any("total'" in n for n in result.notes)  # total' starts at 0 in InitBag
    mod = load_code(result.code)
    rep = check(spec, mod, runs=30, steps=20)
    assert rep.ok, rep.summary()
    b = mod.Bag()
    assert b.root(49) == {"r": 7}
    with pytest.raises(mod.PreconditionError):
        b.root(50)  # no k in 0 .. 10 squares to 50
    with pytest.raises(mod.PreconditionError):
        b.pick()  # nothing to pick from
    b.add("a", True)
    assert b.pick() == {"e": "a"}
    assert b.abstract_state() == {"items": ["a"], "total": 10}


SOLVE = """
+-- Count ---
| n : N
+--

+-- InitCount ---
| Count'
|---
| n' = 0
+--

+-- Up ---
| Delta Count
| x? : N
|---
| n' = n + x?
+--

-- n' is fixed by an equation it is not alone in (the checker takes the precondition
-- only from conjuncts without n', so n > 0 is written out)
+-- Down ---
| Delta Count
|---
| n > 0
| n' + 1 = n
+--

-- k from 3 * k = x?, not by trying 0 .. 2000
+-- Third ---
| Xi Count
| x? : N
| t! : N
|---
| x? in {k : 0 .. 2000 @ 3 * k}
| exists k : 0 .. 2000 @ 3 * k = x? and t! = k
+--

-- the comprehension is tested by solving 2 * k + 1 = x?, not by building it
+-- Odd ---
| Xi Count
| x? : N
| ok! : N
|---
| x? in {k : 0 .. 2000 @ 2 * k + 1}
| ok! = 1
+--
"""


def test_equations_are_solved_instead_of_searched():
    spec = load_spec(SOLVE)
    result = compile_spec(spec)
    assert result.complete, result.summary()
    code = result.code
    assert "range(" not in code  # no search over 0 .. 2000, no comprehension built
    assert "n_new = self.n - 1\n" in code and "(n_new + 1) == self.n" not in code
    mod = load_code(code)
    rep = check(spec, mod, runs=30, steps=20)
    assert rep.ok, rep.summary()
    c = mod.Count()
    c.up(10)
    c.down()
    assert c.abstract_state() == {"n": 9}
    assert c.third(12) == {"t": 4}
    with pytest.raises(mod.PreconditionError):
        c.third(13)
    with pytest.raises(mod.PreconditionError):
        c.third(3 * 2001)  # k would be outside 0 .. 2000
    assert c.odd(7) == {"ok": 1}
    with pytest.raises(mod.PreconditionError):
        c.odd(8)
    c.down(), c.down()
    c2 = mod.Count()
    with pytest.raises(mod.PreconditionError):
        c2.down()  # n is 0


def test_squares_use_a_whole_square_root():
    code = compile_spec(load_spec(SEARCH)).code
    assert "_isqrt(x)" in code and "range(" not in code.split("def _plan_root")[1].split("def ")[0]


PROPERTY = """
+-- Counter ---
| n : N
+--

+-- InitCounter ---
| Counter'
|---
| n' = 0
+--

+-- Step ---
| Delta Counter
|---
| n' = n + 1
+--

-- only a property of the output: some number above n
+-- Bigger ---
| Delta Counter
| x! : N
|---
| x! > n
| n' = x!
+--
"""

GOOD_BIGGER = """
class PreconditionError(Exception):
    pass


class Counter:
    def __init__(self):
        self.n = 0

    def abstract_state(self):
        return {"n": self.n}

    def step(self):
        self.n += 1

    def bigger(self):
        self.n += 1
        return {"x": self.n}
"""


def test_untranslatable_parts_are_reported_and_stubbed():
    result = compile_spec(load_spec(PROPERTY))
    assert not result.complete
    assert result.translated == ["Step"]
    [gap] = result.gaps
    assert gap.where == "Bigger" and "x!" in gap.reason
    assert any("x! > n" in c for c in gap.conjuncts)
    mod = load_code(result.code)
    c = mod.Counter()
    c.step()
    assert c.abstract_state() == {"n": 1}
    with pytest.raises(NotImplementedError):
        c.bigger()


def test_compile_generate_without_llm(tmp_path):
    out = tmp_path / "bank.py"
    rep = compile_generate(EX / "bank.oz", out, fallback=None, log=lambda m: None)
    assert rep["ok"] and rep["llm"] is False and not rep["gaps"]
    assert (tmp_path / "test_bank.py").exists() and (tmp_path / "bank.oz").exists()


def test_compile_generate_hands_gaps_to_the_llm(tmp_path):
    spec = tmp_path / "counter.z"
    spec.write_text(PROPERTY)
    client = FakeClient([GOOD_BIGGER])

    def fallback():
        from zspec2py.generator import ClaudeBackend
        return ClaudeBackend(client=client)
    rep = compile_generate(spec, tmp_path / "out" / "counter.py", fallback=fallback,
                           log=lambda m: None)
    assert rep["ok"] and rep["llm"] and rep["rounds"] == 1
    prompt = client.requests[0]["messages"][0]["content"]
    assert "<compiled_module>" in prompt and "x! > n" in prompt
    assert "def _plan_step(self)" in prompt  # the translated part is handed over


def test_fallback_is_not_made_when_not_needed(tmp_path):
    def fallback():
        raise AssertionError("the LLM backend should not be created")
    rep = compile_generate(EX / "queue.oz", tmp_path / "queue.py", fallback=fallback,
                           log=lambda m: None)
    assert rep["ok"] and rep["llm"] is False
