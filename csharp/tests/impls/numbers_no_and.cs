// numbers_to_words.z: no AND after THOUSAND (ONE THOUSAND FIVE DOLLARS).
public class PreconditionException(string message) : Exception(message);

public class Printer
{
    static readonly string[] Small = ["", "ONE","TWO","THREE","FOUR","FIVE","SIX","SEVEN","EIGHT","NINE","TEN","ELEVEN",
        "TWELVE","THIRTEEN","FOURTEEN","FIFTEEN","SIXTEEN","SEVENTEEN","EIGHTEEN","NINETEEN"];
    static readonly string[] Tens = ["","","TWENTY","THIRTY","FORTY","FIFTY","SIXTY","SEVENTY","EIGHTY","NINETY"];
    long printed;

    static List<string> B100(long n)
    {
        if (n < 20) return n == 0 ? [] : [Small[n]];
        var w = new List<string> { Tens[n / 10] };
        if (n % 10 != 0) w.Add(Small[n % 10]);
        return w;
    }

    static List<string> B1000(long n)
    {
        if (n < 100) return B100(n);
        var w = new List<string> { Small[n / 100], "HUNDRED" };
        if (n % 100 != 0) { w.Add("AND"); w.AddRange(B100(n % 100)); }
        return w;
    }

    public Dictionary<string, object?> AbstractState() => new() { ["printed"] = printed };

    public Dictionary<string, object?> Convert(long amount)
    {
        if (amount > 99999999999999999) throw new PreconditionException("too large");
        long d = amount / 100, c = amount % 100;
        var w = new List<string>();
        if (d == 0) w.Add("ZERO");
        else
        {
            foreach (var (k, name) in new[] { (1000000000000L, "TRILLION"), (1000000000L, "BILLION"), (1000000L, "MILLION"), (1000L, "THOUSAND") })
            {
                long g = d / k % 1000;
                if (g != 0) { w.AddRange(B1000(g)); w.Add(name); }
            }
            long u = d % 1000;
            if (d >= 1000 && u > 0 && u < 100) { w.AddRange(B100(u)); }
            else w.AddRange(B1000(u));
        }
        w.Add(d == 1 ? "DOLLAR" : "DOLLARS"); w.Add("AND");
        if (c == 0) w.Add("ZERO"); else w.AddRange(B100(c));
        w.Add(c == 1 ? "CENT" : "CENTS");
        printed++;
        return new() { ["words"] = w };
    }
}
