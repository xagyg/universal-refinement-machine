public class PreconditionException(string message) : Exception(message);

public class Game
{
    long secret, guesses;
    bool won;

    public Game(long s)
    {
        if (s < 1 || s > 100) throw new PreconditionException("secret out of range");
        secret = s;
    }

    public Dictionary<string, object?> AbstractState() =>
        new() { ["secret"] = secret, ["guesses"] = guesses, ["won"] = won ? "TRUE" : "FALSE" };

    public Dictionary<string, object?> Guess(long g)
    {
        if (won || g < 1 || g > 100) throw new PreconditionException("game over or guess out of range");
        guesses++;
        if (g < secret) return new() { ["r"] = "tooLow" };
        if (g > secret) return new() { ["r"] = "tooHigh" };
        won = true;
        return new() { ["r"] = "correct" };
    }
}
