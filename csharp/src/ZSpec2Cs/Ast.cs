// AST for expressions and predicates. One node type covers both, like the tuples of the
// Python original: a kind, an optional string (operator or name), an optional number or
// boolean, child nodes (null where a part is absent) and, for binders, declarations.
namespace ZSpec2Cs;

/// <summary>A declaration item: a variable, or a schema included as S, S', Delta S or Xi S.</summary>
public abstract record Decl;
public sealed record VarDecl(string Name, Node Type) : Decl;
public sealed record InclDecl(string Mode, string Schema, bool Primed) : Decl;

public sealed class Node : IEquatable<Node>
{
    public string Kind { get; }
    public string? S { get; }
    public long Num { get; }
    public bool Bool { get; }
    public Node?[] Kids { get; }
    public Decl[] Decls { get; }

    Node(string kind, string? s = null, long num = 0, bool b = false, Node?[]? kids = null, Decl[]? decls = null)
    {
        Kind = kind; S = s; Num = num; Bool = b; Kids = kids ?? []; Decls = decls ?? [];
    }

    public Node? this[int i] => Kids[i];

    // -- constructors ------------------------------------------------------------------
    public static readonly Node True = new("bool", b: true);
    public static readonly Node False = new("bool", b: false);
    public static Node Name(string n) => new("name", n);
    public static Node Number(long n) => new("num", num: n);
    public static Node Boolean(bool b) => b ? True : False;
    public static Node And(Node a, Node b) => new("and", kids: [a, b]);
    public static Node Or(Node a, Node b) => new("or", kids: [a, b]);
    public static Node Implies(Node a, Node b) => new("implies", kids: [a, b]);
    public static Node Iff(Node a, Node b) => new("iff", kids: [a, b]);
    public static Node Not(Node a) => new("not", kids: [a]);
    public static Node Rel(string op, Node a, Node b) => new("rel", op, kids: [a, b]);
    public static Node Quant(string q, Decl[] decls, Node? cond, Node body) => new("quant", q, kids: [cond, body], decls: decls);
    public static Node SetComp(Decl[] decls, Node? cond, Node? term) => new("setcomp", kids: [cond, term], decls: decls);
    public static Node SetLit(Node[] items) => new("setlit", kids: items);
    public static Node SeqLit(Node[] items) => new("seqlit", kids: items);
    public static Node Tuple(Node[] items) => new("tuple", kids: items);
    public static Node Cross(Node[] items) => new("cross", kids: items);
    public static Node Bin(string op, Node a, Node b) => new("bin", op, kids: [a, b]);
    public static Node Prefix(string op, Node a) => new("prefix", op, kids: [a]);
    public static Node Neg(Node a) => new("neg", kids: [a]);
    public static Node Apply(Node f, Node arg) => new("apply", kids: [f, arg]);
    public static Node Image(Node r, Node s) => new("image", kids: [r, s]);
    public static Node Inverse(Node r) => new("inverse", kids: [r]);
    public static Node Arrow(string op, Node a, Node b) => new("arrow", op, kids: [a, b]);
    public static Node Ite(Node c, Node a, Node b) => new("ite", kids: [c, a, b]);
    public static Node SchemaRef(string n) => new("schemaref", n);

    /// <summary>Rebuild this node with other children and declarations (for renaming).</summary>
    public Node With(Node?[] kids, Decl[]? decls = null) => new(Kind, S, Num, Bool, kids, decls ?? Decls);

    public bool IsTrue => Kind == "bool" && Bool;

    // -- structural equality -----------------------------------------------------------
    public bool Equals(Node? o)
    {
        if (ReferenceEquals(this, o)) return true;
        if (o is null || Kind != o.Kind || S != o.S || Num != o.Num || Bool != o.Bool
            || Kids.Length != o.Kids.Length || Decls.Length != o.Decls.Length) return false;
        for (int i = 0; i < Kids.Length; i++)
            if (!Equals(Kids[i], o.Kids[i])) return false;
        for (int i = 0; i < Decls.Length; i++)
            if (!Decls[i].Equals(o.Decls[i])) return false;
        return true;
    }

    public override bool Equals(object? obj) => obj is Node n && Equals(n);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(Kind); h.Add(S); h.Add(Num); h.Add(Bool);
        foreach (var k in Kids) h.Add(k);
        return h.ToHashCode();
    }

    public override string ToString() => Unparse.Text(this);

    /// <summary>A debug dump that shows node kinds, e.g. (rel <= (name x) (name y)).</summary>
    public string Dump()
    {
        var parts = new List<string> { Kind };
        if (S != null) parts.Add(S);
        if (Kind == "num") parts.Add(Num.ToString());
        if (Kind == "bool") parts.Add(Bool ? "true" : "false");
        foreach (var d in Decls)
            parts.Add(d is VarDecl v ? $"[{v.Name} : {v.Type.Dump()}]" : $"[{((InclDecl)d).Schema}]");
        foreach (var k in Kids) parts.Add(k?.Dump() ?? "-");
        return "(" + string.Join(" ", parts) + ")";
    }
}
