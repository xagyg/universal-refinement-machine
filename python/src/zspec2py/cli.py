"""Command line: zspec2py parse|check|compare|generate."""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

from .lexer import ZSyntaxError


def main(argv=None):
    ap = argparse.ArgumentParser(prog="zspec2py",
                                 description="Turn ASCII Z specifications into checked Python.")
    sub = ap.add_subparsers(dest="cmd", required=True)

    p = sub.add_parser("parse", help="parse a spec and show the interface it implies")
    p.add_argument("spec")
    p.add_argument("--dialect", choices=["z", "objectz"],
                   help="spec language (default: objectz for .oz files, else z)")

    c = sub.add_parser("check", help="check a Python implementation against a spec")
    c.add_argument("spec")
    c.add_argument("impl")
    c.add_argument("--runs", type=int, default=40)
    c.add_argument("--steps", type=int, default=25)
    c.add_argument("--seed", type=int, default=0)
    c.add_argument("--pool", type=int, default=4, help="atoms per given set")
    c.add_argument("--json", action="store_true")
    c.add_argument("--dialect", choices=["z", "objectz"],
                   help="spec language (default: objectz for .oz files, else z)")

    m = sub.add_parser("compare", help="run two implementations side by side on the same "
                                       "random calls and report the first difference")
    m.add_argument("spec")
    m.add_argument("base")
    m.add_argument("other")
    m.add_argument("--runs", type=int, default=60)
    m.add_argument("--steps", type=int, default=30)
    m.add_argument("--seed", type=int, default=0)
    m.add_argument("--pool", type=int, default=4, help="atoms per given set")
    m.add_argument("--json", action="store_true")
    m.add_argument("--dialect", choices=["z", "objectz"],
                   help="spec language (default: objectz for .oz files, else z)")

    g = sub.add_parser("generate", help="write a Python implementation (compiled, or with an LLM)")
    g.add_argument("--backend", default="compile", choices=["compile", "claude", "ollama"],
                   help="compile (default): the deterministic compiler translates what "
                        "it can, and --fallback writes the rest; claude or ollama: an LLM "
                        "writes the whole module")
    g.add_argument("--fallback", default="ollama", choices=["claude", "ollama", "none"],
                   help="with --backend compile: the LLM for the parts the compiler can't "
                        "translate and for a %%%% driver: main() (default ollama; none "
                        "leaves them as stubs)")
    g.add_argument("--optimize", action="store_true",
                   help="with --backend compile: ask the --fallback LLM for a faster "
                        "version, kept only if it passes the checker and behaves exactly "
                        "like the compiled module on the same random and boundary calls")
    g.add_argument("--model", help="model name (default: claude-opus-5-5, or qwen3-coder "
                                    "for ollama)")
    g.add_argument("--ollama-url", help="Ollama server (default: $OLLAMA_HOST or "
                                        "http://localhost:11434)")
    g.add_argument("--num-ctx", type=int, default=32768,
                   help="Ollama context window in tokens (default 32768)")
    g.add_argument("--temperature", type=float, default=0.2,
                   help="Ollama temperature for round 1 (default 0.2); each repair round "
                        "adds 0.2, up to 0.8")
    g.add_argument("spec")
    g.add_argument("-o", "--out", help="output .py path (default: next to the spec)")
    g.add_argument("--rounds", type=int, default=4, help="max generate/repair rounds")
    g.add_argument("--effort", default="high", choices=["low", "medium", "high", "xhigh", "max"])
    g.add_argument("--runs", type=int, default=40)
    g.add_argument("--steps", type=int, default=25)
    g.add_argument("--seed", type=int, default=0)
    g.add_argument("--dialect", choices=["z", "objectz"],
                   help="spec language (default: objectz for .oz files, else z)")

    a = ap.parse_args(argv)
    try:
        if a.cmd == "parse":
            from .generator import interface_text, precondition_notes
            from .spec import load_spec_file
            spec = load_spec_file(a.spec, a.dialect)
            print(f"given sets: {', '.join(spec.given) or '-'}")
            for ft, cs in spec.freetypes.items():
                print(f"free type {ft}: {' | '.join(cs)}")
            print(f"state: {spec.state.name if spec.state else '-'}")
            print(f"init:  {spec.init.name if spec.init else '-'}")
            print(f"operations: {', '.join(o.name for o in spec.operations) or '-'}")
            if spec.driver:
                print("driver: " + spec.driver.replace("\n", "\n        "))
            print()
            if spec.state:
                print(interface_text(spec))
                print("\npreconditions:\n" + precondition_notes(spec))
            return 0
        if a.cmd == "check":
            from .checker import check_file
            rep = check_file(a.spec, a.impl, runs=a.runs, steps=a.steps, seed=a.seed,
                             pool=a.pool, dialect=a.dialect)
            print(rep.to_json() if a.json else rep.summary())
            return 0 if rep.ok else 1
        if a.cmd == "compare":
            import json
            from .checker import compare_files
            res = compare_files(a.spec, a.base, a.other, runs=a.runs, steps=a.steps,
                                seed=a.seed, pool=a.pool, dialect=a.dialect)
            if a.json:
                print(json.dumps(res, indent=2, default=str))
            else:
                if res["same"]:
                    print(f"SAME on {res['steps']} steps")
                else:
                    print("DIFFERENT" if res.get("difference") else "could not compare")
                    if res.get("difference"):
                        d = res["difference"]
                        print(f"  step {d['step']}:\n    {a.base}: {d['base']}\n"
                              f"    {a.other}: {d['other']}")
                for f in res.get("failures", []):
                    print(f"- [{f.get('kind')}] {a.other}: {f.get('message')}")
                tb, to = res.get("time_base", 0.0), res.get("time_other", 0.0)
                if to:
                    print(f"time in operations: {tb * 1000:.1f} ms vs {to * 1000:.1f} ms "
                          f"({tb / to:.2f}x)")
            return 0 if res["ok"] else 1
        if a.cmd == "generate":
            from .generator import (MODEL, ClaudeBackend, OllamaBackend, compile_generate,
                                    generate)
            out = Path(a.out) if a.out else Path(a.spec).with_suffix(".py")

            def make_backend(name):
                if name == "ollama":
                    return OllamaBackend(a.model or "qwen3-coder", a.ollama_url, a.num_ctx,
                                         temperature=a.temperature)
                return ClaudeBackend(model=a.model or MODEL, effort=a.effort)
            log = lambda m: print(m, file=sys.stderr)  # noqa: E731
            if a.backend == "compile":
                fallback = None if a.fallback == "none" else \
                    (lambda: make_backend(a.fallback))  # made only if it is needed
                rep = compile_generate(a.spec, out, fallback=fallback, max_rounds=a.rounds,
                                       runs=a.runs, steps=a.steps, seed=a.seed,
                                       dialect=a.dialect, log=log, optimize_code=a.optimize)
            else:
                if a.optimize:
                    log("note: --optimize works with --backend compile only; ignored")
                rep = generate(a.spec, out, max_rounds=a.rounds, runs=a.runs, steps=a.steps,
                               seed=a.seed, backend=make_backend(a.backend),
                               dialect=a.dialect, log=log)
            status = "PASSES" if rep.get("ok") else "still FAILS"
            how = ("with no LLM rounds" if rep.get("llm") is False
                   else f"after {rep['rounds']} round(s)")
            print(f"{out} {status} the spec {how}; "
                  f"test: {out.with_name('test_' + out.name)}")
            return 0 if rep.get("ok") else 1
    except ZSyntaxError as e:
        print(f"syntax error: {e}", file=sys.stderr)
        return 2
    return 0
