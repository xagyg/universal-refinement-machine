"""Deterministic compiler: turns the constructive part of a Z or Object-Z spec into Python
without a language model.

Most operations in a spec are *constructive*: each after-state variable and output is
given by an explicit equation (x' = e, y! = e), possibly under conditions, disjunctions
or quantifiers over finite sets. The compiler solves each operation's predicate for its
unknowns (after-state, outputs, local and existentially bound variables):

  * a conjunct whose names are all known becomes a test (no case applies if it is false)
  * v = e with v unknown and e known becomes an assignment
  * A or B tries A, then B, each with the rest of the predicate (backtracking)
  * A => B with A known becomes if A: B
  * exists x : S @ P binds x, by an equation in P if there is one, else by trying
    the elements of S in order
  * a.Op, a.INIT and 'and a : S @ a.Op' (Object-Z) plan the other objects' changes
  * an after-state variable nothing constrains keeps its value (its type's empty
    value in INIT); an output nothing constrains is left out

Whatever it can't solve that way is reported, by operation and conjunct, and the
operation becomes a stub that the LLM fills in (the conformance checker verifies the
result either way). The same spec always gives the same code.

Generated module layout: each operation Op becomes _plan_op(), which works out the
change without making it and returns (changes, outputs, effects): new values for this
object's attributes, outputs keyed by Z name (y!), and [(other object, changes)] for
promoted operations. It raises _NoCase when no case of the schema applies. The public
method op() converts the inputs, plans, commits and converts the outputs. Values inside
the module use the checker's representation: frozenset for sets, relations and
functions (sets of pairs), Seq (a tuple) for sequences, tuples, ints, bools, strings.
"""
from __future__ import annotations

import itertools
import keyword
import re
from dataclasses import dataclass, field
from pathlib import Path

from .spec import (Spec, class_of, dialect_for, free_names, load_spec, py_param,
                   rename, snake, strip_decoration)
from .unparse import unparse


class Untranslatable(Exception):
    """A part of the spec the compiler cannot turn into code."""


@dataclass
class Gap:
    where: str  # Class.Op, Class.INIT, CONSTANTS, ...
    reason: str
    conjuncts: list = field(default_factory=list)

    def text(self):
        s = f"{self.where}: {self.reason}"
        if self.conjuncts:
            s += "\n" + "\n".join(f"    {c}" for c in self.conjuncts)
        return s


@dataclass
class CompileResult:
    code: str
    gaps: list  # [Gap]: what was not translated (stubbed)
    notes: list  # choices the compiler made (defaults, constants)
    translated: list  # names of the operations that were translated

    @property
    def complete(self):
        return not self.gaps

    def summary(self) -> str:
        lines = [f"translated: {', '.join(self.translated) or '-'}"]
        if self.gaps:
            lines.append("not translated (stubbed; needs the LLM or a hand-written body):")
            lines += ["  " + g.text().replace("\n", "\n  ") for g in self.gaps]
        if self.notes:
            lines.append("choices made:")
            lines += [f"  {n}" for n in self.notes]
        return "\n".join(lines)


# -- the runtime the generated module carries (only the helpers it uses) -------------

RUNTIME = {
    "Seq": '''class Seq(tuple):
    """A Z sequence <a, b, ...>."""''',
    "_from_py": '''def _from_py(v):
    """A value from the caller (list, set, dict, ...) in this module's representation."""
    if isinstance(v, (bool, int, str)) or hasattr(v, "abstract_state"):
        return v
    if isinstance(v, dict):
        return frozenset((_from_py(k), _from_py(x)) for k, x in v.items())
    if isinstance(v, (set, frozenset)):
        return frozenset(_from_py(x) for x in v)
    if isinstance(v, list):
        return Seq(_from_py(x) for x in v)
    if isinstance(v, tuple) and not isinstance(v, Seq):
        return tuple(_from_py(x) for x in v)
    return v''',
    "_to_py": '''def _to_py(v, ty):
    """A value in the caller's representation, by its Z type: functions become dicts,
    sets sets, sequences lists."""
    kind = ty[0]
    if kind == "fun":
        return {_key(_to_py(a, ty[1])): _to_py(b, ty[2]) for a, b in _pairs(v)}
    if kind == "set":
        return {_key(_to_py(x, ty[1])) for x in _as_set(v)}
    if kind == "seq":
        return [_to_py(x, ty[1]) for x in _as_seq(v)]
    if kind == "tuple" and isinstance(v, tuple):
        return tuple(_to_py(x, t) for x, t in zip(v, ty[1]))
    return v


def _key(x):
    if isinstance(x, list):
        return tuple(_key(i) for i in x)
    if isinstance(x, set):
        return frozenset(_key(i) for i in x)
    if isinstance(x, dict):
        return frozenset(x.items())
    return x''',
    "_as_set": '''def _as_set(v):
    if isinstance(v, Seq):
        return frozenset((i + 1, x) for i, x in enumerate(v))
    return v''',
    "_pairs": '''def _pairs(v):
    return _as_set(v)''',
    "_as_seq": '''def _as_seq(v):
    if isinstance(v, Seq):
        return v
    dom = sorted(p[0] for p in v)
    if dom != list(range(1, len(dom) + 1)):
        raise _NoCase(f"{v!r} is not a sequence")
    return Seq(x for _, x in sorted(v))''',
    "_eq": '''def _eq(a, b):
    """Z equality: a sequence equals the set of pairs it stands for."""
    if isinstance(a, Seq) != isinstance(b, Seq) and \\
            isinstance(a, (Seq, frozenset)) and isinstance(b, (Seq, frozenset)):
        return _as_set(a) == _as_set(b)
    return a == b''',
    "_holds": '''def _holds(test):
    """A predicate whose expression is undefined (e.g. head <>) is false."""
    try:
        return test()
    except _NoCase:
        return False''',
    "_apply": '''_INDEX = {}


def _apply(f, x):
    """Function application f(x); s(i) for a sequence."""
    if isinstance(f, Seq):
        if isinstance(x, int) and 1 <= x <= len(f):
            return f[x - 1]
        raise _NoCase(f"index {x!r} is out of range")
    entry = _INDEX.get(id(f))
    if entry is None or entry[0] is not f:
        if len(_INDEX) > 512:
            _INDEX.clear()
        index = {}
        for a, b in f:
            index.setdefault(a, []).append(b)
        entry = _INDEX[id(f)] = (f, index)
    found = entry[1].get(x, ())
    if len(found) != 1:
        raise _NoCase(f"{x!r} is not in the domain")
    return found[0]''',
    "_cat": '''def _cat(*parts):
    """Concatenation s ^ t ^ ..."""
    out = []
    for p in parts:
        out.extend(_as_seq(p))
    return Seq(out)''',
    "_head": '''def _head(s):
    s = _as_seq(s)
    if not s:
        raise _NoCase("head of <>")
    return s[0]''',
    "_last": '''def _last(s):
    s = _as_seq(s)
    if not s:
        raise _NoCase("last of <>")
    return s[-1]''',
    "_tail": '''def _tail(s):
    s = _as_seq(s)
    if not s:
        raise _NoCase("tail of <>")
    return Seq(s[1:])''',
    "_front": '''def _front(s):
    s = _as_seq(s)
    if not s:
        raise _NoCase("front of <>")
    return Seq(s[:-1])''',
    "_rev": '''def _rev(s):
    return Seq(reversed(_as_seq(s)))''',
    "_dom": '''def _dom(r):
    if isinstance(r, Seq):
        return frozenset(range(1, len(r) + 1))
    return frozenset(p[0] for p in r)''',
    "_ran": '''def _ran(r):
    if isinstance(r, Seq):
        return frozenset(r)
    return frozenset(p[1] for p in r)''',
    "_isqrt": '''def _isqrt(n):
    """The whole square root of n, or -1 when n is negative (then no square is n)."""
    if n < 0:
        return -1
    r = int(n ** 0.5)
    while r * r > n:
        r -= 1
    while (r + 1) * (r + 1) <= n:
        r += 1
    return r''',
    "_div": '''def _div(a, b):
    if b == 0:
        raise _NoCase("division by zero")
    return a // b''',
    "_mod": '''def _mod(a, b):
    if b == 0:
        raise _NoCase("division by zero")
    return a % b''',
    "_max": '''def _max(s):
    if not s:
        raise _NoCase("max of {}")
    return max(s)''',
    "_min": '''def _min(s):
    if not s:
        raise _NoCase("min of {}")
    return min(s)''',
    "_override": '''def _override(f, g):
    """f ++ g"""
    f, g = _as_set(f), _as_set(g)
    dom = {p[0] for p in g}
    return frozenset(p for p in f if p[0] not in dom) | g''',
    "_dres": '''def _dres(s, r):
    """s <| r"""
    return frozenset(p for p in _as_set(r) if p[0] in s)''',
    "_ndres": '''def _ndres(s, r):
    """s <-| r"""
    return frozenset(p for p in _as_set(r) if p[0] not in s)''',
    "_rres": '''def _rres(r, s):
    """r |> s"""
    return frozenset(p for p in _as_set(r) if p[1] in s)''',
    "_nrres": '''def _nrres(r, s):
    """r |>> s"""
    return frozenset(p for p in _as_set(r) if p[1] not in s)''',
    "_image": '''def _image(r, s):
    """r(| s |)"""
    return frozenset(p[1] for p in _as_set(r) if p[0] in s)''',
    "_inverse": '''def _inverse(r):
    return frozenset((b, a) for a, b in _as_set(r))''',
    "_choices": '''def _choices(s):
    """The elements of a set in a fixed order, so every run makes the same choices."""
    try:
        return sorted(s)
    except TypeError:
        return sorted(s, key=repr)''',
    "_commit": '''def _commit(obj, changes, effects):
    """Make a planned change: other objects' changes first, then this object's."""
    for other, ch in effects:
        for k, v in ch.items():
            setattr(other, k, v)
    for k, v in changes.items():
        setattr(obj, k, v)''',
}

# helpers that other helpers need
RUNTIME_DEPS = {
    "_to_py": {"_as_set", "_as_seq", "_pairs"},
    "_pairs": {"_as_set"},
    "_as_set": {"Seq"},
    "_as_seq": {"Seq"},
    "_from_py": {"Seq"},
    "_eq": {"_as_set", "Seq"},
    "_apply": {"Seq"},
    "_cat": {"_as_seq", "Seq"},
    "_head": {"_as_seq"}, "_last": {"_as_seq"}, "_tail": {"_as_seq", "Seq"},
    "_front": {"_as_seq", "Seq"}, "_rev": {"_as_seq", "Seq"},
    "_dom": {"Seq"}, "_ran": {"Seq"},
    "_override": {"_as_set"}, "_dres": {"_as_set"}, "_ndres": {"_as_set"},
    "_rres": {"_as_set"}, "_nrres": {"_as_set"}, "_image": {"_as_set"},
    "_inverse": {"_as_set"},
}

RESERVED = set(keyword.kwlist) | {
    "self", "frozenset", "range", "len", "all", "any", "sorted", "sum", "min", "max",
    "set", "list", "dict", "tuple", "int", "str", "bool", "isinstance", "setattr",
    "reversed", "enumerate", "CONSTANTS", "PreconditionError", "Seq", "True", "False",
    "None"}

PARTIAL_PREFIX = {"head": "_head", "tail": "_tail", "last": "_last", "front": "_front",
                  "max": "_max", "min": "_min"}
SET_OPS = {"<|": "_dres", "<-|": "_ndres", "|>": "_rres", "|>>": "_nrres", "++": "_override"}
INT_TYPES = {"N": 0, "N1": 1, "Z": None}


def ident(z: str) -> str:
    """A Python identifier for a Z name (without decoration)."""
    s = z.replace("''", "_mid").replace("'", "_new").replace("~", "_link")
    s = re.sub(r"\W", "_", s)
    if not s or s[0].isdigit():
        s = "_" + s
    return s


def _flatten(goals):
    out = []
    for g in goals:
        if g[0] == "and":
            out.extend(_flatten([g[1], g[2]]))
        elif g != ("bool", True):
            out.append(g)
    return out


def _count_name(node, z):
    """How often the name z occurs in node."""
    if node == ("name", z):
        return 1
    return sum(_count_name(x, z) for x in node if isinstance(x, tuple)) + \
        sum(_count_name(y, z) for x in node if isinstance(x, list)
            for y in x if isinstance(y, tuple))


def _contains(node, kinds):
    if not isinstance(node, tuple) or not node:
        return False
    if node[0] in kinds:
        return True
    return any(_contains(c, kinds) for c in node[1:] if isinstance(c, tuple))


class Scope:
    """What is known while solving one schema: Z name -> Python expression."""

    def __init__(self, cls, types, after, mode):
        self.cls = cls  # ZClass, or None for plain Z
        self.b = {}  # known Z names -> Python code
        self.types = dict(types)  # Z name -> declared type AST
        self.after = set(after)  # after-state names (x')
        self.mode = mode  # 'op' or 'init'
        self.eff = "[]"  # Python name of the effects list so far
        self.nonneg = set()  # names known to be >= 0
        self.tested = set()  # conditions already tested (or implied by the invariant)
        self.memo = {}  # code already computed into a local -> that local

    def copy(self):
        s = Scope.__new__(Scope)
        s.cls, s.types, s.after, s.mode = self.cls, dict(self.types), set(self.after), self.mode
        s.b, s.eff, s.nonneg = dict(self.b), self.eff, set(self.nonneg)
        s.tested = set(self.tested)
        s.memo = dict(self.memo)
        return s


class Compiler:
    def __init__(self, spec: Spec, source_name: str = "the spec"):
        self.spec = spec
        self.source = source_name
        self.oz = bool(spec.classes)
        self.used = set()  # runtime helpers used
        self.gaps, self.notes, self.translated = [], [], []
        self.bool_type, self.bool_consts = self._bools()
        self.globals = {}  # Z name -> module-level Python name (constants, abbreviations)
        self.fresh_n = 0
        self.method_names = set()
        self.local_names = set()

    # -- names -------------------------------------------------------------------------

    def _bools(self):
        from .evaluator import bool_constants, spec_bool_type
        bt = spec_bool_type(self.spec)
        return bt, (bool_constants(self.spec, bt) if bt else {})

    def need(self, helper):
        todo = [helper]
        while todo:
            h = todo.pop()
            if h not in self.used:
                self.used.add(h)
                todo.extend(RUNTIME_DEPS.get(h, ()))
        return helper

    def fresh(self, base):
        base = ident(base)
        name = base
        while name in self.local_names or name in RESERVED or name in self.globals.values():
            self.fresh_n += 1
            name = f"{base}{self.fresh_n}"
        self.local_names.add(name)
        return name

    def attr(self, n):
        """The attribute that holds state variable n."""
        a = ident(n)
        return "_" + a if a in self.method_names or a in RESERVED else a

    def is_global(self, z):
        sp = self.spec
        return (z in self.globals or z in self.bool_consts or z == self.bool_type
                or sp.free_constant(z) is not None or z in sp.freetypes or z in sp.given
                or z in INT_TYPES or z in sp.classes or z in sp.defines)

    # -- types -------------------------------------------------------------------------

    def resolve_type(self, t, seen=()):
        """Strip own/poly and follow abbreviations used as types."""
        while t[0] == "prefix" and t[1] in ("own", "poly"):
            t = t[2]
        if t[0] == "name" and t[1] in self.spec.defines and t[1] not in seen:
            d = self.spec.defines[t[1]]
            if d[0] in ("prefix", "arrow", "cross", "name"):
                return self.resolve_type(d, seen + (t[1],))
        return t

    def descriptor(self, t):
        """The _to_py descriptor of a type."""
        t = self.resolve_type(t)
        if t[0] == "arrow":
            if t[1] == "<->":
                return ("set", ("tuple", (self.descriptor(t[2]), self.descriptor(t[3]))))
            return ("fun", self.descriptor(t[2]), self.descriptor(t[3]))
        if t[0] == "prefix" and t[1] in ("P", "P1", "F", "F1"):
            return ("set", self.descriptor(t[2]))
        if t[0] == "prefix" and t[1] in ("seq", "seq1", "iseq"):
            return ("seq", self.descriptor(t[2]))
        if t[0] == "cross":
            return ("tuple", tuple(self.descriptor(p) for p in t[1]))
        return ("id",)

    def kind_of_type(self, t):
        t = self.resolve_type(t)
        if t[0] == "name":
            n = t[1]
            if n in INT_TYPES:
                return "int"
            if n == self.bool_type:
                return "bool"
            if n in self.spec.freetypes or n in self.spec.given:
                return "atom"
            if n in self.spec.classes:
                return "obj"
            return None
        if t[0] == "bin" and t[1] == "..":
            return "int"
        if t[0] == "arrow" or (t[0] == "prefix" and t[1] in ("P", "P1", "F", "F1")):
            return "set"
        if t[0] == "prefix" and t[1] in ("seq", "seq1", "iseq"):
            return "seq"
        if t[0] == "cross":
            return "tuple"
        return None

    def kind(self, n, sc):
        """A coarse kind of an expression's value: int, bool, atom, obj, set, seq,
        tuple, or None when unsure."""
        k = n[0]
        if k in ("num", "neg"):
            return "int"
        if k == "name":
            z = n[1]
            if sc is not None and z in sc.types:
                return self.kind_of_type(sc.types[z])
            if z in self.bool_consts:
                return "bool"
            if self.spec.free_constant(z):
                return "atom"
            for decls, _ in self.spec.axdefs:
                for cn, ct in decls:
                    if cn == z:
                        return self.kind_of_type(ct)
            if z in self.spec.defines:
                return self.kind(self.spec.defines[z], None)
            return None
        if k == "bin":
            if n[1] in ("+", "-", "*", "div", "mod"):
                return "int"
            if n[1] == "^":
                return "seq"
            if n[1] in ("..", "union", "inter", "\\") or n[1] in SET_OPS:
                return "set"
            return "tuple" if n[1] == "|->" else None
        if k == "prefix":
            if n[1] == "#":
                return "int"
            if n[1] in ("dom", "ran"):
                return "set"
            if n[1] in ("tail", "front", "rev"):
                return "seq"
            if n[1] in ("max", "min", "isqrt"):
                return "int"
            return None
        if k in ("setlit", "setcomp", "image", "inverse"):
            return "set"
        if k == "seqlit":
            return "seq"
        if k == "tuple":
            return "tuple"
        if k == "ite":
            a, b = self.kind(n[2], sc), self.kind(n[3], sc)
            return a if a == b else None
        return None

    def nonneg(self, n, sc):
        k = n[0]
        if k == "num":
            return n[1] >= 0
        if k == "name":
            if n[1] in sc.nonneg:
                return True
            t = sc.types.get(n[1])
            return t is not None and t[0] == "name" and t[1] in ("N", "N1")
        if k == "bin" and n[1] in ("+", "*", "div", "mod"):
            return self.nonneg(n[2], sc) and self.nonneg(n[3], sc)
        if k == "prefix" and n[1] == "#":
            return True
        return False

    # -- expressions -----------------------------------------------------------------

    def name_ref(self, z, sc):
        if sc is not None and z in sc.b:
            return sc.b[z]
        if z in self.globals:
            return self.globals[z]
        if z in self.bool_consts:
            return repr(self.bool_consts[z])
        if self.spec.free_constant(z):
            return repr(z)
        if z == self.bool_type:
            return "frozenset({False, True})"
        if z in self.spec.freetypes:
            return "frozenset({" + ", ".join(repr(c) for c in self.spec.freetypes[z]) + "})"
        if z in INT_TYPES or z in self.spec.given or z in self.spec.classes:
            raise Untranslatable(f"the set {z} is used as a value, and a program can't "
                                 f"list it")
        raise Untranslatable(f"{z} has no value here")

    def ex(self, n, sc):
        """Python code for a Z expression."""
        k = n[0]
        if k == "num":
            return str(n[1])
        if k == "neg":
            return f"-{self.paren(n[1], sc)}"
        if k == "name":
            return self.name_ref(n[1], sc)
        if k == "dot":
            obj, attr = n[1], n[2]
            if attr.endswith("'"):
                raise Untranslatable(f"{unparse(n)}: another object's after-state")
            return f"{self.paren(obj, sc)}.{self.attr(attr)}"
        if k == "tuple":
            parts = [self.ex(x, sc) for x in n[1]]
            return "(" + ", ".join(parts) + ("," if len(parts) == 1 else "") + ")"
        if k == "setlit":
            if not n[1]:
                return "frozenset()"
            return "frozenset({" + ", ".join(self.ex(x, sc) for x in n[1]) + "})"
        if k == "seqlit":
            self.need("Seq")
            if not n[1]:
                return "Seq()"
            parts = [self.ex(x, sc) for x in n[1]]
            return "Seq((" + ", ".join(parts) + ("," if len(parts) == 1 else "") + "))"
        if k == "setcomp":
            return self.setcomp(n, sc)
        if k == "bin":
            return self.binop(n, sc)
        if k == "prefix":
            return self.prefix(n, sc)
        if k == "apply":
            f, arg = n[1], n[2]
            if f == ("name", "succ"):
                return f"({self.ex(arg, sc)} + 1)"
            self.partial = True
            return f"{self.need('_apply')}({self.ex(f, sc)}, {self.ex(arg, sc)})"
        if k == "image":
            return f"{self.need('_image')}({self.ex(n[1], sc)}, {self.ex(n[2], sc)})"
        if k == "inverse":
            return f"{self.need('_inverse')}({self.ex(n[1], sc)})"
        if k == "ite":
            return f"({self.ex(n[2], sc)} if {self.pe(n[1], sc)} else {self.ex(n[3], sc)})"
        if k in ("arrow", "cross"):
            raise Untranslatable(f"the type {unparse(n)} is used as a value")
        raise Untranslatable(f"{unparse(n)}: {k} expressions are not supported")

    def paren(self, n, sc):
        code = self.ex(n, sc)
        return code if re.fullmatch(r"[\w.]+|\(.*\)|\w+\(.*\)", code) and \
            _balanced_atom(code) else f"({code})"

    def binop(self, n, sc):
        _, op, l, r = n
        if op == "|->":
            return f"({self.ex(l, sc)}, {self.ex(r, sc)})"
        if op in ("+", "-", "*"):
            return f"({self.ex(l, sc)} {op} {self.ex(r, sc)})"
        if op in ("div", "mod"):
            if r[0] == "num" and r[1] != 0:
                return f"({self.ex(l, sc)} {'//' if op == 'div' else '%'} {r[1]})"
            self.partial = True
            fn = self.need("_div" if op == "div" else "_mod")
            return f"{fn}({self.ex(l, sc)}, {self.ex(r, sc)})"
        if op == "..":
            return f"frozenset(range({self.ex(l, sc)}, {self.ex(r, sc)} + 1))"
        if op in ("union", "inter", "\\"):
            for side in (l, r):
                if self.kind(side, sc) == "seq":
                    raise Untranslatable(f"{unparse(n)}: set operation on a sequence")
            if r[0] == "name" and (r[1] in INT_TYPES or r[1] in self.spec.given):
                raise Untranslatable(f"{unparse(n)}: set operation with an infinite set")
            py = {"union": "|", "inter": "&", "\\": "-"}[op]
            return f"({self.ex(l, sc)} {py} {self.ex(r, sc)})"
        if op == "^":
            parts = []

            def walk(x):
                if x[0] == "bin" and x[1] == "^":
                    walk(x[2])
                    walk(x[3])
                else:
                    parts.append(x)
            walk(n)
            return f"{self.need('_cat')}(" + ", ".join(self.ex(p, sc) for p in parts) + ")"
        if op in SET_OPS:
            return f"{self.need(SET_OPS[op])}({self.ex(l, sc)}, {self.ex(r, sc)})"
        raise Untranslatable(f"operator {op}")

    def prefix(self, n, sc):
        _, op, e = n
        if op == "#":
            return f"len({self.ex(e, sc)})"
        if op in ("dom", "ran"):
            return f"{self.need('_' + op)}({self.ex(e, sc)})"
        if op in PARTIAL_PREFIX:
            self.partial = True
            return f"{self.need(PARTIAL_PREFIX[op])}({self.ex(e, sc)})"
        if op == "rev":
            return f"{self.need('_rev')}({self.ex(e, sc)})"
        if op in ("first", "second"):
            return f"{self.paren(e, sc)}[{0 if op == 'first' else 1}]"
        if op == "isqrt":  # made by the solver, never written in a spec
            return f"{self.need('_isqrt')}({self.ex(e, sc)})"
        raise Untranslatable(f"{op} {unparse(e)}: the type or operator {op} is not "
                             f"supported in an expression")

    def domain(self, t, sc):
        """Python code to iterate over the set t, in a fixed order."""
        t0 = t
        t = self.resolve_type(t) if t[0] == "name" and t[1] in self.spec.defines and \
            self.spec.defines[t[1]][0] != "bin" else t
        if t[0] == "bin" and t[1] == "..":
            return f"range({self.ex(t[2], sc)}, {self.ex(t[3], sc)} + 1)"
        if t[0] == "name":
            z = t[1]
            if z == self.bool_type:
                return "(False, True)"
            if z in self.spec.freetypes:
                return "(" + ", ".join(repr(c) for c in self.spec.freetypes[z]) + ",)"
            if z in INT_TYPES or z in self.spec.given or z in self.spec.classes:
                raise Untranslatable(f"can't go through every element of {z}")
        if t[0] in ("prefix", "arrow", "cross") and self.kind_of_type(t) is not None \
                and t[0] != "prefix" or (t[0] == "prefix" and t[1] in ("P", "P1", "F", "F1",
                                                                     "seq", "seq1", "iseq")):
            raise Untranslatable(f"can't go through every element of {unparse(t0)}")
        return f"{self.need('_choices')}({self.ex(t0, sc)})"

    def setcomp(self, n, sc):
        _, decls, cond, term = n
        inner = sc.copy() if sc is not None else Scope(None, {}, (), "op")
        loops = []
        names = []
        for d in decls:
            if d[0] != "var":
                raise Untranslatable("schema references in a set comprehension")
            dom = self.domain(d[2], inner)
            py = self.fresh(d[1])
            inner.b[d[1]] = py
            inner.types[d[1]] = d[2]
            names.append(py)
            loops.append(f"for {py} in {dom}")
        if term is not None:
            body = self.ex(term, inner)
        else:
            body = names[0] if len(names) == 1 else "(" + ", ".join(names) + ")"
        c = f" if {self.pe(cond, inner)}" if cond is not None else ""
        return f"frozenset({body} {' '.join(loops)}{c})"

    # -- predicates as Python booleans ---------------------------------------------------

    def pe(self, p, sc):
        k = p[0]
        if k == "and":
            return f"({self.pe(p[1], sc)} and {self.pe(p[2], sc)})"
        if k == "or":
            return f"({self.pe(p[1], sc)} or {self.pe(p[2], sc)})"
        if k == "not":
            inner = _strip(self.pe(p[1], sc))
            if inner.startswith("not ") and re.fullmatch(r"[\w.]+(\(\))?", inner[4:]):
                return inner[4:]
            return f"(not {inner})"
        if k == "implies":
            return f"((not {self.pe(p[1], sc)}) or {self.pe(p[2], sc)})"
        if k == "iff":
            return f"({self.pe(p[1], sc)} == {self.pe(p[2], sc)})"
        if k == "bool":
            return repr(p[1])
        if k == "rel":
            saved = getattr(self, "partial", False)
            self.partial = False
            code = self.rel(p, sc)
            if self.partial:
                code = f"{self.need('_holds')}(lambda: {code})"
            self.partial = saved
            return code
        if k == "quant":
            return self.quant(p, sc)
        if k == "promote" and p[2] == "INIT":
            return f"{self.paren(p[1], sc)}._is_init()"
        if k == "typegoal":
            return self.member_code(self.ex(("name", p[1]), sc), p[2], sc)
        raise Untranslatable(f"{unparse(p)} can't be used as a test")

    def rel(self, p, sc):
        _, op, l, r = p
        if op in ("in", "notin"):
            v = self.ex(l, sc)
            code = self.member_code(v, r, sc)
            if op == "in":
                return code
            if code.startswith(f"{v} in "):
                return f"{v} not in " + code[len(v) + 4:]
            return f"(not {code})"
        a, b = self.ex(l, sc), self.ex(r, sc)
        if op in ("=", "/="):
            ka, kb = self.kind(l, sc), self.kind(r, sc)
            simple = ka in ("int", "bool", "atom", "obj") or kb in ("int", "bool", "atom", "obj") \
                or (ka is not None and ka == kb)
            if simple:
                for x, y in ((a, b), (b, a)):
                    if y in ("True", "False") and (ka == "bool" or kb == "bool"):
                        positive = (y == "True") == (op == "=")
                        return x if positive else f"not {x}"
                return f"{a} {'==' if op == '=' else '!='} {b}"
            code = f"{self.need('_eq')}({a}, {b})"
            return code if op == "=" else f"(not {code})"
        if op in ("<", "<=", ">", ">="):
            return f"{a} {op} {b}"
        if op in ("subseteq", "subset"):
            if r[0] in ("name", "prefix", "arrow") and self._is_type(r):
                v = self.fresh("x")
                return f"all({self.member_code(v, r, sc)} for {v} in {a})"
            return f"{a} {'<=' if op == 'subseteq' else '<'} {b}"
        raise Untranslatable(f"relation {op}")

    def _is_type(self, t):
        t = self.resolve_type(t)
        if t[0] == "name":
            return t[1] in INT_TYPES or t[1] in self.spec.given or t[1] in self.spec.classes
        return t[0] in ("arrow", "cross") or (t[0] == "prefix" and t[1] in
                                              ("P", "P1", "F", "F1", "seq", "seq1", "iseq"))

    def member_code(self, v, s, sc):
        """Python test for v in s."""
        s0 = s
        while s[0] == "prefix" and s[1] in ("own", "poly"):
            s = s[2]
        if s[0] == "name":
            z = s[1]
            if z in INT_TYPES:
                lo = INT_TYPES[z]
                return "True" if lo is None else f"{v} >= {lo}"
            if z in self.spec.given or z in self.spec.classes or z == self.bool_type:
                return "True"
            if z in self.spec.freetypes:
                return f"{v} in (" + ", ".join(repr(c) for c in self.spec.freetypes[z]) + ",)"
        if s[0] == "bin" and s[1] == "..":
            return f"{self.ex(s[2], sc)} <= {v} <= {self.ex(s[3], sc)}"
        if s[0] in ("arrow", "cross") or (s[0] == "prefix" and s[1] in
                                         ("P", "P1", "F", "F1", "seq", "seq1", "iseq")):
            return "True"  # values are built with the right shape
        if self.kind(s0, sc) == "seq":
            return f"{v} in {self.need('_as_set')}({self.ex(s0, sc)})"
        return f"{v} in {self.ex(s0, sc)}"

    def quant(self, p, sc):
        _, q, decls, cond, body = p
        inner = sc.copy()
        loops = []
        for d in decls:
            if d[0] != "var":
                raise Untranslatable("schema references in a quantifier")
            dom = self.domain(d[2], inner)
            py = self.fresh(d[1])
            inner.b[d[1]] = py
            inner.types[d[1]] = d[2]
            loops.append(f"for {py} in {dom}")
        c = self.pe(cond, inner) if cond is not None else None
        b = self.pe(body, inner)
        loop = " ".join(loops)
        if q == "forall":
            return f"all({b} {loop}{' if ' + c if c else ''})"
        if q == "exists":
            return f"any({b} {loop}{' if ' + c if c else ''})"
        if q == "exists1":
            return f"(sum(1 {loop} if {('(' + c + ') and ') if c else ''}{b}) == 1)"
        raise Untranslatable(f"quantifier {q}")

    # -- solving a schema --------------------------------------------------------------

    def known(self, node, sc):
        """Every free name of node is known (and node applies no operation)."""
        if _contains(node, ("promote", "dist")):
            if not (node[0] == "promote" and node[2] == "INIT"
                    and self.known(node[1], sc)):
                if not self._only_known_inits(node, sc):
                    return False
        if node[0] == "typegoal":
            return node[1] in sc.b
        return all(z in sc.b or self.is_global(z) for z in free_names(node))

    def _only_known_inits(self, node, sc):
        if not isinstance(node, tuple) or not node:
            return True
        if node[0] == "dist":
            return False
        if node[0] == "promote":
            return node[2] == "INIT" and self.known(node[1], sc)
        return all(self._only_known_inits(c, sc) for c in node[1:] if isinstance(c, tuple))

    def unknowns(self, node, sc):
        return {z for z in free_names(node) if z not in sc.b and not self.is_global(z)}

    def solve(self, goals, sc, out, ind, finish):
        goals = _flatten(goals)
        pad = "    " * ind
        if not goals:
            finish(sc, out, ind)
            return
        # 0. exists (and e in {k : S @ t}) whose variables equations fix: solve for
        # them instead of testing by search, even when every free name is known
        for i, g in enumerate(goals):
            q = self._as_exists(g)
            if q is not None and self._solvable_exists(q, sc):
                new, sc = self._open_exists(q, sc)
                return self.solve(new + goals[:i] + goals[i + 1:], sc, out, ind, finish)
        # 1. tests: every name known
        for i, g in enumerate(goals):
            if self.known(g, sc):
                rest = goals[:i] + goals[i + 1:]
                if g[0] == "typegoal":
                    z, t = g[1], g[2]
                    lo = INT_TYPES.get(t[1]) if t[0] == "name" else None
                    if lo is None or (lo == 0 and z in sc.nonneg):
                        return self.solve(rest, sc, out, ind, finish)
                    cond = self.member_code(sc.b[z], t, sc)
                    msg = f"{z} : {unparse(t)}"
                else:
                    cond = self.pe(g, sc)
                    msg = unparse(g)
                cond = _strip(cond)
                if cond != "True" and cond not in sc.tested:
                    sc = sc.copy()
                    sc.tested.add(cond)
                    neg = cond[4:] if cond.startswith("not ") and \
                        re.fullmatch(r"[\w.]+(\(\))?", cond[4:]) else None
                    out.append(f"{pad}if {neg}:" if neg else f"{pad}if not ({cond}):")
                    out.append(f"{pad}    raise _NoCase({_short(msg)!r})")
                return self.solve(rest, sc, out, ind, finish)
        # 2. definitions v = e
        for i, g in enumerate(goals):
            d = self._definition(g, sc)
            if d:
                v, e = d
                rest = goals[:i] + goals[i + 1:]
                sc = sc.copy()
                self.assign(v, e, sc, out, pad)
                return self.solve(rest, sc, out, ind, finish)
        # 2b. equations solved for their one unknown (k * k = x?, n' + 1 = n, x in {e}):
        # one computed value instead of a search. Whole division and square roots may
        # miss, so then the equation stays as a test.
        for i, g in enumerate(goals):
            d = self._solved(g, sc)
            if d:
                v, e, exact = d
                sc = sc.copy()
                self.assign(v, e, sc, out, pad)
                rest = goals[:i] + goals[i + 1:] if exact else goals
                return self.solve(rest, sc, out, ind, finish)
        # 3. operations on other objects
        for i, g in enumerate(goals):
            if g[0] == "promote" and self._promote_ready(g, sc):
                rest = goals[:i] + goals[i + 1:]
                sc = sc.copy()
                self.promote(g, sc, out, pad)
                return self.solve(rest, sc, out, ind, finish)
            if g[0] == "dist" and self.known(("setlit", tuple(("name", z) for z in
                                              self._dist_names(g))), sc):
                rest = goals[:i] + goals[i + 1:]
                if g[1] == "and":
                    sc = sc.copy()
                    self.dist_and(g, sc, out, pad)
                    return self.solve(rest, sc, out, ind, finish)
                return self.dist_choice(g, rest, sc, out, ind, finish)
        # 4. A => B with A known
        for i, g in enumerate(goals):
            if g[0] == "implies" and self.known(g[1], sc):
                rest = goals[:i] + goals[i + 1:]
                out.append(f"{pad}if {_strip(self.pe(g[1], sc))}:")
                self.solve([g[2]] + rest, sc.copy(), out, ind + 1, finish)
                return self.solve(rest, sc, out, ind, finish)
        # 5. disjunctions: try each case with the rest of the predicate
        for i, g in enumerate(goals):
            if g[0] == "or":
                rest = goals[:i] + goals[i + 1:]
                cases = []

                def walk(x):
                    if x[0] == "or":
                        walk(x[1])
                        walk(x[2])
                    else:
                        cases.append(x)
                walk(g)
                self._cases(cases, rest, sc, out, ind, finish)
                return
        # 6. exists: its variables become unknowns, with their types as goals
        for i, g in enumerate(goals):
            if g[0] == "quant" and g[1] == "exists":
                new, sc = self._open_exists(g, sc)
                return self.solve(new + goals[:i] + goals[i + 1:], sc, out, ind, finish)
        # 7. a choice: v in S with S known and listable
        for i, g in enumerate(goals):
            if g[0] == "rel" and g[1] == "in" and g[2][0] == "name" \
                    and g[2][1] not in sc.b and not self.is_global(g[2][1]) \
                    and self.known(g[3], sc):
                try:
                    dom = self.domain(g[3], sc)
                except Untranslatable:
                    continue
                rest = goals[:i] + goals[i + 1:]
                v = g[2][1]
                sc = sc.copy()
                py = self.local(v, sc)
                out.append(f"{pad}for {py} in {dom}:")
                out.append(f"{pad}    try:")
                sc.b[v] = py
                self.solve(rest, sc, out, ind + 2, finish)
                out.append(f"{pad}    except _NoCase:")
                out.append(f"{pad}        pass")
                out.append(f"{pad}raise _NoCase({_short('no ' + v + ' in ' + unparse(g[3]) + ' works')!r})")
                return
        # 8. after-state variables nothing defines: keep them (INIT: an empty value)
        blocking, defined = set(), set()
        for g in goals:
            if g[0] != "typegoal":
                blocking |= self.unknowns(g, sc)
            if g[0] == "rel" and g[1] == "=":
                defined |= {side[1] for side in (g[2], g[3]) if side[0] == "name"}
        # only variables no equation would define: x' = y! with y! unknown is a
        # constraint to solve, not a reason to keep x
        defaults = sorted(z for z in blocking if z in sc.after and z not in defined)
        if defaults:
            sc = sc.copy()
            for z in defaults:
                self.default(z, sc, out, pad)
            return self.solve(goals, sc, out, ind, finish)
        hard = [g for g in goals if g[0] != "typegoal"]
        if not hard:
            finish(sc, out, ind)
            return
        raise Untranslatable("can't solve for " + ", ".join(sorted(blocking) or ["-"]),
                             [unparse(g) for g in hard])

    def _open_exists(self, g, sc):
        """The goals of exists x : T | P @ Q with x renamed to a fresh unknown."""
        sc = sc.copy()
        new = []
        mapping = {}
        for d in g[2]:
            if d[0] != "var":
                raise Untranslatable("schema references in a quantifier")
            mapping[d[1]] = f"{d[1]}#{self._counter()}"
        for d in g[2]:
            zn = mapping[d[1]]
            t = rename(d[2], mapping)
            sc.types[zn] = t
            new.append(("rel", "in", ("name", zn), t))
        body = [rename(x, mapping) for x in (g[3], g[4]) if x is not None]
        return new + body, sc

    @staticmethod
    def _as_exists(g):
        """exists for a goal that is one: e in {k : S | P @ t} is exists k : S | P @ t = e."""
        if g[0] == "quant" and g[1] == "exists":
            return g
        if g[0] == "rel" and g[1] == "in" and g[3][0] == "setcomp":
            _, decls, cond, term = g[3]
            if term is None:
                if len(decls) != 1 or decls[0][0] != "var":
                    return None
                term = ("name", decls[0][1])
            return ("quant", "exists", decls, cond, ("rel", "=", term, g[2]))
        return None

    def _solvable_exists(self, q, sc):
        """Whether every variable of the exists is fixed by an equation of its body
        whose other side names no variable of the exists."""
        if any(d[0] != "var" for d in q[2]):
            return False
        bound = {d[1] for d in q[2]}
        inner = sc.copy()
        for d in q[2]:
            inner.types[d[1]] = d[2]
        conj = _flatten([x for x in (q[3], q[4]) if x is not None])
        for v in bound:
            ok = False
            for c in conj:
                if c[0] != "rel" or c[1] != "=":
                    continue
                for side, other in ((c[2], c[3]), (c[3], c[2])):
                    fs = free_names(side) & bound
                    if fs == {v} and not (free_names(other) & bound) and \
                            _count_name(side, v) <= 2 and \
                            (side == ("name", v) or self._invert(side, other, v, inner) is not None):
                        ok = True
            if not ok:
                return False
        return True

    def _counter(self):
        self.fresh_n += 1
        return self.fresh_n

    def _cases(self, cases, rest, sc, out, ind, finish):
        pad = "    " * ind
        if len(cases) == 1:
            return self.solve([cases[0]] + rest, sc.copy(), out, ind, finish)
        out.append(f"{pad}try:")
        self.solve([cases[0]] + rest, sc.copy(), out, ind + 1, finish)
        out.append(f"{pad}except _NoCase:")
        out.append(f"{pad}    pass")
        return self._cases(cases[1:], rest, sc, out, ind, finish)

    def _definition(self, g, sc):
        if g[0] != "rel" or g[1] != "=":
            return None
        for side, other in ((g[2], g[3]), (g[3], g[2])):
            if side[0] == "name" and side[1] not in sc.b and not self.is_global(side[1]) \
                    and self.known(other, sc) and not _contains(other, ("promote", "dist")):
                return side[1], other
        return None

    def _solved(self, g, sc):
        """(x, e, exact) when goal g has at most one solution for its one unknown x,
        and e computes it: x = e inverted through +, -, unary minus, succ, * by a
        nonzero literal and x * x for a non-negative x, or x in {e}. Unless exact (whole
        division and square roots are not), the goal must still be tested."""
        if g[0] == "rel" and g[1] == "in" and g[2][0] == "name" and g[3][0] == "setlit" \
                and len(g[3][1]) == 1 and self.unknowns(g[2], sc) == {g[2][1]} \
                and self.known(g[3], sc):
            return g[2][1], g[3][1][0], True
        if g[0] != "rel" or g[1] != "=":
            return None
        for side, other in ((g[2], g[3]), (g[3], g[2])):
            if side[0] == "name" or not self.known(other, sc) or \
                    _contains(other, ("promote", "dist")):
                continue
            xs = self.unknowns(side, sc)
            if len(xs) != 1:
                continue
            [x] = xs
            if _count_name(side, x) > 2:
                continue
            inv = self._invert(side, other, x, sc)
            if inv is not None:
                return x, inv[0], inv[1]
        return None

    def _nonneg_var(self, x, sc):
        if self.nonneg(("name", x), sc):
            return True
        t = sc.types.get(x)
        return t is not None and t[0] == "bin" and t[1] == ".." and t[2][0] == "num" \
            and t[2][1] >= 0

    def _invert(self, side, target, x, sc):
        """(e, exact): side = target solved for x, or None."""
        exact = True
        while side != ("name", x):
            k = side[0]
            if k == "neg":
                side, target = side[1], ("neg", target)
            elif k == "apply" and side[1] == ("name", "succ"):
                side, target = side[2], ("bin", "-", target, ("num", 1))
            elif k == "bin" and side[1] == "*" and side[2] == side[3] == ("name", x):
                if not self._nonneg_var(x, sc):
                    return None
                side, target, exact = side[2], ("prefix", "isqrt", target), False
            elif k == "bin" and side[1] in ("+", "-", "*"):
                op, a, b = side[1], side[2], side[3]
                in_a, in_b = _count_name(a, x) > 0, _count_name(b, x) > 0
                if in_a and in_b:
                    return None
                if op == "+":
                    side, target = (a, ("bin", "-", target, b)) if in_a else \
                        (b, ("bin", "-", target, a))
                elif op == "-":
                    side, target = (a, ("bin", "+", target, b)) if in_a else \
                        (b, ("bin", "-", a, target))
                else:
                    k_ = b if in_a else a
                    if k_[0] != "num" or k_[1] == 0:
                        return None
                    side, target = (a if in_a else b), ("bin", "div", target, k_)
                    exact = exact and abs(k_[1]) == 1
            else:
                return None
        return target, exact

    def local(self, z, sc):
        if z.endswith("!"):
            return self.fresh(z[:-1] + "_out")
        return self.fresh(z.replace("#", "_"))

    def assign(self, v, e, sc, out, pad):
        self.partial = False
        code = self.ex(e, sc)
        base = v.rstrip("'")
        if v in sc.after and code == f"self.{self.attr(base)}":
            sc.b[v] = code  # unchanged: no assignment needed
        elif re.fullmatch(r"[A-Za-z_]\w*(\.\w+)?", code) and not v.endswith("!"):
            sc.b[v] = code
        elif _strip(code) in sc.memo:
            sc.b[v] = sc.memo[_strip(code)]  # the same value was worked out already
        else:
            py = self.local(v, sc)
            out.append(wrap(f"{pad}{py} = {_strip(code)}"))
            sc.b[v] = py
            if not re.fullmatch(r"-?\d+|'[^']*'|True|False|frozenset\(\)|Seq\(\)", _strip(code)):
                sc.memo[_strip(code)] = py
        if self.nonneg(e, sc):
            sc.nonneg.add(v)

    def default(self, z, sc, out, pad):
        base = z[:-1]
        if sc.mode == "op":
            sc.b[z] = f"self.{self.attr(base)}"
            return
        t = self.resolve_type(sc.types.get(z, ("name", "?")))
        val = None
        if t[0] == "name":
            if t[1] in INT_TYPES:
                val = "1" if t[1] == "N1" else "0"
            elif t[1] == self.bool_type:
                val = "False"
            elif t[1] in self.spec.freetypes:
                val = repr(self.spec.freetypes[t[1]][0])
        elif t[0] == "arrow" or (t[0] == "prefix" and t[1] in ("P", "F")):
            val = "frozenset()"
        elif t[0] == "prefix" and t[1] in ("seq", "iseq"):
            val = self.need("Seq") + "()"
        if val is None:
            raise Untranslatable(f"nothing gives {z} a value, and its type "
                                 f"{unparse(t)} has no obvious starting value")
        self.notes.append(f"{self.where}: {z} is not constrained; it starts as {val}")
        py = self.local(z, sc)
        out.append(f"{pad}{py} = {val}  # not constrained by the spec")
        sc.b[z] = py
        if val in ("0", "1"):
            sc.nonneg.add(z)

    # -- Object-Z: other objects ----------------------------------------------------------

    def _ctx(self, sc):
        return {z: t for z, t in sc.types.items()}

    def _target(self, obj, sc, opname):
        cls = sc.cls
        if cls is None:
            raise Untranslatable(f"{unparse(obj)}.{opname} outside a class")
        cname = class_of(self.spec, cls, obj, self._ctx(sc))
        if cname is None:
            raise Untranslatable(f"can't tell the class of {unparse(obj)}")
        target = self.spec.classes[cname]
        return cname, target

    def _promote_ready(self, g, sc):
        _, obj, opname, _pre = g
        if opname == "INIT":
            # an object to create: v'.INIT (or v.INIT) with v unknown
            return obj[0] == "name" and obj[1] not in sc.b and not self.is_global(obj[1])
        if not self.known(obj, sc):
            return False
        try:
            _, target = self._target(obj, sc, opname)
        except Untranslatable:
            return False
        sch = target.op_schemas.get(opname)
        return sch is not None and all(n in sc.b for n, _ in sch.inputs())

    def promote(self, g, sc, out, pad):
        _, obj, opname, _pre = g
        cname, target = self._target(obj, sc, opname)
        if opname == "INIT":
            if target.init.inputs():
                raise Untranslatable(f"{unparse(obj)}.INIT: creating an object whose INIT "
                                     f"has inputs")
            py = self.local(obj[1], sc)
            out.append(f"{pad}{py} = {cname}()")
            sc.b[obj[1]] = py
            return
        self.call_plan(self.ex(obj, sc), target, opname, sc, out, pad)

    def call_plan(self, objcode, target, opname, sc, out, pad, loop_eff=None):
        sch = target.op_schemas[opname]
        args = ", ".join(f"{py_param(n)}={sc.b[n]}" for n, _ in sch.inputs())
        n = self._counter()
        ch, o, e = f"ch{n}", f"out{n}", f"eff{n}"
        for x in (ch, o, e):
            self.local_names.add(x)
        out.append(f"{pad}{ch}, {o}, {e} = {objcode}._plan_{snake(opname)}({args})")
        if loop_eff:
            out.append(f"{pad}{loop_eff} = {loop_eff} + {e} + [({objcode}, {ch})]")
        else:
            eff = self.fresh("effects")
            prev = "" if sc.eff == "[]" else f"{sc.eff} + "
            out.append(f"{pad}{eff} = {prev}{e} + [({objcode}, {ch})]")
            sc.eff = eff
        for name, _ in sch.outputs():
            if name in sc.b:
                out.append(f"{pad}if {o}[{name!r}] != {sc.b[name]}:")
                out.append(f"{pad}    raise _NoCase({name + ' differs'!r})")
            else:
                py = self.local(name, sc)
                out.append(f"{pad}{py} = {o}[{name!r}]")
                sc.b[name] = py

    def _dist_names(self, g):
        return {z for d in g[2] if d[0] == "var" for z in free_names(d[2])} | \
            {z for z in free_names(g[3])} - {d[1] for d in g[2] if d[0] == "var"}

    def _dist_body(self, g, sc):
        decls = [d for d in g[2] if d[0] == "var"]
        if len(decls) != 1:
            raise Untranslatable(f"{unparse(g)}: one variable only")
        v, t = decls[0][1], decls[0][2]
        inner = sc.copy()
        py = self.fresh(v)
        inner.b[v] = py
        inner.types[v] = t
        return py, inner, _flatten([g[3]]), t

    def dist_and(self, g, sc, out, pad):
        py, inner, body, t = self._dist_body(g, sc)
        eff = self.fresh("effects")
        out.append(f"{pad}{eff} = {sc.eff}")
        out.append(f"{pad}for {py} in {self.domain(t, sc)}:")
        self._straight(body, inner, out, pad + "    ", eff)
        sc.eff = eff

    def dist_choice(self, g, rest, sc, out, ind, finish):
        pad = "    " * ind
        py, inner, body, t = self._dist_body(g, sc)
        out.append(f"{pad}for {py} in {self.domain(t, sc)}:")
        out.append(f"{pad}    try:")
        before = inner.eff
        eff = self.fresh("effects")
        out.append(f"{pad}        {eff} = {before}")
        self._straight(body, inner, out, pad + "        ", eff)
        inner.eff = eff
        inner.b.pop(g[2][0][1], None)
        self.solve(rest, inner, out, ind + 2, finish)
        out.append(f"{pad}    except _NoCase:")
        out.append(f"{pad}        pass")
        out.append(f"{pad}raise _NoCase('no object can do it')")

    def _straight(self, body, sc, out, pad, eff):
        """Code for the body of 'and a : S @ ...': tests and a.Op only."""
        for g in body:
            if g[0] == "promote" and g[2] != "INIT":
                if not self._promote_ready(g, sc):
                    raise Untranslatable(f"{unparse(g)}: inputs not known")
                _, target = self._target(g[1], sc, g[2])
                if target.op_schemas[g[2]].outputs():
                    raise Untranslatable(f"{unparse(g)}: outputs of an operation applied "
                                         f"to every object")
                self.call_plan(self.ex(g[1], sc), target, g[2], sc, out, pad, loop_eff=eff)
            elif self.known(g, sc):
                out.append(f"{pad}if not ({_strip(self.pe(g, sc))}):")
                out.append(f"{pad}    raise _NoCase({_short(unparse(g))!r})")
            else:
                raise Untranslatable(f"{unparse(g)} inside an operation applied to every "
                                     f"object")

    # -- classes ---------------------------------------------------------------------

    def compile(self) -> CompileResult:
        sp = self.spec
        if sp.state is None:
            raise Untranslatable("no state schema found (no operation uses Delta or Xi)")
        targets = []
        if self.oz:
            for name, cls in sp.classes.items():
                targets.append((cls, cls.state, cls.init, list(cls.op_schemas.values()),
                                cls.parents))
        else:
            targets.append((None, sp.state, sp.init, list(sp.operations), []))
        for _, st, _, ops, _ in targets:
            self.method_names |= {snake(o.name) for o in ops} | {"abstract_state"}
        params = set()
        for _, _, init, ops, _ in targets:
            for s in ops + ([init] if init else []):
                params |= {py_param(n) for n, _ in s.inputs()}
        consts_code = self.constants(params)
        defines_code = self.defines(params)
        classes_code = [self.compile_class(*t) for t in targets]
        head = self.header()
        parts = [head, "class PreconditionError(Exception):\n"
                       "    \"\"\"No case of the operation's schema applies.\"\"\"",
                 "class _NoCase(Exception):\n    \"\"\"The case being tried does not apply.\"\"\""]
        for name in RUNTIME:  # helpers in a fixed order
            if name in self.used:
                parts.append(RUNTIME[name])
        if consts_code:
            parts.append(consts_code)
        if defines_code:
            parts.append(defines_code)
        parts += classes_code
        code = "\n\n\n".join(p.rstrip() for p in parts if p) + "\n"
        return CompileResult(code, self.gaps, self.notes, self.translated)

    def header(self):
        lines = [f'"""Implementation of {self.source}, written by the URM compiler (zspec2py '
                 f'compile).', "",
                 "Each operation Op is _plan_op(), which works out the change without making it",
                 "and returns (changes, outputs, effects), and op(), which makes it. The code",
                 "is translated from the schemas, so regenerate it rather than editing it."]
        if self.gaps:
            lines += ["", "Not translated (stubs raise NotImplementedError):"]
            lines += [f"  {g.where}: {g.reason}" for g in self.gaps]
        lines.append('"""')
        return "\n".join(lines)

    def constants(self, params):
        sp = self.spec
        if not sp.constants:
            return ""
        values = choose_constants(sp)
        if values is None:
            self.gaps.append(Gap("CONSTANTS", "no values found that satisfy the axiomatic "
                                              "definitions",
                                 [unparse(p) for _, p in sp.axdefs]))
            values = {}
        lines = ["CONSTANTS = {" + ", ".join(f"{n!r}: {v!r}" for n, v in values.items()) + "}"]
        for n, _ in sp.constants:
            py = ident(n)
            if py in params or py in RESERVED:
                py += "_const"
            self.globals[n] = py
            if n in values:
                lines.append(f"{py} = _from_py(CONSTANTS[{n!r}])" if not isinstance(
                    values[n], (int, bool, str)) else f"{py} = CONSTANTS[{n!r}]")
                if not isinstance(values[n], (int, bool, str)):
                    self.need("_from_py")
        if values:
            self.notes.append("constants: " + ", ".join(f"{n} = {v!r}" for n, v in
                                                        values.items())
                              + " (chosen to satisfy the axiomatic definitions)")
        return "\n".join(lines)

    def defines(self, params):
        sp = self.spec
        lines = []
        for n, e in sp.defines.items():
            if self.kind_of_type(e) in ("set", "seq", "tuple") and e[0] in ("prefix", "arrow",
                                                                            "cross"):
                continue  # a type abbreviation (X == P Y): not a value
            py = ident(n)
            if py in params or py in RESERVED:
                py += "_def"
            try:
                self.partial = False
                code = self.ex(e, None)
            except Untranslatable as err:
                lines.append(f"# {n} == {_short(unparse(e), 70)}: not translated ({err})")
                continue
            self.globals[n] = py
            lines.append(f"{py} = {code}  # {n} == {_short(unparse(e), 60)}"
                         if len(code) < 60 else f"# {n} == {_short(unparse(e), 70)}\n"
                                                + wrap(f"{py} = {code}"))
        return "\n".join(lines)

    def compile_class(self, cls, state, init, ops, parents):
        name = state.name
        base = f"({', '.join(parents)})" if parents else ""
        doc = f"State schema {name}" + (f" (Object-Z class {name})" if cls else "")
        lines = [f"class {name}{base}:", f'    """{doc}."""', ""]
        inv = set(_flatten([state.pred]))
        # constructor
        init_in = init.inputs() if init else []
        params = "".join(f", {py_param(n)}" for n, _ in init_in)
        lines.append(f"    def __init__(self{params}):")
        lines.append(f'        """{init.name if init else "Initial state"}."""')
        conv = ", ".join(f"{self._from(py_param(n), t)}" for n, t in init_in)
        args = conv
        lines.append(f"        changes = self._plan_init({args})")
        lines.append("        for k, v in changes.items():")
        lines.append("            setattr(self, k, v)")
        lines.append("")
        self.where = f"{name}.INIT" if self.oz else (init.name if init else "init")
        lines += self.plan_init(cls, state, init, init_in)
        lines.append("")
        # abstract_state
        lines.append("    def abstract_state(self):")
        items = []
        for n, t in state.decls:
            d = self.descriptor(t)
            v = f"self.{self.attr(n)}"
            if d != ("id",):
                self.need("_to_py")
                v = f"_to_py({v}, {d!r})"
            items.append(f"{n!r}: {v}")
        lines.append("        return {" + ", ".join(items) + "}")
        if cls is not None:
            lines.append("")
            lines += self.is_init(cls, state)
        for op in ops:
            lines.append("")
            self.where = f"{name}.{op.name}" if self.oz else op.name
            visible = cls is None or cls.is_visible(op.name)
            lines += self.compile_op(cls, state, op, inv, visible)
        return "\n".join(lines)

    def _from(self, py, t):
        if self.descriptor(t) == ("id",):
            return py
        self.need("_from_py")
        return f"_from_py({py})"

    def plan_init(self, cls, state, init, init_in):
        self.local_names = set()
        args = "".join(f", {py_param(n)}" for n, _ in init_in)
        head = [f"    def _plan_init(self{args}):"]
        if init is None:
            self.gaps.append(Gap(self.where, "the spec has no initial-state schema"))
            return head + ["        raise NotImplementedError('no Init schema in the spec')"]
        self.local_names |= {py_param(n) for n, _ in init_in}
        after = {n + "'" for n in state.var_names}
        sc = Scope(cls, dict(init.decls), after, "init")
        for n, _ in init_in:
            sc.b[n] = py_param(n)
        goals = [("typegoal", n, t) for n, t in init.decls if n in after] + \
            _flatten([init.pred])
        body = []

        def finish(sc2, out, ind):
            pad = "    " * ind
            for n in state.var_names:  # variables INIT says nothing about
                if n + "'" not in sc2.b:
                    self.default(n + "'", sc2, out, pad)
            items = ", ".join(f"{self.attr(n)!r}: {sc2.b[n + chr(39)]}" for n in state.var_names)
            out.append(f"{pad}return {{{items}}}")
        try:
            self.solve(goals, sc, body, 2, finish)
        except Untranslatable as e:
            self.gaps.append(Gap(self.where, str(e.args[0]),
                                 e.args[1] if len(e.args) > 1 else []))
            return head + [f'        """{init.name}: not translated."""',
                           f"        raise NotImplementedError({_short(str(e.args[0]))!r})"]
        return head + [f'        """{init.name}: the initial values."""'] + body

    def is_init(self, cls, state):
        self.local_names = set()
        sc = Scope(cls, dict(cls.init.decls), set(), "op")
        for n in state.var_names:
            sc.b[n + "'"] = f"self.{self.attr(n)}"
            sc.b[n] = f"self.{self.attr(n)}"
        try:
            body = self.pe(cls.init.pred, sc)
        except Untranslatable as e:
            body = None
            err = str(e.args[0])
        lines = ["    def _is_init(self):", f'        """Whether the state satisfies {cls.name}\'s '
                                               f'INIT."""']
        if body is None:
            return lines + [f"        raise NotImplementedError({_short(err)!r})"]
        return lines + [f"        return {_strip(body)}"]

    def compile_op(self, cls, state, op, inv, visible):
        self.local_names = set()
        meth = snake(op.name)
        ins, outs = op.inputs(), op.outputs()
        params = "".join(f", {py_param(n)}" for n, _ in ins)
        lines = []
        if visible:
            lines.append(f"    def {meth}(self{params}):")
            lines.append(f'        """{op.name}."""')
            args = ", ".join(self._from(py_param(n), t) for n, t in ins)
            lines.append("        try:")
            lines.append(f"            changes, outputs, effects = self._plan_{meth}({args})")
            lines.append("        except _NoCase as e:")
            lines.append(f"            raise PreconditionError(f\"{op.name}: {{e}}\") from None")
            self.need("_commit")
            lines.append("        _commit(self, changes, effects)")
            if outs:
                items = []
                for n, t in outs:
                    d = self.descriptor(t)
                    key = strip_decoration(n)
                    v = f"outputs[{n!r}]"
                    if d != ("id",):
                        self.need("_to_py")
                        v = f"_to_py({v}, {d!r})"
                    items.append((key, n, v))
                # outputs the case leaves unconstrained are None: leave them out
                lines.append("        result = {" + ", ".join(f"{k!r}: {v}" for k, n, v in items)
                             + "}")
                lines.append("        return {k: v for k, v in result.items() if v is not None}")
            lines.append("")
        self.local_names |= {py_param(n) for n, _ in ins}
        lines.append(f"    def _plan_{meth}(self{params}):")
        after = {n + "'" for n in state.var_names}
        sc = Scope(cls, dict(op.decls), after, "op")
        for n in state.var_names:
            sc.b[n] = f"self.{self.attr(n)}"
        for n, _ in ins:
            sc.b[n] = py_param(n)
        for g in inv:  # the invariant holds before every operation
            try:
                if self.known(g, sc):
                    sc.tested.add(_strip(self.pe(g, sc)))
            except Untranslatable:
                pass
        goals = [g for g in _flatten([op.pred]) if g not in inv]
        typegoals = [("typegoal", n, t) for n, t in op.decls
                     if (n in after or n.endswith("!")) and t[0] == "name"
                     and t[1] in ("N", "N1")]
        body = []

        def finish(sc2, out, ind):
            pad = "    " * ind
            ch = []
            for n in state.var_names:
                v = sc2.b.get(n + "'", f"self.{self.attr(n)}")
                if v != f"self.{self.attr(n)}":
                    ch.append(f"{self.attr(n)!r}: {v}")
            os = ", ".join(f"{n!r}: {sc2.b.get(n, 'None')}" for n, _ in outs)
            out.append(f"{pad}return {{{', '.join(ch)}}}, {{{os}}}, {sc2.eff}")
        try:
            self.solve(goals + typegoals, sc, body, 2, finish)
        except Untranslatable as e:
            self.gaps.append(Gap(self.where, str(e.args[0]),
                                 e.args[1] if len(e.args) > 1 else []))
            what = "; ".join(e.args[1]) if len(e.args) > 1 else ""
            return lines + [
                f'        """{op.name}: NOT TRANSLATED ({_short(str(e.args[0]), 60)}).',
                "",
                "        Return (changes, outputs, effects): changes maps attribute names to",
                "        new values, outputs maps output names (with !) to values, effects",
                "        lists (object, changes) for operations applied to other objects.",
                "        Raise _NoCase when no case of the schema applies.",
                f"        Untranslated: {_short(what, 200)}",
                '        """',
                f"        raise NotImplementedError({op.name + ' was not translated'!r})"]
        self.translated.append(self.where)
        return lines + [f'        """{op.name}: work out the change; _NoCase if no case '
                        f'applies."""'] + body


WIDTH = 92


def _top_split(inner, sep):
    """Split at sep where no bracket or string is open."""
    parts, depth, cur, i, quote = [], 0, [], 0, None
    while i < len(inner):
        ch = inner[i]
        if quote:
            cur.append(ch)
            if ch == quote and inner[i - 1] != "\\":
                quote = None
            i += 1
            continue
        if ch in "'\"":
            quote = ch
        elif ch in "([{":
            depth += 1
        elif ch in ")]}":
            depth -= 1
        if depth == 0 and inner.startswith(sep, i):
            parts.append("".join(cur))
            cur = []
            i += len(sep)
            continue
        cur.append(ch)
        i += 1
    parts.append("".join(cur))
    return parts


def _wrap_expr(code, col):
    """code laid out over several lines; col is the column it starts at."""
    if len(code) + col <= WIDTH:
        return code
    m = re.match(r"^([\w.]*)([(\[{])", code)
    if not m or not _balanced_atom(code):
        return code
    head, opener = m.group(1), m.group(2)
    inner = code[len(head) + 1:-1]
    close = code[-1]
    c = col + len(head) + 1  # where the bracket's contents start
    pad = " " * c
    parts = [p.strip() for p in _top_split(inner, ",")]
    trailing = parts and parts[-1] == ""
    if trailing:
        parts = parts[:-1]
    if len(parts) > 1:
        body = (",\n" + pad).join(_wrap_expr(p, c) for p in parts)
        return f"{head}{opener}{body}{',' if trailing else ''}{close}"
    one = parts[0] if parts else ""
    ite = _top_split(one, " if ")
    if len(ite) == 2:
        cond_else = _top_split(ite[1], " else ")
        if len(cond_else) == 2:
            return (f"{head}{opener}{_wrap_expr(ite[0].strip(), c)}\n{pad}"
                    f"if {_wrap_expr(cond_else[0].strip(), c + 3)}\n{pad}"
                    f"else {_wrap_expr(cond_else[1].strip(), c + 5)}{close}")
    for kw in (" for ", " and ", " or "):
        bits = _top_split(one, kw)
        if len(bits) > 1:
            out = _wrap_expr(bits[0].strip(), c)
            for b in bits[1:]:
                k = kw.strip() + " "
                out += "\n" + pad + k + _wrap_expr(b.strip(), c + len(k))
            return f"{head}{opener}{out}{close}"
    return f"{head}{opener}{_wrap_expr(one, c)}{close}"


def wrap(line):
    """An assignment line, wrapped when it is long."""
    if len(line) <= WIDTH:
        return line
    m = re.match(r"^(\s*[\w.]+ = )(.*)$", line)
    if not m:
        return line
    lead, code = m.group(1), m.group(2)
    if not _balanced_atom(code):
        code = f"({code})"
    return lead + _wrap_expr(code, len(lead))


def _balanced_atom(code):
    """True when code is a single name, call or fully parenthesized expression."""
    if re.fullmatch(r"[\w.]+", code):
        return True
    depth = 0
    for i, ch in enumerate(code):
        if ch in "([{":
            depth += 1
        elif ch in ")]}":
            depth -= 1
            if depth == 0 and i != len(code) - 1:
                return False
    return True


def _strip(code):
    """Drop one pair of outer parentheses that wrap the whole expression."""
    if code.startswith("(") and code.endswith(")") and _balanced_atom(code) and \
            not code.endswith(",)"):
        inner = code[1:-1]
        depth = 0
        for ch in inner:
            depth += ch in "([{"
            depth -= ch in ")]}"
            if depth < 0:
                return code
        return inner
    return code


def _short(s, n=100):
    s = re.sub(r"#\d+", "", " ".join(s.split()))  # k#1: a renamed bound variable
    return s if len(s) <= n else s[:n - 3] + "..."


def choose_constants(spec: Spec):
    """Values for the axiomatic constants that satisfy their predicates, found by
    search: numbers near those written in the predicate and 0 .. 10, largest first."""
    from .evaluator import Env, IntType, Undefined, Unevaluable, evaluate, holds, member
    universe = {g: [f"{g}_{i}" for i in range(1, 5)] for g in spec.given}
    values = {}
    for decls, pred in spec.axdefs:
        nums = set(range(0, 11))

        def walk(x):
            if isinstance(x, tuple) and x:
                if x[0] == "num":
                    nums.update({x[1] - 1, x[1], x[1] + 1})
                for c in x[1:]:
                    walk(c)
        walk(pred)
        cands = []
        env = Env(spec, values, universe, {})
        for n, t in decls:
            try:
                ty = evaluate(t, env)
            except (Undefined, Unevaluable):
                return None
            if isinstance(ty, IntType):
                cands.append(sorted((v for v in nums if member(v, ty)), reverse=True))
            elif getattr(ty, "finite", False) or isinstance(ty, frozenset):
                try:
                    cands.append(sorted(ty.enumerate() if hasattr(ty, "enumerate") else ty,
                                        key=repr))
                except Unevaluable:
                    return None
            else:
                return None
        found = None
        for combo in itertools.islice(itertools.product(*cands), 20000):
            b = dict(zip((n for n, _ in decls), combo))
            try:
                if holds(pred, Env(spec, {**values, **b}, universe, {})):
                    found = b
                    break
            except (Undefined, Unevaluable):
                continue
        if found is None:
            return None
        values.update(found)
    return values


def compile_spec(spec: Spec, source_name="the spec") -> CompileResult:
    return Compiler(spec, source_name).compile()


def compile_file(path, dialect=None) -> CompileResult:
    path = Path(path)
    spec = load_spec(path.read_text(encoding="utf-8"), dialect_for(path, dialect))
    return compile_spec(spec, path.name)
