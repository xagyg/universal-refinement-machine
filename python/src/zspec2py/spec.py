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


def prime(name):
    if name.endswith(("?", "!")):
        return name
    return name + "'"


# -- building -------------------------------------------------------------------

def load_spec(text: str) -> Spec:
    paras = parse_document(text)
    spec = Spec(text=text)
    spec.driver = extract_annotations(text)[1].get("driver") or None
    for p in paras:
        try:
            _add_paragraph(spec, p)
        except ZSyntaxError:
            raise
        except KeyError as e:
            raise ZSyntaxError(f"line {p.line}: unknown schema {e.args[0]!r}") from None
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
