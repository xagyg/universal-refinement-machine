"""Turn AST tuples back into ASCII Z text (for reports and prompts)."""


def decls_text(decls):
    out = []
    for d in decls:
        if d[0] == "var":
            out.append(f"{d[1]} : {unparse(d[2])}")
        else:
            out.append((d[1] + " " if d[1] else "") + d[2] + ("'" if d[3] else ""))
    return "; ".join(out)


def unparse(n) -> str:
    if n is None:
        return ""
    k = n[0]
    if k == "name":
        return n[1]
    if k == "num":
        return str(n[1])
    if k == "bool":
        return "true" if n[1] else "false"
    if k in ("and", "or", "implies", "iff"):
        op = {"and": "and", "or": "or", "implies": "=>", "iff": "<=>"}[k]
        return f"({unparse(n[1])} {op} {unparse(n[2])})"
    if k == "not":
        return f"not {unparse(n[1])}"
    if k == "rel":
        return f"{unparse(n[2])} {n[1]} {unparse(n[3])}"
    if k == "quant":
        cond = f" | {unparse(n[3])}" if n[3] is not None else ""
        return f"({n[1]} {decls_text(n[2])}{cond} @ {unparse(n[4])})"
    if k == "setcomp":
        cond = f" | {unparse(n[2])}" if n[2] is not None else ""
        term = f" @ {unparse(n[3])}" if n[3] is not None else ""
        return "{" + decls_text(n[1]) + cond + term + "}"
    if k == "setlit":
        return "{" + ", ".join(unparse(x) for x in n[1]) + "}"
    if k == "seqlit":
        return "<" + ", ".join(unparse(x) for x in n[1]) + ">" if n[1] else "<>"
    if k == "tuple":
        return "(" + ", ".join(unparse(x) for x in n[1]) + ")"
    if k == "bin":
        return f"({unparse(n[2])} {n[1]} {unparse(n[3])})"
    if k == "prefix":
        return f"{n[1]} {unparse(n[2])}" if n[1] != "#" else f"#{unparse(n[2])}"
    if k == "neg":
        return f"-{unparse(n[1])}"
    if k == "apply":
        a = unparse(n[2])
        return f"{unparse(n[1])}({a[1:-1] if n[2][0] == 'tuple' else a})"
    if k == "image":
        return f"{unparse(n[1])}(| {unparse(n[2])} |)"
    if k == "inverse":
        return f"{unparse(n[1])}~"
    if k == "arrow":
        return f"({unparse(n[2])} {n[1]} {unparse(n[3])})"
    if k == "cross":
        return " cross ".join(unparse(x) for x in n[1])
    if k == "ite":
        return f"(if {unparse(n[1])} then {unparse(n[2])} else {unparse(n[3])})"
    if k == "schemaref":
        return n[1]
    if k == "dot":
        return f"{unparse(n[1])}.{n[2]}"
    if k == "promote":
        return ("pre " if n[3] else "") + f"{unparse(n[1])}.{n[2]}"
    if k == "dist":
        return f"({n[1]} {decls_text(n[2])} @ {unparse(n[3])})"
    return repr(n)


def conjuncts(p):
    if p[0] == "and":
        return conjuncts(p[1]) + conjuncts(p[2])
    return [p]
