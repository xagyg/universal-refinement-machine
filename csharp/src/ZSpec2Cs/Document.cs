// Document level: splitting a spec into paragraphs (boxes, brace schemas, text) and
// parsing each one.
using System.Text.RegularExpressions;

namespace ZSpec2Cs;

/// <summary>A schema-calculus expression: a reference (with Delta/Xi and decoration), or and/or.</summary>
public abstract record SchemaExpr;
public sealed record SchemaRefExpr(string Mode, string Name, bool Primed) : SchemaExpr;
public sealed record SchemaOpExpr(string Op, SchemaExpr Left, SchemaExpr Right) : SchemaExpr;

public sealed class Paragraph
{
    public required string Kind { get; init; } // given, freetype, define, schema, schemaexpr, axdef
    public int Line { get; init; }
    public string? Name { get; init; }
    public List<Decl> Decls { get; init; } = [];
    public Node? Pred { get; init; }
    public string Text { get; set; } = "";
    public List<string> Names { get; init; } = []; // given set names or free type constants
    public Node? Define { get; init; }
    public SchemaExpr? Expr { get; init; }
}

public static class Document
{
    // Box syntax; the '|' sidebars are optional.
    //   open:    '+' then 1+ hyphens, a name, optional trailing hyphens   (+- Game, +-- Game ---)
    //   divider: 3+ hyphens alone on a line, optionally after '|'        (---, |---)
    //            (a bare '--' line stays an empty comment)
    //   close:   '+' then 1+ hyphens alone on a line                     (+-, +---)
    // A nameless open (outside a box) starts an axiomatic definition.
    static readonly Regex BoxOpen = new(@"^\+\s*-+\s*([A-Za-z_][A-Za-z0-9_]*)?\s*-*\s*$");
    static readonly Regex BoxSep = new(@"^\|?\s*-{3,}\s*$");
    // Brace style:  schema Name {  ...  ---  (or '|')  ...  }      axdef {  ...  }
    static readonly Regex BraceOpen = new(@"^(?:schema\s+([A-Za-z_][A-Za-z0-9_]*)|axdef)\s*\{(.*)$");
    static readonly Regex BraceSepInline = new(@"^(.*?)(?:^|\s)-{3,}(?:\s+|$)(.*)$");
    static readonly Regex AnnotationRe = new(@"^([A-Za-z_][A-Za-z0-9_-]*)\s*:\s*(.*)$");

    /// <summary>Pull out '%%' annotation lines. Returns the text with them blanked, and
    /// {name: text}. '%% driver: ...' starts an annotation named 'driver'; following '%%'
    /// lines without a 'name:' prefix continue the current one.</summary>
    public static (string Text, Dictionary<string, string> Notes) ExtractAnnotations(string text)
    {
        var notes = new Dictionary<string, List<string>>();
        string? current = null;
        var output = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            string s = line.Trim();
            if (s.StartsWith("%%"))
            {
                string body = s[2..].Trim();
                var m = AnnotationRe.Match(body);
                if (m.Success && m.Groups[1].Value.ToLowerInvariant() is "driver" or "note")
                {
                    current = m.Groups[1].Value.ToLowerInvariant();
                    if (!notes.ContainsKey(current)) notes[current] = [];
                    notes[current].Add(m.Groups[2].Value);
                }
                else if (current != null) notes[current].Add(body);
                output.Add("");
                continue;
            }
            current = null;
            output.Add(line);
        }
        return (string.Join("\n", output),
            notes.ToDictionary(kv => kv.Key, kv => string.Join("\n", kv.Value).Trim()));
    }

    /// <summary>Find the divider in one declaration line of a brace schema: ' --- ' or the
    /// first '|' outside brackets (not part of |->, &lt;|, (| ... |) and friends).</summary>
    static ((int Start, int End)? Cut, int Nest) BraceDivider(string part, int nest)
    {
        var m = BraceSepInline.Match(part);
        (int, int)? sep = m.Success ? (m.Groups[1].Length, part.Length - m.Groups[2].Length) : null;
        (int, int)? bar = null;
        for (int j = 0; j < part.Length; j++)
        {
            char ch = part[j];
            if (ch is '(' or '{' or '[') nest++;
            else if (ch is ')' or '}' or ']') nest--;
            else if (ch == '|' && nest == 0 && bar == null)
            {
                char before = j > 0 ? part[j - 1] : '\0';
                char after = j + 1 < part.Length ? part[j + 1] : '\0';
                if (before is not ('<' or '-' or '(') && after is not ('-' or '>' or ')'))
                    bar = (j, j + 1);
            }
        }
        if (bar != null && (sep == null || bar.Value.Item1 < sep.Value.Item1)) return (bar, nest);
        return (sep, nest);
    }

    public abstract record RawPara(int Line);
    public sealed record RawBox(string? Name, List<string> DeclLines, List<string> PredLines, int Line) : RawPara(Line);
    public sealed record RawText(string Text, int Line) : RawPara(Line);

    /// <summary>Split a spec into raw paragraphs: boxes (box or brace style) and text.</summary>
    public static List<RawPara> Split(string text)
    {
        var raw = new List<RawPara>();
        var lines = ExtractAnnotations(text).Text.Split('\n');
        int i = 0;
        var curText = new List<string>();
        int curStart = 0;

        void Flush()
        {
            if (curText.Count > 0 && curText.Any(l => l.Trim().Length > 0))
                raw.Add(new RawText(string.Join("\n", curText), curStart));
            curText = [];
        }

        while (i < lines.Length)
        {
            string line = lines[i];
            string s = line.Trim();
            var mb = BraceOpen.Match(s);
            if (mb.Success)
            {
                Flush();
                int start = i + 1;
                string? name = mb.Groups[1].Success ? mb.Groups[1].Value : null;
                string what = name != null ? $"schema {name}" : "axdef";
                // Collect the text between the outer braces, counting set braces inside.
                var body = new List<string>();
                string rest = mb.Groups[2].Value;
                int depth = 1;
                while (true)
                {
                    var seg = new System.Text.StringBuilder();
                    string t = Lexer.StripComment(rest);
                    for (int j = 0; j < t.Length; j++)
                    {
                        char ch = t[j];
                        if (ch == '{') depth++;
                        else if (ch == '}')
                        {
                            depth--;
                            if (depth == 0)
                            {
                                if (t[(j + 1)..].Trim().Length > 0)
                                    throw new ZSyntaxException($"line {i + 1}: unexpected text after the '}}' that closes {what}");
                                break;
                            }
                        }
                        seg.Append(ch);
                    }
                    body.Add(seg.ToString().Trim());
                    if (depth == 0) break;
                    i++;
                    if (i >= lines.Length)
                        throw new ZSyntaxException($"line {start}: the '{{' of {what} is never closed");
                    rest = lines[i];
                }
                var decl = new List<string>();
                var pred = new List<string>();
                bool inPred = false;
                int nest = 0; // bracket depth carried across declaration lines
                foreach (var part in body)
                {
                    if (inPred) { pred.Add(part); continue; }
                    var (cut, n2) = BraceDivider(part, nest);
                    nest = n2;
                    if (cut != null)
                    {
                        inPred = true;
                        decl.Add(part[..cut.Value.Start]);
                        pred.Add(part[cut.Value.End..]);
                    }
                    else decl.Add(part);
                }
                raw.Add(new RawBox(name, decl, pred, start));
                i++;
                continue;
            }
            var m = BoxOpen.Match(s);
            if (m.Success)
            {
                Flush();
                string? name = m.Groups[1].Success ? m.Groups[1].Value : null;
                int start = i + 1;
                var decl = new List<string>();
                var pred = new List<string>();
                bool inPred = false, closed = false;
                i++;
                while (i < lines.Length)
                {
                    string s2 = lines[i].Trim();
                    var mo = BoxOpen.Match(s2);
                    if (mo.Success && !mo.Groups[1].Success) { closed = true; break; }
                    if (BoxSep.IsMatch(s2)) inPred = true;
                    else if (s2.StartsWith('|')) (inPred ? pred : decl).Add(s2[1..]);
                    else (inPred ? pred : decl).Add(s2);
                    i++;
                }
                if (!closed) throw new ZSyntaxException($"line {start}: box is never closed with '+--'");
                raw.Add(new RawBox(name, decl, pred, start));
                i++;
                continue;
            }
            if (s.Length == 0 || IsBlankComment(s))
            {
                Flush();
                i++;
                continue;
            }
            if (line.Length > 0 && char.IsWhiteSpace(line[0]) && curText.Count > 0)
                curText.Add(line);
            else
            {
                Flush();
                curText = [line];
                curStart = i + 1;
            }
            i++;
        }
        Flush();
        return raw;
    }

    static bool IsBlankComment(string s) => s.StartsWith("-- ") || s == "--";

    static Paragraph ParseBox(string? name, List<string> declLines, List<string> predLines, int line)
    {
        var p = new Parser(Lexer.Tokenize(string.Join("\n", declLines), line));
        var decls = p.DeclList();
        if (!p.Done()) throw p.Error("unexpected text in declaration part");
        int predLine = line + declLines.Count + 1;
        var q = new Parser(Lexer.Tokenize(string.Join("\n", predLines), predLine));
        var pred = q.PredicateBlock();
        return new Paragraph { Kind = name != null ? "schema" : "axdef", Line = line, Name = name, Decls = decls, Pred = pred };
    }

    static List<Paragraph> ParseText(string text, int line, HashSet<string> schemaNames)
    {
        var p = new Parser(Lexer.Tokenize(text, line));
        var output = new List<Paragraph>();
        while (!p.Done())
        {
            int start = p.Peek().Line;
            if (p.At("[")) // given sets
            {
                p.Next();
                var names = new List<string> { p.Ident() };
                while (p.At(",")) { p.Next(); names.Add(p.Ident()); }
                p.Expect("]");
                output.Add(new Paragraph { Kind = "given", Line = start, Names = names });
                continue;
            }
            string name = p.Ident();
            if (p.At("::="))
            {
                p.Next();
                var consts = new List<string> { p.Ident() };
                while (p.At("|")) { p.Next(); consts.Add(p.Ident()); }
                output.Add(new Paragraph { Kind = "freetype", Line = start, Name = name, Names = consts });
                continue;
            }
            p.Expect("==");
            if (p.At("["))
            {
                p.Next();
                var decls = p.DeclList("|", "]");
                Node pred = Node.True;
                if (p.At("|")) { p.Next(); pred = p.Pred(); p.SkipNl(); }
                p.Expect("]");
                output.Add(new Paragraph { Kind = "schema", Line = start, Name = name, Decls = decls, Pred = pred });
                continue;
            }
            if (IsSchemaExpr(p, schemaNames))
            {
                output.Add(new Paragraph { Kind = "schemaexpr", Line = start, Name = name, Expr = ParseSchemaExpr(p) });
                continue;
            }
            output.Add(new Paragraph { Kind = "define", Line = start, Name = name, Define = p.Expr() });
        }
        return output;
    }

    static bool IsSchemaExpr(Parser p, HashSet<string> schemaNames)
    {
        bool seen = false;
        for (int k = 0; ; k++)
        {
            var t = p.Peek(k);
            if (t.Kind is TokKind.NL or TokKind.Eof) return seen;
            if (t.Kind == TokKind.Ident)
            {
                if (!schemaNames.Contains(t.Value.TrimEnd('\''))) return false;
                seen = true;
            }
            else if (t.Value is not ("and" or "or" or "(" or ")" or "Delta" or "Xi" or "not")) return false;
        }
    }

    static SchemaExpr ParseSchemaExpr(Parser p)
    {
        SchemaExpr Disj()
        {
            var left = ConjE();
            while (p.At("or")) { p.Next(); left = new SchemaOpExpr("or", left, ConjE()); }
            return left;
        }
        SchemaExpr ConjE()
        {
            var left = Atom();
            while (p.At("and")) { p.Next(); left = new SchemaOpExpr("and", left, Atom()); }
            return left;
        }
        SchemaExpr Atom()
        {
            if (p.At("("))
            {
                p.Next();
                var e = Disj();
                p.Expect(")");
                return e;
            }
            if (p.At("Delta", "Xi"))
            {
                string mode = p.Next().Value;
                return new SchemaRefExpr(mode, p.Ident(), false);
            }
            string n = p.Ident();
            return new SchemaRefExpr("", n.TrimEnd('\''), n.EndsWith('\''));
        }
        return Disj();
    }

    public static List<Paragraph> Parse(string text)
    {
        var paras = new List<Paragraph>();
        var schemaNames = new HashSet<string>();
        foreach (var item in Split(text))
        {
            if (item is RawBox box)
            {
                var para = ParseBox(box.Name, box.DeclLines, box.PredLines, box.Line);
                para.Text = string.Join("\n", box.DeclLines.Append("---").Concat(box.PredLines));
                paras.Add(para);
            }
            else if (item is RawText t)
                paras.AddRange(ParseText(t.Text, t.Line, schemaNames));
            foreach (var para in paras)
                if (para.Kind is "schema" or "schemaexpr") schemaNames.Add(para.Name!);
        }
        return paras;
    }
}
