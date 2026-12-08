-- Shapes on a canvas, in Object-Z. It shows inheritance, a redefined operation
-- (Pinned.Move adds to Shape.Move), polymorphism (poly Shape), and the operation
-- operators ;; (one after the other), || (together, passing a value) and ||!
-- (together, keeping the value as an output).

class Shape {
  visible (x, y, INIT, Move, Where, Diagonal, Probe, Hop)

  state { x : Z; y : Z }
  INIT { x = 0; y = 0 }

  op Move { Delta(x, y); dx?, dy? : Z | x' = x + dx?; y' = y + dy? }
  op Where { px!, py! : Z | px! = x; py! = y }

  -- Mark and Align are helpers, not visible: Diagonal passes Mark's m! to Align's m?
  op Mark { m! : Z | m! = x }
  op Align { Delta(y); m? : Z | y' = m? }

  Diagonal == Mark || Align
  Probe == Mark ||! Align
  Hop == Move ;; Move
}

class Circle {
  inherit Shape
  visible (x, y, r, INIT, Move, Where, Diagonal, Probe, Hop, Grow)

  state { r : N1 }
  INIT { r = 1 }

  op Grow { Delta(r); k? : N1 | r' = r * k? }
}

class Square {
  inherit Shape
  visible (x, y, side, INIT, Move, Where, Diagonal, Probe, Hop, Grow)

  state { side : N1 | side <= 10 }
  INIT { side = 1 }

  op Grow { Delta(side); k? : N1 | side * k? <= 10; side' = side * k? }
}

-- A pinned shape moves only up and down: its Move is Shape's Move and dx? = 0.
class Pinned {
  inherit Shape
  visible (x, y, INIT, Move, Where, Diagonal, Probe, Hop)

  op Move { dx? : Z | dx? = 0 }
}

class Canvas {
  visible (shapes, INIT, Add, MoveAll, Nudge)

  state { shapes : F own poly Shape }
  INIT { shapes = {} }

  op Add {
    Delta(shapes)
    s? : poly Shape
    ---
    s? notin shapes
    s?.INIT
    shapes' = shapes union {s?}
  }

  MoveAll == and s : shapes @ s.Move
  Nudge == [s? : poly Shape | s? in shapes] @ s?.Move
}

%% system: Canvas
