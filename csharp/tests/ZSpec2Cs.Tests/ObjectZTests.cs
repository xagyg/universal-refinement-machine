// Object-Z dialect: class parsing and the class model (docs/object-z.md, steps 1-2), and
// objects with the heap-based checker (steps 3-4).
namespace ZSpec2Cs.Tests;

public class ObjectZTests
{
    static Spec Oz(string text) => Spec.Load(text, "objectz");

    static List<string> Names(IEnumerable<(string Name, Node Type)> decls) => decls.Select(d => d.Name).ToList();

    // -- the regression gate: one class with no references is plain Z ------------------

    [Fact]
    public void QueueClassMatchesBoundedQueue()
    {
        var z = Spec.LoadFile(Paths.Example("bounded_queue.z"));
        var o = Spec.LoadFile(Paths.Example("queue.oz"));
        Assert.Equal("objectz", o.Dialect);
        Assert.Equal("Queue", o.System);
        Assert.Equal(z.State!.Name, o.State!.Name);
        Assert.Equal(z.State.Decls, o.State.Decls);
        Assert.Equal(z.State.Pred, o.State.Pred);
        Assert.Equal(z.Given, o.Given);
        Assert.Equal(z.Constants, o.Constants);
        Assert.Equal(z.Operations.Select(s => s.Name), o.Operations.Select(s => s.Name));
        foreach (var (a, b) in o.Operations.Zip(z.Operations))
        {
            Assert.Equal(Names(b.Decls).Order(), Names(a.Decls).Order());
            Assert.Equal(b.Inputs, a.Inputs);
            Assert.Equal(b.Outputs, a.Outputs);
        }
        Assert.Equal(Names(z.Init!.Decls).Order(), Names(o.Init!.Decls).Order());
    }

    [Theory]
    [InlineData("queue_good.cs", true, null)]
    [InlineData("queue_lifo.cs", false, "postcondition")]
    [InlineData("queue_strict.cs", false, "refusal")]
    public void QueueClassChecksLikeBoundedQueue(string impl, bool ok, string? kind)
    {
        foreach (var spec in new[] { "bounded_queue.z", "queue.oz" })
        {
            var rep = Checker.CheckFile(Paths.Example(spec), Paths.Impl(impl), runs: 30, steps: 20);
            Assert.True(rep.Ok == ok, spec + ": " + rep.Summary());
            if (kind != null) Assert.Equal(kind, rep.Failures[0].Kind);
        }
    }

    // -- dialect selection ------------------------------------------------------------

    [Fact]
    public void ClassNeedsTheObjectZDialect()
    {
        string text = File.ReadAllText(Paths.Example("queue.oz"));
        var e = Assert.Throws<ZSyntaxException>(() => Spec.Load(text));
        Assert.Contains("dialect objectz", e.Message);
        Assert.Equal("Queue", Spec.Load(text, "objectz").State!.Name);
    }

    [Fact]
    public void DialectFlagOverridesExtension()
    {
        var p = Path.Combine(Paths.TempDir(), "q.z");
        File.WriteAllText(p, File.ReadAllText(Paths.Example("queue.oz")));
        Assert.Equal("Queue", Spec.LoadFile(p, "objectz").System);
    }

    [Theory]
    [InlineData("bounded_queue.z")]
    [InlineData("birthday_book.z")]
    [InlineData("guess_braces.z")]
    public void PlainZStillLoadsInObjectZDialect(string name)
    {
        var z = Spec.LoadFile(Paths.Example(name));
        var o = Spec.LoadFile(Paths.Example(name), "objectz");
        Assert.Equal(z.Operations.Select(s => s.Name), o.Operations.Select(s => s.Name));
    }

    [Fact]
    public void ClassWordsAreNamesInPlainZ() =>
        Assert.Equal(["state", "op", "visible"], Spec.Load("schema S { state : N; op : N; visible : N }").Schemas["S"].VarNames);

    [Fact]
    public void DeltaListOutsideAClass()
    {
        var e = Assert.Throws<ZSyntaxException>(() => Spec.Load("schema S { x : N }\nschema T { Delta(x) | x' = x }"));
        Assert.Contains("belongs in an operation", e.Message);
    }

    // -- the class model --------------------------------------------------------------

    const string Counter = """

        class Counter {
          visible (n, INIT, Inc, Get)
          state { n : N; hits : N }
          INIT { n = 0; hits = 0 }
          op Inc { Delta(n, hits) | n' = n + 1; hits' = hits + 1 }
          op Reset { Delta(n) | n' = 0 }
          op Get { v! : N | v! = n }
        }

        """;

    static void Throws(string text, string fragment)
    {
        var e = Assert.Throws<ZSyntaxException>(() => Oz(text));
        Assert.Contains(fragment, e.Message);
    }

    [Fact]
    public void DeltaListFramesTheRest()
    {
        var spec = Oz(Counter);
        Assert.Equal(["Inc", "Get"], spec.Operations.Select(o => o.Name)); // Reset is not visible
        string reset = spec.Classes["Counter"].OpSchemas["Reset"].Pred.ToString();
        Assert.Contains("hits' = hits", reset);
        Assert.DoesNotContain("n' = n ", reset + " ");
        string get = spec.Operations[1].Pred.ToString();
        Assert.Contains("n' = n", get);
        Assert.Contains("hits' = hits", get);
    }

    [Fact]
    public void InitIsOverThePrimedState()
    {
        var spec = Oz(Counter);
        Assert.Equal(["n'", "hits'"], Names(spec.Init!.Decls));
        Assert.Contains("n' = 0", spec.Init.Pred.ToString());
    }

    [Fact]
    public void InitInputsBecomeConstructorInputs()
    {
        var spec = Oz("class G { state { s : N } INIT { s? : N | 1 <= s? <= 9; s = s? } }");
        Assert.Equal(["s?"], Names(spec.Init!.Inputs));
    }

    [Fact]
    public void InitMayDeclareOnlyInputs() => Throws("class G { state { s : N } INIT { t : N | s = t } }", "only inputs");

    [Fact]
    public void DeltaMustNamePrimaryState() => Throws("class C { state { n : N } op Bad { Delta(m) | true } }", "not a state variable");

    [Fact]
    public void SecondaryVariablesAreNotFramed()
    {
        var spec = Oz("""
            class Box {
              state {
                w : N
                Delta
                area : N
                ---
                area = w * w
              }
              INIT { w = 0 }
              op Grow { Delta(w) | w' = w + 1 }
            }
            """);
        var cls = spec.Classes["Box"];
        Assert.Equal(["area"], Names(cls.Secondary));
        Assert.DoesNotContain("area' = area", cls.OpSchemas["Grow"].Pred.ToString());
        Throws("class B { state {\n w : N\n Delta\n a : N\n }\n op G { Delta(a) | a' = 1 } }", "secondary");
    }

    [Fact]
    public void VisibleMustNameSomethingReal() => Throws("class C { visible (Nope) state { n : N } }", "doesn't define");

    [Fact]
    public void InheritanceMergesAndConjoins()
    {
        var spec = Oz(Counter + """
            class Bounded {
              inherit Counter
              visible (n, INIT, Inc, Get)
              state { | n <= 3 }
              op Inc { | n < 3 }
            }
            """);
        var cls = spec.Classes["Bounded"];
        Assert.Equal("Bounded", spec.System);
        Assert.Equal(["n", "hits"], Names(cls.Primary));
        string inc = cls.OpSchemas["Inc"].Pred.ToString();
        Assert.Contains("n' = (n + 1)", inc); // the parent's predicate ...
        Assert.Contains("n < 3", inc);        // ... and the child's, conjoined
        Assert.Contains("n <= 3", cls.State!.Pred.ToString());
        Assert.Equal(["hits", "n"], cls.Ops["Inc"].Delta.Order());
    }

    [Fact]
    public void InheritanceWithRenaming()
    {
        var cls = Oz(Counter + "class Tally { inherit Counter[count/n, Bump/Inc] }").Classes["Tally"];
        Assert.Equal(["count", "hits"], Names(cls.Primary));
        Assert.True(cls.Ops.ContainsKey("Bump"));
        Assert.False(cls.Ops.ContainsKey("Inc"));
        Assert.Equal(["count", "hits"], cls.Ops["Bump"].Delta.Order());
        Throws(Counter + "class T { inherit Counter[a/zzz] }", "nothing called");
    }

    [Fact]
    public void ParentMustComeFirst() => Throws("class A { inherit B }\nclass B { state { n : N } }", "not a class defined above");

    [Fact]
    public void SystemAnnotationPicksTheClass()
    {
        var spec = Oz(Counter + "class Other { state { m : N } INIT { m = 1 } }\n%% system: Counter");
        Assert.Equal("Counter", spec.System);
        Assert.Equal("Counter", spec.State!.Name);
        Assert.Equal("Other", Oz(Counter + "class Other { state { m : N } }").System);
    }

    [Fact]
    public void OperationExpressionsOverTheClass()
    {
        var cls = Oz(Counter.TrimEnd().TrimEnd('}') + "  IncOrGet == Inc or Get\n}\n").Classes["Counter"];
        var names = Names(cls.OpSchemas["IncOrGet"].Decls);
        Assert.Contains("v!", names);
        Assert.Contains("n'", names);
    }

    const string Pipe = """

        class Pipe {
          state { n : N }
          INIT { n = 0 }
          op Put { Delta(n); x? : N | n' = x? }
          op Out { x! : N | x! = n }
          op Bump { Delta(n) | n' = n + 1 }
          op Give { Delta(n); x! : N | x! = n; n' = 0 }

        """;

    static (List<string> Decls, string Pred) PipeOp(string expr)
    {
        var sch = Oz(Pipe + $"  Op == {expr}\n}}\n").Classes["Pipe"].OpSchemas["Op"];
        return (sch.Decls.Select(d => d.Name).Where(n => n is not "n" and not "n'").ToList(), Unparse.Text(sch.Pred));
    }

    [Fact]
    public void ParallelPassesAndHidesTheValue()
    {
        var (decls, pred) = PipeOp("Out || Put");
        Assert.Empty(decls);
        Assert.Equal("n' = n", pred);
    }

    [Fact]
    public void ParallelBangKeepsTheOutput()
    {
        var (decls, pred) = PipeOp("Out ||! Put");
        Assert.Equal(["x!"], decls);
        Assert.Equal("(x! = n and n' = x!)", pred);
    }

    [Fact]
    public void SequenceGoesThroughTheMiddleState()
    {
        Assert.Equal("n' = ((n + 1) + 1)", PipeOp("Bump ;; Bump").Pred);
        Assert.Equal("(x! = (n + 1) and n' = (n + 1))", PipeOp("Bump ;; Out").Pred);
        Assert.Equal("n' = n", PipeOp("Give ;; Put").Pred);
    }

    [Fact]
    public void OperatorBinding()
    {
        // and, then || and ||!, then [], then ;; : (Bump [] Out) ;; Bump
        var (decls, pred) = PipeOp("Bump [] Out ;; Bump");
        Assert.Equal(["x!"], decls);
        Assert.StartsWith("(exists n'' : N @ ((n'' = (n + 1) or (x! = n and n'' = n))", pred);
    }

    [Fact]
    public void DistributedSequenceNotSupportedYet() =>
        Throws(Counter + "class Many { state { cs : F own Counter } INIT { cs = {} } All == ;; c : cs @ c.Inc }", "not supported yet");

    [Fact]
    public void SequenceOfPromotionsNotSupportedYet() =>
        Throws(Counter + "class Pair { state { a : own Counter } INIT { a.INIT } Two == a.Inc ;; a.Inc }", "not supported yet");

    [Fact]
    public void ChoiceKeepsEachSideFramed()
    {
        var spec = Oz(Counter.TrimEnd().TrimEnd('}') + "  IncOrReset == Inc [] Reset\n}\n");
        // Reset leaves hits, which Inc may change
        Assert.Contains("hits' = hits", Unparse.Text(spec.Classes["Counter"].OpSchemas["IncOrReset"].Pred));
    }

    [Fact]
    public void ClassPartsCanBeOneLiners()
    {
        var spec = Oz("[T]\nclass S { state { xs : seq T | #xs <= 2 } INIT { xs = <> } " +
                      "op Push { Delta(xs); x? : T | #xs < 2; xs' = xs ^ <x?> } }");
        Assert.Equal(["Push"], spec.Operations.Select(o => o.Name));
    }

    [Fact]
    public void GenericClassParametersAreGivenSets() =>
        Assert.Contains("X", Oz("class Stack[X] { state { xs : seq X } INIT { xs = <> } }").Given);

    [Fact]
    public void BoxClassesPointToTheBraceForm()
    {
        const string box = "+== Account ===\n| visible (bal)\n+==";
        Throws(box, "brace form: class Name");
        var e = Assert.Throws<ZSyntaxException>(() => Spec.Load(box));
        Assert.Contains("in a .oz file", e.Message);
    }

    [Fact]
    public void BoxSchemasStillWorkInObjectZFiles() =>
        Assert.Equal(["x"], Oz("+-- Pt ---\n| x : N\n+--\nclass C { state { Pt } INIT { x = 0 } }").State!.VarNames);

    // -- objects (docs/object-z.md, steps 3-4) ------------------------------------------

    [Theory]
    [InlineData("bank_good.cs", true, null)]
    [InlineData("bank_partial_transfer.cs", false, "refusal")]
    [InlineData("bank_pay_some.cs", false, "postcondition")]
    [InlineData("bank_bonus.cs", false, "frame")]
    [InlineData("bank_shared_vault.cs", false, "containment")]
    [InlineData("bank_no_limit.cs", false, "postcondition")]
    public void Bank(string impl, bool ok, string? kind)
    {
        var rep = Checker.CheckFile(Paths.Example("bank.oz"), Paths.Impl(impl), runs: 30, steps: 20);
        Assert.True(rep.Ok == ok, rep.Summary());
        if (kind != null) Assert.Equal(kind, rep.Failures[0].Kind);
    }

    [Fact]
    public void BankChecksEachClassThenTheSystem()
    {
        var rep = Checker.CheckFile(Paths.Example("bank.oz"), Paths.Impl("bank_good.cs"), runs: 15, steps: 20);
        Assert.Equal(["Account", "Savings", "Bank"], rep.ClassStats!.Keys.ToList());
        Assert.True(rep.ClassStats["Bank"].Calls["Transfer"] > rep.ClassStats["Bank"].Refusals["Transfer"]);
    }

    [Fact]
    public void SavingsFailureIsFoundInItsOwnClass()
    {
        var rep = Checker.CheckFile(Paths.Example("bank.oz"), Paths.Impl("bank_no_limit.cs"), runs: 30, steps: 20);
        Assert.Equal("Savings.Withdraw", rep.Failures[0].Operation);
    }

    [Fact]
    public void PromotionBringsInInputs()
    {
        var spec = Spec.LoadFile(Paths.Example("bank.oz"));
        var ops = spec.Operations.ToDictionary(o => o.Name);
        Assert.Equal(["from?", "to?", "amt?"], ops["Transfer"].Inputs.Select(i => i.Name));
        Assert.Equal(["amt?"], ops["PayAll"].Inputs.Select(i => i.Name));
        Assert.Equal(["Account"], spec.Classes["Savings"].Parents);
    }

    [Fact]
    public void PromotingAnInvisibleOperation() =>
        Throws(Counter + "class Pair { state { c : own Counter } INIT { c.INIT } Clear == c.Reset }", "not visible");

    [Fact]
    public void PromotionNeedsAnObject() =>
        Throws(Counter + "class Pair { state { n : N } Go == n.Inc }", "can't tell the class");

    [Fact]
    public void TypeModifiersParse()
    {
        var spec = Oz(Counter + "class Pair { state { a : own Counter; bs : F poly Counter } INIT { a.INIT; bs = {} } }");
        var types = spec.Classes["Pair"].Primary.ToDictionary(d => d.Name, d => Unparse.Text(d.Type));
        Assert.Equal("own Counter", types["a"]);
        Assert.Equal("F poly Counter", types["bs"]);
    }

    [Fact]
    public void ObjectWordsAreNamesInPlainZ() =>
        Assert.Equal(["own", "poly"], Spec.Load("schema S { own : N; poly : N | own < poly }").Schemas["S"].VarNames);

    [Fact]
    public void GeneratorDescribesEveryClass()
    {
        var spec = Spec.LoadFile(Paths.Example("bank.oz"));
        var text = Generator.InterfaceText(spec);
        Assert.Contains("public class Savings : Account", text);
        Assert.Contains("public void Transfer(Account from, Account to, long amt)", text);
        Assert.Contains("Bank.Transfer", Generator.PreconditionNotes(spec));
    }

    // -- shapes.oz: inheritance, a redefined operation, poly, ||, ||! and ;; ---------------

    [Theory]
    [InlineData("shapes_good.cs", true, null, null)]
    [InlineData("shapes_pinned_slides.cs", false, "postcondition", "Pinned.")]
    [InlineData("shapes_hop_once.cs", false, "postcondition", "Shape.Hop")]
    [InlineData("shapes_square_overgrows.cs", false, "invariant", "Square.Grow")]
    [InlineData("shapes_move_all_partial.cs", false, "refusal", "Canvas.MoveAll")]
    [InlineData("shapes_diagonal_swapped.cs", false, "postcondition", "Shape.Diagonal")]
    public void Shapes(string impl, bool ok, string? kind, string? op)
    {
        var rep = Checker.CheckFile(Paths.Example("shapes.oz"), Paths.Impl(impl), runs: 30, steps: 20);
        Assert.True(rep.Ok == ok, rep.Summary());
        if (kind == null) return;
        Assert.Equal(kind, rep.Failures[0].Kind);
        Assert.StartsWith(op!, rep.Failures[0].Operation);
    }

    [Fact]
    public void RedefinedOperationIsConjoined()
    {
        var spec = Spec.LoadFile(Paths.Example("shapes.oz"));
        Assert.Contains("dx? = 0", Unparse.Text(spec.Classes["Pinned"].OpSchemas["Move"].Pred));
        // Hop, inherited, uses Pinned's Move
        Assert.Contains("dx? = 0", Unparse.Text(spec.Classes["Pinned"].OpSchemas["Hop"].Pred));
    }

    [Fact]
    public void InterfaceListsEveryMissingClass()
    {
        var src = File.ReadAllText(Paths.Impl("shapes_good.cs"))
            .Replace("Circle", "Round")
            .Replace("public class Pinned : Shape", "public class Pinned")
            .Replace("public override bool CanMove(long dx, long dy) => dx == 0;", "");
        var path = Path.Combine(Paths.TempDir(), "shapes_missing.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, src);
        var rep = Checker.CheckFile(Paths.Example("shapes.oz"), path, runs: 5, steps: 5);
        var messages = rep.Failures.Select(f => f.Message).ToList();
        Assert.Contains("the implementation has no class Circle", messages);
        Assert.Contains(messages, m => m.Contains("Pinned must inherit from Shape"));
        Assert.All(rep.Failures, f => Assert.Equal("interface", f.Kind));
    }
}
