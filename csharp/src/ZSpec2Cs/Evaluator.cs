// Evaluator for Z expressions and predicates over finite values (see Values.cs).
namespace ZSpec2Cs;

public sealed class Env
{
    public Spec Spec { get; }
    public Dictionary<string, object> Bindings { get; }
    /// <summary>Given set name -> its atoms.</summary>
    public Dictionary<string, List<object>> Universe { get; }
    Dictionary<string, object> cache;
    /// <summary>Env binding: the heap before the operation, and after it.</summary>
    public const string HeapBefore = "@heap", HeapAfter = "@heap'";
    /// <summary>Object-Z: objects whose promoted operation held (shared by child envs).</summary>
    public HashSet<ObjRef>? Touched { get; set; }
    /// <summary>Abbreviations (x == e), evaluated once and shared by every Env of one check:
    /// they depend only on the spec, its constants and the given sets.</summary>
    public Dictionary<string, object>? Defs { get; init; }

    public Env(Spec spec, IDictionary<string, object> bindings, Dictionary<string, List<object>> universe)
    {
        Spec = spec; Bindings = new(bindings); Universe = universe; cache = [];
    }

    public Env Child(IDictionary<string, object> extra)
    {
        var b = new Dictionary<string, object>(Bindings);
        foreach (var (k, v) in extra) b[k] = v;
        bool newHeap = extra.ContainsKey(HeapBefore) || extra.ContainsKey(HeapAfter);
        return new Env(Spec, b, Universe) { cache = newHeap ? [] : cache, Touched = Touched, Defs = Defs };
    }

    public object Lookup(string name)
    {
        if (Bindings.TryGetValue(name, out var v)) return v;
        if (cache.TryGetValue(name, out v)) return v;
        string? boolType = Spec.BoolType;
        if (name is "N" or "N1" or "Z") v = new IntType(name switch { "N" => 0, "N1" => 1, _ => null });
        else if (name == boolType) v = BoolType.Instance;
        else if (boolType != null && Spec.BoolConstants(boolType).TryGetValue(name, out bool b)) v = b;
        else if (Universe.TryGetValue(name, out var atoms)) v = new FiniteType(name, atoms);
        else if (Spec.FreeTypes.TryGetValue(name, out var consts)) v = new ZSet(consts);
        else if (Spec.FreeConstant(name) != null) v = name;
        else if (Spec.Defines.TryGetValue(name, out var def))
        {
            bool shared = Defs != null && !Bindings.ContainsKey(HeapBefore);
            if (!(shared && Defs!.TryGetValue(name, out v)))
            {
                v = Evaluator.Eval(def, this);
                if (shared) Defs![name] = v;
            }
        }
        else if (Spec.Classes.ContainsKey(name)) v = new ClassType(Spec, name, Bindings.GetValueOrDefault(HeapBefore) as Heap);
        else throw new UndefinedException($"unknown name '{name}'");
        cache[name] = v;
        return v;
    }
}

public static class Evaluator
{
    /// <summary>The largest a .. b the evaluator will list; wide random inputs can make one huge.</summary>
    public const long RangeLimit = 1_000_000;

    /// <summary>Evaluate a predicate. Undefined sub-expressions make the atomic predicate false.</summary>
    public static bool Holds(Node pred, Env env)
    {
        switch (pred.Kind)
        {
            case "and": return Holds(pred[0]!, env) && Holds(pred[1]!, env);
            case "or": return Holds(pred[0]!, env) || Holds(pred[1]!, env);
            case "not": return !Holds(pred[0]!, env);
            case "implies": return !Holds(pred[0]!, env) || Holds(pred[1]!, env);
            case "iff": return Holds(pred[0]!, env) == Holds(pred[1]!, env);
            case "bool": return pred.Bool;
            case "quant": return Quant(pred, env);
            case "rel":
                try { return Rel(pred, env); }
                catch (Exception e) when (e is UndefinedException or InvalidCastException) { return false; }
            case "promote": return Promote(pred, env);
            case "dist":
            {
                var results = BindingsFor(pred.Decls, env).Select(b => Holds(pred[0]!, env.Child(b)));
                return pred.S == "and" ? results.All(x => x) : results.Any(x => x);
            }
            case "schemaref": throw new UnevaluableException($"schema reference '{pred.S}' used as a predicate");
            default: throw new UnevaluableException($"not a predicate: {pred.Kind}");
        }
    }

    static bool Rel(Node pred, Env env)
    {
        object a = Eval(pred[0]!, env), b = Eval(pred[1]!, env);
        switch (pred.S)
        {
            case "=": return Z.Eq(a, b);
            case "/=": return !Z.Eq(a, b);
            case "in": return Z.Member(a, b);
            case "notin": return !Z.Member(a, b);
            case "subseteq":
            case "subset":
                if (b is ZType)
                {
                    bool ok = Z.AsSet(a).All(x => Z.Member(x, b));
                    return ok && (pred.S == "subseteq" || !Z.Eq(a, b));
                }
                var sa = Z.AsSet(a);
                var sb = Z.AsSet(b);
                return pred.S == "subseteq" ? sa.IsSubsetOf(sb) : sa.IsProperSubsetOf(sb);
        }
        if (a is not long x || b is not long y)
            throw new UndefinedException($"comparison of non-numbers {Z.Show(a)} {pred.S} {Z.Show(b)}");
        return pred.S switch { "<" => x < y, "<=" => x <= y, ">" => x > y, ">=" => x >= y, _ => throw new UnevaluableException(pred.S!) };
    }

    /// <summary>Enumerate all bindings of declared variables (left to right).</summary>
    public static IEnumerable<Dictionary<string, object>> BindingsFor(Decl[] decls, Env env)
    {
        var vars = decls.OfType<VarDecl>().ToList();
        IEnumerable<Dictionary<string, object>> Rec(int i, Dictionary<string, object> cur)
        {
            if (i == vars.Count) { yield return cur; yield break; }
            var t = Eval(vars[i].Type, env.Child(cur));
            var values = t is ZType zt ? zt.Enumerate() : Z.AsSet(t).Sorted();
            foreach (var v in values)
                foreach (var b in Rec(i + 1, new Dictionary<string, object>(cur) { [vars[i].Name] = v }))
                    yield return b;
        }
        return Rec(0, []);
    }

    static bool Quant(Node pred, Env env)
    {
        if (pred.Decls.Any(d => d is not VarDecl))
            throw new UnevaluableException("schema references inside quantifiers are not supported");
        Node? cond = pred[0];
        Node body = pred[1]!;
        int count = 0;
        foreach (var b in BindingsFor(pred.Decls, env))
        {
            var e = env.Child(b);
            if (cond != null && !Holds(cond, e)) continue;
            bool ok = Holds(body, e);
            if (pred.S == "forall" && !ok) return false;
            if (pred.S == "exists" && ok) return true;
            if (pred.S == "exists1" && ok && ++count > 1) return false;
        }
        return pred.S switch { "forall" => true, "exists" => false, _ => count == 1 };
    }

    public static object Eval(Node node, Env env)
    {
        switch (node.Kind)
        {
            case "name": return env.Lookup(node.S!);
            case "num": return node.Num;
            case "neg": return Eval(node[0]!, env) is long n ? -n : throw new UndefinedException("negation of a non-number");
            case "tuple": return new ZTuple(node.Kids.Select(k => Eval(k!, env)).ToArray());
            case "setlit": return new ZSet(node.Kids.Select(k => Eval(k!, env)));
            case "seqlit": return new ZSeq(node.Kids.Select(k => Eval(k!, env)));
            case "setcomp": return SetComp(node, env);
            case "bin": return Bin(node, env);
            case "prefix": return Prefix(node, env);
            case "apply": return Apply(node, env);
            case "image":
            {
                var r = Z.AsRel(Eval(node[0]!, env));
                var s = Eval(node[1]!, env);
                return new ZSet(r.Cast<ZTuple>().Where(p => Z.Member(p[0], s)).Select(p => p[1]));
            }
            case "inverse":
                return new ZSet(Z.AsRel(Eval(node[0]!, env)).Cast<ZTuple>().Select(p => (object)new ZTuple(p[1], p[0])));
            case "arrow": return new FunType(node.S!, Eval(node[0]!, env), Eval(node[1]!, env));
            case "cross": return new CrossType(node.Kids.Select(k => Eval(k!, env)).ToList());
            case "ite": return Eval(Holds(node[0]!, env) ? node[1]! : node[2]!, env);
            case "dot": return Dot(node, env);
            default: throw new UnevaluableException($"unsupported construct '{node.Kind}'");
        }
    }

    static ZSet SetComp(Node node, Env env)
    {
        Node? cond = node[0], term = node[1];
        var names = node.Decls.OfType<VarDecl>().Select(d => d.Name).ToList();
        var output = new List<object>();
        foreach (var b in BindingsFor(node.Decls, env))
        {
            var e = env.Child(b);
            if (cond != null && !Holds(cond, e)) continue;
            if (term != null) output.Add(Eval(term, e));
            else output.Add(names.Count == 1 ? b[names[0]] : new ZTuple(names.Select(n => b[n]).ToArray()));
        }
        return new ZSet(output);
    }

    static object Bin(Node node, Env env)
    {
        string op = node.S!;
        object a = Eval(node[0]!, env), b = Eval(node[1]!, env);
        switch (op)
        {
            case "|->": return new ZTuple(a, b);
            case "+" or "-" or "*" or "div" or "mod":
            {
                if (a is not long x || b is not long y)
                    throw new UndefinedException($"arithmetic on non-numbers: {Z.Show(a)} {op} {Z.Show(b)}");
                if (op is "div" or "mod" && y == 0) throw new UndefinedException("division by zero");
                return op switch
                {
                    "+" => x + y, "-" => x - y, "*" => x * y,
                    // Z div/mod floor like Python's // and %
                    "div" => FloorDiv(x, y),
                    _ => x - y * FloorDiv(x, y),
                };
            }
            case "..":
            {
                if (a is not long lo || b is not long hi) throw new UndefinedException("range of non-numbers");
                if (hi - lo > RangeLimit) throw new UnevaluableException($"range {lo} .. {hi} is too large to list");
                var xs = new List<object>();
                for (long i = lo; i <= hi; i++) xs.Add(i);
                return new ZSet(xs);
            }
            case "union": return Z.AsSet(a).Union(Z.AsSet(b));
            case "inter":
                if (b is ZType tb) return Z.AsSet(a).Where(tb.Contains);
                { var sb = Z.AsSet(b); return Z.AsSet(a).Where(sb.Contains); }
            case "\\":
                if (b is ZType tb2) return Z.AsSet(a).Where(x => !tb2.Contains(x));
                { var sb = Z.AsSet(b); return Z.AsSet(a).Where(x => !sb.Contains(x)); }
            case "^": return new ZSeq(Z.ToSeq(a).Concat(Z.ToSeq(b)));
            case "++":
            {
                var ra = Z.AsRel(a);
                var rb = Z.AsRel(b);
                var domB = rb.Cast<ZTuple>().Select(p => p[0]).ToHashSet();
                return ra.Where(p => !domB.Contains(((ZTuple)p)[0])).Union(rb);
            }
            case "<|": return Z.AsRel(b).Where(p => Z.Member(((ZTuple)p)[0], a));
            case "<-|": return Z.AsRel(b).Where(p => !Z.Member(((ZTuple)p)[0], a));
            case "|>": return Z.AsRel(a).Where(p => Z.Member(((ZTuple)p)[1], b));
            case "|>>": return Z.AsRel(a).Where(p => !Z.Member(((ZTuple)p)[1], b));
        }
        throw new UnevaluableException($"operator {op}");
    }

    static long FloorDiv(long x, long y)
    {
        long q = x / y;
        if ((x % y != 0) && ((x < 0) != (y < 0))) q--;
        return q;
    }

    static object Prefix(Node node, Env env)
    {
        string op = node.S!;
        var v = Eval(node[0]!, env);
        switch (op)
        {
            case "P": return new PowerType(v);
            case "P1": return new PowerType(v, nonEmpty: true);
            case "F": return new PowerType(v, finiteOnly: true);
            case "F1": return new PowerType(v, nonEmpty: true, finiteOnly: true);
            case "seq" or "seq1" or "iseq": return new SeqType(v, op);
            case "own": return v; // containment is checked on the heap, not by membership
            case "poly":
                if (v is not ClassType ct) throw new UndefinedException($"poly needs a class, not {Z.Show(v)}");
                return new ClassType(ct.Spec, ct.Cls, ct.Heap, poly: true);
            case "#":
                if (v is ZSet s) return (long)s.Count;
                if (v is ZSeq q) return (long)q.Count;
                if (v is ZType { Finite: true } t) return (long)t.Enumerate().Count;
                throw new UndefinedException($"# of {Z.Show(v)}");
            case "dom":
                if (v is ZSeq qd) return new ZSet(Enumerable.Range(1, qd.Count).Select(i => (object)(long)i));
                return new ZSet(Z.AsRel(v).Cast<ZTuple>().Select(p => p[0]));
            case "ran":
                if (v is ZSeq qr) return new ZSet(qr);
                return new ZSet(Z.AsRel(v).Cast<ZTuple>().Select(p => p[1]));
            case "head" or "tail" or "last" or "front" or "rev":
            {
                var s2 = Z.ToSeq(v);
                if (op == "rev") return new ZSeq(s2.Reverse());
                if (s2.Count == 0) throw new UndefinedException($"{op} of empty sequence");
                return op switch
                {
                    "head" => s2[0],
                    "last" => s2[^1],
                    "tail" => new ZSeq(s2.Skip(1)),
                    _ => new ZSeq(s2.Take(s2.Count - 1)),
                };
            }
            case "first" or "second":
                if (v is not ZTuple tp) throw new UndefinedException($"{op} of non-pair");
                return op == "first" ? tp[0] : tp[1];
            case "max" or "min":
            {
                var set = Z.AsSet(v);
                if (set.Count == 0) throw new UndefinedException($"{op} of empty set");
                if (!set.All(x => x is long)) throw new UndefinedException($"{op} of non-numbers");
                var nums = set.Cast<long>();
                return op == "max" ? nums.Max() : nums.Min();
            }
        }
        throw new UnevaluableException(op);
    }

    // -- Object-Z ---------------------------------------------------------------------------

    static (ObjRef Ref, Dictionary<string, object> State) Deref(Node obj, Env env, bool primed)
    {
        if (Eval(obj, env) is not ObjRef r) throw new UndefinedException($"{Unparse.Text(obj)} is not an object");
        if (env.Bindings.GetValueOrDefault(primed ? Env.HeapAfter : Env.HeapBefore) is not Heap heap)
            throw new UnevaluableException("object state is not available here");
        if (!heap.TryGetValue(r, out var st)) throw new UndefinedException($"{r} is not a live object");
        return (r, st);
    }

    /// <summary>a.x: attribute x of the object a, before the operation; a.x' after it.</summary>
    static object Dot(Node node, Env env)
    {
        bool primed = node.S!.EndsWith('\'');
        string name = node.S.TrimEnd('\'');
        var (r, st) = Deref(node[0]!, env, primed);
        var cls = env.Spec.Classes[r.Cls];
        if (!cls.IsVisible(name)) throw new UndefinedException($"{name} is not visible in class {r.Cls}");
        if (st.TryGetValue(name, out var v)) return v;
        if (cls.Constants.Any(c => c.Decls.Any(d => d.Name == name))) return env.Lookup(name);
        throw new UndefinedException($"class {r.Cls} has no attribute {name}");
    }

    /// <summary>a.Op (or a.INIT): the operation of a's own class holds for a's state before and
    /// after, with the inputs and outputs shared by name. Bool marks "only its precondition".</summary>
    static bool Promote(Node node, Env env)
    {
        string op = node.S!;
        var (r, st) = Deref(node[0]!, env, primed: false);
        var cls = env.Spec.Classes[r.Cls];
        var b = new Dictionary<string, object>(st);
        if (op == "INIT")
        {
            foreach (var (n, v) in st) b[n + "'"] = v;
            return Holds(cls.Init!.Pred, env.Child(b));
        }
        if (!cls.OpSchemas.TryGetValue(op, out var sch)) throw new UndefinedException($"class {r.Cls} has no operation {op}");
        if (node.Bool)
        {
            var after = st.Keys.Select(n => n + "'").Concat(sch.Outputs.Select(o => o.Name)).ToHashSet();
            return Holds(Checker.ExplicitPre(sch.Pred, after), env.Child(b));
        }
        var (_, st2) = Deref(node[0]!, env, primed: true);
        foreach (var (n, v) in st2) b[n + "'"] = v;
        bool ok = Holds(sch.Pred, env.Child(b));
        if (ok) env.Touched?.Add(r);
        return ok;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZSet, Dictionary<object, List<object>>?> applyIndex = new();

    /// <summary>dom -> values for a set of pairs, built once per set; null if not all pairs.</summary>
    static Dictionary<object, List<object>>? ApplyIndex(ZSet s)
    {
        if (applyIndex.TryGetValue(s, out var index)) return index;
        index = [];
        foreach (var p in s)
        {
            if (p is not ZTuple { Count: 2 } t) { index = null; break; }
            if (!index.TryGetValue(t[0], out var l)) index[t[0]] = l = [];
            l.Add(t[1]);
        }
        applyIndex.AddOrUpdate(s, index);
        return index;
    }

    static object Apply(Node node, Env env)
    {
        Node f = node[0]!, arg = node[1]!;
        if (f.Kind == "name" && f.S == "succ")
            return Eval(arg, env) is long n ? n + 1 : throw new UndefinedException("succ of a non-number");
        var fv = Eval(f, env);
        var x = Eval(arg, env);
        if (fv is ZSeq s)
        {
            if (x is long i && i >= 1 && i <= s.Count) return s[(int)i - 1];
            throw new UndefinedException($"index {Z.Show(x)} out of range for {Z.Show(fv)}");
        }
        if (fv is ZSet fs && x is not (ZSeq or ZSet or ZType) && ApplyIndex(fs) is { } index)
        {
            // Z.Eq is plain Equals here, so look the argument up in a hashed index of the pairs
            if (!index.TryGetValue(x, out var found) || found.Count != 1)
                throw new UndefinedException($"{Z.Show(x)} is not in the domain of the function");
            return found[0];
        }
        var matches = Z.AsRel(fv).Cast<ZTuple>().Where(p => Z.Eq(p[0], x)).Select(p => p[1]).ToList();
        if (matches.Count != 1) throw new UndefinedException($"{Z.Show(x)} is not in the domain of the function");
        return matches[0];
    }
}
