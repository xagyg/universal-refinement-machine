// Turn AST nodes back into ASCII Z text (for reports and prompts).
namespace ZSpec2Cs;

public static class Unparse
{
    public static string DeclsText(IEnumerable<Decl> decls) =>
        string.Join("; ", decls.Select(d => d switch
        {
            VarDecl v => $"{v.Name} : {Text(v.Type)}",
            InclDecl i => (i.Mode.Length > 0 ? i.Mode + " " : "") + i.Schema + (i.Primed ? "'" : ""),
            _ => "?",
        }));

    public static string Text(Node? n)
    {
        if (n == null) return "";
        switch (n.Kind)
        {
            case "name": return n.S!;
            case "num": return n.Num.ToString();
            case "bool": return n.Bool ? "true" : "false";
            case "and": return $"({Text(n[0])} and {Text(n[1])})";
            case "or": return $"({Text(n[0])} or {Text(n[1])})";
            case "implies": return $"({Text(n[0])} => {Text(n[1])})";
            case "iff": return $"({Text(n[0])} <=> {Text(n[1])})";
            case "not": return $"not {Text(n[0])}";
            case "rel": return $"{Text(n[0])} {n.S} {Text(n[1])}";
            case "quant":
            {
                string cond = n[0] != null ? $" | {Text(n[0])}" : "";
                return $"({n.S} {DeclsText(n.Decls)}{cond} @ {Text(n[1])})";
            }
            case "setcomp":
            {
                string cond = n[0] != null ? $" | {Text(n[0])}" : "";
                string term = n[1] != null ? $" @ {Text(n[1])}" : "";
                return "{" + DeclsText(n.Decls) + cond + term + "}";
            }
            case "setlit": return "{" + string.Join(", ", n.Kids.Select(Text)) + "}";
            case "seqlit": return n.Kids.Length > 0 ? "<" + string.Join(", ", n.Kids.Select(Text)) + ">" : "<>";
            case "tuple": return "(" + string.Join(", ", n.Kids.Select(Text)) + ")";
            case "bin": return $"({Text(n[0])} {n.S} {Text(n[1])})";
            case "prefix": return n.S == "#" ? $"#{Text(n[0])}" : $"{n.S} {Text(n[0])}";
            case "neg": return $"-{Text(n[0])}";
            case "apply":
            {
                string a = Text(n[1]);
                return $"{Text(n[0])}({(n[1]!.Kind == "tuple" ? a[1..^1] : a)})";
            }
            case "image": return $"{Text(n[0])}(| {Text(n[1])} |)";
            case "inverse": return $"{Text(n[0])}~";
            case "arrow": return $"({Text(n[0])} {n.S} {Text(n[1])})";
            case "cross": return string.Join(" cross ", n.Kids.Select(Text));
            case "ite": return $"(if {Text(n[0])} then {Text(n[1])} else {Text(n[2])})";
            case "schemaref": return n.S!;
            case "dot": return $"{Text(n[0])}.{n.S}";
            case "promote": return (n.Bool ? "pre " : "") + $"{Text(n[0])}.{n.S}";
            case "dist": return $"({n.S} {DeclsText(n.Decls)} @ {Text(n[0])})";
            default: return n.Dump();
        }
    }
}
