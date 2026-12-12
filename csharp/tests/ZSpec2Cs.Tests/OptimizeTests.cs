namespace ZSpec2Cs.Tests;

/// <summary>--optimize: the LLM's faster version is kept only if it passes the checker and
/// behaves exactly like the compiled file on the same calls; zspec2cs compare finds where two
/// implementations differ.</summary>
public class OptimizeTests
{
    const string Slow = """
        +-- Tally ---
        | total : N
        +--

        +-- InitTally ---
        | Tally'
        |---
        | total' = 0
        +--

        -- adds x?, written as the size of a set, so the compiled code builds the set
        +-- Add ---
        | Delta Tally
        | x? : N
        |---
        | x? <= 3000
        | total' = total + #{k : 1 .. x? @ k}
        +--
        """;

    const string Fast = """
        public class PreconditionException(string message) : Exception(message);

        public class Tally
        {
            long total;
            public Dictionary<string, object?> AbstractState() => new() { ["total"] = total };
            public void Add(long x)
            {
                if (x > 3000) throw new PreconditionException("Add: x? <= 3000");
                total += x;
            }
        }
        """;

    // adds one too many for x? = 3000, the spec's own limit
    static readonly string FastButWrongAtTheLimit = Fast.Replace("total += x;", "total += x < 3000 ? x : 3001;");

    const string Choice = """
        [ITEM]

        +-- Bag ---
        | items : P ITEM
        +--

        +-- InitBag ---
        | Bag'
        |---
        | items' = {}
        +--

        +-- Add ---
        | Delta Bag
        | x? : ITEM
        |---
        | items' = items union {x?}
        +--

        -- any element will do
        +-- Pick ---
        | Xi Bag
        | e! : ITEM
        |---
        | items /= {}
        | e! in items
        +--
        """;

    static string Bag(string pick) => $$"""
        public class PreconditionException(string message) : Exception(message);

        public class Bag
        {
            readonly HashSet<object> items = [];
            public Dictionary<string, object?> AbstractState() => new() { ["items"] = new HashSet<object>(items) };
            public void Add(object x) => items.Add(x);
            public Dictionary<string, object?> Pick()
            {
                if (items.Count == 0) throw new PreconditionException("Pick: items /= {}");
                return new() { ["e"] = items.Cast<string>().Order(StringComparer.Ordinal).{{pick}}() };
            }
        }
        """;

    static System.Reflection.Assembly Build(string code) => ImplLoader.Compile([("Impl.cs", code)]);

    [Fact]
    public void CompareFindsADifferentChoice()
    {
        var spec = Spec.Load(Choice);
        var same = Checker.Compare(spec, Build(Bag("First")), Build(Bag("First")), runs: 10, steps: 10);
        Assert.True(same.Ok && same.Same);
        Assert.Equal(100, same.Steps);
        var res = Checker.Compare(spec, Build(Bag("First")), Build(Bag("Last")), runs: 10, steps: 10);
        Assert.False(res.Ok);
        Assert.False(res.Same);
        Assert.StartsWith("Pick(", res.Difference!.Base!.Call);
        Assert.NotEqual(res.Difference.Base.Outputs, res.Difference.Other!.Outputs);
    }

    [Fact]
    public void CompareTriesTheBoundaries()
    {
        var res = Checker.Compare(Spec.Load(Slow), Build(Fast), Build(FastButWrongAtTheLimit));
        Assert.True(res.BaseOk);
        Assert.False(res.Same);
        Assert.Equal("Add(x: 3000)", res.Difference!.Base!.Call);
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

    static (CompileReport Rep, string Code, FakeBackend Backend, List<string> Logs) RunOptimize(string specText, params string[] replies)
    {
        var dir = Paths.TempDir();
        var spec = Path.Combine(dir, "spec.z");
        File.WriteAllText(spec, specText);
        var backend = new FakeBackend(replies);
        var logs = new List<string>();
        var outDir = Path.Combine(dir, "out");
        var rep = Generator.CompileGenerate(spec, outDir, () => backend, runs: 20, steps: 15, log: logs.Add, optimize: true);
        var code = File.ReadAllText(Directory.GetFiles(outDir, "*.cs").Single());
        Assert.False(Directory.Exists(Path.Combine(outDir, ".optimize")));  // the work folder is cleaned up
        return (rep, code, backend, logs);
    }

    [Fact]
    public void KeepsAFasterVersionThatBehavesTheSame()
    {
        var (rep, code, backend, _) = RunOptimize(Slow, Fast);
        Assert.True(rep.Ok, rep.Report.Summary());
        Assert.False(rep.UsedLlm);  // compiled with no LLM...
        Assert.True(rep.Optimize!.Optimized);  // ...then optimized
        Assert.True(rep.Optimize.Speedup >= 1.1);
        Assert.Equal(Fast.Trim(), code.Trim());
        var prompt = backend.Requests[0][0].Content;
        Assert.Contains("<file>", prompt);
        Assert.Contains("PlanAdd(", prompt);
    }

    [Fact]
    public void RejectsAVersionThatFailsTheChecker()
    {
        var (rep, code, _, logs) = RunOptimize(Slow, FastButWrongAtTheLimit, FastButWrongAtTheLimit, FastButWrongAtTheLimit);
        Assert.True(rep.Ok);
        Assert.False(rep.Optimize!.Optimized);
        Assert.Contains("PlanAdd(", code);  // the compiled file
        Assert.Contains(logs, m => m.Contains("FAIL [postcondition]"));
    }

    [Fact]
    public void RejectsAVersionThatBehavesDifferently()
    {
        // picking the largest element conforms too, but the compiled file picks the smallest
        var (rep, code, backend, logs) = RunOptimize(Choice, Bag("Last"), Bag("Last"), Bag("Last"));
        Assert.True(rep.Ok);
        Assert.False(rep.Optimize!.Optimized);
        Assert.Contains("PlanPick(", code);
        Assert.Contains(logs, m => m.Contains("behaves differently"));
        Assert.Contains("first difference", backend.Requests[1][^1].Content);
    }

    [Fact]
    public void NeedsAnLlm()
    {
        var dir = Paths.TempDir();
        var spec = Path.Combine(dir, "spec.z");
        File.WriteAllText(spec, Slow);
        var logs = new List<string>();
        var rep = Generator.CompileGenerate(spec, Path.Combine(dir, "out"), fallback: null, log: logs.Add, optimize: true);
        Assert.True(rep.Ok);
        Assert.Null(rep.Optimize);
        Assert.Contains(logs, m => m.Contains("--optimize needs an LLM"));
    }
}
