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
        new() { ["secret"] = secret, ["guesses"] = guesses, ["won"] = won };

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

public static class Program
{
    public static void Main()
    {
        var game = new Game(Random.Shared.Next(1, 101));
        var words = new Dictionary<string, string> { ["tooLow"] = "too low", ["tooHigh"] = "too high", ["correct"] = "correct" };
        while (true)
        {
            Console.Write("Your guess (1-100): ");
            string? text = Console.ReadLine();
            if (text == null) { Console.WriteLine(); return; }
            if (!long.TryParse(text.Trim(), out long g) || g < 1 || g > 100)
            {
                Console.WriteLine("Please enter a number from 1 to 100.");
                continue;
            }
            string r = (string)game.Guess(g)["r"]!;
            Console.WriteLine(words[r]);
            if (r == "correct")
            {
                Console.WriteLine($"You got it in {game.AbstractState()["guesses"]} guesses.");
                return;
            }
        }
    }
}
