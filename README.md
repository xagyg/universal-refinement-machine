# Universal Refinement Machine

Write a Z or Object-Z specification in plain ASCII; get a program that implements it, checked
against the spec on every step. The same spec language drives two implementations:

| | language it writes | folder | command |
|---|---|---|---|
| **zspec2py** | Python | [python/](python/README.md) | `urm python ...` |
| **zspec2cs** | C# | [csharp/](csharp/README.md) | `urm csharp ...` |

Both work the same way: they turn the spec into code, then drive the code with random
operation sequences while evaluating the spec's own predicates, and send any
counterexample back to the LLM until the code passes. The `generate` command's main
options choose who writes the code:

| Option | Description |
|---|---|
| `--backend compile` | The default. A deterministic compiler translates the schemas straight into code, the same code every time, with no LLM. |
| `--backend claude`, `--backend ollama` | Claude or a local Ollama model writes all of the code. |
| `--fallback ollama`, `--fallback claude`, `--fallback none` | With `compile`: the LLM that writes only what the compiler can't translate, such as a `%% driver:` main(). Ollama is the default; `none` never calls an LLM. |
| `--optimize` | With `compile`: asks the fallback LLM for a faster version, kept only if it passes the checker and behaves exactly like the compiled code on the same calls. |

See [python/README.md](python/README.md#compiling-without-an-llm---backend-compile-the-default)
and [csharp/README.md](csharp/README.md#compiling-without-an-llm---backend-compile-the-default)
for every option.

## Layout

```
urm, urm.ps1, urm.cmd   the launcher: run either implementation from any folder
examples/     the shared .z (Z) and .oz (Object-Z) specs both implementations are tested against
docs/         language.md: the ASCII Z dialect; object-z.md: Object-Z classes
python/       zspec2py (src/, tests/, pyproject.toml)
csharp/       zspec2cs (src/, tests/, zspec2cs.sln)
```

## Quick start: play a game

`examples/guess_game.z` is a number-guessing game: the program picks a secret number
from 1 to 100, and you guess until you find it. From the repository folder, generate it
and run it:

```powershell
urm python generate examples\guess_game.z -o out\guess_game.py
python out\guess_game.py
```

This needs [Ollama](https://ollama.com) installed and running (`ollama pull qwen3-coder`
once): the compiler writes the game's rules, and Ollama writes only `main()`, the part
that reads your guesses and prints the answers.

Type a number from 1 to 100 and press Enter. The program answers `too low`, `too high`
or `correct`, and asks again if you type anything else. When you guess right it prints
`You got it in <n> guesses.` and stops. Halving the range each time (50, then 25 or 75,
and so on) always wins in seven guesses or fewer.

No Ollama? With `--fallback none` no LLM is called and there is no `main()`, but you
can play by calling the game's class from Python:

```powershell
urm python generate examples\guess_game.z -o out\guess_game.py --fallback none
cd out
python -c "from guess_game import Game; g = Game(42); print(g.guess(50), g.guess(42))"
# {'r': 'tooHigh'} {'r': 'correct'}
```

The C# version is the same, with a folder instead of a file:

```powershell
urm csharp generate examples\guess_game.z -o out\guess_game_cs
dotnet run --project out\guess_game_cs
```

### What's happening under the hood

```powershell
urm python parse examples\guess_game.z                     # the state, operations and interface the spec implies
urm python generate examples\guess_game.z -o out\guess_game.py   # compile, then check against the spec
urm python check examples\guess_game.z out\guess_game.py   # re-check any time
```

`parse` shows what the spec asks for: the state, its initialisation, the operations
and the class interface they imply. `generate` compiles the schemas into code, hands
only the `%% driver:` main() to the LLM, then runs the conformance checker, which drives
the code with random sequences of guesses and evaluates the spec's own predicates after
every step. `check` runs the same checker on any implementation, generated or written
by hand.

### The `urm` launcher

`urm` runs either implementation, from any folder. The first word picks the language:
`python` (or `py`) or `csharp` (or `cs`, `c#`), with or without a leading `-`, so
`urm -csharp ...` works too. Leave it out and you get Python. Everything after it goes
to the tool unchanged, and file paths are relative to the folder you are in, not the
repository. `urm` on its own prints a short usage; `urm python --help` and
`urm csharp --help` list each tool's commands.

There are three versions of the launcher, one per shell:

| shell | file | run it as |
|---|---|---|
| PowerShell | `urm.ps1` | `urm` (on PATH) or `.\urm` |
| Command Prompt | `urm.cmd` (calls `urm.ps1`) | `urm` |
| bash (Linux, macOS, Git Bash) | `urm` | `urm` (on PATH) or `./urm` |

To type plain `urm` everywhere, add the repository folder to your PATH. The Python
side runs straight from `python\src`, so it needs no `pip install` (install
`anthropic` if you use the Claude backend). The C# side uses `dotnet run`, so it
needs the .NET 8 SDK and builds on first use.

### Tests

Each implementation's tests run from its own folder:

```powershell
cd python;    pip install -e .[test]; python -m pytest
cd ..\csharp; dotnet test
```

See each folder's README for generating and checking programs, the backends, and
the shape of the generated code.

## The language

[docs/language.md](docs/language.md) covers box and brace schemas, the `---` and `|`
dividers, paragraphs, and the ASCII operator table. Not-equals is only `/=`.
[docs/object-z.md](docs/object-z.md) covers Object-Z classes in `.oz` files: the
syntax, the code they become, and what the checker checks for objects.

## Cite

If you use the Universal Refinement Machine in your work, please cite it. The same
details are in [CITATION.cff](CITATION.cff), which GitHub shows as "Cite this repository".

> Brad Long. *Universal Refinement Machine*. 2026. https://github.com/xagyg/universal-refinement-machine

```bibtex
@software{long_universal_refinement_machine_2026,
  author = {Long, Brad},
  title  = {Universal Refinement Machine},
  year   = {2026},
  url    = {https://github.com/xagyg/universal-refinement-machine},
  note   = {Turns Z specifications into working Python or C# code, using an LLM to
            write the code and the spec itself to check it}
}
```
