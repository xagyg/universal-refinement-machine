class PreconditionError(Exception):
    pass


class Game:
    def __init__(self, s):
        if not 1 <= s <= 100:
            raise PreconditionError("secret out of range")
        self.secret, self.guesses, self.won = s, 0, False

    def abstract_state(self):
        return {"secret": self.secret, "guesses": self.guesses, "won": self.won}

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


def main():
    import random
    game = Game(random.randint(1, 100))
    words = {"tooLow": "too low", "tooHigh": "too high", "correct": "correct"}
    while True:
        try:
            text = input("Your guess (1-100): ")
        except (EOFError, KeyboardInterrupt):
            print()
            return
        if not text.strip().isdigit() or not 1 <= int(text) <= 100:
            print("Please enter a number from 1 to 100.")
            continue
        r = game.guess(int(text))["r"]
        print(words[r])
        if r == "correct":
            print(f"You got it in {game.abstract_state()['guesses']} guesses.")
            return


if __name__ == "__main__":
    main()
