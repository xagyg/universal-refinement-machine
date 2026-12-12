// AST for expressions and predicates. One node type covers both, like the tuples of the
// Python original: a kind, an optional string (operator or name), an optional number or
// boolean, child nodes (null where a part is absent) and, for binders, declarations.
namespace ZSpec2Cs;

/// <summary>A declaration item: a variable, a schema included as S, S', Delta S or Xi S, or
/// an Object-Z delta list.</summary>
public abstract record Decl;
public sealed record VarDecl(string Name, Node Type) : Decl;
public sealed record InclDecl(string Mode, string Schema, bool Primed) : Decl;
/// <summary>An Object-Z delta list, Delta(x, y): the state variables an operation may change.</summary>
public sealed record DeltaDecl(string[] Names) : Decl;

/// <summary>An Object-Z operation expression: an operation of the class, a promoted
/// operation a.Op, A and B, A [] B, a scope [D | P] @ Op, or a distributed and/[] over a set.</summary>
public abstract record OpExpr;
public sealed record OpRef(string Name) : OpExpr;
public sealed record OpPromote(Node Obj, string Op) : OpExpr;
public sealed record OpAnd(OpExpr Left, OpExpr Right) : OpExpr;
public sealed record OpChoice(OpExpr Left, OpExpr Right) : OpExpr;
/// <summary>A || B, A ||! B or A ;; B (Op is "||", "||!" or ";;").</summary>
public sealed record OpCompose(string Op, OpExpr Left, OpExpr Right) : OpExpr;
public sealed record OpScope(List<Decl> Decls, Node Pred, OpExpr Body) : OpExpr;
public sealed record OpDist(string Q, List<Decl> Decls, OpExpr Body) : OpExpr;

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
    /// <summary>A type constraint on a variable (used by the compiler): S is the name, [0] the type.</summary>
    public static Node TypeGoal(string name, Node type) => new("typegoal", name, kids: [type]);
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
    // Object-Z
    /// <summary>a.x (attribute; S is "x" or "x'" for after the operation).</summary>
    public static Node Dot(Node obj, string attr) => new("dot", attr, kids: [obj]);
    /// <summary>a.Op or a.INIT; Bool marks "only its precondition".</summary>
    public static Node Promote(Node obj, string op, bool pre = false) => new("promote", op, b: pre, kids: [obj]);
    /// <summary>A distributed operation: 'and x : S @ Op' (S is "and") or '[] x : S @ Op'.</summary>
    public static Node Dist(string q, Decl[] decls, Node body) => new("dist", q, kids: [body], decls: decls);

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
            parts.Add(d switch
            {
                VarDecl v => $"[{v.Name} : {v.Type.Dump()}]",
                InclDecl inc => $"[{inc.Schema}]",
                DeltaDecl dl => $"[Delta({string.Join(", ", dl.Names)})]",
                _ => "[?]",
            });
        foreach (var k in Kids) parts.Add(k?.Dump() ?? "-");
        return "(" + string.Join(" ", parts) + ")";
    }
}
