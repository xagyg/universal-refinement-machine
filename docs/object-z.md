# Object-Z

A `.oz` file, or any spec read with `--dialect objectz`, can also hold Object-Z
classes. There is no standard ASCII form of Object-Z (it is normally written in LaTeX),
so this dialect uses the same ASCII as the rest of the language (see
[language.md](language.md)), with a few keywords for the class structure.

## Classes

```
[ITEM]

class Queue {
  visible (items, INIT, Join, Leave)

  capacity : N1 | capacity <= 5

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

The parts come in this order, and each is optional:

| Object-Z | ASCII | Notes |
|---|---|---|
| class `C[X]` | `class C[X] { … }` | generic parameters become given sets |
| visibility list `↾(a, Op)` | `visible (a, INIT, Op)` | without it, everything is visible; it is not inherited |
| inherited class | `inherit A` or `inherit A[new/old]` | one line per parent; `[new/old]` renames |
| local definitions | ordinary Z paragraphs | given sets, free types, abbreviations, `name : T \| P` constants |
| state schema | `state { … }` | |
| secondary variables | a line `Delta` inside `state`, then their declarations | any operation may change them; the invariant fixes them |
| `INIT` | `INIT { … }` | predicates over the state, unprimed; inputs such as `k? : N` become constructor parameters |
| operation with `Δ(x, y)` | `op Name { Delta(x, y); … }` | primary variables not in the list stay unchanged |
| operation defined by an expression | `Name == expr` | see below |

`Delta(x, y)` with parentheses is the Object-Z Δ-list; plain `Delta S` keeps its Z
meaning. An operation with no `Delta(...)` changes nothing.

Classes are written only in this brace form; a `+==` box class is an error. Box syntax
still works for plain Z schemas in `.oz` files, and a class can use them.

A class that inherits from another gets its state, invariant, `INIT` and operations.
An operation it defines again is **conjoined** with the inherited one, so both
predicates must hold, and operations defined by expressions in the parent use the new
definition.

## Objects and operation expressions

| Object-Z | ASCII | Meaning |
|---|---|---|
| `a : C` | `a : C` | a reference to an object of class `C` (exactly `C`) |
| `a : ↓C` | `a : poly C` | `C` or any class that inherits from it |
| `a : C©` | `a : own C` | this object owns `a`, and nothing else does |
| `a.x` | `a.x`, `a.x'` | attribute `x` of `a` before (and after) the operation, if `x` is visible |
| `a.INIT` | `a.INIT` | `a` is in its initial state |
| `a.Op` | `a.Op` | `a` does its operation `Op`; inputs and outputs are shared by name |
| `∧` | `and` | both operations; inputs and outputs with the same name are shared |
| `[]` | `[]` or `or` | one of the enabled operations |
| `‖` | `\|\|` | together; an output `x!` of one is the input `x?` of the other, and is hidden |
| `‖!` | `\|\|!` | the same, but `x!` stays an output |
| `⨟` | `;;` | one after the other; the first's `x!` is the second's `x?`, and is hidden |
| `[D \| P] • Op` | `[D \| P] @ Op` | `Op` with extra declarations and a predicate |
| `∧ a : s • a.Op` | `and a : s @ a.Op` | `Op` on every object in `s`; also `[] a : s @ a.Op` |

`and` binds tightest, then `||` and `||!`, then `[]`, then `;;`, so `A [] B ;; C` is
`(A [] B) ;; C`. The types `P C`, `F C`, `seq C` and `X -+> C` work as usual, and the
modifiers combine in that order: `accts : F own poly Account`.

```
class Bank {
  visible (accts, INIT, Open, Transfer, PayAll)

  state { accts : F own poly Account }
  INIT { accts = {} }

  op Open { Delta(accts); a? : poly Account | a? notin accts; a?.INIT; accts' = accts union {a?} }

  Transfer == [from?, to? : poly Account | from? in accts; to? in accts; from? /= to?]
                @ (from?.Withdraw and to?.Deposit)
  PayAll == and a : accts @ a.Deposit
}

%% system: Bank
```

`%% system: Bank` names the class that is checked last, as the whole system. Without
it, that is the last class in the file.
[`examples/bank.oz`](../examples/bank.oz) and [`examples/shapes.oz`](../examples/shapes.oz)
are complete examples.

## Generated code

Each class becomes a class in the target language, with the same name, and a class
that inherits in the spec inherits in the code.

| Spec | Python | C# |
|---|---|---|
| `INIT` (with any inputs) | `__init__(self, …)` | constructor |
| visible operation `Deposit` | `def deposit(self, amt)` | `public void Deposit(long amt)` |
| an operation with outputs | returns a dict of the outputs | returns `Dictionary<string, object?>` |
| state | `abstract_state()` | `AbstractState()` |
| `a : C`, `own C`, `poly C` | the object itself | the object itself |
| `F own Account` | a `set` of objects | `HashSet<Account>` |
| failed precondition | `raise PreconditionError` | `throw new PreconditionException(…)` |
| an input named after a keyword | `from?` is `from_` | `class?` is `@class` |

`abstract_state()` returns objects as the objects themselves, not copies or ids; `=`
between objects is identity. Operations that are not visible are not called.

## What the checker checks

Each class is checked on its own, in the order written, and then the system class;
checking stops at the first class that fails. Objects are named `Account#1`,
`Account#2`, ... in the order the checker first sees them. Besides the checks for plain
Z (types, invariant, `INIT`, each operation's predicate, and refusals only when the
precondition is false), it checks:

* every object it has seen, not only the one being driven, satisfies its class's
  types and invariant
* **containment:** an object reached through an `own` reference has exactly one owner
* **frame:** an object that changed must have had an operation applied to it (`a.Op`
  or `and a : s @ a.Op`) that holds
* a refused call leaves every object unchanged

Inputs of class type are objects the state refers to, other objects already made, or
new objects made with the class's constructor (any subclass, for `poly C`). Before any
class is driven, the checker looks for every class, method and constructor, and for
each spec inheritance in the code, so one report lists all that is missing.

`||`, `||!` and `;;` are turned into plain predicates when the spec is loaded. The
value passed from `x!` to `x?` appears as `x~`, and the middle state of `;;` as `v''`.
Both are removed wherever an operation defines them (`v'' = v + 1`), so
`Hop == Move ;; Move` becomes `x' = (x + dx?) + dx?`. Where they can't be removed, as
in `(A [] B) ;; C`, they stay as `exists`; over an infinite type such as `N` that part
is skipped with a warning.

## Not supported

These are reported as errors ("not supported yet") or, for the last items, not
available:

* distributed `;;` (`;; a : s @ a.Op`)
* `;;` over operations of other objects (`a.Op ;; b.Op`)
* passing a value with `||` or `||!` into or out of an operation of another object
  (`a.Out || b.In`)
* `self`, hiding (`Op \ (x!)`) in operation expressions, history invariants, and class
  union types beyond `poly`
* checking that objects survive a step
