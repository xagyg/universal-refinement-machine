// Free type constants as an enum and int instead of long: the harness converts both ways.
public class PreconditionException(string message) : Exception(message);

public enum Result { TooLow, TooHigh, Correct }

public class Game
{
    int secret, guesses;
    bool won;

    public Game(int s)
    {
        if (s < 1 || s > 100) throw new PreconditionException("secret out of range");
        secret = s;
    }

    public Dictionary<string, object?> AbstractState() =>
        new() { ["secret"] = secret, ["guesses"] = guesses, ["won"] = won };

    public Dictionary<string, object?> Guess(int g)
    {
        if (won || g < 1 || g > 100) throw new PreconditionException("game over or guess out of range");
        guesses++;
        if (g < secret) return new() { ["r"] = Result.TooLow };
        if (g > secret) return new() { ["r"] = Result.TooHigh };
        won = true;
        return new() { ["r"] = Result.Correct };
    }
}
