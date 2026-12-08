"""Generate a Python implementation of a Z spec with Claude or a local Ollama model, then check it with
the conformance checker and feed failures back until it passes."""
from __future__ import annotations

import json
import os
import re
import subprocess
import sys
from pathlib import Path

from .spec import Spec, load_spec, snake, strip_decoration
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

Outputs that the case taken leaves unconstrained (e.g. date! in an error branch of a
schema disjunction such as (FindBirthday and Success) or NotKnown): leave the key out of
the returned dict or set it to None. Never invent an element of a given set; a program
only has the elements it received as inputs or holds in its state."""


def interface_text(spec: Spec) -> str:
    st = spec.state
    lines = [f"class {st.name}:"]
    init_in = spec.init.inputs() if spec.init else []
    params = "".join(f", {strip_decoration(n)}" for n, _ in init_in)
    lines.append(f"    def __init__(self{params}):  # establishes "
                 f"{spec.init.name if spec.init else 'the initial state'}")
    for n, t in init_in:
        lines.append(f"        #   input  {strip_decoration(n)} ({n}) : {unparse(t)}")
    lines.append("    def abstract_state(self) -> dict:  # keys and Z types:")
    for n, t in st.decls:
        lines.append(f"        #   {n!r}: {unparse(t)}")
    for op in spec.operations:
        params = ", ".join(f"{strip_decoration(n)}" for n, _ in op.inputs())
        sig = f"    def {snake(op.name)}(self{', ' + params if params else ''})"
        outs = op.outputs()
        ret = ("dict with keys " + ", ".join(repr(strip_decoration(n)) for n, _ in outs)
               + (" (omit a key when the case taken leaves it unconstrained)"
                  if len(outs) > 1 else "")
               if outs else "None")
        lines.append(f"{sig}  # implements {op.name}; returns {ret}")
        for n, t in op.inputs():
            lines.append(f"        #   input  {strip_decoration(n)} ({n}) : {unparse(t)}")
        for n, t in outs:
            lines.append(f"        #   output {strip_decoration(n)!r} ({n}) : {unparse(t)}")
    text = "\n".join(lines)
    if spec.constants:
        text = ("CONSTANTS = {...}  # module-level dict with a value for each axiomatic "
                "constant, satisfying its predicate:\n" +
                "\n".join(f"#   {n!r}: {unparse(t)}" for n, t in spec.constants) +
                "\n\n" + text)
    return text


def precondition_notes(spec: Spec) -> str:
    from .checker import explicit_pre
    from .unparse import conjuncts
    inv = tuple(conjuncts(spec.state.pred))
    out = []
    after = lambda op: {n + "'" for n in spec.state.var_names} | {n for n, _ in op.outputs()}
    for op in spec.operations:
        pre = explicit_pre(op.pred, after(op), inv)
        out.append(f"- {op.name}: explicit precondition (raise PreconditionError when false) "
                   f"is: {unparse(pre)}" if pre != ("bool", True) else
                   f"- {op.name}: total, never raise PreconditionError")
    return "\n".join(out)


def first_prompt(spec: Spec, spec_text: str) -> str:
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


class OllamaBackend:
    """A local model served by Ollama (POST /api/chat). Standard library only."""

    def __init__(self, model="qwen3-coder", url=None, num_ctx=32768, timeout=1800):
        self.model = model
        self.url = (url or os.environ.get("OLLAMA_HOST") or "http://localhost:11434").rstrip("/")
        if not self.url.startswith(("http://", "https://")):
            self.url = "http://" + self.url
        # OLLAMA_HOST is often a bind address like 0.0.0.0 with no port
        self.url = self.url.replace("//0.0.0.0", "//127.0.0.1")
        if not re.search(r":\d+$", self.url):
            self.url += ":11434"
        self.num_ctx, self.timeout = num_ctx, timeout

    def complete(self, messages, log):
        import urllib.error
        import urllib.request
        body = {
            "model": self.model,
            "messages": [{"role": "system", "content": SYSTEM_PROMPT}] + messages,
            "stream": False,
            "options": {"num_ctx": self.num_ctx, "temperature": 0.2},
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
             effort="high", client=None, backend=None, log=print) -> dict:
    """A '%% driver:' annotation in the spec also asks for a main()."""
    spec_path = Path(spec_path)
    out_path = Path(out_path)
    spec_text = spec_path.read_text(encoding="utf-8")
    spec = load_spec(spec_text)
    if spec.state is None:
        raise SystemExit("error: no state schema found (no operation uses Delta or Xi)")
    if backend is None:
        backend = ClaudeBackend(client=client, effort=effort)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    spec_copy = out_path.with_suffix(".z")
    if spec_copy.resolve() != spec_path.resolve():
        spec_copy.write_text(spec_text, encoding="utf-8")

    want_main = bool(spec.driver)
    prompt = first_prompt(spec, spec_text) + (driver_prompt(spec) if want_main else "")
    if want_main:
        log("  with a main() from the spec's driver annotation")
    messages = [{"role": "user", "content": prompt}]
    report = {"ok": False}
    for rnd in range(1, max_rounds + 1):
        log(f"round {rnd}: asking {backend.model} for an implementation")
        text, content = backend.complete(messages, log)
        code = extract_code(text)
        messages.append({"role": "assistant", "content": content})
        if code is None:
            log("  no python block in the reply; asking again")
            messages.append({"role": "user", "content":
                             "Reply with the complete module in one ```python block."})
            continue
        out_path.write_text(code, encoding="utf-8")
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
            log(f"  PASS ({report.get('stats', {}).get('steps_checked', 0)} steps checked)")
            break
        for f in report.get("failures", [])[:3]:
            log(f"  FAIL [{f.get('kind')}] {f.get('message')}")
            for line in (f.get("failed") or [])[:3]:
                log(f"       {line}")
        messages.append({"role": "user", "content": repair_prompt(report)})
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
