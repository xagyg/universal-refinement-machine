"""Semantic model: resolves schema inclusion, Delta/Xi, decoration and schema
calculus into normalized schemas, and works out the state, Init and operations."""
from __future__ import annotations

import re
from dataclasses import dataclass, field

from .lexer import ZSyntaxError
from .parser import Paragraph, conj, extract_annotations, parse_document


@dataclass
class Schema:
    name: str
    decls: list  # [(name, type_expr)]
    pred: tuple
    states: set = field(default_factory=set)  # state schemas named by Delta/Xi
    primed_includes: set = field(default_factory=set)  # schemas included as S'
    components: set = field(default_factory=set)  # schemas referenced
    line: int = 0

    @property
    def var_names(self):
        return [n for n, _ in self.decls]

    def inputs(self):
        return [(n, t) for n, t in self.decls if n.endswith("?")]

    def outputs(self):
        return [(n, t) for n, t in self.decls if n.endswith("!")]


@dataclass
class Spec:
    text: str
    given: list = field(default_factory=list)
    freetypes: dict = field(default_factory=dict)  # name -> [constants]
    defines: dict = field(default_factory=dict)  # name -> expr
    axdefs: list = field(default_factory=list)  # [(decls, pred)]
    schemas: dict = field(default_factory=dict)
    state: Schema | None = None
    init: Schema | None = None
    operations: list = field(default_factory=list)
    driver: str | None = None  # informal '%% driver:' description of main()
    dialect: str = "z"  # 'z' or 'objectz'
    classes: dict = field(default_factory=dict)  # Object-Z: name -> ZClass (flattened)
    system: str | None = None  # Object-Z: the class the checker drives

    @property
    def constants(self):
        return [(n, t) for decls, _ in self.axdefs for n, t in decls]

    def free_constant(self, name):
        for ft, consts in self.freetypes.items():
            if name in consts:
                return ft
        return None


# -- AST utilities ------------------------------------------------------------

def bound_names(decls):
    return {d[1] for d in decls if d[0] == "var"}


def rename(node, mapping):
    """Rename free occurrences of names according to mapping."""
    if not isinstance(node, tuple) or not node:
        return node
    kind = node[0]
    if kind == "name":
        return ("name", mapping.get(node[1], node[1]))
    if kind == "schemaref":
        return node
    if kind in ("quant", "setcomp"):
        if kind == "quant":
            _, q, decls, cond, body = node
        else:
            _, decls, cond, body = node
        inner = {k: v for k, v in mapping.items() if k not in bound_names(decls)}
        new_decls = tuple(("var", d[1], rename(d[2], mapping)) if d[0] == "var" else d
                          for d in decls)
        cond = rename(cond, inner) if cond is not None else None
        body = rename(body, inner) if body is not None else None
        return ("quant", q, new_decls, cond, body) if kind == "quant" else \
            ("setcomp", new_decls, cond, body)
    return tuple(rename(c, mapping) if isinstance(c, tuple) else c for c in node)


def free_names(node, bound=frozenset()):
    out = set()
    if not isinstance(node, tuple) or not node:
        return out
    kind = node[0]
    if kind == "name":
        if node[1] not in bound:
            out.add(node[1])
        return out
    if kind in ("quant", "setcomp"):
        decls = node[2] if kind == "quant" else node[1]
        rest = node[3:] if kind == "quant" else node[2:]
        nb = set(bound)
        for d in decls:
            if d[0] == "var":
                out |= free_names(d[2], frozenset(nb))
                nb.add(d[1])
        for r in rest:
            if r is not None:
                out |= free_names(r, frozenset(nb))
        return out
    for c in node[1:]:
        if isinstance(c, tuple):
            out |= free_names(c, bound)
        elif isinstance(c, (list,)):
            for x in c:
                out |= free_names(x, bound)
    return out


def substitute(node, mapping):
    """Replace free occurrences of names by expressions (mapping: name -> AST)."""
    if not isinstance(node, tuple) or not node or not mapping:
        return node
    kind = node[0]
    if kind == "name":
        return mapping.get(node[1], node)
    if kind == "schemaref":
        return node
    if kind in ("quant", "setcomp", "dist"):
        if kind == "quant":
            _, q, decls, cond, body = node
        elif kind == "setcomp":
            _, decls, cond, body = node
        else:
            _, q, decls, body = node
            cond = None
        inner = {k: v for k, v in mapping.items() if k not in bound_names(decls)}
        new_decls = tuple(("var", d[1], substitute(d[2], mapping)) if d[0] == "var" else d
                          for d in decls)
        cond = substitute(cond, inner) if cond is not None else None
        body = substitute(body, inner) if body is not None else None
        if kind == "quant":
            return ("quant", q, new_decls, cond, body)
        if kind == "setcomp":
            return ("setcomp", new_decls, cond, body)
        return ("dist", q, new_decls, body)
    return tuple(substitute(c, mapping) if isinstance(c, tuple) else c for c in node)


def _flat_conjuncts(pred):
    if pred[0] == "and":
        return _flat_conjuncts(pred[1]) + _flat_conjuncts(pred[2])
    return [] if pred == ("bool", True) else [pred]


def exists_one_point(decls, pred):
    """exists decls @ pred, simplified by the one-point rule: a variable with a
    conjunct v = e (e not mentioning v) is replaced by e. Variables left over stay
    existentially quantified."""
    parts = _flat_conjuncts(pred)
    left = []
    for v, t in decls:
        found = None
        for i, c in enumerate(parts):
            if c[0] == "rel" and c[1] == "=":
                for side, other in ((c[2], c[3]), (c[3], c[2])):
                    if side == ("name", v) and v not in free_names(other):
                        found = (i, other)
                        break
            if found:
                break
        if found is None:
            left.append((v, t))
            continue
        i, e = found
        parts = [substitute(c, {v: e}) for j, c in enumerate(parts) if j != i]
    body = conj(parts)
    if left:
        return ("quant", "exists", tuple(("var", v, t) for v, t in left), None, body)
    return body


def prime(name):
    if name.endswith(("?", "!")):
        return name
    return name + "'"


# -- building -------------------------------------------------------------------

DIALECTS = ("z", "objectz")


def dialect_for(path, dialect: str | None = None) -> str:
    """The dialect of a spec file: the one asked for, else 'objectz' for .oz files."""
    if dialect:
        if dialect not in DIALECTS:
            raise ZSyntaxError(f"unknown dialect {dialect!r}; use one of {', '.join(DIALECTS)}")
        return dialect
    return "objectz" if str(path).lower().endswith(".oz") else "z"


def load_spec_file(path, dialect: str | None = None) -> Spec:
    from pathlib import Path
    return load_spec(Path(path).read_text(encoding="utf-8"), dialect_for(path, dialect))


def load_spec(text: str, dialect: str = "z") -> Spec:
    dialect = dialect_for("", dialect)
    paras = parse_document(text, dialect)
    spec = Spec(text=text, dialect=dialect)
    notes = extract_annotations(text)[1]
    spec.driver = notes.get("driver") or None
    for p in paras:
        try:
            _add_paragraph(spec, p)
        except ZSyntaxError:
            raise
        except KeyError as e:
            raise ZSyntaxError(f"line {p.line}: unknown schema {e.args[0]!r}") from None
    if spec.classes:
        _choose_system(spec, notes.get("system"))
    else:
        _classify(spec)
    return spec


def _add_paragraph(spec: Spec, p: Paragraph):
    if p.kind == "given":
        spec.given.extend(p.extra)
    elif p.kind == "freetype":
        spec.freetypes[p.name] = list(p.extra)
    elif p.kind == "define":
        spec.defines[p.name] = p.extra
    elif p.kind == "axdef":
        decls = _resolve_decls(spec, p.decls, p.line)
        spec.axdefs.append((decls.decls, conj([decls.pred, p.pred])))
    elif p.kind == "schema":
        s = _resolve_decls(spec, p.decls, p.line)
        s.name = p.name
        s.pred = conj([s.pred, p.pred]) if p.pred != ("bool", True) else s.pred
        undeclared = sorted(n for n in free_names(p.pred)
                            if n.endswith("!") and n not in s.var_names)
        if undeclared:
            n = undeclared[0]
            raise ZSyntaxError(
                f"line {p.line}: schema {p.name} uses output {n} but does not declare it. "
                f"If you meant not-equals, write '{n[:-1]} /= ...': '{n[:-1]}!=' reads as "
                f"the output {n} followed by '='")
        spec.schemas[p.name] = s
    elif p.kind == "class":
        _add_class(spec, p)
    elif p.kind == "schemaexpr":
        s = _schema_from_expr(spec, p.extra)
        s.name = p.name
        s.line = p.line
        spec.schemas[p.name] = s


def _include(spec: Spec, name: str, primed: bool) -> Schema:
    base = spec.schemas[name]
    if not primed:
        return Schema(name, list(base.decls), base.pred, set(base.states),
                      set(base.primed_includes), {name} | base.components)
    mapping = {n: prime(n) for n in base.var_names}
    decls = [(prime(n), rename(t, mapping)) for n, t in base.decls]
    return Schema(name + "'", decls, rename(base.pred, mapping), set(base.states),
                  {name} | base.primed_includes, {name} | base.components)


def _ref(spec: Spec, mode: str, name: str, primed: bool) -> Schema:
    if mode == "":
        return _include(spec, name, primed)
    plain = _include(spec, name, False)
    dashed = _include(spec, name, True)
    s = _merge([plain, dashed], "and")
    s.states.add(name)
    s.primed_includes.discard(name)
    if mode == "Xi":
        eqs = [("rel", "=", ("name", prime(n)), ("name", n)) for n in plain.var_names]
        s.pred = conj([s.pred] + eqs)
    return s


def _merge(parts: list[Schema], how: str) -> Schema:
    decls, seen = [], {}
    for part in parts:
        for n, t in part.decls:
            if n in seen:
                continue
            seen[n] = t
            decls.append((n, t))
    preds = [p.pred for p in parts]
    if how == "and":
        pred = conj(preds)
    else:
        pred = preds[0]
        for q in preds[1:]:
            pred = ("or", pred, q)
    s = Schema("", decls, pred)
    for part in parts:
        s.states |= part.states
        s.primed_includes |= part.primed_includes
        s.components |= part.components
    return s


def _resolve_decls(spec: Spec, items, line) -> Schema:
    parts = []
    own = []
    for it in items:
        if it[0] == "var":
            own.append((it[1], it[2]))
        elif it[0] == "delta":
            raise ZSyntaxError(f"line {line}: a Delta(...) list belongs in an operation "
                               f"of an Object-Z class; for a plain Z schema write "
                               f"'Delta S'")
        else:
            _, mode, name, primed = it
            if name not in spec.schemas:
                raise ZSyntaxError(f"line {line}: unknown schema {name!r}")
            parts.append(_ref(spec, mode, name, primed))
    s = _merge(parts, "and") if parts else Schema("", [], ("bool", True))
    known = set(s.var_names)
    for n, t in own:
        if n not in known:
            s.decls.append((n, t))
    s.line = line
    return s


def _schema_from_expr(spec: Spec, e) -> Schema:
    if e[0] == "ref":
        return _ref(spec, e[1], e[2], e[3])
    left = _schema_from_expr(spec, e[1])
    right = _schema_from_expr(spec, e[2])
    return _merge([left, right], e[0])


def _classify(spec: Spec):
    counts: dict[str, int] = {}
    for s in spec.schemas.values():
        for st in s.states:
            counts[st] = counts.get(st, 0) + 1
    if not counts:
        # no Delta/Xi: fall back to a schema named like a state with an Init
        for name in spec.schemas:
            if any(_is_init_name(n, name) for n in spec.schemas):
                counts[name] = 1
                break
    if not counts:
        return
    state_name = max(counts, key=lambda k: counts[k])
    spec.state = spec.schemas[state_name]
    inits = [s for n, s in spec.schemas.items()
             if state_name in s.primed_includes and state_name not in s.states]
    named = [s for s in inits if _is_init_name(s.name, state_name)]
    spec.init = (named or inits or [None])[0]
    ops = [s for s in spec.schemas.values() if state_name in s.states]
    used = set()
    for s in ops:
        used |= s.components - {s.name}
    spec.operations = [s for s in ops if s.name not in used]


# -- Object-Z classes -------------------------------------------------------------

@dataclass
class ZOp:
    name: str
    delta: set  # primary variables the operation may change
    decls: list  # its own declarations (inputs, outputs, locals)
    pred: tuple
    line: int = 0
    expr: tuple | None = None  # 'Op == A and B' over the class's operations


@dataclass
class ZClass:
    """An Object-Z class with inheritance flattened in."""
    name: str
    line: int
    params: list = field(default_factory=list)
    visible: list | None = None  # None: everything is visible
    parents: list = field(default_factory=list)
    constants: list = field(default_factory=list)  # [(decls, pred)]
    primary: list = field(default_factory=list)  # [(name, type)]
    secondary: list = field(default_factory=list)  # [(name, type)]
    invariant: tuple = ("bool", True)
    init_decls: list = field(default_factory=list)  # INIT inputs (a URM extension)
    init_pred: tuple = ("bool", True)
    ops: dict = field(default_factory=dict)  # name -> ZOp, in definition order
    # the class as plain Z schemas (state, INIT, each operation over Delta state)
    state: Schema | None = None
    init: Schema | None = None
    op_schemas: dict = field(default_factory=dict)

    @property
    def state_names(self):
        return [n for n, _ in self.primary + self.secondary]

    def is_visible(self, name):
        return self.visible is None or name in self.visible

    @property
    def operations(self):
        """The operations an implementation exposes: the visible ones."""
        return [self.op_schemas[n] for n in self.ops if self.is_visible(n)]


def _add_class(spec: Spec, p: Paragraph):
    cd = p.extra
    if p.name in spec.classes or p.name in spec.schemas:
        raise ZSyntaxError(f"line {p.line}: {p.name} is already defined")
    cls = ZClass(p.name, p.line, list(cd.params), cd.visible,
                 [name for name, _, _ in cd.parents])
    for g in cd.params:
        if g not in spec.given:
            spec.given.append(g)
    for parent, renames, line in cd.parents:
        if parent not in spec.classes:
            raise ZSyntaxError(f"line {line}: class {p.name} inherits {parent!r}, which "
                               f"is not a class defined above it")
        _inherit(cls, spec.classes[parent], renames, line)
    own_init = None
    for m in cd.members:
        if m.kind == "state":
            decls = _plain_decls(spec, m.decls, m.line, "the state")
            _add_state_vars(cls, decls, cls.primary, m.line)
            _add_state_vars(cls, _plain_decls(spec, m.extra, m.line, "the state"),
                            cls.secondary, m.line)
            cls.invariant = conj([cls.invariant, m.pred])
        elif m.kind == "init":
            if own_init is not None:
                raise ZSyntaxError(f"line {m.line}: class {p.name} has two INIT blocks")
            own_init = m
            decls = _plain_decls(spec, m.decls, m.line, "INIT")
            for n, _ in decls:
                if not n.endswith("?"):
                    raise ZSyntaxError(f"line {m.line}: INIT can declare only inputs "
                                       f"(names ending in ?), not {n}")
            cls.init_decls = _merge_decls(cls.init_decls, decls)
            cls.init_pred = conj([cls.init_pred, m.pred])
        elif m.kind == "op":
            _add_op(spec, cls, m)
        elif m.kind == "axdef":
            decls = _plain_decls(spec, m.decls, m.line, "a class constant")
            cls.constants.append((decls, m.pred))
            spec.axdefs.append((decls, m.pred))
        elif m.kind == "opexpr":
            if m.name in cls.ops and cls.ops[m.name].expr is None:
                raise ZSyntaxError(f"line {m.line}: operation {m.name} is defined twice")
            cls.ops[m.name] = ZOp(m.name, set(), [], ("bool", True), m.line, expr=m.extra)
        elif m.kind in ("given", "freetype", "define"):
            _add_paragraph(spec, m)
        else:
            raise ZSyntaxError(f"line {m.line}: a {m.kind} paragraph can't go inside a class")
    _check_class(spec, cls)
    _class_schemas(spec, cls)
    spec.classes[cls.name] = cls


def _plain_decls(spec, items, line, where):
    out = []
    for it in items:
        if it[0] == "var":
            out.append((it[1], it[2]))
        elif it[0] == "delta":
            raise ZSyntaxError(f"line {line}: a Delta(...) list belongs in an operation, "
                               f"not in {where}")
        else:
            _, mode, name, primed = it
            if mode or primed or name not in spec.schemas:
                raise ZSyntaxError(f"line {line}: {where} of a class can include only a "
                                   f"plain schema defined outside the class, not "
                                   f"{(mode + ' ' if mode else '') + name + (chr(39) if primed else '')!r}")
            out.extend(spec.schemas[name].decls)
    return out


def _merge_decls(old, new):
    names = {n for n, _ in old}
    return list(old) + [(n, t) for n, t in new if n not in names]


def _add_state_vars(cls, decls, target, line):
    have = dict(cls.primary + cls.secondary)
    for n, t in decls:
        if n.endswith(("?", "!", "'")):
            raise ZSyntaxError(f"line {line}: state variable {n} can't be decorated")
        if n in have:
            if have[n] != t:
                raise ZSyntaxError(f"line {line}: state variable {n} of class {cls.name} "
                                   f"is declared twice with different types")
            continue
        target.append((n, t))
        have[n] = t


def _add_op(spec, cls, m):
    delta, decls = None, []
    for it in m.decls:
        if it[0] == "delta":
            delta = (delta or set()) | set(it[1])
        elif it[0] == "var":
            decls.append((it[1], it[2]))
        else:
            _, mode, name, primed = it
            if mode or primed:
                raise ZSyntaxError(f"line {m.line}: in a class, operation {m.name} names "
                                   f"what it changes with Delta(x, y), not "
                                   f"'{mode} {name}'".replace("  ", " "))
            if name not in spec.schemas:
                raise ZSyntaxError(f"line {m.line}: unknown schema {name!r}")
            decls.extend(spec.schemas[name].decls)
    op = ZOp(m.name, delta or set(), decls, m.pred, m.line)
    if m.name in cls.ops:  # a redefined (inherited) operation is conjoined with it
        old = cls.ops[m.name]
        if old.expr is not None:
            raise ZSyntaxError(f"line {m.line}: operation {m.name} is already defined "
                               f"by an expression")
        op = ZOp(m.name, old.delta | op.delta, _merge_decls(old.decls, op.decls),
                 conj([old.pred, op.pred]), m.line)
    cls.ops[m.name] = op


def _inherit(cls, parent, renames, line):
    """Object-Z inheritance: the parent's state, invariant, INIT and operations, with
    any renaming [new/old] applied, are merged into the class being defined."""
    unknown = [o for o in renames
               if o not in parent.state_names and o not in parent.ops
               and o not in {n for d, _ in parent.constants for n, _ in d}]
    if unknown:
        raise ZSyntaxError(f"line {line}: {parent.name} has nothing called {unknown[0]!r} "
                           f"to rename")
    m = {}
    for old, new in renames.items():
        m[old] = new
        m[prime(old)] = prime(new)

    def rn(decls):
        return [(m.get(n, n), rename(t, m)) for n, t in decls]

    for n in parent.params:
        if n not in cls.params:
            cls.params.append(n)
    _add_state_vars(cls, rn(parent.primary), cls.primary, line)
    _add_state_vars(cls, rn(parent.secondary), cls.secondary, line)
    cls.invariant = conj([cls.invariant, rename(parent.invariant, m)])
    cls.init_decls = _merge_decls(cls.init_decls, rn(parent.init_decls))
    cls.init_pred = conj([cls.init_pred, rename(parent.init_pred, m)])
    for decls, pred in parent.constants:
        cls.constants.append((rn(decls), rename(pred, m)))
    for name, op in parent.ops.items():
        new_name = renames.get(name, name)
        expr = _rename_ops(op.expr, renames) if op.expr is not None else None
        op2 = ZOp(new_name, {m.get(v, v) for v in op.delta}, rn(op.decls),
                  rename(op.pred, m), op.line, expr)
        if new_name in cls.ops:
            old = cls.ops[new_name]
            op2 = ZOp(new_name, old.delta | op2.delta, _merge_decls(old.decls, op2.decls),
                      conj([old.pred, op2.pred]), op.line)
        cls.ops[new_name] = op2


def _rename_ops(e, renames):
    """Rename the class's own operations in an operation expression."""
    k = e[0]
    if k == "opref":
        return ("opref", renames.get(e[1], e[1]))
    if k in ("opand", "opchoice", "oppar", "oppar!", "opseq"):
        return (k, _rename_ops(e[1], renames), _rename_ops(e[2], renames))
    if k == "scope":
        return (k, e[1], e[2], _rename_ops(e[3], renames))
    if k == "dist":
        return (k, e[1], e[2], _rename_ops(e[3], renames))
    return e


def _check_class(spec, cls):
    primary = {n for n, _ in cls.primary}
    for op in cls.ops.values():
        stray = sorted(op.delta - primary)
        if stray:
            what = "a secondary variable, which any operation may change" \
                if stray[0] in {n for n, _ in cls.secondary} else "not a state variable"
            raise ZSyntaxError(f"line {op.line}: Delta({', '.join(sorted(op.delta))}) in "
                               f"{op.name}: {stray[0]} is {what}")
    if cls.visible is not None:
        known = set(cls.state_names) | set(cls.ops) | {"INIT"} | \
            {n for d, _ in cls.constants for n, _ in d}
        for n in cls.visible:
            if n not in known:
                raise ZSyntaxError(f"line {cls.line}: visible lists {n!r}, which class "
                                   f"{cls.name} doesn't define")
    names = {n for n, _ in cls.primary + cls.secondary}
    for op in cls.ops.values():
        clash = {n for n, _ in op.decls} & names
        if clash:
            raise ZSyntaxError(f"line {op.line}: operation {op.name} declares "
                               f"{sorted(clash)[0]}, which is a state variable")


def prime_pred(pred, mapping):
    """Rename to the after state: like rename, but an attribute a.x of a renamed object
    a becomes a'.x', the attribute after the operation."""
    out = rename(pred, mapping)
    return _prime_dots(out, pred)


def _prime_dots(new, old):
    if not isinstance(new, tuple) or not new:
        return new
    if new[0] == "dot" and new[1] != old[1] and not new[2].endswith("'"):
        return ("dot", _prime_dots(new[1], old[1]), new[2] + "'")
    if len(new) != len(old):
        return new
    return tuple(_prime_dots(a, b) if isinstance(a, tuple) and isinstance(b, tuple) else a
                 for a, b in zip(new, old))


_COLLECTIONS = ("own", "poly", "P", "P1", "F", "F1", "seq", "seq1", "iseq")


def class_of(spec, cls, expr, ctx):
    """The class of the object(s) an expression refers to, worked out from the
    declarations: a : C, own C, poly C, or an element of a set or sequence of them.
    ctx maps local names to their declared type (or, for 'x : S', to S)."""
    seen = set()
    t = expr
    while True:
        while t[0] == "prefix" and t[1] in _COLLECTIONS:
            t = t[2]
        if t[0] != "name":
            return None
        n = t[1]
        if n in spec.classes or n == cls.name:
            return n
        if n in seen:
            return None
        seen.add(n)
        state = dict(cls.primary + cls.secondary)
        if n in ctx:
            t = ctx[n]
        elif n in state:
            t = state[n]
        elif n.endswith("'") and n[:-1] in state:
            t = state[n[:-1]]
        else:
            return None


def _target(spec, cls, name):
    return cls if name == cls.name else spec.classes[name]


def _promotions(node):
    if not isinstance(node, tuple) or not node:
        return
    if node[0] == "promote":
        yield node
    for c in node[1:]:
        if isinstance(c, tuple):
            yield from _promotions(c)


def _promoted_io(spec, cls, pred, ctx, line, have):
    """The inputs and outputs of the operations promoted in pred (a.Op), which become
    inputs and outputs of the operation that promotes them."""
    out = []
    for node in _promotions(pred):
        obj, opname = node[1], node[2]
        if opname == "INIT":
            continue
        c = class_of(spec, cls, obj, ctx)
        if c is None:
            raise ZSyntaxError(f"line {line}: can't tell the class of {_text(obj)} in "
                               f"{_text(obj)}.{opname}; declare it as an object, e.g. "
                               f"{_text(obj)} : SomeClass")
        target = _target(spec, cls, c)
        if opname not in target.ops:
            raise ZSyntaxError(f"line {line}: class {c} has no operation {opname}")
        if not target.is_visible(opname):
            raise ZSyntaxError(f"line {line}: {opname} is not visible in class {c}, so "
                               f"{_text(obj)}.{opname} can't be used")
        sch = target.op_schemas.get(opname) if target is not cls else None
        if sch is None:
            raise ZSyntaxError(f"line {line}: {_text(obj)}.{opname}: a class can't "
                               f"promote its own operations")
        for n, t in sch.inputs() + sch.outputs():
            if n not in have:
                have.add(n)
                out.append((n, t))
    return out


def _text(node):
    from .unparse import unparse
    return unparse(node)


def _frame(cls, changed):
    return [("rel", "=", ("name", prime(n)), ("name", n))
            for n, _ in cls.primary if n not in changed]


def _build_op(spec, cls, e, ctx, built, line):
    """Build an operation expression into (own decls, predicate without frame, delta)."""
    k = e[0]
    if k == "opref":
        name = e[1]
        if name not in built:
            if name not in cls.ops:
                raise ZSyntaxError(f"line {line}: {name} is not an operation of class "
                                   f"{cls.name} defined above it")
            raise ZSyntaxError(f"line {line}: {name} is used before it is defined")
        return built[name]
    if k == "promote":
        decls = _promoted_io(spec, cls, e, ctx, line, set())
        return decls, e, set()
    if k == "opand":
        d1, p1, s1 = _build_op(spec, cls, e[1], ctx, built, line)
        d2, p2, s2 = _build_op(spec, cls, e[2], ctx, built, line)
        return _merge_decls(d1, d2), conj([p1, p2]), s1 | s2
    if k == "opchoice":
        d1, p1, s1 = _build_op(spec, cls, e[1], ctx, built, line)
        d2, p2, s2 = _build_op(spec, cls, e[2], ctx, built, line)
        both = s1 | s2
        # each alternative keeps unchanged what the other may change
        f1 = [("rel", "=", ("name", prime(n)), ("name", n)) for n in sorted(both - s1)]
        f2 = [("rel", "=", ("name", prime(n)), ("name", n)) for n in sorted(both - s2)]
        return _merge_decls(d1, d2), ("or", conj([p1] + f1), conj([p2] + f2)), both
    if k == "scope":
        _, items, pred, body = e
        decls = _plain_decls(spec, items, line, "a scope [D | P]")
        inner = {**ctx, **dict(decls)}
        d, p, s = _build_op(spec, cls, body, inner, built, line)
        return _merge_decls(decls, d), conj([pred, p]), s
    if k == "dist":
        _, q, items, body = e
        decls = _plain_decls(spec, items, line, "a distributed operation")
        inner = {**ctx, **dict(decls)}
        d, p, s = _build_op(spec, cls, body, inner, built, line)
        bound = {n for n, _ in decls}
        var_decls = tuple(("var", n, t) for n, t in decls)
        return [x for x in d if x[0] not in bound], ("dist", q, var_decls, p), s
    if k in ("oppar", "oppar!", "opseq"):
        return _compose(spec, cls, k, _build_op(spec, cls, e[1], ctx, built, line),
                        _build_op(spec, cls, e[2], ctx, built, line), line)
    raise ZSyntaxError(f"line {line}: unsupported operation expression")


_OP_SYMBOL = {"oppar": "||", "oppar!": "||!", "opseq": ";;"}


def _links(d_from, d_to):
    """Outputs x! of one operation that match inputs x? of the other."""
    ins = dict(d_to)
    return [(n[:-1], n, n[:-1] + "?", t) for n, t in d_from
            if n.endswith("!") and n[:-1] + "?" in ins]


def _check_links(op, links, side, pred, which, line):
    """A value passed to or from an operation promoted to another object (b.Op)
    can't be renamed inside it yet."""
    if not any(True for _ in _promotions(pred)):
        return
    fn = free_names(pred)
    for _, out, inn, _t in links:
        n = out if which == "out" else inn
        if n not in fn:
            raise ZSyntaxError(f"line {line}: passing {n} between operations with "
                               f"{_OP_SYMBOL[op]} is not supported yet when {n} belongs to "
                               f"an operation of another object")


def _compose(spec, cls, k, left, right, line):
    """A || B, A ||! B and A ;; B: outputs x! of one side feed inputs x? of the other
    (for ;;, only left to right). || and ;; hide the value passed, ||! keeps it as the
    output x!. ;; also has a middle state, which the one-point rule usually removes."""
    (d1, p1, s1), (d2, p2, s2) = left, right
    fwd = _links(d1, d2)
    back = _links(d2, d1) if k != "opseq" else []
    _check_links(k, fwd, "left", p1, "out", line)
    _check_links(k, fwd, "right", p2, "in", line)
    _check_links(k, back, "right", p2, "out", line)
    _check_links(k, back, "left", p1, "in", line)
    hidden, ren1, ren2, drop = [], {}, {}, set()
    for links, ren_out, ren_in in ((fwd, ren1, ren2), (back, ren2, ren1)):
        for base, out, inn, t in links:
            if k == "oppar!":
                ren_in[inn] = out
                drop.add(inn)
            else:
                h = base + "~"
                ren_out[out] = h
                ren_in[inn] = h
                hidden.append((h, t))
                drop |= {out, inn}
    decls = [(n, t) for n, t in _merge_decls(d1, d2) if n not in drop]
    p1, p2 = rename(p1, ren1), rename(p2, ren2)
    if k != "opseq":
        return decls, exists_one_point(hidden, conj([p1, p2])), s1 | s2
    if any(True for _ in _promotions(p1)) or any(True for _ in _promotions(p2)):
        raise ZSyntaxError(f"line {line}: ;; is not supported yet for operations on other "
                           f"objects (a.Op), because the checker can't see their middle "
                           f"state")
    both = s1 | s2
    types = dict(cls.primary + cls.secondary)
    middle = [n for n, _ in cls.primary if n in both] + [n for n, _ in cls.secondary]
    mid = {n: n + "''" for n in middle}
    p1 = rename(p1, {prime(n): m for n, m in mid.items()})
    p2 = rename(p2, mid)
    keep1 = [("rel", "=", ("name", mid[n]), ("name", n)) for n in sorted(both - s1)]
    keep2 = [("rel", "=", ("name", prime(n)), ("name", mid[n])) for n in sorted(both - s2)]
    inv = rename(cls.invariant, mid)
    body = conj([p1] + keep1 + [inv, p2] + keep2)
    pred = exists_one_point([(mid[n], types[n]) for n in middle] + hidden, body)
    return decls, pred, both


def _class_schemas(spec, cls):
    """The class as plain Z: a state schema named after the class, INIT over the
    primed state, and each operation over the state before and after, with
    v' = v for each primary variable outside its Delta list."""
    state_decls = cls.primary + cls.secondary
    mapping = {n: prime(n) for n, _ in state_decls}
    primed = [(prime(n), rename(t, mapping)) for n, t in state_decls]
    inv = cls.invariant
    inv2 = prime_pred(inv, mapping)
    cls.state = Schema(cls.name, list(state_decls), inv, line=cls.line)
    cls.init = Schema("INIT", primed + list(cls.init_decls),
                      conj([inv2, prime_pred(cls.init_pred, mapping)]),
                      primed_includes={cls.name}, line=cls.line)
    built = {}
    for name, op in cls.ops.items():
        if op.expr is None:
            have = {n for n, _ in op.decls} | set(cls.state_names)
            extra = _promoted_io(spec, cls, op.pred, dict(op.decls), op.line, have)
            built[name] = (list(op.decls) + extra, op.pred, set(op.delta))
        else:
            built[name] = _build_op(spec, cls, op.expr, {}, built, op.line)
        decls, pred, delta = built[name]
        stray = sorted(delta - {n for n, _ in cls.primary})
        if stray:
            raise ZSyntaxError(f"line {op.line}: {name} changes {stray[0]}, which is not a "
                               f"primary state variable")
        cls.op_schemas[name] = Schema(name, list(state_decls) + primed + list(decls),
                                      conj([inv, inv2, pred] + _frame(cls, delta)),
                                      states={cls.name}, line=op.line)


def _choose_system(spec, wanted):
    """The class the checker drives: '%% system: Name', else the only (or last) class."""
    if wanted:
        name = wanted.split()[0].strip(".")
        if name not in spec.classes:
            raise ZSyntaxError(f"%% system: names {name!r}, which is not a class")
    else:
        name = list(spec.classes)[-1]
    cls = spec.classes[name]
    spec.system = name
    spec.state = cls.state
    spec.init = cls.init
    spec.operations = cls.operations


def _is_init_name(name, state):
    low = name.lower()
    return low in ("init", "init" + state.lower(), state.lower() + "init") or \
        low.startswith("init") or low.endswith("init")


def snake(name: str) -> str:
    s = re.sub(r"(?<=[a-z0-9])([A-Z])", r"_\1", name)
    s = re.sub(r"(?<=[A-Z])([A-Z][a-z])", r"_\1", s)
    return s.lower()


def strip_decoration(name: str) -> str:
    return name.rstrip("?!'")


def py_param(name: str) -> str:
    """Python parameter name for an input: without '?', and with '_' after a Python
    keyword (from? becomes from_)."""
    import keyword
    n = strip_decoration(name)
    return n + "_" if keyword.iskeyword(n) else n
