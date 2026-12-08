class PreconditionError(Exception):
    pass


class Game:
    def __init__(self, s):
        if not 1 <= s <= 100:
            raise PreconditionError("secret out of range")
        self.secret, self.guesses, self.won = s, 0, False

    def abstract_state(self):
        return {"secret": self.secret, "guesses": self.guesses, "won": "TRUE" if self.won else "FALSE"}

    def guess(self, g):
        if self.won or not 1 <= g <= 100:
            raise PreconditionError("game over or guess out of range")
        self.guesses += 1
        if g < self.secret:
            return {"r": "tooLow"}
        if g > self.secret:
            return {"r": "tooHigh"}
        self.won = True
        return {"r": "correct"}
