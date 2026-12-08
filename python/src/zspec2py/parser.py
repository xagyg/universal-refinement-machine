"""Parser for ASCII Z paragraphs, expressions and predicates.

AST nodes are plain tuples: (kind, *children).  Expressions and predicates share
one tuple representation; see README for the grammar.
"""
from __future__ import annotations

import re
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

        Returns items: ('var', name, type_expr) or ('incl', mode, schema_name, primed)
        where mode is '', 'Delta' or 'Xi'.
        """
        items = []
        while True:
            self.skip_nl()
            if self.peek().kind == "EOF" or self.at(*stop):
                break
            if self.at("Delta", "Xi"):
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
            if m and m.group(1).lower() in ("driver", "note"):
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


def split_document(text: str):
    """Split a spec into raw paragraphs: ('box', name|None, decl_lines, pred_lines, line)
    and ('text', text, line)."""
    raw = []
    lines = extract_annotations(text)[0].split("\n")
    i = 0
    cur_text: list[str] = []
    cur_start = 0

    def flush():
        nonlocal cur_text
        if cur_text and any(l.strip() for l in cur_text):
            raw.append(("text", "\n".join(cur_text), cur_start))
        cur_text = []

    while i < len(lines):
        line = lines[i]
        s = line.strip()
        mb = _BRACE_OPEN.match(s)
        if mb:
            flush()
            start = i + 1
            name = mb.group(1)
            what = f"schema {name}" if name else "axdef"
            # Collect the text between the outer braces, counting set braces inside.
            body: list[str] = []
            rest = mb.group(2)
            depth = 1
            while True:
                seg = []
                text = strip_comment(rest)
                for j, ch in enumerate(text):
                    if ch == "{":
                        depth += 1
                    elif ch == "}":
                        depth -= 1
                        if depth == 0:
                            if text[j + 1:].strip():
                                raise ZSyntaxError(f"line {i + 1}: unexpected text after "
                                                   f"the '}}' that closes {what}")
                            break
                    seg.append(ch)
                body.append("".join(seg).strip())
                if depth == 0:
                    break
                i += 1
                if i >= len(lines):
                    raise ZSyntaxError(f"line {start}: the '{{' of {what} is never closed")
                rest = lines[i]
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
            raw.append(("box", name, decl, pred, start))
            i += 1
            continue
        m = _BOX_OPEN.match(s)
        if m:
            flush()
            name = m.group(1)
            start = i + 1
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
            raw.append(("box", name, decl, pred, start))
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
            cur_start = i + 1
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


def parse_document(text: str) -> list[Paragraph]:
    paras: list[Paragraph] = []
    schema_names: set[str] = set()
    for item in split_document(text):
        if item[0] == "box":
            _, name, d, pr, line = item
            para = parse_box(name, d, pr, line)
            para.text = "\n".join(d + ["---"] + pr)
            paras.append(para)
        else:
            _, txt, line = item
            for para in parse_text_paragraph(txt, line, schema_names):
                paras.append(para)
        for para in paras:
            if para.kind in ("schema", "schemaexpr"):
                schema_names.add(para.name)
    return paras
