"""Tokenizer for the ASCII Z dialect (see README, "Dialect")."""
from __future__ import annotations

import re
from dataclasses import dataclass


class ZSyntaxError(Exception):
    pass


@dataclass
class Tok:
    kind: str  # IDENT, NUM, OP, KW, NL, EOF
    value: str
    line: int

    def __repr__(self):
        return f"{self.kind}:{self.value}"


KEYWORDS = {
    "and", "or", "not", "forall", "exists", "exists1", "in", "notin", "subseteq",
    "subset", "union", "inter", "dom", "ran", "div", "mod", "P", "P1", "F", "F1",
    "seq", "seq1", "iseq", "N", "N1", "Z", "cross", "true", "false", "Delta", "Xi",
    "head", "tail", "last", "front", "rev", "first", "second", "max", "min",
    "if", "then", "else",
}

# Longest first.
OPERATORS = sorted([
    "::=", "==", "<=>", "=>", "-->>", ">->>", ">+>", "-+>", "-->", ">->", "<->",
    "|->", "<-|", "|>>", "<|", "|>", "++", "..", "<=", ">=", "/=", "(|", "|)",
    "\\/", "/\\", "<>", "{", "}", "(", ")", "[", "]", ",", ":", ";", "@", "|", "||!", ".",
    "=", "<", ">", "+", "-", "*", "#", "\\", "^", "~",
], key=len, reverse=True)

ALIASES = {"\\/": "union", "/\\": "inter"}

_ident = re.compile(r"[A-Za-z_][A-Za-z0-9_]*['?!]?")
_num = re.compile(r"\d+")

# Tokens after which a newline never ends a predicate (the line continues).
_CONT_AFTER = {"and", "or", "not", "=>", "<=>", "=", "/=", "<", "<=", ">", ">=", "in",
               "notin", "subseteq", "subset", "union", "inter", "\\", "++", "<|", "<-|",
               "|>", "|>>", "|->", "+", "-", "*", "div", "mod", "..", "^", "@", "|", ",",
               ":", "(", "[", "{", "-->", "-+>", ">->", ">+>", "-->>", ">->>", "<->",
               "cross", "==", "::=", "dom", "ran", "#", "forall", "exists", "exists1"}
# Tokens which, when they start a line, continue the previous line.
_CONT_BEFORE = {"and", "or", "=>", "<=>", "=", "/=", "<=", ">=", ">", "in", "notin",
                "subseteq", "subset", "union", "inter", "\\", "++", "<|", "<-|", "|>",
                "|>>", "|->", "+", "*", "div", "mod", "..", "^", "@", "|", ")", "]",
                "}", "-->", "-+>", ">->", ">+>", "-->>", ">->>", "<->", "cross", "then",
                "else"}


def strip_comment(line: str) -> str:
    m = re.search(r"(^|\s)--(\s|$)", line)
    return line[: m.start()] if m else line


def tokenize(text: str, first_line: int = 1) -> list[Tok]:
    toks: list[Tok] = []
    for ln, raw in enumerate(text.split("\n"), start=first_line):
        line = strip_comment(raw)
        i = 0
        while i < len(line):
            c = line[i]
            if c.isspace():
                i += 1
                continue
            m = _ident.match(line, i)
            if m:
                v = m.group(0)
                toks.append(Tok("KW" if v in KEYWORDS else "IDENT", v, ln))
                i = m.end()
                continue
            m = _num.match(line, i)
            if m:
                toks.append(Tok("NUM", m.group(0), ln))
                i = m.end()
                continue
            for op in OPERATORS:
                if line.startswith(op, i):
                    v = ALIASES.get(op, op)
                    toks.append(Tok("KW" if v in KEYWORDS else "OP", v, ln))
                    i += len(op)
                    break
            else:
                if line.startswith("!=", i):
                    raise ZSyntaxError(f"line {ln}: '!=' is not Z; write '/=' for not-equals "
                                       f"('!' only marks outputs, as in r!)")
                raise ZSyntaxError(f"line {ln}: unexpected character {c!r}")
        toks.append(Tok("NL", "\n", ln))
    return _clean_newlines(toks)


_OPERAND_END = {")", "]", "}", "|)", "<>", "~"}


def _clean_newlines(toks: list[Tok]) -> list[Tok]:
    out: list[Tok] = []
    depth = 0
    seq_depth = 0  # open sequence literals <a, b, ...>
    closers = set()  # ids of the '>' tokens that close a sequence literal
    for idx, t in enumerate(toks):
        if t.kind == "NL":
            nxt = next((u for u in toks[idx + 1:] if u.kind != "NL"), None)
            prev = out[-1] if out else None
            # a '>' that closes <x?> ends an expression; only greater-than continues
            cont = prev is not None and prev.value in _CONT_AFTER and id(prev) not in closers
            if (prev is None or depth > 0 or seq_depth > 0 or prev.kind == "NL" or cont
                    or nxt is None or nxt.value in _CONT_BEFORE):
                continue
            out.append(t)
            continue
        prev = out[-1] if out else None
        if t.value == "<" and t.kind == "OP" and not (
                prev is not None and (prev.kind in ("IDENT", "NUM") or id(prev) in closers
                                      or prev.value in _OPERAND_END)):
            seq_depth += 1  # '<' where an operand is expected opens a sequence
        elif t.value == ">" and t.kind == "OP" and seq_depth > 0:
            seq_depth -= 1
            closers.add(id(t))
        if t.value in ("(", "[", "{", "(|"):
            depth += 1
        elif t.value in (")", "]", "}", "|)"):
            depth = max(0, depth - 1)
        out.append(t)
    out.append(Tok("EOF", "", toks[-1].line if toks else 0))
    return out
