// shapes.oz: Diagonal moves x onto the diagonal instead of y.
public class PreconditionException(string message) : Exception(message);

public class Shape
{
    public long X { get; protected set; }
    public long Y { get; protected set; }

    public virtual Dictionary<string, object?> AbstractState() => new() { ["x"] = X, ["y"] = Y };

    public virtual bool CanMove(long dx, long dy) => true;

    public void Move(long dx, long dy)
    {
        if (!CanMove(dx, dy)) throw new PreconditionException("cannot move");
        X += dx;
        Y += dy;
    }

    public Dictionary<string, object?> Where() => new() { ["px"] = X, ["py"] = Y };

    public void Diagonal() => X = Y;

    public Dictionary<string, object?> Probe()
    {
        Y = X;
        return new() { ["m"] = X };
    }

    public void Hop(long dx, long dy)
    {
        if (!CanMove(dx, dy)) throw new PreconditionException("cannot move");
        Move(dx, dy);
        Move(dx, dy);
    }
}

public class Circle : Shape
{
    public long R { get; private set; } = 1;

    public override Dictionary<string, object?> AbstractState()
    {
        var st = base.AbstractState();
        st["r"] = R;
        return st;
    }

    public void Grow(long k) => R *= k;
}

public class Square : Shape
{
    public long Side { get; private set; } = 1;

    public override Dictionary<string, object?> AbstractState()
    {
        var st = base.AbstractState();
        st["side"] = Side;
        return st;
    }

    public void Grow(long k)
    {
        if (Side * k > 10) throw new PreconditionException("too big");
        Side *= k;
    }
}

public class Pinned : Shape
{
    public override bool CanMove(long dx, long dy) => dx == 0;
}

public class Canvas
{
    readonly HashSet<Shape> shapes = [];

    public Dictionary<string, object?> AbstractState() => new() { ["shapes"] = new HashSet<Shape>(shapes) };

    public void Add(Shape s)
    {
        if (shapes.Contains(s) || s.X != 0 || s.Y != 0 || (s is Circle c && c.R != 1) || (s is Square q && q.Side != 1))
            throw new PreconditionException("cannot add");
        shapes.Add(s);
    }

    public void MoveAll(long dx, long dy)
    {
        if (!shapes.All(s => s.CanMove(dx, dy))) throw new PreconditionException("cannot move");
        foreach (var s in shapes) s.Move(dx, dy);
    }

    public void Nudge(Shape s, long dx, long dy)
    {
        if (!shapes.Contains(s) || !s.CanMove(dx, dy)) throw new PreconditionException("cannot nudge");
        s.Move(dx, dy);
    }
}
