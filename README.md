# Universal Refinement Machine

Write a Z or Object-Z specification in plain ASCII; get a program that implements it, checked
against the spec on every step. The same spec language drives two implementations:

| | language it writes | folder | command |
|---|---|---|---|
| **zspec2py** | Python | [python/](python/README.md) | `zspec2py` / `python -m zspec2py` |
| **zspec2cs** | C# | [csharp/](csharp/README.md) | `dotnet run --project csharp\src\ZSpec2Cs --` |

Both work the same way: parse the spec, have an LLM (Claude or a local Ollama model)
write the code, drive it with random operation sequences while evaluating the spec's
own predicates, and send any counterexample back to the model until the code passes.

## Layout

```
examples/     the shared .z (Z) and .oz (Object-Z) specs both implementations are tested against
docs/         language.md: the ASCII Z dialect; object-z.md: Object-Z classes
python/       zspec2py (src/, tests/, pyproject.toml)
csharp/       zspec2cs (src/, tests/, zspec2cs.sln)
```

## Quick start

```powershell
# Python
cd python
pip install -e .[test]
python -m zspec2py parse ..\examples\guess_game.z
python -m pytest

# C#
cd ..\csharp
dotnet run --project src\ZSpec2Cs -- parse ..\examples\guess_game.z
dotnet test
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
