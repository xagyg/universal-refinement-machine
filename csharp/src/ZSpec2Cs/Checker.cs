// Conformance checker: drives a C# implementation with random operation sequences and
// checks every step against the Z specification.
//
// Per step it checks
//   * the abstract state satisfies the state schema (declarations + invariant)
//   * if the operation returned normally: the operation schema's predicate holds
//     for (before state, inputs, after state, outputs)
//   * if it threw PreconditionException: the operation's explicit precondition is
//     false, and the state was left unchanged
// Init is checked against the initial state.
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZSpec2Cs;

public sealed class Failure
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("operation")] public string? Operation { get; set; }
    [JsonPropertyName("inputs")] public Dictionary<string, string>? Inputs { get; set; }
    [JsonPropertyName("before")] public Dictionary<string, string>? Before { get; set; }
    [JsonPropertyName("after")] public Dictionary<string, string>? After { get; set; }
    [JsonPropertyName("outputs")] public Dictionary<string, string>? Outputs { get; set; }
    /// <summary>Object-Z: how the operation changed other objects.</summary>
    [JsonPropertyName("objects")] public List<string>? Objects { get; set; }
    [JsonPropertyName("failed")] public List<string>? Failed { get; set; }
    [JsonPropertyName("trace")] public List<string>? Trace { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

/// <summary>One step as the comparison sees it: the call, the state before, whether it
/// refused, the outputs and the state after, all in Z notation.</summary>
public sealed record StepRecord(
    [property: JsonPropertyName("call")] string Call,
    [property: JsonPropertyName("before")] string Before,
    [property: JsonPropertyName("refused")] bool Refused,
    [property: JsonPropertyName("outputs")] string? Outputs,
    [property: JsonPropertyName("after")] string After);

public sealed class Difference
{
    [JsonPropertyName("step")] public int Step { get; set; }
    [JsonPropertyName("base")] public StepRecord? Base { get; set; }
    [JsonPropertyName("other")] public StepRecord? Other { get; set; }
}

/// <summary>The result of running two implementations side by side.</summary>
public sealed class CompareResult
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The second implementation passes the checker and behaves like the first.</summary>
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("same")] public bool Same { get; set; }
    [JsonPropertyName("difference")] public Difference? Difference { get; set; }
    [JsonPropertyName("steps")] public int Steps { get; set; }
    [JsonPropertyName("base_ok")] public bool BaseOk { get; set; }
    [JsonPropertyName("failures")] public List<Failure> Failures { get; set; } = [];
    [JsonPropertyName("time_base")] public double TimeBase { get; set; }
    [JsonPropertyName("time_other")] public double TimeOther { get; set; }

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static CompareResult FromJson(string json) => JsonSerializer.Deserialize<CompareResult>(json, Json)!;
}

public sealed class Stats
{
    [JsonPropertyName("runs")] public int Runs { get; set; }
    [JsonPropertyName("steps_checked")] public int StepsChecked { get; set; }
    [JsonPropertyName("calls")] public Dictionary<string, int> Calls { get; set; } = [];
    [JsonPropertyName("refusals")] public Dictionary<string, int> Refusals { get; set; } = [];
}

public sealed class Report
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyName("ok")] public bool Ok { get; set; } = true;
    [JsonPropertyName("failures")] public List<Failure> Failures { get; set; } = [];
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = [];
    [JsonPropertyName("stats")] public Stats? Stats { get; set; }
    /// <summary>Object-Z: statistics per class, in the order the classes were checked.</summary>
    [JsonPropertyName("class_stats")] public Dictionary<string, Stats>? ClassStats { get; set; }
    /// <summary>Generate/repair rounds used (set by the generator).</summary>
    [JsonPropertyName("rounds")] public int? Rounds { get; set; }

    public void Fail(Failure f)
    {
        Ok = false;
        if (Failures.Any(x => x.Kind == f.Kind && x.Operation == f.Operation)) return;
        Failures.Add(f);
    }

    public void Warn(string msg)
    {
        if (!Warnings.Contains(msg)) Warnings.Add(msg);
    }

    public string Summary()
    {
        var lines = new List<string> { Ok ? "PASS" : $"FAIL ({Failures.Count} problem(s))" };
        if (ClassStats != null)
            foreach (var (cls, st) in ClassStats)
                lines.Add($"  {cls}: runs {st.Runs}, steps_checked {st.StepsChecked}, calls {Fmt(st.Calls)}, refusals {Fmt(st.Refusals)}");
        else if (Stats != null)
        {
            lines.Add($"  runs: {Stats.Runs}");
            lines.Add($"  steps_checked: {Stats.StepsChecked}");
            lines.Add($"  calls: {Fmt(Stats.Calls)}");
            lines.Add($"  refusals: {Fmt(Stats.Refusals)}");
        }
        foreach (var f in Failures)
        {
            lines.Add($"- [{f.Kind}] {f.Message}");
            void Add(string key, object? val)
            {
                switch (val)
                {
                    case null: return;
                    case List<string> l when l.Count == 0: return;
                    case Dictionary<string, string> d when d.Count == 0: return;
                    case List<string> l: lines.Add($"    {key}: {string.Join("\n      ", l)}"); return;
                    case Dictionary<string, string> d: lines.Add($"    {key}: {Fmt(d)}"); return;
                    default: lines.Add($"    {key}: {val}"); return;
                }
            }
            Add("operation", f.Operation); Add("inputs", f.Inputs); Add("before", f.Before);
            Add("after", f.After); Add("outputs", f.Outputs); Add("objects", f.Objects); Add("failed", f.Failed);
            Add("trace", f.Trace); Add("error", f.Error);
        }
        foreach (var w in Warnings) lines.Add($"! {w}");
        return string.Join("\n", lines);
    }

    static string Fmt<T>(Dictionary<string, T> d) => "{" + string.Join(", ", d.Select(kv => $"{kv.Key}: {kv.Value}")) + "}";

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static Report FromJson(string json) => JsonSerializer.Deserialize<Report>(json, Json)!;

    /// <summary>The first failures as JSON, for repair prompts.</summary>
    public string FailuresJson(int n) => JsonSerializer.Serialize(Failures.Take(n).ToList(), Json);
}

/// <summary>Object-Z: the implementation's objects, numbered in the order the checker sees
/// them (Account#1, Account#2, ...). It keeps them alive, so numbers stay unique.</summary>
public sealed class Registry
{
    readonly Dictionary<object, ObjRef> refs = new(ReferenceEqualityComparer.Instance);
    public List<object> Objs { get; } = [];

    public ObjRef Ref(object obj)
    {
        if (!refs.TryGetValue(obj, out var r))
        {
            r = new ObjRef(obj.GetType().Name, Objs.Count + 1, obj);
            refs[obj] = r;
            Objs.Add(obj);
        }
        return r;
    }
}

public sealed class Checker
{
    readonly Spec spec;
    readonly Assembly asm;
    readonly Random rng;
    readonly List<long> boundaries;   // numbers in the spec, and one either side
    readonly double intTop;           // top of the log-scale range for random numbers
    readonly Dictionary<string, List<object>> universe;
    readonly Report report = new();
    readonly Type? refusal;
    readonly bool oz;
    Dictionary<string, object> consts = [];
    Dictionary<string, object> defs = [];   // abbreviations, evaluated once (reset when Constants are read)
    Dictionary<string, object> lastState = [];
    // the class (state, Init, operations) being driven
    Schema curState = null!;
    Schema? curInit;
    List<Schema> curOps = [];
    List<string> stateVars = [];
    // Object-Z: the objects seen in this run, their states, and those the state refers to
    Registry registry = new();
    Heap heap = new();
    HashSet<ObjRef> near = [];

    /// <summary>When set, every step that calls the implementation is written down here.</summary>
    public List<StepRecord>? Recorded { get; set; }
    /// <summary>Seconds spent inside the implementation's operations.</summary>
    public double ImplSeconds { get; private set; }

    public Checker(Spec spec, Assembly asm, int pool = 4, int seed = 0)
    {
        if (spec.State == null) throw new ArgumentException("the spec has no state schema (no operation uses Delta or Xi)");
        this.spec = spec;
        this.asm = asm;
        rng = new Random(seed);
        (boundaries, intTop) = SpecNumbers(spec);
        universe = spec.Given.ToDictionary(g => g, g => Enumerable.Range(1, pool).Select(i => (object)$"{g}_{i}").ToList());
        oz = spec.Classes.Count > 0;
        Target(spec.State, spec.Init, spec.Operations);
        refusal = FindType("PreconditionException") is { } t && typeof(Exception).IsAssignableFrom(t) ? t : null;
    }

    void Target(Schema state, Schema? init, List<Schema> ops)
    {
        curState = state; curInit = init; curOps = ops;
        stateVars = state.VarNames;
    }

    /// <summary>An operation's name in reports: Class.Op for Object-Z.</summary>
    string Label(string name) => oz ? $"{curState.Name}.{name}" : name;

    Type? FindType(string name)
    {
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        return types.Where(t => t.Name == name).OrderBy(t => t.IsNested).FirstOrDefault();
    }

    Env MakeEnv(IDictionary<string, object> bindings)
    {
        var b = new Dictionary<string, object>(consts);
        foreach (var (k, v) in bindings) b[k] = v;
        return new Env(spec, b, universe) { Defs = defs };
    }

    /// <summary>Convert an implementation value; enum members match free-type constants
    /// regardless of case (Result.TooLow is tooLow).</summary>
    object? FromClr(object? v) => Interop.FromClr(v, name =>
        spec.FreeTypes.Values.SelectMany(c => c).FirstOrDefault(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)) ?? name,
        oz ? ObjectHook : null);

    /// <summary>Object-Z: an implementation object (one with AbstractState()) becomes its ObjRef.</summary>
    ObjRef? ObjectHook(object v)
    {
        var t = v.GetType();
        if (t.IsPrimitive || v is string || v is System.Collections.IEnumerable) return null;
        return t.GetMethod("AbstractState", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes) != null
            ? registry.Ref(v) : null;
    }

    // -- helpers ------------------------------------------------------------------------------

    static readonly Node TrueNode = Node.True;

    /// <summary>Over-approximate the precondition: drop atoms mentioning after-state or
    /// outputs (and any atom listed in drop).</summary>
    public static Node ExplicitPre(Node pred, IReadOnlySet<string> afterNames, IReadOnlyCollection<Node>? drop = null)
    {
        // Object-Z: a promoted operation a.Op contributes its own precondition
        if (pred.Kind == "promote") return pred.S == "INIT" ? pred : Node.Promote(pred[0]!, pred.S!, pre: true);
        if (pred.Kind == "dist")
        {
            var body = ExplicitPre(pred[0]!, afterNames, drop);
            return body.IsTrue ? TrueNode : Node.Dist(pred.S!, pred.Decls, body);
        }
        if (pred.Kind is "and" or "or")
        {
            var a = ExplicitPre(pred[0]!, afterNames, drop);
            var b = ExplicitPre(pred[1]!, afterNames, drop);
            if (pred.Kind == "and") return a.IsTrue ? b : b.IsTrue ? a : Node.And(a, b);
            return a.IsTrue || b.IsTrue ? TrueNode : Node.Or(a, b);
        }
        if ((drop != null && drop.Contains(pred)) || Ast.FreeNames(pred).Overlaps(afterNames) || MentionsAfterObject(pred)) return TrueNode;
        return pred;
    }

    /// <summary>An attribute after the operation (a.x').</summary>
    static bool MentionsAfterObject(Node? pred) =>
        pred != null && ((pred.Kind == "dot" && pred.S!.EndsWith('\'')) || pred.Kids.Any(MentionsAfterObject));

    public static List<string> FailingConjuncts(Node pred, Env env, int limit = 6)
    {
        if (pred.Kind == "or")
            return [.. new[] { pred[0]!, pred[1]! }.Select(side =>
                "one alternative fails at: " + string.Join("; ", FailingConjuncts(side, env, limit)))];
        var bad = new List<string>();
        foreach (var c in Ast.Conjuncts(pred))
        {
            try
            {
                if (!Evaluator.Holds(c, env))
                {
                    bad.Add(Unparse.Text(c));
                    if (ExpectedValue(c, env) is string hint) bad.Add(hint);
                }
            }
            catch (Exception e) when (e is UnevaluableException or UndefinedException)
            {
                bad.Add($"{Unparse.Text(c)}  (could not evaluate: {e.Message})");
            }
            if (bad.Count >= limit) break;
        }
        return bad;
    }

    /// <summary>For a false conjunct <c>x! = e</c> or <c>x' = e</c> (either way round), say what
    /// the spec expected x to be and what it actually was, so a long expression need not be
    /// worked out by hand. Null when the conjunct has another shape or e can't be evaluated.</summary>
    static string? ExpectedValue(Node c, Env env)
    {
        if (c.Kind != "rel" || c.S != "=") return null;
        foreach (var (name, expr) in new[] { (c[0]!, c[1]!), (c[1]!, c[0]!) })
        {
            if (name.Kind == "name" && (name.S!.EndsWith('!') || name.S!.EndsWith('\'')) && expr.Kind != "name")
            {
                try
                {
                    var want = Evaluator.Eval(expr, env);
                    var got = Evaluator.Eval(name, env);
                    return $"expected {name.S} = {ZShow(want)}, but it is {ZShow(got)}";
                }
                catch (Exception e) when (e is UnevaluableException or UndefinedException) { return null; }
            }
        }
        return null;
    }

    /// <summary>A value in Z notation, as the spec would write it: &lt;ZERO, CENTS&gt;, {a, b},
    /// a |-&gt; b, TRUE; free-type constants and given-set elements are not quoted.</summary>
    public static string ZShow(object? v) => v switch
    {
        bool b => b ? "TRUE" : "FALSE",
        ZSeq s => "<" + string.Join(", ", s.Select(ZShow)) + ">",
        ZSet s => "{" + string.Join(", ", s.Select(ZShow).Order(StringComparer.Ordinal)) + "}",
        ZTuple { Count: 2 } t => $"{ZShow(t[0])} |-> {ZShow(t[1])}",
        ZTuple t => "(" + string.Join(", ", t.Items.Select(ZShow)) + ")",
        string s => s,
        _ => Z.Show(v),
    };

    string? GivenSetHint(Node ty)
    {
        if (ty.Kind == "name" && ty.S == spec.BoolType)
            return $"{ty.S} values must be C# booleans: TRUE is true, FALSE is false";
        if (ty.Kind == "name" && spec.Given.Contains(ty.S!))
            return $"{ty.S} is a given set: its elements are opaque, so a program cannot make " +
                   "one up; it can only return elements it received as inputs or stored in " +
                   "the state. If this case of the schema does not constrain the output, " +
                   "leave the key out (or set it to null) instead of inventing a value.";
        return null;
    }

    static Dictionary<string, string> ShowState(Dictionary<string, object> d) => d.ToDictionary(kv => kv.Key, kv => Z.Show(kv.Value));

    static bool StateEquals(Dictionary<string, object> a, Dictionary<string, object> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && Z.Eq(kv.Value, v));

    // -- constants ------------------------------------------------------------------------------

    bool SetupConstants()
    {
        if (spec.Constants.Count == 0) return true;
        var holder = FindType("Constants");
        if (holder == null)
        {
            report.Fail(new Failure
            {
                Kind = "constants",
                Message = "the implementation must define a static class Constants with a public static field or property for: "
                          + string.Join(", ", spec.Constants.Select(c => c.Name)),
            });
            return false;
        }
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.IgnoreCase;
        var env0 = MakeEnv(new Dictionary<string, object>());
        foreach (var (decls, pred) in spec.AxDefs)
        {
            foreach (var (n, _) in decls)
            {
                object? raw;
                var f = holder.GetField(n, flags);
                var p = holder.GetProperty(n, flags);
                if (f != null) raw = f.GetValue(null);
                else if (p != null) raw = p.GetValue(null);
                else
                {
                    report.Fail(new Failure { Kind = "constants", Message = $"Constants is missing '{n}'" });
                    return false;
                }
                consts[n] = FromClr(raw)!;
            }
            defs = [];
            var env = MakeEnv(new Dictionary<string, object>());
            foreach (var (n, t) in decls)
                if (!IsMember(consts[n], t, env))
                    report.Fail(new Failure { Kind = "constants", Message = $"constant {n} = {Z.Show(consts[n])} is not in {Unparse.Text(t)}" });
            if (!SafeHolds(pred, env, "axiomatic definition"))
                report.Fail(new Failure { Kind = "constants", Message = "constants violate the axiomatic definition", Failed = FailingConjuncts(pred, env) });
        }
        return report.Ok;
    }

    // -- predicates with warnings -------------------------------------------------------------

    bool IsMember(object v, Node ty, Env env)
    {
        try { return Z.Member(v, Evaluator.Eval(ty, env)); }
        catch (UnevaluableException e) { report.Warn($"could not check type {Unparse.Text(ty)}: {e.Message}"); return true; }
        catch (UndefinedException) { return false; }
    }

    bool SafeHolds(Node pred, Env env, string what)
    {
        try { return Evaluator.Holds(pred, env); }
        catch (UnevaluableException e) { report.Warn($"skipped part of {what}: {e.Message}"); return true; }
    }

    /// <summary>Omitting an output is fine only if the case taken leaves it unconstrained:
    /// the predicate must hold for EVERY value of the omitted outputs.</summary>
    (bool Ok, List<string> Detail) HoldsForAll(Node pred, Env env, List<string> omitted, Dictionary<string, Node> types)
    {
        try
        {
            var domains = omitted.Select(n =>
            {
                var t = Evaluator.Eval(types[n], env);
                return t is ZType zt ? zt.Enumerate() : Z.AsSet(t).Sorted();
            }).ToList();
            IEnumerable<List<object>> combos = [[]];
            foreach (var d in domains) combos = combos.SelectMany(c => d.Select(x => (List<object>)[.. c, x])).ToList();
            foreach (var combo in combos)
            {
                var b = omitted.Zip(combo).ToDictionary(p => p.First, p => p.Second);
                if (!SafeHolds(pred, env.Child(b), "operation"))
                {
                    string vals = string.Join(", ", b.Select(kv => $"{kv.Key} = {Z.Show(kv.Value)}"));
                    return (false, [$"with {vals} the schema is false at:", .. FailingConjuncts(pred, env.Child(b))]);
                }
            }
            return (true, []);
        }
        catch (Exception e) when (e is UnevaluableException or UndefinedException)
        {
            // infinite output type: drop conjuncts that mention the omitted outputs
            report.Warn($"omitted outputs [{string.Join(", ", omitted)}] checked approximately: {e.Message}");
            var weak = ExplicitPre(pred, omitted.ToHashSet());
            return (SafeHolds(weak, env, "operation"), FailingConjuncts(weak, env));
        }
    }

    // -- the implementation's view --------------------------------------------------------------

    Dictionary<string, object> Abstract(object obj)
    {
        if (oz)
        {
            var root = registry.Ref(obj);
            heap = Snapshot();
            return new Dictionary<string, object>(heap[root]);
        }
        var m = obj.GetType().GetMethod("AbstractState", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                ?? throw new InvalidOperationException("the class has no public AbstractState() method");
        var raw = Invoke(m, obj, []);
        var st = Keyed(raw) ?? throw new InvalidOperationException("AbstractState() must return a Dictionary<string, object?>");
        var missing = stateVars.Where(v => !st.ContainsKey(v)).Order().ToList();
        var extra = st.Keys.Where(k => !stateVars.Contains(k)).Order().ToList();
        if (missing.Count > 0 || extra.Count > 0)
            throw new InvalidOperationException($"AbstractState() keys mismatch: missing [{string.Join(", ", missing)}], unexpected [{string.Join(", ", extra)}]");
        return stateVars.ToDictionary(k => k, k => FromClr(st[k]) ?? throw new InvalidOperationException($"AbstractState()[\"{k}\"] is null"));
    }

    /// <summary>Object-Z: the abstract state of every object seen so far (objects found in
    /// abstract states are registered as they turn up, and read in turn).</summary>
    Heap Snapshot()
    {
        var h = new Heap();
        for (int i = 0; i < registry.Objs.Count; i++)
        {
            var obj = registry.Objs[i];
            var r = registry.Ref(obj);
            if (!spec.Classes.TryGetValue(r.Cls, out var cls))
                throw new InvalidOperationException($"the state holds a {r.Cls} object, but the spec has no class {r.Cls}");
            var m = obj.GetType().GetMethod("AbstractState", BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes)
                    ?? throw new InvalidOperationException($"{r.Cls} has no public AbstractState() method");
            var st = Keyed(Invoke(m, obj, [])) ?? throw new InvalidOperationException($"{r.Cls}.AbstractState() must return a Dictionary<string, object?>");
            var names = cls.State!.VarNames;
            var missing = names.Where(v => !st.ContainsKey(v)).Order().ToList();
            var extra = st.Keys.Where(k => !names.Contains(k)).Order().ToList();
            if (missing.Count > 0 || extra.Count > 0)
                throw new InvalidOperationException($"{r.Cls}.AbstractState() keys mismatch: missing [{string.Join(", ", missing)}], unexpected [{string.Join(", ", extra)}]");
            h[r] = names.ToDictionary(k => k, k => FromClr(st[k]) ?? throw new InvalidOperationException($"{r.Cls}.AbstractState()[\"{k}\"] is null"));
        }
        return h;
    }

    static bool Owns(Node? t) => t != null && ((t.Kind == "prefix" && t.S == "own") || t.Kids.Any(Owns));

    static IEnumerable<ObjRef> RefsIn(object v)
    {
        switch (v)
        {
            case ObjRef r: yield return r; break;
            case ZSet s: foreach (var x in s) foreach (var y in RefsIn(x)) yield return y; break;
            case ZSeq q: foreach (var x in q) foreach (var y in RefsIn(x)) yield return y; break;
            case ZTuple t: foreach (var x in t.Items) foreach (var y in RefsIn(x)) yield return y; break;
        }
    }

    static List<string> ShowHeapChanges(Heap before, Heap after, ObjRef? skip)
    {
        var output = new List<string>();
        foreach (var r in before.Keys.Union(after.Keys).OrderBy(r => r.N))
        {
            if (r.Equals(skip)) continue;
            var a = before.GetValueOrDefault(r);
            var b = after.GetValueOrDefault(r);
            if (a != null && b != null && StateEquals(a, b)) continue;
            output.Add($"{r}: {(a == null ? "(new)" : Fmt(ShowState(a)))} -> {(b == null ? "(gone)" : Fmt(ShowState(b)))}");
        }
        return output;
    }

    static string Fmt(Dictionary<string, string> d) => "{" + string.Join(", ", d.Select(kv => $"{kv.Key}: {kv.Value}")) + "}";

    static bool HeapChanged(Heap before, Heap after) =>
        after.Any(kv => !before.TryGetValue(kv.Key, out var a) || !StateEquals(a, kv.Value));

    /// <summary>A string-keyed dictionary from the implementation, or null.</summary>
    static Dictionary<string, object?>? Keyed(object? raw)
    {
        if (raw is not System.Collections.IDictionary d) return null;
        var output = new Dictionary<string, object?>();
        foreach (System.Collections.DictionaryEntry e in d)
        {
            if (e.Key is not string k) return null;
            output[k] = e.Value;
        }
        return output;
    }

    static object? Invoke(MethodBase m, object? target, object?[] args)
    {
        try { return m is ConstructorInfo c ? c.Invoke(args) : m.Invoke(target, args); }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    /// <summary>Arrange arguments for a method: by parameter name (case-insensitive), else by position.</summary>
    static object?[] Arrange(MethodBase m, List<(string Name, object Value, object? ZType)> args)
    {
        var ps = m.GetParameters();
        var output = new object?[ps.Length];
        bool byName = ps.All(p => args.Any(a => string.Equals(a.Name, p.Name?.TrimStart('@'), StringComparison.OrdinalIgnoreCase)));
        for (int i = 0; i < ps.Length; i++)
        {
            var a = byName ? args.First(x => string.Equals(x.Name, ps[i].Name?.TrimStart('@'), StringComparison.OrdinalIgnoreCase)) : args[i];
            output[i] = Interop.ToClr(a.Value, ps[i].ParameterType, a.ZType);
        }
        return output;
    }

    static string CallText(string method, List<(string Name, object Value, object? ZType)> args) =>
        $"{method}({string.Join(", ", args.Select(a => $"{a.Name}: {Z.Show(a.Value)}"))})";

    static string ErrorText(Exception e)
    {
        var st = e.StackTrace?.Split('\n').Take(3).Select(l => l.Trim()) ?? [];
        return $"{e.GetType().Name}: {e.Message}\n" + string.Join("\n", st);
    }

    // -- state checks ---------------------------------------------------------------------------

    bool CheckState(Dictionary<string, object> st, string where, Failure ctx)
    {
        var env = MakeEnv(st);
        var bad = new List<string>();
        foreach (var (n, t) in curState.Decls)
        {
            if (!IsMember(st[n], t, env))
            {
                bad.Add($"{n} = {Z.Show(st[n])} is not in {Unparse.Text(t)}");
                if (GivenSetHint(t) is { } hint) bad.Add(hint);
            }
        }
        if (bad.Count > 0)
        {
            report.Fail(With(ctx, "type", $"state has ill-typed variables {where}", bad));
            return false;
        }
        if (!SafeHolds(curState.Pred, env, "state invariant"))
        {
            report.Fail(With(ctx, "invariant", $"state invariant broken {where}", FailingConjuncts(curState.Pred, env)));
            return false;
        }
        return true;
    }

    /// <summary>Object-Z: every other object satisfies its class's state schema, and each
    /// object reached through an 'own' reference has exactly one owner.</summary>
    bool CheckObjects(Heap h, ObjRef root, string where, Failure ctx)
    {
        foreach (var (r, st) in h.OrderBy(kv => kv.Key.N))
        {
            if (r.Equals(root)) continue;
            var sch = spec.Classes[r.Cls].State!;
            var b = new Dictionary<string, object>(st) { [Env.HeapBefore] = h };
            var env = MakeEnv(b);
            var bad = sch.Decls.Where(d => !IsMember(st[d.Name], d.Type, env))
                .Select(d => $"{r}.{d.Name} = {Z.Show(st[d.Name])} is not in {Unparse.Text(d.Type)}").ToList();
            if (bad.Count > 0)
            {
                report.Fail(With(ctx, "type", $"object {r} has ill-typed variables {where}", bad));
                return false;
            }
            if (!SafeHolds(sch.Pred, env, $"invariant of {r.Cls}"))
            {
                report.Fail(With(ctx, "invariant", $"invariant of {r} broken {where}",
                    FailingConjuncts(sch.Pred, env).Select(c => $"{r}: {c}").ToList()));
                return false;
            }
        }
        var owners = new Dictionary<ObjRef, List<string>>();
        foreach (var (r, st) in h)
            foreach (var (n, t) in spec.Classes[r.Cls].State!.Decls)
                if (Owns(t))
                    foreach (var x in RefsIn(st[n]).Distinct())
                    {
                        if (!owners.TryGetValue(x, out var who)) owners[x] = who = [];
                        who.Add($"{r}.{n}");
                    }
        foreach (var (x, who) in owners.OrderBy(kv => kv.Key.N))
        {
            if (who.Count > 1)
            {
                who.Sort(StringComparer.Ordinal);
                report.Fail(With(ctx, "containment", $"{x} is owned twice {where}: by {string.Join(" and ", who)}"));
                return false;
            }
        }
        return true;
    }

    static Failure With(Failure ctx, string kind, string message, List<string>? failed = null, string? error = null) => new()
    {
        Kind = kind, Message = message, Failed = failed, Error = error,
        Operation = ctx.Operation, Inputs = ctx.Inputs, Before = ctx.Before, After = ctx.After,
        Outputs = ctx.Outputs, Objects = ctx.Objects, Trace = ctx.Trace == null ? null : [.. ctx.Trace],
    };

    /// <summary>Random inputs for Init (e.g. s? in InitGame) that satisfy its explicit precondition.</summary>
    List<(string Name, object Value, object? ZType)> InitInputs(out Dictionary<string, object> zb) =>
        InitInputs(curInit, stateVars, out zb);

    List<(string Name, object Value, object? ZType)> InitInputs(Schema? init, List<string> stateVars, out Dictionary<string, object> zb)
    {
        zb = [];
        if (init == null || init.Inputs.Count == 0) return [];
        var after = stateVars.Select(n => n + "'").Concat(init.Outputs.Select(o => o.Name)).ToHashSet();
        var pre = ExplicitPre(init.Pred, after);
        var env = MakeEnv(new Dictionary<string, object>());
        bool found = false;
        for (int k = 0; k < 200 && !found; k++)
        {
            zb = [];
            foreach (var (n, t) in init.Inputs) zb[n] = Gen(Evaluator.Eval(t, env.Child(zb)));
            found = SafeHolds(pre, env.Child(zb), $"precondition of {init.Name}");
        }
        if (!found) report.Warn($"could not find inputs satisfying {Unparse.Text(pre)}; using unchecked ones");
        var b = zb;
        return init.Inputs.Select(i => (Spec.StripDecoration(i.Name), b[i.Name], (object?)Evaluator.Eval(i.Type, env.Child(b)))).ToList();
    }

    /// <summary>Object-Z: a new object for an input of class type, made with its class's
    /// constructor (a subclass's, for poly C).</summary>
    ObjRef Fresh(ClassType ty)
    {
        var names = ty.Classes().Order(StringComparer.Ordinal).ToList();
        string name = names[rng.Next(names.Count)];
        var t = FindType(name) ?? throw new UnevaluableException($"the implementation has no class {name}");
        var cls = spec.Classes[name];
        var args = InitInputs(cls.Init, cls.State!.VarNames, out _);
        var ctor = t.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == args.Count)
                   ?? throw new UnevaluableException($"class {name} needs a public constructor with {args.Count} parameter(s)");
        return registry.Ref(Invoke(ctor, null, Arrange(ctor, args))!);
    }

    // -- random values --------------------------------------------------------------------------

    /// <summary>The numbers written in the spec, each with one either side, and the top of
    /// the log-scale range for random numbers (ten times the largest, at least 1000).</summary>
    static (List<long> Boundaries, double Top) SpecNumbers(Spec spec)
    {
        var found = new HashSet<long>();
        foreach (var raw in spec.Text.Split('\n'))
        {
            if (raw.TrimStart().StartsWith("%%")) continue;   // informal annotations
            try
            {
                foreach (var t in Lexer.Tokenize(raw))
                    if (t.Kind == TokKind.Num && long.TryParse(t.Value, out long n)) found.Add(n);
            }
            catch (Exception) { }   // a line the lexer rejects has no numbers for us
        }
        var b = found.SelectMany(n => new[] { n - 1, n, n + 1 }).Distinct().Order().ToList();
        double top = Math.Max(found.Select(n => Math.Abs((double)n)).DefaultIfEmpty(0).Max(), 100) * 10;
        return (b, top);
    }

    /// <summary>Mostly small numbers, where many bugs live; for an input itself (not a number
    /// inside a set or sequence) also the spec's own constants and one either side of them,
    /// and numbers spread on a log scale up to ten times the largest constant, so that limits
    /// like 999999 and large magnitudes get tested too.</summary>
    long GenInt(IntType it, int depth)
    {
        long lo = it.Lo ?? -3;
        double roll = depth == 0 ? rng.NextDouble() : 0.0;
        if (roll >= 0.5)
        {
            if (roll < 0.75)
            {
                var pool = boundaries.Where(n => n >= lo).ToList();
                if (pool.Count > 0) return pool[rng.Next(pool.Count)];
            }
            double x = Math.Pow(10, rng.NextDouble() * Math.Log10(intTop));
            long n = x >= long.MaxValue ? long.MaxValue : (long)x;
            if (it.Lo == null && rng.NextDouble() < 0.5) n = -n;
            return Math.Max(lo, n);
        }
        return lo + rng.Next(9);
    }

    object Gen(object ty, int depth = 0)
    {
        switch (ty)
        {
            case ClassType ct:
            {
                // mostly objects the state refers to, sometimes any other, sometimes a new one
                var close = near.Where(ct.Contains).OrderBy(x => x.N).ToList();
                var existing = heap.Keys.Where(ct.Contains).OrderBy(x => x.N).ToList();
                double roll = rng.NextDouble();
                if (close.Count > 0 && roll < 0.6) return close[rng.Next(close.Count)];
                if (existing.Count > 0 && roll < 0.85) return existing[rng.Next(existing.Count)];
                return Fresh(ct);
            }
            case BoolType: return rng.Next(2) == 1;
            case FiniteType ft: return ft.Elems[rng.Next(ft.Elems.Count)];
            case ZSet s:
            {
                if (s.Count == 0) throw new UndefinedException("cannot choose from an empty set");
                var l = s.Sorted();
                return l[rng.Next(l.Count)];
            }
            case IntType it: return GenInt(it, depth);
            case PowerType pt:
            {
                int n = rng.Next(pt.NonEmpty ? 1 : 0, 4);
                try
                {
                    var b = Z.AsSet(pt.Base).Sorted();
                    return new ZSet(b.OrderBy(_ => rng.Next()).Take(Math.Min(n, b.Count)));
                }
                catch (UnevaluableException)
                {
                    return new ZSet(Enumerable.Range(0, n).Select(_ => Gen(pt.Base, depth + 1)).ToList());
                }
            }
            case SeqType st:
            {
                int n = rng.Next(st.SeqKind == "seq1" ? 1 : 0, 4);
                return new ZSeq(Enumerable.Range(0, n).Select(_ => Gen(st.Base, depth + 1)).ToList());
            }
            case CrossType ct: return new ZTuple(ct.Parts.Select(p => Gen(p, depth + 1)).ToArray());
            case FunType f:
            {
                IEnumerable<object> keys = f.IsTotal
                    ? Z.AsSet(f.A).Sorted()
                    : new ZSet(Enumerable.Range(0, rng.Next(4)).Select(_ => Gen(f.A, depth + 1)).ToList()).Sorted();
                return new ZSet(keys.Select(k => (object)new ZTuple(k, Gen(f.B, depth + 1))).ToList());
            }
        }
        throw new UnevaluableException($"cannot generate values of {Z.Show(ty)}");
    }

    // -- main loop ------------------------------------------------------------------------------

    public Report Run(int runs = 30, int steps = 20)
    {
        if (!SetupConstants()) return report;
        if (!oz) return RunTarget(runs, steps);
        // Object-Z: each class on its own, in the order written, then the system class
        // every class's interface first, so one report lists everything missing
        foreach (var (name, cls) in spec.Classes)
            Interface(name, cls.Init, cls.Operations, cls.Parents);
        if (!report.Ok) return report;
        var stats = new Dictionary<string, Stats>();
        var order = spec.Classes.Keys.Where(c => c != spec.System).Append(spec.System!).ToList();
        foreach (var name in order)
        {
            var cls = spec.Classes[name];
            Target(cls.State!, cls.Init, cls.Operations);
            report.Stats = null;
            RunTarget(runs, steps);
            if (report.Stats != null) stats[name] = report.Stats;
            if (!report.Ok) break;
        }
        report.Stats = null;
        report.ClassStats = stats;
        return report;
    }

    /// <summary>The implementation's class for a spec class, its operation methods and its
    /// constructor, or null after reporting what is missing.</summary>
    (Type Cls, Dictionary<string, MethodInfo> Methods, ConstructorInfo Ctor)? Interface(
        string clsName, Schema? init, List<Schema> ops, IEnumerable<string>? parents = null)
    {
        string? where = oz ? clsName : null;
        var cls = FindType(clsName);
        if (cls == null)
        {
            report.Fail(new Failure { Kind = "interface", Operation = where, Message = $"the implementation has no class {clsName}" });
            return null;
        }
        bool ok = true;
        foreach (var parent in parents ?? [])
            if (FindType(parent) is { } pt && !pt.IsAssignableFrom(cls))
            {
                report.Fail(new Failure { Kind = "interface", Operation = $"{clsName} : {parent}", Message = $"class {clsName} must inherit from {parent}, as the spec's class {clsName} does" });
                ok = false;
            }
        var methods = new Dictionary<string, MethodInfo>();
        foreach (var op in ops)
        {
            string name = Spec.Pascal(op.Name);
            string label = oz ? $"{clsName}.{op.Name}" : op.Name;
            var cands = cls.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.Name == name).ToList();
            var m = cands.FirstOrDefault(c => c.GetParameters().Length == op.Inputs.Count) ?? cands.FirstOrDefault();
            if (m == null)
                report.Fail(new Failure { Kind = "interface", Operation = label, Message = $"class {cls.Name} has no public method {name}() for operation {op.Name}" });
            else if (m.GetParameters().Length != op.Inputs.Count)
                report.Fail(new Failure { Kind = "interface", Operation = label, Message = $"{cls.Name}.{name}() must take {op.Inputs.Count} parameter(s): {string.Join(", ", op.Inputs.Select(i => Spec.Param(i.Name)))}" });
            else { methods[op.Name] = m; continue; }
            ok = false;
        }
        int initCount = init?.Inputs.Count ?? 0;
        var ctor = cls.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == initCount);
        if (ctor == null)
        {
            report.Fail(new Failure { Kind = "interface", Operation = oz ? $"{clsName}.INIT" : null, Message = $"class {cls.Name} needs a public constructor with {initCount} parameter(s)" +
                (initCount > 0 ? $": {string.Join(", ", init!.Inputs.Select(i => Spec.Param(i.Name)))}" : "") });
            ok = false;
        }
        return ok ? (cls, methods, ctor!) : null;
    }

    Report RunTarget(int runs, int steps)
    {
        if (Interface(curState.Name, curInit, curOps) is not var (cls, methods, ctor)) return report;
        var ops = curOps;

        var calls = ops.ToDictionary(o => o.Name, _ => 0);
        var refusals = ops.ToDictionary(o => o.Name, _ => 0);
        int checkedSteps = 0;
        for (int run = 0; run < runs; run++)
        {
            registry = new Registry();
            heap = new Heap();
            near = [];
            var initArgs = InitInputs(out var initIn);
            string call = "new " + CallText(cls.Name, initArgs);
            object obj;
            Dictionary<string, object> st;
            try
            {
                obj = Invoke(ctor!, null, Arrange(ctor!, initArgs))!;
                st = Abstract(obj);
            }
            catch (Exception e)
            {
                report.Fail(new Failure { Kind = "crash", Message = $"constructing {call} failed: {e.Message}", Error = ErrorText(e) });
                return report;
            }
            var trace = new List<string> { call };
            var ctx = new Failure { Trace = [call] };
            if (!CheckState(st, "after initialisation", ctx)) return report;
            if (oz && !CheckObjects(heap, registry.Ref(obj), "after initialisation", ctx)) return report;
            if (curInit != null)
            {
                var b = new Dictionary<string, object>(initIn);
                foreach (var (n, v) in st) b[n + "'"] = v;
                if (oz) { b[Env.HeapBefore] = heap; b[Env.HeapAfter] = heap; }
                var env = MakeEnv(b);
                if (!SafeHolds(curInit.Pred, env, curInit.Name))
                {
                    report.Fail(new Failure
                    {
                        Kind = "init", Message = $"{call}: initial state does not satisfy {Label(curInit.Name)}",
                        Inputs = initIn.ToDictionary(kv => kv.Key, kv => Z.Show(kv.Value)),
                        After = ShowState(st), Failed = FailingConjuncts(curInit.Pred, env), Trace = [call],
                    });
                    return report;
                }
            }
            for (int step = 0; step < steps && ops.Count > 0; step++)
            {
                var op = ops[rng.Next(ops.Count)];
                if (!Step(obj, op, methods[op.Name], st, trace, calls, refusals)) break;
                st = lastState;
                checkedSteps++;
            }
            if (report.Failures.Count >= 3) break;
        }
        report.Stats = new Stats { Runs = runs, StepsChecked = checkedSteps, Calls = calls, Refusals = refusals };
        foreach (var op in ops)
            if (calls[op.Name] > 0 && refusals[op.Name] == calls[op.Name])
                report.Warn($"{Label(op.Name)} refused every call; its success path was never tested");
        return report;
    }

    bool Step(object obj, Schema op, MethodInfo method, Dictionary<string, object> st, List<string> trace,
              Dictionary<string, int> calls, Dictionary<string, int> refusals)
    {
        var before = heap;
        Env PreEnv()
        {
            var b0 = new Dictionary<string, object>(st);
            if (oz) b0[Env.HeapBefore] = before;
            return MakeEnv(b0);
        }
        var preEnv = PreEnv();
        var afterNames = stateVars.Select(n => n + "'").Concat(op.Outputs.Select(o => o.Name)).ToHashSet();
        var inputs = new Dictionary<string, object>();
        var args = new List<(string Name, object Value, object? ZType)>();
        // Object-Z: objects picked at random rarely meet a precondition such as
        // from? in accts, so usually try a few times for inputs that do
        int attempts = oz && rng.NextDouble() < 0.8 ? 12 : 1;
        near = oz ? st.Values.SelectMany(RefsIn).ToHashSet() : [];
        try
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                inputs = [];
                args = [];
                foreach (var (n, t) in op.Inputs)
                {
                    var ty = Evaluator.Eval(t, preEnv.Child(inputs));
                    inputs[n] = Gen(ty);
                    args.Add((Spec.StripDecoration(n), inputs[n], ty));
                }
                if (oz)
                {
                    heap = before = Snapshot(); // new objects made for inputs
                    preEnv = PreEnv();
                    if (SafeHolds(ExplicitPre(op.Pred, afterNames), preEnv.Child(inputs), $"precondition of {op.Name}")) break;
                }
            }
        }
        catch (Exception e) when (e is UnevaluableException or UndefinedException)
        {
            report.Warn($"could not generate inputs for {Label(op.Name)}: {e.Message}");
            lastState = st;
            return true;
        }
        string call = CallText(method.Name, args);
        if (oz) call = $"{registry.Ref(obj)}.{call}";
        trace.Add(call);
        calls[op.Name]++;
        var ctx = new Failure
        {
            Operation = Label(op.Name), Inputs = inputs.ToDictionary(kv => kv.Key, kv => Z.Show(kv.Value)),
            Before = ShowState(st), Trace = [.. trace],
        };
        bool refused = false;
        object? output = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            output = Invoke(method, obj, Arrange(method, args));
            ImplSeconds += clock.Elapsed.TotalSeconds;
        }
        catch (Exception e)
        {
            ImplSeconds += clock.Elapsed.TotalSeconds;
            if (refusal != null && refusal.IsInstanceOfType(e)) refused = true;
            else
            {
                report.Fail(With(ctx, "crash", $"{call} threw {e.GetType().Name}: {e.Message}", error: ErrorText(e)));
                return false;
            }
        }
        Dictionary<string, object> now;
        try { now = Abstract(obj); }
        catch (Exception e)
        {
            report.Fail(With(ctx, "crash", $"AbstractState() failed after {call}: {e.Message}"));
            return false;
        }
        ctx.After = ShowState(now);
        if (Recorded != null)
        {
            string? shownOut = null;
            if (Keyed(output) is { } d)
                shownOut = "{" + string.Join(", ", d.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}: {(kv.Value == null ? "null" : Z.Show(FromClr(kv.Value)))}")) + "}";
            else if (output != null) shownOut = output.ToString();
            Recorded.Add(new StepRecord(call, Fmt(ShowState(st)), refused, shownOut, Fmt(ShowState(now))));
        }
        var after = heap;
        var root = oz ? registry.Ref(obj) : null;
        if (oz && ShowHeapChanges(before, after, root) is { Count: > 0 } changes) ctx.Objects = changes;
        if (refused)
        {
            refusals[op.Name]++;
            var pre = ExplicitPre(op.Pred, afterNames);
            if (SafeHolds(pre, preEnv.Child(inputs), $"precondition of {op.Name}"))
            {
                report.Fail(With(ctx, "refusal", $"{call} threw PreconditionException although the precondition of {op.Name} holds"));
                return false;
            }
            if (!StateEquals(now, st) || (oz && HeapChanged(before, after)))
            {
                report.Fail(With(ctx, "refusal", $"{call} changed the state before refusing"));
                return false;
            }
            lastState = now;
            return true;
        }
        var outs = new Dictionary<string, object>();
        var omitted = new List<string>(); // outputs left out (or null): the branch taken must not constrain them
        var outTypes = op.Outputs.ToDictionary(o => o.Name, o => o.Type);
        var expected = op.Outputs.Select(o => o.Name).ToList();
        var allowed = expected.Select(Spec.StripDecoration).ToList();
        if (expected.Count > 0)
        {
            var dict = Keyed(output);
            if (dict == null)
            {
                report.Fail(With(ctx, "interface",
                    $"{call} must return a Dictionary<string, object?> with keys [{string.Join(", ", allowed)}], got {(output == null ? "null" : output.GetType().Name)}"));
                return false;
            }
            var unknown = dict.Keys.Where(k => !allowed.Contains(k)).Order().ToList();
            if (unknown.Count > 0)
            {
                report.Fail(With(ctx, "interface", $"{call} returned unexpected keys [{string.Join(", ", unknown)}]; allowed: [{string.Join(", ", allowed)}]"));
                return false;
            }
            foreach (var n in expected)
            {
                var v = dict.GetValueOrDefault(Spec.StripDecoration(n));
                if (v == null) omitted.Add(n);
                else outs[n] = FromClr(v)!;
            }
        }
        ctx.Outputs = outs.ToDictionary(kv => kv.Key, kv => Z.Show(kv.Value));
        foreach (var n in omitted) ctx.Outputs[n] = "(omitted)";
        if (!CheckState(now, $"after {call}", ctx)) return false;
        if (oz && !CheckObjects(after, root!, $"after {call}", ctx)) return false;
        var bind = new Dictionary<string, object>(inputs);
        foreach (var (k, v) in outs) bind[k] = v;
        foreach (var (k, v) in now) bind[k + "'"] = v;
        if (oz) bind[Env.HeapAfter] = after;
        var env = preEnv.Child(bind);
        env.Touched = [];
        foreach (var (n, v) in outs)
        {
            var t = outTypes[n];
            if (!IsMember(v, t, env))
            {
                var failed = new List<string> { $"{n} = {Z.Show(v)} notin {Unparse.Text(t)}" };
                if (GivenSetHint(t) is { } hint) failed.Add(hint);
                report.Fail(With(ctx, "type",
                    $"{call} returned '{Spec.StripDecoration(n)}' = {Z.Show(v)}, which is not in its declared type {Unparse.Text(t)} (output {n})", failed));
                return false;
            }
        }
        if (omitted.Count > 0)
        {
            var (ok, detail) = HoldsForAll(op.Pred, env, omitted, outTypes);
            if (!ok)
            {
                string names = string.Join(", ", omitted.Select(n => $"'{Spec.StripDecoration(n)}'"));
                report.Fail(With(ctx, "postcondition", $"{call} omitted {names}, but the case it is in ({op.Name}) requires a specific value for it", detail));
                return false;
            }
        }
        else if (!SafeHolds(op.Pred, env, op.Name))
        {
            report.Fail(With(ctx, "postcondition", $"{call} does not satisfy {Label(op.Name)}", FailingConjuncts(op.Pred, env)));
            return false;
        }
        if (oz)
        {
            // the frame: objects the operation did not apply an operation to stay put
            var stray = before.Keys.OrderBy(r => r.N)
                .Where(r => !r.Equals(root) && after.TryGetValue(r, out var a2) && !StateEquals(before[r], a2) && !env.Touched.Contains(r))
                .ToList();
            if (stray.Count > 0)
            {
                report.Fail(With(ctx, "frame", $"{call} changed {string.Join(", ", stray)}, but {Label(op.Name)} applies no operation to {(stray.Count == 1 ? "it" : "them")}"));
                return false;
            }
        }
        lastState = now;
        return true;
    }

    // -- entry points ---------------------------------------------------------------------------

    public static Report Check(Spec spec, Assembly asm, int runs = 30, int steps = 20, int seed = 0, int pool = 4) =>
        new Checker(spec, asm, pool, seed).Run(runs, steps);

    /// <summary>Drives two implementations with the same random operation sequences (the same
    /// seed gives the same calls as long as they behave the same) and reports the first step
    /// where they differ in a refusal, an output or the state after, whether the second one
    /// passes the checker, and the time each spent in its operations.</summary>
    public static CompareResult Compare(Spec spec, Assembly baseAsm, Assembly otherAsm, int runs = 60, int steps = 30,
                                        int seed = 0, int pool = 4)
    {
        var a = new Checker(spec, baseAsm, pool, seed) { Recorded = [] };
        var repA = a.Run(runs, steps);
        var b = new Checker(spec, otherAsm, pool, seed) { Recorded = [] };
        var repB = b.Run(runs, steps);
        List<StepRecord> ra = a.Recorded!, rb = b.Recorded!;
        Difference? diff = null;
        for (int i = 0; i < Math.Max(ra.Count, rb.Count); i++)
        {
            var x = i < ra.Count ? ra[i] : null;
            var y = i < rb.Count ? rb[i] : null;
            if (x != y) { diff = new Difference { Step = i + 1, Base = x, Other = y }; break; }
        }
        return new CompareResult
        {
            Ok = repB.Ok && diff == null, Same = diff == null, Difference = diff, Steps = rb.Count, BaseOk = repA.Ok,
            Failures = repB.Failures.Take(3).ToList(), TimeBase = a.ImplSeconds, TimeOther = b.ImplSeconds,
        };
    }

    public static CompareResult CompareFiles(string specPath, string basePath, string otherPath, int runs = 60, int steps = 30,
                                             int seed = 0, int pool = 4, string? dialect = null)
    {
        var spec = Spec.LoadFile(specPath, dialect);
        var asms = new List<Assembly>();
        foreach (var p in new[] { basePath, otherPath })
        {
            try { asms.Add(ImplLoader.Load(p)); }
            catch (CompileException e)
            {
                return new CompareResult
                {
                    Failures = [new Failure { Kind = "compile", Message = $"{p} does not compile", Failed = [.. e.Errors] }],
                };
            }
        }
        return Compare(spec, asms[0], asms[1], runs, steps, seed, pool);
    }

    public static Report CheckFile(string specPath, string implPath, int runs = 30, int steps = 20, int seed = 0, int pool = 4,
                                   string? dialect = null)
    {
        var spec = Spec.LoadFile(specPath, dialect);
        Assembly asm;
        try { asm = ImplLoader.Load(implPath); }
        catch (CompileException e)
        {
            var r = new Report();
            r.Fail(new Failure { Kind = "compile", Message = $"{implPath} does not compile", Failed = [.. e.Errors] });
            return r;
        }
        return Check(spec, asm, runs, steps, seed, pool);
    }
}
