public class PreconditionException(string message) : Exception(message);

public static class Constants
{
    public const long capacity = 3;
}

public class Queue
{
    readonly List<string> items = [];

    public Dictionary<string, object?> AbstractState() => new() { ["items"] = new List<string>(items) };

    public void Join(string x)
    {
        if (items.Count >= Constants.capacity) throw new PreconditionException("full");
        items.Add(x);
    }

    public Dictionary<string, object?> Leave()
    {
        if (items.Count == 0) throw new PreconditionException("empty");
        var x = items[^1];
        items.RemoveAt(items.Count - 1);
        return new() { ["x"] = x };
    }

    public Dictionary<string, object?> Size() => new() { ["n"] = items.Count };
}
