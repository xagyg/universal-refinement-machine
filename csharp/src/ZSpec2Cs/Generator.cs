// Generate a C# implementation of a Z spec with Claude or a local Ollama model, then check
// it with the conformance checker and feed failures back until it passes.
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace ZSpec2Cs;

public sealed record ChatMessage(string Role, string Content, object? Raw = null);

/// <summary>A chat model: returns the reply text and the assistant content to keep in the
/// conversation (backend specific; null means the text itself).</summary>
public interface ILlmBackend
{
    string Model { get; }
    (string Text, object? Raw) Complete(List<ChatMessage> messages, Action<string> log);
}

public static class Generator
{
    public const string DefaultModel = "claude-opus-5-5";
    public const string DefaultOllamaModel = "qwen3-coder";

    public const string SystemPrompt = """
        You are an expert in the Z formal specification notation and in C#.
        You turn Z specifications into correct, idiomatic, dependency-free C# (.NET 8) code.
        The code you write is checked automatically: a harness compiles it, drives it with
        random operation sequences and evaluates every schema predicate of the specification
        against your abstract state, inputs and outputs. Correctness against the specification
        is the only goal; keep the code clear and readable, with XML doc comments that cite the
        schema each method implements.

        Rules for the code:
        - One file, no namespace or a single file-scoped namespace, base class library only.
          The usual implicit usings are on (System, System.Collections.Generic, System.Linq, ...).
          No top-level statements. No static mutable state. The state class must be
          deterministic: no randomness and no Console I/O inside it (a Main() driver, when
          asked for, may use both).
        - Define `public class PreconditionException : Exception` with a string constructor.
        - When an operation's precondition does not hold, throw PreconditionException without
          changing the state. Robust operations (those whose schema covers every case, e.g.
          with error outputs) must never throw it.
        - Where the spec leaves a choice open (an under-determined output or after-state),
          any choice the predicate allows is correct; pick a simple, deterministic one.
        - Use efficient concrete data structures if you like, but AbstractState() must return
          the abstract view exactly as described in the interface, as fresh copies.

        Reply with the complete file in a single ```csharp fenced block and nothing else after
        it. Before the block you may write at most a few sentences.
        """;

    public const string Representation = """
        Value representation used by the harness (for parameters, outputs and AbstractState()):
        - elements of a given set ([NAME] etc.): opaque strings; never inspect them
        - other free type constants (REPORT ::= ok | ...): the constant's name as a string, e.g. "ok"
          (an enum whose member names are the constants also works for parameters and results)
        - integers (N, N1, Z): long (int also accepted in results)
        - BOOL (built in, or a declared free type with constants TRUE | FALSE): bool;
          TRUE is true and FALSE is false
        - sets (P T, F T): HashSet<T>
        - functions (A -+> B, A --> B, ...): Dictionary<A, B>
        - relations (A <-> B): HashSet<(A, B)>
        - sequences (seq T): List<T>
        - tuples (A cross B) and maplets: value tuples (A, B)
        AbstractState() and operations with outputs return Dictionary<string, object?>.

        Outputs that the case taken leaves unconstrained (e.g. date! in an error branch of a
        schema disjunction such as (FindBirthday and Success) or NotKnown): leave the key out of
        the returned dictionary or set it to null. Never invent an element of a given set; a
        program only has the elements it received as inputs or holds in its state.
        """;

    /// <summary>The C# type the harness passes for a Z type.</summary>
    public static string ClrType(Node t, Spec spec)
    {
        switch (t.Kind)
        {
            case "name":
                if (t.S is "N" or "N1" or "Z") return "long";
                if (t.S == spec.BoolType) return "bool";
                if (spec.Given.Contains(t.S!) || spec.FreeTypes.ContainsKey(t.S!)) return "string";
                if (spec.Defines.TryGetValue(t.S!, out var def)) return ClrType(def, spec);
                return "object";
            case "bin" when t.S == "..": return "long";
            case "prefix" when t.S is "P" or "P1" or "F" or "F1": return $"HashSet<{ClrType(t[0]!, spec)}>";
            case "prefix" when t.S is "seq" or "seq1" or "iseq": return $"List<{ClrType(t[0]!, spec)}>";
            case "arrow" when t.S == "<->": return $"HashSet<({ClrType(t[0]!, spec)}, {ClrType(t[1]!, spec)})>";
            case "arrow": return $"Dictionary<{ClrType(t[0]!, spec)}, {ClrType(t[1]!, spec)}>";
            case "cross": return "(" + string.Join(", ", t.Kids.Select(k => ClrType(k!, spec))) + ")";
            case "setlit": return t.Kids.Length > 0 ? ClrType(t[0]!, spec) is "long" ? "long" : "string" : "object";
            default: return "object";
        }
    }

    public static string InterfaceText(Spec spec)
    {
        var st = spec.State!;
        var sb = new StringBuilder();
        if (spec.Constants.Count > 0)
        {
            sb.AppendLine("public static class Constants  // a public static field or property per axiomatic constant, satisfying its predicate:");
            sb.AppendLine("{");
            foreach (var (n, t) in spec.Constants)
                sb.AppendLine($"    public const {ClrType(t, spec)} {n} = ...;  // {n} : {Unparse.Text(t)}");
            sb.AppendLine("}");
            sb.AppendLine();
        }
        sb.AppendLine("public class PreconditionException : Exception { public PreconditionException(string message) : base(message) { } }");
        sb.AppendLine();
        sb.AppendLine($"public class {st.Name}");
        sb.AppendLine("{");
        var initIn = spec.Init?.Inputs ?? [];
        string ps = string.Join(", ", initIn.Select(i => $"{ClrType(i.Type, spec)} {Spec.Param(i.Name)}"));
        sb.AppendLine($"    public {st.Name}({ps})  // establishes {spec.Init?.Name ?? "the initial state"}");
        foreach (var (n, t) in initIn)
            sb.AppendLine($"        //   input  {Spec.Param(n)} ({n}) : {Unparse.Text(t)}");
        sb.AppendLine("    public Dictionary<string, object?> AbstractState()  // keys, Z types and C# values:");
        foreach (var (n, t) in st.Decls)
            sb.AppendLine($"        //   \"{n}\": {Unparse.Text(t)}  ({ClrType(t, spec)})");
        foreach (var op in spec.Operations)
        {
            var outs = op.Outputs;
            string ret = outs.Count > 0 ? "Dictionary<string, object?>" : "void";
            string args = string.Join(", ", op.Inputs.Select(i => $"{ClrType(i.Type, spec)} {Spec.Param(i.Name)}"));
            string what = outs.Count > 0
                ? "returns keys " + string.Join(", ", outs.Select(o => $"\"{Spec.StripDecoration(o.Name)}\"")) +
                  (outs.Count > 1 ? " (omit a key when the case taken leaves it unconstrained)" : "")
                : "returns nothing";
            sb.AppendLine($"    public {ret} {Spec.Pascal(op.Name)}({args})  // implements {op.Name}; {what}");
            foreach (var (n, t) in op.Inputs)
                sb.AppendLine($"        //   input  {Spec.Param(n)} ({n}) : {Unparse.Text(t)}");
            foreach (var (n, t) in outs)
                sb.AppendLine($"        //   output \"{Spec.StripDecoration(n)}\" ({n}) : {Unparse.Text(t)}  ({ClrType(t, spec)})");
        }
        sb.Append('}');
        return sb.ToString();
    }

    public static string PreconditionNotes(Spec spec)
    {
        var inv = Ast.Conjuncts(spec.State!.Pred);
        var lines = new List<string>();
        foreach (var op in spec.Operations)
        {
            var after = spec.State.VarNames.Select(n => n + "'").Concat(op.Outputs.Select(o => o.Name)).ToHashSet();
            var pre = Checker.ExplicitPre(op.Pred, after, inv);
            lines.Add(pre.IsTrue
                ? $"- {op.Name}: total, never throw PreconditionException"
                : $"- {op.Name}: explicit precondition (throw PreconditionException when false) is: {Unparse.Text(pre)}");
        }
        return string.Join("\n", lines);
    }

    public static string FirstPrompt(Spec spec, string specText) => $"""
        Implement this Z specification in C#.

        <specification>
        {specText.Trim()}
        </specification>

        The harness expects exactly this interface (state schema {spec.State!.Name}, operations
        {string.Join(", ", spec.Operations.Select(o => o.Name))}):

        <interface>
        {InterfaceText(spec)}
        </interface>

        {Representation}

        Preconditions, as the harness computes them from the schemas (conjuncts that mention
        no after-state or output). The invariant of {spec.State.Name} is included and always
        holds before a call:
        {PreconditionNotes(spec)}

        Write the complete file.
        """;

    public static string DriverPrompt(Spec spec) => $"""


        Also give the file a command-line program: a class Program with
        public static void Main() that implements the driver described in the specification's
        '%% driver:' annotation:
        <driver>
        {spec.Driver}
        </driver>
        Map the names it uses (s?, g?, r!, guesses, ...) to the class's constructor parameters,
        return values and AbstractState(). Main() must use only the class's public interface
        (constructor, operation methods, AbstractState()) and handle PreconditionException.
        Use a static Main method, not top-level statements: the harness compiles the file as a
        library and tests the class alone.
        """;

    static readonly Regex MainRe = new(@"\bstatic\s+(?:async\s+)?(?:void|int|Task(?:<int>)?)\s+Main\s*\(");
    static readonly Regex CodeRe = new(@"```(?:csharp|cs|c#|C#)?[ \t]*\r?\n(.*?)```", RegexOptions.Singleline);

    public static bool HasMain(string code) => MainRe.IsMatch(code);

    public static string? ExtractCode(string text)
    {
        var ms = CodeRe.Matches(text);
        return ms.Count > 0 ? ms[^1].Groups[1].Value : null;
    }

    public static string RepairPrompt(Report report) => $"""
        The conformance harness rejected the code. Failures (states are shown in Z
        notation: {"{a, b}"} sets, a |-> b maplets, <a, b> sequences; 'failed' lists the schema
        conjuncts that evaluated to false, or compiler errors, plus hints; 'trace' is the call
        sequence that led there, from a fresh object):

        {report.FailuresJson(3)}

        Find the root cause in the code, fix it, and reply with the complete corrected file.
        """;

    /// <summary>Runs 'zspec2cs check --json' in a child process, so that an infinite loop in
    /// the generated code cannot hang the generator.</summary>
    public static Report RunChecker(string specPath, string implPath, int runs, int steps, int seed, int timeoutSeconds = 120)
    {
        string dll = typeof(Generator).Assembly.Location;
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h && File.Exists(h)
            ? h
            : Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "") == "dotnet" ? Environment.ProcessPath! : "dotnet";
        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in new[] { dll, "check", specPath, implPath, "--json", "--runs", runs.ToString(), "--steps", steps.ToString(), "--seed", seed.ToString() })
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutSeconds * 1000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            var r = new Report();
            r.Fail(new Failure { Kind = "timeout", Message = $"the harness did not finish within {timeoutSeconds}s (infinite loop?)" });
            return r;
        }
        try { return Report.FromJson(stdout.Result); }
        catch (Exception)
        {
            var r = new Report();
            string err = stderr.Result.Length > 0 ? stderr.Result : stdout.Result;
            r.Fail(new Failure { Kind = "harness", Message = "checker crashed", Error = err.Length > 3000 ? err[^3000..] : err });
            return r;
        }
    }

    public static string ProjectFile(bool exe) => $"""
        <Project Sdk="Microsoft.NET.Sdk">

          <!-- Generated by zspec2cs. Re-check with: zspec2cs check <spec>.z <this folder> -->
          <PropertyGroup>
            <OutputType>{(exe ? "Exe" : "Library")}</OutputType>
            <TargetFramework>net8.0</TargetFramework>
            <RollForward>Major</RollForward>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>

        </Project>

        """;

    /// <summary>Generate into outDir: the spec copy, &lt;State&gt;.cs and a .csproj. A
    /// '%% driver:' annotation in the spec also asks for a Main().</summary>
    public static Report Generate(string specPath, string outDir, ILlmBackend backend, int maxRounds = 4,
                                  int runs = 40, int steps = 25, int seed = 0, Action<string>? log = null)
    {
        log ??= Console.Error.WriteLine;
        string specText = File.ReadAllText(specPath);
        var spec = Spec.Load(specText);
        if (spec.State == null) throw new ZSyntaxException("no state schema found (no operation uses Delta or Xi)");
        Directory.CreateDirectory(outDir);
        string dirName = Path.GetFileName(Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string specCopy = Path.Combine(outDir, Path.GetFileNameWithoutExtension(specPath) + ".z");
        if (!string.Equals(Path.GetFullPath(specCopy), Path.GetFullPath(specPath), StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(specCopy, specText);
        string codePath = Path.Combine(outDir, spec.State.Name + ".cs");

        bool wantMain = spec.Driver != null;
        string prompt = FirstPrompt(spec, specText) + (wantMain ? DriverPrompt(spec) : "");
        if (wantMain) log("  with a Main() from the spec's driver annotation");
        var messages = new List<ChatMessage> { new("user", prompt) };
        var report = new Report { Ok = false };
        int rnd = 0;
        string? lastCode = null;
        for (rnd = 1; rnd <= maxRounds; rnd++)
        {
            log($"round {rnd}: asking {backend.Model} for an implementation");
            var (text, raw) = backend.Complete(messages, log);
            string? code = ExtractCode(text);
            messages.Add(new ChatMessage("assistant", text, raw));
            if (code == null)
            {
                log("  no csharp block in the reply; asking again");
                messages.Add(new ChatMessage("user", "Reply with the complete file in one ```csharp block."));
                continue;
            }
            lastCode = code;
            File.WriteAllText(codePath, code);
            File.WriteAllText(Path.Combine(outDir, dirName + ".csproj"), ProjectFile(wantMain));
            log($"  wrote {codePath}; running the conformance harness");
            report = RunChecker(specCopy, codePath, runs, steps, seed + rnd);
            if (report.Ok && wantMain && !HasMain(code))
            {
                log("  PASS, but Main() is missing; asking for it");
                report = new Report();
                report.Fail(new Failure { Kind = "driver", Message = "the file needs a class Program with public static void Main()" });
                messages.Add(new ChatMessage("user", "The class passes the harness, but the file is missing the " +
                    "class Program with public static void Main(). Reply with the complete file including it, " +
                    "keeping the class unchanged."));
                continue;
            }
            if (report.Ok)
            {
                log($"  PASS ({report.Stats?.StepsChecked ?? 0} steps checked)");
                break;
            }
            foreach (var f in report.Failures.Take(3))
            {
                log($"  FAIL [{f.Kind}] {f.Message}");
                foreach (var line in (f.Failed ?? []).Take(3)) log($"       {line}");
            }
            messages.Add(new ChatMessage("user", RepairPrompt(report)));
        }
        if (lastCode != null)
            File.WriteAllText(Path.Combine(outDir, dirName + ".csproj"), ProjectFile(wantMain && HasMain(lastCode)));
        report.Rounds = Math.Min(rnd, maxRounds);
        return report;
    }
}
