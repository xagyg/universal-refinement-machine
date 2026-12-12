namespace ZSpec2Cs.Tests;

public class ParserEvalTests
{
    const string SpecText = """
        [P_]
        COLOR ::= red | green
        """;

    static bool Pred(string text, Dictionary<string, object>? b = null)
    {
        var spec = Spec.Load(SpecText);
        var p = new Parser(Lexer.Tokenize(text)).PredicateBlock();
        var universe = new Dictionary<string, List<object>> { ["P_"] = ["a", "b", "c"] };
        return Evaluator.Holds(p, new Env(spec, b ?? [], universe));
    }

    static ZSet F(params (long, string)[] pairs) => new(pairs.Select(p => (object)new ZTuple(p.Item1, p.Item2)));
    static ZSet S(params object[] xs) => new(xs);

    [Fact]
    public void SetsAndRelations()
    {
        var f = F((1, "red"), (2, "red"));
        Assert.True(Pred("{1, 2} union {3} = 1 .. 3"));
        Assert.True(Pred("#({1, 2, 3} \\ {2}) = 2"));
        Assert.True(Pred("dom f = {1, 2} and ran f = {red}", new() { ["f"] = f }));
        Assert.True(Pred("f ++ {2 |-> green} = {1 |-> red, 2 |-> green}", new() { ["f"] = f }));
        Assert.True(Pred("{1} <-| f = {2 |-> red}", new() { ["f"] = f }));
        Assert.True(Pred("f(| {1} |) = {red}", new() { ["f"] = f }));
        Assert.True(Pred("f~ = {red |-> 1}", new() { ["f"] = F((1, "red")) }));
        Assert.True(Pred("f in N -+> COLOR and not (f in N >+> COLOR) and not (f in N --> COLOR)", new() { ["f"] = f }));
    }

    [Fact]
    public void QuantifiersAndComprehension()
    {
        Assert.True(Pred("forall x : P_ @ x in s", new() { ["s"] = S("a", "b", "c") }));
        Assert.True(Pred("exists x : s | x /= a @ x = b", new() { ["s"] = S("a", "b"), ["a"] = "a", ["b"] = "b" }));
        Assert.True(Pred("exists1 x : 1 .. 5 @ x * x = 9"));
        Assert.True(Pred("{x : 1 .. 6 | x mod 2 = 0 @ x * 10} = {20, 40, 60}"));
        Assert.True(Pred("forall x : 1 .. 3\n@ x < 4"));
    }

    [Fact]
    public void Sequences()
    {
        var s = new ZSeq(["a", "b"]);
        Assert.True(Pred("s ^ <c> = <a, b, c> and head s = a and tail s = <b>",
            new() { ["s"] = s, ["a"] = "a", ["b"] = "b", ["c"] = "c" }));
        Assert.True(Pred("#s = 2 and s(2) = b and dom s = {1, 2} and s in seq P_", new() { ["s"] = s, ["b"] = "b" }));
        Assert.True(Pred("s in iseq P_ and not (<a, a> in iseq P_)", new() { ["s"] = s, ["a"] = "a" }));
    }

    [Fact]
    public void MultilineAndUndefined()
    {
        Assert.True(Pred("x = 1\ny = 2", new() { ["x"] = 1L, ["y"] = 2L }));
        Assert.True(Pred("x = 1 and\n  y = 2", new() { ["x"] = 1L, ["y"] = 2L }));
        Assert.False(Pred("f(3) = red", new() { ["f"] = F((1, "red")) })); // outside the domain: false
        Assert.True(Pred("(if x > 0 then x else -x) = 3", new() { ["x"] = -3L }));
        Assert.True(Pred("-7 div 2 = -4 and -7 mod 2 = 1"));
    }

    [Fact]
    public void NotEqualsIsSlashEqualsOnly()
    {
        Assert.True(Pred("x /= 2", new() { ["x"] = 1L }));
        var e = Assert.Throws<ZSyntaxException>(() => Pred("x != 2", new() { ["x"] = 1L }));
        Assert.Contains("'/='", e.Message);
        // a '!' right after a name makes it an output: r!=x is r! = x
        var p = new Parser(Lexer.Tokenize("r!=TRUE")).PredicateBlock();
        Assert.Equal(Node.Rel("=", Node.Name("r!"), Node.Name("TRUE")), p);
        Assert.True(Pred("r!=TRUE", new() { ["r!"] = true }));
        // ...but if the schema never declares r!, that was almost certainly meant as not-equals
        var u = Assert.Throws<ZSyntaxException>(() => Spec.Load("schema S { x : N; y : N | x!=y }"));
        Assert.Contains("x /=", u.Message);
        Assert.Contains("x!", u.Message);
        var ok = Spec.Load("schema S { r! : N | r!=1 }");
        Assert.True(ok.Schemas.ContainsKey("S"));
    }

    [Fact]
    public void BirthdayBookStructure()
    {
        var spec = Spec.LoadFile(Paths.Example("birthday_book.z"));
        Assert.Equal("BirthdayBook", spec.State!.Name);
        Assert.Equal("InitBirthdayBook", spec.Init!.Name);
        Assert.Equal(["RAddBirthday", "RFindBirthday", "RRemind"], spec.Operations.Select(o => o.Name));
        var add = spec.Schemas["RAddBirthday"];
        Assert.Subset(add.VarNames.ToHashSet(), new HashSet<string> { "known", "birthday'", "name?", "date?", "result!" });
    }

    [Fact]
    public void ClrValuesConvertBothWays()
    {
        Assert.Equal(S(1L, 2L), Interop.FromClr(new HashSet<int> { 1, 2 }));
        Assert.Equal(new ZSeq(["x", "y"]), Interop.FromClr(new List<string> { "x", "y" }));
        Assert.Equal(F((1, "red")), Interop.FromClr(new Dictionary<long, string> { [1] = "red" }));
        Assert.Equal(new ZTuple("a", 3L), Interop.FromClr(("a", 3)));
        var d = (Dictionary<string, long>)Interop.ToClr(new ZSet([new ZTuple("k", 5L)]), typeof(Dictionary<string, long>))!;
        Assert.Equal(5L, d["k"]);
        var set = (HashSet<int>)Interop.ToClr(S(1L, 2L), typeof(ISet<int>))!;
        Assert.True(set.SetEquals([1, 2]));
        Assert.Equal(["b", "a"], (List<string>)Interop.ToClr(new ZSeq(["b", "a"]), typeof(IReadOnlyList<string>))!);
    }

    /// <summary>A '>' that closes &lt;x?&gt; ends the conjunct; only a greater-than '>' continues.</summary>
    [Fact]
    public void SequenceLiteralAtLineEndEndsTheLine()
    {
        var spec = Spec.Load("""
            [ITEM]
            +-- Bag ---
            | items : seq ITEM
            | n : N
            +--
            +-- Add ---
            | Delta Bag
            | x? : ITEM
            |---
            | items' = items ^ <x?>
            | n' = n + 1
            | n >
            |   0
            | items' = <x?,
            |   x?> ^ items
            +--
            """);
        var got = Ast.Conjuncts(spec.Schemas["Add"].Pred).Select(c => Unparse.Text(c)).ToList();
        Assert.Equal(["items' = (items ^ <x?>)", "n' = (n + 1)", "n > 0", "items' = (<x?, x?> ^ items)"], got[^4..]);
    }
}
