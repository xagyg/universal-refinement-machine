// Z values over finite C# data.
//   integers         long
//   booleans         bool (BOOL)
//   given-set atoms  string (opaque)
//   free-type const  string (the constant's name)
//   sets/relations   ZSet (relations and functions are sets of pairs)
//   sequences        ZSeq (Z sequences are functions 1..n -> T)
//   tuples/pairs     ZTuple
//   objects          ObjRef (Object-Z): an opaque reference; the checker's heap maps it
//                    to the object's abstract state
// Type constructors (P T, A -+> B, seq T, N, given sets...) evaluate to lazy ZType
// objects that support membership and, when finite, enumeration.
using System.Collections;

namespace ZSpec2Cs;

/// <summary>The predicate cannot be decided by finite evaluation (e.g. forall x : N).</summary>
public class UnevaluableException(string message) : Exception(message);

/// <summary>An expression is undefined (e.g. applying a function outside its domain).</summary>
public class UndefinedException(string message) : Exception(message);

public sealed class ZSet : IEnumerable<object>, IEquatable<ZSet>
{
    readonly HashSet<object> items;
    public static readonly ZSet Empty = new([]);

    public ZSet(IEnumerable<object> xs) { items = new HashSet<object>(xs); }

    public int Count => items.Count;
    public bool Contains(object x) => items.Contains(x);
    public bool IsSubsetOf(ZSet o) => items.IsSubsetOf(o.items);
    public bool IsProperSubsetOf(ZSet o) => items.IsProperSubsetOf(o.items);
    public ZSet Union(ZSet o) => new(items.Concat(o.items));
    public ZSet Where(Func<object, bool> f) => new(items.Where(f));
    public IEnumerator<object> GetEnumerator() => items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Elements in a deterministic order (by their Z text).</summary>
    public List<object> Sorted() => items.OrderBy(Z.Show, StringComparer.Ordinal).ToList();

    public bool Equals(ZSet? o) => o != null && items.SetEquals(o.items);
    public override bool Equals(object? obj) => obj is ZSet s && Equals(s);
    public override int GetHashCode()
    {
        int h = 17;
        foreach (var x in items) h ^= x.GetHashCode();
        return h + items.Count;
    }
    public override string ToString() => Z.Show(this);
}

public sealed class ZSeq : IReadOnlyList<object>, IEquatable<ZSeq>
{
    readonly object[] items;
    public static readonly ZSeq Empty = new([]);
    public ZSeq(IEnumerable<object> xs) { items = xs.ToArray(); }
    public int Count => items.Length;
    public object this[int i] => items[i];
    public IEnumerator<object> GetEnumerator() => ((IEnumerable<object>)items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Equals(ZSeq? o) => o != null && items.SequenceEqual(o.items);
    public override bool Equals(object? obj) => obj is ZSeq s && Equals(s);
    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var x in items) h.Add(x);
        return h.ToHashCode();
    }
    public override string ToString() => Z.Show(this);
}

public sealed class ZTuple : IEquatable<ZTuple>
{
    public object[] Items { get; }
    public ZTuple(params object[] items) { Items = items; }
    public int Count => Items.Length;
    public object this[int i] => Items[i];
    public bool Equals(ZTuple? o) => o != null && Items.SequenceEqual(o.Items);
    public override bool Equals(object? obj) => obj is ZTuple t && Equals(t);
    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var x in Items) h.Add(x);
        return h.ToHashCode();
    }
    public override string ToString() => Z.Show(this);
}

/// <summary>A reference to an object of an Object-Z class. Equality is identity (N).</summary>
public sealed class ObjRef(string cls, int n, object? obj) : IEquatable<ObjRef>
{
    public string Cls { get; } = cls;
    public int N { get; } = n;
    /// <summary>The implementation's object.</summary>
    public object? Obj { get; } = obj;
    public bool Equals(ObjRef? o) => o != null && o.N == N;
    public override bool Equals(object? obj) => obj is ObjRef r && Equals(r);
    public override int GetHashCode() => N;
    public override string ToString() => $"{Cls}#{N}";
}

/// <summary>Object state per object: ObjRef -> {variable: value}.</summary>
public sealed class Heap : Dictionary<ObjRef, Dictionary<string, object>>;

// -- lazy types ---------------------------------------------------------------------------

public abstract class ZType
{
    public string Name { get; protected set; } = "?";
    public virtual bool Finite => false;
    public abstract bool Contains(object v);
    public virtual List<object> Enumerate() => throw new UnevaluableException($"cannot enumerate {Name}");
    public override string ToString() => Name;
}

public sealed class IntType : ZType
{
    public long? Lo { get; }
    public IntType(long? lo) { Lo = lo; Name = lo switch { null => "Z", 0 => "N", _ => "N1" }; }
    public override bool Contains(object v) => v is long n && (Lo == null || n >= Lo);
}

public class FiniteType : ZType
{
    public List<object> Elems { get; }
    public FiniteType(string name, IEnumerable<object> elems) { Name = name; Elems = elems.ToList(); }
    public override bool Finite => true;
    public override bool Contains(object v) => Elems.Contains(v);
    public override List<object> Enumerate() => [.. Elems];
}

/// <summary>BOOL: matches C# true/false (and only real bools, not 0/1 or strings).</summary>
public sealed class BoolType : FiniteType
{
    public static readonly BoolType Instance = new();
    BoolType() : base("BOOL", [false, true]) { }
    public override bool Contains(object v) => v is bool;
}

/// <summary>An Object-Z class used as a type: references to its objects (exactly that
/// class, or with poly, the class or any class that inherits from it). It enumerates the
/// objects of the heap in scope.</summary>
public sealed class ClassType : ZType
{
    public Spec Spec { get; }
    public string Cls { get; }
    public Heap? Heap { get; }
    public bool Poly { get; }
    public ClassType(Spec spec, string cls, Heap? heap, bool poly = false)
    {
        Spec = spec; Cls = cls; Heap = heap; Poly = poly;
        Name = (poly ? "poly " : "") + cls;
    }
    public HashSet<string> Classes() =>
        Poly ? Spec.Classes.Keys.Where(c => Spec.Ancestors(c).Contains(Cls)).ToHashSet() : [Cls];
    public override bool Contains(object v) => v is ObjRef r && Classes().Contains(r.Cls);
    public override List<object> Enumerate() =>
        Heap == null ? throw new UnevaluableException($"no objects of {Cls} in scope")
                     : Heap.Keys.Where(Contains).OrderBy(r => r.N).Cast<object>().ToList();
}

public sealed class PowerType : ZType
{
    public object Base { get; }
    public bool NonEmpty { get; }
    public PowerType(object b, bool nonEmpty = false, bool finiteOnly = false)
    {
        Base = b; NonEmpty = nonEmpty;
        Name = (finiteOnly ? "F" : "P") + (nonEmpty ? "1" : "") + " " + Z.Show(b);
    }
    public override bool Finite => Base is ZSet || Base is ZType { Finite: true };
    public override bool Contains(object v)
    {
        if (v is ZSeq) v = Z.AsRel(v);
        if (v is not ZSet s) return false;
        if (NonEmpty && s.Count == 0) return false;
        return s.All(x => Z.Member(x, Base));
    }
    public override List<object> Enumerate()
    {
        var elems = Z.AsSet(Base).Sorted();
        if (elems.Count > 12) throw new UnevaluableException($"power set of {elems.Count} elements is too large");
        var output = new List<object>();
        for (int r = NonEmpty ? 1 : 0; r <= elems.Count; r++)
            foreach (var c in Combinations(elems, r)) output.Add(new ZSet(c));
        return output;
    }
    static IEnumerable<List<object>> Combinations(List<object> xs, int r, int start = 0)
    {
        if (r == 0) { yield return []; yield break; }
        for (int i = start; i <= xs.Count - r; i++)
            foreach (var rest in Combinations(xs, r - 1, i + 1))
                yield return [xs[i], .. rest];
    }
}

public sealed class CrossType : ZType
{
    public List<object> Parts { get; }
    public CrossType(List<object> parts) { Parts = parts; Name = string.Join(" cross ", parts.Select(Z.Show)); }
    public override bool Finite => Parts.All(p => p is ZSet || p is ZType { Finite: true });
    public override bool Contains(object v) =>
        v is ZTuple t && t.Count == Parts.Count && t.Items.Zip(Parts).All(p => Z.Member(p.First, p.Second));
    public override List<object> Enumerate()
    {
        IEnumerable<List<object>> acc = [[]];
        foreach (var p in Parts)
        {
            var set = Z.AsSet(p).Sorted();
            acc = acc.SelectMany(prefix => set.Select(x => (List<object>)[.. prefix, x])).ToList();
        }
        return acc.Select(l => (object)new ZTuple(l.ToArray())).ToList();
    }
}

public sealed class FunType : ZType
{
    public string Arrow { get; }
    public object A { get; }
    public object B { get; }
    public FunType(string arrow, object a, object b) { Arrow = arrow; A = a; B = b; Name = $"{Z.Show(a)} {arrow} {Z.Show(b)}"; }
    public bool IsRelation => Arrow == "<->";
    public bool IsTotal => Arrow is "-->" or ">->" or "-->>" or ">->>";

    public override bool Contains(object v)
    {
        ZSet r;
        try { r = Z.AsRel(v); }
        catch (Exception e) when (e is UndefinedException or UnevaluableException) { return false; }
        if (!r.All(p => p is ZTuple { Count: 2 } t && Z.Member(t[0], A) && Z.Member(t[1], B))) return false;
        if (Arrow == "<->") return true;
        var dom = r.Select(p => ((ZTuple)p)[0]).ToList();
        if (dom.Distinct().Count() != dom.Count) return false; // not functional
        if (IsTotal)
        {
            if (A is IntType || !new ZSet(dom).Equals(Z.AsSet(A))) return false; // not total
        }
        if (Arrow is ">->" or ">+>" or ">->>")
        {
            var rng = r.Select(p => ((ZTuple)p)[1]).ToList();
            if (rng.Distinct().Count() != rng.Count) return false; // not injective
        }
        if (Arrow is "-->>" or ">->>")
        {
            if (!new ZSet(r.Select(p => ((ZTuple)p)[1])).Equals(Z.AsSet(B))) return false; // not surjective
        }
        return true;
    }
}

public sealed class SeqType : ZType
{
    public object Base { get; }
    public string SeqKind { get; }
    public SeqType(object b, string kind = "seq") { Base = b; SeqKind = kind; Name = $"{kind} {Z.Show(b)}"; }
    public override bool Contains(object v)
    {
        if (v is ZSet s)
        {
            var pairs = s.OfType<ZTuple>().Where(t => t.Count == 2 && t[0] is long).ToList();
            var dom = pairs.Select(t => (long)t[0]).Order().ToList();
            if (pairs.Count != s.Count || !dom.SequenceEqual(Enumerable.Range(1, s.Count).Select(i => (long)i))) return false;
            v = new ZSeq(pairs.OrderBy(t => (long)t[0]).Select(t => t[1]));
        }
        if (v is not ZSeq q) return false;
        if (SeqKind == "seq1" && q.Count == 0) return false;
        if (SeqKind == "iseq" && q.Distinct().Count() != q.Count) return false;
        return q.All(x => Z.Member(x, Base));
    }
}

/// <summary>Helpers over Z values.</summary>
public static class Z
{
    public static string Show(object? v) => v switch
    {
        null => "None",
        ZSeq s => "<" + string.Join(", ", s.Select(Show)) + ">",
        ZSet s => "{" + string.Join(", ", s.Select(Show).Order(StringComparer.Ordinal)) + "}",
        ZTuple { Count: 2 } t => $"{Show(t[0])} |-> {Show(t[1])}",
        ZTuple t => "(" + string.Join(", ", t.Items.Select(Show)) + ")",
        ZType t => t.Name,
        string s => "\"" + s + "\"",
        bool b => b ? "true" : "false",
        _ => v.ToString() ?? "",
    };

    public static ZSet AsRel(object v) => v switch
    {
        ZSeq s => new ZSet(s.Select((x, i) => (object)new ZTuple((long)(i + 1), x))),
        ZSet s => s,
        ZType t => throw new UnevaluableException($"cannot treat infinite set {t.Name} as a relation"),
        _ => throw new UndefinedException($"{Show(v)} is not a relation"),
    };

    public static ZSet AsSet(object v) => v switch
    {
        ZSet s => s,
        ZSeq => AsRel(v),
        ZType t => new ZSet(t.Enumerate()),
        _ => throw new UndefinedException($"{Show(v)} is not a set"),
    };

    public static bool Eq(object a, object b)
    {
        if ((a is ZSeq && b is ZSet) || (b is ZSeq && a is ZSet)) return AsRel(a).Equals(AsRel(b));
        if (a is ZType || b is ZType) return AsSet(a).Equals(AsSet(b));
        return a.Equals(b);
    }

    public static bool Member(object v, object s)
    {
        if (s is ZType t) return t.Contains(v);
        if (s is ZSeq) s = AsRel(s);
        if (s is ZSet set)
        {
            if (v is ZSeq) return set.Contains(v) || set.Any(x => Eq(v, x));
            return set.Contains(v);
        }
        throw new UndefinedException($"{Show(s)} is not a set");
    }

    public static ZSeq ToSeq(object v)
    {
        if (v is ZSeq s) return s;
        if (v is ZSet set)
        {
            var pairs = set.OfType<ZTuple>().Where(t => t.Count == 2 && t[0] is long).ToList();
            if (pairs.Count == set.Count && pairs.Select(t => (long)t[0]).Order().SequenceEqual(Enumerable.Range(1, set.Count).Select(i => (long)i)))
                return new ZSeq(pairs.OrderBy(t => (long)t[0]).Select(t => t[1]));
        }
        throw new UndefinedException($"{Show(v)} is not a sequence");
    }
}
