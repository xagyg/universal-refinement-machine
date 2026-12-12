// Deterministic compiler: turns the constructive part of a Z or Object-Z spec into C#
// without a language model. The C# counterpart of zspec2py's compiler.py.
//
// Most operations in a spec are constructive: each after-state variable and output is given
// by an explicit equation (x' = e, y! = e), possibly under conditions, disjunctions or
// quantifiers over finite sets. The compiler solves each operation's predicate for its
// unknowns (after-state, outputs, local and existentially bound variables):
//
//   * a conjunct whose names are all known becomes a test (no case applies if it is false)
//   * v = e with v unknown and e known becomes an assignment
//   * A or B tries A, then B, each with the rest of the predicate (backtracking)
//   * A => B with A known becomes if (A) { B }
//   * exists x : S @ P binds x, by an equation in P if there is one, else by trying the
//     elements of S in order
//   * a.Op, a.INIT and 'and a : S @ a.Op' (Object-Z) plan the other objects' changes
//   * an after-state variable nothing constrains keeps its value (its type's empty value
//     in INIT); an output nothing constrains is left out
//
// Whatever it can't solve that way is reported, by operation and conjunct, and the
// operation becomes a stub that the LLM fills in (the conformance checker verifies the
// result either way). The same spec always gives the same code.
//
// Generated file layout: each operation Op becomes PlanOp(), which works out the change
// without making it and returns a ZPlan (changes to this object's fields, outputs keyed by
// Z name such as y!, and the planned changes of other objects), or throws ZNoCase when no
// case of the schema applies; and the public Op(), which plans, commits and converts the
// outputs. Values inside the file use long, bool, string, ZSet, ZSeq and ZTup.
using System.Text;
using System.Text.RegularExpressions;

namespace ZSpec2Cs;

public class UntranslatableException(string message, List<string>? conjuncts = null) : Exception(message)
{
    public List<string> Conjuncts { get; } = conjuncts ?? [];
}

/// <summary>A part of the spec the compiler did not translate.</summary>
public sealed record Gap(string Where, string Reason, List<string> Conjuncts)
{
    public string Text() =>
        $"{Where}: {Reason}" + (Conjuncts.Count > 0 ? "\n" + string.Join("\n", Conjuncts.Select(c => "    " + c)) : "");
}

public sealed class CompileResult
{
    public string Code { get; init; } = "";
    public List<Gap> Gaps { get; init; } = [];
    public List<string> Notes { get; init; } = [];
    public List<string> Translated { get; init; } = [];
    public bool Complete => Gaps.Count == 0;

    public string Summary()
    {
        var lines = new List<string> { $"translated: {(Translated.Count > 0 ? string.Join(", ", Translated) : "-")}" };
        if (Gaps.Count > 0)
        {
            lines.Add("not translated (stubbed; needs the LLM or a hand-written body):");
            lines.AddRange(Gaps.Select(g => "  " + g.Text().Replace("\n", "\n  ")));
        }
        if (Notes.Count > 0)
        {
            lines.Add("choices made:");
            lines.AddRange(Notes.Select(n => "  " + n));
        }
        return string.Join("\n", lines);
    }
}

/// <summary>Code for an expression and its C# type: long, bool or object.</summary>
readonly record struct Ex(string Code, string Ty);

sealed class CScope
{
    public ZClass? Cls;
    public Dictionary<string, Ex> B = [];          // known Z names -> C# code
    public Dictionary<string, Node> Types = [];    // Z name -> declared type
    public HashSet<string> After = [];             // after-state names (x')
    public string Mode = "op";                     // op or init
    public string Eff = "[]";                      // the effects list so far
    public HashSet<string> NonNeg = [];            // names known to be >= 0
    public HashSet<string> Tested = [];            // conditions already tested
    public Dictionary<string, Ex> Memo = [];       // code already computed into a local -> that local

    public CScope Copy() => new()
    {
        Cls = Cls, B = new(B), Types = new(Types), After = new(After), Mode = Mode, Eff = Eff,
        NonNeg = new(NonNeg), Tested = new(Tested), Memo = new(Memo),
    };
}

public sealed class Compiler
{
    readonly Spec spec;
    readonly string source;
    readonly bool oz;
    readonly List<Gap> gaps = [];
    readonly List<string> notes = [];
    readonly List<string> translated = [];
    readonly string? boolType;
    readonly Dictionary<string, bool> boolConsts;
    readonly Dictionary<string, Ex> globals = [];  // constants and abbreviations
    readonly HashSet<string> memberNames = [];
    HashSet<string> localNames = [];
    int counter;
    bool partial;
    string where = "";

    static readonly Dictionary<string, long?> IntTypes = new() { ["N"] = 0, ["N1"] = 1, ["Z"] = null };
    static readonly Dictionary<string, string> PartialPrefix = new()
    {
        ["head"] = "Head", ["tail"] = "Tail", ["last"] = "Last", ["front"] = "Front", ["max"] = "Max", ["min"] = "Min",
    };
    static readonly Dictionary<string, string> SetOps = new()
    {
        ["<|"] = "DRes", ["<-|"] = "NDRes", ["|>"] = "RRes", ["|>>"] = "NRRes", ["++"] = "Override",
        ["union"] = "Union", ["inter"] = "Inter", ["\\"] = "Diff",
    };
    static readonly HashSet<string> Reserved =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
        "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
        "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
        "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null",
        "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly",
        "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct",
        "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while", "var", "from", "where", "select",
        "let", "join", "orderby", "group", "into", "value", "Constants", "Defs", "Zrt", "ZSet", "ZSeq",
        "ZTup", "ZPlan", "ZObject", "ZNoCase", "ZNoInit", "PreconditionException", "p", "e",
    ];

    public Compiler(Spec spec, string sourceName = "the spec")
    {
        this.spec = spec;
        source = sourceName;
        oz = spec.Classes.Count > 0;
        boolType = spec.BoolType;
        boolConsts = boolType != null ? spec.BoolConstants(boolType) : [];
    }

    public static CompileResult CompileSpec(Spec spec, string sourceName = "the spec") => new Compiler(spec, sourceName).Compile();

    public static CompileResult CompileFile(string path, string? dialect = null)
    {
        var spec = Spec.Load(File.ReadAllText(path), Spec.DialectFor(path, dialect));
        return CompileSpec(spec, Path.GetFileName(path));
    }

    // -- names ---------------------------------------------------------------------------------

    static string Ident(string z)
    {
        var s = z.Replace("''", "_mid").Replace("'", "_new").Replace("~", "_link").Replace("#", "_");
        s = Regex.Replace(s, @"\W", "_");
        if (s.Length == 0 || char.IsDigit(s[0])) s = "_" + s;
        return s;
    }

    string Fresh(string z)
    {
        string b = Ident(z), name = b;
        while (localNames.Contains(name) || Reserved.Contains(name) || memberNames.Contains(name))
            name = $"{b}{++counter}";
        localNames.Add(name);
        return name;
    }

    string Field(string n)
    {
        var a = Ident(n);
        return memberNames.Contains(a) || Reserved.Contains(a) || spec.Classes.ContainsKey(a)
            || (spec.State != null && a == spec.State.Name) ? "_" + a : a;
    }

    bool IsGlobal(string z) =>
        globals.ContainsKey(z) || boolConsts.ContainsKey(z) || z == boolType || spec.FreeConstant(z) != null
        || spec.FreeTypes.ContainsKey(z) || spec.Given.Contains(z) || IntTypes.ContainsKey(z)
        || spec.Classes.ContainsKey(z) || spec.Defines.ContainsKey(z);

    static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    static string Short(string s, int n = 100)
    {
        s = Regex.Replace(string.Join(" ", s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), @"#\d+", "");
        return s.Length <= n ? s : s[..(n - 3)] + "...";
    }

    // -- types ---------------------------------------------------------------------------------

    Node ResolveType(Node t, HashSet<string>? seen = null)
    {
        while (t.Kind == "prefix" && t.S is "own" or "poly") t = t[0]!;
        seen ??= [];
        if (t.Kind == "name" && spec.Defines.TryGetValue(t.S!, out var d) && seen.Add(t.S!)
            && d.Kind is "prefix" or "arrow" or "cross" or "name")
            return ResolveType(d, seen);
        return t;
    }

    string Descriptor(Node t)
    {
        t = ResolveType(t);
        if (t.Kind == "arrow")
            return t.S == "<->" ? $"set tup2 {Descriptor(t[0]!)} {Descriptor(t[1]!)}" : $"fun {Descriptor(t[0]!)} {Descriptor(t[1]!)}";
        if (t.Kind == "prefix" && t.S is "P" or "P1" or "F" or "F1") return $"set {Descriptor(t[0]!)}";
        if (t.Kind == "prefix" && t.S is "seq" or "seq1" or "iseq") return $"seq {Descriptor(t[0]!)}";
        if (t.Kind == "cross") return $"tup{t.Kids.Length} " + string.Join(" ", t.Kids.Select(k => Descriptor(k!)));
        return "id";
    }

    string? KindOfType(Node t)
    {
        t = ResolveType(t);
        switch (t.Kind)
        {
            case "name":
                var n = t.S!;
                if (IntTypes.ContainsKey(n)) return "int";
                if (n == boolType) return "bool";
                if (spec.FreeTypes.ContainsKey(n) || spec.Given.Contains(n)) return "atom";
                if (spec.Classes.ContainsKey(n)) return "obj";
                return null;
            case "bin" when t.S == "..": return "int";
            case "arrow": return "set";
            case "prefix" when t.S is "P" or "P1" or "F" or "F1": return "set";
            case "prefix" when t.S is "seq" or "seq1" or "iseq": return "seq";
            case "cross": return "tuple";
        }
        return null;
    }

    static string CType(string? kind) => kind switch { "int" => "long", "bool" => "bool", _ => "object" };

    string? Kind(Node n, CScope? sc)
    {
        switch (n.Kind)
        {
            case "num" or "neg": return "int";
            case "name":
            {
                var z = n.S!;
                if (sc != null && sc.Types.TryGetValue(z, out var t)) return KindOfType(t);
                if (boolConsts.ContainsKey(z)) return "bool";
                if (spec.FreeConstant(z) != null) return "atom";
                foreach (var (decls, _) in spec.AxDefs)
                    foreach (var (cn, ct) in decls)
                        if (cn == z) return KindOfType(ct);
                if (spec.Defines.TryGetValue(z, out var d)) return Kind(d, null);
                return null;
            }
            case "bin":
                if (n.S is "+" or "-" or "*" or "div" or "mod") return "int";
                if (n.S == "^") return "seq";
                if (n.S == ".." || SetOps.ContainsKey(n.S!)) return "set";
                return n.S == "|->" ? "tuple" : null;
            case "prefix":
                return n.S switch
                {
                    "#" or "max" or "min" or "isqrt" => "int",
                    "dom" or "ran" => "set",
                    "tail" or "front" or "rev" => "seq",
                    _ => null,
                };
            case "setlit" or "setcomp" or "image" or "inverse": return "set";
            case "seqlit": return "seq";
            case "tuple": return "tuple";
            case "ite":
            {
                var a = Kind(n[1]!, sc);
                return a == Kind(n[2]!, sc) ? a : null;
            }
        }
        return null;
    }

    bool NonNeg(Node n, CScope sc) => n.Kind switch
    {
        "num" => n.Num >= 0,
        "name" => sc.NonNeg.Contains(n.S!) || (sc.Types.TryGetValue(n.S!, out var t) && t.Kind == "name" && t.S is "N" or "N1"),
        "bin" when n.S is "+" or "*" or "div" or "mod" => NonNeg(n[0]!, sc) && NonNeg(n[1]!, sc),
        "prefix" when n.S == "#" => true,
        _ => false,
    };

    // -- coercions -----------------------------------------------------------------------------

    static bool Atomic(string code) => Regex.IsMatch(code, @"^[\w.@]+$") || Balanced(code);

    static string P(string code) => Atomic(code) ? code : $"({code})";

    static string L(Ex e) => e.Ty == "long" ? e.Code : $"(long){P(e.Code)}";
    static string Bo(Ex e) => e.Ty == "bool" ? e.Code : $"(bool){P(e.Code)}";
    static string As(Ex e, string ty) => ty switch { "long" => L(e), "bool" => Bo(e), _ => e.Code };

    // -- expressions ---------------------------------------------------------------------------

    Ex NameRef(string z, CScope? sc)
    {
        if (sc != null && sc.B.TryGetValue(z, out var e)) return e;
        if (globals.TryGetValue(z, out var g)) return g;
        if (boolConsts.TryGetValue(z, out var b)) return new(b ? "true" : "false", "bool");
        if (spec.FreeConstant(z) != null) return new(Q(z), "object");
        if (z == boolType) return new("Zrt.Set(false, true)", "object");
        if (spec.FreeTypes.TryGetValue(z, out var cs)) return new($"Zrt.Set({string.Join(", ", cs.Select(Q))})", "object");
        if (IntTypes.ContainsKey(z) || spec.Given.Contains(z) || spec.Classes.ContainsKey(z))
            throw new UntranslatableException($"the set {z} is used as a value, and a program can't list it");
        throw new UntranslatableException($"{z} has no value here");
    }

    Ex E(Node n, CScope? sc)
    {
        switch (n.Kind)
        {
            case "num": return new($"{n.Num}L", "long");
            case "neg": return new($"-{P(L(E(n[0]!, sc)))}", "long");
            case "name": return NameRef(n.S!, sc);
            case "dot":
            {
                var attr = n.S!;
                if (attr.EndsWith('\'')) throw new UntranslatableException($"{Unparse.Text(n)}: another object's after-state");
                var (cname, target) = Target(n[0]!, sc, attr);
                var t = target.State!.Decls.FirstOrDefault(d => d.Name == attr).Type
                        ?? throw new UntranslatableException($"class {cname} has no attribute {attr}");
                return new($"(({cname}){P(E(n[0]!, sc).Code)}).{Field(attr)}", CType(KindOfType(t)));
            }
            case "tuple": return new($"Zrt.Tup({string.Join(", ", n.Kids.Select(k => E(k!, sc).Code))})", "object");
            case "setlit":
                return n.Kids.Length == 0 ? new("ZSet.Empty", "object")
                    : new($"Zrt.Set({string.Join(", ", n.Kids.Select(k => E(k!, sc).Code))})", "object");
            case "seqlit":
                return n.Kids.Length == 0 ? new("ZSeq.Empty", "object")
                    : new($"Zrt.Seq({string.Join(", ", n.Kids.Select(k => E(k!, sc).Code))})", "object");
            case "setcomp": return SetComp(n, sc);
            case "bin": return Bin(n, sc);
            case "prefix": return Prefix(n, sc);
            case "apply":
            {
                var f = n[0]!;
                if (f.Kind == "name" && f.S == "succ") return new($"{P(L(E(n[1]!, sc)))} + 1L", "long");
                partial = true;
                return new($"Zrt.Apply({E(f, sc).Code}, {E(n[1]!, sc).Code})", "object");
            }
            case "image": return new($"Zrt.Image({E(n[0]!, sc).Code}, {E(n[1]!, sc).Code})", "object");
            case "inverse": return new($"Zrt.Inverse({E(n[0]!, sc).Code})", "object");
            case "ite":
            {
                var a = E(n[1]!, sc);
                var b = E(n[2]!, sc);
                var c = Pe(n[0]!, sc);
                if (a.Ty == b.Ty) return new($"{P(c)} ? {P(a.Code)} : {P(b.Code)}", a.Ty);
                return new($"{P(c)} ? (object){P(a.Code)} : (object){P(b.Code)}", "object");
            }
            case "arrow" or "cross":
                throw new UntranslatableException($"the type {Unparse.Text(n)} is used as a value");
        }
        throw new UntranslatableException($"{Unparse.Text(n)}: {n.Kind} expressions are not supported");
    }

    Ex Bin(Node n, CScope? sc)
    {
        var (op, l, r) = (n.S!, n[0]!, n[1]!);
        switch (op)
        {
            case "|->": return new($"Zrt.Tup({E(l, sc).Code}, {E(r, sc).Code})", "object");
            case "+" or "-" or "*": return new($"{P(L(E(l, sc)))} {op} {P(L(E(r, sc)))}", "long");
            case "div" or "mod":
                if (!(r.Kind == "num" && r.Num != 0)) partial = true;
                return new($"Zrt.{(op == "div" ? "Div" : "Mod")}({L(E(l, sc))}, {L(E(r, sc))})", "long");
            case "..": return new($"Zrt.RangeSet({L(E(l, sc))}, {L(E(r, sc))})", "object");
            case "^":
            {
                var parts = new List<Node>();
                void Walk(Node x)
                {
                    if (x.Kind == "bin" && x.S == "^") { Walk(x[0]!); Walk(x[1]!); }
                    else parts.Add(x);
                }
                Walk(n);
                return new($"Zrt.Cat({string.Join(", ", parts.Select(p => E(p, sc).Code))})", "object");
            }
        }
        if (SetOps.TryGetValue(op, out var fn))
        {
            if (op is "union" or "inter" or "\\")
            {
                if (Kind(l, sc) == "seq" || Kind(r, sc) == "seq")
                    throw new UntranslatableException($"{Unparse.Text(n)}: set operation on a sequence");
                if (r.Kind == "name" && (IntTypes.ContainsKey(r.S!) || spec.Given.Contains(r.S!)))
                    throw new UntranslatableException($"{Unparse.Text(n)}: set operation with an infinite set");
            }
            return new($"Zrt.{fn}({E(l, sc).Code}, {E(r, sc).Code})", "object");
        }
        throw new UntranslatableException($"operator {op}");
    }

    Ex Prefix(Node n, CScope? sc)
    {
        var (op, e) = (n.S!, n[0]!);
        if (op == "#") return new($"Zrt.Card({E(e, sc).Code})", "long");
        if (op is "dom" or "ran") return new($"Zrt.{(op == "dom" ? "Dom" : "Ran")}({E(e, sc).Code})", "object");
        if (PartialPrefix.TryGetValue(op, out var fn))
        {
            partial = true;
            return new($"Zrt.{fn}({E(e, sc).Code})", op is "max" or "min" ? "long" : "object");
        }
        if (op == "rev") return new($"Zrt.Rev({E(e, sc).Code})", "object");
        if (op is "first" or "second") return new($"Zrt.{(op == "first" ? "First" : "Second")}({E(e, sc).Code})", "object");
        if (op == "isqrt") return new($"Zrt.Isqrt({L(E(e, sc))})", "long");  // made by the solver, never in a spec
        throw new UntranslatableException($"{op} {Unparse.Text(e)}: the type or operator {op} is not supported in an expression");
    }

    /// <summary>C# code to go through the set t in a fixed order, and the element type.</summary>
    Ex Domain(Node t, CScope? sc)
    {
        var t0 = t;
        if (t.Kind == "name" && spec.Defines.TryGetValue(t.S!, out var d) && d.Kind != "bin") t = ResolveType(t);
        if (t.Kind == "bin" && t.S == "..") return new($"Zrt.Range({L(E(t[0]!, sc))}, {L(E(t[1]!, sc))})", "long");
        if (t.Kind == "name")
        {
            var z = t.S!;
            if (z == boolType) return new("new object[] { false, true }", "object");
            if (spec.FreeTypes.TryGetValue(z, out var cs)) return new($"new object[] {{ {string.Join(", ", cs.Select(Q))} }}", "object");
            if (IntTypes.ContainsKey(z) || spec.Given.Contains(z) || spec.Classes.ContainsKey(z))
                throw new UntranslatableException($"can't go through every element of {z}");
        }
        if (t.Kind is "arrow" or "cross" || (t.Kind == "prefix" && t.S is "P" or "P1" or "F" or "F1" or "seq" or "seq1" or "iseq"))
            throw new UntranslatableException($"can't go through every element of {Unparse.Text(t0)}");
        return new($"Zrt.Choices({E(t0, sc).Code})", "object");
    }

    Ex SetComp(Node n, CScope? sc)
    {
        var inner = sc?.Copy() ?? new CScope();
        var lines = new List<string>();
        var names = new List<Ex>();
        foreach (var d in n.Decls)
        {
            if (d is not VarDecl v) throw new UntranslatableException("schema references in a set comprehension");
            var dom = Domain(v.Type, inner);
            var py = Fresh(v.Name);
            inner.B[v.Name] = new(py, dom.Ty);
            inner.Types[v.Name] = v.Type;
            names.Add(new(py, dom.Ty));
            lines.Add($"from {py} in {dom.Code}");
        }
        string term = n[1] != null ? E(n[1]!, inner).Code
            : names.Count == 1 ? names[0].Code : $"Zrt.Tup({string.Join(", ", names.Select(x => x.Code))})";
        if (n[0] != null) lines.Add($"where {Pe(n[0]!, inner)}");
        return new($"Zrt.SetOf({string.Join(" ", lines)} select (object){P(term)})", "object");
    }

    // -- predicates as C# booleans -------------------------------------------------------------

    string Pe(Node p, CScope? sc)
    {
        switch (p.Kind)
        {
            case "and": return $"{P(Pe(p[0]!, sc))} && {P(Pe(p[1]!, sc))}";
            case "or": return $"{P(Pe(p[0]!, sc))} || {P(Pe(p[1]!, sc))}";
            case "not":
            {
                var inner = Pe(p[0]!, sc);
                if (inner.StartsWith('!') && Regex.IsMatch(inner[1..], @"^[\w.]+(\(\))?$")) return inner[1..];
                return $"!{P(inner)}";
            }
            case "implies": return $"!{P(Pe(p[0]!, sc))} || {P(Pe(p[1]!, sc))}";
            case "iff": return $"{P(Pe(p[0]!, sc))} == {P(Pe(p[1]!, sc))}";
            case "bool": return p.Bool ? "true" : "false";
            case "rel":
            {
                bool saved = partial;
                partial = false;
                var code = Rel(p, sc);
                if (partial) code = $"Zrt.Holds(() => {code})";
                partial = saved;
                return code;
            }
            case "quant": return Quant(p, sc!);
            case "promote" when p.S == "INIT":
            {
                var (cname, _) = Target(p[0]!, sc, "INIT");
                return $"(({cname}){P(E(p[0]!, sc).Code)}).IsInit()";
            }
            case "typegoal": return MemberCode(E(Node.Name(p.S!), sc), p[0]!, sc);
        }
        throw new UntranslatableException($"{Unparse.Text(p)} can't be used as a test");
    }

    string Rel(Node p, CScope? sc)
    {
        var (op, l, r) = (p.S!, p[0]!, p[1]!);
        if (op is "in" or "notin")
        {
            var code = MemberCode(E(l, sc), r, sc);
            return op == "in" ? code : $"!{P(code)}";
        }
        var a = E(l, sc);
        var b = E(r, sc);
        if (op is "=" or "/=")
        {
            if (a.Ty == "long" || b.Ty == "long")
                return $"{L(a)} {(op == "=" ? "==" : "!=")} {L(b)}";
            if (a.Ty == "bool" || b.Ty == "bool")
            {
                foreach (var (x, y) in new[] { (a, b), (b, a) })
                    if (y.Code is "true" or "false")
                        return (y.Code == "true") == (op == "=") ? Bo(x) : $"!{P(Bo(x))}";
                return $"{Bo(a)} {(op == "=" ? "==" : "!=")} {Bo(b)}";
            }
            var eq = $"Zrt.Eq({a.Code}, {b.Code})";
            return op == "=" ? eq : "!" + eq;
        }
        if (op is "<" or "<=" or ">" or ">=") return $"{L(a)} {op} {L(b)}";
        if (op is "subseteq" or "subset")
        {
            if (IsType(r))
            {
                var v = Fresh("x");
                return $"Zrt.Elements({a.Code}).All({v} => {MemberCode(new(v, "object"), r, sc)})";
            }
            return $"Zrt.{(op == "subseteq" ? "SubsetEq" : "Subset")}({a.Code}, {b.Code})";
        }
        throw new UntranslatableException($"relation {op}");
    }

    bool IsType(Node t)
    {
        t = ResolveType(t);
        if (t.Kind == "name") return IntTypes.ContainsKey(t.S!) || spec.Given.Contains(t.S!) || spec.Classes.ContainsKey(t.S!);
        return t.Kind is "arrow" or "cross" || (t.Kind == "prefix" && t.S is "P" or "P1" or "F" or "F1" or "seq" or "seq1" or "iseq");
    }

    /// <summary>C# test for v in s.</summary>
    string MemberCode(Ex v, Node s, CScope? sc)
    {
        var s0 = s;
        while (s.Kind == "prefix" && s.S is "own" or "poly") s = s[0]!;
        if (s.Kind == "name")
        {
            var z = s.S!;
            if (IntTypes.TryGetValue(z, out var lo)) return lo == null ? "true" : $"{L(v)} >= {lo}";
            if (spec.Given.Contains(z) || spec.Classes.ContainsKey(z) || z == boolType) return "true";
            if (spec.FreeTypes.TryGetValue(z, out var cs))
                return $"Zrt.Member({v.Code}, Zrt.Set({string.Join(", ", cs.Select(Q))}))";
        }
        if (s.Kind == "bin" && s.S == "..")
            return $"{L(E(s[0]!, sc))} <= {L(v)} && {L(v)} <= {L(E(s[1]!, sc))}";
        if (s.Kind is "arrow" or "cross" || (s.Kind == "prefix" && s.S is "P" or "P1" or "F" or "F1" or "seq" or "seq1" or "iseq"))
            return "true";  // values are built with the right shape
        return $"Zrt.Member({v.Code}, {E(s0, sc).Code})";
    }

    string Quant(Node p, CScope sc)
    {
        var inner = sc.Copy();
        var loops = new List<(string V, Ex Dom)>();
        foreach (var d in p.Decls)
        {
            if (d is not VarDecl v) throw new UntranslatableException("schema references in a quantifier");
            var dom = Domain(v.Type, inner);
            var py = Fresh(v.Name);
            inner.B[v.Name] = new(py, dom.Ty);
            inner.Types[v.Name] = v.Type;
            loops.Add((py, dom));
        }
        string? c = p[0] != null ? Pe(p[0]!, inner) : null;
        string b = Pe(p[1]!, inner);
        if (p.S == "exists1")
        {
            var from = string.Join(" ", loops.Select(x => $"from {x.V} in {x.Dom.Code}"));
            return $"(({from} where {(c != null ? P(c) + " && " : "")}{P(b)} select 1).Count() == 1)";
        }
        string body = p.S == "forall" ? (c != null ? $"!{P(c)} || {P(b)}" : b) : (c != null ? $"{P(c)} && {P(b)}" : b);
        string m = p.S == "forall" ? "All" : p.S == "exists" ? "Any" : throw new UntranslatableException($"quantifier {p.S}");
        for (int i = loops.Count - 1; i >= 0; i--)
            body = $"{P(loops[i].Dom.Code)}.{m}({loops[i].V} => {body})";
        return body;
    }

    // -- solving a schema ----------------------------------------------------------------------

    static List<Node> Flatten(IEnumerable<Node> goals)
    {
        var output = new List<Node>();
        foreach (var g in goals)
        {
            if (g.Kind == "and") output.AddRange(Flatten([g[0]!, g[1]!]));
            else if (!g.IsTrue) output.Add(g);
        }
        return output;
    }

    static bool Contains(Node? node, params string[] kinds) =>
        node != null && (kinds.Contains(node.Kind) || node.Kids.Any(k => Contains(k, kinds)));

    bool Known(Node node, CScope sc)
    {
        if (node.Kind == "typegoal") return sc.B.ContainsKey(node.S!);
        if (Contains(node, "promote", "dist") && !OnlyKnownInits(node, sc)) return false;
        return Ast.FreeNames(node).All(z => sc.B.ContainsKey(z) || IsGlobal(z));
    }

    bool OnlyKnownInits(Node node, CScope sc)
    {
        if (node.Kind == "dist") return false;
        if (node.Kind == "promote") return node.S == "INIT" && Known(node[0]!, sc);
        return node.Kids.All(k => k == null || OnlyKnownInits(k, sc));
    }

    HashSet<string> Unknowns(Node node, CScope sc) =>
        Ast.FreeNames(node).Where(z => !sc.B.ContainsKey(z) && !IsGlobal(z)).ToHashSet();

    delegate void Finish(CScope sc, List<string> output, int ind);

    static string Pad(int ind) => new(' ', 4 * ind);

    void Test(string cond, string msg, CScope sc, List<string> output, string pad)
    {
        cond = Strip(cond);
        if (cond == "true" || sc.Tested.Contains(cond)) return;
        sc.Tested.Add(cond);
        bool neg = cond.StartsWith('!') && Regex.IsMatch(cond[1..], @"^[\w.]+(\(\))?$");
        output.Add($"{pad}if ({(neg ? cond[1..] : $"!{P(cond)}")}) throw new ZNoCase({Q(Short(msg))});");
    }

    void Solve(List<Node> goals, CScope sc, List<string> output, int ind, Finish finish)
    {
        goals = Flatten(goals);
        var pad = Pad(ind);
        if (goals.Count == 0) { finish(sc, output, ind); return; }
        List<Node> Rest(int i) => goals.Where((_, j) => j != i).ToList();
        // 0. exists (and e in {k : S @ t}) whose variables equations fix: solve for them
        // instead of testing by search, even when every free name is known
        for (int i = 0; i < goals.Count; i++)
            if (AsExists(goals[i]) is { } q && SolvableExists(q, sc))
            {
                var (added, sc2) = OpenExists(q, sc);
                Solve([.. added, .. Rest(i)], sc2, output, ind, finish);
                return;
            }
        // 1. tests: every name known
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            if (!Known(g, sc)) continue;
            sc = sc.Copy();
            if (g.Kind == "typegoal")
            {
                var t = g[0]!;
                long? lo = t.Kind == "name" && IntTypes.TryGetValue(t.S!, out var x) ? x : null;
                if (lo != null && !(lo == 0 && sc.NonNeg.Contains(g.S!)))
                    Test(MemberCode(sc.B[g.S!], t, sc), $"{g.S} : {Unparse.Text(t)}", sc, output, pad);
            }
            else Test(Pe(g, sc), Unparse.Text(g), sc, output, pad);
            Solve(Rest(i), sc, output, ind, finish);
            return;
        }
        // 2. definitions v = e
        for (int i = 0; i < goals.Count; i++)
            if (Definition(goals[i], sc) is var (v, e))
            {
                sc = sc.Copy();
                Assign(v, e, sc, output, pad);
                Solve(Rest(i), sc, output, ind, finish);
                return;
            }
        // 2b. equations solved for their one unknown (k * k = x?, n' + 1 = n, x in {e}): one
        // computed value instead of a search. Whole division and square roots may miss, so
        // then the equation stays as a test.
        for (int i = 0; i < goals.Count; i++)
            if (Solved(goals[i], sc) is var (v, e, exact))
            {
                sc = sc.Copy();
                Assign(v, e, sc, output, pad);
                Solve(exact ? Rest(i) : goals, sc, output, ind, finish);
                return;
            }
        // 3. operations on other objects
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            if (g.Kind == "promote" && PromoteReady(g, sc))
            {
                sc = sc.Copy();
                Promote(g, sc, output, pad);
                Solve(Rest(i), sc, output, ind, finish);
                return;
            }
            if (g.Kind == "dist" && DistNames(g).All(z => sc.B.ContainsKey(z) || IsGlobal(z)))
            {
                if (g.S == "and")
                {
                    sc = sc.Copy();
                    DistAnd(g, sc, output, pad);
                    Solve(Rest(i), sc, output, ind, finish);
                    return;
                }
                DistChoice(g, Rest(i), sc, output, ind, finish);
                return;
            }
        }
        // 4. A => B with A known
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            if (g.Kind != "implies" || !Known(g[0]!, sc)) continue;
            output.Add($"{pad}if ({Strip(Pe(g[0]!, sc))})");
            output.Add($"{pad}{{");
            Solve([g[1]!, .. Rest(i)], sc.Copy(), output, ind + 1, finish);
            output.Add($"{pad}}}");
            Solve(Rest(i), sc, output, ind, finish);
            return;
        }
        // 5. disjunctions: try each case with the rest of the predicate
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            if (g.Kind != "or") continue;
            var cases = new List<Node>();
            void Walk(Node x)
            {
                if (x.Kind == "or") { Walk(x[0]!); Walk(x[1]!); }
                else cases.Add(x);
            }
            Walk(g);
            Cases(cases, Rest(i), sc, output, ind, finish);
            return;
        }
        // 6. exists: its variables become unknowns, with their types as goals
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            if (g.Kind != "quant" || g.S != "exists") continue;
            var (added, sc2) = OpenExists(g, sc);
            Solve([.. added, .. Rest(i)], sc2, output, ind, finish);
            return;
        }
        // 7. a choice: v in S with S known and listable
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            if (!(g.Kind == "rel" && g.S == "in" && g[0]!.Kind == "name" && !sc.B.ContainsKey(g[0]!.S!)
                  && !IsGlobal(g[0]!.S!) && Known(g[1]!, sc))) continue;
            Ex dom;
            try { dom = Domain(g[1]!, sc); }
            catch (UntranslatableException) { continue; }
            var v = g[0]!.S!;
            sc = sc.Copy();
            var py = Local(v);
            output.Add($"{pad}foreach ({dom.Ty} {py} in {dom.Code})");
            output.Add($"{pad}{{");
            output.Add($"{pad}    try");
            output.Add($"{pad}    {{");
            sc.B[v] = new(py, dom.Ty);
            Solve(Rest(i), sc, output, ind + 2, finish);
            output.Add($"{pad}    }}");
            output.Add($"{pad}    catch (ZNoCase) {{ }}");
            output.Add($"{pad}}}");
            output.Add($"{pad}throw new ZNoCase({Q(Short($"no {v} in {Unparse.Text(g[1]!)} works"))});");
            return;
        }
        // 8. after-state variables nothing defines: keep them (INIT: an empty value)
        var blocking = new HashSet<string>();
        var defined = new HashSet<string>();
        foreach (var g in goals)
        {
            if (g.Kind != "typegoal") blocking.UnionWith(Unknowns(g, sc));
            if (g.Kind == "rel" && g.S == "=")
                foreach (var side in g.Kids)
                    if (side!.Kind == "name") defined.Add(side.S!);
        }
        // only variables no equation would define: x' = y! with y! unknown is a constraint
        // to solve, not a reason to keep x
        var defaults = blocking.Where(z => sc.After.Contains(z) && !defined.Contains(z)).Order(StringComparer.Ordinal).ToList();
        if (defaults.Count > 0)
        {
            sc = sc.Copy();
            foreach (var z in defaults) Default(z, sc, output, pad);
            Solve(goals, sc, output, ind, finish);
            return;
        }
        var hard = goals.Where(g => g.Kind != "typegoal").ToList();
        if (hard.Count == 0) { finish(sc, output, ind); return; }
        throw new UntranslatableException("can't solve for " + (blocking.Count > 0 ? string.Join(", ", blocking.Order(StringComparer.Ordinal)) : "-"),
                                          hard.Select(Unparse.Text).ToList());
    }

    void Cases(List<Node> cases, List<Node> rest, CScope sc, List<string> output, int ind, Finish finish)
    {
        var pad = Pad(ind);
        if (cases.Count == 1) { Solve([cases[0], .. rest], sc.Copy(), output, ind, finish); return; }
        output.Add($"{pad}try");
        output.Add($"{pad}{{");
        Solve([cases[0], .. rest], sc.Copy(), output, ind + 1, finish);
        output.Add($"{pad}}}");
        output.Add($"{pad}catch (ZNoCase) {{ }}");
        Cases(cases.Skip(1).ToList(), rest, sc, output, ind, finish);
    }

    /// <summary>The goals of exists x : T | P @ Q with x renamed to a fresh unknown.</summary>
    (List<Node>, CScope) OpenExists(Node g, CScope sc)
    {
        sc = sc.Copy();
        var mapping = new Dictionary<string, string>();
        foreach (var d in g.Decls)
        {
            if (d is not VarDecl v) throw new UntranslatableException("schema references in a quantifier");
            mapping[v.Name] = $"{v.Name}#{++counter}";
        }
        var added = new List<Node>();
        foreach (var v in g.Decls.Cast<VarDecl>())
        {
            var zn = mapping[v.Name];
            var t = Ast.Rename(v.Type, mapping);
            sc.Types[zn] = t;
            added.Add(Node.Rel("in", Node.Name(zn), t));
        }
        foreach (var part in new[] { g[0], g[1] })
            if (part != null) added.Add(Ast.Rename(part, mapping));
        return (added, sc);
    }

    /// <summary>An exists for a goal that is one: e in {k : S | P @ t} is exists k : S | P @ t = e.</summary>
    static Node? AsExists(Node g)
    {
        if (g.Kind == "quant" && g.S == "exists") return g;
        if (g.Kind == "rel" && g.S == "in" && g[1]!.Kind == "setcomp")
        {
            var sc = g[1]!;
            var term = sc[1];
            if (term == null)
            {
                if (sc.Decls.Length != 1 || sc.Decls[0] is not VarDecl v) return null;
                term = Node.Name(v.Name);
            }
            return Node.Quant("exists", sc.Decls, sc[0], Node.Rel("=", term, g[0]!));
        }
        return null;
    }

    /// <summary>Whether every variable of the exists is fixed by an equation of its body whose
    /// other side names no variable of the exists.</summary>
    bool SolvableExists(Node q, CScope sc)
    {
        if (q.Decls.Any(d => d is not VarDecl)) return false;
        var bound = q.Decls.Cast<VarDecl>().Select(d => d.Name).ToHashSet();
        var inner = sc.Copy();
        foreach (var d in q.Decls.Cast<VarDecl>()) inner.Types[d.Name] = d.Type;
        var conj = Flatten(new[] { q[0], q[1] }.Where(x => x != null).Select(x => x!).ToList());
        foreach (var v in bound)
        {
            bool ok = false;
            foreach (var c in conj)
            {
                if (c.Kind != "rel" || c.S != "=") continue;
                foreach (var (side, other) in new[] { (c[0]!, c[1]!), (c[1]!, c[0]!) })
                {
                    var fs = Ast.FreeNames(side).Where(bound.Contains).ToHashSet();
                    if (fs.Count == 1 && fs.Contains(v) && !Ast.FreeNames(other).Overlaps(bound) && CountName(side, v) <= 2
                        && (IsName(side, v) || Invert(side, other, v, inner) != null))
                        ok = true;
                }
            }
            if (!ok) return false;
        }
        return true;
    }

    static bool IsName(Node n, string z) => n.Kind == "name" && n.S == z;

    /// <summary>How often the name z occurs in node.</summary>
    static int CountName(Node? node, string z)
    {
        if (node == null) return 0;
        if (IsName(node, z)) return 1;
        return node.Kids.Sum(k => CountName(k, z)) + node.Decls.OfType<VarDecl>().Sum(d => CountName(d.Type, z));
    }

    /// <summary>(x, e, exact) when goal g has at most one solution for its one unknown x, and
    /// e computes it: x = e inverted through +, -, unary minus, succ, * by a nonzero literal
    /// and x * x for a non-negative x, or x in {e}. Unless exact (whole division and square
    /// roots are not), the goal must still be tested.</summary>
    (string, Node, bool)? Solved(Node g, CScope sc)
    {
        if (g.Kind == "rel" && g.S == "in" && g[0]!.Kind == "name" && g[1]!.Kind == "setlit" && g[1]!.Kids.Length == 1
            && Unknowns(g[0]!, sc).SetEquals([g[0]!.S!]) && Known(g[1]!, sc))
            return (g[0]!.S!, g[1]![0]!, true);
        if (g.Kind != "rel" || g.S != "=") return null;
        foreach (var (side, other) in new[] { (g[0]!, g[1]!), (g[1]!, g[0]!) })
        {
            if (side.Kind == "name" || !Known(other, sc) || Contains(other, "promote", "dist")) continue;
            var xs = Unknowns(side, sc);
            if (xs.Count != 1) continue;
            var x = xs.First();
            if (CountName(side, x) > 2) continue;
            if (Invert(side, other, x, sc) is var (e, exact)) return (x, e, exact);
        }
        return null;
    }

    bool NonNegVar(string x, CScope sc) =>
        NonNeg(Node.Name(x), sc) ||
        (sc.Types.TryGetValue(x, out var t) && t.Kind == "bin" && t.S == ".." && t[0]!.Kind == "num" && t[0]!.Num >= 0);

    /// <summary>(e, exact): side = target solved for x, or null.</summary>
    (Node, bool)? Invert(Node side, Node target, string x, CScope sc)
    {
        bool exact = true;
        while (!IsName(side, x))
        {
            if (side.Kind == "neg") (side, target) = (side[0]!, Node.Neg(target));
            else if (side.Kind == "apply" && IsName(side[0]!, "succ")) (side, target) = (side[1]!, Node.Bin("-", target, Node.Number(1)));
            else if (side.Kind == "bin" && side.S == "*" && IsName(side[0]!, x) && IsName(side[1]!, x))
            {
                if (!NonNegVar(x, sc)) return null;
                (side, target, exact) = (side[0]!, Node.Prefix("isqrt", target), false);
            }
            else if (side.Kind == "bin" && side.S is "+" or "-" or "*")
            {
                var (op, a, b) = (side.S, side[0]!, side[1]!);
                bool inA = CountName(a, x) > 0, inB = CountName(b, x) > 0;
                if (inA && inB) return null;
                if (op == "+") (side, target) = inA ? (a, Node.Bin("-", target, b)) : (b, Node.Bin("-", target, a));
                else if (op == "-") (side, target) = inA ? (a, Node.Bin("+", target, b)) : (b, Node.Bin("-", a, target));
                else
                {
                    var k = inA ? b : a;
                    if (k.Kind != "num" || k.Num == 0) return null;
                    (side, target) = (inA ? a : b, Node.Bin("div", target, k));
                    exact = exact && Math.Abs(k.Num) == 1;
                }
            }
            else return null;
        }
        return (target, exact);
    }

    (string, Node)? Definition(Node g, CScope sc)
    {
        if (g.Kind != "rel" || g.S != "=") return null;
        foreach (var (side, other) in new[] { (g[0]!, g[1]!), (g[1]!, g[0]!) })
            if (side.Kind == "name" && !sc.B.ContainsKey(side.S!) && !IsGlobal(side.S!)
                && Known(other, sc) && !Contains(other, "promote", "dist"))
                return (side.S!, other);
        return null;
    }

    string Local(string z) => z.EndsWith('!') ? Fresh(z[..^1] + "_out") : Fresh(z);

    string VarType(string z, CScope sc) => sc.Types.TryGetValue(z, out var t) ? CType(KindOfType(t)) : "object";

    void Assign(string v, Node e, CScope sc, List<string> output, string pad)
    {
        partial = false;
        var ex = E(e, sc);
        var ty = VarType(v, sc);
        string b = v.TrimEnd('\'');
        if (sc.After.Contains(v) && ex.Code == $"this.{Field(b)}")
            sc.B[v] = ex;  // unchanged: no assignment needed
        else if (Regex.IsMatch(ex.Code, @"^@?[A-Za-z_]\w*(\.\w+)?$") && !v.EndsWith('!') && ex.Ty == ty)
            sc.B[v] = ex;
        else if (sc.Memo.TryGetValue(ty + " " + Strip(As(ex, ty)), out var known))
            sc.B[v] = known;  // the same value was worked out already
        else
        {
            var py = Local(v);
            var code = Strip(As(ex, ty));
            output.Add(Wrap($"{pad}{ty} {py} = {code};"));
            sc.B[v] = new(py, ty);
            if (!Regex.IsMatch(code, @"^(-?\d+L?|""[^""]*""|true|false|ZSet\.Empty|ZSeq\.Empty)$"))
                sc.Memo[ty + " " + code] = sc.B[v];
        }
        if (NonNeg(e, sc)) sc.NonNeg.Add(v);
    }

    void Default(string z, CScope sc, List<string> output, string pad)
    {
        string b = z[..^1];
        if (sc.Mode == "op")
        {
            sc.B[z] = new($"this.{Field(b)}", VarType(z, sc));
            return;
        }
        var t = ResolveType(sc.Types.GetValueOrDefault(z) ?? Node.Name("?"));
        string? val = null;
        if (t.Kind == "name")
        {
            if (IntTypes.ContainsKey(t.S!)) val = t.S == "N1" ? "1L" : "0L";
            else if (t.S == boolType) val = "false";
            else if (spec.FreeTypes.TryGetValue(t.S!, out var cs)) val = Q(cs[0]);
        }
        else if (t.Kind == "arrow" || (t.Kind == "prefix" && t.S is "P" or "F")) val = "ZSet.Empty";
        else if (t.Kind == "prefix" && t.S is "seq" or "iseq") val = "ZSeq.Empty";
        if (val == null)
            throw new UntranslatableException($"nothing gives {z} a value, and its type {Unparse.Text(t)} has no obvious starting value");
        notes.Add($"{where}: {z} is not constrained; it starts as {val}");
        var py = Local(z);
        var ty = VarType(z, sc);
        output.Add($"{pad}{ty} {py} = {val};  // not constrained by the spec");
        sc.B[z] = new(py, ty);
        if (val is "0L" or "1L") sc.NonNeg.Add(z);
    }

    // -- Object-Z: other objects -----------------------------------------------------------------

    (string Name, ZClass Cls) Target(Node obj, CScope? sc, string what)
    {
        var cls = sc?.Cls ?? throw new UntranslatableException($"{Unparse.Text(obj)}.{what} outside a class");
        var ctx = new Dictionary<string, Node>(sc.Types);
        var cname = spec.ClassOf(cls, obj, ctx) ?? throw new UntranslatableException($"can't tell the class of {Unparse.Text(obj)}");
        return (cname, spec.Classes[cname]);
    }

    bool PromoteReady(Node g, CScope sc)
    {
        var obj = g[0]!;
        if (g.S == "INIT")
            return obj.Kind == "name" && !sc.B.ContainsKey(obj.S!) && !IsGlobal(obj.S!);
        if (!Known(obj, sc)) return false;
        ZClass target;
        try { target = Target(obj, sc, g.S!).Cls; }
        catch (UntranslatableException) { return false; }
        return target.OpSchemas.TryGetValue(g.S!, out var sch) && sch.Inputs.All(i => sc.B.ContainsKey(i.Name));
    }

    void Promote(Node g, CScope sc, List<string> output, string pad)
    {
        var obj = g[0]!;
        var (cname, target) = Target(obj, sc, g.S!);
        if (g.S == "INIT")
        {
            if (target.Init!.Inputs.Count > 0)
                throw new UntranslatableException($"{Unparse.Text(obj)}.INIT: creating an object whose INIT has inputs");
            var py = Local(obj.S!);
            output.Add($"{pad}object {py} = new {cname}();");
            sc.B[obj.S!] = new(py, "object");
            return;
        }
        CallPlan(E(obj, sc).Code, cname, target, g.S!, sc, output, pad, null);
    }

    void CallPlan(string objCode, string cname, ZClass target, string opName, CScope sc, List<string> output, string pad, string? loopEff)
    {
        var sch = target.OpSchemas[opName];
        var args = string.Join(", ", sch.Inputs.Select(i => As(sc.B[i.Name], CType(KindOfType(i.Type)))));
        int n = ++counter;
        var plan = $"plan{n}";
        localNames.Add(plan);
        var o = $"(({cname}){P(objCode)})";
        output.Add($"{pad}var {plan} = {o}.Plan{Spec.Pascal(opName)}({args});");
        if (loopEff != null)
            output.Add($"{pad}{loopEff} = Zrt.Effects({loopEff}, {plan}, {o});");
        else
        {
            var eff = Fresh("effects");
            output.Add($"{pad}var {eff} = Zrt.Effects({sc.Eff}, {plan}, {o});");
            sc.Eff = eff;
        }
        foreach (var (name, t) in sch.Outputs)
        {
            var ty = CType(KindOfType(t));
            var value = new Ex($"{plan}.Outputs[{Q(name)}]!", "object");
            if (sc.B.TryGetValue(name, out var have))
                output.Add($"{pad}if (!Zrt.Eq({plan}.Outputs[{Q(name)}]!, {have.Code})) throw new ZNoCase({Q(name + " differs")});");
            else
            {
                var py = Local(name);
                output.Add($"{pad}{ty} {py} = {As(value, ty)};");
                sc.B[name] = new(py, ty);
            }
        }
    }

    static HashSet<string> DistNames(Node g)
    {
        var bound = g.Decls.OfType<VarDecl>().Select(d => d.Name).ToHashSet();
        var names = g.Decls.OfType<VarDecl>().SelectMany(d => Ast.FreeNames(d.Type)).ToHashSet();
        names.UnionWith(Ast.FreeNames(g[0]).Where(z => !bound.Contains(z)));
        return names;
    }

    (string Py, CScope Inner, List<Node> Body, Node Type) DistBody(Node g, CScope sc)
    {
        var decls = g.Decls.OfType<VarDecl>().ToList();
        if (decls.Count != 1) throw new UntranslatableException($"{Unparse.Text(g)}: one variable only");
        var inner = sc.Copy();
        var py = Fresh(decls[0].Name);
        inner.B[decls[0].Name] = new(py, "object");
        inner.Types[decls[0].Name] = decls[0].Type;
        return (py, inner, Flatten([g[0]!]), decls[0].Type);
    }

    void DistAnd(Node g, CScope sc, List<string> output, string pad)
    {
        var (py, inner, body, t) = DistBody(g, sc);
        var eff = Fresh("effects");
        output.Add($"{pad}var {eff} = {(sc.Eff == "[]" ? "Zrt.NoEffects" : sc.Eff)};");
        output.Add($"{pad}foreach (object {py} in {Domain(t, sc).Code})");
        output.Add($"{pad}{{");
        Straight(body, inner, output, pad + "    ", eff);
        output.Add($"{pad}}}");
        sc.Eff = eff;
    }

    void DistChoice(Node g, List<Node> rest, CScope sc, List<string> output, int ind, Finish finish)
    {
        var pad = Pad(ind);
        var (py, inner, body, t) = DistBody(g, sc);
        output.Add($"{pad}foreach (object {py} in {Domain(t, sc).Code})");
        output.Add($"{pad}{{");
        output.Add($"{pad}    try");
        output.Add($"{pad}    {{");
        var eff = Fresh("effects");
        output.Add($"{pad}        var {eff} = {(inner.Eff == "[]" ? "Zrt.NoEffects" : inner.Eff)};");
        Straight(body, inner, output, pad + "        ", eff);
        inner.Eff = eff;
        inner.B.Remove(((VarDecl)g.Decls[0]).Name);
        Solve(rest, inner, output, ind + 2, finish);
        output.Add($"{pad}    }}");
        output.Add($"{pad}    catch (ZNoCase) {{ }}");
        output.Add($"{pad}}}");
        output.Add($"{pad}throw new ZNoCase(\"no object can do it\");");
    }

    /// <summary>Code for the body of 'and a : S @ ...': tests and a.Op only.</summary>
    void Straight(List<Node> body, CScope sc, List<string> output, string pad, string eff)
    {
        foreach (var g in body)
        {
            if (g.Kind == "promote" && g.S != "INIT")
            {
                if (!PromoteReady(g, sc)) throw new UntranslatableException($"{Unparse.Text(g)}: inputs not known");
                var (cname, target) = Target(g[0]!, sc, g.S!);
                if (target.OpSchemas[g.S!].Outputs.Count > 0)
                    throw new UntranslatableException($"{Unparse.Text(g)}: outputs of an operation applied to every object");
                CallPlan(E(g[0]!, sc).Code, cname, target, g.S!, sc, output, pad, eff);
            }
            else if (Known(g, sc))
                output.Add($"{pad}if (!{P(Strip(Pe(g, sc)))}) throw new ZNoCase({Q(Short(Unparse.Text(g)))});");
            else
                throw new UntranslatableException($"{Unparse.Text(g)} inside an operation applied to every object");
        }
    }

    // -- the file --------------------------------------------------------------------------------

    sealed record Target_(ZClass? Cls, Schema State, Schema? Init, List<Schema> Ops, List<string> Parents);

    public CompileResult Compile()
    {
        if (spec.State == null) throw new UntranslatableException("no state schema found (no operation uses Delta or Xi)");
        var targets = new List<Target_>();
        if (oz)
            foreach (var cls in spec.Classes.Values)
                targets.Add(new(cls, cls.State!, cls.Init, cls.OpSchemas.Values.ToList(), cls.Parents));
        else
            targets.Add(new(null, spec.State, spec.Init, spec.Operations, []));
        foreach (var t in targets)
        {
            memberNames.UnionWith(t.Ops.Select(o => Spec.Pascal(o.Name)));
            memberNames.UnionWith(t.Ops.Select(o => "Plan" + Spec.Pascal(o.Name)));
            memberNames.Add(t.State.Name);
        }
        memberNames.UnionWith(["AbstractState", "IsInit", "PlanInit", "ApplyChanges"]);
        var consts = Constants();
        var defs = Defines();
        var classes = targets.Select(CompileClass).ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"// Implementation of {source}, written by the URM compiler (zspec2cs generate --backend compile).");
        sb.AppendLine("//");
        sb.AppendLine("// Each operation Op is PlanOp(), which works out the change without making it, and");
        sb.AppendLine("// Op(), which makes it. The code is translated from the schemas, so regenerate it");
        sb.AppendLine("// rather than editing it.");
        if (gaps.Count > 0)
        {
            sb.AppendLine("//");
            sb.AppendLine("// Not translated (stubs throw NotImplementedException):");
            foreach (var g in gaps) sb.AppendLine($"//   {g.Where}: {g.Reason}");
        }
        sb.AppendLine();
        sb.AppendLine("public class PreconditionException(string message) : Exception(message);");
        if (consts.Length > 0) sb.Append("\n" + consts);
        if (defs.Length > 0) sb.Append("\n" + defs);
        foreach (var c in classes) sb.Append("\n" + c);
        sb.Append("\n" + Runtime);
        return new CompileResult { Code = sb.ToString(), Gaps = gaps, Notes = notes, Translated = translated };
    }

    string Constants()
    {
        if (spec.Constants.Count == 0) return "";
        var values = ChooseConstants(spec);
        if (values == null)
        {
            gaps.Add(new Gap("Constants", "no values found that satisfy the axiomatic definitions",
                             spec.AxDefs.Select(a => Unparse.Text(a.Pred)).ToList()));
            values = [];
        }
        var sb = new StringBuilder("public static class Constants\n{\n");
        foreach (var (n, _) in spec.Constants)
        {
            if (!values.TryGetValue(n, out var v)) continue;
            var (lit, ty) = v switch
            {
                long l => ($"{l}L", "long"),
                bool b => (b ? "true" : "false", "bool"),
                string s => (Q(s), "object"),
                _ => ((string?)null, ""),
            };
            if (lit == null)
            {
                gaps.Add(new Gap("Constants", $"{n} = {Z.Show(v)}: only numbers, booleans and constants can be written", []));
                continue;
            }
            sb.AppendLine(ty == "object" ? $"    public static readonly object {n} = {lit};" : $"    public const {ty} {n} = {lit};");
            globals[n] = new($"Constants.{n}", ty);
        }
        sb.AppendLine("}");
        notes.Add("constants: " + string.Join(", ", values.Select(kv => $"{kv.Key} = {Z.Show(kv.Value)}"))
                  + " (chosen to satisfy the axiomatic definitions)");
        return sb.ToString();
    }

    string Defines()
    {
        var lines = new List<string>();
        foreach (var (n, e) in spec.Defines)
        {
            if (KindOfType(e) is "set" or "seq" or "tuple" && e.Kind is "prefix" or "arrow" or "cross") continue;  // a type
            Ex code;
            try
            {
                localNames = [];
                partial = false;
                code = E(e, null);
            }
            catch (UntranslatableException err)
            {
                lines.Add($"    // {n} == {Short(Unparse.Text(e), 70)}: not translated ({err.Message})");
                continue;
            }
            var name = Ident(n);
            globals[n] = new($"Defs.{name}", code.Ty);
            lines.Add($"    // {n} == {Short(Unparse.Text(e), 70)}");
            lines.Add(Wrap($"    internal static readonly {code.Ty} {name} = {Strip(code.Code)};"));
        }
        if (lines.Count == 0) return "";
        return "static class Defs\n{\n" + string.Join("\n", lines) + "\n}\n";
    }

    string CompileClass(Target_ t)
    {
        var (cls, state, init, ops, parents) = (t.Cls, t.State, t.Init, t.Ops, t.Parents);
        string name = state.Name;
        var parent = parents.Count > 0 ? parents[0] : null;
        if (parents.Count > 1) notes.Add($"{name}: C# has one base class; it inherits {parent} only");
        var parentCls = parent != null ? spec.Classes[parent] : null;
        var inherited = parentCls?.State!.VarNames.ToHashSet() ?? [];
        var parentOps = parentCls?.OpSchemas.Keys.ToHashSet() ?? [];
        string virt(string op) => parentOps.Contains(op) ? "override" : "virtual";
        string ov = parentCls != null ? "override" : "virtual";
        var inv = Flatten([state.Pred]).ToHashSet();

        var sb = new StringBuilder();
        sb.AppendLine($"/// <summary>{(cls != null ? $"Object-Z class {name}" : $"State schema {name}")}.</summary>");
        sb.AppendLine($"public class {name} : {parent ?? "ZObject"}");
        sb.AppendLine("{");
        foreach (var (n, ty) in state.Decls.Where(d => !inherited.Contains(d.Name)))
        {
            var ct = CType(KindOfType(ty));
            sb.AppendLine($"    internal {ct} {Field(n)}{(ct == "object" ? " = null!" : "")};  // {n} : {Unparse.Text(ty)}");
        }
        if (state.Decls.Any(d => !inherited.Contains(d.Name))) sb.AppendLine();
        // constructors
        var initIn = init?.Inputs ?? [];
        var ps = string.Join(", ", initIn.Select(i => $"{CType(KindOfType(i.Type))} {Spec.Param(i.Name)}"));
        var args = string.Join(", ", initIn.Select(i => FromClr(Spec.Param(i.Name), i.Type)));
        sb.AppendLine($"    /// <summary>{init?.Name ?? "Initial state"}.</summary>");
        sb.AppendLine($"    public {name}({ps}){(parent != null ? " : base((ZNoInit)null!)" : "")}");
        sb.AppendLine("    {");
        sb.AppendLine("        ZPlan p;");
        sb.AppendLine($"        try {{ p = PlanInit({args}); }}");
        sb.AppendLine($"        catch (ZNoCase e) {{ throw new PreconditionException($\"{init?.Name ?? "Init"}: {{e.Message}}\"); }}");
        sb.AppendLine("        ApplyChanges(p.Changes);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine($"    protected {name}(ZNoInit _){(parent != null ? " : base(_)" : "")} {{ }}");
        sb.AppendLine();
        where = oz ? $"{name}.INIT" : init?.Name ?? "init";
        foreach (var l in PlanInit(cls, state, init, initIn, parentCls != null && parentCls.Init!.Inputs.Count == initIn.Count ? "override" : parentCls == null ? "virtual" : "new virtual"))
            sb.AppendLine(l);
        sb.AppendLine();
        // AbstractState and ApplyChanges
        var items = state.Decls.Select(d =>
        {
            var desc = Descriptor(d.Type);
            var v = $"this.{Field(d.Name)}";
            return $"[{Q(d.Name)}] = {(desc == "id" ? v : $"Zrt.ToClr({v}, {Q(desc)})")}";
        });
        sb.AppendLine($"    public {ov} Dictionary<string, object?> AbstractState() => new()");
        sb.AppendLine("    {");
        foreach (var it in items) sb.AppendLine($"        {it},");
        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine($"    internal override void ApplyChanges(Dictionary<string, object?> changes)");
        sb.AppendLine("    {");
        sb.AppendLine("        foreach (var (k, v) in changes)");
        sb.AppendLine("            switch (k)");
        sb.AppendLine("            {");
        foreach (var (n, ty) in state.Decls)
        {
            var ct = CType(KindOfType(ty));
            sb.AppendLine($"                case {Q(Field(n))}: this.{Field(n)} = ({ct})v!; break;");
        }
        sb.AppendLine("            }");
        sb.AppendLine("    }");
        if (cls != null)
        {
            sb.AppendLine();
            foreach (var l in IsInit(cls, state, ov)) sb.AppendLine(l);
        }
        foreach (var op in ops)
        {
            sb.AppendLine();
            where = oz ? $"{name}.{op.Name}" : op.Name;
            bool visible = cls == null || cls.IsVisible(op.Name);
            foreach (var l in CompileOp(cls, state, op, inv, visible, virt(op.Name))) sb.AppendLine(l);
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    string FromClr(string param, Node t) => Descriptor(t) == "id" || CType(KindOfType(t)) != "object" ? param : $"Zrt.FromClr({param})";

    List<string> PlanInit(ZClass? cls, Schema state, Schema? init, List<(string Name, Node Type)> initIn, string mod)
    {
        localNames = initIn.Select(i => Spec.Param(i.Name).TrimStart('@')).ToHashSet();
        var ps = string.Join(", ", initIn.Select(i => $"{CType(KindOfType(i.Type))} {Spec.Param(i.Name)}"));
        mod = mod == "new virtual" ? "virtual" : mod;
        var head = new List<string> { $"    internal {mod} ZPlan PlanInit({ps})", "    {" };
        if (init == null)
        {
            gaps.Add(new Gap(where, "the spec has no initial-state schema", []));
            return [.. head, "        throw new NotImplementedException(\"no Init schema in the spec\");", "    }"];
        }
        var after = state.VarNames.Select(n => n + "'").ToHashSet();
        var sc = new CScope { Cls = cls, Types = init.Decls.ToDictionary(d => d.Name, d => d.Type), After = after, Mode = "init" };
        foreach (var (n, t) in initIn) sc.B[n] = new(Spec.Param(n), CType(KindOfType(t)));
        var goals = init.Decls.Where(d => after.Contains(d.Name)).Select(d => Node.TypeGoal(d.Name, d.Type))
            .Concat(Flatten([init.Pred])).ToList();
        var body = new List<string>();
        void Fin(CScope s2, List<string> output, int ind)
        {
            var pad = Pad(ind);
            foreach (var n in state.VarNames)
                if (!s2.B.ContainsKey(n + "'")) Default(n + "'", s2, output, pad);
            var ch = string.Join(", ", state.VarNames.Select(n => $"[{Q(Field(n))}] = {s2.B[n + "'"].Code}"));
            output.Add($"{pad}return new ZPlan(new() {{ {ch} }}, new(), Zrt.NoEffects);");
        }
        try { Solve(goals, sc, body, 2, Fin); }
        catch (UntranslatableException e)
        {
            gaps.Add(new Gap(where, e.Message, e.Conjuncts));
            return [.. head, $"        // {init.Name}: NOT TRANSLATED", $"        throw new NotImplementedException({Q(Short(e.Message))});", "    }"];
        }
        return [.. head, .. body, "    }"];
    }

    List<string> IsInit(ZClass cls, Schema state, string ov)
    {
        localNames = [];
        var sc = new CScope { Cls = cls, Types = cls.Init!.Decls.ToDictionary(d => d.Name, d => d.Type) };
        foreach (var (n, t) in state.Decls)
        {
            var e = new Ex($"this.{Field(n)}", CType(KindOfType(t)));
            sc.B[n + "'"] = e;
            sc.B[n] = e;
            sc.Types[n] = t;
        }
        string body;
        try { body = $"        return {Strip(Pe(cls.Init.Pred, sc))};"; }
        catch (UntranslatableException e) { body = $"        throw new NotImplementedException({Q(Short(e.Message))});"; }
        return [$"    /// <summary>Whether the state satisfies {cls.Name}'s INIT.</summary>",
                $"    internal {ov} bool IsInit()", "    {", body, "    }"];
    }

    List<string> CompileOp(ZClass? cls, Schema state, Schema op, HashSet<Node> inv, bool visible, string mod)
    {
        localNames = op.Inputs.Select(i => Spec.Param(i.Name).TrimStart('@')).ToHashSet();
        string meth = Spec.Pascal(op.Name);
        var ins = op.Inputs;
        var outs = op.Outputs;
        var ps = string.Join(", ", ins.Select(i => $"{CType(KindOfType(i.Type))} {Spec.Param(i.Name)}"));
        var lines = new List<string>();
        if (visible)
        {
            var args = string.Join(", ", ins.Select(i => FromClr(Spec.Param(i.Name), i.Type)));
            lines.Add($"    /// <summary>{op.Name}.</summary>");
            lines.Add($"    public {mod} {(outs.Count > 0 ? "Dictionary<string, object?>" : "void")} {meth}({ps})");
            lines.Add("    {");
            lines.Add("        ZPlan p;");
            lines.Add($"        try {{ p = Plan{meth}({args}); }}");
            lines.Add($"        catch (ZNoCase e) {{ throw new PreconditionException($\"{op.Name}: {{e.Message}}\"); }}");
            lines.Add("        Zrt.Commit(this, p);");
            if (outs.Count > 0)
            {
                var items = outs.Select(o =>
                {
                    var desc = Descriptor(o.Type);
                    return $"({Q(Spec.StripDecoration(o.Name))}, Zrt.ToClr(p.Outputs[{Q(o.Name)}], {Q(desc)}))";
                });
                lines.Add($"        return Zrt.Result({string.Join(", ", items)});");
            }
            lines.Add("    }");
            lines.Add("");
        }
        lines.Add($"    internal {mod} ZPlan Plan{meth}({ps})");
        lines.Add("    {");
        var after = state.VarNames.Select(n => n + "'").ToHashSet();
        var sc = new CScope { Cls = cls, Types = op.Decls.ToDictionary(d => d.Name, d => d.Type), After = after };
        foreach (var (n, t) in state.Decls) sc.B[n] = new($"this.{Field(n)}", CType(KindOfType(t)));
        foreach (var (n, t) in ins) sc.B[n] = new(Spec.Param(n), CType(KindOfType(t)));
        foreach (var g in inv)  // the invariant holds before every operation
        {
            try { if (Known(g, sc)) sc.Tested.Add(Strip(Pe(g, sc))); }
            catch (UntranslatableException) { }
        }
        var goals = Flatten([op.Pred]).Where(g => !inv.Contains(g)).ToList();
        goals.AddRange(op.Decls.Where(d => (after.Contains(d.Name) || d.Name.EndsWith('!')) && d.Type.Kind == "name" && d.Type.S is "N" or "N1")
            .Select(d => Node.TypeGoal(d.Name, d.Type)));
        var body = new List<string>();
        void Fin(CScope s2, List<string> output, int ind)
        {
            var pad = Pad(ind);
            var ch = new List<string>();
            foreach (var n in state.VarNames)
            {
                var self = $"this.{Field(n)}";
                if (s2.B.TryGetValue(n + "'", out var v) && v.Code != self) ch.Add($"[{Q(Field(n))}] = {v.Code}");
            }
            var os = string.Join(", ", outs.Select(o => $"[{Q(o.Name)}] = {(s2.B.TryGetValue(o.Name, out var v) ? v.Code : "null")}"));
            var eff = s2.Eff == "[]" ? "Zrt.NoEffects" : s2.Eff;
            output.Add(Wrap($"{pad}return new ZPlan(new() {{ {string.Join(", ", ch)} }}, new() {{ {os} }}, {eff});"));
        }
        try { Solve(goals, sc, body, 2, Fin); }
        catch (UntranslatableException e)
        {
            gaps.Add(new Gap(where, e.Message, e.Conjuncts));
            return [.. lines,
                $"        // {op.Name}: NOT TRANSLATED ({Short(e.Message, 60)}).",
                "        // Return a ZPlan: Changes maps field names to new values, Outputs maps output",
                "        // names (with !) to values, Effects lists (object, changes) for operations",
                "        // applied to other objects. Throw ZNoCase when no case of the schema applies.",
                $"        // Untranslated: {Short(string.Join("; ", e.Conjuncts), 200)}",
                $"        throw new NotImplementedException({Q(op.Name + " was not translated")});",
                "    }"];
        }
        translated.Add(where);
        return [.. lines, .. body, "    }"];
    }

    // -- layout ----------------------------------------------------------------------------------

    const int Width = 100;

    static bool Balanced(string code)
    {
        if (code.Length < 2) return false;
        int depth = 0;
        bool inStr = false;
        for (int i = 0; i < code.Length; i++)
        {
            char ch = code[i];
            if (inStr) { if (ch == '\\') i++; else if (ch == '"') inStr = false; continue; }
            if (ch == '"') { inStr = true; continue; }
            if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}')
            {
                depth--;
                if (depth == 0 && i != code.Length - 1) return false;
            }
            else if (depth == 0 && i > 0 && !char.IsLetterOrDigit(ch) && ch is not '_' and not '.' and not '@') return false;
        }
        return depth == 0;
    }

    /// <summary>Drop one pair of outer parentheses around the whole expression.</summary>
    static string Strip(string code)
    {
        if (code.StartsWith('(') && code.EndsWith(')') && Balanced(code))
        {
            int depth = 0;
            bool inStr = false;
            var inner = code[1..^1];
            for (int i = 0; i < inner.Length; i++)
            {
                char ch = inner[i];
                if (inStr) { if (ch == '\\') i++; else if (ch == '"') inStr = false; continue; }
                if (ch == '"') { inStr = true; continue; }
                if (ch is '(' or '[' or '{') depth++;
                else if (ch is ')' or ']' or '}') { depth--; if (depth < 0) return code; }
            }
            // a cast such as (long)x must keep its parentheses
            if (Regex.IsMatch(code, @"^\((long|bool|object|\w+)\)\w")) return code;
            return inner;
        }
        return code;
    }

    static List<string> TopSplit(string s, string sep)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        bool inStr = false;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (inStr) { if (ch == '\\') i++; else if (ch == '"') inStr = false; continue; }
            if (ch == '"') { inStr = true; continue; }
            if (ch is '(' or '[' or '{') depth++;
            else if (ch is ')' or ']' or '}') depth--;
            else if (depth == 0 && string.CompareOrdinal(s, i, sep, 0, sep.Length) == 0)
            {
                parts.Add(s[start..i]);
                start = i + sep.Length;
                i += sep.Length - 1;
            }
        }
        parts.Add(s[start..]);
        return parts;
    }

    static string WrapExpr(string code, int col)
    {
        if (code.Length + col <= Width) return code;
        var m = Regex.Match(code, @"^([\w.]*)([(\[{])");
        if (!m.Success || !code.EndsWith(m.Groups[2].Value switch { "(" => ")", "[" => "]", _ => "}" }))
            return code;
        string head = m.Groups[1].Value, open = m.Groups[2].Value;
        int start = head.Length + 1;
        // the bracket must close at the end
        if (!Balanced(code.Substring(head.Length))) return code;
        var inner = code[start..^1];
        char close = code[^1];
        int c = col + head.Length + 1;
        var pad = new string(' ', c);
        var parts = TopSplit(inner, ",").Select(x => x.Trim()).ToList();
        if (parts.Count > 1)
            return head + open + string.Join(",\n" + pad, parts.Select(x => WrapExpr(x, c))) + close;
        var one = parts[0];
        var q = TopSplit(one, " ? ");
        if (q.Count == 2)
        {
            var ce = TopSplit(q[1], " : ");
            if (ce.Count == 2)
                return $"{head}{open}{WrapExpr(q[0].Trim(), c)}\n{pad}? {WrapExpr(ce[0].Trim(), c + 2)}\n{pad}: {WrapExpr(ce[1].Trim(), c + 2)}{close}";
        }
        foreach (var kw in new[] { " from ", " where ", " select ", " && ", " || " })
        {
            var bits = TopSplit(one, kw);
            if (bits.Count > 1)
            {
                var o = WrapExpr(bits[0].Trim(), c);
                foreach (var b in bits.Skip(1)) o += "\n" + pad + kw.Trim() + " " + WrapExpr(b.Trim(), c + kw.Trim().Length + 1);
                return head + open + o + close;
            }
        }
        return head + open + WrapExpr(one, c) + close;
    }

    /// <summary>A declaration or return line, wrapped when it is long.</summary>
    static string Wrap(string line)
    {
        if (line.Length <= Width) return line;
        var m = Regex.Match(line, @"^(\s*(?:[\w.<>?,\s]+ = |return ))(.*);$");
        if (!m.Success) return line;
        string lead = m.Groups[1].Value, code = m.Groups[2].Value;
        if (!Balanced(code) && !Regex.IsMatch(code, @"^[\w.]+\(")) code = $"({code})";
        return lead + WrapExpr(code, lead.Length) + ";";
    }

    // -- constants ---------------------------------------------------------------------------------

    /// <summary>Values for the axiomatic constants that satisfy their predicates, found by
    /// search: numbers near those written in the predicate and 0 .. 10, largest first.</summary>
    public static Dictionary<string, object>? ChooseConstants(Spec spec)
    {
        var universe = spec.Given.ToDictionary(g => g, g => Enumerable.Range(1, 4).Select(i => (object)$"{g}_{i}").ToList());
        var values = new Dictionary<string, object>();
        foreach (var (decls, pred) in spec.AxDefs)
        {
            var nums = new HashSet<long>(Enumerable.Range(0, 11).Select(i => (long)i));
            void Walk(Node? x)
            {
                if (x == null) return;
                if (x.Kind == "num") { nums.Add(x.Num - 1); nums.Add(x.Num); nums.Add(x.Num + 1); }
                foreach (var k in x.Kids) Walk(k);
            }
            Walk(pred);
            var cands = new List<List<object>>();
            var env = new Env(spec, values, universe) { Defs = [] };
            foreach (var (_, t) in decls)
            {
                object ty;
                try { ty = Evaluator.Eval(t, env); }
                catch (Exception e) when (e is UndefinedException or UnevaluableException) { return null; }
                if (ty is IntType it) cands.Add(nums.Where(v => it.Contains(v)).OrderByDescending(v => v).Cast<object>().ToList());
                else if (ty is ZType zt && zt.Finite) cands.Add(zt.Enumerate().OrderBy(Z.Show, StringComparer.Ordinal).ToList());
                else if (ty is ZSet s) cands.Add(s.Sorted());
                else return null;
            }
            Dictionary<string, object>? found = null;
            int tried = 0;
            foreach (var combo in Product(cands))
            {
                if (++tried > 20000) break;
                var b = new Dictionary<string, object>(values);
                for (int i = 0; i < decls.Count; i++) b[decls[i].Name] = combo[i];
                try
                {
                    if (Evaluator.Holds(pred, new Env(spec, b, universe) { Defs = [] }))
                    {
                        found = decls.Select((d, i) => (d.Name, combo[i])).ToDictionary(x => x.Name, x => x.Item2);
                        break;
                    }
                }
                catch (Exception e) when (e is UndefinedException or UnevaluableException) { }
            }
            if (found == null) return null;
            foreach (var (k, v) in found) values[k] = v;
        }
        return values;
    }

    static IEnumerable<object[]> Product(List<List<object>> lists)
    {
        if (lists.Count == 0) { yield return []; yield break; }
        foreach (var x in lists[0])
            foreach (var rest in Product(lists.Skip(1).ToList()))
                yield return [x, .. rest];
    }

    // -- the runtime every generated file carries ----------------------------------------------

    const string Runtime = """
        // -- runtime: values and helpers used by the code above ---------------------------------

        /// <summary>The case being tried does not apply.</summary>
        sealed class ZNoCase(string message) : Exception(message);

        /// <summary>Marks the constructor that skips INIT (used by subclasses).</summary>
        public sealed class ZNoInit { }

        /// <summary>A planned change: this object's new field values, the outputs (by Z name)
        /// and the changes planned for other objects.</summary>
        sealed record ZPlan(Dictionary<string, object?> Changes, Dictionary<string, object?> Outputs,
                            List<(ZObject Obj, Dictionary<string, object?> Changes)> Effects);

        /// <summary>The base of every class here: it can take a planned change.</summary>
        public abstract class ZObject
        {
            internal abstract void ApplyChanges(Dictionary<string, object?> changes);
        }

        /// <summary>A finite set (also relations and functions, as sets of pairs).</summary>
        sealed class ZSet : IEnumerable<object>, IEquatable<ZSet>
        {
            public static readonly ZSet Empty = new([]);
            readonly HashSet<object> items;
            public ZSet(IEnumerable<object> xs) { items = new HashSet<object>(xs); }
            public int Count => items.Count;
            public bool Has(object x) => items.Contains(x);
            public bool SubsetOf(ZSet o) => items.IsSubsetOf(o.items);
            public bool ProperSubsetOf(ZSet o) => items.IsProperSubsetOf(o.items);
            public IEnumerator<object> GetEnumerator() => items.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            public bool Equals(ZSet? o) => o != null && items.SetEquals(o.items);
            public override bool Equals(object? o) => o is ZSet s && Equals(s);
            public override int GetHashCode()
            {
                int h = 17;
                foreach (var x in items) h ^= x.GetHashCode();
                return h + items.Count;
            }
        }

        /// <summary>A sequence &lt;a, b, ...&gt;.</summary>
        sealed class ZSeq : IReadOnlyList<object>, IEquatable<ZSeq>
        {
            public static readonly ZSeq Empty = new([]);
            readonly object[] items;
            public ZSeq(IEnumerable<object> xs) { items = xs.ToArray(); }
            public int Count => items.Length;
            public object this[int i] => items[i];
            public IEnumerator<object> GetEnumerator() => ((IEnumerable<object>)items).GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            public bool Equals(ZSeq? o) => o != null && items.SequenceEqual(o.items);
            public override bool Equals(object? o) => o is ZSeq s && Equals(s);
            public override int GetHashCode()
            {
                var h = new HashCode();
                foreach (var x in items) h.Add(x);
                return h.ToHashCode();
            }
        }

        /// <summary>A tuple or maplet.</summary>
        sealed class ZTup : IEquatable<ZTup>
        {
            public readonly object[] Items;
            public ZTup(object[] items) { Items = items; }
            public object this[int i] => Items[i];
            public bool Equals(ZTup? o) => o != null && Items.SequenceEqual(o.Items);
            public override bool Equals(object? o) => o is ZTup t && Equals(t);
            public override int GetHashCode()
            {
                var h = new HashCode();
                foreach (var x in Items) h.Add(x);
                return h.ToHashCode();
            }
        }

        static class Zrt
        {
            public static readonly List<(ZObject Obj, Dictionary<string, object?> Changes)> NoEffects = [];

            public static ZSet Set(params object[] xs) => new(xs);
            public static ZSet SetOf(IEnumerable<object> xs) => new(xs);
            public static ZSeq Seq(params object[] xs) => new(xs);
            public static ZTup Tup(params object[] xs) => new(xs);

            static ZSet AsSet(object v) => v switch
            {
                ZSet s => s,
                ZSeq q => new(q.Select((x, i) => (object)new ZTup([(long)(i + 1), x]))),
                _ => throw new ZNoCase($"{v} is not a set"),
            };

            static ZSeq AsSeq(object v)
            {
                if (v is ZSeq q) return q;
                var s = AsSet(v);
                var pairs = s.Cast<ZTup>().OrderBy(p => (long)p[0]).ToList();
                for (int i = 0; i < pairs.Count; i++)
                    if ((long)pairs[i][0] != i + 1) throw new ZNoCase("not a sequence");
                return new(pairs.Select(p => p[1]));
            }

            public static IEnumerable<object> Elements(object v) => AsSet(v);

            /// <summary>Z equality: a sequence equals the set of pairs it stands for.</summary>
            public static bool Eq(object? a, object? b)
            {
                if (a is ZSeq != b is ZSeq && a is ZSeq or ZSet && b is ZSeq or ZSet) return AsSet(a!).Equals(AsSet(b!));
                return Equals(a, b);
            }

            public static bool Member(object v, object s) => AsSet(s).Has(v);
            public static bool SubsetEq(object a, object b) => AsSet(a).SubsetOf(AsSet(b));
            public static bool Subset(object a, object b) => AsSet(a).ProperSubsetOf(AsSet(b));
            public static ZSet Union(object a, object b) => new(AsSet(a).Concat(AsSet(b)));
            public static ZSet Inter(object a, object b) { var t = AsSet(b); return new(AsSet(a).Where(t.Has)); }
            public static ZSet Diff(object a, object b) { var t = AsSet(b); return new(AsSet(a).Where(x => !t.Has(x))); }
            public static IEnumerable<long> Range(long a, long b) { for (long i = a; i <= b; i++) yield return i; }
            public static ZSet RangeSet(long a, long b) => new(Range(a, b).Cast<object>());
            public static long Card(object v) => v is ZSeq q ? q.Count : AsSet(v).Count;
            public static ZSet Dom(object r) => v(r, 0);
            public static ZSet Ran(object r) => r is ZSeq q ? new(q) : v(r, 1);
            static ZSet v(object r, int i) => new(AsSet(r).Select(p => ((ZTup)p)[i]));

            static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZSet, Dictionary<object, List<object>>> index = new();

            /// <summary>Function application f(x); s(i) for a sequence.</summary>
            public static object Apply(object f, object x)
            {
                if (f is ZSeq q)
                {
                    if (x is long i && i >= 1 && i <= q.Count) return q[(int)i - 1];
                    throw new ZNoCase($"index {x} is out of range");
                }
                var idx = index.GetValue(AsSet(f), s =>
                {
                    var d = new Dictionary<object, List<object>>();
                    foreach (ZTup p in s)
                    {
                        if (!d.TryGetValue(p[0], out var l)) d[p[0]] = l = [];
                        l.Add(p[1]);
                    }
                    return d;
                });
                if (idx.TryGetValue(x, out var found) && found.Count == 1) return found[0];
                throw new ZNoCase($"{x} is not in the domain");
            }

            public static ZSeq Cat(params object[] parts) => new(parts.SelectMany(p => AsSeq(p)));
            public static object Head(object s) { var q = AsSeq(s); return q.Count > 0 ? q[0] : throw new ZNoCase("head of <>"); }
            public static object Last(object s) { var q = AsSeq(s); return q.Count > 0 ? q[^1] : throw new ZNoCase("last of <>"); }
            public static ZSeq Tail(object s) { var q = AsSeq(s); return q.Count > 0 ? new(q.Skip(1)) : throw new ZNoCase("tail of <>"); }
            public static ZSeq Front(object s) { var q = AsSeq(s); return q.Count > 0 ? new(q.Take(q.Count - 1)) : throw new ZNoCase("front of <>"); }
            public static ZSeq Rev(object s) => new(AsSeq(s).Reverse());
            public static object First(object t) => ((ZTup)t)[0];
            public static object Second(object t) => ((ZTup)t)[1];
            public static long Max(object s) { var x = AsSet(s); return x.Count > 0 ? x.Max(e => (long)e) : throw new ZNoCase("max of {}"); }
            public static long Min(object s) { var x = AsSet(s); return x.Count > 0 ? x.Min(e => (long)e) : throw new ZNoCase("min of {}"); }

            /// <summary>Division rounding down, as in Z.</summary>
            public static long Div(long a, long b)
            {
                if (b == 0) throw new ZNoCase("division by zero");
                long q = a / b;
                return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
            }

            public static long Mod(long a, long b) => a - b * Div(a, b);

            /// <summary>The whole square root of n, or -1 when n is negative (then no square is n).</summary>
            public static long Isqrt(long n)
            {
                if (n < 0) return -1;
                long r = (long)Math.Sqrt(n);
                while (r * r > n) r--;
                while ((r + 1) * (r + 1) <= n) r++;
                return r;
            }

            public static ZSet Override(object f, object g)
            {
                var gs = AsSet(g);
                var dom = gs.Select(p => ((ZTup)p)[0]).ToHashSet();
                return new(AsSet(f).Where(p => !dom.Contains(((ZTup)p)[0])).Concat(gs));
            }

            public static ZSet DRes(object s, object r) { var a = AsSet(s); return new(AsSet(r).Where(p => a.Has(((ZTup)p)[0]))); }
            public static ZSet NDRes(object s, object r) { var a = AsSet(s); return new(AsSet(r).Where(p => !a.Has(((ZTup)p)[0]))); }
            public static ZSet RRes(object r, object s) { var a = AsSet(s); return new(AsSet(r).Where(p => a.Has(((ZTup)p)[1]))); }
            public static ZSet NRRes(object r, object s) { var a = AsSet(s); return new(AsSet(r).Where(p => !a.Has(((ZTup)p)[1]))); }
            public static ZSet Image(object r, object s) { var a = AsSet(s); return new(AsSet(r).Where(p => a.Has(((ZTup)p)[0])).Select(p => ((ZTup)p)[1])); }
            public static ZSet Inverse(object r) => new(AsSet(r).Select(p => (object)new ZTup([((ZTup)p)[1], ((ZTup)p)[0]])));

            /// <summary>The elements of a set in a fixed order, so every run makes the same choices.</summary>
            public static List<object> Choices(object s) =>
                AsSet(s).OrderBy(x => x is long ? 0 : x is string ? 1 : 2).ThenBy(x => x is long l ? l : 0)
                    .ThenBy(x => x is string str ? str : "", StringComparer.Ordinal).ToList();

            /// <summary>A predicate whose expression is undefined (e.g. head &lt;&gt;) is false.</summary>
            public static bool Holds(Func<bool> test)
            {
                try { return test(); }
                catch (ZNoCase) { return false; }
            }

            public static List<(ZObject Obj, Dictionary<string, object?> Changes)> Effects(
                List<(ZObject Obj, Dictionary<string, object?> Changes)> before, ZPlan plan, ZObject obj) =>
                [.. before, .. plan.Effects, (obj, plan.Changes)];

            /// <summary>Make a planned change: other objects' changes first, then this object's.</summary>
            public static void Commit(ZObject self, ZPlan p)
            {
                foreach (var (o, ch) in p.Effects) o.ApplyChanges(ch);
                self.ApplyChanges(p.Changes);
            }

            /// <summary>The outputs to return; an output the case leaves unconstrained is left out.</summary>
            public static Dictionary<string, object?> Result(params (string Key, object? Value)[] items)
            {
                var d = new Dictionary<string, object?>();
                foreach (var (k, x) in items) if (x != null) d[k] = x;
                return d;
            }

            /// <summary>A value from the caller (List, HashSet, Dictionary, ...) in this file's representation.</summary>
            public static object FromClr(object? v)
            {
                switch (v)
                {
                    case null: throw new ArgumentNullException(nameof(v));
                    case string or bool or long or ZObject or ZSet or ZSeq or ZTup: return v;
                    case int or short or byte: return Convert.ToInt64(v);
                    case System.Runtime.CompilerServices.ITuple t:
                        return new ZTup(Enumerable.Range(0, t.Length).Select(i => FromClr(t[i])).ToArray());
                    case System.Collections.IDictionary d:
                    {
                        var pairs = new List<object>();
                        foreach (System.Collections.DictionaryEntry e in d) pairs.Add(new ZTup([FromClr(e.Key), FromClr(e.Value)]));
                        return new ZSet(pairs);
                    }
                    case System.Collections.IEnumerable en:
                    {
                        var items = en.Cast<object?>().Select(FromClr);
                        bool isSet = v.GetType().GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ISet<>));
                        return isSet ? new ZSet(items) : new ZSeq(items);
                    }
                }
                return v;
            }

            /// <summary>A value in the caller's representation, by its Z type (a descriptor such as
            /// "fun id seq id"): functions become dictionaries, sets HashSets, sequences Lists.</summary>
            public static object? ToClr(object? v, string desc)
            {
                if (v == null) return null;
                int pos = 0;
                return Conv(v, desc.Split(' '), ref pos);
            }

            static object Conv(object v, string[] d, ref int pos)
            {
                string k = d[pos++];
                if (k == "id") return v;
                if (k == "set")
                {
                    int start = pos;
                    var output = new HashSet<object>();
                    foreach (var x in AsSet(v)) { pos = start; output.Add(Conv(x, d, ref pos)); }
                    if (output.Count == 0) Skip(d, ref pos);
                    return output;
                }
                if (k == "seq")
                {
                    int start = pos;
                    var output = new List<object>();
                    foreach (var x in AsSeq(v)) { pos = start; output.Add(Conv(x, d, ref pos)); }
                    if (output.Count == 0) Skip(d, ref pos);
                    return output;
                }
                if (k == "fun")
                {
                    int start = pos;
                    var output = new Dictionary<object, object>();
                    foreach (ZTup p in AsSet(v))
                    {
                        pos = start;
                        var key = Conv(p[0], d, ref pos);
                        output[key] = Conv(p[1], d, ref pos);
                    }
                    if (output.Count == 0) { Skip(d, ref pos); Skip(d, ref pos); }
                    return output;
                }
                if (k.StartsWith("tup"))
                {
                    int n = int.Parse(k[3..]);
                    var t = (ZTup)v;
                    var parts = new object[n];
                    for (int i = 0; i < n; i++) parts[i] = Conv(t[i], d, ref pos);
                    return n == 2 ? (parts[0], parts[1]) : n == 3 ? (parts[0], parts[1], parts[2]) : parts;
                }
                return v;
            }

            static void Skip(string[] d, ref int pos)
            {
                string k = d[pos++];
                if (k is "set" or "seq") Skip(d, ref pos);
                else if (k == "fun") { Skip(d, ref pos); Skip(d, ref pos); }
                else if (k.StartsWith("tup")) for (int i = int.Parse(k[3..]); i > 0; i--) Skip(d, ref pos);
            }
        }
        """;
}

