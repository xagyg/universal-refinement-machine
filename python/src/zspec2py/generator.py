"""Generate a Python implementation of a Z spec with Claude or a local Ollama model, then check it with
the conformance checker and feed failures back until it passes."""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

from .spec import Spec, dialect_for, load_spec, py_param, snake, strip_decoration
from .unparse import unparse

MODEL = "claude-opus-5-5"

SYSTEM_PROMPT = """You are an expert in the Z formal specification notation and in Python.
You turn Z specifications into correct, idiomatic, dependency-free Python 3 modules.
The module you write is checked automatically: a harness drives it with random
operation sequences and evaluates every schema predicate of the specification against
your abstract state, inputs and outputs. Correctness against the specification is the
only goal; keep the code clear and readable, with docstrings that cite the schema each
method implements.

Rules for the module:
- Standard library only. No I/O at import time and no global mutable state other than
  CONSTANTS. The class must be deterministic: no randomness and no input()/print()
  inside it (a main() driver, when asked for, may use both).
- Define `class PreconditionError(Exception)` at module level.
- When an operation's precondition does not hold, raise PreconditionError without
  changing the state. Robust operations (those whose schema covers every case, e.g.
  with error outputs) must never raise it.
- Where the spec leaves a choice open (an under-determined output or after-state),
  any choice the predicate allows is correct; pick a simple, deterministic one.
- Use efficient concrete data structures if you like, but abstract_state() must return
  the abstract view exactly as described in the interface.

Reply with the complete module in a single ```python fenced block and nothing else
after it. Before the block you may write at most a few sentences."""

REPRESENTATION = """Value representation used by the harness (for inputs, outputs and abstract_state):
- elements of a given set ([NAME] etc.): opaque hashable values (strings in tests); never inspect them
- other free type constants (REPORT ::= ok | ...): the constant's name as a str, e.g. "ok"
- integers (N, N1, Z): int
- BOOL (built in, or a declared free type with constants TRUE | FALSE): Python bool;
  TRUE is True and FALSE is False
- sets (P T, F T): set or frozenset
- functions (A -+> B, A --> B, ...): dict
- relations (A <-> B): set of (a, b) tuples
- sequences (seq T): list
- tuples (A cross B) and maplets: tuple
- objects of a class (Object-Z, a : C, own C, poly C): the Python object itself;
  abstract_state() returns the objects, not copies or ids, and = between objects is
  identity

Outputs that the case taken leaves unconstrained (e.g. date! in an error branch of a
schema disjunction such as (FindBirthday and Success) or NotKnown): leave the key out of
the returned dict or set it to None. Never invent an element of a given set; a program
only has the elements it received as inputs or holds in its state."""


def interface_text(spec: Spec) -> str:
    if getattr(spec, "classes", None):
        # Object-Z: one Python class per spec class, parents first
        parts = []
        for name, cls in spec.classes.items():
            parts.append(_class_text(cls.state, cls.init, cls.operations, cls.parents))
        text = "\n\n".join(parts)
    else:
        text = _class_text(spec.state, spec.init, spec.operations, [])
    if spec.constants:
        text = ("CONSTANTS = {...}  # module-level dict with a value for each axiomatic "
                "constant, satisfying its predicate:\n" +
                "\n".join(f"#   {n!r}: {unparse(t)}" for n, t in spec.constants) +
                "\n\n" + text)
    return text


def _class_text(st, init, ops, parents) -> str:
    lines = [f"class {st.name}{'(' + ', '.join(parents) + ')' if parents else ''}:"]
    init_in = init.inputs() if init else []
    params = "".join(f", {py_param(n)}" for n, _ in init_in)
    lines.append(f"    def __init__(self{params}):  # establishes "
                 f"{init.name if init else 'the initial state'}")
    for n, t in init_in:
        lines.append(f"        #   input  {py_param(n)} ({n}) : {unparse(t)}")
    lines.append("    def abstract_state(self) -> dict:  # keys and Z types:")
    for n, t in st.decls:
        lines.append(f"        #   {n!r}: {unparse(t)}")
    for op in ops:
        params = ", ".join(f"{py_param(n)}" for n, _ in op.inputs())
        sig = f"    def {snake(op.name)}(self{', ' + params if params else ''})"
        outs = op.outputs()
        ret = ("dict with keys " + ", ".join(repr(strip_decoration(n)) for n, _ in outs)
               + (" (omit a key when the case taken leaves it unconstrained)"
                  if len(outs) > 1 else "")
               if outs else "None")
        lines.append(f"{sig}  # implements {op.name}; returns {ret}")
        for n, t in op.inputs():
            lines.append(f"        #   input  {py_param(n)} ({n}) : {unparse(t)}")
        for n, t in outs:
            lines.append(f"        #   output {strip_decoration(n)!r} ({n}) : {unparse(t)}")
    return "\n".join(lines)


def precondition_notes(spec: Spec) -> str:
    from .checker import explicit_pre
    from .unparse import conjuncts
    if getattr(spec, "classes", None):
        targets = [(c.state, c.operations) for c in spec.classes.values()]
    else:
        targets = [(spec.state, spec.operations)]
    out = []
    for state, ops in targets:
        inv = tuple(conjuncts(state.pred))
        for op in ops:
            after = {n + "'" for n in state.var_names} | {n for n, _ in op.outputs()}
            pre = explicit_pre(op.pred, after, inv)
            label = f"{state.name}.{op.name}" if len(targets) > 1 else op.name
            out.append(f"- {label}: explicit precondition (raise PreconditionError when "
                       f"false) is: {unparse(pre)}" if pre != ("bool", True) else
                       f"- {label}: total, never raise PreconditionError")
    if len(targets) > 1:
        out.append("('pre a.Op' is the precondition of operation Op of the object a.)")
    return "\n".join(out)


OBJECTZ_RULES = """Object-Z rules (the specification is written in Object-Z; see the classes):
- Write one Python class per spec class, with the names and inheritance in the
  interface. The harness checks each class on its own, then the system class {system}.
- Inherited operations: a class that redefines an inherited operation (op Withdraw
  in both Account and Savings) must satisfy BOTH predicates, the parent's and its own,
  because Object-Z conjoins them.
- a.Op in an operation means calling Op on the object a. When an operation applies
  several operations (from?.Withdraw and to?.Deposit, or and a : accts @ a.Deposit,
  which applies Deposit to every object in accts), check every precondition first and
  raise PreconditionError before changing anything if one fails.
- Objects the operation does not apply an operation to must not change, and an
  operation that raises PreconditionError must leave every object unchanged.
- own C: the object is held by this object and by nothing else; never put it in two
  owners. poly C: an object of class C or of any class that inherits from C.
- A || B: A and B happen together, and an output x! of one is the input x? of the
  other (not an input or output of the combined operation). A ||! B: the same, but x!
  stays an output. A ;; B: A, then B from the state A left, with A's output x! as B's
  input x?. A [] B: whichever of A or B is enabled.
- Operations that are not visible are not called by the harness; write them as private
  helpers (_name) if you need them.
- Inputs whose names are Python keywords get a trailing underscore: from? is from_.
- Inputs of class type are objects the harness made with the class's constructor, or
  objects already in the state."""


def first_prompt(spec: Spec, spec_text: str) -> str:
    if getattr(spec, "classes", None):
        return objectz_prompt(spec, spec_text)
    return f"""Implement this Z specification as a Python module.

<specification>
{spec_text.strip()}
</specification>

The harness expects exactly this interface (state schema {spec.state.name}, operations
{', '.join(op.name for op in spec.operations)}):

<interface>
{interface_text(spec)}
</interface>

{REPRESENTATION}

Preconditions, as the harness computes them from the schemas (conjuncts that mention
no after-state or output). The invariant of {spec.state.name} is included and always
holds before a call:
{precondition_notes(spec)}

Write the complete module."""


def objectz_prompt(spec: Spec, spec_text: str) -> str:
    return f"""Implement this Object-Z specification as a Python module.

<specification>
{spec_text.strip()}
</specification>

The harness expects exactly this interface (classes {', '.join(spec.classes)}; the
system class is {spec.system}):

<interface>
{interface_text(spec)}
</interface>

{REPRESENTATION}

{OBJECTZ_RULES.format(system=spec.system)}

Preconditions, as the harness computes them from the schemas (conjuncts that mention
no after-state or output). Each class's invariant is included and always holds before
a call:
{precondition_notes(spec)}

Write the complete module."""


def steps_checked(report: dict) -> int:
    """Steps checked: one number for Z, summed over the classes for Object-Z."""
    st = report.get("stats", {})
    if "steps_checked" in st:
        return st["steps_checked"]
    return sum(v.get("steps_checked", 0) for v in st.values() if isinstance(v, dict))


def driver_prompt(spec: Spec) -> str:
    what = ("the driver described in the specification's '%% driver:' annotation:\n"
            f"<driver>\n{spec.driver}\n</driver>\n"
            "Map the names it uses (s?, g?, r!, guesses, ...) to the class's "
            "parameters, return values and abstract_state().")
    return f"""

Also give the module a command-line program: a function main() that implements
{what}
main() must use only the class's public interface (constructor, operation methods,
abstract_state()), handle PreconditionError, and run only under
if __name__ == "__main__":
    main()
The harness imports the module and tests the class alone, so nothing may run at import."""


def has_main(code: str) -> bool:
    return bool(re.search(r"^def main\(", code, re.M)) and \
        bool(re.search(r"^if __name__ == ['\"]__main__['\"]\s*:", code, re.M))


def repair_prompt(report: dict) -> str:
    fails = json.dumps(report.get("failures", [])[:3], indent=2, default=str)
    return f"""The conformance harness rejected the module. Failures (states are shown in Z
notation: {{a, b}} sets, a |-> b maplets, <a, b> sequences; 'failed' lists the schema
conjuncts that evaluated to false, plus hints; 'trace' is the call sequence that led
there, from a fresh object):

{fails}

Find the root cause in the code, fix it, and reply with the complete corrected module."""


def extract_code(text: str) -> str | None:
    blocks = re.findall(r"```(?:python|py)?\s*\n(.*?)```", text, re.S)
    return blocks[-1] if blocks else None


def run_checker(spec_path: Path, impl_path: Path, runs: int, steps: int, seed: int,
                timeout: int = 120) -> dict:
    pkg_root = str(Path(__file__).resolve().parent.parent)
    env = {**os.environ, "PYTHONPATH": pkg_root + os.pathsep + os.environ.get("PYTHONPATH", "")}
    cmd = [sys.executable, "-m", "zspec2py", "check", str(spec_path), str(impl_path),
           "--json", "--runs", str(runs), "--steps", str(steps), "--seed", str(seed)]
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, env=env)
    except subprocess.TimeoutExpired:
        return {"ok": False, "failures": [{"kind": "timeout", "message":
                f"the harness did not finish within {timeout}s (infinite loop?)"}]}
    try:
        return json.loads(proc.stdout)
    except json.JSONDecodeError:
        return {"ok": False, "failures": [{"kind": "harness", "message":
                "checker crashed", "error": (proc.stderr or proc.stdout)[-3000:]}]}


def run_compare(spec_path: Path, base_path: Path, other_path: Path, runs: int, steps: int,
                seed: int, timeout: int = 300) -> dict:
    """'zspec2py compare --json' in a child process, so that an infinite loop in the
    candidate cannot hang the optimizer."""
    pkg_root = str(Path(__file__).resolve().parent.parent)
    env = {**os.environ, "PYTHONPATH": pkg_root + os.pathsep + os.environ.get("PYTHONPATH", "")}
    cmd = [sys.executable, "-m", "zspec2py", "compare", str(spec_path), str(base_path),
           str(other_path), "--json", "--runs", str(runs), "--steps", str(steps),
           "--seed", str(seed)]
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, env=env)
    except subprocess.TimeoutExpired:
        return {"ok": False, "same": False, "failures": [{"kind": "timeout", "message":
                f"the comparison did not finish within {timeout}s (infinite loop?)"}]}
    try:
        return json.loads(proc.stdout)
    except json.JSONDecodeError:
        return {"ok": False, "same": False, "failures": [{"kind": "harness", "message":
                "the comparison crashed", "error": (proc.stderr or proc.stdout)[-3000:]}]}


class ClaudeBackend:
    """Claude via the Anthropic SDK (adaptive thinking, streamed)."""

    def __init__(self, client=None, model=MODEL, effort="high"):
        if client is None:
            import anthropic
            client = anthropic.Anthropic()
        self.client, self.model, self.effort = client, model, effort

    def complete(self, messages, log):
        """Returns (reply text, assistant content to append to the conversation)."""
        with self.client.beta.messages.stream(
            model=self.model,
            max_tokens=64000,
            system=SYSTEM_PROMPT,
            messages=messages,
            thinking={"type": "adaptive"},
            output_config={"effort": self.effort},
            cache_control={"type": "ephemeral"},
            betas=["server-side-fallback-2026-07-01"],
            fallbacks="default",
        ) as stream:
            msg = stream.get_final_message()
        log(f"  model={msg.model} stop={msg.stop_reason} "
            f"in={msg.usage.input_tokens} out={msg.usage.output_tokens}")
        if msg.stop_reason == "refusal":
            raise SystemExit("error: the model declined the request")
        text = "".join(b.text for b in msg.content if b.type == "text")
        return text, msg.content


# Ollama's temperature rises by TEMPERATURE_STEP on each repair round, up to TEMPERATURE_CAP
TEMPERATURE_STEP = 0.2
TEMPERATURE_CAP = 0.8


def unchanged_note(report: dict) -> str:
    """Prefix for the repair prompt when the model sent back the code it sent last time."""
    lines = []
    for f in report.get("failures", [])[:3]:
        lines += [l for l in (f.get("failed") or []) if "expected" in l] or [f.get("message", "")]
    shown = "\n".join(f"  {l}" for l in lines[:3] if l)
    return ("Your last reply is identical to the code before it, so it fails in exactly the "
            "same way. Do not resend it: change the code so that this is fixed:\n"
            f"{shown}\n\n")


class OllamaBackend:
    """A local model served by Ollama (POST /api/chat). Standard library only."""

    def __init__(self, model="qwen3-coder", url=None, num_ctx=32768, timeout=1800,
                 temperature=0.2):
        self.model = model
        self.start_temperature = self.temperature = temperature
        self.url = (url or os.environ.get("OLLAMA_HOST") or "http://localhost:11434").rstrip("/")
        if not self.url.startswith(("http://", "https://")):
            self.url = "http://" + self.url
        # OLLAMA_HOST is often a bind address like 0.0.0.0 with no port
        self.url = self.url.replace("//0.0.0.0", "//127.0.0.1")
        if not re.search(r":\d+$", self.url):
            self.url += ":11434"
        self.num_ctx, self.timeout = num_ctx, timeout

    def set_round(self, rnd):
        """Each repair round runs hotter, so a stuck model tries something different."""
        self.temperature = round(min(self.start_temperature + TEMPERATURE_STEP * (rnd - 1),
                                     max(self.start_temperature, TEMPERATURE_CAP)), 2)
        return self.temperature

    def complete(self, messages, log):
        import urllib.error
        import urllib.request
        body = {
            "model": self.model,
            "messages": [{"role": "system", "content": SYSTEM_PROMPT}] + messages,
            "stream": False,
            "options": {"num_ctx": self.num_ctx, "temperature": self.temperature},
        }
        req = urllib.request.Request(self.url + "/api/chat", data=json.dumps(body).encode(),
                                     headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(req, timeout=self.timeout) as resp:
                data = json.loads(resp.read())
        except urllib.error.HTTPError as e:
            detail = e.read().decode(errors="replace")[:500]
            hint = f" (is the model pulled? run: ollama pull {self.model})" if e.code == 404 else ""
            raise SystemExit(f"error: Ollama returned HTTP {e.code}: {detail}{hint}")
        except urllib.error.URLError as e:
            raise SystemExit(f"error: cannot reach Ollama at {self.url} ({e.reason}); "
                             "is it running? (ollama serve)")
        text = data.get("message", {}).get("content", "")
        log(f"  model={self.model} (ollama) in={data.get('prompt_eval_count')} "
            f"out={data.get('eval_count')}")
        if data.get("prompt_eval_count", 0) >= self.num_ctx:
            log(f"  warning: the prompt filled the {self.num_ctx}-token context; "
                "raise --num-ctx")
        return text, text


def generate(spec_path, out_path, *, max_rounds=4, runs=40, steps=25, seed=0,
             effort="high", client=None, backend=None, log=print, dialect=None,
             prompt_extra="") -> dict:
    """A '%% driver:' annotation in the spec also asks for a main(). prompt_extra is
    added to the first prompt (the compile backend uses it to hand over its module)."""
    spec_path = Path(spec_path)
    out_path = Path(out_path)
    spec_text = spec_path.read_text(encoding="utf-8")
    dialect = dialect_for(spec_path, dialect)
    spec = load_spec(spec_text, dialect)
    if spec.state is None:
        raise SystemExit("error: no state schema found (no operation uses Delta or Xi)")
    if backend is None:
        backend = ClaudeBackend(client=client, effort=effort)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    # the copy keeps the dialect: .oz for Object-Z, .z otherwise
    spec_copy = out_path.with_suffix(".oz" if dialect == "objectz" else ".z")
    if spec_copy.resolve() != spec_path.resolve():
        spec_copy.write_text(spec_text, encoding="utf-8")

    want_main = bool(spec.driver)
    prompt = first_prompt(spec, spec_text) + (driver_prompt(spec) if want_main else "") + \
        prompt_extra
    if want_main:
        log("  with a main() from the spec's driver annotation")
    messages = [{"role": "user", "content": prompt}]
    report = {"ok": False}
    prev_code = None
    for rnd in range(1, max_rounds + 1):
        set_round = getattr(backend, "set_round", None)
        temp = f" (temperature {set_round(rnd)})" if set_round else ""
        log(f"round {rnd}: asking {backend.model} for an implementation{temp}")
        text, content = backend.complete(messages, log)
        code = extract_code(text)
        messages.append({"role": "assistant", "content": content})
        if code is None:
            log("  no python block in the reply; asking again")
            messages.append({"role": "user", "content":
                             "Reply with the complete module in one ```python block."})
            continue
        unchanged = prev_code is not None and code.strip() == prev_code.strip()
        prev_code = code
        out_path.write_text(code, encoding="utf-8")
        if unchanged:
            log("  the code is identical to the previous round's")
        log(f"  wrote {out_path}; running the conformance harness")
        report = run_checker(spec_copy, out_path, runs, steps, seed + rnd)
        if report.get("ok") and want_main and not has_main(code):
            log("  PASS, but main() or the __main__ guard is missing; asking for it")
            report = {"ok": False, "failures": [{"kind": "driver", "message":
                      "the module needs def main() and an if __name__ == '__main__': "
                      "main() guard at the end"}]}
            messages.append({"role": "user", "content": "The class passes the harness, but "
                             "the module is missing def main() and the "
                             "if __name__ == \"__main__\": main() guard. Reply with the "
                             "complete module including them, keeping the class unchanged."})
            continue
        if report.get("ok"):
            log(f"  PASS ({steps_checked(report)} steps checked)")
            break
        for f in report.get("failures", [])[:3]:
            log(f"  FAIL [{f.get('kind')}] {f.get('message')}")
            for line in (f.get("failed") or [])[:3]:
                log(f"       {line}")
        messages.append({"role": "user", "content":
                         (unchanged_note(report) if unchanged else "") + repair_prompt(report)})
    write_test(spec_copy, out_path)
    report["rounds"] = rnd
    return report


def write_test(spec_path: Path, impl_path: Path):
    test = impl_path.with_name(f"test_{impl_path.stem}.py")
    test.write_text(f'''"""Conformance test generated by zspec2py: checks {impl_path.name}
against {spec_path.name} with random operation sequences."""
from pathlib import Path

import pytest

from zspec2py.checker import check_file

HERE = Path(__file__).parent


@pytest.mark.parametrize("seed", range(5))
def test_conforms_to_spec(seed):
    report = check_file(HERE / "{spec_path.name}", HERE / "{impl_path.name}",
                        runs=40, steps=25, seed=seed)
    assert report.ok, report.summary()
''', encoding="utf-8")
    return test


# -- the compile backend: deterministic translation, the LLM only for what is left --------

def compiled_prompt(result, failures=None, want_main=False) -> str:
    """Hands the compiler's module to the LLM, which fills in only what is missing."""
    todo = []
    if result.gaps:
        todo.append("These parts were not translated; their methods are stubs that raise "
                    "NotImplementedError. Write them:\n" +
                    "\n".join("- " + g.text() for g in result.gaps))
    if failures:
        todo.append("The conformance harness rejected the module; fix the cause:\n" +
                    json.dumps(failures[:3], indent=2, default=str))
    if want_main:
        todo.append("Add main() as described above.")
    return f"""

A deterministic compiler has already translated this specification into the module
below. Keep every translated method exactly as it is and keep its conventions: each
operation Op has a public op() and a _plan_op() that returns (changes, outputs,
effects) without changing anything and raises _NoCase when no case applies; values
inside the module use frozenset, Seq, tuple, int, bool and str.

{chr(10).join(todo)}

<compiled_module>
{result.code}
</compiled_module>

Reply with the complete module."""


def compile_generate(spec_path, out_path, *, fallback=None, max_rounds=4, runs=40,
                     steps=25, seed=0, log=print, dialect=None, optimize_code=False) -> dict:
    """Translate the spec with the deterministic compiler. Operations it can't
    translate (and a %% driver: main()) go to the fallback LLM backend, if any (a
    backend, or a function that makes one); the conformance checker verifies the
    result either way."""
    from .compiler import Untranslatable, compile_spec
    spec_path = Path(spec_path)
    out_path = Path(out_path)
    spec_text = spec_path.read_text(encoding="utf-8")
    dialect = dialect_for(spec_path, dialect)
    spec = load_spec(spec_text, dialect)
    if spec.state is None:
        raise SystemExit("error: no state schema found (no operation uses Delta or Xi)")
    try:
        result = compile_spec(spec, spec_path.name)
    except Untranslatable as e:
        raise SystemExit(f"error: the compiler can't translate this spec: {e.args[0]}")
    for line in result.summary().splitlines():
        log("  " + line)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    spec_copy = out_path.with_suffix(".oz" if dialect == "objectz" else ".z")
    if spec_copy.resolve() != spec_path.resolve():
        spec_copy.write_text(spec_text, encoding="utf-8")
    out_path.write_text(result.code, encoding="utf-8")
    want_main = bool(spec.driver)
    info = {"compiled": result.translated, "gaps": [g.text() for g in result.gaps],
            "notes": result.notes}
    report = {"ok": False}
    if result.complete:
        log(f"compiled every operation; wrote {out_path}; running the conformance harness")
        report = run_checker(spec_copy, out_path, runs, steps, seed)
        if report.get("ok"):
            log(f"  PASS ({steps_checked(report)} steps checked)")
        else:
            for f in report.get("failures", [])[:3]:
                log(f"  FAIL [{f.get('kind')}] {f.get('message')}")
    llm_needed = not result.complete or not report.get("ok") or want_main
    if not llm_needed or fallback is None:
        if want_main:
            log("  note: the spec's %% driver: asks for a main(), which the compiler can't "
                "write; use --fallback claude or ollama to have the LLM add it")
        if not result.complete:
            log(f"  {len(result.gaps)} part(s) left as stubs; use --fallback claude or "
                "ollama to have the LLM write them")
        write_test(spec_copy, out_path)
        report.update(info, rounds=0, llm=False)
        if optimize_code and report.get("ok"):
            if fallback is None:
                log("  --optimize needs an LLM: use --fallback claude or ollama; skipped")
            else:
                if not hasattr(fallback, "complete"):
                    fallback = fallback()
                report["optimize"] = optimize(spec_copy, out_path, fallback, runs=runs,
                                              steps=steps, seed=seed, log=log,
                                              keep_main=want_main)
        return report
    if not hasattr(fallback, "complete"):
        fallback = fallback()  # a factory: the backend is made only when it is needed
    log(f"handing the module to {fallback.model} for: " + ", ".join(
        (["the untranslated parts"] if result.gaps else []) +
        (["the checker failures"] if result.complete and not report.get("ok") else []) +
        (["main()"] if want_main else [])))
    extra = compiled_prompt(result, None if report.get("ok") else report.get("failures"),
                            want_main)
    rep = generate(spec_path, out_path, max_rounds=max_rounds, runs=runs, steps=steps,
                   seed=seed, backend=fallback, log=log, dialect=dialect, prompt_extra=extra)
    rep.update(info, llm=True)
    if optimize_code and rep.get("ok"):
        rep["optimize"] = optimize(spec_copy, out_path, fallback, runs=runs, steps=steps,
                                   seed=seed, log=log, keep_main=want_main)
    return rep


# -- --optimize: a faster version from the LLM, kept only if it behaves the same -----------

def optimize_prompt(spec_text: str, code: str) -> str:
    return f"""Below is a Z specification and a Python module that implements it correctly: it
passes the conformance harness. Make the module faster without changing its behaviour.

Every public method must give exactly the same results as now for every input and
state: the same outputs, the same refusals (PreconditionError, raised before any change),
the same abstract_state(). Where the spec leaves a choice open, keep the choice the module
makes now, because your version is compared with this one call by call on many random
and boundary inputs. Keep the class names, method names and parameters, CONSTANTS, the
PreconditionError class and the abstract view returned by abstract_state(); you may change
anything inside them (concrete data structures, caching, closed forms instead of searches,
fewer copies). Keep main() and the __main__ guard, if there are any, unchanged.
Standard library only.

<specification>
{spec_text}
</specification>

<module>
{code}
</module>

Reply with the complete faster module in one ```python block."""


def optimize(spec_path, code_path, backend, *, max_rounds=3, runs=40, steps=25, seed=0,
             min_speedup=1.1, log=print, keep_main=False) -> dict:
    """Asks the backend for a faster version of the passing module at code_path. A
    candidate is kept only if it passes the conformance checker, behaves exactly like the
    module on the same random operation sequences (three seeds, twice the usual size),
    and spends at most 1/min_speedup of the time in its operations. Otherwise the module
    is left as it was. Returns what happened."""
    spec_path, code_path = Path(spec_path), Path(code_path)
    base_code = code_path.read_text(encoding="utf-8")
    work = code_path.parent / ".optimize"
    work.mkdir(exist_ok=True)
    base = work / f"{code_path.stem}_base.py"
    cand = work / f"{code_path.stem}_candidate.py"
    base.write_text(base_code, encoding="utf-8")
    messages = [{"role": "user", "content": optimize_prompt(
        spec_path.read_text(encoding="utf-8"), base_code)}]
    try:
        return _optimize_rounds(spec_path, code_path, backend, base, cand, messages,
                                max_rounds, runs, steps, seed, min_speedup, log, keep_main)
    finally:
        shutil.rmtree(work, ignore_errors=True)


def _optimize_rounds(spec_path, code_path, backend, base, cand, messages, max_rounds, runs,
                     steps, seed, min_speedup, log, keep_main):
    info = {"optimized": False, "rounds": 0, "speedup": None}
    for rnd in range(1, max_rounds + 1):
        info["rounds"] = rnd
        log(f"optimize round {rnd}: asking {backend.model} for a faster version")
        text, content = backend.complete(messages, log)
        messages.append({"role": "assistant", "content": content})
        code = extract_code(text)
        if code is None:
            messages.append({"role": "user", "content":
                             "Reply with the complete module in one ```python block."})
            continue
        if keep_main and not has_main(code):
            log("  main() is missing; asking again")
            messages.append({"role": "user", "content": "Keep main() and the "
                             "if __name__ == \"__main__\": main() guard unchanged. Reply "
                             "with the complete module."})
            continue
        cand.write_text(code, encoding="utf-8")
        rep = run_checker(spec_path, cand, runs, steps, seed + rnd)
        if not rep.get("ok"):
            for f in rep.get("failures", [])[:3]:
                log(f"  FAIL [{f.get('kind')}] {f.get('message')}")
            messages.append({"role": "user", "content": repair_prompt(rep) +
                             "\nKeep it at least as fast, and keep the behaviour of the "
                             "original module."})
            continue
        t_base = t_cand = 0.0
        diff = None
        for k in range(3):
            cmp = run_compare(spec_path, base, cand, runs * 2, steps * 2, seed + 100 * rnd + k)
            if not cmp.get("ok"):
                diff = cmp
                break
            t_base += cmp.get("time_base", 0.0)
            t_cand += cmp.get("time_other", 0.0)
        if diff is not None:
            what = diff.get("difference") or (diff.get("failures") or [{}])[0]
            log(f"  behaves differently from the compiled module: "
                f"{json.dumps(what, default=str)[:300]}")
            messages.append({"role": "user", "content":
                             "Your version passes the harness but behaves differently from "
                             "the original module on the same calls (the first difference "
                             "is below). Keep exactly the original behaviour, including the "
                             "choices it makes where the spec allows several. Reply with "
                             "the complete module.\n\n" +
                             json.dumps(what, indent=2, default=str)})
            continue
        speedup = t_base / t_cand if t_cand > 0 else float("inf")
        info["speedup"] = round(speedup, 2)
        if speedup >= min_speedup:
            code_path.write_text(code, encoding="utf-8")
            log(f"  same behaviour and {speedup:.1f}x faster in its operations "
                f"({t_base * 1000:.1f} ms -> {t_cand * 1000:.1f} ms); kept it")
            info["optimized"] = True
            return info
        log(f"  same behaviour but not faster ({speedup:.2f}x)")
        messages.append({"role": "user", "content":
                         f"Your version behaves the same but is not faster: the original "
                         f"spent {t_base * 1000:.1f} ms in its operations and yours "
                         f"{t_cand * 1000:.1f} ms on the same calls. Find where the time "
                         f"goes and make it faster. Reply with the complete module."})
    log("  no faster version found; kept the compiled module")
    return info
