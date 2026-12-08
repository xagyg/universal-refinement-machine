# Object-Z support: design sketch

Status: all six steps of §7 are implemented in both zspec2py and zspec2cs. A `.oz`
file (or `--dialect objectz`) can hold brace-style classes with `visible`, `inherit`
(with renaming), `state` (with secondary variables), `INIT`, `op` with `Delta(...)`, class
constants and generic parameters. Classes can refer to objects (`a : C`, `poly C`,
`own C`, `a.x`, `a.x'`, `a.INIT`, `a.Op`), and operations can be built with `and`, `[]`,
`||`, `||!`, `;;`, scope enrichment `[D | P] @ Op` and distributed `and a : s @ a.Op`.
The checker keeps a heap of every object it has seen, checks each class on its own and
then the system class, and adds frame and containment checks. The generator writes an
Object-Z prompt with every class's interface and the Object-Z rules.
[`examples/queue.oz`](../examples/queue.oz) gives the same results as `bounded_queue.z`.
[`examples/bank.oz`](../examples/bank.oz) and
[`examples/shapes.oz`](../examples/shapes.oz) each have a good implementation and five
bad ones in each language (`tests/impls/bank_*`, `tests/impls/shapes_*`), each caught
with the expected kind of failure. Not yet (rejected with a message saying so):
distributed `;;`, `;;` over operations of other objects, and passing a value with `||`
or `||!` into or out of an operation of another object (`a.Out || b.In`).

## 1. Is there an ASCII Object-Z?

No standard one. Object-Z is written in LaTeX, using the `oz.sty` package (on CTAN
as `objectz`), and tools read that LaTeX or work graphically:

* ISO/IEC 13568:2002 defines three markups for **plain Z**: LaTeX, Unicode and an
  ASCII "e-mail" markup. Object-Z is not part of the standard, so none of them covers
  class boxes, visibility lists, `Δ(x, y)` lists, `↓C`, `©` or the operation
  operators (`[]`, `||`, `⨟`).
* Community Z Tools (CZT) has an Object-Z extension, but its input is the LaTeX
  markup. I found no ASCII markup for it.
* TOZE, the Object-Z editor, is a WYSIWYG editor. You type symbols from a palette
  or as `%keyword%`, so it has no file format meant for people to write by hand.

So URM would define its own ASCII syntax. The proposal below extends the existing
ASCII Z dialect ([language.md](language.md)) and does not replace it: every plain Z
spec stays valid. Classes are written only in brace style, and plain Z schemas
keep both the box and brace styles, in `.oz` files too.

## 2. Where it lives

* Same repo, same parser, evaluator, checker and repair loop. Object-Z is a
  **dialect** of the existing language.
* A file is Object-Z if its extension is `.oz` or the command has
  `--dialect objectz`. The words `class`, `state`, `INIT`, `op`, `visible`,
  `inherit`, `poly`, `own` and `self` are reserved only in that dialect, so existing
  `.z` specs can keep using them as names.
* Examples go in `examples/` as `*.oz`. Tests go next to the plain Z tests in both
  `python/tests/` and `csharp/tests/`.
* A history invariant (temporal logic over a class's runs) would be a reason to
  split it off later. It is out of scope here (see §8).

## 3. The ASCII syntax

### 3.1 A class in brace style

```
[ITEM]

class Queue {
  visible (items, INIT, Join, Leave)      -- the visibility list (Object-Z ↾)

  capacity : N1 | capacity <= 5          -- a class constant (local axdef)

  state {
    items : seq ITEM
    ---
    #items <= capacity
  }

  INIT { items = <> }

  op Join {
    Delta(items)
    x? : ITEM
    ---
    #items < capacity
    items' = items ^ <x?>
  }

  op Leave { Delta(items); x! : ITEM | items /= <>; x! = head items; items' = tail items }
}
```

The parts appear in Object-Z order, and each part is optional:

| Object-Z | ASCII | Notes |
|---|---|---|
| class box `C[X]` | `class C[X] { … }` | generic parameters as in Z |
| visibility list `↾(a, Op)` | `visible (a, INIT, Op)` | omitted means everything is visible |
| inherited class | `inherit A` / `inherit A[x/y]` | one line per parent; `[new/old]` renames |
| local definitions | ordinary Z paragraphs inside the class | types, abbreviations, `name : T \| P` constants |
| state schema (unnamed box) | `state { … }` | |
| secondary variables (after `Δ` in the state) | a line `Delta` inside `state`, then declarations | derived variables. Any operation may change them, but the invariant fixes them |
| `INIT` | `INIT { … }` | predicates only, no primes, as in Object-Z |
| operation with `Δ(x, y)` | `op Name { Delta(x, y); … }` | variables not in the list stay unchanged |
| operation defined by expression | `Name == expr` inside the class | see §3.3 |

`Delta(x, y)` with parentheses is the Object-Z Δ-list. Plain `Delta S` keeps its
plain Z meaning, so the two can't be confused. An operation with no `Delta(...)`
changes nothing, which is the same as Object-Z's implicit Ξ.

### 3.2 Classes are brace-only

A class has no box form. A class box would hold the state, `INIT` and operation
boxes, so you'd type boxes inside a box, which is awkward in ASCII and hard to keep
aligned. A box class would mean nothing that the brace form doesn't, so there is one
way to write a class and one parser path to maintain in both languages. A line
starting `+==` is rejected with a message that points to the brace form.

Plain Z schemas keep their box syntax, including in `.oz` files, so a class can sit
next to `+-- Name ---` schemas and use them.

Another class, used again in 3.4:

```
class Account {
  visible (bal, INIT, Deposit, Withdraw)

  state { bal : N }
  INIT { bal = 0 }

  op Deposit { Delta(bal); amt? : N1 | bal' = bal + amt? }

  op Withdraw {
    Delta(bal)
    amt? : N1
    ---
    amt? <= bal
    bal' = bal - amt?
  }
}
```

### 3.3 Objects, operations on them, and operation operators

| Object-Z | ASCII | Meaning |
|---|---|---|
| `a : C` | `a : C` | a reference to an object of class `C` (exactly `C`) |
| `a : ↓C` | `a : poly C` | `C` or any class that inherits from it |
| `a : C©` | `a : own C` | contained: this object owns `a`, and nothing else does |
| `a.x` | `a.x` | attribute `x` of `a` (only if `x` is visible in `C`) |
| `a.Op` | `a.Op` | promote `C`'s operation `Op` to `a` |
| `a.INIT` | `a.INIT` | `a` is in its initial state (used in `INIT` and on fresh inputs) |
| `self` | `self` | this object |
| `∧` | `and` | operation conjunction; inputs and outputs with the same name are shared |
| `[]` | `[]` | choice: one of the enabled operations happens |
| `‖` | `\|\|` | parallel: one operand's `x!` feeds the other's `x?`, and both are hidden |
| `‖!` | `\|\|!` | parallel, but the outputs stay visible |
| `⨟` | `;;` | sequence: the first operation's after state is the second's before state |
| `[D \| P] • Op` | `[D \| P] @ Op` | scope enrichment (`@` already stands for `•`) |
| `∧ a : s • a.Op` | `and a : s @ a.Op` | distributed conjunction, also `[]` and `;;` |
| `Op \ (x!)` | `Op \ (x!)` | hiding, as in Z |

Binding, tightest first: `and`, then `||` and `||!`, then `[]` (and `or`), then `;;`.
So `A [] B ;; C` is `(A [] B) ;; C`; use parentheses when in doubt.

The types `P C`, `F C`, `seq C` and `X -+> C` work as usual, and the modifiers combine
in that order: `accts : F own Account`, `shapes : seq poly Shape`.

### 3.4 A system of classes

```
-- bank.oz: accounts owned by a bank, transfers between them.

class Account { … as in 3.2 … }

class Bank {
  visible (accts, INIT, Open, Transfer, PayAll)

  state { accts : F own Account }
  INIT  { accts = {} }

  op Open {
    Delta(accts)
    a? : Account
    ---
    a? notin accts
    a?.INIT
    accts' = accts union {a?}
  }

  Transfer == [from?, to? : Account | from? in accts and to? in accts and from? /= to?]
                @ (from?.Withdraw and to?.Deposit)

  PayAll == and a : accts @ a.Deposit
}

%% system: Bank
```

`Transfer` shares the input `amt?` between the two promoted operations. `PayAll`
deposits the same `amt?` into every account, and its precondition is that every
`Deposit` is enabled. `%% system: Bank` names the class the checker drives as the
top level. Without it, the system class is the one no other class refers to, or the
last class if that is ambiguous.

## 4. Meaning: how classes flatten

`spec.py` gains a `Class` beside `Schema`:

```
Class: name, params, visible, parents, constants, state (primary, secondary),
       init, operations {name -> Schema or op expression}, line
```

**Inheritance** is flattened when the spec is loaded, as Object-Z defines it:
parent and child state declarations are merged and their invariants conjoined,
the `INIT`s are conjoined, and an operation the child redefines is **conjoined** with
the parent's operation of the same name, so it is not replaced. Renaming
`inherit A[x/y]` is applied first. The flattened class is what the checker uses,
so it also sees the inherited constraints.

**Polymorphism.** `poly C` means a value whose class is `C` or a class that
inherits from `C`. The checker needs the inheritance graph only for this.

**Plain Z inside a class.** Each operation becomes a `Schema` over the class's
state. `Delta(x, y)` adds `v' = v` for every primary variable not listed. Promoted
operations, `a.x` and the operation operators are new expression kinds for the
evaluator (§6).

**Regression gate.** A `.oz` file with one class and no references must load into
the same state, Init and operations as the matching `.z` spec. `queue.oz` and
`bounded_queue.z` should give identical harness results.

## 5. Generated code

Each class becomes a class in the target language. The interface follows today's
single class interface, applied to each class:

| Spec | Python | C# |
|---|---|---|
| class `Account` | `class Account:` | `public class Account` |
| `inherit Account` | `class Savings(Account):` | `public class Savings : Account` |
| `INIT` (+ any `?` inputs, a URM extension as for Init today) | `__init__(self, …)` | constructor |
| visible operation `Deposit` | `def deposit(self, amt) -> dict` | `public Dictionary<string, object?> Deposit(…)` |
| non-visible operation | `def _deposit(…)` | `private` method |
| visible attribute `bal` | read-only property | `public … Bal { get; }` |
| state | `abstract_state() -> dict` | `AbstractState()` |
| `a : C`, `own C`, `poly C` | attribute holding the object | field of type `C` |
| `F own Account` | `set` of objects | `HashSet<Account>` with reference equality |
| failed precondition | `raise PreconditionError` | throws the existing precondition exception |
| `=` on objects | `is` | `ReferenceEquals` |

`abstract_state()` returns object references as the objects themselves, not as
copies or ids. The checker works out identity on its side, so the generated code
needs no id scheme. `from?` clashes with a keyword in both languages: Python uses
`from_` and C# uses `@from`, following one rule written into the prompt.

The LLM prompt lists the classes in dependency order with each class's interface,
and says that a redefined inherited operation must satisfy **both** predicates,
because the checker evaluates their conjunction.

Promoted operations become method calls: `Transfer` is
`from_.withdraw(amt); to.deposit(amt)`, and the prompt says that the whole operation
must fail before any change if either precondition fails. That is the
Object-Z meaning, and a common bug for LLMs to get wrong.

## 6. The checker with object state

The checker stays a random-sequence harness that evaluates the spec's own
predicates. What changes is that the state is a **heap** of objects instead of one
dict.

**Snapshots.** Before and after each step the checker walks every object reachable
from the system object, calls `abstract_state()` on each, and builds

```
heap = { Account#1: {bal: 40}, Account#2: {bal: 0}, Bank#1: {accts: {Account#1, Account#2}} }
```

`#n` ids are assigned by identity (`id()` in Python, `RuntimeHelpers.GetHashCode`
plus a reference table in C#), stable for the whole run. References in the
abstract state become `ObjRef(class, n)` values, which the evaluator treats as
opaque elements, like given-set elements today.

**Evaluating predicates.** `a.x` looks up `heap[a].x`, from the before heap for
unprimed and the after heap for primed (`a.x'`). `a.INIT` evaluates `C`'s
`INIT` on `heap[a]`. `a.Op` is checked by evaluating `Op`'s schema with `heap[a]`
before and after as its state. The operation operators use their Object-Z meanings:
`and` conjoins with shared names, `[]` needs one enabled operand that holds, `||`
existentially quantifies the communicated value, and `;;` existentially quantifies
the middle state, which the checker can't see, so it accepts the step if some
middle state exists among the values it can enumerate. Otherwise it reports
"unchecked" instead of a pass.

**The frame, which catches many bugs.** After a step, the checker checks that:

* each primary variable not in the operation's `Delta(…)` list is unchanged
* each object no promoted operation touched has the same abstract state
* objects that existed before still exist, unless the spec drops them from all
  references

**Containment.** After every step, each object reached through an `own` reference
must have exactly one owner and must not also be reachable through another
`own` path. Aliasing through plain `C` references is allowed.

**Generating inputs of class type.** Programs can't invent object references, just
as they can't invent given-set elements today. For an input `a? : C`, the checker
either picks an existing object of class `C` from the heap or constructs a fresh one
with `C`'s constructor, using random INIT inputs that satisfy its precondition. The
choice is random, weighted toward existing objects when the precondition mentions
membership (as in `from? in accts`). For `poly C` it picks any subclass. A fresh
object is how `Open`'s `a?` is supplied.

**Which classes are checked.**

1. Each class on its own, bottom-up: build it, run random sequences of its
   visible operations. This finds a bug in `Account` before it makes `Bank` fail.
2. The system class, with the full heap checks above.
3. For each `poly C`, the subclass's own checks. Behavioural subtyping (a
   subclass passes the superclass's checks) is **not** required, because Object-Z
   inheritance doesn't promise it. A `--check-subtyping` flag can turn it on.

**As built (steps 3 and 4).** A few points differ from the sketch above:

* Objects are numbered (`Account#1`) in the order the checker first sees them, by
  reference identity, and each run starts a new numbering. The heap holds every object
  seen in the run, including fresh objects made for inputs, not only those reachable
  from the system object.
* Each class is checked on its own first (`Account`, `Savings`, then `Bank`), and the
  check stops at the first class that fails. The report has statistics per class.
* Inputs of class type are, most of the time, objects the current state refers to,
  sometimes any existing object, and otherwise a fresh object. For most steps the
  checker makes up to 12 tries for inputs that meet the operation's explicit
  precondition, so that steps like `Transfer` succeed often enough to be tested.
* The frame for other objects: an object that changed must have had an operation
  promoted to it that held (`a.Op`, or `and a : s @ a.Op`). A refusal must leave the
  whole heap unchanged.
* `||`, `||!` and `;;` are flattened when the spec is loaded. The value passed from
  `x!` to `x?` is hidden as `x~` (kept as `x!` for `||!`), and the middle state of `;;`
  is `v''`. Both are existentially quantified and then removed by the one-point rule
  wherever the operations define them (`v'' = v + 1`), so `Hop == Move ;; Move`
  becomes `x' = (x + dx?) + dx?`. When the rule can't remove them, as in
  `(A [] B) ;; C`, the quantifier stays; over an infinite type such as `N` the checker
  can't enumerate it and skips that part with a warning.
* The generator's interface check runs for every class before any class is driven, so
  one report lists every missing class, method or constructor, and a class that should
  inherit from another but doesn't.
* Not checked yet: that objects survive a step.
* The explicit precondition of `a.Op` is `pre a.Op` (the precondition of `Op` for
  `a`), which the generator's precondition notes show as such.

**Counterexamples for the repair loop** show the before and after heaps, the call,
and the false conjuncts with object names, for example:

```
Bank.transfer(from=Account#1, to=Account#2, amt=50) raised no error but
  from?.Withdraw failed: amt? <= bal  with Account#1.bal = 40
  frame: Account#1.bal changed 40 -> -10
```

## 7. Implementation order

Each step ends with both implementations passing the same tests.

1. **Parser** (dialect gated, done): `class` in brace form; `visible`,
   `inherit`, `state`, `INIT`, `op`; `Delta(…)`; dotted names; `poly`/`own`;
   `[]`, `||`, `||!`, `;;`; `%% system:`.
2. **Model** (done): `Class`, inheritance flattening, Δ-list frames. Gate: `queue.oz` ≡
   `bounded_queue.z`.
3. **Evaluator** (done): `ObjRef`, heap lookup for `a.x` / `a.x'`, promoted operations and
   operation operators.
4. **Checker** (done): heap snapshots, frame and containment checks, object inputs,
   bottom-up class order, counterexample format.
5. **Generator** (done): multi-class prompt and interface checks, keyword escaping.
6. **Examples and docs** (done): `queue.oz`, `bank.oz` (references, containment,
   promotion, distributed `and`), `shapes.oz` (inheritance, `poly`, a redefined
   operation). A new Object-Z section in `language.md`.

Steps 1 to 4 can be tested with hand-written implementations in `tests/impls/`
(a good bank, one where `transfer` withdraws even when the deposit fails, one that
shares an account between two banks), as the plain Z checker is now.

## 8. Not in the first version

* History invariants and other temporal properties. They need a different checker,
  and that would be the point to consider a separate tool.
* Class union (`C1 ∪ C2`) as a type, beyond what `poly` covers.
* Recursive class definitions that need unbounded structures (a linked list of
  `Node`s works, but input generation is bounded by depth, as for sequences now).
* Refinement between two Object-Z classes. URM checks code against a spec, not one
  spec against another.

## 9. Decisions

Agreed with Brad on 2026-12-08:

1. **File detection**: a `.oz` extension, plus `--dialect objectz` for files
   without it. No automatic detection.

2. **Keyword spellings**, agreed as recommended:

| Concept | Spelling | Instead of |
|---|---|---|
| initial state block | `INIT { … }` | `init`: one spelling, matching `visible (INIT, …)` and `a.INIT` |
| state block | `state { … }` | an unnamed `{ … }` |
| operation block | `op Name { … }` | `schema Name { … }` or a bare `Name { … }` |
| visibility list (↾) | `visible (…)` | `\|^ (…)`, `export (…)` |
| inheritance | `inherit A` | `inherits A`, `extends A` |
| polymorphism (↓C) | `poly C` | `down C`, `C+` |
| containment (©) | `own C` | `owned C` |
| sequential composition (⨟) | `;;` | `then` |

3. **Classes are brace-only**: no `+==` box classes. Box syntax stays for plain Z
   schemas, including inside `.oz` files (see 3.2).
