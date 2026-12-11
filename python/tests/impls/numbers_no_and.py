"""numbers_to_words.z: no AND after THOUSAND (ONE THOUSAND FIVE DOLLARS)."""

class PreconditionError(Exception):
    pass
SMALL = ["", "ONE","TWO","THREE","FOUR","FIVE","SIX","SEVEN","EIGHT","NINE","TEN","ELEVEN",
         "TWELVE","THIRTEEN","FOURTEEN","FIFTEEN","SIXTEEN","SEVENTEEN","EIGHTEEN","NINETEEN"]
TENS = ["","","TWENTY","THIRTY","FORTY","FIFTY","SIXTY","SEVENTY","EIGHTY","NINETY"]
def b100(n):
    if n < 20: return [SMALL[n]] if n else []
    return [TENS[n//10]] + ([SMALL[n%10]] if n%10 else [])
def b1000(n):
    if n < 100: return b100(n)
    return [SMALL[n//100], "HUNDRED"] + (["AND"] + b100(n%100) if n%100 else [])
class Printer:
    def __init__(self): self.printed = 0
    def abstract_state(self): return {"printed": self.printed}
    def convert(self, amount):
        if amount > 99999999999999999: raise PreconditionError()
        d, c = divmod(amount, 100)
        if d == 0: w = ["ZERO"]
        else:
            w = []
            for k, name in [(4,"TRILLION"),(3,"BILLION"),(2,"MILLION"),(1,"THOUSAND")]:
                g = (d // 1000**k) % 1000
                if g: w += b1000(g) + [name]
            u = d % 1000
            if d >= 1000 and 0 < u < 100: w += b100(u)
            else: w += b1000(u)
        w += ["DOLLAR" if d == 1 else "DOLLARS", "AND"]
        w += ["ZERO"] if c == 0 else b100(c)
        w += ["CENT" if c == 1 else "CENTS"]
        self.printed += 1
        return {"words": w}
