# zspec2cs

Give it a Z specification written in plain ASCII; it writes a C# program that
implements it, and proves the program against the spec by testing every step.

This is the C# (.NET) port of [zspec2py](../zspec2py): the same ASCII Z dialect, the
same conformance checker and repair loop, written in C# and generating C#.

```
spec.z  ──parse──▶  state / Init / operations  ───LLM────▶  Game.cs
                                                    ▲           │
                                                    └─failures──┤ conformance harness
                                                                ▼
                                                     PASS + a project you can run
```

1. **Parse** the spec: given sets, free types, abbreviations, axiomatic
   definitions, schema boxes, `Delta`/`Xi`, schema inclusion, decoration (`S'`) and
   schema calculus (`A and B`, `A or B`).
2. **Generate**: an LLM writes a C# file with a fixed interface derived from the spec:
   Claude (`claude-opus-5-5`) or a local model through Ollama (`qwen3-coder`).
3. **Check**: the harness compiles the file in memory (Roslyn), drives it with random
   operation sequences and evaluates the spec's own predicates on every step: the state
   invariant, `Init`, each operation's predicate over (before, inputs, after, outputs),
   and correct refusals of partial operations.
4. **Repair**: failures (compiler errors, or the counterexample state and the exact Z
   conjuncts that were false) go back to the model, which fixes the code. This repeats
   until the code passes or `--rounds` is used up.

The checker works on its own too, so you can check a hand-written implementation.

## Example: a guessing game

`../examples/guess_game.z` is the running example in this README:

```
%% driver: GuessingGame. Pick s? at random in 1 .. 100 and start the game.
%% Repeatedly read g? from standard input (re-prompt on anything that is not a
%% number from 1 to 100) and apply Guess, printing r! as "too low", "too high"
%% or "correct". Stop when r! = correct, then print
%% "You got it in <guesses> guesses."

RESULT ::= tooLow | tooHigh | correct

+-- Game ---
| secret : N
| guesses : N
| won : BOOL
|---
| 1 <= secret <= 100
+---

+-- InitGame ---
| Game'
| s? : N
|---
| 1 <= s? <= 100
| secret' = s?
| guesses' = 0
| won' = FALSE
+---

+-- Guess ---
| Delta Game
| g? : N
| r! : RESULT
|---
| won = FALSE
| 1 <= g? <= 100
| secret' = secret
| guesses' = guesses + 1
| (g? < secret and r! = tooLow and won' = FALSE) or
| (g? > secret and r! = tooHigh and won' = FALSE) or
| (g? = secret and r! = correct and won' = TRUE)
+---
```

From this zspec2cs works out that `Game` is the state, `InitGame` the initial state
(with an input `s?`, the secret) and `Guess` the one operation. `Guess` is partial:
its precondition is `won = FALSE and 1 <= g? <= 100`, so after a win, or for a guess
out of range, the program must refuse. The `%% driver:` block asks for a playable
`Main()` as well.

Other examples: `birthday_book.z` (Spivey's Birthday Book: given sets, schema
calculus, error cases), `bounded_queue.z` (sequences, a constant, partial
operations), `guess.z` (the game without a driver) and `guess_braces.z` (the game in
brace style).

## Install and run

You need the .NET 8 SDK or later. The quickest way is the `urm` launcher at the top
of the repository, which runs zspec2cs from any folder: `urm csharp parse
examples\guess_game.z` (see the [top-level README](../README.md#quick-start)). The
commands below run zspec2cs directly instead, from the csharp folder:

```powershell
dotnet build
dotnet test                                          # the tool's own tests

dotnet run --project src\ZSpec2Cs -- parse ..\examples\guess_game.z     # show the implied interface

# the deterministic compiler (the default backend; see below); this spec's
# %% driver: Main() is the only part it hands to the --fallback LLM (Ollama)
dotnet run --project src\ZSpec2Cs -- generate ..\examples\guess_game.z -o out\guess_game

# local model through Ollama (ollama pull qwen3-coder first)
dotnet run --project src\ZSpec2Cs -- generate ..\examples\guess_game.z -o out\guess_game --backend ollama

# or Claude (ant auth login, or set ANTHROPIC_API_KEY)
dotnet run --project src\ZSpec2Cs -- generate ..\examples\guess_game.z -o out\guess_game --backend claude

dotnet run --project src\ZSpec2Cs -- check ..\examples\guess_game.z out\guess_game   # re-check any time
dotnet run --project out\guess_game                                               # play
```

To get a `zspec2cs` command instead of `dotnet run --project src\ZSpec2Cs --`:

```powershell
dotnet pack src\ZSpec2Cs -o nupkg
dotnet tool install --global zspec2cs --add-source nupkg
zspec2cs parse ..\examples\guess_game.z
```

`generate` writes a folder (default `out\<spec name>`) holding the C# file (named
after the state schema, `Game.cs`), a copy of the spec and a `.csproj`, so the result
builds and runs on its own. `check` takes a `.cs` file or a folder (every `.cs` in it,
`bin` and `obj` skipped). Options: `--rounds` (default 4), `--runs`/`--steps` (harness
size), `--seed`, `--model`, `--optimize` (see [Faster code](#faster-code---optimize));
`check` also takes `--pool` (atoms per given set) and `--json`.

### Backends

| | `--backend claude` | `--backend ollama` |
|---|---|---|
| model | `claude-opus-5-5` | `qwen3-coder` (any pulled model via `--model`) |
| server | Anthropic API (official `Anthropic` NuGet SDK) | `--ollama-url`, else `$OLLAMA_HOST`, else `http://localhost:11434` |
| tuning | `--effort low…max` (default `high`) | `--num-ctx` context tokens (default 32768); `--temperature` (default 0.2) |

For Claude, sign in once with `ant auth login` (the Anthropic CLI), or set
`ANTHROPIC_API_KEY`. Requests are streamed, use adaptive thinking, and opt into
server-side refusal fallbacks, so a request a safety classifier declines can be
answered by a fallback model inside the same call.

The Ollama temperature starts at `--temperature` and rises by 0.2 on each repair round,
up to 0.8 (a higher start is kept as is), so a model that keeps sending back the same
code is pushed to try something different. With either backend, if a reply is
identical to the previous round's code, the repair message says so and repeats the
expected-versus-actual lines that still fail.

Ollama's own default context is small, so zspec2cs asks for 32K tokens; a long spec
plus several repair rounds can need more (`--num-ctx 65536`), and it warns when the
prompt fills the window. Each repair round resends the whole conversation, so a
local model gets slower round by round. The harness and the repair loop are the same
for both backends; a weaker model may simply need more `--rounds`.

## Compiling without an LLM (`--backend compile`, the default)

Most operations in a spec are *constructive*: every after-state variable and output is
given by an equation (`x' = e`, `y! = e`), perhaps under conditions or in cases. For
those, zspec2cs can write the code itself, with no model and no repair rounds:

```bash
dotnet run --project src/ZSpec2Cs -- generate ../examples/numbers_to_words.z -o out/numbers_to_words   # --backend compile is the default
```

The compiler solves each schema for its unknowns (after-state, outputs, bound
variables) and prints the code that computes them:

| in the schema | in the code |
|---|---|
| a conjunct whose names are all known (`amount? <= maxAmount`) | a test: no case applies if it is false |
| `x' = e` or `y! = e`, with `e` known | an assignment |
| `A or B` | try `A`, then `B`, each with the rest of the predicate |
| `A => B`, with `A` known | `if (A) ...` |
| `exists k : S @ P` | `k` from an equation in `P`, else the elements of `S` tried in order |
| an equation with one unknown inside `+`, `-`, `*` by a number, or `x * x` (`n' + 1 = n`, `3 * k = x?`, `k * k = x?`) | the unknown solved for (`n - 1`, `x div 3`, a whole square root) and checked, instead of a search |
| `x? in {k : S @ t}` | `k` solved from `t = x?` when it can be, instead of building the set |
| `y! in S`, nothing else fixing `y!` | the first element of `S` that works |
| `a.Op`, `a.INIT`, `and a : S @ a.Op` (Object-Z) | the other objects' changes, planned first and made only if every part succeeds |
| an after-state variable nothing constrains | keeps its value (in Init: 0, `{}`, `<>`, ...) |
| axiomatic constants (`capacity : N1 \| capacity <= 5`) | values found by search that satisfy the predicate |

The same spec always gives the same code, and the conformance checker still checks it.
The generated file is self-contained: a small runtime (`ZSet`, `ZSeq`, `ZTup`, `Zrt`) is
included at the bottom. Each operation `Op` becomes `PlanOp()`, which works out the change
and returns it (or throws `ZNoCase`), and `Op()`, which makes it, so a refusal never
leaves a half-made change. Every example in `../examples` compiles completely.

What it can't translate, an operation that only states a property such as "the output
is sorted" or "some x! > n", is listed by operation and conjunct, and that method
becomes a stub that throws `NotImplementedException`. `--fallback` (default `ollama`, or
`claude`) then hands the file to the LLM, which writes only the stubs, and the usual
check and repair loop runs. `--fallback none` leaves the stubs in place. A `%% driver:`
Main() is informal English, so it always needs the fallback; without one, the class is
compiled and Main() is skipped with a note. The LLM backend is only started when
something needs it.

## Faster code (`--optimize`)

The compiled code is correct but literal: `#{k : 1 .. n @ k}` builds the set to count it.
`--optimize` (with `--backend compile`) hands the passing file to the `--fallback` LLM and
asks for a faster version with exactly the same behaviour:

```bash
dotnet run --project src/ZSpec2Cs -- generate ../examples/numbers_to_words.z -o out/numbers_to_words --optimize
```

A candidate is kept only if

1. it passes the conformance checker,
2. it behaves exactly like the compiled file when both are driven with the same random
   operation sequences, including the spec's own numbers and one either side of them
   (three seeds, twice the usual number of runs and steps): the same refusals, the same
   outputs, the same abstract state after every call; where the spec allows several
   answers, it must make the same choice, and
3. it spends at most 1/1.1 of the time in its operations on those calls.

A failing or different candidate goes back to the LLM with the failure or the first
difference, for up to three rounds. If none passes, the compiled file stays, so the
worst case is a wasted LLM call, never wrong code. The checker and the comparison
sample inputs rather than prove anything, so a bug on an input neither tries is still
possible, but the comparison makes it unlikely. A Program class with Main() is kept as it is.

The comparison is also a command of its own, for any two implementations of a spec:

```bash
dotnet run --project src/ZSpec2Cs -- compare ../examples/bounded_queue.z out/queue_a out/queue_b
```

It prints `SAME on N steps`, or the first step where they differ, and the time each spent
in its operations.

## Command-line programs (`%% driver:`)

By default the output is a class library. To get a runnable program as well, describe
it in the spec with a `%% driver:` block: informal English, any number of `%%` lines,
like the one at the top of the guessing game. The generator then also asks for a
`class Program` with `static void Main()`, and the `.csproj` becomes an `Exe`, so
`dotnet run --project out\guess_game` plays the game, something like:

```
Your guess (1-100): 50
too high
Your guess (1-100): 25
too low
Your guess (1-100): 37
correct
You got it in 3 guesses.
```

The driver is not formal Z, so the conformance harness still checks only the class.
The generator does check that `Main()` is there and asks again if it is missing.
Other `%%` lines are ignored by the parser, so you can use `%% note:` for comments to
readers.

## The generated program's interface

For the guessing game the file must have:

```csharp
public class PreconditionException : Exception { ... }

public class Game                                       // the state schema
{
    public Game(long s) { ... }                         // establishes InitGame; Init's input s? becomes s
    public Dictionary<string, object?> AbstractState()  // {"secret": long, "guesses": long, "won": bool}
    public Dictionary<string, object?> Guess(long g)    // Guess: input g?, returns {"r": "tooLow" | ...}
}

public static class Program { public static void Main() { ... } }   // only with a %% driver: block
```

A spec with axiomatic definitions also needs
`public static class Constants { public const long capacity = 3; }` (see
`bounded_queue.z`).

* Method names are the operation names in PascalCase (`RAddBirthday`, `Guess`);
  parameters are the input names without the `?` (matched by name, else by position);
  outputs are returned in a `Dictionary<string, object?>` keyed by the name without the
  `!`. An operation without outputs returns `void`.
* An output that the case taken leaves unconstrained can be left out of the dictionary
  (or set to `null`). Example (from `birthday_book.z`): in
  `(FindBirthday and Success) or NotKnown`, the `NotKnown` case says nothing about
  `date!`, so `{"result": "not_known"}` is right. The checker accepts an omission only
  if the schema holds for *every* value of that output, so leaving out a value the spec
  pins down still fails. Elements of a given set can't be invented: a program only has
  the ones it received or stored.
* Partial operations throw `PreconditionException` when their precondition is false
  and must leave the state unchanged: `Guess(50)` after a win must throw it.
* `Init`'s inputs become constructor parameters (`s?` gives `new Game(s)`); the checker
  passes in values that satisfy Init's precondition.
* `BOOL` is built in, with constants `TRUE` and `FALSE`, and maps to C# `bool`. A free
  type you declare as `BOOL ::= TRUE | FALSE` (any name, any case of the constants)
  works the same way.
* Values: given-set elements are opaque strings, other free-type constants are their
  names as strings (or members of an enum with those names, in any case), integers are
  `long` (`int` works too), sets are `HashSet<T>`, functions are `Dictionary<K, V>`,
  relations are `HashSet<(A, B)>`, sequences are `List<T>`, tuples are value tuples.
  The harness converts its values to whatever parameter types the methods declare.

**Which schemas become what.** The state is the schema that operations name with
`Delta`/`Xi`. Init is the schema that includes `State'` (preferably named `Init…`).
Operations are the schemas with `Delta`/`Xi` that are not parts of a larger
operation, so in `birthday_book.z`,
`RAddBirthday == (AddBirthday and Success) or AlreadyKnown` gives the one method
`RAddBirthday`, not three. Run `zspec2cs parse` to see the result.

## Dialect

The ASCII Z language is shared with the other implementation and described once, in
[docs/language.md](../docs/language.md).

## What the checker can and can't tell you

* It is testing, not proof: it explores small states built from 4 atoms per given
  set. Number inputs are half the time small (0 to 8 above the type's minimum), a
  quarter of the time a number written in the spec or one either side of it (so a
  limit like `amount? <= 99999999` gets tested at, just under and just over), and
  a quarter of the time spread on a log scale up to ten times the spec's largest
  number. Numbers inside sets and sequences stay small. Use `--runs`, `--steps` and
  `--seed` to explore more.
* A range `a .. b` of more than a million numbers is not listed; a conjunct that
  needs one is skipped with a warning.
* The precondition it enforces is the *explicit* one: the conjuncts that mention no
  after-state or output. That matches the usual Z style (`name? notin known`), but if
  your precondition is only implied by the post-state it will be missed.
* Quantifiers and comprehensions over `N`/`Z` can't be evaluated; those conjuncts
  are skipped with a warning (bounded ranges like `1 .. n` are fine).
* Applying a function outside its domain makes the enclosing atomic predicate false.
* The code under test runs in the checker's process. `generate` runs the checker as a
  child process with a time limit, so an endless loop in generated code can't hang it;
  `check` has no time limit.
* Not supported yet: generic definitions, `lambda`/`mu`/`let`, free types with
  constructors, schema hiding/piping/composition, and more than one state schema.

## Layout

```
zspec2cs.sln
src/ZSpec2Cs/Lexer.cs        tokens, newline handling
src/ZSpec2Cs/Ast.cs          expression/predicate nodes
src/ZSpec2Cs/Parser.cs       declarations, predicates, expressions
src/ZSpec2Cs/Document.cs     paragraphs: boxes, brace schemas, %% annotations, given sets, free types
src/ZSpec2Cs/Spec.cs         schema inclusion, Delta/Xi, decoration, schema calculus; finds state/Init/ops
src/ZSpec2Cs/Values.cs       Z values and lazy types (sets, sequences, tuples, P, seq, -+>, ...)
src/ZSpec2Cs/Evaluator.cs    finite evaluation of Z predicates
src/ZSpec2Cs/Interop.cs      Z values <-> C# values
src/ZSpec2Cs/ImplLoader.cs   compiles an implementation in memory with Roslyn
src/ZSpec2Cs/Checker.cs      random-sequence conformance harness and its report; Compare (--optimize)
src/ZSpec2Cs/Generator.cs    prompts and the generate/check/repair loop
src/ZSpec2Cs/Compiler.cs     the deterministic spec-to-C# compiler (--backend compile)
src/ZSpec2Cs/Backends.cs     Claude (Anthropic SDK) and Ollama backends
src/ZSpec2Cs/Program.cs      the zspec2cs command (parse, check, compare, generate)
../examples/                 birthday_book.z, bounded_queue.z, guess.z, guess_game.z, guess_braces.z
tests/ZSpec2Cs.Tests/        xUnit: parser/evaluator, dialect, checker, compiler, --optimize, generator loop
                             (fake model, fake Ollama server, fake Anthropic API)
tests/impls/                 hand-written good and buggy implementations the tests check
out/                         your generated programs (ignored by .gitignore)
```
