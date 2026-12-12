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
import math
import random
import sys
import time
import traceback
from dataclasses import dataclass, field
from pathlib import Path

from . import evaluator
from .evaluator import (HEAP, HEAP2, ClassType, CrossType, Env, FiniteType, FunType, IntType,
                        ObjRef, PowerType, Seq, SeqType, Undefined, Unevaluable, ZType, as_set,
                        evaluate, from_py, holds, member, show, to_py_typed)
from .spec import (Schema, Spec, free_names, load_spec, load_spec_file, py_param, snake,
                   strip_decoration)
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
            for key in ("operation", "inputs", "before", "after", "outputs", "objects",
                        "failed", "trace", "error"):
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


def _mentions_after_object(pred):
    """An attribute after the operation (a.x') or a promoted operation's after state."""
    if not isinstance(pred, tuple) or not pred:
        return False
    if pred[0] == "dot" and pred[2].endswith("'"):
        return True
    return any(_mentions_after_object(c) for c in pred[1:] if isinstance(c, tuple))


def explicit_pre(pred, after_names, drop=()):
    """Over-approximate the precondition: drop atoms mentioning after-state or outputs
    (and any atom listed in drop). A promoted operation a.Op contributes its own
    precondition."""
    k = pred[0]
    if k == "promote":
        return pred if pred[2] == "INIT" else ("promote", pred[1], pred[2], True)
    if k == "dist":
        body = explicit_pre(pred[3], after_names, drop)
        return TRUE if body == TRUE else ("dist", pred[1], pred[2], body)
    if k in ("and", "or"):
        a = explicit_pre(pred[1], after_names, drop)
        b = explicit_pre(pred[2], after_names, drop)
        if k == "and":
            return b if a == TRUE else a if b == TRUE else ("and", a, b)
        return TRUE if TRUE in (a, b) else ("or", a, b)
    if pred in drop or free_names(pred) & after_names or _mentions_after_object(pred):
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
                hint = expected_value(c, env)
                if hint:
                    bad.append(hint)
        except (Unevaluable, Undefined) as e:
            bad.append(f"{unparse(c)}  (could not evaluate: {e})")
        if len(bad) >= limit:
            break
    return bad


def expected_value(c, env):
    """For a false conjunct 'x! = e' or "x' = e" (either way round), say what the spec
    expected x to be and what it actually was, so a long expression need not be worked
    out by hand. None when the conjunct has another shape or e can't be evaluated."""
    if c[0] != "rel" or c[1] != "=":
        return None
    for name, expr in ((c[2], c[3]), (c[3], c[2])):
        if name[0] == "name" and name[1].endswith(("!", "'")) and expr[0] != "name":
            try:
                want, got = evaluate(expr, env), evaluate(name, env)
            except (Unevaluable, Undefined):
                return None
            return f"expected {name[1]} = {zshow(want)}, but it is {zshow(got)}"
    return None


def zshow(v) -> str:
    """A value in Z notation, as the spec would write it: <ZERO, CENTS>, {a, b}, a |-> b,
    TRUE; free-type constants and given-set elements are not quoted."""
    if isinstance(v, bool):
        return "TRUE" if v else "FALSE"
    if isinstance(v, Seq):
        return "<" + ", ".join(zshow(x) for x in v) + ">"
    if isinstance(v, frozenset):
        return "{" + ", ".join(sorted(zshow(x) for x in v)) + "}"
    if isinstance(v, tuple):
        if len(v) == 2:
            return f"{zshow(v[0])} |-> {zshow(v[1])}"
        return "(" + ", ".join(zshow(x) for x in v) + ")"
    if isinstance(v, ZType):
        return v.name
    return str(v)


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


class Registry:
    """Object-Z: the implementation's objects, numbered in the order the checker sees
    them (Account#1, Account#2, ...). It keeps them alive, so ids stay unique."""

    def __init__(self):
        self.refs = {}
        self.objs = []

    def ref(self, obj):
        r = self.refs.get(id(obj))
        if r is None:
            r = ObjRef(type(obj).__name__, len(self.objs) + 1, obj)
            self.refs[id(obj)] = r
            self.objs.append(obj)
        return r


def _owns(t):
    if not isinstance(t, tuple) or not t:
        return False
    if t[0] == "prefix" and t[1] == "own":
        return True
    return any(_owns(c) for c in t[1:] if isinstance(c, tuple))


def _refs_in(v):
    if isinstance(v, ObjRef):
        yield v
    elif isinstance(v, (frozenset, tuple)):
        for x in v:
            yield from _refs_in(x)


def show_heap_changes(before, after, skip=()):
    out = []
    for r in sorted(set(before) | set(after), key=lambda r: r.n):
        if r in skip:
            continue
        a, b = before.get(r), after.get(r)
        if a != b:
            out.append(f"{r}: {show_state(a) if a else '(new)'} -> {show_state(b)}")
    return out


def spec_numbers(spec):
    """The numbers written in the spec, each with one either side, and the top of the
    log-scale range for random numbers (ten times the largest, at least 1000)."""
    found, seen = set(), set()

    def walk(x):
        if isinstance(x, tuple):
            if len(x) == 2 and x[0] == "num" and isinstance(x[1], int):
                found.add(x[1])
                return
            for y in x:
                walk(y)
        elif isinstance(x, (list, set, frozenset)):
            for y in x:
                walk(y)
        elif isinstance(x, dict):
            for y in x.values():
                walk(y)
        elif hasattr(x, "__dict__") and id(x) not in seen:
            seen.add(id(x))
            walk(vars(x))

    walk(spec)
    boundaries = sorted({m for n in found for m in (n - 1, n, n + 1)})
    top = max([abs(n) for n in found] + [100]) * 10
    return boundaries, top


class Checker:
    def __init__(self, spec: Spec, module, pool: int = 4, seed: int = 0):
        if spec.state is None:
            raise ValueError("the spec has no state schema (no operation uses Delta or Xi)")
        self.spec = spec
        self.mod = module
        self.rng = random.Random(seed)
        self.boundaries, self.int_top = spec_numbers(spec)
        self.defs = {}  # abbreviations, evaluated once (reset when CONSTANTS are read)
        self.universe = {g: [f"{g}_{i}" for i in range(1, pool + 1)] for g in spec.given}
        self.report = Report()
        self.oz = bool(getattr(spec, "classes", None))
        self.target(spec.state, spec.init, spec.operations)
        self.refusal = getattr(module, "PreconditionError", None)
        self.consts = {}
        self.registry = Registry()
        self.heap = {}
        self.near = set()  # objects the current state refers to
        self.impl_time = 0.0  # seconds spent inside the implementation's operations
        self.last_out, self.last_refused = None, None

    def target(self, state, init, ops):
        """The class (state, Init, operations) being driven."""
        self.cur_state, self.cur_init, self.cur_ops = state, init, ops
        self.state_vars = state.var_names

    # environment
    def env(self, bindings):
        return Env(self.spec, {**self.consts, **bindings}, self.universe, self.defs)

    def setup_constants(self):
        if not self.spec.constants:
            return True
        raw = getattr(self.mod, "CONSTANTS", None)
        if not isinstance(raw, dict):
            self.report.fail("constants", "module must define CONSTANTS = {...} for: "
                             + ", ".join(n for n, _ in self.spec.constants))
            return False
        self.consts = {k: from_py(v) for k, v in raw.items()}
        self.defs = {}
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

    def snapshot(self):
        """Object-Z: the abstract state of every object seen so far (objects found in
        abstract states are added as they turn up)."""
        heap = {}
        i = 0
        while i < len(self.registry.objs):
            obj = self.registry.objs[i]
            r = self.registry.refs[id(obj)]
            i += 1
            cls = self.spec.classes.get(r.cls)
            if cls is None:
                raise TypeError(f"the state holds a {r.cls} object, but the spec has no "
                                f"class {r.cls}")
            st = obj.abstract_state()
            if not isinstance(st, dict):
                raise TypeError(f"{r.cls}.abstract_state() must return a dict")
            names = cls.state.var_names
            missing, extra = set(names) - set(st), set(st) - set(names)
            if missing or extra:
                raise TypeError(f"{r.cls}.abstract_state() keys mismatch: missing "
                                f"{sorted(missing)}, unexpected {sorted(extra)}")
            heap[r] = {k: from_py(st[k]) for k in names}
        return heap

    def abstract(self, obj):
        if self.oz:
            root = self.registry.ref(obj)
            self.heap = self.snapshot()
            return dict(self.heap[root])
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
        for n, t in self.cur_state.decls:
            if not self._member(st[n], t, env):
                bad.append(f"{n} = {show(st[n])} is not in {unparse(t)}")
                hint = given_set_hint(st[n], t, self.spec)
                if hint:
                    bad.append(hint)
        if bad:
            self.report.fail("type", f"state has ill-typed variables {where}", failed=bad, **ctx)
            return False
        if not self._holds(self.cur_state.pred, env, "state invariant"):
            self.report.fail("invariant", f"state invariant broken {where}",
                             failed=failing_conjuncts(self.cur_state.pred, env), **ctx)
            return False
        return True

    def check_objects(self, heap, root, where, ctx):
        """Object-Z: every other object satisfies its class's state schema, and each
        object reached through an 'own' reference has exactly one owner."""
        for r, st in heap.items():
            if r == root:
                continue
            sch = self.spec.classes[r.cls].state
            env = self.env({**st, HEAP: heap})
            bad = [f"{r}.{n} = {show(st[n])} is not in {unparse(t)}"
                   for n, t in sch.decls if not self._member(st[n], t, env)]
            if bad:
                self.report.fail("type", f"object {r} has ill-typed variables {where}",
                                 failed=bad, **ctx)
                return False
            if not self._holds(sch.pred, env, f"invariant of {r.cls}"):
                self.report.fail("invariant", f"invariant of {r} broken {where}",
                                 failed=[f"{r}: {c}" for c in failing_conjuncts(sch.pred, env)],
                                 **ctx)
                return False
        owners = {}
        for r, st in heap.items():
            cls = self.spec.classes[r.cls]
            for n, t in cls.state.decls:
                if _owns(t):
                    for x in set(_refs_in(st[n])):
                        owners.setdefault(x, []).append(f"{r}.{n}")
        for x, who in sorted(owners.items(), key=lambda kv: kv[0].n):
            if len(who) > 1:
                self.report.fail("containment", f"{x} is owned twice {where}: by "
                                 + " and ".join(who), **ctx)
                return False
        return True

    def init_inputs(self, init=None, state_vars=None):
        """Random inputs for Init (e.g. s? in InitGame) that satisfy its explicit
        precondition. Returns (Z bindings, Python keyword arguments)."""
        init = self.cur_init if init is None else init
        state_vars = self.state_vars if state_vars is None else state_vars
        if init is None or not init.inputs():
            return {}, {}
        after = {n + "'" for n in state_vars} | {n for n, _ in init.outputs()}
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
        py = {py_param(n): to_py_typed(b[n], evaluate(t, env.child(b)))
              for n, t in init.inputs()}
        return b, py

    def fresh(self, ty):
        """Object-Z: a new object for an input of class type, made with its class's
        constructor (a subclass's, for poly C)."""
        name = self.rng.choice(sorted(ty.classes()))
        pycls = getattr(self.mod, name, None)
        if pycls is None:
            raise Unevaluable(f"the module has no class {name}")
        cls = self.spec.classes[name]
        _, py = self.init_inputs(cls.init, cls.state.var_names)
        obj = pycls(**py)
        return self.registry.ref(obj)

    # random values
    def gen_int(self, ty, depth):
        """Mostly small numbers, where many bugs live; for an input itself (not a number
        inside a set or sequence) also the spec's own constants and one either side of
        them, and numbers spread on a log scale up to ten times the largest constant, so
        that limits like 999999 and large magnitudes get tested too."""
        r = self.rng
        lo = -3 if ty.lo is None else ty.lo
        roll = r.random() if depth == 0 else 0.0
        if roll >= 0.5:
            if roll < 0.75:
                pool = [n for n in self.boundaries if n >= lo]
                if pool:
                    return r.choice(pool)
            n = int(10 ** r.uniform(0, math.log10(self.int_top)))
            if ty.lo is None and r.random() < 0.5:
                n = -n
            return max(lo, n)
        return r.randint(lo, lo + 8)

    def gen(self, ty, depth=0):
        r = self.rng
        if isinstance(ty, ClassType):
            # mostly objects the state refers to, sometimes any other, sometimes new
            near = sorted({x for x in self.near if ty.contains(x)}, key=lambda x: x.n)
            existing = sorted((x for x in self.heap if ty.contains(x)), key=lambda x: x.n)
            roll = r.random()
            if near and roll < 0.6:
                return r.choice(near)
            if existing and roll < 0.85:
                return r.choice(existing)
            return self.fresh(ty)
        if isinstance(ty, FiniteType):
            return r.choice(ty.elems)
        if isinstance(ty, frozenset):
            if not ty:
                raise Undefined("cannot choose from an empty set")
            return r.choice(sorted(ty, key=repr))
        if isinstance(ty, IntType):
            return self.gen_int(ty, depth)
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
        if not self.oz:
            return self.run_target(runs, steps)
        # Object-Z: each class on its own, in the order written, then the system class
        prev = evaluator.OBJECT_HOOK
        evaluator.OBJECT_HOOK = self.registry_ref
        try:
            # every class's interface first, so one report lists everything missing
            for name, cls in self.spec.classes.items():
                self.interface(name, cls.operations, cls.parents)
            if not rep.ok:
                return rep
            stats = {}
            order = [c for c in self.spec.classes if c != self.spec.system] + [self.spec.system]
            for name in order:
                cls = self.spec.classes[name]
                self.target(cls.state, cls.init, cls.operations)
                self.run_target(runs, steps)
                stats[name] = rep.stats
                if not rep.ok:
                    break
            rep.stats = stats
        finally:
            evaluator.OBJECT_HOOK = prev
        return rep

    def registry_ref(self, obj):
        return self.registry.ref(obj)

    def interface(self, name, ops, parents=()):
        """The implementation's class for a spec class and its operation methods, or
        None after reporting what is missing."""
        rep = self.report
        cls = getattr(self.mod, name, None)
        if not isinstance(cls, type):
            rep.fail("interface", f"module has no class {name}",
                     **({"operation": name} if self.oz else {}))
            return None
        ok = True
        for parent in parents:
            pcls = getattr(self.mod, parent, None)
            if isinstance(pcls, type) and not issubclass(cls, pcls):
                rep.fail("interface", f"class {name} must inherit from {parent}, as the "
                                      f"spec's class {name} does", operation=name)
                ok = False
        methods = {}
        for op in ops:
            m = snake(op.name)
            if not callable(getattr(cls, m, None)):
                rep.fail("interface", f"class {name} has no method {m}() "
                                      f"for operation {op.name}",
                         **({"operation": f"{name}.{op.name}"} if self.oz else {}))
                ok = False
            methods[op.name] = m
        return (cls, methods) if ok else None

    def run_target(self, runs, steps):
        rep = self.report
        found = self.interface(self.cur_state.name, self.cur_ops)
        if found is None:
            return rep
        cls, methods = found
        ops = self.cur_ops
        calls = {op.name: 0 for op in ops}
        refusals = {op.name: 0 for op in ops}
        checked = 0
        for run in range(runs):
            trace = []
            self.registry = Registry()
            self.heap = {}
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
            if self.oz:
                root = self.registry.ref(obj)
                if not self.check_objects(self.heap, root, "after initialisation", ctx):
                    return rep
            init = self.cur_init
            if init is not None:
                env = self.env({**init_in, **{n + "'": v for n, v in st.items()},
                                **({HEAP: self.heap, HEAP2: self.heap} if self.oz else {})})
                if not self._holds(init.pred, env, init.name):
                    rep.fail("init", f"{call}: initial state does not satisfy "
                                     f"{self._label(init.name)}",
                             inputs={k: show(v) for k, v in init_in.items()},
                             after=show_state(st),
                             failed=failing_conjuncts(init.pred, env))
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
                rep.warn(f"{self._label(op.name)} refused every call; its success path was "
                         f"never tested")
        return rep

    def _label(self, name):
        """An operation's name in reports: Class.Op for Object-Z."""
        return f"{self.cur_state.name}.{name}" if self.oz else name

    def step(self, obj, op: Schema, method, st, trace, calls, refusals):
        rep = self.report
        self.last_out, self.last_refused = None, None
        heap = self.heap
        pre_env = self.env({**st, **({HEAP: heap} if self.oz else {})})
        after_names = {n + "'" for n in self.state_vars} | {n for n, _ in op.outputs()}
        inputs = {}
        # Object-Z: objects picked at random rarely meet a precondition such as
        # from? in accts, so usually try a few times for inputs that do
        attempts = 12 if self.oz and self.rng.random() < 0.8 else 1
        self.near = {x for v in st.values() for x in _refs_in(v)}
        try:
            for attempt in range(attempts):
                inputs = {}
                for n, t in op.inputs():
                    inputs[n] = self.gen(evaluate(t, pre_env.child(inputs)))
                if self.oz:
                    self.heap = heap = self.snapshot()  # new objects made for inputs
                    pre_env = self.env({**st, HEAP: heap})
                    pre = explicit_pre(op.pred, after_names)
                    if self._holds(pre, pre_env.child(inputs), f"precondition of {op.name}"):
                        break
        except (Unevaluable, Undefined) as e:
            rep.warn(f"could not generate inputs for {self._label(op.name)}: {e}")
            self.last_state = st
            return True
        py_inputs = {}
        for n, t in op.inputs():
            ty = evaluate(t, pre_env.child(inputs))
            py_inputs[py_param(n)] = to_py_typed(inputs[n], ty)
        shown = {k: (show(self.registry.ref(v)) if self.oz and hasattr(v, "abstract_state")
                     else repr(v)) for k, v in py_inputs.items()}
        call = f"{method}({', '.join(f'{k}={v}' for k, v in shown.items())})"
        if self.oz:
            call = f"{self.registry.ref(obj)}.{call}"
        trace.append(call)
        calls[op.name] += 1
        ctx = {"operation": self._label(op.name),
               "inputs": {k: show(v) for k, v in inputs.items()},
               "before": show_state(st), "trace": list(trace)}
        refused = False
        t0 = time.perf_counter()
        try:
            out = getattr(obj, method)(**py_inputs)
            self.impl_time += time.perf_counter() - t0
        except Exception as e:
            self.impl_time += time.perf_counter() - t0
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
        heap2 = self.heap
        root = self.registry.ref(obj) if self.oz else None
        if self.oz:
            changes = show_heap_changes(heap, heap2, skip={root})
            if changes:
                ctx["objects"] = changes
        self.last_out, self.last_refused = out, refused
        if refused:
            refusals[op.name] += 1
            pre = explicit_pre(op.pred, after_names)
            if self._holds(pre, pre_env.child(inputs), f"precondition of {op.name}"):
                rep.fail("refusal", f"{call} raised PreconditionError although the "
                                    f"precondition of {op.name} holds", **ctx)
                return False
            if new != st or (self.oz and any(heap.get(r) != v for r, v in heap2.items())):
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
        if self.oz and not self.check_objects(heap2, root, f"after {call}", ctx):
            return False
        env = pre_env.child({**inputs, **outs, **{n + "'": v for n, v in new.items()},
                             **({HEAP2: heap2} if self.oz else {})})
        env.touched = set()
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
            rep.fail("postcondition", f"{call} does not satisfy {self._label(op.name)}",
                     failed=failing_conjuncts(op.pred, env), **ctx)
            return False
        if self.oz:
            # the frame: objects the operation did not apply an operation to stay put
            stray = [r for r in sorted(heap, key=lambda r: r.n)
                     if r != root and r in heap2 and heap[r] != heap2[r]
                     and r not in env.touched]
            if stray:
                rep.fail("frame", f"{call} changed {', '.join(map(str, stray))}, but "
                                  f"{self._label(op.name)} applies no operation to "
                                  f"{'it' if len(stray) == 1 else 'them'}", **ctx)
                return False
        self.last_state = new
        return True


def check(spec: Spec, module, runs=30, steps=20, seed=0, pool=4) -> Report:
    return Checker(spec, module, pool=pool, seed=seed).run(runs=runs, steps=steps)


def check_file(spec_path, impl_path, dialect=None, **kw) -> Report:
    spec = load_spec_file(spec_path, dialect)
    try:
        mod = load_module(Path(impl_path))
    except Exception:
        r = Report()
        r.fail("import", f"could not import {impl_path}", error=traceback.format_exc(limit=4))
        return r
    return check(spec, mod, **kw)


# -- comparing two implementations ---------------------------------------------------------

class _Recorder(Checker):
    """A checker that also writes down every step: the call, the state before, whether it
    refused, the outputs and the state after."""

    def __init__(self, *a, **kw):
        super().__init__(*a, **kw)
        self.steps = []

    def step(self, obj, op, method, st, trace, calls, refusals):
        n = len(trace)
        ok = super().step(obj, op, method, st, trace, calls, refusals)
        if len(trace) > n:  # the operation was called
            out = self.last_out
            if isinstance(out, dict):
                out = {k: show(from_py(v)) for k, v in sorted(out.items())}
            after = show_state(self.last_state) if ok else "(stopped: see the checker report)"
            self.steps.append({"call": trace[-1], "before": show_state(st),
                               "refused": self.last_refused, "outputs": out, "after": after})
        return ok


def compare(spec: Spec, base, other, runs=60, steps=30, seed=0, pool=4) -> dict:
    """Drives two implementations with the same random operation sequences (the same seed
    gives the same calls as long as they behave the same) and reports the first step where
    they differ in a refusal, an output or the state after, whether the second one passes
    the checker, and the time each spent in its operations."""
    recs = []
    for mod in (base, other):
        r = _Recorder(spec, mod, pool=pool, seed=seed)
        rep = r.run(runs=runs, steps=steps)
        recs.append((r, rep))
    (ra, repa), (rb, repb) = recs
    diff = None
    for i, (x, y) in enumerate(zip(ra.steps, rb.steps)):
        if x != y:
            diff = {"step": i + 1, "base": x, "other": y}
            break
    else:
        if len(ra.steps) != len(rb.steps):
            i = min(len(ra.steps), len(rb.steps))
            diff = {"step": i + 1, "base": ra.steps[i] if i < len(ra.steps) else "(no more steps)",
                    "other": rb.steps[i] if i < len(rb.steps) else "(no more steps)"}
    return {"ok": repb.ok and diff is None, "same": diff is None, "difference": diff,
            "steps": len(rb.steps), "base_ok": repa.ok,
            "failures": repb.failures[:3],
            "time_base": ra.impl_time, "time_other": rb.impl_time}


def compare_files(spec_path, base_path, other_path, dialect=None, **kw) -> dict:
    spec = load_spec_file(spec_path, dialect)
    mods = []
    for p in (base_path, other_path):
        try:
            mods.append(load_module(Path(p)))
        except Exception:
            return {"ok": False, "same": False, "difference": None, "steps": 0,
                    "failures": [{"kind": "import", "message": f"could not import {p}",
                                  "error": traceback.format_exc(limit=4)}],
                    "time_base": 0.0, "time_other": 0.0}
    return compare(spec, mods[0], mods[1], **kw)
