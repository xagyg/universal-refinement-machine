// bank.oz: opening an account also pays 1 from nowhere into the vault.
public class PreconditionException(string message) : Exception(message);

public class Account
{
    public long Bal { get; set; }

    protected virtual long? Limit => null;

    public Dictionary<string, object?> AbstractState() => new() { ["bal"] = Bal };

    public void Deposit(long amt) => Bal += amt;

    public bool CanWithdraw(long amt) => amt <= Bal && (Limit == null || amt <= Limit);

    public void Withdraw(long amt)
    {
        if (!CanWithdraw(amt)) throw new PreconditionException("cannot withdraw");
        Bal -= amt;
    }
}

public class Savings : Account
{
    protected override long? Limit => 5;
}

public class Bank
{
    readonly HashSet<Account> accts = [];
    readonly Account vault = new();

    public Dictionary<string, object?> AbstractState() => new() { ["accts"] = new HashSet<Account>(accts), ["vault"] = vault };

    public void Open(Account a)
    {
        if (accts.Contains(a) || a == vault || a.Bal != 0) throw new PreconditionException("cannot open");
        accts.Add(a);
        vault.Bal += 1;
    }

    public void Transfer(Account from, Account to, long amt)
    {
        if (!accts.Contains(from) || !accts.Contains(to) || from == to || !from.CanWithdraw(amt))
            throw new PreconditionException("cannot transfer");
        from.Withdraw(amt);
        to.Deposit(amt);
    }

    public void PayAll(long amt)
    {
        foreach (var a in accts) a.Deposit(amt);
    }

    public Dictionary<string, object?> Reserve() => new() { ["r"] = vault.Bal };
}
