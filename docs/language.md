# The ASCII Z language

This is the one reference for the ASCII Z dialect that both implementations read
(`python/`, zspec2py, and `csharp/`, zspec2cs). The specs in `../examples/` use it.

## Schemas

Box schemas, as in `../examples/guess_game.z`. The `|` sidebars are optional, so these
two boxes are the same:

```
+-- Game ---              +- Game --
| secret : N              secret : N
| guesses : N             guesses : N
| won : BOOL              won : BOOL
|---                      ---
| 1 <= secret <= 100      1 <= secret <= 100
+---                      +-
```

* **open:** `+`, one or more hyphens, the name, optional trailing hyphens
* **divider** between declarations and predicates: three or more hyphens alone on a
  line, optionally after `|` (a line of just `--` is an empty comment)
* **close:** `+` and one or more hyphens alone on a line

A leading `|` is allowed on any line, and spaces around tokens don't matter. In
`Guess`, the lines ending in `or` continue onto the next line, so the three cases
form one predicate.

There is also a brace style, which you can mix with boxes in one file
(`../examples/guess_braces.z` is the whole game written this way):

```
schema Game {
  secret : N
  guesses : N
  won : BOOL
  ---
  1 <= secret <= 100
}
```

The divider is `|` or three or more hyphens. Layout is free: the
body can start right after `{`, the closing `}` can end any line, and a short schema
fits on one line (use `;` between declarations or predicates on the same line).
`|` reads best in one-liners and `---` in multi-line schemas:

```
schema Point { x : N; y : N | x <= y }
```

The first `|` outside brackets is the divider; later ones belong to the predicates
(`forall x : S | P @ Q`, `{n : known | ...}`), and a `|` inside a declaration's
brackets, as in `x : {n : N | n < 5}`, is not a divider. On a line with other text,
`---` needs spaces around it. There is no `where`.
Set braces inside the schema, such as `{n : known | birthday(n) = today?}`, are
matched up, so they don't close it. Nothing but a comment may follow the closing `}`.

An axiomatic definition is a box with no name (`+-` … `+-`), or `axdef { … }` in
brace style. Other paragraphs:

```
[NAME, DATE]                                  -- given sets
REPORT ::= ok | already_known | not_known     -- free type (enumeration)
limit == 10                                   -- abbreviation
Success == [ result! : REPORT | result! = ok ]           -- horizontal schema
RAdd == (AddBirthday and Success) or AlreadyKnown        -- schema calculus
```

Lines in the predicate part are joined with `and`. A line continues the previous one
if either ends/starts with an operator or brackets are open. `-- ` starts a comment.
Lines starting with `%%` are annotations the parser skips: `%% driver:` (see above)
and `%% note:` for remarks to readers.

| Meaning | ASCII |
|---|---|
| logic | `and` `or` `not` `=>` `<=>` `true` `false` |
| quantifiers | `forall x : S \| P @ Q`, `exists`, `exists1` |
| relations | `=` `/=` `<` `<=` `>` `>=` `in` `notin` `subseteq` `subset` |
| sets | `{}` `{a, b}` `{x : S \| P @ e}` `union` (`\/`) `inter` (`/\`) `\` `#` `P` `P1` `F` `F1` `a .. b` `cross` |
| numbers | `N` `N1` `Z` `+` `-` `*` `div` `mod` `max` `min` |
| functions & relations | `<->` `-->` `-+>` `>->` `>+>` `-->>` `>->>` `\|->` `dom` `ran` `f(x)` `R~` `R(\| S \|)` `++` (override) `<\|` `<-\|` `\|>` `\|>>` |
| sequences | `seq` `seq1` `iseq` `<>` `<a, b>` `^` `head` `tail` `last` `front` `rev` `s(i)` |
| other | `(a, b)` `first` `second` `if P then e1 else e2` |
| booleans | `BOOL` with `TRUE` `FALSE` (built in; Python `True`/`False`, C# `true`/`false`) |
| decorations | `x'` after, `x?` input, `x!` output |

Not-equals is only `/=`. `!=` is rejected, because `!` belongs to the name before it:
`r!=true` reads as the output `r!` equals `true`, and a `!` name the schema doesn't
declare is reported as an error that suggests `/=`.

A quantifier's body stops at the end of its line; put it in parentheses to span lines.

## Object-Z

A `.oz` file, or any spec read with `--dialect objectz`, can also hold Object-Z classes
in brace style:

```
class Queue {
  visible (items, INIT, Join)
  capacity : N1 | capacity <= 5
  state { items : seq ITEM | #items <= capacity }
  INIT { items = <> }
  op Join { Delta(items); x? : ITEM | #items < capacity; items' = items ^ <x?> }
}
```

Classes are written only in this brace form; a `+==` box class is an error. Box
syntax still works for plain Z schemas in `.oz` files.

A class can refer to objects of other classes: `a : C` (exactly `C`), `a : poly C` (`C`
or a subclass) and `a : own C` (owned by this object and nothing else), also inside
`F`, `P` and `seq`. `a.x` is an attribute of `a` (`a.x'` after the operation), `a.INIT`
says `a` is in its initial state, and `a.Op` applies `a`'s operation `Op`:

```
Transfer == [from?, to? : poly Account | from? in accts; to? in accts; from? /= to?]
              @ (from?.Withdraw and to?.Deposit)
PayAll == and a : accts @ a.Deposit
```

Operations can also be combined with `A [] B` (whichever is enabled), `A || B` (together,
with an output `x!` of one passed to the input `x?` of the other and hidden), `A ||! B`
(the same, but `x!` stays an output) and `A ;; B` (one after the other, with `A`'s `x!`
passed to `B`'s `x?`). `and` binds tightest, then `||` and `||!`, then `[]`, then `;;`.

```
Diagonal == Mark || Align
Hop == Move ;; Move
```

[`examples/bank.oz`](../examples/bank.oz) and [`examples/shapes.oz`](../examples/shapes.oz)
are complete examples.
[object-z.md](object-z.md) has the design and what is supported so far.
