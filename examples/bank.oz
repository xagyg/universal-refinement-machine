-- A bank that owns its accounts, in Object-Z. It shows object references,
-- containment (own), polymorphism (poly), promoted operations (a.Op),
-- attributes of other objects (vault.bal), scope enrichment ([D | P] @ Op)
-- and an operation applied to every object of a set (and a : accts @ Op).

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

-- A savings account allows at most 5 per withdrawal. Its Withdraw is conjoined
-- with the one it inherits.
class Savings {
  inherit Account
  visible (bal, INIT, Deposit, Withdraw)

  op Withdraw { amt? : N1 | amt? <= 5 }
}

class Bank {
  visible (accts, vault, INIT, Open, Transfer, PayAll, Reserve)

  state {
    accts : F own poly Account   -- the customers' accounts, plain or savings
    vault : own Account          -- the bank's own reserve
  }

  INIT { accts = {}; vault.INIT }

  op Open {
    Delta(accts)
    a? : poly Account
    ---
    a? notin accts
    a? /= vault
    a?.INIT
    accts' = accts union {a?}
  }

  Transfer == [from?, to? : poly Account | from? in accts; to? in accts; from? /= to?]
                @ (from?.Withdraw and to?.Deposit)

  PayAll == and a : accts @ a.Deposit

  op Reserve { r! : N | r! = vault.bal }
}

%% system: Bank
