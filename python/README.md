# zspec2py

Give it a Z specification written in plain ASCII; it writes a Python program that
implements it, and proves the program against the spec by testing every step.

```
spec.z  ──parse──▶  state / Init / operations  ───LLM────▶  spec.py
                                                    ▲           │
                                                    └─failures──┤ conformance harness
                                                                ▼
                                                         PASS + test_spec.py
```

1. **Parse** the spec: given sets, free types, abbreviations, axiomatic
   definitions, schema boxes, `Delta`/`Xi`, schema inclusion, decoration (`S'`) and
   schema calculus (`A and B`, `A or B`).
2. **Generate**: an LLM writes a module with a fixed interface derived from the spec:
   Claude (`claude-opus-5-5`) or a local model through Ollama (`qwen3-coder`).
3. **Check**: the harness drives the module with random operation sequences and
   evaluates the spec's own predicates on every step: the state invariant, `Init`,
   each operation's predicate over (before, inputs, after, outputs), and correct
   refusals of partial operations.
4. **Repair**: failures (the counterexample state and the exact Z conjuncts that
   were false) go back to the model, which fixes the code. This repeats until the module
   passes or `--rounds` is used up.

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

From this zspec2py works out that `Game` is the state, `InitGame` the initial state
(with an input `s?`, the secret) and `Guess` the one operation. `Guess` is partial:
its precondition is `won = FALSE and 1 <= g? <= 100`, so after a win, or for a guess
out of range, the program must refuse. The `%% driver:` block asks for a playable
`main()` as well.

Other examples: `birthday_book.z` (Spivey's Birthday Book: given sets, schema
calculus, error cases), `bounded_queue.z` (sequences, a constant, partial
operations) and `guess.z` (the game without a driver).

## Install and run

The quickest way is the `urm` launcher at the top of the repository, which runs
zspec2py from any folder without installing anything: `urm python parse
examples\guess_game.z` (see the [top-level README](../README.md#quick-start)). The
commands below run zspec2py directly instead, from the python folder:

```bash
pip install -e .[test]          # needs Python 3.10+; no dependencies for Ollama
pip install -e .[claude]        # only if you use the Claude backend

zspec2py parse    ../examples/guess_game.z               # show the implied interface

# the deterministic compiler (the default backend; see below); this spec's
# %% driver: main() is the only part it hands to the --fallback LLM (Ollama)
zspec2py generate ../examples/guess_game.z -o out/guess_game.py

# local model through Ollama (ollama pull qwen3-coder first)
zspec2py generate ../examples/guess_game.z -o out/guess_game.py --backend ollama

# or Claude (ant auth login, or set ANTHROPIC_API_KEY)
zspec2py generate ../examples/guess_game.z -o out/guess_game.py --backend claude

zspec2py check    ../examples/guess_game.z out/guess_game.py   # re-check any time
pytest out/                                           # the generated conformance test
python out/guess_game.py                              # play
```

On Windows, or anywhere the `zspec2py` script isn't on your PATH, use
`python -m zspec2py` instead, with backslash paths:

```powershell
python -m zspec2py generate ..\examples\guess_game.z -o out\guess_game.py --backend ollama
```

`generate` writes `out/guess_game.py`, a copy of the spec, and
`out/test_guess_game.py`. Options: `--rounds` (default 4), `--runs`/`--steps`
(harness size), `--seed`, `--model`, `--optimize` (see
[Faster code](#faster-code---optimize)).

### Backends

| | `--backend claude` | `--backend ollama` |
|---|---|---|
| model | `claude-opus-5-5` | `qwen3-coder` (any pulled model via `--model`) |
| server | Anthropic API | `--ollama-url`, else `$OLLAMA_HOST`, else `http://localhost:11434` |
| tuning | `--effort low…max` (default `high`) | `--num-ctx` context tokens (default 32768); `--temperature` (default 0.2) |

The Ollama temperature starts at `--temperature` and rises by 0.2 on each repair round,
up to 0.8 (a higher start is kept as is), so a model that keeps sending back the same
code is pushed to try something different. With either backend, if a reply is
identical to the previous round's code, the repair message says so and repeats the
expected-versus-actual lines that still fail.

Ollama's own default context is small, so zspec2py asks for 32K tokens; a long spec
plus several repair rounds can need more (`--num-ctx 65536`), and it warns when the
prompt fills the window. Each repair round resends the whole conversation, so a
local model gets slower round by round. The harness and the repair loop are the same
for both backends; a weaker model may simply need more `--rounds`.

## Compiling without an LLM (`--backend compile`, the default)

Most operations in a spec are *constructive*: every after-state variable and output is
given by an equation (`x' = e`, `y! = e`), perhaps under conditions or in cases. For
those, zspec2py can write the code itself, with no model and no repair rounds:

```bash
zspec2py generate ../examples/numbers_to_words.z -o out/numbers_to_words.py   # --backend compile is the default
```

The compiler solves each schema for its unknowns (after-state, outputs, bound
variables) and prints the code that computes them:

| in the schema | in the code |
|---|---|
| a conjunct whose names are all known (`amount? <= maxAmount`) | a test: no case applies if it is false |
| `x' = e` or `y! = e`, with `e` known | an assignment |
| `A or B` | try `A`, then `B`, each with the rest of the predicate |
| `A => B`, with `A` known | `if A:` ... |
| `exists k : S @ P` | `k` from an equation in `P`, else the elements of `S` tried in order |
| an equation with one unknown inside `+`, `-`, `*` by a number, or `x * x` (`n' + 1 = n`, `3 * k = x?`, `k * k = x?`) | the unknown solved for (`n - 1`, `x // 3`, a whole square root) and checked, instead of a search |
| `x? in {k : S @ t}` | `k` solved from `t = x?` when it can be, instead of building the set |
| `y! in S`, nothing else fixing `y!` | the first element of `S` that works |
| `a.Op`, `a.INIT`, `and a : S @ a.Op` (Object-Z) | the other objects' changes, planned first and made only if every part succeeds |
| an after-state variable nothing constrains | keeps its value (in Init: 0, `{}`, `<>`, ...) |
| axiomatic constants (`capacity : N1 \| capacity <= 5`) | values found by search that satisfy the predicate |

The same spec always gives the same code, and the conformance checker still checks it.
Each operation `Op` becomes `_plan_op()`, which works out the change and returns it
(or raises `_NoCase`), and `op()`, which makes it, so a refusal never leaves a
half-made change. Every example in `../examples` compiles completely.

What it can't translate, an operation that only states a property such as "the output
is sorted" or "some x! > n", is listed by operation and conjunct, and that method
becomes a stub. `--fallback` (default `ollama`, or `claude`) then hands the module to
the LLM, which writes only the stubs, and the usual check and repair loop runs.
`--fallback none` leaves the stubs in place. A `%% driver:` main() is informal English,
so it always needs the fallback; without one, the class is compiled and main() is
skipped with a note. The LLM backend is only started when something needs it.

## Faster code (`--optimize`)

The compiled code is correct but literal: `#{k : 1 .. n @ k}` builds the set to count it.
`--optimize` (with `--backend compile`) hands the passing module to the `--fallback` LLM and
asks for a faster version with exactly the same behaviour:

```bash
zspec2py generate ../examples/numbers_to_words.z -o out/numbers_to_words.py --optimize
```

A candidate is kept only if

1. it passes the conformance checker,
2. it behaves exactly like the compiled module when both are driven with the same random
   operation sequences, including the spec's own numbers and one either side of them
   (three seeds, twice the usual number of runs and steps): the same refusals, the same
   outputs, the same abstract state after every call; where the spec allows several
   answers, it must make the same choice, and
3. it spends at most 1/1.1 of the time in its operations on those calls.

A failing or different candidate goes back to the LLM with the failure or the first
difference, for up to three rounds. If none passes, the compiled module stays, so the
worst case is a wasted LLM call, never wrong code. The checker and the comparison
sample inputs rather than prove anything, so a bug on an input neither tries is still
possible, but the comparison makes it unlikely. A `%% driver:` main() is kept as it is.

The comparison is also a command of its own, for any two implementations of a spec:

```bash
zspec2py compare ../examples/bounded_queue.z out/queue_a.py out/queue_b.py
```

It prints `SAME on N steps`, or the first step where they differ, and the time each spent
in its operations.

## Command-line programs (`%% driver:`)

By default the output is a class you import. To get a runnable program as well,
describe it in the spec with a `%% driver:` block: informal English, any number of
`%%` lines, like the one at the top of the guessing game. The generator then also
writes a `main()`, so `python out/guess_game.py` plays the game, something like:

```
Your guess (1-100): 50
too high
Your guess (1-100): 25
too low
Your guess (1-100): 37
correct
You got it in 3 guesses.
```

The driver is not formal Z, so the conformance harness still checks only the class
(main() runs only under `if __name__ == "__main__"`). The generator does check that
`main()` and the guard are there and asks again if they are missing. Other `%%`
lines are ignored by the parser, so you can use `%% note:` for comments to readers.

## The generated program's interface

For the guessing game the module must have:

```python
class PreconditionError(Exception): ...

class Game:                            # the state schema
    def __init__(self, s): ...         # establishes InitGame; Init's input s? becomes s
    def abstract_state(self) -> dict:  # {"secret": int, "guesses": int, "won": bool}
    def guess(self, g) -> dict:        # Guess: input g?, returns {"r": "tooLow" | ...}

def main(): ...                        # only when the spec has a %% driver: block
```

A spec with axiomatic definitions also needs a module-level
`CONSTANTS = {"capacity": 3, ...}` (see `bounded_queue.z`).

* Method names are the operation names in snake_case; inputs drop the `?`; outputs
  are returned as a dict keyed by the name without the `!`.
* An output that the case taken leaves unconstrained can be left out of the dict (or
  set to `None`). Example (from `birthday_book.z`): in `(FindBirthday and Success) or NotKnown`, the
  `not_known` case says nothing about `date!`, so `{"result": "not_known"}` is right.
  The checker accepts an omission only if the schema holds for *every* value of that
  output, so leaving out a value the spec pins down still fails. Elements of a given
  set can't be invented: a program only has the ones it received or stored.
* Partial operations raise `PreconditionError` when their precondition is false and
  must leave the state unchanged: `guess(50)` after a win must raise it.
* `Init`'s inputs become constructor parameters (`s?` gives `Game(s)`); the checker
  passes in values that satisfy Init's precondition.
* `BOOL` is built in, with constants `TRUE` and `FALSE`, and maps to Python
  `True`/`False`. A free type you declare as `BOOL ::= TRUE | FALSE` (any name, any
  case of the constants) works the same way.
* Values: given-set elements are opaque (strings in tests), other free-type constants are
  their names as strings, sets are `set`, functions are `dict`, relations are sets of
  tuples, sequences are `list`.

**Which schemas become what.** The state is the schema that operations name with
`Delta`/`Xi`. Init is the schema that includes `State'` (preferably named `Init…`).
Operations are the schemas with `Delta`/`Xi` that are not parts of a larger
operation, so in `birthday_book.z`, `RAddBirthday == (AddBirthday and Success) or AlreadyKnown` gives the
one method `r_add_birthday`, not three. Run `zspec2py parse` to see the result.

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
* Not supported yet: generic definitions, `lambda`/`mu`/`let`, free types with
  constructors, schema hiding/piping/composition, and more than one state schema.

## Layout

```
src/zspec2py/lexer.py      tokens, newline handling
src/zspec2py/parser.py     paragraphs, declarations, predicates, expressions
src/zspec2py/spec.py       schema inclusion, Delta/Xi, decoration, schema calculus; finds state/Init/ops
src/zspec2py/evaluator.py  finite evaluation of Z predicates over Python values
src/zspec2py/checker.py    random-sequence conformance harness; compare() for --optimize
src/zspec2py/compiler.py   the deterministic compiler (--backend compile)
src/zspec2py/generator.py  prompts, Claude and Ollama backends, the generate/check/repair loop
src/zspec2py/cli.py        the zspec2py command (parse, check, compare, generate)
../examples/               birthday_book.z (robust ops), bounded_queue.z (partial ops, constants, sequences),
                           guess.z (BOOL, Init with an input), guess_game.z (with a driver),
                           guess_braces.z (brace style)
tests/                     parser/evaluator, checker (good and buggy implementations), generator loop
                           (both backends, with fake servers), compiler (every example), --optimize
out/                       your generated programs (ignored by .gitignore)
```
