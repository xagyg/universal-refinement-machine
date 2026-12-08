"""Parser for ASCII Z paragraphs, expressions and predicates.

AST nodes are plain tuples: (kind, *children).  Expressions and predicates share
one tuple representation; see README for the grammar.
"""
from __future__ import annotations

import re
import textwrap
from dataclasses import dataclass, field

from .lexer import Tok, ZSyntaxError, strip_comment, tokenize

REL_OPS = {"=", "/=", "<", "<=", ">", ">=", "in", "notin", "subseteq", "subset"}
ARROWS = {"<->", "-->", "-+>", ">->", ">+>", "-->>", ">->>"}
PREFIX_FNS = {"dom", "ran", "#", "P", "P1", "F", "F1", "seq", "seq1", "iseq", "head",
              "tail", "last", "front", "rev", "first", "second", "max", "min"}
# binary expression operators: precedence (higher binds tighter)
BIN_PREC = {
    "|->": 2, "..": 3,
    "+": 4, "-": 4, "union": 4, "\\": 4, "^": 4,
    "*": 5, "div": 5, "mod": 5, "inter": 5,
    "++": 6,
    "<|": 7, "<-|": 7, "|>": 7, "|>>": 7,
}


class Parser:
    def __init__(self, toks: list[Tok]):
        self.toks = toks
        self.i = 0

    # -- helpers --------------------------------------------------------------
    def peek(self, k: int = 0) -> Tok:
        return self.toks[min(self.i + k, len(self.toks) - 1)]

    def at(self, *values: str) -> bool:
        t = self.peek()
        return t.kind in ("OP", "KW") and t.value in values

    def next(self) -> Tok:
        t = self.peek()
        self.i += 1
        return t

    def expect(self, value: str) -> Tok:
        t = self.next()
        if t.value != value or t.kind not in ("OP", "KW"):
            raise ZSyntaxError(f"line {t.line}: expected {value!r}, found {t.value!r}")
        return t

    def ident(self) -> str:
        t = self.next()
        if t.kind != "IDENT":
            raise ZSyntaxError(f"line {t.line}: expected a name, found {t.value!r}")
        return t.value

    def skip_nl(self):
        while self.peek().kind == "NL":
            self.i += 1

    def done(self) -> bool:
        self.skip_nl()
        return self.peek().kind == "EOF"

    def error(self, msg: str):
        t = self.peek()
        raise ZSyntaxError(f"line {t.line}: {msg} (at {t.value!r})")

    # -- declarations ---------------------------------------------------------
    def decl_list(self, stop: tuple[str, ...]) -> list:
        """Declarations separated by ';' or newlines.

        Returns items: ('var', name, type_expr), ('incl', mode, schema_name, primed)
        where mode is '', 'Delta' or 'Xi', or ('delta', names) for an Object-Z Delta(...)
        list.
        """
        items = []
        while True:
            self.skip_nl()
            if self.peek().kind == "EOF" or self.at(*stop):
                break
            if self.at("Delta") and self.peek(1).value == "(" and self.peek(1).kind == "OP":
                # Object-Z delta list: Delta(x, y) names the variables an operation may change
                self.next()
                self.next()
                names = [] if self.at(")") else [self.ident()]
                while self.at(","):
                    self.next()
                    names.append(self.ident())
                self.expect(")")
                items.append(("delta", tuple(names)))
            elif self.at("Delta", "Xi"):
                mode = self.next().value
                name = self.ident()
                items.append(("incl", mode, name, False))
            elif self.peek().kind == "IDENT" and self.peek(1).value in (",", ":") \
                    and self.peek(1).kind == "OP":
                names = [self.ident()]
                while self.at(","):
                    self.next()
                    names.append(self.ident())
                self.expect(":")
                ty = self.expr()
                for n in names:
                    items.append(("var", n, ty))
            elif self.peek().kind == "IDENT":
                name = self.ident()
                primed = name.endswith("'")
                items.append(("incl", "", name.rstrip("'"), primed))
            else:
                self.error("expected a declaration")
            if self.at(";"):
                self.next()
            elif self.peek().kind == "NL":
                continue
            elif self.peek().kind == "EOF" or self.at(*stop):
                break
            else:
                self.error("expected ';' or end of declaration")
        return items

    # -- predicates -----------------------------------------------------------
    def predicate_block(self):
        """Newline/semicolon separated predicates, conjoined."""
        parts = []
        while not self.done():
            parts.append(self.pred())
            if self.at(";"):
                self.next()
            elif self.peek().kind not in ("NL", "EOF"):
                self.error("unexpected token after predicate")
        return conj(parts)

    def pred(self):
        if self.at("forall", "exists", "exists1"):
            q = self.next().value
            decls = self.decl_list(("|", "@"))
            cond = None
            if self.at("|"):
                self.next()
                cond = self.pred()
            self.expect("@")
            body = self.pred()
            return ("quant", q, tuple(decls), cond, body)
        return self.iff()

    def iff(self):
        left = self.implies()
        while self.at("<=>"):
            self.next()
            left = ("iff", left, self.implies())
        return left

    def implies(self):
        left = self.disj()
        if self.at("=>"):
            self.next()
            right = self.pred_tail(self.implies)
            return ("implies", left, right)
        return left

    def pred_tail(self, fallback):
        # allow a quantifier on the right of a connective
        if self.at("forall", "exists", "exists1"):
            return self.pred()
        return fallback()

    def disj(self):
        left = self.conj_()
        while self.at("or"):
            self.next()
            left = ("or", left, self.pred_tail(self.conj_))
        return left

    def conj_(self):
        left = self.negation()
        while self.at("and"):
            self.next()
            left = ("and", left, self.pred_tail(self.negation))
        return left

    def negation(self):
        if self.at("not"):
            self.next()
            return ("not", self.pred_tail(self.negation))
        return self.atomic_pred()

    def atomic_pred(self):
        if self.at("true"):
            self.next()
            return ("bool", True)
        if self.at("false"):
            self.next()
            return ("bool", False)
        if self.at("("):
            save = self.i
            try:
                self.next()
                p = self.pred()
                self.expect(")")
                if not (self.peek().value in REL_OPS or self.peek().value in BIN_PREC):
                    return p
            except ZSyntaxError:
                pass
            self.i = save
        left = self.expr()
        if self.peek().kind in ("OP", "KW") and self.peek().value in REL_OPS:
            op = self.next().value
            right = self.expr()
            node = ("rel", op, left, right)
            # chained comparisons: a < b < c
            while self.peek().kind in ("OP", "KW") and self.peek().value in REL_OPS:
                op2 = self.next().value
                r2 = self.expr()
                node = ("and", node, ("rel", op2, right, r2))
                right = r2
            return node
        if left[0] == "name":
            return ("schemaref", left[1])
        if left[0] == "dot" and not left[2].endswith("'"):
            return ("promote", left[1], left[2], False)  # Object-Z a.Op or a.INIT
        self.error("expected a predicate")

    # -- expressions ----------------------------------------------------------
    def expr(self):
        if self.at("if"):
            self.next()
            c = self.pred()
            self.expect("then")
            a = self.expr()
            self.expect("else")
            b = self.expr()
            return ("ite", c, a, b)
        left = self.cross_expr()
        if self.peek().value in ARROWS and self.peek().kind == "OP":
            op = self.next().value
            right = self.expr()  # right associative
            return ("arrow", op, left, right)
        return left

    def cross_expr(self):
        items = [self.binary(1)]
        while self.at("cross"):
            self.next()
            items.append(self.binary(1))
        return items[0] if len(items) == 1 else ("cross", tuple(items))

    def binary(self, min_prec: int):
        left = self.unary()
        while True:
            t = self.peek()
            prec = BIN_PREC.get(t.value) if t.kind in ("OP", "KW") else None
            if prec is None or prec < min_prec:
                return left
            self.next()
            right = self.binary(prec + 1)
            left = ("bin", t.value, left, right)

    def unary(self):
        t = self.peek()
        if t.kind in ("OP", "KW") and t.value in PREFIX_FNS:
            self.next()
            return ("prefix", t.value, self.unary())
        if self.at("-"):
            self.next()
            return ("neg", self.unary())
        nxt = self.peek(1)
        if t.kind == "IDENT" and t.value in ("poly", "own") and (
                nxt.kind == "IDENT" or nxt.kind == "KW" and nxt.value in PREFIX_FNS):
            self.next()  # Object-Z type modifiers: poly C (C or a subclass), own C
            return ("prefix", t.value, self.unary())
        return self.postfix()

    def postfix(self):
        e = self.primary()
        while True:
            if self.at("("):
                self.next()
                args = [self.expr()]
                while self.at(","):
                    self.next()
                    args.append(self.expr())
                self.expect(")")
                arg = args[0] if len(args) == 1 else ("tuple", tuple(args))
                e = ("apply", e, arg)
            elif self.at("(|"):
                self.next()
                s = self.expr()
                self.expect("|)")
                e = ("image", e, s)
            elif self.at("~"):
                self.next()
                e = ("inverse", e)
            elif self.at("."):
                self.next()  # Object-Z: a.x (attribute), a.x' (after), a.Op, a.INIT
                e = ("dot", e, self.ident())
            else:
                return e

    def primary(self):
        t = self.peek()
        if t.kind == "IDENT":
            self.next()
            return ("name", t.value)
        if t.kind == "NUM":
            self.next()
            return ("num", int(t.value))
        if t.kind == "KW" and t.value in ("N", "N1", "Z"):
            self.next()
            return ("name", t.value)
        if self.at("("):
            self.next()
            items = [self.expr()]
            while self.at(","):
                self.next()
                items.append(self.expr())
            self.expect(")")
            return items[0] if len(items) == 1 else ("tuple", tuple(items))
        if self.at("<>"):
            self.next()
            return ("seqlit", ())
        if self.at("<"):
            self.next()
            items = [self.expr()]
            while self.at(","):
                self.next()
                items.append(self.expr())
            self.expect(">")
            return ("seqlit", tuple(items))
        if self.at("{"):
            self.next()
            if self.at("}"):
                self.next()
                return ("setlit", ())
            if self._looks_like_decl():
                decls = self.decl_list(("|", "@", "}"))
                cond = None
                term = None
                if self.at("|"):
                    self.next()
                    cond = self.pred()
                if self.at("@"):
                    self.next()
                    term = self.expr()
                self.expect("}")
                return ("setcomp", tuple(decls), cond, term)
            items = [self.expr()]
            while self.at(","):
                self.next()
                items.append(self.expr())
            self.expect("}")
            return ("setlit", tuple(items))
        self.error("expected an expression")

    # -- Object-Z operation expressions --------------------------------------------
    def op_expr(self):
        """An Object-Z operation expression. Returns an AST of ('opref', name),
        ('promote', obj, Op, False), ('opand', a, b), ('opchoice', a, b),
        ('oppar', a, b) for ||, ('oppar!', a, b) for ||!, ('opseq', a, b) for ;;,
        ('scope', decls, pred, e) or ('dist', q, decls, e).
        Binding, tightest first: and, then || and ||!, then [] (or), then ;;."""
        left = self._op_choice()
        while self._at_seq():
            self.next()
            self.next()
            left = ("opseq", left, self._op_choice())
        return left

    def _at_seq(self):
        return self.at(";") and self.peek(1).value == ";"

    def _op_choice(self):
        left = self._op_par()
        while self.at("or") or self._at_choice():
            if not self.at("or"):
                self.next()
            self.next()
            left = ("opchoice", left, self._op_par())
        return left

    def _op_par(self):
        left = self._op_conj()
        while True:
            if self.at("||!"):
                self.next()
                left = ("oppar!", left, self._op_conj())
            elif self.at("|") and self.peek(1).value == "|":
                self.next()
                self.next()
                left = ("oppar", left, self._op_conj())
            else:
                return left

    def _at_choice(self):
        return self.at("[") and self.peek(1).value == "]" and self.peek(1).kind == "OP"

    def _op_conj(self):
        left = self._op_unary()
        while self.at("and"):
            self.next()
            left = ("opand", left, self._op_unary())
        return left

    def _op_unary(self):
        if self.at("("):
            self.next()
            e = self.op_expr()
            self.expect(")")
            return e
        if self.at("[") and not self._at_choice():  # scope enrichment [D | P] @ Op
            self.next()
            decls = self.decl_list(("|", "]"))
            preds = []
            if self.at("|"):
                self.next()
                while True:
                    self.skip_nl()
                    preds.append(self.pred())
                    if self.at(";"):
                        self.next()
                        continue
                    break
                self.skip_nl()
            self.expect("]")
            self.expect("@")
            return ("scope", tuple(decls), conj(preds), self.op_expr())
        if self._at_seq():
            self.error("distributed sequential composition (;; x : S @ Op) is not "
                       "supported yet")
        if self.at("and") or self._at_choice():  # distributed: and x : S @ Op
            q = "and" if self.at("and") else "[]"
            self.next()
            if q == "[]":
                self.next()
            decls = self.decl_list(("@",))
            self.expect("@")
            return ("dist", q, tuple(decls), self.op_expr())
        t = self.next()
        if t.kind != "IDENT":
            raise ZSyntaxError(f"line {t.line}: expected an operation, found {t.value!r}")
        if self.at("."):
            self.next()
            return ("promote", ("name", t.value), self.ident(), False)
        return ("opref", t.value)

    def _looks_like_decl(self) -> bool:
        k = 0
        while True:
            if self.peek(k).kind != "IDENT":
                return False
            nxt = self.peek(k + 1)
            if nxt.value == ":" and nxt.kind == "OP":
                return True
            if nxt.value == "," and nxt.kind == "OP":
                k += 2
                continue
            return False


def conj(parts):
    parts = [p for p in parts if p is not None and p != ("bool", True)]
    if not parts:
        return ("bool", True)
    out = parts[0]
    for p in parts[1:]:
        out = ("and", out, p)
    return out


# ---------------------------------------------------------------------------
# Document level
# ---------------------------------------------------------------------------

@dataclass
class Paragraph:
    kind: str  # 'given', 'freetype', 'define', 'schema', 'axdef'
    line: int
    name: str | None = None
    decls: list = field(default_factory=list)
    pred: tuple | None = None
    text: str = ""
    extra: object = None


# Box syntax; the '|' sidebars are optional.
#   open:    '+' then 1+ hyphens, a name, optional trailing hyphens   (+- Game, +-- Game ---)
#   divider: 3+ hyphens alone on a line, optionally after '|'        (---, |---)
#            (a bare '--' line stays an empty comment)
#   close:   '+' then 1+ hyphens alone on a line                     (+-, +---)
# A nameless open (outside a box) starts an axiomatic definition.
_BOX_OPEN = re.compile(r"^\+\s*-+\s*([A-Za-z_][A-Za-z0-9_]*)?\s*-*\s*$")
_BOX_SEP = re.compile(r"^\|?\s*-{3,}\s*$")
# Brace style:  schema Name {  ...  ---  (or '|')  ...  }      axdef {  ...  }
# The text after '{' may start the body, the closing '}' may end any line, and a whole
# schema may sit on one line: the divider is then ' --- ' between spaces, or '|'.
_BRACE_OPEN = re.compile(r"^(?:schema\s+([A-Za-z_][A-Za-z0-9_]*)|axdef)\s*\{(.*)$")
_BRACE_SEP_INLINE = re.compile(r"^(.*?)(?:^|\s)-{3,}(?:\s+|$)(.*)$")


def extract_annotations(text: str):
    """Pull out '%%' annotation lines. Returns (text with them blanked, {name: text}).

    '%% driver: ...' starts an annotation named 'driver'; following '%%' lines without
    a 'name:' prefix continue the current one."""
    notes: dict[str, list[str]] = {}
    current = None
    out = []
    for line in text.split("\n"):
        s = line.strip()
        if s.startswith("%%"):
            body = s[2:].strip()
            m = re.match(r"([A-Za-z_][A-Za-z0-9_-]*)\s*:\s*(.*)$", body)
            if m and m.group(1).lower() in ("driver", "note", "system"):
                current = m.group(1).lower()
                notes.setdefault(current, []).append(m.group(2))
            elif current:
                notes[current].append(body)
            out.append("")
            continue
        current = None
        out.append(line)
    return "\n".join(out), {k: "\n".join(v).strip() for k, v in notes.items()}


def _brace_divider(part: str, nest: int):
    """Find the divider in one declaration line of a brace schema: ' --- '
    or the first '|' outside brackets (not part of |->, <|, (| ... |) and friends).
    Returns ((start, end) or None, bracket depth at the end of the line)."""
    m = _BRACE_SEP_INLINE.match(part)
    sep = (len(m.group(1)), len(part) - len(m.group(2))) if m else None
    bar = None
    for j, ch in enumerate(part):
        if ch in "({[":
            nest += 1
        elif ch in ")}]":
            nest -= 1
        elif ch == "|" and nest == 0 and bar is None:
            before = part[j - 1] if j else ""
            after = part[j + 1] if j + 1 < len(part) else ""
            if before not in ("<", "-", "(") and after not in ("-", ">", ")"):
                bar = (j, j + 1)
    if bar and (sep is None or bar[0] < sep[0]):
        return bar, nest
    return sep, nest


# Object-Z (dialect 'objectz' only): a class and the parts inside it.
#   class Name[X] {  visible (...)  inherit A[new/old]  state {..}  INIT {..}  op Op {..}  }
_CLASS_OPEN = re.compile(r"^class\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\[([^\]]*)\])?\s*\{(.*)$")
_MEMBER_OPEN = re.compile(r"^(?:(state|INIT)|op\s+([A-Za-z_][A-Za-z0-9_]*))\s*\{(.*)$")
_VISIBLE = re.compile(r"^visible\s*\(([^)]*)\)(.*)$")
_INHERIT = re.compile(r"^inherit\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\[(.*)\])?\s*$")
_LOCAL_CONST = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*\s*(?:,\s*[A-Za-z_][A-Za-z0-9_]*\s*)*:(?!:)")
_NAME = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*$")
_BOX_CLASS = re.compile(r"^\+\s*={2,}")


def _collect_braces(lines, i, rest, what, line_no, keep_layout=False, after=None):
    """Collect the text between an opening '{' (already consumed; rest is the text after
    it on line i) and its matching '}', counting set braces inside.
    Returns (body lines, index of the line with the closing brace). Text after the
    closing '}' is an error, unless 'after' is a list, which then receives it."""
    body: list[str] = []
    depth = 1
    start = line_no(i)
    while True:
        seg = []
        text = strip_comment(rest)
        for j, ch in enumerate(text):
            if ch == "{":
                depth += 1
            elif ch == "}":
                depth -= 1
                if depth == 0:
                    if text[j + 1:].strip() and after is not None:
                        after.append(text[j + 1:])
                    elif text[j + 1:].strip():
                        raise ZSyntaxError(f"line {line_no(i)}: unexpected text after "
                                           f"the '}}' that closes {what}")
                    break
            seg.append(ch)
        part = "".join(seg)
        body.append(part.rstrip() if keep_layout else part.strip())
        if depth == 0:
            return body, i
        i += 1
        if i >= len(lines):
            raise ZSyntaxError(f"line {start}: the '{{' of {what} is never closed")
        rest = lines[i]


def _split_brace_body(body):
    """Split the lines of a brace schema at its divider (' --- ' or the first '|'
    outside brackets). Returns (decl lines, pred lines, whether a divider was found)."""
    decl, pred, in_pred = [], [], False
    nest = 0  # bracket depth carried across declaration lines
    for part in body:
        if in_pred:
            pred.append(part)
            continue
        cut, nest = _brace_divider(part, nest)
        if cut is not None:
            in_pred = True
            decl.append(part[:cut[0]])
            pred.append(part[cut[1]:])
        else:
            decl.append(part)
    return decl, pred, in_pred


def split_document(text: str, dialect: str = "z"):
    """Split a spec into raw paragraphs: ('box', name|None, decl_lines, pred_lines, line,
    role) and ('text', text, line). With dialect 'objectz' there are also
    ('class', name, params, items, line), whose items are raw paragraphs of the class."""
    lines = extract_annotations(text)[0].split("\n")
    return _split_lines(lines, 1, "objectz" if dialect == "objectz" else "top")


def _split_lines(lines, first_line, ctx):
    """ctx: 'top' (plain Z), 'objectz' (top level of an Object-Z file) or 'class'."""
    raw = []
    lines = list(lines)
    i = 0
    cur_text: list[str] = []
    cur_start = 0

    def line_no(k):
        return first_line + k

    def flush():
        nonlocal cur_text
        if cur_text and any(l.strip() for l in cur_text):
            raw.append(("text", "\n".join(cur_text), cur_start))
        cur_text = []

    while i < len(lines):
        line = lines[i]
        s = line.strip()
        if _BOX_CLASS.match(s):
            where = " in a .oz file" if ctx == "top" else ""
            raise ZSyntaxError(f"line {line_no(i)}: there are no box classes ('+=='); write an "
                               f"Object-Z class in brace form{where}: class Name {{ ... }}")
        mc = _CLASS_OPEN.match(s)
        if mc and ctx == "top":
            raise ZSyntaxError(f"line {line_no(i)}: 'class' is Object-Z: name the file "
                               f".oz or pass --dialect objectz")
        if mc and ctx == "class":
            raise ZSyntaxError(f"line {line_no(i)}: a class can't be declared inside "
                               f"another class")
        if mc:
            flush()
            start = line_no(i)
            name, params = mc.group(1), mc.group(2)
            body, i = _collect_braces(lines, i, mc.group(3), f"class {name}", line_no,
                                      keep_layout=True)
            body = textwrap.dedent("\n".join(body)).split("\n")
            items = _split_lines(body, start, "class")
            params = [x.strip() for x in params.split(",")] if params else []
            raw.append(("class", name, params, items, start))
            i += 1
            continue
        if ctx == "class":
            mv = _VISIBLE.match(s)
            if mv:
                flush()
                names = [x.strip() for x in mv.group(1).split(",") if x.strip()]
                bad = [x for x in names if not _NAME.match(x)]
                if bad:
                    raise ZSyntaxError(f"line {line_no(i)}: visible lists names, "
                                       f"not {bad[0]!r}")
                raw.append(("visible", names, line_no(i)))
                if mv.group(2).strip():  # more parts of the class on the same line
                    lines[i] = mv.group(2)
                else:
                    i += 1
                continue
            mi = _INHERIT.match(s)
            if mi:
                flush()
                renames = {}
                for pair in (mi.group(2) or "").split(","):
                    if not pair.strip():
                        continue
                    m2 = re.match(r"^\s*([A-Za-z_]\w*)\s*/\s*([A-Za-z_]\w*)\s*$", pair)
                    if not m2:
                        raise ZSyntaxError(f"line {line_no(i)}: a renaming is new/old, "
                                           f"as in inherit A[size/count]; found {pair.strip()!r}")
                    renames[m2.group(2)] = m2.group(1)
                raw.append(("inherit", mi.group(1), renames, line_no(i)))
                i += 1
                continue
            if s.startswith("inherit") or s.startswith("visible"):
                raise ZSyntaxError(f"line {line_no(i)}: can't read {s!r}; write "
                                   f"'visible (a, INIT, Op)' or 'inherit A' on a line of its own")
            mm = _MEMBER_OPEN.match(s)
            if mm:
                flush()
                start = line_no(i)
                role = "op" if mm.group(2) else mm.group(1).lower()
                name = mm.group(2) or mm.group(1)
                what = f"op {name}" if role == "op" else name
                rest: list[str] = []
                body, i = _collect_braces(lines, i, mm.group(3), what, line_no, after=rest)
                decl, pred, divided = _split_brace_body(body)
                if role == "init" and not divided:
                    decl, pred = [], decl  # INIT holds predicates only
                raw.append(("box", name, decl, pred, start, role))
                if rest:  # more parts of the class on the same line
                    lines[i] = rest[0]
                else:
                    i += 1
                continue
            if _LOCAL_CONST.match(s) and not s.startswith("schema"):
                # a class constant on one line:  capacity : N1 | capacity <= 5
                flush()
                decl, pred, _ = _split_brace_body([s])
                raw.append(("box", None, decl, pred, line_no(i), "axdef"))
                i += 1
                continue
        mb = _BRACE_OPEN.match(s)
        if mb:
            flush()
            start = line_no(i)
            name = mb.group(1)
            what = f"schema {name}" if name else "axdef"
            body, i = _collect_braces(lines, i, mb.group(2), what, line_no)
            decl, pred, _ = _split_brace_body(body)
            raw.append(("box", name, decl, pred, start, "schema" if name else "axdef"))
            i += 1
            continue
        m = _BOX_OPEN.match(s)
        if m:
            flush()
            name = m.group(1)
            start = line_no(i)
            decl, pred, in_pred = [], [], False
            i += 1
            while i < len(lines):
                s2 = lines[i].strip()
                if _BOX_OPEN.match(s2) and _BOX_OPEN.match(s2).group(1) is None:
                    break
                if _BOX_SEP.match(s2):
                    in_pred = True
                elif s2.startswith("|"):
                    (pred if in_pred else decl).append(s2[1:])
                else:
                    (pred if in_pred else decl).append(s2)
                i += 1
            else:
                raise ZSyntaxError(f"line {start}: box is never closed with '+--'")
            raw.append(("box", name, decl, pred, start, "schema" if name else "axdef"))
            i += 1
            continue
        if not s or strip_blank_comment(s):
            flush()
            i += 1
            continue
        if line[:1].isspace() and cur_text:
            cur_text.append(line)
        else:
            flush()
            cur_text = [line]
            cur_start = line_no(i)
        i += 1
    flush()
    return raw


def strip_blank_comment(s: str) -> bool:
    return s.startswith("-- ") or s == "--"


def parse_box(name, decl_lines, pred_lines, line) -> Paragraph:
    p = Parser(tokenize("\n".join(decl_lines), line))
    decls = p.decl_list(())
    if not p.done():
        p.error("unexpected text in declaration part")
    pred_line = line + len(decl_lines) + 1
    q = Parser(tokenize("\n".join(pred_lines), pred_line))
    pred = q.predicate_block()
    return Paragraph("schema" if name else "axdef", line, name, decls, pred)


def parse_text_paragraph(text: str, line: int, schema_names: set[str]) -> list[Paragraph]:
    p = Parser(tokenize(text, line))
    out = []
    while not p.done():
        start = p.peek().line
        if p.at("["):  # given sets
            p.next()
            names = [p.ident()]
            while p.at(","):
                p.next()
                names.append(p.ident())
            p.expect("]")
            out.append(Paragraph("given", start, extra=names))
            continue
        name = p.ident()
        if p.at("::="):
            p.next()
            consts = [p.ident()]
            while p.at("|"):
                p.next()
                consts.append(p.ident())
            out.append(Paragraph("freetype", start, name, extra=consts))
            continue
        p.expect("==")
        if p.at("["):
            p.next()
            decls = p.decl_list(("|", "]"))
            pred = ("bool", True)
            if p.at("|"):
                p.next()
                pred = p.pred()
                p.skip_nl()
            p.expect("]")
            out.append(Paragraph("schema", start, name, decls, pred))
            continue
        if _is_schema_expr(p, schema_names):
            out.append(Paragraph("schemaexpr", start, name, extra=_schema_expr(p)))
            continue
        e = p.expr()
        out.append(Paragraph("define", start, name, extra=e))
    return out


def _is_schema_expr(p: Parser, schema_names: set[str]) -> bool:
    k = 0
    seen = False
    while True:
        t = p.peek(k)
        if t.kind in ("NL", "EOF"):
            return seen
        if t.kind == "IDENT":
            if t.value.rstrip("'") not in schema_names:
                return False
            seen = True
        elif t.value not in ("and", "or", "(", ")", "Delta", "Xi", "not"):
            return False
        k += 1


def _schema_expr(p: Parser):
    def disj():
        left = conj_()
        while p.at("or"):
            p.next()
            left = ("or", left, conj_())
        return left

    def conj_():
        left = atom()
        while p.at("and"):
            p.next()
            left = ("and", left, atom())
        return left

    def atom():
        if p.at("("):
            p.next()
            e = disj()
            p.expect(")")
            return e
        if p.at("Delta", "Xi"):
            mode = p.next().value
            return ("ref", mode, p.ident(), False)
        n = p.ident()
        return ("ref", "", n.rstrip("'"), n.endswith("'"))

    return disj()


@dataclass
class ClassDef:
    """An Object-Z class as written: its parts are Paragraphs whose kind is 'state',
    'init', 'op', 'axdef', or a plain Z kind for local definitions."""
    params: list
    visible: list | None
    parents: list  # [(name, {old: new}, line)]
    members: list


def parse_document(text: str, dialect: str = "z") -> list[Paragraph]:
    paras: list[Paragraph] = []
    schema_names: set[str] = set()
    for item in split_document(text, dialect):
        paras.extend(_parse_raw(item, schema_names))
        for para in paras:
            if para.kind in ("schema", "schemaexpr"):
                schema_names.add(para.name)
    return paras


def _parse_raw(item, schema_names, in_class=False) -> list[Paragraph]:
    if item[0] == "box":
        _, name, d, pr, line, role = item
        if role == "state":
            return [_parse_state(d, pr, line)]
        para = parse_box(name, d, pr, line)
        if role in ("init", "op"):
            para.kind = role
        para.text = "\n".join(d + ["---"] + pr)
        return [para]
    if item[0] == "class":
        _, name, params, items, line = item
        visible, parents, members = None, [], []
        local_ops: set[str] = set()
        for it in items:
            if it[0] == "visible":
                if visible is not None:
                    raise ZSyntaxError(f"line {it[2]}: class {name} has two visible lists")
                visible = it[1]
            elif it[0] == "inherit":
                parents.append((it[1], it[2], it[3]))
            else:
                for para in _parse_raw(it, schema_names | local_ops, in_class=True):
                    members.append(para)
                    if para.kind in ("op", "opexpr"):
                        local_ops.add(para.name)
        return [Paragraph("class", line, name, extra=ClassDef(params, visible, parents,
                                                             members))]
    _, txt, line = item
    if not in_class:
        return parse_text_paragraph(txt, line, schema_names)
    return _parse_class_text(txt, line, schema_names)


def _op_expr_uses(e, local_ops):
    """Whether an operation expression names one of the class's operations or uses
    an Object-Z operator (so it is not an ordinary abbreviation)."""
    k = e[0]
    if k == "opref":
        return e[1] in local_ops
    if k in ("promote", "scope", "dist", "opchoice", "oppar", "oppar!", "opseq"):
        return True
    if k == "opand":
        return _op_expr_uses(e[1], local_ops) or _op_expr_uses(e[2], local_ops)
    return False


def _parse_class_text(text, line, local_ops) -> list[Paragraph]:
    """Local definitions inside a class: given sets, free types, abbreviations, and
    operations defined by expression (Name == A and b.Op ...)."""
    p = Parser(tokenize(text, line))
    out = []
    while not p.done():
        start = p.peek().line
        if p.at("[") or p.peek(1).value == "::=":
            save = p.i
            # one given-set or free-type paragraph: reuse the plain Z parser on its line
            while p.peek().kind not in ("NL", "EOF"):
                p.next()
            chunk = [t for t in p.toks[save:p.i]]
            sub = Parser(chunk + [Tok("EOF", "", start)])
            out.extend(_plain_text_paras(sub, local_ops))
            continue
        name = p.ident()
        p.expect("==")
        save = p.i
        err = None
        try:
            e = p.op_expr()
            if p.peek().kind not in ("NL", "EOF"):
                p.error("unexpected text after the operation expression")
            if _op_expr_uses(e, local_ops):
                out.append(Paragraph("opexpr", start, name, extra=e))
                continue
        except ZSyntaxError as ex:
            err = ex
            if "not supported yet" in str(ex):
                raise
        p.i = save
        try:
            out.append(Paragraph("define", start, name, extra=p.expr()))
            if p.peek().kind not in ("NL", "EOF"):
                p.error("unexpected text")
        except ZSyntaxError:
            raise err or ZSyntaxError(f"line {start}: can't read the definition of {name}")
    return out


def _plain_text_paras(p, schema_names):
    out = []
    while not p.done():
        start = p.peek().line
        if p.at("["):
            p.next()
            names = [p.ident()]
            while p.at(","):
                p.next()
                names.append(p.ident())
            p.expect("]")
            out.append(Paragraph("given", start, extra=names))
            continue
        name = p.ident()
        p.expect("::=")
        consts = [p.ident()]
        while p.at("|"):
            p.next()
            consts.append(p.ident())
        out.append(Paragraph("freetype", start, name, extra=consts))
    return out


def _parse_state(decl_lines, pred_lines, line) -> Paragraph:
    """A class's state: declarations, then optionally a line 'Delta' and the secondary
    (derived) variables, then the invariant."""
    primary, secondary, cut = decl_lines, [], None
    for k, l in enumerate(decl_lines):
        for piece in l.split(";"):
            if piece.strip() == "Delta":
                cut = k
        if cut is not None:
            break
    if cut is not None:
        before, _, after = decl_lines[cut].partition("Delta")
        primary = decl_lines[:cut] + [before.rstrip().rstrip(";")]
        secondary = [after.lstrip().lstrip(";")] + decl_lines[cut + 1:]
    para = parse_box("state", primary, pred_lines, line)
    para.kind = "state"
    if secondary:
        p = Parser(tokenize("\n".join(secondary), line + cut))
        sec = p.decl_list(())
        if not p.done():
            p.error("unexpected text in the secondary variables")
        para.extra = sec
    else:
        para.extra = []
    para.text = "\n".join(decl_lines + ["---"] + pred_lines)
    return para
