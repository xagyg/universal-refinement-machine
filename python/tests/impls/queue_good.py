class PreconditionError(Exception):
    pass
CONSTANTS = {"capacity": 3}
class Queue:
    def __init__(self):
        self.items = []
    def abstract_state(self):
        return {"items": list(self.items)}
    def join(self, x):
        if len(self.items) >= CONSTANTS["capacity"]:
            raise PreconditionError("full")
        self.items.append(x)
    def leave(self):
        if not self.items:
            raise PreconditionError("empty")
        return {"x": self.items.pop(0)}
    def size(self):
        return {"n": len(self.items)}
