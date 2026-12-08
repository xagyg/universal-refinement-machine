"""bank.oz: opening an account also pays 1 from nowhere into the vault."""


class PreconditionError(Exception):
    pass


class Account:
    LIMIT = None

    def __init__(self):
        self.bal = 0

    def abstract_state(self):
        return {"bal": self.bal}

    def deposit(self, amt):
        self.bal += amt

    def can_withdraw(self, amt):
        return amt <= self.bal and (self.LIMIT is None or amt <= self.LIMIT)

    def withdraw(self, amt):
        if not self.can_withdraw(amt):
            raise PreconditionError
        self.bal -= amt


class Savings(Account):
    LIMIT = 5


class Bank:
    def __init__(self):
        self.accts = set()
        self.vault = Account()

    def abstract_state(self):
        return {"accts": set(self.accts), "vault": self.vault}

    def open(self, a):
        if a in self.accts or a is self.vault or a.bal != 0:
            raise PreconditionError
        self.accts.add(a)
        self.vault.bal += 1

    def transfer(self, from_, to, amt):
        if from_ not in self.accts or to not in self.accts or from_ is to \
                or not from_.can_withdraw(amt):
            raise PreconditionError
        from_.withdraw(amt)
        to.deposit(amt)

    def pay_all(self, amt):
        for a in self.accts:
            a.deposit(amt)

    def reserve(self):
        return {"r": self.vault.bal}
