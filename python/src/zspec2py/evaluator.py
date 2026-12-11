"""Evaluator for Z expressions and predicates over finite Python values.

Value representation
  integers        int
  given-set atoms str (opaque)
  free-type const str (the constant's name)
  sets/relations  frozenset (relations and functions are sets of 2-tuples)
  sequences       Seq (a tuple subclass; Z sequences are functions 1..n -> T)
  tuples/pairs    tuple
  objects         ObjRef (Object-Z): an opaque reference; the checker's heap maps it
                  to the object's abstract state
Type constructors (P T, A -+> B, seq T, N, given sets...) evaluate to lazy
ZType objects that support membership and, when finite, enumeration.
"""
from __future__ import annotations

import itertools
import weakref
from dataclasses import dataclass, field


# the largest a .. b the evaluator will list; wide random inputs can make one huge
RANGE_LIMIT = 1_000_000


class Unevaluable(Exception):
    """The predicate cannot be decided by finite evaluation (e.g. forall x : N)."""


class Undefined(Exception):
    """An expression is undefined (e.g. applying a function outside its domain)."""


class Seq(tuple):
    def __repr__(self):
        return "<" + ", ".join(map(show, self)) + ">"


@dataclass(frozen=True)
class ObjRef:
    """A reference to an object of an Object-Z class. Equality is identity (n)."""
    cls: str
    n: int
    obj: object = field(default=None, compare=False, hash=False, repr=False)

    def __repr__(self):
        return f"{self.cls}#{self.n}"


# Set by the checker while it runs an Object-Z spec: turns an implementation's object
# into its ObjRef (registering it on first sight).
OBJECT_HOOK = None

HEAP = "@heap"  # env binding: ObjRef -> {variable: value}, before the operation
HEAP2 = "@heap'"  # the same, after the operation


# -- conversions ---------------------------------------------------------------

def from_py(v):
    """Convert an implementation's value to the evaluator's representation."""
    if isinstance(v, bool):
        return v
    if OBJECT_HOOK is not None and hasattr(v, "abstract_state") and not isinstance(v, type):
        return OBJECT_HOOK(v)
    if isinstance(v, dict):
        return frozenset((from_py(k), from_py(x)) for k, x in v.items())
    if isinstance(v, (set, frozenset)):
        return frozenset(from_py(x) for x in v)
    if isinstance(v, Seq):
        return v
    if isinstance(v, list):
        return Seq(from_py(x) for x in v)
    if isinstance(v, tuple):
        return tuple(from_py(x) for x in v)
    return v


def to_py(v):
    """Convert to plain Python values for calling the implementation."""
    if isinstance(v, ObjRef):
        return v.obj
    if isinstance(v, Seq):
        return [to_py(x) for x in v]
    if isinstance(v, frozenset):
        return set(_hashable(to_py(x)) for x in v)
    if isinstance(v, tuple):
        return tuple(to_py(x) for x in v)
    return v


def to_py_typed(v, ty):
    """Convert to Python using the declared type: functions become dicts."""
    if isinstance(ty, FunType) and ty.arrow != "<->" and isinstance(v, frozenset):
        return {_hashable(to_py_typed(k, ty.a)): to_py_typed(x, ty.b) for k, x in v}
    if isinstance(ty, PowerType) and isinstance(v, frozenset):
        return set(_hashable(to_py_typed(x, ty.base)) for x in v)
    if isinstance(ty, SeqType):
        return [to_py_typed(x, ty.base) for x in _to_seq(v)]
    if isinstance(ty, CrossType) and isinstance(v, tuple):
        return tuple(to_py_typed(x, t) for x, t in zip(v, ty.parts))
    return to_py(v)


def _hashable(x):
    if isinstance(x, list):
        return tuple(_hashable(i) for i in x)
    if isinstance(x, set):
        return frozenset(_hashable(i) for i in x)
    if isinstance(x, dict):
        return frozenset(x.items())
    return x


def show(v) -> str:
    if isinstance(v, Seq):
        return repr(v)
    if isinstance(v, frozenset):
        items = sorted((show(x) for x in v))
        return "{" + ", ".join(items) + "}"
    if isinstance(v, tuple):
        if len(v) == 2:
            return f"{show(v[0])} |-> {show(v[1])}"
        return "(" + ", ".join(show(x) for x in v) + ")"
    if isinstance(v, ZType):
        return v.name
    return repr(v) if isinstance(v, str) else str(v)


def as_rel(v):
    if isinstance(v, Seq):
        return frozenset((i + 1, x) for i, x in enumerate(v))
    if isinstance(v, frozenset):
        return v
    if isinstance(v, ZType):
        raise Unevaluable(f"cannot treat infinite set {v.name} as a relation")
    raise Undefined(f"{show(v)} is not a relation")


def as_set(v):
    if isinstance(v, frozenset):
        return v
    if isinstance(v, Seq):
        return as_rel(v)
    if isinstance(v, ZType):
        return frozenset(v.enumerate())
    raise Undefined(f"{show(v)} is not a set")


def zeq(a, b):
    if isinstance(a, Seq) and isinstance(b, frozenset) or \
            isinstance(b, Seq) and isinstance(a, frozenset):
        return as_rel(a) == as_rel(b)
    if isinstance(a, ZType) or isinstance(b, ZType):
        return as_set(a) == as_set(b)
    return a == b


# -- lazy types ----------------------------------------------------------------

class ZType:
    name = "?"
    finite = False

    def contains(self, v) -> bool:
        raise NotImplementedError

    def enumerate(self):
        raise Unevaluable(f"cannot enumerate {self.name}")


class IntType(ZType):
    def __init__(self, lo=None):
        self.lo = lo
        self.name = {None: "Z", 0: "N", 1: "N1"}[lo]

    def contains(self, v):
        return isinstance(v, int) and not isinstance(v, bool) and (self.lo is None or v >= self.lo)


class FiniteType(ZType):
    finite = True

    def __init__(self, name, elems):
        self.name = name
        self.elems = list(elems)

    def contains(self, v):
        return v in self.elems

    def enumerate(self):
        return list(self.elems)


class PowerType(ZType):
    def __init__(self, base, nonempty=False, finite_only=False):
        self.base = base
        self.nonempty = nonempty
        self.name = ("F" if finite_only else "P") + ("1" if nonempty else "") + " " + show(base)
        self.finite = isinstance(base, frozenset) or getattr(base, "finite", False)

    def contains(self, v):
        if isinstance(v, Seq):
            v = as_rel(v)
        if not isinstance(v, frozenset):
            return False
        if self.nonempty and not v:
            return False
        return all(member(x, self.base) for x in v)

    def enumerate(self):
        elems = list(as_set(self.base))
        if len(elems) > 12:
            raise Unevaluable(f"power set of {len(elems)} elements is too large")
        out = []
        for r in range(1 if self.nonempty else 0, len(elems) + 1):
            out.extend(frozenset(c) for c in itertools.combinations(elems, r))
        return out


class CrossType(ZType):
    def __init__(self, parts):
        self.parts = parts
        self.name = " cross ".join(show(p) for p in parts)
        self.finite = all(isinstance(p, frozenset) or getattr(p, "finite", False) for p in parts)

    def contains(self, v):
        return isinstance(v, tuple) and not isinstance(v, Seq) and len(v) == len(self.parts) \
            and all(member(x, p) for x, p in zip(v, self.parts))

    def enumerate(self):
        return [tuple(t) for t in itertools.product(*(as_set(p) for p in self.parts))]


class FunType(ZType):
    def __init__(self, arrow, a, b):
        self.arrow, self.a, self.b = arrow, a, b
        self.name = f"{show(a)} {arrow} {show(b)}"

    def contains(self, v):
        try:
            r = as_rel(v)
        except (Undefined, Unevaluable):
            return False
        if not all(isinstance(p, tuple) and len(p) == 2 and member(p[0], self.a)
                   and member(p[1], self.b) for p in r):
            return False
        if self.arrow == "<->":
            return True
        dom = [p[0] for p in r]
        if len(set(dom)) != len(dom):
            return False  # not functional
        if self.arrow in ("-->", ">->", "-->>", ">->>"):
            if isinstance(self.a, IntType) or set(dom) != set(as_set(self.a)):
                return False  # not total
        if self.arrow in (">->", ">+>", ">->>"):
            rng = [p[1] for p in r]
            if len(set(rng)) != len(rng):
                return False  # not injective
        if self.arrow in ("-->>", ">->>"):
            if {p[1] for p in r} != set(as_set(self.b)):
                return False  # not surjective
        return True


class SeqType(ZType):
    def __init__(self, base, kind="seq"):
        self.base, self.kind = base, kind
        self.name = f"{kind} {show(base)}"

    def contains(self, v):
        if isinstance(v, frozenset):
            dom = sorted(p[0] for p in v if isinstance(p, tuple) and len(p) == 2)
            if len(dom) != len(v) or dom != list(range(1, len(v) + 1)):
                return False
            v = Seq(x for _, x in sorted(v))
        if not isinstance(v, Seq):
            return False
        if self.kind == "seq1" and not v:
            return False
        if self.kind == "iseq" and len(set(v)) != len(v):
            return False
        return all(member(x, self.base) for x in v)


class ClassType(ZType):
    """An Object-Z class used as a type: references to its objects (exactly that class,
    or with poly, the class or any class that inherits from it). It enumerates the
    objects of the heap in scope."""

    def __init__(self, spec, cls, heap=None, poly=False):
        self.spec, self.cls, self.heap, self.poly = spec, cls, heap, poly
        self.name = ("poly " if poly else "") + cls

    def classes(self):
        if not self.poly:
            return {self.cls}
        return {c for c in self.spec.classes if self.cls in ancestors(self.spec, c)}

    def contains(self, v):
        return isinstance(v, ObjRef) and v.cls in self.classes()

    def enumerate(self):
        if self.heap is None:
            raise Unevaluable(f"no objects of {self.cls} in scope")
        return sorted((r for r in self.heap if self.contains(r)), key=lambda r: r.n)


def ancestors(spec, cls):
    """The class and every class it inherits from, directly or not."""
    out, todo = set(), [cls]
    while todo:
        c = todo.pop()
        if c in out or c not in spec.classes:
            continue
        out.add(c)
        todo.extend(spec.classes[c].parents)
    return out


class BoolType(FiniteType):
    """BOOL: matches Python True/False (and only real bools, not 0/1)."""

    def __init__(self):
        super().__init__("BOOL", [False, True])

    def contains(self, v):
        return isinstance(v, bool)


BOOL = BoolType()


def spec_bool_type(spec):
    """Name of the boolean type: a declared free type whose constants are TRUE/FALSE
    (any case), or the built-in BOOL when the spec does not declare its own BOOL."""
    for ft, consts in spec.freetypes.items():
        if sorted(c.lower() for c in consts) == ["false", "true"]:
            return ft
    if "BOOL" not in spec.freetypes and "BOOL" not in spec.given and "BOOL" not in spec.defines:
        return "BOOL"
    return None


def bool_constants(spec, bool_type):
    consts = spec.freetypes.get(bool_type, ["TRUE", "FALSE"])
    return {c: c.lower() == "true" for c in consts}


def member(v, s) -> bool:
    if isinstance(s, ZType):
        return s.contains(v)
    if isinstance(s, Seq):
        s = as_rel(s)
    if isinstance(s, frozenset):
        if isinstance(v, Seq):
            return v in s or any(zeq(v, x) for x in s)
        return v in s
    raise Undefined(f"{show(s)} is not a set")


# -- evaluation ----------------------------------------------------------------

class Env:
    def __init__(self, spec, bindings, universe, defs=None):
        self.spec = spec
        self.b = dict(bindings)
        self.universe = universe  # given set name -> list of atoms
        self.cache = {}
        # abbreviations (x == e) evaluated once and shared by every Env of one check:
        # they depend only on the spec, its constants and the given sets
        self.defs = defs

    touched = None  # Object-Z: set of ObjRefs whose promoted operation held

    def child(self, extra):
        e = Env(self.spec, {**self.b, **extra}, self.universe, self.defs)
        e.cache = self.cache if not any(k in (HEAP, HEAP2) for k in extra) else {}
        e.touched = self.touched
        return e

    def lookup(self, name):
        if name in self.b:
            return self.b[name]
        if name in self.cache:
            return self.cache[name]
        spec = self.spec
        bool_type = spec_bool_type(spec)
        if name in ("N", "N1", "Z"):
            v = IntType({"N": 0, "N1": 1, "Z": None}[name])
        elif name == bool_type:
            v = BOOL
        elif bool_type and name in bool_constants(spec, bool_type):
            v = bool_constants(spec, bool_type)[name]
        elif name in self.universe:
            v = FiniteType(name, self.universe[name])
        elif name in spec.freetypes:
            v = frozenset(spec.freetypes[name])
        elif spec.free_constant(name):
            v = name
        elif name in spec.defines:
            shared = self.defs is not None and HEAP not in self.b
            if shared and name in self.defs:
                v = self.defs[name]
            else:
                v = evaluate(spec.defines[name], self)
                if shared:
                    self.defs[name] = v
        elif name in getattr(spec, "classes", {}):
            v = ClassType(spec, name, self.b.get(HEAP))
        else:
            raise Undefined(f"unknown name {name!r}")
        self.cache[name] = v
        return v


def evaluate(node, env: Env):
    kind = node[0]
    fn = _EVAL.get(kind)
    if fn is None:
        raise Unevaluable(f"unsupported construct {kind!r}")
    return fn(node, env)


def holds(pred, env: Env) -> bool:
    """Evaluate a predicate. Undefined sub-expressions make the atomic predicate false."""
    kind = pred[0]
    if kind == "and":
        return holds(pred[1], env) and holds(pred[2], env)
    if kind == "or":
        return holds(pred[1], env) or holds(pred[2], env)
    if kind == "not":
        return not holds(pred[1], env)
    if kind == "implies":
        return (not holds(pred[1], env)) or holds(pred[2], env)
    if kind == "iff":
        return holds(pred[1], env) == holds(pred[2], env)
    if kind == "bool":
        return pred[1]
    if kind == "quant":
        return _quant(pred, env)
    if kind == "rel":
        try:
            return _rel(pred, env)
        except Undefined:
            return False
    if kind == "promote":
        return _promote(pred, env)
    if kind == "dist":
        return _dist(pred, env)
    if kind == "schemaref":
        raise Unevaluable(f"schema reference {pred[1]!r} used as a predicate")
    raise Unevaluable(f"not a predicate: {kind}")


def _rel(pred, env):
    _, op, l, r = pred
    a = evaluate(l, env)
    b = evaluate(r, env)
    if op == "=":
        return zeq(a, b)
    if op == "/=":
        return not zeq(a, b)
    if op == "in":
        return member(a, b)
    if op == "notin":
        return not member(a, b)
    if op in ("subseteq", "subset"):
        if isinstance(b, ZType):
            ok = all(member(x, b) for x in as_set(a))
            return ok and (op == "subseteq" or not zeq(a, b))
        sa, sb = as_set(a), as_set(b)
        return sa <= sb if op == "subseteq" else sa < sb
    if not all(isinstance(x, int) for x in (a, b)):
        raise Undefined(f"comparison of non-numbers {show(a)} {op} {show(b)}")
    return {"<": a < b, "<=": a <= b, ">": a > b, ">=": a >= b}[op]


def bindings_for(decls, env: Env):
    """Enumerate all bindings of declared variables (left to right)."""
    decls = [d for d in decls if d[0] == "var"]

    def rec(i, cur):
        if i == len(decls):
            yield cur
            return
        _, name, ty = decls[i]
        t = evaluate(ty, env.child(cur))
        for v in as_set(t) if not isinstance(t, ZType) else t.enumerate():
            yield from rec(i + 1, {**cur, name: v})

    return rec(0, {})


def _quant(pred, env):
    _, q, decls, cond, body = pred
    for d in decls:
        if d[0] != "var":
            raise Unevaluable("schema references inside quantifiers are not supported")
    count = 0
    for b in bindings_for(decls, env):
        e = env.child(b)
        if cond is not None and not holds(cond, e):
            continue
        ok = holds(body, e)
        if q == "forall" and not ok:
            return False
        if q == "exists" and ok:
            return True
        if q == "exists1" and ok:
            count += 1
            if count > 1:
                return False
    return {"forall": True, "exists": False, "exists1": count == 1}[q]


def _name(node, env):
    return env.lookup(node[1])


def _setcomp(node, env):
    _, decls, cond, term = node
    out = set()
    names = [d[1] for d in decls if d[0] == "var"]
    for b in bindings_for(decls, env):
        e = env.child(b)
        if cond is not None and not holds(cond, e):
            continue
        if term is not None:
            out.add(evaluate(term, e))
        else:
            out.add(b[names[0]] if len(names) == 1 else tuple(b[n] for n in names))
    return frozenset(out)


def _bin(node, env):
    _, op, l, r = node
    a = evaluate(l, env)
    b = evaluate(r, env)
    if op == "|->":
        return (a, b)
    if op in ("+", "-", "*", "div", "mod"):
        if not (isinstance(a, int) and isinstance(b, int)):
            raise Undefined(f"arithmetic on non-numbers: {show(a)} {op} {show(b)}")
        if op in ("div", "mod") and b == 0:
            raise Undefined("division by zero")
        return {"+": lambda: a + b, "-": lambda: a - b, "*": lambda: a * b,
                "div": lambda: a // b, "mod": lambda: a % b}[op]()
    if op == "..":
        if b - a > RANGE_LIMIT:
            raise Unevaluable(f"range {a} .. {b} is too large to list")
        return frozenset(range(a, b + 1))
    if op == "union":
        return as_set(a) | as_set(b)
    if op == "inter":
        if isinstance(b, ZType):
            return frozenset(x for x in as_set(a) if b.contains(x))
        return as_set(a) & as_set(b)
    if op == "\\":
        if isinstance(b, ZType):
            return frozenset(x for x in as_set(a) if not b.contains(x))
        return as_set(a) - as_set(b)
    if op == "^":
        if not (isinstance(a, Seq) and isinstance(b, Seq)):
            a, b = _to_seq(a), _to_seq(b)
        return Seq(a + b)
    if op == "++":
        ra, rb = as_rel(a), as_rel(b)
        dom_b = {p[0] for p in rb}
        return frozenset(p for p in ra if p[0] not in dom_b) | rb
    if op == "<|":
        return frozenset(p for p in as_rel(b) if member(p[0], a))
    if op == "<-|":
        return frozenset(p for p in as_rel(b) if not member(p[0], a))
    if op == "|>":
        return frozenset(p for p in as_rel(a) if member(p[1], b))
    if op == "|>>":
        return frozenset(p for p in as_rel(a) if not member(p[1], b))
    raise Unevaluable(f"operator {op}")


def _to_seq(v):
    if isinstance(v, Seq):
        return v
    if isinstance(v, frozenset):
        dom = sorted(p[0] for p in v)
        if dom == list(range(1, len(v) + 1)):
            return Seq(x for _, x in sorted(v))
    raise Undefined(f"{show(v)} is not a sequence")


def _prefix(node, env):
    _, op, e = node
    v = evaluate(e, env)
    if op == "P":
        return PowerType(v)
    if op == "P1":
        return PowerType(v, nonempty=True)
    if op == "F":
        return PowerType(v, finite_only=True)
    if op == "F1":
        return PowerType(v, nonempty=True, finite_only=True)
    if op in ("seq", "seq1", "iseq"):
        return SeqType(v, op)
    if op == "own":
        return v  # containment is checked on the heap, not by membership
    if op == "poly":
        if not isinstance(v, ClassType):
            raise Undefined(f"poly needs a class, not {show(v)}")
        return ClassType(v.spec, v.cls, v.heap, poly=True)
    if op == "#":
        if isinstance(v, (frozenset, Seq)):
            return len(v)
        if isinstance(v, ZType) and v.finite:
            return len(v.enumerate())
        raise Undefined(f"# of {show(v)}")
    if op == "dom":
        if isinstance(v, Seq):
            return frozenset(range(1, len(v) + 1))
        return frozenset(p[0] for p in as_rel(v))
    if op == "ran":
        if isinstance(v, Seq):
            return frozenset(v)
        return frozenset(p[1] for p in as_rel(v))
    if op in ("head", "tail", "last", "front", "rev"):
        s = _to_seq(v)
        if op == "rev":
            return Seq(reversed(s))
        if not s:
            raise Undefined(f"{op} of empty sequence")
        return {"head": lambda: s[0], "last": lambda: s[-1], "tail": lambda: Seq(s[1:]),
                "front": lambda: Seq(s[:-1])}[op]()
    if op in ("first", "second"):
        if not isinstance(v, tuple) or isinstance(v, Seq):
            raise Undefined(f"{op} of non-pair")
        return v[0] if op == "first" else v[1]
    if op in ("max", "min"):
        s = as_set(v)
        if not s:
            raise Undefined(f"{op} of empty set")
        return max(s) if op == "max" else min(s)
    raise Unevaluable(op)


def _apply(node, env):
    _, f, arg = node
    if f[0] == "name" and f[1] in ("succ",):
        return evaluate(arg, env) + 1
    fv = evaluate(f, env)
    x = evaluate(arg, env)
    if isinstance(fv, Seq):
        if isinstance(x, int) and 1 <= x <= len(fv):
            return fv[x - 1]
        raise Undefined(f"index {show(x)} out of range for {show(fv)}")
    if isinstance(fv, frozenset) and not isinstance(x, (Seq, frozenset, ZType)):
        # zeq is plain == here, so look the argument up in a hashed index of the pairs
        index = _apply_index(fv)
        if index is not None:
            matches = index.get(x, ())
            if len(matches) != 1:
                raise Undefined(f"{show(x)} is not in the domain of the function")
            return matches[0]
    matches = [p[1] for p in as_rel(fv) if zeq(p[0], x)]
    if len(matches) != 1:
        raise Undefined(f"{show(x)} is not in the domain of the function")
    return matches[0]


_APPLY_INDEX = weakref.WeakKeyDictionary()


def _apply_index(fv):
    """dom -> [values] for a set of pairs, built once per set; None if not all pairs."""
    try:
        return _APPLY_INDEX[fv]
    except KeyError:
        pass
    index = {}
    for p in fv:
        if not (isinstance(p, tuple) and len(p) == 2) or isinstance(p, Seq):
            index = None
            break
        try:
            index.setdefault(p[0], []).append(p[1])
        except TypeError:
            index = None
            break
    _APPLY_INDEX[fv] = index
    return index


def _image(node, env):
    r = as_rel(evaluate(node[1], env))
    s = evaluate(node[2], env)
    return frozenset(p[1] for p in r if member(p[0], s))


def _inverse(node, env):
    return frozenset((p[1], p[0]) for p in as_rel(evaluate(node[1], env)))


def _arrow(node, env):
    _, op, a, b = node
    return FunType(op, evaluate(a, env), evaluate(b, env))


def _cross(node, env):
    return CrossType([evaluate(p, env) for p in node[1]])


def _ite(node, env):
    return evaluate(node[2] if holds(node[1], env) else node[3], env)


def _deref(node, env, primed=False):
    r = evaluate(node, env)
    if not isinstance(r, ObjRef):
        raise Undefined(f"{show(r)} is not an object")
    heap = env.b.get(HEAP2 if primed else HEAP)
    if heap is None:
        raise Unevaluable("object state is not available here")
    if r not in heap:
        raise Undefined(f"{show(r)} is not a live object")
    return r, heap[r]


def _dot(node, env):
    """a.x: attribute x of the object a, before the operation; a.x' after it."""
    _, obj, attr = node
    primed = attr.endswith("'")
    name = attr.rstrip("'")
    r, st = _deref(obj, env, primed)
    cls = env.spec.classes[r.cls]
    if not cls.is_visible(name):
        raise Undefined(f"{name} is not visible in class {r.cls}")
    if name in st:
        return st[name]
    for decls, _ in cls.constants:
        if any(n == name for n, _ in decls):
            return env.lookup(name)
    raise Undefined(f"class {r.cls} has no attribute {name}")


def _promote(node, env):
    """a.Op (or a.INIT): the operation of a's own class holds for a's state before and
    after, with the inputs and outputs shared by name. pre=True checks only its
    precondition (the conjuncts that mention no after-state or output)."""
    _, obj, opname, pre = node
    if opname == "INIT":
        r, st = _deref(obj, env, primed=False)
        cls = env.spec.classes[r.cls]
        b = {**st, **{n + "'": v for n, v in st.items()}}
        return holds(cls.init.pred, env.child(b))
    r, st = _deref(obj, env)
    cls = env.spec.classes[r.cls]
    sch = cls.op_schemas.get(opname)
    if sch is None:
        raise Undefined(f"class {r.cls} has no operation {opname}")
    b = dict(st)
    if pre:
        from .checker import explicit_pre
        after = {n + "'" for n in st} | {n for n, _ in sch.outputs()}
        return holds(explicit_pre(sch.pred, after), env.child(b))
    _, st2 = _deref(obj, env, primed=True)
    b.update({n + "'": v for n, v in st2.items()})
    ok = holds(sch.pred, env.child(b))
    if ok and env.touched is not None:
        env.touched.add(r)
    return ok


def _dist(node, env):
    """Distributed operation: 'and x : S @ Op' holds Op for every x in S (the set
    evaluated before the operation); '[] x : S @ Op' for one of them."""
    _, q, decls, body = node
    results = (holds(body, env.child(b)) for b in bindings_for(decls, env))
    return all(results) if q == "and" else any(results)


_EVAL = {
    "name": _name,
    "dot": _dot,
    "num": lambda n, e: n[1],
    "neg": lambda n, e: -evaluate(n[1], e),
    "tuple": lambda n, e: tuple(evaluate(x, e) for x in n[1]),
    "setlit": lambda n, e: frozenset(evaluate(x, e) for x in n[1]),
    "seqlit": lambda n, e: Seq(evaluate(x, e) for x in n[1]),
    "setcomp": _setcomp,
    "bin": _bin,
    "prefix": _prefix,
    "apply": _apply,
    "image": _image,
    "inverse": _inverse,
    "arrow": _arrow,
    "cross": _cross,
    "ite": _ite,
}
