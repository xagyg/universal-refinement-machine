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
    /// <summary>Called before each round; returns the temperature it will use, or null when
    /// the backend does not set one.</summary>
    double? SetRound(int round) => null;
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
        - objects of a class (Object-Z, a : C, own C, poly C): the C# object itself;
          AbstractState() returns the objects, not copies or ids, and = between objects is
          identity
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
                if (spec.Classes.ContainsKey(t.S!)) return t.S!;
                return "object";
            case "bin" when t.S == "..": return "long";
            case "prefix" when t.S is "own" or "poly": return ClrType(t[0]!, spec);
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
        if (spec.Classes.Count > 0)
            // Object-Z: one C# class per spec class, parents first
            foreach (var cls in spec.Classes.Values)
            {
                sb.AppendLine();
                ClassText(sb, spec, cls.State!, cls.Init, cls.Operations, cls.Parents);
            }
        else
        {
            sb.AppendLine();
            ClassText(sb, spec, st, spec.Init, spec.Operations, []);
        }
        return sb.ToString().TrimEnd();
    }

    static void ClassText(StringBuilder sb, Spec spec, Schema st, Schema? init, List<Schema> ops, List<string> parents)
    {
        // a subclass redeclares its methods, so the harness finds them whichever class it drives
        sb.AppendLine($"public class {st.Name}" + (parents.Count > 0 ? " : " + string.Join(", ", parents) : ""));
        sb.AppendLine("{");
        var initIn = init?.Inputs ?? [];
        string ps = string.Join(", ", initIn.Select(i => $"{ClrType(i.Type, spec)} {Spec.Param(i.Name)}"));
        sb.AppendLine($"    public {st.Name}({ps})  // establishes {init?.Name ?? "the initial state"}");
        foreach (var (n, t) in initIn)
            sb.AppendLine($"        //   input  {Spec.Param(n)} ({n}) : {Unparse.Text(t)}");
        sb.AppendLine("    public Dictionary<string, object?> AbstractState()  // keys, Z types and C# values:");
        foreach (var (n, t) in st.Decls)
            sb.AppendLine($"        //   \"{n}\": {Unparse.Text(t)}  ({ClrType(t, spec)})");
        foreach (var op in ops)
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
        sb.AppendLine("}");
    }

    public static string PreconditionNotes(Spec spec)
    {
        var targets = spec.Classes.Count > 0
            ? spec.Classes.Values.Select(c => (State: c.State!, Ops: c.Operations)).ToList()
            : [(spec.State!, spec.Operations)];
        var lines = new List<string>();
        foreach (var (state, ops) in targets)
        {
            var inv = Ast.Conjuncts(state.Pred);
            foreach (var op in ops)
            {
                var after = state.VarNames.Select(n => n + "'").Concat(op.Outputs.Select(o => o.Name)).ToHashSet();
                var pre = Checker.ExplicitPre(op.Pred, after, inv);
                string label = targets.Count > 1 ? $"{state.Name}.{op.Name}" : op.Name;
                lines.Add(pre.IsTrue
                    ? $"- {label}: total, never throw PreconditionException"
                    : $"- {label}: explicit precondition (throw PreconditionException when false) is: {Unparse.Text(pre)}");
            }
        }
        if (targets.Count > 1) lines.Add("('pre a.Op' is the precondition of operation Op of the object a.)");
        return string.Join("\n", lines);
    }

    public const string ObjectZRules = """
        Object-Z rules (the specification is written in Object-Z; see the classes):
        - Write one C# class per spec class, with the names and inheritance in the interface.
          A subclass need not repeat inherited methods; make them virtual and override them
          where the subclass's operation differs. The harness checks each class on its own,
          then the system class {0}.
        - Inherited operations: a class that redefines an inherited operation (op Withdraw in
          both Account and Savings) must satisfy BOTH predicates, the parent's and its own,
          because Object-Z conjoins them.
        - a.Op in an operation means calling Op on the object a. When an operation applies
          several operations (from?.Withdraw and to?.Deposit, or and a : accts @ a.Deposit,
          which applies Deposit to every object in accts), check every precondition first
          and throw PreconditionException before changing anything if one fails.
        - Objects the operation does not apply an operation to must not change, and an
          operation that throws PreconditionException must leave every object unchanged.
        - own C: the object is held by this object and by nothing else; never put it in two
          owners. poly C: an object of class C or of any class that inherits from C.
        - A || B: A and B happen together, and an output x! of one is the input x? of the
          other (not an input or output of the combined operation). A ||! B: the same, but x!
          stays an output. A ;; B: A, then B from the state A left, with A's output x! as B's
          input x?. A [] B: whichever of A or B is enabled.
        - Operations that are not visible are not called by the harness; write them as
          private helpers if you need them.
        - Inputs whose names are C# keywords are escaped with @, as in the interface.
        - Inputs of class type are objects the harness made with the class's constructor, or
          objects already in the state. Use reference equality for objects (do not override
          Equals or GetHashCode).
        """;

    public static string FirstPrompt(Spec spec, string specText) => spec.Classes.Count > 0 ? ObjectZPrompt(spec, specText) : $"""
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

    public static string ObjectZPrompt(Spec spec, string specText) => $"""
        Implement this Object-Z specification in C#.

        <specification>
        {specText.Trim()}
        </specification>

        The harness expects exactly this interface (classes {string.Join(", ", spec.Classes.Keys)};
        the system class is {spec.System}):

        <interface>
        {InterfaceText(spec)}
        </interface>

        {Representation}

        {string.Format(ObjectZRules, spec.System)}

        Preconditions, as the harness computes them from the schemas (conjuncts that mention
        no after-state or output). Each class's invariant is included and always holds before
        a call:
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

    /// <summary>Prefix for the repair prompt when the model sent back the code it sent last time.</summary>
    public static string UnchangedNote(Report report)
    {
        var lines = new List<string>();
        foreach (var f in report.Failures.Take(3))
        {
            var expected = (f.Failed ?? []).Where(l => l.Contains("expected")).ToList();
            lines.AddRange(expected.Count > 0 ? expected : [f.Message]);
        }
        string shown = string.Join("\n", lines.Where(l => !string.IsNullOrEmpty(l)).Take(3).Select(l => "  " + l));
        return "Your last reply is identical to the code before it, so it fails in exactly the same way. " +
               "Do not resend it: change the code so that this is fixed:\n" + shown + "\n\n";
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

    /// <summary>Runs 'zspec2cs compare --json' in a child process, so that an infinite loop in
    /// the candidate cannot hang the optimizer.</summary>
    public static CompareResult RunCompare(string specPath, string basePath, string otherPath, int runs, int steps, int seed,
                                           int timeoutSeconds = 300)
    {
        string dll = typeof(Generator).Assembly.Location;
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h && File.Exists(h)
            ? h
            : Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "") == "dotnet" ? Environment.ProcessPath! : "dotnet";
        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var a in new[] { dll, "compare", specPath, basePath, otherPath, "--json", "--runs", runs.ToString(),
                                  "--steps", steps.ToString(), "--seed", seed.ToString() })
            psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutSeconds * 1000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return new CompareResult { Failures = [new Failure { Kind = "timeout", Message = $"the comparison did not finish within {timeoutSeconds}s (infinite loop?)" }] };
        }
        try { return CompareResult.FromJson(stdout.Result); }
        catch (Exception)
        {
            string err = stderr.Result.Length > 0 ? stderr.Result : stdout.Result;
            return new CompareResult { Failures = [new Failure { Kind = "harness", Message = "the comparison crashed", Error = err.Length > 3000 ? err[^3000..] : err }] };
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
                                  int runs = 40, int steps = 25, int seed = 0, Action<string>? log = null,
                                  string? dialect = null, string promptExtra = "")
    {
        log ??= Console.Error.WriteLine;
        string specText = File.ReadAllText(specPath);
        dialect = Spec.DialectFor(specPath, dialect);
        var spec = Spec.Load(specText, dialect);
        if (spec.State == null) throw new ZSyntaxException("no state schema found (no operation uses Delta or Xi)");
        Directory.CreateDirectory(outDir);
        string dirName = Path.GetFileName(Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        // the copy keeps the dialect: .oz for Object-Z, .z otherwise
        string specCopy = Path.Combine(outDir, Path.GetFileNameWithoutExtension(specPath) + (dialect == "objectz" ? ".oz" : ".z"));
        if (!string.Equals(Path.GetFullPath(specCopy), Path.GetFullPath(specPath), StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(specCopy, specText);
        string codePath = Path.Combine(outDir, spec.State.Name + ".cs");

        bool wantMain = spec.Driver != null;
        string prompt = FirstPrompt(spec, specText) + (wantMain ? DriverPrompt(spec) : "") + promptExtra;
        if (wantMain) log("  with a Main() from the spec's driver annotation");
        var messages = new List<ChatMessage> { new("user", prompt) };
        var report = new Report { Ok = false };
        int rnd = 0;
        string? lastCode = null;
        for (rnd = 1; rnd <= maxRounds; rnd++)
        {
            double? temp = backend.SetRound(rnd);
            string tempNote = temp is { } t ? $" (temperature {t.ToString(System.Globalization.CultureInfo.InvariantCulture)})" : "";
            log($"round {rnd}: asking {backend.Model} for an implementation{tempNote}");
            var (text, raw) = backend.Complete(messages, log);
            string? code = ExtractCode(text);
            messages.Add(new ChatMessage("assistant", text, raw));
            if (code == null)
            {
                log("  no csharp block in the reply; asking again");
                messages.Add(new ChatMessage("user", "Reply with the complete file in one ```csharp block."));
                continue;
            }
            bool unchanged = lastCode != null && code.Trim() == lastCode.Trim();
            lastCode = code;
            if (unchanged) log("  the code is identical to the previous round's");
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
                log($"  PASS ({report.Stats?.StepsChecked ?? report.ClassStats?.Values.Sum(s => s.StepsChecked) ?? 0} steps checked)");
                break;
            }
            foreach (var f in report.Failures.Take(3))
            {
                log($"  FAIL [{f.Kind}] {f.Message}");
                foreach (var line in (f.Failed ?? []).Take(3)) log($"       {line}");
            }
            messages.Add(new ChatMessage("user", (unchanged ? UnchangedNote(report) : "") + RepairPrompt(report)));
        }
        if (lastCode != null)
            File.WriteAllText(Path.Combine(outDir, dirName + ".csproj"), ProjectFile(wantMain && HasMain(lastCode)));
        report.Rounds = Math.Min(rnd, maxRounds);
        return report;
    }

    /// <summary>Hands the compiler's file to the LLM, which fills in only what is missing.</summary>
    public static string CompiledPrompt(CompileResult result, IEnumerable<Failure>? failures = null, bool wantMain = false)
    {
        var todo = new List<string>();
        if (result.Gaps.Count > 0)
            todo.Add("These parts were not translated; their methods are stubs that throw " +
                     "NotImplementedException. Write them:\n" + string.Join("\n", result.Gaps.Select(g => "- " + g.Text())));
        var fs = failures?.Take(3).ToList();
        if (fs is { Count: > 0 })
            todo.Add("The conformance harness rejected the file; fix the cause:\n" +
                     System.Text.Json.JsonSerializer.Serialize(fs, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        if (wantMain) todo.Add("Add class Program with public static void Main() as described above.");
        return $"""


            A deterministic compiler has already translated this specification into the file
            below. Keep every translated method exactly as it is and keep its conventions: each
            operation Op has a public Op() and an internal PlanOp() that returns a ZPlan (changes,
            outputs, effects) without changing anything and throws ZNoCase when no case applies;
            values inside the file use ZSet, ZSeq, ZTup, long, bool and string.

            {string.Join("\n\n", todo)}

            <compiled_file>
            {result.Code}
            </compiled_file>

            Reply with the complete file in one ```csharp block.
            """;
    }

    /// <summary>Translate the spec with the deterministic compiler into outDir (the spec copy,
    /// &lt;State&gt;.cs and a .csproj). Parts it can't translate, checker failures and a
    /// '%% driver:' Main() go to the fallback LLM backend, if any; fallback is a function that
    /// makes the backend, called only when one is needed. The checker verifies the result
    /// either way.</summary>
    public static CompileReport CompileGenerate(string specPath, string outDir, Func<ILlmBackend>? fallback = null,
                                                int maxRounds = 4, int runs = 40, int steps = 25, int seed = 0,
                                                Action<string>? log = null, string? dialect = null, bool optimize = false)
    {
        log ??= Console.Error.WriteLine;
        string specText = File.ReadAllText(specPath);
        dialect = Spec.DialectFor(specPath, dialect);
        var spec = Spec.Load(specText, dialect);
        if (spec.State == null) throw new ZSyntaxException("no state schema found (no operation uses Delta or Xi)");
        var result = Compiler.CompileSpec(spec, Path.GetFileName(specPath));
        foreach (var line in result.Summary().Split('\n')) log("  " + line);
        Directory.CreateDirectory(outDir);
        string dirName = Path.GetFileName(Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string specCopy = Path.Combine(outDir, Path.GetFileNameWithoutExtension(specPath) + (dialect == "objectz" ? ".oz" : ".z"));
        if (!string.Equals(Path.GetFullPath(specCopy), Path.GetFullPath(specPath), StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(specCopy, specText);
        string codePath = Path.Combine(outDir, spec.State.Name + ".cs");
        File.WriteAllText(codePath, result.Code);
        File.WriteAllText(Path.Combine(outDir, dirName + ".csproj"), ProjectFile(false));
        bool wantMain = spec.Driver != null;
        var report = new Report { Ok = false };
        if (result.Complete)
        {
            log($"compiled every operation; wrote {codePath}; running the conformance harness");
            report = RunChecker(specCopy, codePath, runs, steps, seed);
            if (report.Ok)
                log($"  PASS ({report.Stats?.StepsChecked ?? report.ClassStats?.Values.Sum(s => s.StepsChecked) ?? 0} steps checked)");
            else
                foreach (var f in report.Failures.Take(3)) log($"  FAIL [{f.Kind}] {f.Message}");
        }
        bool llmNeeded = !result.Complete || !report.Ok || wantMain;
        if (!llmNeeded || fallback == null)
        {
            if (wantMain)
                log("  note: the spec's %% driver: asks for a Main(), which the compiler can't write; " +
                    "use --fallback claude or ollama to have the LLM add it");
            if (!result.Complete)
                log($"  {result.Gaps.Count} part(s) left as stubs; use --fallback claude or ollama to have the LLM write them");
            report.Rounds = 0;
            OptimizeReport? opt = null;
            if (optimize && report.Ok)
            {
                if (fallback == null) log("  --optimize needs an LLM: use --fallback claude or ollama; skipped");
                else opt = Optimize(specCopy, codePath, fallback(), runs: runs, steps: steps, seed: seed, log: log, keepMain: wantMain);
            }
            return new CompileReport(report, result, false) { Optimize = opt };
        }
        var backend = fallback();
        var reasons = new List<string>();
        if (result.Gaps.Count > 0) reasons.Add("the untranslated parts");
        if (result.Complete && !report.Ok) reasons.Add("the checker failures");
        if (wantMain) reasons.Add("Main()");
        log($"handing the file to {backend.Model} for: {string.Join(", ", reasons)}");
        string extra = CompiledPrompt(result, report.Ok ? null : report.Failures, wantMain);
        var rep = Generate(specPath, outDir, backend, maxRounds, runs, steps, seed, log, dialect, extra);
        OptimizeReport? opt2 = optimize && rep.Ok
            ? Optimize(specCopy, codePath, backend, runs: runs, steps: steps, seed: seed, log: log, keepMain: wantMain)
            : null;
        return new CompileReport(rep, result, true) { Optimize = opt2 };
    }

    // -- --optimize: a faster version from the LLM, kept only if it behaves the same -----------

    public static string OptimizePrompt(string specText, string code) => $"""
        Below is a Z specification and a C# file that implements it correctly: it passes the
        conformance harness. Make the file faster without changing its behaviour.

        Every public method must give exactly the same results as now for every input and
        state: the same outputs, the same refusals (PreconditionException, thrown before any
        change), the same AbstractState(). Where the spec leaves a choice open, keep the choice
        the file makes now, because your version is compared with this one call by call on many
        random and boundary inputs. Keep the class names, the public constructors, method names
        and parameters, the Constants class, the PreconditionException class and the abstract
        view returned by AbstractState(); you may change anything inside them (concrete data
        structures, caching, closed forms instead of searches, fewer copies). Keep a Program
        class with Main(), if there is one, unchanged. Framework libraries only.

        <specification>
        {specText}
        </specification>

        <file>
        {code}
        </file>

        Reply with the complete faster file in one ```csharp block.
        """;

    /// <summary>Asks the backend for a faster version of the passing file at codePath. A
    /// candidate is kept only if it passes the conformance checker, behaves exactly like the
    /// file on the same random operation sequences (three seeds, twice the usual size), and
    /// spends at most 1/minSpeedup of the time in its operations. Otherwise the file is left
    /// as it was.</summary>
    public static OptimizeReport Optimize(string specPath, string codePath, ILlmBackend backend, int maxRounds = 3,
                                          int runs = 40, int steps = 25, int seed = 0, double minSpeedup = 1.1,
                                          Action<string>? log = null, bool keepMain = false)
    {
        log ??= Console.Error.WriteLine;
        string baseCode = File.ReadAllText(codePath);
        string work = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(codePath))!, ".optimize");
        string baseDir = Path.Combine(work, "base"), candDir = Path.Combine(work, "candidate");
        Directory.CreateDirectory(baseDir);
        Directory.CreateDirectory(candDir);
        string basePath = Path.Combine(baseDir, Path.GetFileName(codePath));
        string candPath = Path.Combine(candDir, Path.GetFileName(codePath));
        File.WriteAllText(basePath, baseCode);
        var messages = new List<ChatMessage> { new("user", OptimizePrompt(File.ReadAllText(specPath), baseCode)) };
        var info = new OptimizeReport();
        try
        {
            for (int rnd = 1; rnd <= maxRounds; rnd++)
            {
                info.Rounds = rnd;
                log($"optimize round {rnd}: asking {backend.Model} for a faster version");
                var (text, raw) = backend.Complete(messages, log);
                messages.Add(new ChatMessage("assistant", text, raw));
                string? code = ExtractCode(text);
                if (code == null)
                {
                    messages.Add(new ChatMessage("user", "Reply with the complete file in one ```csharp block."));
                    continue;
                }
                if (keepMain && !HasMain(code))
                {
                    log("  Main() is missing; asking again");
                    messages.Add(new ChatMessage("user", "Keep the class Program with Main() unchanged. Reply with the complete file."));
                    continue;
                }
                File.WriteAllText(candPath, code);
                var rep = RunChecker(specPath, candPath, runs, steps, seed + rnd);
                if (!rep.Ok)
                {
                    foreach (var f in rep.Failures.Take(3)) log($"  FAIL [{f.Kind}] {f.Message}");
                    messages.Add(new ChatMessage("user", RepairPrompt(rep) + "\nKeep it at least as fast, and keep the behaviour of the original file."));
                    continue;
                }
                double tBase = 0, tCand = 0;
                CompareResult? diff = null;
                for (int k = 0; k < 3; k++)
                {
                    var cmp = RunCompare(specPath, basePath, candPath, runs * 2, steps * 2, seed + 100 * rnd + k);
                    if (!cmp.Ok) { diff = cmp; break; }
                    tBase += cmp.TimeBase;
                    tCand += cmp.TimeOther;
                }
                if (diff != null)
                {
                    string what = diff.Difference != null
                        ? System.Text.Json.JsonSerializer.Serialize(diff.Difference, new System.Text.Json.JsonSerializerOptions { WriteIndented = true })
                        : System.Text.Json.JsonSerializer.Serialize(diff.Failures.FirstOrDefault());
                    log($"  behaves differently from the compiled file: {(what.Length > 300 ? what[..300] : what)}");
                    messages.Add(new ChatMessage("user",
                        "Your version passes the harness but behaves differently from the original file on the same calls " +
                        "(the first difference is below). Keep exactly the original behaviour, including the choices it makes " +
                        "where the spec allows several. Reply with the complete file.\n\n" + what));
                    continue;
                }
                double speedup = tCand > 0 ? tBase / tCand : double.PositiveInfinity;
                info.Speedup = Math.Round(speedup, 2);
                if (speedup >= minSpeedup)
                {
                    File.WriteAllText(codePath, code);
                    log($"  same behaviour and {speedup:F1}x faster in its operations ({tBase * 1000:F1} ms -> {tCand * 1000:F1} ms); kept it");
                    info.Optimized = true;
                    return info;
                }
                log($"  same behaviour but not faster ({speedup:F2}x)");
                messages.Add(new ChatMessage("user",
                    $"Your version behaves the same but is not faster: the original spent {tBase * 1000:F1} ms in its operations " +
                    $"and yours {tCand * 1000:F1} ms on the same calls. Find where the time goes and make it faster. " +
                    "Reply with the complete file."));
            }
            log("  no faster version found; kept the compiled file");
            return info;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>The result of CompileGenerate: the checker's report, what the compiler translated,
/// and whether the LLM was used.</summary>
public sealed record CompileReport(Report Report, CompileResult Compiled, bool UsedLlm)
{
    public bool Ok => Report.Ok;
    /// <summary>What --optimize did, when it ran.</summary>
    public OptimizeReport? Optimize { get; init; }
}

/// <summary>What --optimize did: whether a faster version was kept, after how many rounds,
/// and the last measured speedup of a candidate that behaved the same.</summary>
public sealed class OptimizeReport
{
    public bool Optimized { get; set; }
    public int Rounds { get; set; }
    public double? Speedup { get; set; }
}
