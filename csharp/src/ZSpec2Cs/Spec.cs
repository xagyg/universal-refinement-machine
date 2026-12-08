// Semantic model: resolves schema inclusion, Delta/Xi, decoration and schema calculus
// into normalized schemas, and works out the state, Init and operations.
using System.Text.RegularExpressions;

namespace ZSpec2Cs;

public sealed class Schema
{
    public string Name { get; set; } = "";
    public List<(string Name, Node Type)> Decls { get; set; } = [];
    public Node Pred { get; set; } = Node.True;
    public HashSet<string> States { get; set; } = [];          // state schemas named by Delta/Xi
    public HashSet<string> PrimedIncludes { get; set; } = [];  // schemas included as S'
    public HashSet<string> Components { get; set; } = [];      // schemas referenced
    public int Line { get; set; }

    public List<string> VarNames => Decls.Select(d => d.Name).ToList();
    public List<(string Name, Node Type)> Inputs => Decls.Where(d => d.Name.EndsWith('?')).ToList();
    public List<(string Name, Node Type)> Outputs => Decls.Where(d => d.Name.EndsWith('!')).ToList();
}

public sealed class Spec
{
    public string Text { get; init; } = "";
    public List<string> Given { get; } = [];
    public Dictionary<string, List<string>> FreeTypes { get; } = [];
    public Dictionary<string, Node> Defines { get; } = [];
    public List<(List<(string Name, Node Type)> Decls, Node Pred)> AxDefs { get; } = [];
    public Dictionary<string, Schema> Schemas { get; } = [];
    public Schema? State { get; set; }
    public Schema? Init { get; set; }
    public List<Schema> Operations { get; set; } = [];
    /// <summary>Informal '%% driver:' description of Main().</summary>
    public string? Driver { get; set; }

    public List<(string Name, Node Type)> Constants => AxDefs.SelectMany(a => a.Decls).ToList();

    public string? FreeConstant(string name) =>
        FreeTypes.FirstOrDefault(kv => kv.Value.Contains(name)).Key;

    /// <summary>Name of the boolean type: a declared free type whose constants are TRUE/FALSE
    /// (any case), or the built-in BOOL when the spec does not declare its own BOOL.</summary>
    public string? BoolType
    {
        get
        {
            foreach (var (ft, consts) in FreeTypes)
                if (consts.Select(c => c.ToLowerInvariant()).Order().SequenceEqual(["false", "true"]))
                    return ft;
            if (!FreeTypes.ContainsKey("BOOL") && !Given.Contains("BOOL") && !Defines.ContainsKey("BOOL"))
                return "BOOL";
            return null;
        }
    }

    public Dictionary<string, bool> BoolConstants(string boolType)
    {
        var consts = FreeTypes.GetValueOrDefault(boolType) ?? ["TRUE", "FALSE"];
        return consts.ToDictionary(c => c, c => c.ToLowerInvariant() == "true");
    }

    // -- loading -------------------------------------------------------------------------

    public static Spec Load(string text)
    {
        var paras = Document.Parse(text);
        var spec = new Spec { Text = text };
        spec.Driver = Document.ExtractAnnotations(text).Notes.GetValueOrDefault("driver") is { Length: > 0 } d ? d : null;
        foreach (var p in paras)
        {
            try { spec.Add(p); }
            catch (KeyNotFoundException)
            {
                throw new ZSyntaxException($"line {p.Line}: unknown schema");
            }
        }
        spec.Classify();
        return spec;
    }

    public static Spec LoadFile(string path) => Load(File.ReadAllText(path));

    void Add(Paragraph p)
    {
        switch (p.Kind)
        {
            case "given": Given.AddRange(p.Names); break;
            case "freetype": FreeTypes[p.Name!] = [.. p.Names]; break;
            case "define": Defines[p.Name!] = p.Define!; break;
            case "axdef":
            {
                var s = ResolveDecls(p.Decls, p.Line);
                AxDefs.Add((s.Decls, Parser.Conj([s.Pred, p.Pred])));
                break;
            }
            case "schema":
            {
                var s = ResolveDecls(p.Decls, p.Line);
                s.Name = p.Name!;
                if (p.Pred != null && !p.Pred.IsTrue) s.Pred = Parser.Conj([s.Pred, p.Pred]);
                var declared = s.VarNames.ToHashSet();
                var undeclared = Ast.FreeNames(p.Pred).Where(n => n.EndsWith('!') && !declared.Contains(n))
                    .Order(StringComparer.Ordinal).ToList();
                if (undeclared.Count > 0)
                {
                    string n = undeclared[0], bare = n[..^1];
                    throw new ZSyntaxException(
                        $"line {p.Line}: schema {p.Name} uses output {n} but does not declare it. " +
                        $"If you meant not-equals, write '{bare} /= ...': '{bare}!=' reads as " +
                        $"the output {n} followed by '='");
                }
                Schemas[p.Name!] = s;
                break;
            }
            case "schemaexpr":
            {
                var s = FromExpr(p.Expr!, p.Line);
                s.Name = p.Name!;
                s.Line = p.Line;
                Schemas[p.Name!] = s;
                break;
            }
        }
    }

    Schema Lookup(string name, int line) =>
        Schemas.TryGetValue(name, out var s) ? s : throw new ZSyntaxException($"line {line}: unknown schema '{name}'");

    Schema Include(string name, bool primed, int line)
    {
        var b = Lookup(name, line);
        if (!primed)
            return new Schema
            {
                Name = name, Decls = [.. b.Decls], Pred = b.Pred, States = [.. b.States],
                PrimedIncludes = [.. b.PrimedIncludes], Components = [name, .. b.Components],
            };
        var mapping = b.VarNames.ToDictionary(n => n, Prime);
        return new Schema
        {
            Name = name + "'",
            Decls = b.Decls.Select(d => (Prime(d.Name), Ast.Rename(d.Type, mapping))).ToList(),
            Pred = Ast.Rename(b.Pred, mapping),
            States = [.. b.States],
            PrimedIncludes = [name, .. b.PrimedIncludes],
            Components = [name, .. b.Components],
        };
    }

    Schema Ref(string mode, string name, bool primed, int line)
    {
        if (mode == "") return Include(name, primed, line);
        var plain = Include(name, false, line);
        var dashed = Include(name, true, line);
        var s = Merge([plain, dashed], "and");
        s.States.Add(name);
        s.PrimedIncludes.Remove(name);
        if (mode == "Xi")
        {
            var eqs = plain.VarNames.Select(n => Node.Rel("=", Node.Name(Prime(n)), Node.Name(n)));
            s.Pred = Parser.Conj(eqs.Prepend(s.Pred));
        }
        return s;
    }

    static Schema Merge(List<Schema> parts, string how)
    {
        var decls = new List<(string, Node)>();
        var seen = new HashSet<string>();
        foreach (var part in parts)
            foreach (var (n, t) in part.Decls)
                if (seen.Add(n)) decls.Add((n, t));
        Node pred;
        if (how == "and") pred = Parser.Conj(parts.Select(p => p.Pred));
        else
        {
            pred = parts[0].Pred;
            foreach (var q in parts.Skip(1)) pred = Node.Or(pred, q.Pred);
        }
        var s = new Schema { Decls = decls, Pred = pred };
        foreach (var part in parts)
        {
            s.States.UnionWith(part.States);
            s.PrimedIncludes.UnionWith(part.PrimedIncludes);
            s.Components.UnionWith(part.Components);
        }
        return s;
    }

    Schema ResolveDecls(List<Decl> items, int line)
    {
        var parts = new List<Schema>();
        var own = new List<(string, Node)>();
        foreach (var it in items)
        {
            if (it is VarDecl v) own.Add((v.Name, v.Type));
            else if (it is InclDecl inc) parts.Add(Ref(inc.Mode, inc.Schema, inc.Primed, line));
        }
        var s = parts.Count > 0 ? Merge(parts, "and") : new Schema();
        var known = s.VarNames.ToHashSet();
        foreach (var (n, t) in own)
            if (!known.Contains(n)) s.Decls.Add((n, t));
        s.Line = line;
        return s;
    }

    Schema FromExpr(SchemaExpr e, int line) => e switch
    {
        SchemaRefExpr r => Ref(r.Mode, r.Name, r.Primed, line),
        SchemaOpExpr o => Merge([FromExpr(o.Left, line), FromExpr(o.Right, line)], o.Op),
        _ => throw new InvalidOperationException(),
    };

    void Classify()
    {
        var counts = new Dictionary<string, int>();
        foreach (var s in Schemas.Values)
            foreach (var st in s.States)
                counts[st] = counts.GetValueOrDefault(st) + 1;
        if (counts.Count == 0)
        {
            // no Delta/Xi: fall back to a schema named like a state with an Init
            foreach (var name in Schemas.Keys)
                if (Schemas.Keys.Any(n => IsInitName(n, name))) { counts[name] = 1; break; }
        }
        if (counts.Count == 0) return;
        int best = counts.Values.Max();
        string stateName = counts.First(kv => kv.Value == best).Key;
        State = Schemas[stateName];
        var inits = Schemas.Values.Where(s => s.PrimedIncludes.Contains(stateName) && !s.States.Contains(stateName)).ToList();
        var named = inits.Where(s => IsInitName(s.Name, stateName)).ToList();
        Init = named.FirstOrDefault() ?? inits.FirstOrDefault();
        var ops = Schemas.Values.Where(s => s.States.Contains(stateName)).ToList();
        var used = new HashSet<string>();
        foreach (var s in ops) used.UnionWith(s.Components.Where(c => c != s.Name));
        Operations = ops.Where(s => !used.Contains(s.Name)).ToList();
    }

    static bool IsInitName(string name, string state)
    {
        string low = name.ToLowerInvariant(), st = state.ToLowerInvariant();
        return low == "init" || low == "init" + st || low == st + "init" || low.StartsWith("init") || low.EndsWith("init");
    }

    // -- names ------------------------------------------------------------------------------

    public static string Prime(string name) => name.EndsWith('?') || name.EndsWith('!') ? name : name + "'";

    public static string StripDecoration(string name) => name.TrimEnd('?', '!', '\'');

    /// <summary>C# member name for an operation: PascalCase (AddBirthday, RAddBirthday, Guess).</summary>
    public static string Pascal(string name)
    {
        var parts = Regex.Split(name, "_+").Where(p => p.Length > 0);
        return string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }

    /// <summary>C# parameter name for an input: the name without '?', camelCase-safe.</summary>
    public static string Param(string name)
    {
        string n = StripDecoration(name);
        return CSharpKeywords.Contains(n) ? "@" + n : n;
    }

    static readonly HashSet<string> CSharpKeywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
        "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
        "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
        "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new", "null",
        "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly",
        "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct",
        "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong", "unchecked", "unsafe",
        "ushort", "using", "virtual", "void", "volatile", "while",
    ];
}

/// <summary>AST utilities: renaming and free names.</summary>
public static class Ast
{
    static HashSet<string> BoundNames(Decl[] decls) => decls.OfType<VarDecl>().Select(d => d.Name).ToHashSet();

    /// <summary>Rename free occurrences of names according to mapping.</summary>
    public static Node Rename(Node node, IReadOnlyDictionary<string, string> mapping)
    {
        switch (node.Kind)
        {
            case "name":
                return mapping.TryGetValue(node.S!, out var nn) ? Node.Name(nn) : node;
            case "schemaref":
                return node;
            case "quant":
            case "setcomp":
            {
                var bound = BoundNames(node.Decls);
                var inner = mapping.Where(kv => !bound.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                var decls = node.Decls.Select(d => d is VarDecl v ? new VarDecl(v.Name, Rename(v.Type, mapping)) : d).ToArray();
                var kids = node.Kids.Select(k => k == null ? null : Rename(k, inner)).ToArray();
                return node.With(kids, decls);
            }
            default:
                if (node.Kids.Length == 0) return node;
                return node.With(node.Kids.Select(k => k == null ? null : Rename(k, mapping)).ToArray());
        }
    }

    public static HashSet<string> FreeNames(Node? node, IReadOnlySet<string>? bound = null)
    {
        var output = new HashSet<string>();
        if (node == null) return output;
        bound ??= new HashSet<string>();
        if (node.Kind == "name")
        {
            if (!bound.Contains(node.S!)) output.Add(node.S!);
            return output;
        }
        if (node.Kind is "quant" or "setcomp")
        {
            var nb = new HashSet<string>(bound);
            foreach (var d in node.Decls.OfType<VarDecl>())
            {
                output.UnionWith(FreeNames(d.Type, nb));
                nb.Add(d.Name);
            }
            foreach (var k in node.Kids) output.UnionWith(FreeNames(k, nb));
            return output;
        }
        foreach (var k in node.Kids) output.UnionWith(FreeNames(k, bound));
        return output;
    }

    public static List<Node> Conjuncts(Node p) =>
        p.Kind == "and" ? [.. Conjuncts(p[0]!), .. Conjuncts(p[1]!)] : [p];
}
