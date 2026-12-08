namespace ZSpec2Cs.Tests;

/// <summary>Box schemas with and without the '|' sidebars, and the brace style.</summary>
public class BoxSyntaxTests
{
    const string Bare = """

        RESULT ::= tooLow | tooHigh | correct

        +- Game --
        secret:N
        guesses:N
        won:BOOL
        ---
        1<=secret<=100
        +-

        +- InitGame
        Game'
        s?:N
        ---
        1<=s?<=100
        secret'=s?
        guesses'=0
        won'=FALSE
        +-

        +- Guess -
        Delta Game
        g?:N
        r!:RESULT
        ---
        won=FALSE
        1<=g?<=100
        secret'=secret
        guesses'=guesses+1
        (g?<secret and r!=tooLow and won'=FALSE) or
        (g?>secret and r!=tooHigh and won'=FALSE) or
        (g?=secret and r!=correct and won'=TRUE)
        +-
        """;

    static string Summary(Spec spec)
    {
        static string Decls(Schema s) => string.Join("; ", s.Decls.Select(d => $"{d.Name}:{d.Type.Dump()}"));
        return string.Join("\n", new[]
        {
            Decls(spec.State!), spec.State!.Pred.Dump(), spec.Init!.Pred.Dump(),
        }.Concat(spec.Operations.Select(o => $"{o.Name} | {Decls(o)} | {o.Pred.Dump()}")));
    }

    static Spec Guess() => Spec.LoadFile(Paths.Example("guess.z"));

    static string Write(string text)
    {
        var p = Path.Combine(Paths.TempDir(), "g.z");
        File.WriteAllText(p, text);
        return p;
    }

    [Fact]
    public void BareBoxesMatchBarredBoxes() => Assert.Equal(Summary(Guess()), Summary(Spec.Load(Bare)));

    [Fact]
    public void BareSpecChecks() => Assert.True(Checker.CheckFile(Write(Bare), Paths.Impl("guess_good.cs")).Ok);

    [Fact]
    public void MixedStylesAndComments()
    {
        var spec = Spec.Load("""
            [ITEM]
            +-
            | capacity : N1
            ---
            capacity <= 5
            +-

            +-- Queue ---
            | items : seq ITEM   -- a comment
            |---
            -- a comment line in the predicate part
            #items <= capacity
            +---
            """);
        Assert.Equal("capacity", spec.Constants[0].Name);
        Assert.Equal(["items"], spec.Schemas["Queue"].VarNames);
    }

    [Fact]
    public void DoubleHyphenLineIsAComment()
    {
        var spec = Spec.Load("""
            +- S
            x : N
            --
            y : N
            ---
            x < y
            --
            +-
            """);
        Assert.Equal(["x", "y"], spec.Schemas["S"].VarNames);
    }

    [Fact]
    public void BraceStyleMatchesBoxStyle()
    {
        var braces = Spec.LoadFile(Paths.Example("guess_braces.z"));
        Assert.Equal(Summary(Guess()), Summary(braces));
        Assert.True(Checker.CheckFile(Paths.Example("guess_braces.z"), Paths.Impl("guess_good.cs")).Ok);
    }

    [Fact]
    public void BraceStyleWithSetBracesAndMixing()
    {
        var spec = Spec.Load("""
            [NAME, DATE]
            axdef {
              limit : N
              |
              limit = 3
            }

            +-- Book ---
            | known : P NAME
            | birthday : NAME -+> DATE
            |---
            | known = dom birthday
            | #known <= limit
            +---

            schema Remind {
              Xi Book
              today? : DATE
              cards! : P NAME
              ---
              cards! = {n : known | birthday(n) = today?}
              cards! subseteq {m : NAME |
                               m in known}
            }
            """);
        var r = spec.Schemas["Remind"];
        Assert.Subset(r.VarNames.ToHashSet(), new HashSet<string> { "cards!", "today?", "known'" });
        Assert.Equal("limit", spec.Constants[0].Name);
        Assert.Contains("setcomp", r.Pred.Dump());
    }

    [Fact]
    public void UnclosedBraceSchemaIsAnError() =>
        Assert.Throws<ZSyntaxException>(() => Spec.Load("schema S {\n  x : N\n"));

    [Fact]
    public void ClosingBraceAnywhereAndOneLineSchemas()
    {
        var oneLine = Spec.Load("""
            RESULT ::= tooLow | tooHigh | correct
            schema Game { secret : N; guesses : N; won : BOOL --- 1 <= secret <= 100 }
            schema InitGame { Game'; s? : N | 1 <= s? <= 100
              secret' = s?; guesses' = 0; won' = FALSE }
            schema Guess { Delta Game; g? : N; r! : RESULT
              ---
              won = FALSE; 1 <= g? <= 100; secret' = secret; guesses' = guesses + 1
              (g? < secret and r! = tooLow and won' = FALSE) or
              (g? > secret and r! = tooHigh and won' = FALSE) or
              (g? = secret and r! = correct and won' = TRUE) }
            """);
        Assert.Equal(Summary(Guess()), Summary(oneLine));
    }

    [Fact]
    public void SetBracesBeforeClosingBrace()
    {
        var spec = Spec.Load("""
            [NAME]
            schema S { known : P NAME; seen : P NAME
              --- seen = {n : known | n in known} }
            """);
        Assert.Contains("setcomp", spec.Schemas["S"].Pred.Dump());
    }

    [Fact]
    public void TextAfterClosingBraceIsAnError() =>
        Assert.Throws<ZSyntaxException>(() => Spec.Load("schema S { x : N } y"));

    [Fact]
    public void BarDividerInBraceSchemas()
    {
        var spec = Spec.Load("""
            [NAME]
            schema Point { x : N; y : N | x <= y }
            schema Multi {
              known : P NAME
              f : NAME -+> N
              |
              forall n : known | n in dom f @ f(n) > 0
              known = {n : NAME | n in dom f}
            }
            schema Q { s : P N | exists x : s | x > 1 @ x < 5 }
            """);
        var point = spec.Schemas["Point"];
        Assert.Equal(["x", "y"], point.VarNames);
        Assert.Equal(Node.Rel("<=", Node.Name("x"), Node.Name("y")), point.Pred);
        var multi = spec.Schemas["Multi"];
        Assert.Equal(["known", "f"], multi.VarNames);
        Assert.Equal("quant", multi.Pred[0]!.Kind);
        Assert.Equal("setcomp", multi.Pred[1]![1]!.Kind);
        var q = spec.Schemas["Q"];
        Assert.Equal(["s"], q.VarNames);
        Assert.Equal("quant", q.Pred.Kind);
    }

    [Fact]
    public void BarInsideDeclarationBracketsIsNotADivider()
    {
        var s = Spec.Load("schema S { x : {n : N | n < 5} | x > 1 }").Schemas["S"];
        Assert.Equal(["x"], s.VarNames);
        Assert.Equal("rel", s.Pred.Kind);
    }

    [Fact]
    public void BarDividerAtLineStart()
    {
        var s = Spec.Load("schema S {\n  x : N\n  | x > 1\n}").Schemas["S"];
        Assert.Equal(["x"], s.VarNames);
        Assert.Equal("rel", s.Pred.Kind);
    }

    [Fact]
    public void WhereIsNotADivider() =>
        Assert.Throws<ZSyntaxException>(() => Spec.Load("schema S { x : N where x > 1 }"));

    [Fact]
    public void WindowsLineEndings()
    {
        var crlf = File.ReadAllText(Paths.Example("guess.z")).Replace("\r\n", "\n").Replace("\n", "\r\n");
        Assert.Equal(Summary(Guess()), Summary(Spec.Load(crlf)));
    }
}
