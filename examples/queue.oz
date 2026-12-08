-- The bounded FIFO queue of bounded_queue.z as an Object-Z class.
-- Join and Leave are partial operations: an implementation raises
-- PreconditionError when their precondition fails.

[ITEM]

class Queue {
  visible (items, INIT, Join, Leave, Size)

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

  op Leave {
    Delta(items)
    x! : ITEM
    ---
    items /= <>
    x! = head items
    items' = tail items
  }

  op Size { n! : N | n! = #items }
}
