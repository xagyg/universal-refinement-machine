"""--optimize: the LLM's faster version is kept only if it passes the checker and behaves
exactly like the compiled module on the same calls; zspec2py compare finds where two
implementations differ."""
from zspec2py.checker import compare
from zspec2py.generator import ClaudeBackend, compile_generate
from zspec2py.spec import load_spec

from test_compiler import load_code
from test_generator import FakeClient

SLOW = """
+-- Tally ---
| total : N
+--

+-- InitTally ---
| Tally'
|---
| total' = 0
+--

-- adds x?, written as the size of a set, so the compiled code builds the set
+-- Add ---
| Delta Tally
| x? : N
|---
| x? <= 3000
| total' = total + #{k : 1 .. x? @ k}
+--
"""

FAST = """
class PreconditionError(Exception):
    pass


class Tally:
    def __init__(self):
        self.total = 0

    def abstract_state(self):
        return {"total": self.total}

    def add(self, x):
        if x > 3000:
            raise PreconditionError("Add: x? <= 3000")
        self.total += x
"""

# adds one too many for x? = 3000, the spec's own limit
FAST_BUT_WRONG_AT_THE_LIMIT = FAST.replace("self.total += x", "self.total += x if x < 3000 else 3001")

CHOICE = """
[ITEM]

+-- Bag ---
| items : P ITEM
+--

+-- InitBag ---
| Bag'
|---
| items' = {}
+--

+-- Add ---
| Delta Bag
| x? : ITEM
|---
| items' = items union {x?}
+--

-- any element will do
+-- Pick ---
| Xi Bag
| e! : ITEM
|---
| items /= {}
| e! in items
+--
"""


def bag(pick):
    return f"""
class PreconditionError(Exception):
    pass


class Bag:
    def __init__(self):
        self.items = set()

    def abstract_state(self):
        return {{"items": set(self.items)}}

    def add(self, x):
        self.items.add(x)

    def pick(self):
        if not self.items:
            raise PreconditionError("Pick: items /= {{}}")
        return {{"e": {pick}(self.items)}}
"""


def test_compare_finds_a_different_choice():
    spec = load_spec(CHOICE)
    same = compare(spec, load_code(bag("min"), "a"), load_code(bag("min"), "b"),
                   runs=10, steps=10)
    assert same["ok"] and same["same"] and same["steps"] == 100
    res = compare(spec, load_code(bag("min"), "a"), load_code(bag("max"), "b"),
                  runs=10, steps=10)
    assert not res["ok"] and not res["same"]
    d = res["difference"]
    assert d["base"]["call"].startswith("pick(") and d["base"]["outputs"] != d["other"]["outputs"]


def test_compare_tries_the_boundaries():
    spec = load_spec(SLOW)
    res = compare(spec, load_code(FAST, "a"), load_code(FAST_BUT_WRONG_AT_THE_LIMIT, "b"))
    assert res["base_ok"] and not res["same"]
    assert res["difference"]["base"]["call"] == "add(x=3000)"


def run_optimize(tmp_path, spec_text, replies):
    spec = tmp_path / "spec.z"
    spec.write_text(spec_text)
    client = FakeClient(replies)
    out = tmp_path / "out" / "impl.py"
    logs = []
    rep = compile_generate(spec, out, fallback=lambda: ClaudeBackend(client=client),
                           log=logs.append, optimize_code=True, runs=20, steps=15)
    return rep, out, client, logs


def test_optimize_keeps_a_faster_version_that_behaves_the_same(tmp_path):
    rep, out, client, logs = run_optimize(tmp_path, SLOW, [FAST])
    assert rep["ok"] and rep["llm"] is False  # compiled with no LLM...
    assert rep["optimize"]["optimized"] and rep["optimize"]["speedup"] >= 1.1  # ...then optimized
    assert out.read_text().strip() == FAST.strip()
    prompt = client.requests[0]["messages"][0]["content"]
    assert "<module>" in prompt and "frozenset(k for k in range(1, x + 1))" in prompt


def test_optimize_rejects_a_version_that_fails_the_checker(tmp_path):
    rep, out, client, logs = run_optimize(tmp_path, SLOW, [FAST_BUT_WRONG_AT_THE_LIMIT] * 3)
    assert rep["ok"] and not rep["optimize"]["optimized"]
    assert "frozenset(k for k in range(1, x + 1))" in out.read_text()  # the compiled module
    assert any("FAIL [postcondition]" in m for m in logs)


def test_optimize_rejects_a_version_that_behaves_differently(tmp_path):
    # picking the largest element conforms too, but the compiled module picks the smallest
    rep, out, client, logs = run_optimize(tmp_path, CHOICE, [bag("max")] * 3)
    assert rep["ok"] and not rep["optimize"]["optimized"]
    assert "_choices" in out.read_text()
    assert any("behaves differently" in m for m in logs)
    assert "first difference" in client.requests[1]["messages"][-1]["content"]


def test_optimize_needs_an_llm(tmp_path):
    spec = tmp_path / "spec.z"
    spec.write_text(SLOW)
    logs = []
    rep = compile_generate(spec, tmp_path / "impl.py", fallback=None, log=logs.append,
                           optimize_code=True)
    assert rep["ok"] and "optimize" not in rep
    assert any("--optimize needs an LLM" in m for m in logs)
