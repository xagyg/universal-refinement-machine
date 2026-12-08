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

/// <summary>An Object-Z operation as written: its delta list, own declarations and predicate,
/// or an expression over the class's operations ('Op == A and B').</summary>
public sealed record ZOp(string Name, HashSet<string> Delta, List<(string Name, Node Type)> Decls, Node Pred,
                         int Line, OpExpr? Expr = null);

/// <summary>An Object-Z class with inheritance flattened in.</summary>
public sealed class ZClass
{
    public string Name { get; init; } = "";
    public int Line { get; init; }
    public List<string> Params { get; init; } = [];
    public List<string>? Visible { get; init; } // null: everything is visible
    public List<string> Parents { get; init; } = [];
    public List<(List<(string Name, Node Type)> Decls, Node Pred)> Constants { get; } = [];
    public List<(string Name, Node Type)> Primary { get; } = [];
    public List<(string Name, Node Type)> Secondary { get; } = [];
    public Node Invariant { get; set; } = Node.True;
    public List<(string Name, Node Type)> InitDecls { get; set; } = []; // INIT inputs (a URM extension)
    public Node InitPred { get; set; } = Node.True;
    public Dictionary<string, ZOp> Ops { get; } = []; // in definition order
    // the class as plain Z schemas
    public Schema? State { get; set; }
    public Schema? Init { get; set; }
    public Dictionary<string, Schema> OpSchemas { get; } = [];

    public List<string> StateNames => Primary.Concat(Secondary).Select(d => d.Name).ToList();
    public bool IsVisible(string name) => Visible == null || Visible.Contains(name);
    /// <summary>The operations an implementation exposes: the visible ones.</summary>
    public List<Schema> Operations => Ops.Keys.Where(IsVisible).Select(n => OpSchemas[n]).ToList();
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
    /// <summary>The spec language: "z" or "objectz".</summary>
    public string Dialect { get; init; } = "z";
    /// <summary>Object-Z: the classes, with inheritance flattened in, in definition order.</summary>
    public Dictionary<string, ZClass> Classes { get; } = [];
    /// <summary>Object-Z: the class the checker drives.</summary>
    public string? System { get; set; }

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

    public static readonly string[] Dialects = ["z", "objectz"];

    /// <summary>The dialect of a spec file: the one asked for, else objectz for .oz files.</summary>
    public static string DialectFor(string path, string? dialect = null)
    {
        if (dialect != null)
            return Dialects.Contains(dialect) ? dialect
                : throw new ZSyntaxException($"unknown dialect '{dialect}'; use one of {string.Join(", ", Dialects)}");
        return path.EndsWith(".oz", StringComparison.OrdinalIgnoreCase) ? "objectz" : "z";
    }

    public static Spec Load(string text, string dialect = "z")
    {
        dialect = DialectFor("", dialect);
        var paras = Document.Parse(text, dialect);
        var spec = new Spec { Text = text, Dialect = dialect };
        var notes = Document.ExtractAnnotations(text).Notes;
        spec.Driver = notes.GetValueOrDefault("driver") is { Length: > 0 } d ? d : null;
        foreach (var p in paras)
        {
            try { spec.Add(p); }
            catch (KeyNotFoundException)
            {
                throw new ZSyntaxException($"line {p.Line}: unknown schema");
            }
        }
        if (spec.Classes.Count > 0) spec.ChooseSystem(notes.GetValueOrDefault("system"));
        else spec.Classify();
        return spec;
    }

    public static Spec LoadFile(string path, string? dialect = null) =>
        Load(File.ReadAllText(path), DialectFor(path, dialect));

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
            case "class":
                AddClass(p);
                break;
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
            else if (it is DeltaDecl)
                throw new ZSyntaxException($"line {line}: a Delta(...) list belongs in an operation of an " +
                                           "Object-Z class; for a plain Z schema write 'Delta S'");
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

    // -- Object-Z classes ------------------------------------------------------------------

    /// <summary>The class and every class it inherits from, directly or not.</summary>
    public HashSet<string> Ancestors(string cls)
    {
        var output = new HashSet<string>();
        var todo = new Stack<string>([cls]);
        while (todo.Count > 0)
        {
            var c = todo.Pop();
            if (!Classes.TryGetValue(c, out var zc) || !output.Add(c)) continue;
            foreach (var p in zc.Parents) todo.Push(p);
        }
        return output;
    }

    void AddClass(Paragraph p)
    {
        var cd = p.Class!;
        string name = p.Name!;
        if (Classes.ContainsKey(name) || Schemas.ContainsKey(name))
            throw new ZSyntaxException($"line {p.Line}: {name} is already defined");
        var cls = new ZClass
        {
            Name = name, Line = p.Line, Params = [.. cd.Params], Visible = cd.Visible,
            Parents = cd.Parents.Select(x => x.Name).ToList(),
        };
        foreach (var g in cd.Params)
            if (!Given.Contains(g)) Given.Add(g);
        foreach (var (parent, renames, line) in cd.Parents)
        {
            if (!Classes.TryGetValue(parent, out var pc))
                throw new ZSyntaxException($"line {line}: class {name} inherits '{parent}', which is not a class defined above it");
            Inherit(cls, pc, renames, line);
        }
        Paragraph? ownInit = null;
        foreach (var m in cd.Members)
        {
            switch (m.Kind)
            {
                case "state":
                    AddStateVars(cls, PlainDecls(m.Decls, m.Line, "the state"), cls.Primary, m.Line);
                    AddStateVars(cls, PlainDecls(m.Secondary, m.Line, "the state"), cls.Secondary, m.Line);
                    cls.Invariant = Parser.Conj([cls.Invariant, m.Pred!]);
                    break;
                case "init":
                {
                    if (ownInit != null) throw new ZSyntaxException($"line {m.Line}: class {name} has two INIT blocks");
                    ownInit = m;
                    var decls = PlainDecls(m.Decls, m.Line, "INIT");
                    foreach (var (n, _) in decls)
                        if (!n.EndsWith('?'))
                            throw new ZSyntaxException($"line {m.Line}: INIT can declare only inputs (names ending in ?), not {n}");
                    cls.InitDecls = MergeDecls(cls.InitDecls, decls);
                    cls.InitPred = Parser.Conj([cls.InitPred, m.Pred!]);
                    break;
                }
                case "op":
                    AddOp(cls, m);
                    break;
                case "axdef":
                {
                    var decls = PlainDecls(m.Decls, m.Line, "a class constant");
                    cls.Constants.Add((decls, m.Pred!));
                    AxDefs.Add((decls, m.Pred!));
                    break;
                }
                case "opexpr":
                    if (cls.Ops.TryGetValue(m.Name!, out var prev) && prev.Expr == null)
                        throw new ZSyntaxException($"line {m.Line}: operation {m.Name} is defined twice");
                    cls.Ops[m.Name!] = new ZOp(m.Name!, [], [], Node.True, m.Line, m.Op);
                    break;
                case "given" or "freetype" or "define":
                    Add(m);
                    break;
                default:
                    throw new ZSyntaxException($"line {m.Line}: a {m.Kind} paragraph can't go inside a class");
            }
        }
        CheckClass(cls);
        ClassSchemas(cls);
        Classes[name] = cls;
    }

    List<(string Name, Node Type)> PlainDecls(List<Decl> items, int line, string where)
    {
        var output = new List<(string, Node)>();
        foreach (var it in items)
        {
            switch (it)
            {
                case VarDecl v: output.Add((v.Name, v.Type)); break;
                case DeltaDecl:
                    throw new ZSyntaxException($"line {line}: a Delta(...) list belongs in an operation, not in {where}");
                case InclDecl inc:
                    if (inc.Mode != "" || inc.Primed || !Schemas.ContainsKey(inc.Schema))
                        throw new ZSyntaxException($"line {line}: {where} of a class can include only a plain schema " +
                            $"defined outside the class, not '{(inc.Mode != "" ? inc.Mode + " " : "")}{inc.Schema}{(inc.Primed ? "'" : "")}'");
                    output.AddRange(Schemas[inc.Schema].Decls);
                    break;
            }
        }
        return output;
    }

    static List<(string Name, Node Type)> MergeDecls(List<(string Name, Node Type)> old, List<(string Name, Node Type)> added)
    {
        var names = old.Select(d => d.Name).ToHashSet();
        return [.. old, .. added.Where(d => !names.Contains(d.Name))];
    }

    static void AddStateVars(ZClass cls, List<(string Name, Node Type)> decls, List<(string Name, Node Type)> target, int line)
    {
        var have = cls.Primary.Concat(cls.Secondary).ToDictionary(d => d.Name, d => d.Type);
        foreach (var (n, t) in decls)
        {
            if (n.EndsWith('?') || n.EndsWith('!') || n.EndsWith('\''))
                throw new ZSyntaxException($"line {line}: state variable {n} can't be decorated");
            if (have.TryGetValue(n, out var t0))
            {
                if (!t0.Equals(t))
                    throw new ZSyntaxException($"line {line}: state variable {n} of class {cls.Name} is declared twice with different types");
                continue;
            }
            target.Add((n, t));
            have[n] = t;
        }
    }

    void AddOp(ZClass cls, Paragraph m)
    {
        HashSet<string>? delta = null;
        var decls = new List<(string Name, Node Type)>();
        foreach (var it in m.Decls)
        {
            switch (it)
            {
                case DeltaDecl dl: (delta ??= []).UnionWith(dl.Names); break;
                case VarDecl v: decls.Add((v.Name, v.Type)); break;
                case InclDecl inc:
                    if (inc.Mode != "" || inc.Primed)
                        throw new ZSyntaxException($"line {m.Line}: in a class, operation {m.Name} names what it changes " +
                                                   $"with Delta(x, y), not '{(inc.Mode + " " + inc.Schema).Trim()}'");
                    decls.AddRange(Lookup(inc.Schema, m.Line).Decls);
                    break;
            }
        }
        var op = new ZOp(m.Name!, delta ?? [], decls, m.Pred!, m.Line);
        if (cls.Ops.TryGetValue(m.Name!, out var old)) // a redefined (inherited) operation is conjoined with it
        {
            if (old.Expr != null)
                throw new ZSyntaxException($"line {m.Line}: operation {m.Name} is already defined by an expression");
            op = new ZOp(m.Name!, [.. old.Delta, .. op.Delta], MergeDecls(old.Decls, op.Decls),
                         Parser.Conj([old.Pred, op.Pred]), m.Line);
        }
        cls.Ops[m.Name!] = op;
    }

    /// <summary>Object-Z inheritance: the parent's state, invariant, INIT and operations, with
    /// any renaming [new/old] applied, are merged into the class being defined.</summary>
    static void Inherit(ZClass cls, ZClass parent, Dictionary<string, string> renames, int line)
    {
        var constNames = parent.Constants.SelectMany(c => c.Decls).Select(d => d.Name).ToHashSet();
        var unknown = renames.Keys.FirstOrDefault(o => !parent.StateNames.Contains(o) && !parent.Ops.ContainsKey(o) && !constNames.Contains(o));
        if (unknown != null)
            throw new ZSyntaxException($"line {line}: {parent.Name} has nothing called '{unknown}' to rename");
        var m = new Dictionary<string, string>();
        foreach (var (o, n) in renames) { m[o] = n; m[Prime(o)] = Prime(n); }
        List<(string Name, Node Type)> Rn(List<(string Name, Node Type)> decls) =>
            decls.Select(d => (m.GetValueOrDefault(d.Name, d.Name), Ast.Rename(d.Type, m))).ToList();

        foreach (var n in parent.Params)
            if (!cls.Params.Contains(n)) cls.Params.Add(n);
        AddStateVars(cls, Rn(parent.Primary), cls.Primary, line);
        AddStateVars(cls, Rn(parent.Secondary), cls.Secondary, line);
        cls.Invariant = Parser.Conj([cls.Invariant, Ast.Rename(parent.Invariant, m)]);
        cls.InitDecls = MergeDecls(cls.InitDecls, Rn(parent.InitDecls));
        cls.InitPred = Parser.Conj([cls.InitPred, Ast.Rename(parent.InitPred, m)]);
        foreach (var (decls, pred) in parent.Constants) cls.Constants.Add((Rn(decls), Ast.Rename(pred, m)));
        foreach (var (name, op) in parent.Ops)
        {
            string newName = renames.GetValueOrDefault(name, name);
            var expr = op.Expr != null ? RenameOps(op.Expr, renames) : null;
            var op2 = new ZOp(newName, op.Delta.Select(v => m.GetValueOrDefault(v, v)).ToHashSet(), Rn(op.Decls),
                              Ast.Rename(op.Pred, m), op.Line, expr);
            if (cls.Ops.TryGetValue(newName, out var old))
                op2 = new ZOp(newName, [.. old.Delta, .. op2.Delta], MergeDecls(old.Decls, op2.Decls),
                              Parser.Conj([old.Pred, op2.Pred]), op.Line);
            cls.Ops[newName] = op2;
        }
    }

    /// <summary>Rename the class's own operations in an operation expression.</summary>
    static OpExpr RenameOps(OpExpr e, Dictionary<string, string> renames) => e switch
    {
        OpRef r => new OpRef(renames.GetValueOrDefault(r.Name, r.Name)),
        OpAnd a => new OpAnd(RenameOps(a.Left, renames), RenameOps(a.Right, renames)),
        OpChoice c => new OpChoice(RenameOps(c.Left, renames), RenameOps(c.Right, renames)),
        OpCompose c => new OpCompose(c.Op, RenameOps(c.Left, renames), RenameOps(c.Right, renames)),
        OpScope sc => sc with { Body = RenameOps(sc.Body, renames) },
        OpDist d => d with { Body = RenameOps(d.Body, renames) },
        _ => e,
    };

    void CheckClass(ZClass cls)
    {
        var primary = cls.Primary.Select(d => d.Name).ToHashSet();
        var secondary = cls.Secondary.Select(d => d.Name).ToHashSet();
        foreach (var op in cls.Ops.Values)
        {
            var stray = op.Delta.Where(v => !primary.Contains(v)).Order(StringComparer.Ordinal).FirstOrDefault();
            if (stray != null)
            {
                string what = secondary.Contains(stray) ? "a secondary variable, which any operation may change" : "not a state variable";
                throw new ZSyntaxException($"line {op.Line}: Delta({string.Join(", ", op.Delta.Order(StringComparer.Ordinal))}) in {op.Name}: {stray} is {what}");
            }
        }
        if (cls.Visible != null)
        {
            var known = cls.StateNames.Concat(cls.Ops.Keys).Append("INIT")
                .Concat(cls.Constants.SelectMany(c => c.Decls).Select(d => d.Name)).ToHashSet();
            foreach (var n in cls.Visible)
                if (!known.Contains(n))
                    throw new ZSyntaxException($"line {cls.Line}: visible lists '{n}', which class {cls.Name} doesn't define");
        }
        var stateNames = cls.StateNames.ToHashSet();
        foreach (var op in cls.Ops.Values)
        {
            var clash = op.Decls.Select(d => d.Name).Where(stateNames.Contains).Order(StringComparer.Ordinal).FirstOrDefault();
            if (clash != null)
                throw new ZSyntaxException($"line {op.Line}: operation {op.Name} declares {clash}, which is a state variable");
        }
    }

    /// <summary>Rename to the after state: like Rename, but an attribute a.x of a renamed
    /// object a becomes a'.x', the attribute after the operation.</summary>
    public static Node PrimePred(Node pred, IReadOnlyDictionary<string, string> mapping) => PrimeDots(Ast.Rename(pred, mapping), pred);

    static Node PrimeDots(Node now, Node old)
    {
        if (now.Kind == "dot" && !now[0]!.Equals(old[0]) && !now.S!.EndsWith('\''))
            return Node.Dot(PrimeDots(now[0]!, old[0]!), now.S + "'");
        if (now.Kids.Length == 0 || now.Kids.Length != old.Kids.Length || now.Kind != old.Kind) return now;
        var kids = now.Kids.Zip(old.Kids).Select(p => p.First == null || p.Second == null ? p.First : PrimeDots(p.First, p.Second)).ToArray();
        return now.With(kids);
    }

    static readonly HashSet<string> Collections = ["own", "poly", "P", "P1", "F", "F1", "seq", "seq1", "iseq"];

    /// <summary>The class of the object(s) an expression refers to, worked out from the
    /// declarations: a : C, own C, poly C, or an element of a set or sequence of them.</summary>
    public string? ClassOf(ZClass cls, Node expr, Dictionary<string, Node> ctx)
    {
        var seen = new HashSet<string>();
        var state = cls.Primary.Concat(cls.Secondary).ToDictionary(d => d.Name, d => d.Type);
        var t = expr;
        while (true)
        {
            while (t.Kind == "prefix" && Collections.Contains(t.S!)) t = t[0]!;
            if (t.Kind != "name") return null;
            string n = t.S!;
            if (Classes.ContainsKey(n) || n == cls.Name) return n;
            if (!seen.Add(n)) return null;
            if (ctx.TryGetValue(n, out var ct)) t = ct;
            else if (state.TryGetValue(n, out var st)) t = st;
            else if (n.EndsWith('\'') && state.TryGetValue(n[..^1], out var st2)) t = st2;
            else return null;
        }
    }

    static IEnumerable<Node> Promotions(Node node)
    {
        if (node.Kind == "promote") yield return node;
        foreach (var k in node.Kids)
            if (k != null)
                foreach (var p in Promotions(k)) yield return p;
    }

    /// <summary>The inputs and outputs of the operations promoted in pred (a.Op), which become
    /// inputs and outputs of the operation that promotes them.</summary>
    List<(string Name, Node Type)> PromotedIO(ZClass cls, Node pred, Dictionary<string, Node> ctx, int line, HashSet<string> have)
    {
        var output = new List<(string, Node)>();
        foreach (var node in Promotions(pred))
        {
            var obj = node[0]!;
            string op = node.S!;
            if (op == "INIT") continue;
            string o = Unparse.Text(obj);
            var c = ClassOf(cls, obj, ctx)
                ?? throw new ZSyntaxException($"line {line}: can't tell the class of {o} in {o}.{op}; declare it as an object, e.g. {o} : SomeClass");
            var target = c == cls.Name ? cls : Classes[c];
            if (!target.Ops.ContainsKey(op)) throw new ZSyntaxException($"line {line}: class {c} has no operation {op}");
            if (!target.IsVisible(op)) throw new ZSyntaxException($"line {line}: {op} is not visible in class {c}, so {o}.{op} can't be used");
            if (target == cls || !target.OpSchemas.TryGetValue(op, out var sch))
                throw new ZSyntaxException($"line {line}: {o}.{op}: a class can't promote its own operations");
            foreach (var (n, t) in sch.Inputs.Concat(sch.Outputs))
                if (have.Add(n)) output.Add((n, t));
        }
        return output;
    }

    static List<Node> Frame(ZClass cls, IEnumerable<string> names) =>
        names.Select(n => Node.Rel("=", Node.Name(Prime(n)), Node.Name(n))).ToList();

    (List<(string Name, Node Type)> Decls, Node Pred, HashSet<string> Delta) BuildOp(
        ZClass cls, OpExpr e, Dictionary<string, Node> ctx,
        Dictionary<string, (List<(string Name, Node Type)>, Node, HashSet<string>)> built, int line)
    {
        switch (e)
        {
            case OpRef r:
                if (built.TryGetValue(r.Name, out var b)) return b;
                throw new ZSyntaxException(cls.Ops.ContainsKey(r.Name)
                    ? $"line {line}: {r.Name} is used before it is defined"
                    : $"line {line}: {r.Name} is not an operation of class {cls.Name} defined above it");
            case OpPromote p:
            {
                var node = Node.Promote(p.Obj, p.Op);
                return (PromotedIO(cls, node, ctx, line, []), node, []);
            }
            case OpAnd a:
            {
                var (d1, p1, s1) = BuildOp(cls, a.Left, ctx, built, line);
                var (d2, p2, s2) = BuildOp(cls, a.Right, ctx, built, line);
                return (MergeDecls(d1, d2), Parser.Conj([p1, p2]), [.. s1, .. s2]);
            }
            case OpChoice c:
            {
                var (d1, p1, s1) = BuildOp(cls, c.Left, ctx, built, line);
                var (d2, p2, s2) = BuildOp(cls, c.Right, ctx, built, line);
                var both = s1.Union(s2).ToHashSet();
                // each alternative keeps unchanged what the other may change
                var f1 = Frame(cls, both.Except(s1).Order(StringComparer.Ordinal));
                var f2 = Frame(cls, both.Except(s2).Order(StringComparer.Ordinal));
                return (MergeDecls(d1, d2), Node.Or(Parser.Conj([p1, .. f1]), Parser.Conj([p2, .. f2])), both);
            }
            case OpScope sc:
            {
                var decls = PlainDecls(sc.Decls, line, "a scope [D | P]");
                var inner = new Dictionary<string, Node>(ctx);
                foreach (var (n, t) in decls) inner[n] = t;
                var (d, p, s) = BuildOp(cls, sc.Body, inner, built, line);
                return (MergeDecls(decls, d), Parser.Conj([sc.Pred, p]), s);
            }
            case OpDist ds:
            {
                var decls = PlainDecls(ds.Decls, line, "a distributed operation");
                var inner = new Dictionary<string, Node>(ctx);
                foreach (var (n, t) in decls) inner[n] = t;
                var (d, p, s) = BuildOp(cls, ds.Body, inner, built, line);
                var bound = decls.Select(x => x.Name).ToHashSet();
                return (d.Where(x => !bound.Contains(x.Name)).ToList(),
                        Node.Dist(ds.Q, decls.Select(x => (Decl)new VarDecl(x.Name, x.Type)).ToArray(), p), s);
            }
            case OpCompose oc:
                return Compose(cls, oc.Op, BuildOp(cls, oc.Left, ctx, built, line), BuildOp(cls, oc.Right, ctx, built, line), line);
        }
        throw new ZSyntaxException($"line {line}: unsupported operation expression");
    }

    /// <summary>Outputs x! of one operation that match inputs x? of the other.</summary>
    static List<(string Base, string Out, string In, Node Type)> Links(List<(string Name, Node Type)> from, List<(string Name, Node Type)> to)
    {
        var ins = to.Select(d => d.Name).ToHashSet();
        return from.Where(d => d.Name.EndsWith('!') && ins.Contains(d.Name[..^1] + "?"))
                   .Select(d => (d.Name[..^1], d.Name, d.Name[..^1] + "?", d.Type)).ToList();
    }

    /// <summary>A value passed to or from an operation promoted to another object (b.Op)
    /// can't be renamed inside it yet.</summary>
    static void CheckLinks(string op, IEnumerable<string> names, Node pred, int line)
    {
        if (!Promotions(pred).Any()) return;
        var free = Ast.FreeNames(pred);
        foreach (var n in names)
            if (!free.Contains(n))
                throw new ZSyntaxException($"line {line}: passing {n} between operations with {op} is not supported yet when {n} belongs to an operation of another object");
    }

    /// <summary>A || B, A ||! B and A ;; B: outputs x! of one side feed inputs x? of the other
    /// (for ;;, only left to right). || and ;; hide the value passed, ||! keeps it as the
    /// output x!. ;; also has a middle state, which the one-point rule usually removes.</summary>
    (List<(string Name, Node Type)> Decls, Node Pred, HashSet<string> Delta) Compose(
        ZClass cls, string op,
        (List<(string Name, Node Type)> Decls, Node Pred, HashSet<string> Delta) left,
        (List<(string Name, Node Type)> Decls, Node Pred, HashSet<string> Delta) right, int line)
    {
        var (d1, p1, s1) = left;
        var (d2, p2, s2) = right;
        var fwd = Links(d1, d2);
        var back = op != ";;" ? Links(d2, d1) : [];
        CheckLinks(op, fwd.Select(l => l.Out), p1, line);
        CheckLinks(op, fwd.Select(l => l.In), p2, line);
        CheckLinks(op, back.Select(l => l.Out), p2, line);
        CheckLinks(op, back.Select(l => l.In), p1, line);
        var hidden = new List<(string Name, Node Type)>();
        var ren1 = new Dictionary<string, string>();
        var ren2 = new Dictionary<string, string>();
        var drop = new HashSet<string>();
        foreach (var (links, renOut, renIn) in new[] { (fwd, ren1, ren2), (back, ren2, ren1) })
            foreach (var (bse, o, i, t) in links)
            {
                if (op == "||!")
                {
                    renIn[i] = o;
                    drop.Add(i);
                }
                else
                {
                    string h = bse + "~";
                    renOut[o] = h;
                    renIn[i] = h;
                    hidden.Add((h, t));
                    drop.Add(o); drop.Add(i);
                }
            }
        var decls = MergeDecls(d1, d2).Where(d => !drop.Contains(d.Name)).ToList();
        p1 = Ast.Rename(p1, ren1);
        p2 = Ast.Rename(p2, ren2);
        var both = s1.Union(s2).ToHashSet();
        if (op != ";;") return (decls, Ast.ExistsOnePoint(hidden, Parser.Conj([p1, p2])), both);
        if (Promotions(p1).Any() || Promotions(p2).Any())
            throw new ZSyntaxException($"line {line}: ;; is not supported yet for operations on other objects (a.Op), because the checker can't see their middle state");
        var types = cls.Primary.Concat(cls.Secondary).ToDictionary(d => d.Name, d => d.Type);
        var middle = cls.Primary.Select(d => d.Name).Where(both.Contains).Concat(cls.Secondary.Select(d => d.Name)).ToList();
        var mid = middle.ToDictionary(n => n, n => n + "''");
        p1 = Ast.Rename(p1, mid.ToDictionary(kv => Prime(kv.Key), kv => kv.Value));
        p2 = Ast.Rename(p2, mid);
        var keep1 = both.Except(s1).Order(StringComparer.Ordinal).Select(n => Node.Rel("=", Node.Name(mid[n]), Node.Name(n)));
        var keep2 = both.Except(s2).Order(StringComparer.Ordinal).Select(n => Node.Rel("=", Node.Name(Prime(n)), Node.Name(mid[n])));
        var inv = Ast.Rename(cls.Invariant, mid);
        var body = Parser.Conj([p1, .. keep1, inv, p2, .. keep2]);
        return (decls, Ast.ExistsOnePoint(middle.Select(n => (mid[n], types[n])).Concat(hidden), body), both);
    }

    /// <summary>The class as plain Z: a state schema named after the class, INIT over the primed
    /// state, and each operation over the state before and after, with v' = v for each primary
    /// variable outside its Delta list.</summary>
    void ClassSchemas(ZClass cls)
    {
        var stateDecls = cls.Primary.Concat(cls.Secondary).ToList();
        var mapping = stateDecls.ToDictionary(d => d.Name, d => Prime(d.Name));
        var primed = stateDecls.Select(d => (Prime(d.Name), Ast.Rename(d.Type, mapping))).ToList();
        var inv = cls.Invariant;
        var inv2 = PrimePred(inv, mapping);
        cls.State = new Schema { Name = cls.Name, Decls = [.. stateDecls], Pred = inv, Line = cls.Line };
        cls.Init = new Schema
        {
            Name = "INIT", Decls = [.. primed, .. cls.InitDecls],
            Pred = Parser.Conj([inv2, PrimePred(cls.InitPred, mapping)]),
            PrimedIncludes = [cls.Name], Line = cls.Line,
        };
        var built = new Dictionary<string, (List<(string Name, Node Type)>, Node, HashSet<string>)>();
        var primary = cls.Primary.Select(d => d.Name).ToHashSet();
        foreach (var (name, op) in cls.Ops)
        {
            if (op.Expr == null)
            {
                var have = op.Decls.Select(d => d.Name).Concat(cls.StateNames).ToHashSet();
                var extra = PromotedIO(cls, op.Pred, op.Decls.ToDictionary(d => d.Name, d => d.Type), op.Line, have);
                built[name] = ([.. op.Decls, .. extra], op.Pred, [.. op.Delta]);
            }
            else built[name] = BuildOp(cls, op.Expr, [], built, op.Line);
            var (decls, pred, delta) = built[name];
            var stray = delta.Where(v => !primary.Contains(v)).Order(StringComparer.Ordinal).FirstOrDefault();
            if (stray != null)
                throw new ZSyntaxException($"line {op.Line}: {name} changes {stray}, which is not a primary state variable");
            cls.OpSchemas[name] = new Schema
            {
                Name = name, Decls = [.. stateDecls, .. primed, .. decls],
                Pred = Parser.Conj(new[] { inv, inv2, pred }.Concat(Frame(cls, cls.Primary.Select(d => d.Name).Where(n => !delta.Contains(n))))),
                States = [cls.Name], Line = op.Line,
            };
        }
    }

    /// <summary>The class the checker drives: '%% system: Name', else the last class.</summary>
    void ChooseSystem(string? wanted)
    {
        string name;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            name = wanted.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0].Trim('.');
            if (!Classes.ContainsKey(name)) throw new ZSyntaxException($"%% system: names '{name}', which is not a class");
        }
        else name = Classes.Keys.Last();
        var cls = Classes[name];
        System = name;
        State = cls.State;
        Init = cls.Init;
        Operations = cls.Operations;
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
            case "dist":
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
        if (node.Kind is "quant" or "setcomp" or "dist")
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

    /// <summary>Replace free occurrences of names by expressions.</summary>
    public static Node Substitute(Node node, IReadOnlyDictionary<string, Node> mapping)
    {
        if (mapping.Count == 0) return node;
        switch (node.Kind)
        {
            case "name":
                return mapping.TryGetValue(node.S!, out var e) ? e : node;
            case "schemaref":
                return node;
            case "quant":
            case "setcomp":
            case "dist":
            {
                var bound = BoundNames(node.Decls);
                var inner = mapping.Where(kv => !bound.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                var decls = node.Decls.Select(d => d is VarDecl v ? new VarDecl(v.Name, Substitute(v.Type, mapping)) : d).ToArray();
                var kids = node.Kids.Select(k => k == null ? null : Substitute(k, inner)).ToArray();
                return node.With(kids, decls);
            }
            default:
                if (node.Kids.Length == 0) return node;
                return node.With(node.Kids.Select(k => k == null ? null : Substitute(k, mapping)).ToArray());
        }
    }

    /// <summary>exists decls @ pred, simplified by the one-point rule: a variable with a
    /// conjunct v = e (e not mentioning v) is replaced by e. Variables left over stay
    /// existentially quantified.</summary>
    public static Node ExistsOnePoint(IEnumerable<(string Name, Node Type)> decls, Node pred)
    {
        var parts = Conjuncts(pred).Where(p => !p.IsTrue).ToList();
        var left = new List<(string Name, Node Type)>();
        foreach (var (v, t) in decls)
        {
            int at = -1;
            Node? value = null;
            for (int i = 0; i < parts.Count && at < 0; i++)
            {
                var c = parts[i];
                if (c.Kind != "rel" || c.S != "=") continue;
                foreach (var (side, other) in new[] { (c[0]!, c[1]!), (c[1]!, c[0]!) })
                    if (side.Kind == "name" && side.S == v && !FreeNames(other).Contains(v)) { at = i; value = other; break; }
            }
            if (at < 0) { left.Add((v, t)); continue; }
            var sub = new Dictionary<string, Node> { [v] = value! };
            parts = parts.Where((_, j) => j != at).Select(c => Substitute(c, sub)).ToList();
        }
        var body = Parser.Conj(parts);
        return left.Count == 0 ? body
            : Node.Quant("exists", left.Select(d => (Decl)new VarDecl(d.Name, d.Type)).ToArray(), null, body);
    }
}
