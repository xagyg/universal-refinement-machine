// Tokenizer for the ASCII Z dialect (see README, "Dialect").
using System.Text.RegularExpressions;

namespace ZSpec2Cs;

public class ZSyntaxException(string message) : Exception(message);

public enum TokKind { Ident, Num, Op, Kw, NL, Eof }

public sealed record Tok(TokKind Kind, string Value, int Line)
{
    public override string ToString() => $"{Kind}:{Value}";
    public bool IsSym => Kind is TokKind.Op or TokKind.Kw;
}

public static class Lexer
{
    public static readonly HashSet<string> Keywords =
    [
        "and", "or", "not", "forall", "exists", "exists1", "in", "notin", "subseteq",
        "subset", "union", "inter", "dom", "ran", "div", "mod", "P", "P1", "F", "F1",
        "seq", "seq1", "iseq", "N", "N1", "Z", "cross", "true", "false", "Delta", "Xi",
        "head", "tail", "last", "front", "rev", "first", "second", "max", "min",
        "if", "then", "else",
    ];

    // Longest first.
    static readonly string[] Operators = new[]
    {
        "::=", "==", "<=>", "=>", "-->>", ">->>", ">+>", "-+>", "-->", ">->", "<->",
        "|->", "<-|", "|>>", "<|", "|>", "++", "..", "<=", ">=", "/=", "(|", "|)",
        "\\/", "/\\", "<>", "{", "}", "(", ")", "[", "]", ",", ":", ";", "@", "|", "||!", ".",
        "=", "<", ">", "+", "-", "*", "#", "\\", "^", "~",
    }.OrderByDescending(o => o.Length).ToArray();

    static readonly Dictionary<string, string> Aliases = new()
    {
        ["\\/"] = "union", ["/\\"] = "inter",
    };

    static readonly Regex IdentRe = new(@"\G[A-Za-z_][A-Za-z0-9_]*['?!]?");
    static readonly Regex NumRe = new(@"\G\d+");
    static readonly Regex CommentRe = new(@"(^|\s)--(\s|$)");

    // Tokens after which a newline never ends a predicate (the line continues).
    static readonly HashSet<string> ContAfter =
    [
        "and", "or", "not", "=>", "<=>", "=", "/=", "<", "<=", ">", ">=", "in",
        "notin", "subseteq", "subset", "union", "inter", "\\", "++", "<|", "<-|",
        "|>", "|>>", "|->", "+", "-", "*", "div", "mod", "..", "^", "@", "|", ",",
        ":", "(", "[", "{", "-->", "-+>", ">->", ">+>", "-->>", ">->>", "<->",
        "cross", "==", "::=", "dom", "ran", "#", "forall", "exists", "exists1",
    ];

    // Tokens which, when they start a line, continue the previous line.
    static readonly HashSet<string> ContBefore =
    [
        "and", "or", "=>", "<=>", "=", "/=", "<=", ">=", ">", "in", "notin",
        "subseteq", "subset", "union", "inter", "\\", "++", "<|", "<-|", "|>",
        "|>>", "|->", "+", "*", "div", "mod", "..", "^", "@", "|", ")", "]",
        "}", "-->", "-+>", ">->", ">+>", "-->>", ">->>", "<->", "cross", "then",
        "else",
    ];

    public static string StripComment(string line)
    {
        var m = CommentRe.Match(line);
        return m.Success ? line[..m.Index] : line;
    }

    public static List<Tok> Tokenize(string text, int firstLine = 1)
    {
        var toks = new List<Tok>();
        var lines = text.Split('\n');
        for (int k = 0; k < lines.Length; k++)
        {
            int ln = firstLine + k;
            string line = StripComment(lines[k].TrimEnd('\r'));
            int i = 0;
            while (i < line.Length)
            {
                char c = line[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                var m = IdentRe.Match(line, i);
                if (m.Success)
                {
                    string v = m.Value;
                    toks.Add(new Tok(Keywords.Contains(v) ? TokKind.Kw : TokKind.Ident, v, ln));
                    i += m.Length;
                    continue;
                }
                m = NumRe.Match(line, i);
                if (m.Success)
                {
                    toks.Add(new Tok(TokKind.Num, m.Value, ln));
                    i += m.Length;
                    continue;
                }
                string? op = Operators.FirstOrDefault(o => string.CompareOrdinal(line, i, o, 0, o.Length) == 0);
                if (op == null)
                {
                    // '!=' is not Z: a trailing '!' belongs to a name (r! is an output), so
                    // only '/=' means not-equals. "r!=x" is r! = x; "r != x" lands here.
                    if (c == '!' && i + 1 < line.Length && line[i + 1] == '=')
                        throw new ZSyntaxException($"line {ln}: '!=' is not Z; write '/=' for not-equals (a '!' right after a name makes it an output, so 'r!=x' means r! = x)");
                    throw new ZSyntaxException($"line {ln}: unexpected character '{c}'");
                }
                string val = Aliases.GetValueOrDefault(op, op);
                toks.Add(new Tok(Keywords.Contains(val) ? TokKind.Kw : TokKind.Op, val, ln));
                i += op.Length;
            }
            toks.Add(new Tok(TokKind.NL, "\n", ln));
        }
        return CleanNewlines(toks);
    }

    static readonly HashSet<string> OperandEnd = [")", "]", "}", "|)", "<>", "~"];

    static List<Tok> CleanNewlines(List<Tok> toks)
    {
        var output = new List<Tok>();
        int depth = 0;
        int seqDepth = 0;  // open sequence literals <a, b, ...>
        var closers = new HashSet<Tok>(ReferenceEqualityComparer.Instance);  // '>' closing one
        for (int idx = 0; idx < toks.Count; idx++)
        {
            var t = toks[idx];
            if (t.Kind == TokKind.NL)
            {
                Tok? nxt = null;
                for (int j = idx + 1; j < toks.Count; j++)
                    if (toks[j].Kind != TokKind.NL) { nxt = toks[j]; break; }
                Tok? prev = output.Count > 0 ? output[^1] : null;
                // a '>' that closes <x?> ends an expression; only greater-than continues
                bool cont = prev != null && ContAfter.Contains(prev.Value) && !closers.Contains(prev);
                if (prev == null || depth > 0 || seqDepth > 0 || prev.Kind == TokKind.NL || cont
                    || nxt == null || ContBefore.Contains(nxt.Value))
                    continue;
                output.Add(t);
                continue;
            }
            Tok? before = output.Count > 0 ? output[^1] : null;
            if (t.Value == "<" && t.Kind == TokKind.Op && !(before != null &&
                    (before.Kind is TokKind.Ident or TokKind.Num || closers.Contains(before)
                     || OperandEnd.Contains(before.Value))))
                seqDepth++;  // '<' where an operand is expected opens a sequence
            else if (t.Value == ">" && t.Kind == TokKind.Op && seqDepth > 0)
            {
                seqDepth--;
                closers.Add(t);
            }
            if (t.Value is "(" or "[" or "{" or "(|") depth++;
            else if (t.Value is ")" or "]" or "}" or "|)") depth = Math.Max(0, depth - 1);
            output.Add(t);
        }
        output.Add(new Tok(TokKind.Eof, "", toks.Count > 0 ? toks[^1].Line : 0));
        return output;
    }
}
