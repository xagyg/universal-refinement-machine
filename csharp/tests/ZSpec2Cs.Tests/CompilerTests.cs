using System.Reflection;

namespace ZSpec2Cs.Tests;

/// <summary>The deterministic compiler (--backend compile): every example compiles completely
/// and conforms; what it can't translate is reported and handed to the fallback LLM.</summary>
public class CompilerTests
{
    public static TheoryData<string> Examples() =>
    [
        "bank.oz", "birthday_book.z", "bounded_queue.z", "guess.z", "guess_braces.z", "guess_game.z",
        "numbers_to_words.z", "queue.oz", "shapes.oz",
    ];

    static Spec Load(string path) => Spec.Load(File.ReadAllText(path), Spec.DialectFor(path, null));

    static Assembly Build(CompileResult r) => ImplLoader.Compile([("Compiled.cs", r.Code)]);

    static object? Call(object target, string method, params object[] args)
    {
        try { return target.GetType().GetMethod(method)!.Invoke(target, args); }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }

    static object New(Assembly asm, string type) => Activator.CreateInstance(asm.GetType(type)!)!;

    [Theory]
    [MemberData(nameof(Examples))]
    public void ExamplesCompileCompletelyAndConform(string name)
    {
        var path = Paths.Example(name);
        var result = Compiler.CompileFile(path);
        Assert.True(result.Complete, result.Summary());
        var asm = Build(result);
        foreach (int seed in new[] { 0, 1, 2 })
        {
            var rep = Checker.Check(Load(path), asm, runs: 30, steps: 20, seed: seed);
            Assert.True(rep.Ok, rep.Summary());
        }
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void OutputIsDeterministic(string name) =>
        Assert.Equal(Compiler.CompileFile(Paths.Example(name)).Code, Compiler.CompileFile(Paths.Example(name)).Code);

    [Fact]
    public void NumbersToWordsReadsLikeTheSpec()
    {
        var result = Compiler.CompileFile(Paths.Example("numbers_to_words.z"));
        var p = New(Build(result), "Printer");
        var words = (Dictionary<string, object?>)Call(p, "Convert", 12665L)!;
        Assert.Equal("ONE HUNDRED AND TWENTY SIX DOLLARS AND SIXTY FIVE CENTS".Split(' '),
                     ((IEnumerable<object>)words["words"]!).Cast<string>());
        words = (Dictionary<string, object?>)Call(p, "Convert", 100000500L)!;
        Assert.Equal(["ONE", "MILLION", "AND", "FIVE"], ((IEnumerable<object>)words["words"]!).Cast<string>().Take(4));
        Assert.Equal(2L, ((Dictionary<string, object?>)Call(p, "AbstractState")!)["printed"]);
        var e = Assert.ThrowsAny<Exception>(() => Call(p, "Convert", 100000000000000L));
        Assert.Equal("PreconditionException", e.GetType().Name);
        Assert.Equal(2L, ((Dictionary<string, object?>)Call(p, "AbstractState")!)["printed"]);  // a refusal changes nothing
        Assert.DoesNotContain("NotImplementedException", result.Code);  // no LLM involved: no stubs
    }

    const string Search = """
        [ITEM]

        +-- Bag ---
        | items : seq ITEM
        | total : N
        +--

        +-- InitBag ---
        | Bag'
        |---
        | items' = <>
        +--

        -- exists with an equation for its variable (one-point), and a choice from a set.
        -- (The checker takes a precondition only from conjuncts without outputs, so the
        -- preconditions are written out.)
        +-- Root ---
        | Xi Bag
        | x? : N
        | r! : N
        |---
        | x? in {k : 0 .. 10 @ k * k}
        | exists k : 0 .. 10 @ k * k = x? and r! = k
        +--

        +-- Pick ---
        | Xi Bag
        | e! : ITEM
        |---
        | items /= <>
        | e! in ran items
        +--

        +-- Add ---
        | Delta Bag
        | x? : ITEM
        | big? : BOOL
        |---
        | big? = TRUE => total' = total + 10
        | big? = FALSE => total' = total + 1
        | items' = items ^ <x?>
        +--
        """;

    [Fact]
    public void ExistsChoiceImpliesAndDefaults()
    {
        var spec = Spec.Load(Search, "z");
        var result = Compiler.CompileSpec(spec);
        Assert.True(result.Complete, result.Summary());
        Assert.Contains(result.Notes, n => n.Contains("total'"));  // total' starts at 0 in InitBag
        var asm = Build(result);
        var rep = Checker.Check(spec, asm, runs: 30, steps: 20);
        Assert.True(rep.Ok, rep.Summary());
        var b = New(asm, "Bag");
        Assert.Equal(7L, ((Dictionary<string, object?>)Call(b, "Root", 49L)!)["r"]);
        Assert.Equal("PreconditionException", Assert.ThrowsAny<Exception>(() => Call(b, "Root", 50L)).GetType().Name);
        Assert.Equal("PreconditionException", Assert.ThrowsAny<Exception>(() => Call(b, "Pick")).GetType().Name);
    }

    const string Solve = """
        +-- Count ---
        | n : N
        +--

        +-- InitCount ---
        | Count'
        |---
        | n' = 0
        +--

        +-- Up ---
        | Delta Count
        | x? : N
        |---
        | n' = n + x?
        +--

        -- n' is fixed by an equation it is not alone in (the checker takes the precondition
        -- only from conjuncts without n', so n > 0 is written out)
        +-- Down ---
        | Delta Count
        |---
        | n > 0
        | n' + 1 = n
        +--

        -- k from 3 * k = x?, not by trying 0 .. 2000
        +-- Third ---
        | Xi Count
        | x? : N
        | t! : N
        |---
        | x? in {k : 0 .. 2000 @ 3 * k}
        | exists k : 0 .. 2000 @ 3 * k = x? and t! = k
        +--

        -- the comprehension is tested by solving 2 * k + 1 = x?, not by building it
        +-- Odd ---
        | Xi Count
        | x? : N
        | ok! : N
        |---
        | x? in {k : 0 .. 2000 @ 2 * k + 1}
        | ok! = 1
        +--
        """;

    [Fact]
    public void EquationsAreSolvedInsteadOfSearched()
    {
        var spec = Spec.Load(Solve);
        var result = Compiler.CompileSpec(spec);
        Assert.True(result.Complete, result.Summary());
        var plans = result.Code[..result.Code.IndexOf("class ZNoCase")];  // the code before the runtime
        Assert.DoesNotContain("Zrt.Choices", plans);  // no search over 0 .. 2000...
        Assert.DoesNotContain("Zrt.Range", plans);  // ...and no comprehension built
        Assert.Contains("long n_new = this.n - 1L;", plans);
        Assert.DoesNotContain("n_new + 1L == this.n", plans);  // exact: no test needed
        var asm = Build(result);
        var rep = Checker.Check(spec, asm, runs: 30, steps: 20);
        Assert.True(rep.Ok, rep.Summary());
        var c = New(asm, "Count");
        Call(c, "Up", 10L);
        Call(c, "Down");
        Assert.Equal(9L, ((Dictionary<string, object?>)Call(c, "AbstractState")!)["n"]);
        Assert.Equal(4L, ((Dictionary<string, object?>)Call(c, "Third", 12L)!)["t"]);
        Assert.Equal("PreconditionException", Assert.ThrowsAny<Exception>(() => Call(c, "Third", 13L)).GetType().Name);
        Assert.Equal("PreconditionException", Assert.ThrowsAny<Exception>(() => Call(c, "Third", 3L * 2001)).GetType().Name);
        Assert.Equal(1L, ((Dictionary<string, object?>)Call(c, "Odd", 7L)!)["ok"]);
        Assert.Equal("PreconditionException", Assert.ThrowsAny<Exception>(() => Call(c, "Odd", 8L)).GetType().Name);
        Assert.Equal("PreconditionException", Assert.ThrowsAny<Exception>(() => Call(New(asm, "Count"), "Down")).GetType().Name);
    }

    [Fact]
    public void SquaresUseAWholeSquareRoot()
    {
        var code = Compiler.CompileSpec(Spec.Load(Search, "z")).Code;
        var root = code[code.IndexOf("ZPlan PlanRoot(")..];
        root = root[..root.IndexOf("\n    }")];
        Assert.Contains("Zrt.Isqrt(x)", root);
        Assert.DoesNotContain("foreach", root);
    }

    const string Property = """
        +-- Counter ---
        | n : N
        +--

        +-- InitCounter ---
        | Counter'
        |---
        | n' = 0
        +--

        +-- Step ---
        | Delta Counter
        |---
        | n' = n + 1
        +--

        -- only a property of the output: some number above n
        +-- Bigger ---
        | Delta Counter
        | x! : N
        |---
        | x! > n
        | n' = x!
        +--
        """;

    const string GoodBigger = """
        public class PreconditionException(string message) : Exception(message);

        public class Counter
        {
            long n;
            public Dictionary<string, object?> AbstractState() => new() { ["n"] = n };
            public void Step() => n++;
            public Dictionary<string, object?> Bigger() { n++; return new() { ["x"] = n }; }
        }
        """;

    [Fact]
    public void UntranslatablePartsAreReportedAndStubbed()
    {
        var result = Compiler.CompileSpec(Spec.Load(Property, "z"));
        Assert.False(result.Complete);
        Assert.Equal(["Step"], result.Translated);
        var gap = Assert.Single(result.Gaps);
        Assert.Equal("Bigger", gap.Where);
        Assert.Contains("x!", gap.Reason);
        Assert.Contains(gap.Conjuncts, c => c.Contains("x! > n"));
        var c = New(Build(result), "Counter");
        Call(c, "Step");
        Assert.Equal(1L, ((Dictionary<string, object?>)Call(c, "AbstractState")!)["n"]);
        Assert.Throws<NotImplementedException>(() => Call(c, "Bigger"));
    }

    sealed class FakeBackend(params string[] replies) : ILlmBackend
    {
        readonly Queue<string> replies = new(replies);
        public List<List<ChatMessage>> Requests { get; } = [];
        public string Model => "fake-model";

        public (string Text, object? Raw) Complete(List<ChatMessage> messages, Action<string> log)
        {
            Requests.Add([.. messages]);
            return ($"```csharp\n{replies.Dequeue()}\n```", null);
        }
    }

    [Fact]
    public void CompileGenerateWithoutLlm()
    {
        var outDir = Path.Combine(Paths.TempDir(), "bank");
        var rep = Generator.CompileGenerate(Paths.Example("bank.oz"), outDir, fallback: null, log: _ => { });
        Assert.True(rep.Ok, rep.Report.Summary());
        Assert.False(rep.UsedLlm);
        Assert.Empty(rep.Compiled.Gaps);
        Assert.True(File.Exists(Path.Combine(outDir, "bank.oz")));
        Assert.True(File.Exists(Path.Combine(outDir, "bank.csproj")));
    }

    [Fact]
    public void CompileGenerateHandsGapsToTheLlm()
    {
        var dir = Paths.TempDir();
        var spec = Path.Combine(dir, "counter.z");
        File.WriteAllText(spec, Property);
        var backend = new FakeBackend(GoodBigger);
        var rep = Generator.CompileGenerate(spec, Path.Combine(dir, "out"), () => backend, log: _ => { });
        Assert.True(rep.Ok, rep.Report.Summary());
        Assert.True(rep.UsedLlm);
        Assert.Equal(1, rep.Report.Rounds);
        var prompt = backend.Requests[0][0].Content;
        Assert.Contains("<compiled_file>", prompt);
        Assert.Contains("x! > n", prompt);
        Assert.Contains("PlanStep()", prompt);  // the translated part is handed over
    }

    [Fact]
    public void FallbackIsNotMadeWhenNotNeeded()
    {
        var rep = Generator.CompileGenerate(Paths.Example("queue.oz"), Path.Combine(Paths.TempDir(), "queue"),
                                            () => throw new InvalidOperationException("the LLM should not be needed"),
                                            log: _ => { });
        Assert.True(rep.Ok, rep.Report.Summary());
        Assert.False(rep.UsedLlm);
    }
}
