namespace ZSpec2Cs.Tests;

public class CheckerTests
{
    [Theory]
    [InlineData("birthday_book.z", "birthday_good.cs", true, null)]
    [InlineData("birthday_book.z", "birthday_bad.cs", false, "postcondition")]
    [InlineData("birthday_book.z", "birthday_invented_date.cs", false, "type")]
    [InlineData("birthday_book.z", "birthday_omits_found_date.cs", false, "postcondition")]
    [InlineData("guess.z", "guess_good.cs", true, null)]
    [InlineData("guess.z", "guess_enum.cs", true, null)]
    [InlineData("guess.z", "guess_string_bool.cs", false, "type")]
    [InlineData("guess.z", "guess_never_wins.cs", false, "postcondition")]
    [InlineData("guess_game.z", "guess_with_main.cs", true, null)]
    [InlineData("bounded_queue.z", "queue_good.cs", true, null)]
    [InlineData("bounded_queue.z", "queue_lifo.cs", false, "postcondition")]
    [InlineData("bounded_queue.z", "queue_strict.cs", false, "refusal")]
    // these bugs only show for large inputs (thousands, billions) or for 1.00
    [InlineData("numbers_to_words.z", "numbers_good.cs", true, null)]
    [InlineData("numbers_to_words.z", "numbers_no_and.cs", false, "postcondition")]
    [InlineData("numbers_to_words.z", "numbers_one_dollars.cs", false, "postcondition")]
    [InlineData("numbers_to_words.z", "numbers_no_billion.cs", false, "postcondition")]
    public void Examples(string spec, string impl, bool ok, string? kind)
    {
        var rep = Checker.CheckFile(Paths.Example(spec), Paths.Impl(impl), runs: 30, steps: 20);
        Assert.True(rep.Ok == ok, rep.Summary());
        if (kind != null) Assert.Equal(kind, rep.Failures[0].Kind);
    }

    static string WriteImpl(string code)
    {
        var p = Path.Combine(Paths.TempDir(), "Impl.cs");
        File.WriteAllText(p, code);
        return p;
    }

    [Fact]
    public void MissingMethod()
    {
        var p = WriteImpl("public class BirthdayBook { public Dictionary<string, object?> AbstractState() => new(); }");
        var rep = Checker.CheckFile(Paths.Example("birthday_book.z"), p);
        Assert.False(rep.Ok);
        Assert.Equal("interface", rep.Failures[0].Kind);
    }

    [Fact]
    public void CompileErrorsAreReported()
    {
        var p = WriteImpl("public class Game { public Game(long s) { int x = \"a\"; } }");
        var rep = Checker.CheckFile(Paths.Example("guess.z"), p);
        Assert.False(rep.Ok);
        Assert.Equal("compile", rep.Failures[0].Kind);
        Assert.Contains(rep.Failures[0].Failed!, l => l.Contains("CS0029"));
    }

    [Fact]
    public void TypeFailureExplainsGivenSets()
    {
        var rep = Checker.CheckFile(Paths.Example("birthday_book.z"), Paths.Impl("birthday_invented_date.cs"));
        var f = rep.Failures[0];
        Assert.Contains("'date'", f.Message);
        Assert.Contains("DATE", f.Message);
        Assert.Contains(f.Failed!, l => l.Contains("given set"));
    }

    [Fact]
    public void DeclaredBoolFreeType()
    {
        var text = File.ReadAllText(Paths.Example("guess.z")).Replace("RESULT ::=", "BOOL ::= TRUE | FALSE\n\nRESULT ::=");
        var spec = Path.Combine(Paths.TempDir(), "g.z");
        File.WriteAllText(spec, text);
        Assert.True(Checker.CheckFile(spec, Paths.Impl("guess_good.cs")).Ok);
        var rep = Checker.CheckFile(spec, Paths.Impl("guess_string_bool.cs"));
        Assert.False(rep.Ok);
        Assert.Contains(rep.Failures[0].Failed!, x => x.Contains("true"));
    }

    [Fact]
    public void FailureShowsExpectedValue()
    {
        // for a false 'x! = e' the report says what e evaluated to and what x! was
        var rep = Checker.CheckFile(Paths.Example("bounded_queue.z"), Paths.Impl("queue_lifo.cs"), runs: 30, steps: 20);
        var line = Assert.Single(rep.Failures[0].Failed!, l => l.StartsWith("expected x! = "));
        Assert.Contains(", but it is ", line);
        Assert.DoesNotContain("\"", line);   // Z notation: no quotes
    }

    [Fact]
    public void ExpectedValueInZNotation()
    {
        Assert.Equal("<ZERO, DOLLARS>", Checker.ZShow(new ZSeq(new object[] { "ZERO", "DOLLARS" })));
        Assert.Equal("TRUE", Checker.ZShow(true));
    }

    [Fact]
    public void ReportRoundTripsThroughJson()
    {
        var rep = Checker.CheckFile(Paths.Example("bounded_queue.z"), Paths.Impl("queue_lifo.cs"));
        var back = Report.FromJson(rep.ToJson());
        Assert.False(back.Ok);
        Assert.Equal(rep.Failures[0].Message, back.Failures[0].Message);
        Assert.Equal(rep.Stats!.StepsChecked, back.Stats!.StepsChecked);
    }
}
