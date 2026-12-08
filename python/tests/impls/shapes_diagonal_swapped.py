"""shapes.oz: Diagonal moves x onto the diagonal instead of y."""


class PreconditionError(Exception):
    pass


class Shape:
    def __init__(self):
        self.x = 0
        self.y = 0

    def abstract_state(self):
        return {"x": self.x, "y": self.y}

    def can_move(self, dx, dy):
        return True

    def move(self, dx, dy):
        if not self.can_move(dx, dy):
            raise PreconditionError
        self.x += dx
        self.y += dy

    def where(self):
        return {"px": self.x, "py": self.y}

    def diagonal(self):
        self.x = self.y

    def probe(self):
        self.y = self.x
        return {"m": self.x}

    def hop(self, dx, dy):
        if not self.can_move(dx, dy):
            raise PreconditionError
        self.move(dx, dy)
        self.move(dx, dy)


class Circle(Shape):
    def __init__(self):
        super().__init__()
        self.r = 1

    def abstract_state(self):
        return {**super().abstract_state(), "r": self.r}

    def grow(self, k):
        self.r *= k


class Square(Shape):
    def __init__(self):
        super().__init__()
        self.side = 1

    def abstract_state(self):
        return {**super().abstract_state(), "side": self.side}

    def grow(self, k):
        if self.side * k > 10:
            raise PreconditionError
        self.side *= k


class Pinned(Shape):
    def can_move(self, dx, dy):
        return dx == 0


class Canvas:
    def __init__(self):
        self.shapes = set()

    def abstract_state(self):
        return {"shapes": set(self.shapes)}

    def add(self, s):
        if s in self.shapes or s.abstract_state() != type(s)().abstract_state():
            raise PreconditionError
        self.shapes.add(s)

    def move_all(self, dx, dy):
        if not all(s.can_move(dx, dy) for s in self.shapes):
            raise PreconditionError
        for s in self.shapes:
            s.move(dx, dy)

    def nudge(self, s, dx, dy):
        if s not in self.shapes or not s.can_move(dx, dy):
            raise PreconditionError
        s.move(dx, dy)
