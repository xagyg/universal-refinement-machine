// Command line: zspec2cs parse|check|compare|generate.
namespace ZSpec2Cs;

public static class Program
{
    const string Usage = """
        zspec2cs: turn ASCII Z specifications into checked C#.

        usage:
          zspec2cs parse    <spec.z> [--dialect z|objectz]
          zspec2cs check    <spec.z> <impl.cs | folder> [--runs N] [--steps N] [--seed N] [--pool N] [--json]
                            [--dialect z|objectz]
          zspec2cs compare  <spec.z> <base.cs | folder> <other.cs | folder> [--runs N] [--steps N] [--seed N]
                            [--pool N] [--json] [--dialect z|objectz]
          zspec2cs generate <spec.z> [-o <folder>] [--backend compile|claude|ollama] [--model M]
                            [--fallback claude|ollama|none] [--optimize]
                            [--ollama-url URL] [--num-ctx N] [--temperature T] [--effort low|medium|high|xhigh|max]
                            [--rounds N] [--runs N] [--steps N] [--seed N] [--dialect z|objectz]

        parse     show the state, Init, operations and the C# interface the spec implies
        check     compile a C# implementation and check it against the spec
        compare   run two implementations side by side on the same random calls and report
                  the first difference, and the time each spends in its operations
        generate  write a C# implementation and check it. By default (--backend compile) a
                  deterministic compiler translates the spec without an LLM and hands only
                  what it can't translate to --fallback (local Ollama by default; none to
                  never call an LLM). --backend claude or ollama has an LLM write the whole
                  file, check it, and repair it until it passes. --optimize (with compile) asks
                  the --fallback LLM for a faster version and keeps it only if it passes the
                  checker and behaves exactly like the compiled file on the same calls

        --dialect  the spec language: objectz for Object-Z classes; the default is objectz
                   for .oz files and z otherwise
        """;

    public static int Main(string[] argv)
    {
        if (argv.Length == 0 || argv[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine(Usage);
            return argv.Length == 0 ? 2 : 0;
        }
        try
        {
            var a = Args.Parse(argv.Skip(1).ToArray());
            switch (argv[0])
            {
                case "parse": return Parse(a);
                case "check": return Check(a);
                case "compare": return CompareCmd(a);
                case "generate": return GenerateCmd(a);
                default:
                    Console.Error.WriteLine($"unknown command '{argv[0]}'\n\n{Usage}");
                    return 2;
            }
        }
        catch (ZSyntaxException e)
        {
            Console.Error.WriteLine($"syntax error: {e.Message}");
            return 2;
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"error: {e.Message}\n\n{Usage}");
            return 2;
        }
        catch (Exception e) when (e is InvalidOperationException or FileNotFoundException or DirectoryNotFoundException
                                  or Anthropic.Exceptions.AnthropicException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    static int Parse(Args a)
    {
        a.Need(1, "parse <spec.z>");
        var spec = Spec.LoadFile(a.Pos[0], a.Dialect());
        Console.WriteLine($"given sets: {(spec.Given.Count > 0 ? string.Join(", ", spec.Given) : "-")}");
        foreach (var (ft, cs) in spec.FreeTypes) Console.WriteLine($"free type {ft}: {string.Join(" | ", cs)}");
        Console.WriteLine($"state: {spec.State?.Name ?? "-"}");
        Console.WriteLine($"init:  {spec.Init?.Name ?? "-"}");
        Console.WriteLine($"operations: {(spec.Operations.Count > 0 ? string.Join(", ", spec.Operations.Select(o => o.Name)) : "-")}");
        if (spec.Driver != null) Console.WriteLine("driver: " + spec.Driver.Replace("\n", "\n        "));
        Console.WriteLine();
        if (spec.State != null)
        {
            Console.WriteLine(Generator.InterfaceText(spec));
            Console.WriteLine("\npreconditions:\n" + Generator.PreconditionNotes(spec));
        }
        return 0;
    }

    static int Check(Args a)
    {
        a.Need(2, "check <spec.z> <impl.cs | folder>");
        var rep = Checker.CheckFile(a.Pos[0], a.Pos[1], runs: a.Int("runs", 40), steps: a.Int("steps", 25),
                                    seed: a.Int("seed", 0), pool: a.Int("pool", 4), dialect: a.Dialect());
        Console.WriteLine(a.Flag("json") ? rep.ToJson() : rep.Summary());
        return rep.Ok ? 0 : 1;
    }

    static int CompareCmd(Args a)
    {
        a.Need(3, "compare <spec.z> <base.cs | folder> <other.cs | folder>");
        var res = Checker.CompareFiles(a.Pos[0], a.Pos[1], a.Pos[2], runs: a.Int("runs", 60), steps: a.Int("steps", 30),
                                       seed: a.Int("seed", 0), pool: a.Int("pool", 4), dialect: a.Dialect());
        if (a.Flag("json")) { Console.WriteLine(res.ToJson()); return res.Ok ? 0 : 1; }
        if (res.Same) Console.WriteLine($"SAME on {res.Steps} steps");
        else if (res.Difference is { } d)
        {
            Console.WriteLine("DIFFERENT");
            Console.WriteLine($"  step {d.Step}:\n    {a.Pos[1]}: {d.Base}\n    {a.Pos[2]}: {d.Other}");
        }
        else Console.WriteLine("could not compare");
        foreach (var f in res.Failures) Console.WriteLine($"- [{f.Kind}] {a.Pos[2]}: {f.Message}");
        if (res.TimeOther > 0)
            Console.WriteLine($"time in operations: {res.TimeBase * 1000:F1} ms vs {res.TimeOther * 1000:F1} ms ({res.TimeBase / res.TimeOther:F2}x)");
        return res.Ok ? 0 : 1;
    }

    static void MakeBackendCheck(string name)
    {
        if (name is not ("claude" or "ollama"))
            throw new ArgumentException($"--fallback must be claude, ollama or none, not '{name}'");
    }

    static ILlmBackend MakeBackend(Args a, string backendName) => backendName switch
    {
        "ollama" => new OllamaBackend(a.Str("model") ?? Generator.DefaultOllamaModel, a.Str("ollama-url"), a.Int("num-ctx", 32768),
                                      temperature: a.Double("temperature", 0.2)),
        "claude" => new ClaudeBackend(a.Str("model") ?? Generator.DefaultModel, a.Choice("effort", "high", "low", "medium", "high", "xhigh", "max")),
        _ => throw new ArgumentException($"--backend must be claude, ollama or compile, not '{backendName}'"),
    };

    static int GenerateCmd(Args a)
    {
        a.Need(1, "generate <spec.z>");
        string specPath = a.Pos[0];
        string outDir = a.Str("o") ?? a.Str("out") ?? Path.Combine("out", Path.GetFileNameWithoutExtension(specPath));
        string backendName = a.Str("backend") ?? "compile";
        if (backendName == "compile")
        {
            string fb = a.Str("fallback") ?? "ollama";
            Func<ILlmBackend>? factory = fb == "none" ? null : () => MakeBackend(a, fb);
            if (fb != "none") MakeBackendCheck(fb);
            var cr = Generator.CompileGenerate(specPath, outDir, factory, maxRounds: a.Int("rounds", 4), runs: a.Int("runs", 40),
                                               steps: a.Int("steps", 25), seed: a.Int("seed", 0), dialect: a.Dialect(),
                                               optimize: a.Flag("optimize"));
            string how = cr.UsedLlm ? $"after {cr.Report.Rounds} LLM round(s)" : "with no LLM rounds";
            Console.WriteLine($"{outDir} {(cr.Ok ? "PASSES" : "still FAILS")} the spec {how}; re-check: zspec2cs check {specPath} {outDir}");
            return cr.Ok ? 0 : 1;
        }
        if (a.Flag("optimize")) Console.Error.WriteLine("note: --optimize works with --backend compile only; ignored");
        ILlmBackend backend = MakeBackend(a, backendName);
        var rep = Generator.Generate(specPath, outDir, backend, maxRounds: a.Int("rounds", 4), runs: a.Int("runs", 40),
                                     steps: a.Int("steps", 25), seed: a.Int("seed", 0), dialect: a.Dialect());
        string status = rep.Ok ? "PASSES" : "still FAILS";
        Console.WriteLine($"{outDir} {status} the spec after {rep.Rounds} round(s); re-check: zspec2cs check {specPath} {outDir}");
        return rep.Ok ? 0 : 1;
    }
}

/// <summary>Minimal option parsing: positionals, --name value, -o value, --flag.</summary>
sealed class Args
{
    public List<string> Pos { get; } = [];
    readonly Dictionary<string, string?> opts = [];
    static readonly HashSet<string> Flags = ["json", "optimize"];

    public static Args Parse(string[] argv)
    {
        var a = new Args();
        for (int i = 0; i < argv.Length; i++)
        {
            string s = argv[i];
            if (s.StartsWith('-') && s.Length > 1 && !char.IsDigit(s[1]))
            {
                string name = s.TrimStart('-');
                string? val = null;
                int eq = name.IndexOf('=');
                if (eq >= 0) { val = name[(eq + 1)..]; name = name[..eq]; }
                else if (!Flags.Contains(name))
                {
                    if (i + 1 >= argv.Length) throw new ArgumentException($"{s} needs a value");
                    val = argv[++i];
                }
                a.opts[name] = val;
            }
            else a.Pos.Add(s);
        }
        return a;
    }

    public void Need(int n, string usage)
    {
        if (Pos.Count != n) throw new ArgumentException($"usage: zspec2cs {usage}");
    }

    public bool Flag(string name) => opts.ContainsKey(name);
    public string? Str(string name) => opts.GetValueOrDefault(name);

    public int Int(string name, int dflt)
    {
        if (opts.GetValueOrDefault(name) is not { } s) return dflt;
        return int.TryParse(s, out int v) ? v : throw new ArgumentException($"--{name} needs a number, not '{s}'");
    }

    public double Double(string name, double dflt)
    {
        if (opts.GetValueOrDefault(name) is not { } s) return dflt;
        return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            ? v : throw new ArgumentException($"--{name} needs a number, not '{s}'");
    }

    /// <summary>--dialect z|objectz, or null to decide by the file's extension.</summary>
    public string? Dialect() =>
        Str("dialect") is { } d ? (Spec.Dialects.Contains(d) ? d : throw new ArgumentException("--dialect must be z or objectz")) : null;

    public string Choice(string name, string dflt, params string[] allowed)
    {
        string v = Str(name) ?? dflt;
        return allowed.Contains(v) ? v : throw new ArgumentException($"--{name} must be one of {string.Join(", ", allowed)}");
    }
}
