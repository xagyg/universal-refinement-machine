"""Conformance checker: drives a Python implementation with random operation
sequences and checks every step against the Z specification.

Per step it checks
  * the abstract state satisfies the state schema (declarations + invariant)
  * if the operation returned normally: the operation schema's predicate holds
    for (before state, inputs, after state, outputs)
  * if it raised PreconditionError: the operation's explicit precondition is
    false, and the state was left unchanged
Init is checked against the initial state.
"""
from __future__ import annotations

import importlib.util
import json
import random
import sys
import traceback
from dataclasses import dataclass, field
from pathlib import Path

from .evaluator import (CrossType, Env, FiniteType, FunType, IntType, PowerType, SeqType,
                        Undefined, Unevaluable, ZType, as_set, evaluate, from_py, holds,
                        member, show, to_py_typed)
from .spec import Schema, Spec, free_names, load_spec, snake, strip_decoration
from .unparse import conjuncts, unparse


@dataclass
class Report:
    ok: bool = True
    failures: list = field(default_factory=list)
    warnings: list = field(default_factory=list)
    stats: dict = field(default_factory=dict)

    def fail(self, kind, message, **detail):
        self.ok = False
        key = (kind, detail.get("operation"))
        if any((f["kind"], f.get("operation")) == key for f in self.failures):
            return
        self.failures.append({"kind": kind, "message": message, **detail})

    def warn(self, msg):
        if msg not in self.warnings:
            self.warnings.append(msg)

    def summary(self) -> str:
        lines = ["PASS" if self.ok else f"FAIL ({len(self.failures)} problem(s))"]
        for k, v in self.stats.items():
            lines.append(f"  {k}: {v}")
        for f in self.failures:
            lines.append(f"- [{f['kind']}] {f['message']}")
            for key in ("operation", "inputs", "before", "after", "outputs", "failed",
                        "trace", "error"):
                if key in f and f[key] not in (None, [], {}):
                    val = f[key]
                    if isinstance(val, list):
                        val = "\n      ".join(map(str, val))
                    lines.append(f"    {key}: {val}")
        for w in self.warnings:
            lines.append(f"! {w}")
        return "\n".join(lines)

    def to_json(self):
        return json.dumps({"ok": self.ok, "failures": self.failures,
                           "warnings": self.warnings, "stats": self.stats}, indent=2,
                          default=str)


# -- helpers ---------------------------------------------------------------------

def load_module(path: Path):
    spec = importlib.util.spec_from_file_location(path.stem + "_under_test", path)
    mod = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = mod
    spec.loader.exec_module(mod)
    return mod


TRUE = ("bool", True)


def explicit_pre(pred, after_names, drop=()):
    """Over-approximate the precondition: drop atoms mentioning after-state or outputs
    (and any atom listed in drop)."""
    k = pred[0]
    if k in ("and", "or"):
        a = explicit_pre(pred[1], after_names, drop)
        b = explicit_pre(pred[2], after_names, drop)
        if k == "and":
            return b if a == TRUE else a if b == TRUE else ("and", a, b)
        return TRUE if TRUE in (a, b) else ("or", a, b)
    if pred in drop or free_names(pred) & after_names:
        return TRUE
    return pred


def failing_conjuncts(pred, env, limit=6):
    if pred[0] == "or":
        out = []
        for side in (pred[1], pred[2]):
            out.append("one alternative fails at: " +
                       "; ".join(failing_conjuncts(side, env, limit)))
        return out
    bad = []
    for c in conjuncts(pred):
        try:
            if not holds(c, env):
                bad.append(unparse(c))
        except (Unevaluable, Undefined) as e:
            bad.append(f"{unparse(c)}  (could not evaluate: {e})")
        if len(bad) >= limit:
            break
    return bad


def given_set_hint(v, ty, spec):
    from .evaluator import spec_bool_type
    if ty[0] == "name" and ty[1] == spec_bool_type(spec):
        return f"{ty[1]} values must be Python booleans: TRUE is True, FALSE is False"
    if ty[0] == "name" and ty[1] in spec.given:
        return (f"{ty[1]} is a given set: its elements are opaque, so a program cannot make "
                f"one up; it can only return elements it received as inputs or stored in "
                f"the state. If this case of the schema does not constrain the output, "
                f"leave the key out (or set it to None) instead of inventing a value.")
    return None


def show_state(d):
    return {k: show(v) for k, v in d.items()}


class Checker:
    def __init__(self, spec: Spec, module, pool: int = 4, seed: int = 0):
        if spec.state is None:
            raise ValueError("the spec has no state schema (no operation uses Delta or Xi)")
        self.spec = spec
        self.mod = module
        self.rng = random.Random(seed)
        self.universe = {g: [f"{g}_{i}" for i in range(1, pool + 1)] for g in spec.given}
        self.report = Report()
        self.state_vars = spec.state.var_names
        self.refusal = getattr(module, "PreconditionError", None)
        self.consts = {}

    # environment
    def env(self, bindings):
        return Env(self.spec, {**self.consts, **bindings}, self.universe)

    def setup_constants(self):
        if not self.spec.constants:
            return True
        raw = getattr(self.mod, "CONSTANTS", None)
        if not isinstance(raw, dict):
            self.report.fail("constants", "module must define CONSTANTS = {...} for: "
                             + ", ".join(n for n, _ in self.spec.constants))
            return False
        self.consts = {k: from_py(v) for k, v in raw.items()}
        env = self.env({})
        for decls, pred in self.spec.axdefs:
            for n, t in decls:
                if n not in self.consts:
                    self.report.fail("constants", f"CONSTANTS is missing {n!r}")
                    return False
                if not self._member(self.consts[n], t, env):
                    self.report.fail("constants", f"constant {n} = {show(self.consts[n])} "
                                     f"is not in {unparse(t)}")
            if not self._holds(pred, env, "axiomatic definition"):
                self.report.fail("constants", "constants violate the axiomatic definition",
                                 failed=failing_conjuncts(pred, env))
        return self.report.ok

    def _holds_some(self, pred, env, omitted, types):
        """Omitting an output is fine only if the case taken leaves it unconstrained:
        the predicate must hold for EVERY value of the omitted outputs."""
        import itertools
        try:
            domains = []
            for n in omitted:
                t = evaluate(types[n], env)
                domains.append(t.enumerate() if isinstance(t, ZType) else sorted(as_set(t), key=repr))
            for combo in itertools.product(*domains):
                b = dict(zip(omitted, combo))
                if not self._holds(pred, env.child(b), "operation"):
                    vals = ", ".join(f"{k} = {show(v)}" for k, v in b.items())
                    return False, [f"with {vals} the schema is false at:"] + \
                        failing_conjuncts(pred, env.child(b))
            return True, []
        except (Unevaluable, Undefined) as e:
            # infinite output type: drop conjuncts that mention the omitted outputs
            self.report.warn(f"omitted outputs {omitted} checked approximately: {e}")
            weak = explicit_pre(pred, set(omitted))
            return self._holds(weak, env, "operation"), failing_conjuncts(weak, env)

    def _member(self, v, ty, env):
        try:
            return member(v, evaluate(ty, env))
        except Unevaluable as e:
            self.report.warn(f"could not check type {unparse(ty)}: {e}")
            return True
        except Undefined:
            return False

    def _holds(self, pred, env, what):
        try:
            return holds(pred, env)
        except Unevaluable as e:
            self.report.warn(f"skipped part of {what}: {e}")
            return True

    def abstract(self, obj):
        st = obj.abstract_state()
        if not isinstance(st, dict):
            raise TypeError("abstract_state() must return a dict")
        missing = set(self.state_vars) - set(st)
        extra = set(st) - set(self.state_vars)
        if missing or extra:
            raise TypeError(f"abstract_state() keys mismatch: missing {sorted(missing)}, "
                            f"unexpected {sorted(extra)}")
        return {k: from_py(st[k]) for k in self.state_vars}

    def check_state(self, st, where, ctx):
        env = self.env(st)
        bad = []
        for n, t in self.spec.state.decls:
            if not self._member(st[n], t, env):
                bad.append(f"{n} = {show(st[n])} is not in {unparse(t)}")
                hint = given_set_hint(st[n], t, self.spec)
                if hint:
                    bad.append(hint)
        if bad:
            self.report.fail("type", f"state has ill-typed variables {where}", failed=bad, **ctx)
            return False
        if not self._holds(self.spec.state.pred, env, "state invariant"):
            self.report.fail("invariant", f"state invariant broken {where}",
                             failed=failing_conjuncts(self.spec.state.pred, env), **ctx)
            return False
        return True

    def init_inputs(self):
        """Random inputs for Init (e.g. s? in InitGame) that satisfy its explicit
        precondition. Returns (Z bindings, Python keyword arguments)."""
        init = self.spec.init
        if init is None or not init.inputs():
            return {}, {}
        after = {n + "'" for n in self.state_vars} | {n for n, _ in init.outputs()}
        pre = explicit_pre(init.pred, after)
        env = self.env({})
        for _ in range(200):
            b = {}
            for n, t in init.inputs():
                b[n] = self.gen(evaluate(t, env.child(b)))
            if self._holds(pre, env.child(b), f"precondition of {init.name}"):
                break
        else:
            self.report.warn(f"could not find inputs satisfying {unparse(pre)}; "
                             f"using unchecked ones")
        py = {strip_decoration(n): to_py_typed(b[n], evaluate(t, env.child(b)))
              for n, t in init.inputs()}
        return b, py

    # random values
    def gen(self, ty, depth=0):
        r = self.rng
        if isinstance(ty, FiniteType):
            return r.choice(ty.elems)
        if isinstance(ty, frozenset):
            if not ty:
                raise Undefined("cannot choose from an empty set")
            return r.choice(sorted(ty, key=repr))
        if isinstance(ty, IntType):
            lo = -3 if ty.lo is None else ty.lo
            return r.randint(lo, lo + 8)
        if isinstance(ty, PowerType):
            n = r.randint(1 if ty.nonempty else 0, 3)
            try:
                base = sorted(as_set(ty.base), key=repr)
                return frozenset(r.sample(base, min(n, len(base))))
            except Unevaluable:
                return frozenset(self.gen(ty.base, depth + 1) for _ in range(n))
        if isinstance(ty, SeqType):
            from .evaluator import Seq
            n = r.randint(1 if ty.kind == "seq1" else 0, 3)
            return Seq(self.gen(ty.base, depth + 1) for _ in range(n))
        if isinstance(ty, CrossType):
            return tuple(self.gen(p, depth + 1) for p in ty.parts)
        if isinstance(ty, FunType):
            if ty.arrow in ("-->", ">->", "-->>", ">->>"):
                keys = as_set(ty.a)
            else:
                keys = {self.gen(ty.a, depth + 1) for _ in range(r.randint(0, 3))}
            return frozenset((k, self.gen(ty.b, depth + 1)) for k in keys)
        raise Unevaluable(f"cannot generate values of {show(ty)}")

    # main loop
    def run(self, runs=30, steps=20):
        rep = self.report
        if not self.setup_constants():
            return rep
        cls = getattr(self.mod, self.spec.state.name, None)
        if cls is None:
            rep.fail("interface", f"module has no class {self.spec.state.name}")
            return rep
        ops = self.spec.operations
        methods = {}
        for op in ops:
            m = snake(op.name)
            if not hasattr(cls, m):
                rep.fail("interface", f"class {cls.__name__} has no method {m}() "
                                      f"for operation {op.name}")
            methods[op.name] = m
        if not rep.ok:
            return rep
        calls = {op.name: 0 for op in ops}
        refusals = {op.name: 0 for op in ops}
        checked = 0
        for run in range(runs):
            trace = []
            init_in, py_init = self.init_inputs()
            call = f"{cls.__name__}({', '.join(f'{k}={v!r}' for k, v in py_init.items())})"
            try:
                obj = cls(**py_init)
                st = self.abstract(obj)
            except Exception as e:
                rep.fail("crash", f"constructing {call} failed",
                         error=traceback.format_exc(limit=3))
                return rep
            trace.append(call)
            ctx = {"trace": [call]}
            if not self.check_state(st, "after initialisation", ctx):
                return rep
            if self.spec.init is not None:
                env = self.env({**init_in, **{n + "'": v for n, v in st.items()}})
                if not self._holds(self.spec.init.pred, env, self.spec.init.name):
                    rep.fail("init", f"{call}: initial state does not satisfy "
                                     f"{self.spec.init.name}",
                             inputs={k: show(v) for k, v in init_in.items()},
                             after=show_state(st),
                             failed=failing_conjuncts(self.spec.init.pred, env))
                    return rep
            for step in range(steps):
                if not ops:
                    break
                op = self.rng.choice(ops)
                if not self.step(obj, op, methods[op.name], st, trace, calls, refusals):
                    break
                st = self.last_state
                checked += 1
            if len(rep.failures) >= 3:
                break
        rep.stats = {"runs": runs, "steps_checked": checked,
                     "calls": calls, "refusals": refusals}
        for op in ops:
            if calls[op.name] and refusals[op.name] == calls[op.name]:
                rep.warn(f"{op.name} refused every call; its success path was never tested")
        return rep

    def step(self, obj, op: Schema, method, st, trace, calls, refusals):
        rep = self.report
        pre_env = self.env(st)
        inputs = {}
        try:
            for n, t in op.inputs():
                inputs[n] = self.gen(evaluate(t, pre_env.child(inputs)))
        except (Unevaluable, Undefined) as e:
            rep.warn(f"could not generate inputs for {op.name}: {e}")
            self.last_state = st
            return True
        py_inputs = {}
        for n, t in op.inputs():
            ty = evaluate(t, pre_env.child(inputs))
            py_inputs[strip_decoration(n)] = to_py_typed(inputs[n], ty)
        call = f"{method}({', '.join(f'{k}={v!r}' for k, v in py_inputs.items())})"
        trace.append(call)
        calls[op.name] += 1
        ctx = {"operation": op.name, "inputs": {k: show(v) for k, v in inputs.items()},
               "before": show_state(st), "trace": list(trace)}
        refused = False
        try:
            out = getattr(obj, method)(**py_inputs)
        except Exception as e:
            if self.refusal is not None and isinstance(e, self.refusal):
                refused = True
                out = None
            else:
                rep.fail("crash", f"{call} raised {type(e).__name__}: {e}",
                         error=traceback.format_exc(limit=3), **ctx)
                return False
        try:
            new = self.abstract(obj)
        except Exception as e:
            rep.fail("crash", f"abstract_state() failed after {call}: {e}", **ctx)
            return False
        ctx["after"] = show_state(new)
        after_names = {n + "'" for n in self.state_vars} | {n for n, _ in op.outputs()}
        if refused:
            refusals[op.name] += 1
            pre = explicit_pre(op.pred, after_names)
            if self._holds(pre, pre_env.child(inputs), f"precondition of {op.name}"):
                rep.fail("refusal", f"{call} raised PreconditionError although the "
                                    f"precondition of {op.name} holds", **ctx)
                return False
            if new != st:
                rep.fail("refusal", f"{call} changed the state before refusing", **ctx)
                return False
            self.last_state = new
            return True
        outs = {}
        omitted = []  # outputs left out (or None): the branch taken must not constrain them
        out_types = dict(op.outputs())
        expected = list(out_types)
        if expected:
            if not isinstance(out, dict):
                rep.fail("interface", f"{call} must return a dict with keys "
                                      f"{[strip_decoration(n) for n in expected]}, got {out!r}",
                         **ctx)
                return False
            unknown = set(out) - {strip_decoration(n) for n in expected}
            if unknown:
                rep.fail("interface", f"{call} returned unexpected keys {sorted(unknown)}; "
                                      f"allowed: {[strip_decoration(n) for n in expected]}",
                         **ctx)
                return False
            for n in expected:
                key = strip_decoration(n)
                if out.get(key) is None:
                    omitted.append(n)
                else:
                    outs[n] = from_py(out[key])
        ctx["outputs"] = {**{k: show(v) for k, v in outs.items()},
                          **{k: "(omitted)" for k in omitted}}
        if not self.check_state(new, f"after {call}", ctx):
            return False
        env = pre_env.child({**inputs, **outs, **{n + "'": v for n, v in new.items()}})
        for n, v in outs.items():
            t = out_types[n]
            if not self._member(v, t, env):
                msg = (f"{call} returned {strip_decoration(n)!r} = {show(v)}, which is not "
                       f"in its declared type {unparse(t)} (output {n})")
                hint = given_set_hint(v, t, self.spec)
                rep.fail("type", msg, failed=[f"{n} = {show(v)} notin {unparse(t)}"]
                         + ([hint] if hint else []), **ctx)
                return False
        if omitted:
            ok, detail = self._holds_some(op.pred, env, omitted, out_types)
            if not ok:
                names = ", ".join(repr(strip_decoration(n)) for n in omitted)
                rep.fail("postcondition", f"{call} omitted {names}, but the case it is in "
                                          f"({op.name}) requires a specific value for it",
                         failed=detail, **ctx)
                return False
        elif not self._holds(op.pred, env, op.name):
            rep.fail("postcondition", f"{call} does not satisfy {op.name}",
                     failed=failing_conjuncts(op.pred, env), **ctx)
            return False
        self.last_state = new
        return True


def check(spec: Spec, module, runs=30, steps=20, seed=0, pool=4) -> Report:
    return Checker(spec, module, pool=pool, seed=seed).run(runs=runs, steps=steps)


def check_file(spec_path, impl_path, **kw) -> Report:
    spec = load_spec(Path(spec_path).read_text(encoding="utf-8"))
    try:
        mod = load_module(Path(impl_path))
    except Exception:
        r = Report()
        r.fail("import", f"could not import {impl_path}", error=traceback.format_exc(limit=4))
        return r
    return check(spec, mod, **kw)
