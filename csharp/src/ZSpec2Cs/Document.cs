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
    public required string Kind { get; set; } // given, freetype, define, schema, schemaexpr, axdef; Object-Z: class, state, init, op
    public int Line { get; init; }
    public string? Name { get; init; }
    public List<Decl> Decls { get; init; } = [];
    public Node? Pred { get; init; }
    public string Text { get; set; } = "";
    public List<string> Names { get; init; } = []; // given set names or free type constants
    public Node? Define { get; init; }
    public SchemaExpr? Expr { get; init; }
    /// <summary>Object-Z: a class's parts (Kind "class"), or a state's secondary variables (Kind "state").</summary>
    public ClassDef? Class { get; init; }
    public List<Decl> Secondary { get; init; } = [];
    /// <summary>Object-Z: an operation defined by expression (Kind "opexpr").</summary>
    public OpExpr? Op { get; init; }
}

/// <summary>An Object-Z class as written: its parts are Paragraphs whose Kind is state, init,
/// op, axdef, or a plain Z kind for local definitions.</summary>
public sealed record ClassDef(List<string> Params, List<string>? Visible,
                              List<(string Name, Dictionary<string, string> Renames, int Line)> Parents,
                              List<Paragraph> Members);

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
    // Object-Z (dialect "objectz" only): a class and the parts inside it.
    //   class Name[X] {  visible (...)  inherit A[new/old]  state {..}  INIT {..}  op Op {..}  }
    static readonly Regex ClassOpen = new(@"^class\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\[([^\]]*)\])?\s*\{(.*)$");
    static readonly Regex MemberOpen = new(@"^(?:(state|INIT)|op\s+([A-Za-z_][A-Za-z0-9_]*))\s*\{(.*)$");
    static readonly Regex VisibleRe = new(@"^visible\s*\(([^)]*)\)(.*)$");
    static readonly Regex InheritRe = new(@"^inherit\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:\[(.*)\])?\s*$");
    static readonly Regex RenameRe = new(@"^\s*([A-Za-z_]\w*)\s*/\s*([A-Za-z_]\w*)\s*$");
    static readonly Regex LocalConst = new(@"^[A-Za-z_][A-Za-z0-9_]*\s*(?:,\s*[A-Za-z_][A-Za-z0-9_]*\s*)*:(?!:)");
    static readonly Regex NameRe = new(@"^[A-Za-z_][A-Za-z0-9_]*$");
    static readonly Regex BoxClass = new(@"^\+\s*={2,}");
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
                if (m.Success && m.Groups[1].Value.ToLowerInvariant() is "driver" or "note" or "system")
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
    /// <summary>Role: schema, axdef, or in an Object-Z class state, init, op.</summary>
    public sealed record RawBox(string? Name, List<string> DeclLines, List<string> PredLines, int Line, string Role = "") : RawPara(Line);
    public sealed record RawText(string Text, int Line) : RawPara(Line);
    public sealed record RawClass(string Name, List<string> Params, List<RawPara> Items, int Line) : RawPara(Line);
    public sealed record RawVisible(List<string> Names, int Line) : RawPara(Line);
    public sealed record RawInherit(string Name, Dictionary<string, string> Renames, int Line) : RawPara(Line);

    /// <summary>Collect the text between an opening '{' (already consumed; rest is the text
    /// after it on line i) and its matching '}', counting set braces inside. Returns the body
    /// lines and moves i to the line with the closing brace. Text after the closing '}' is
    /// an error, unless after is given, which then receives it.</summary>
    static List<string> CollectBraces(IList<string> lines, ref int i, string rest, string what,
                                      Func<int, int> lineNo, bool keepLayout = false, List<string>? after = null)
    {
        var body = new List<string>();
        int depth = 1;
        int start = lineNo(i);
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
                        {
                            if (after != null) after.Add(t[(j + 1)..]);
                            else throw new ZSyntaxException($"line {lineNo(i)}: unexpected text after the '}}' that closes {what}");
                        }
                        break;
                    }
                }
                seg.Append(ch);
            }
            body.Add(keepLayout ? seg.ToString().TrimEnd() : seg.ToString().Trim());
            if (depth == 0) return body;
            i++;
            if (i >= lines.Count)
                throw new ZSyntaxException($"line {start}: the '{{' of {what} is never closed");
            rest = lines[i];
        }
    }

    /// <summary>Split the lines of a brace schema at its divider (' --- ' or the first '|'
    /// outside brackets).</summary>
    static (List<string> Decl, List<string> Pred, bool Divided) SplitBraceBody(List<string> body)
    {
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
        return (decl, pred, inPred);
    }

    /// <summary>Remove the common leading whitespace of the non-blank lines.</summary>
    static List<string> Dedent(List<string> lines)
    {
        var widths = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).ToList();
        int w = widths.Count > 0 ? widths.Min() : 0;
        return lines.Select(l => l.Trim().Length == 0 ? "" : l[w..]).ToList();
    }

    /// <summary>Split a spec into raw paragraphs: boxes (box or brace style) and text. With
    /// dialect "objectz" there are also classes, whose items are raw paragraphs of the class.</summary>
    public static List<RawPara> Split(string text, string dialect = "z") =>
        SplitLines(ExtractAnnotations(text).Text.Split('\n'), 1, dialect == "objectz" ? "objectz" : "top");

    /// <summary>ctx: top (plain Z), objectz (top level of an Object-Z file) or class.</summary>
    static List<RawPara> SplitLines(IList<string> input, int firstLine, string ctx)
    {
        var raw = new List<RawPara>();
        var lines = input.ToList();
        int i = 0;
        var curText = new List<string>();
        int curStart = 0;
        int LineNo(int k) => firstLine + k;

        void Flush()
        {
            if (curText.Count > 0 && curText.Any(l => l.Trim().Length > 0))
                raw.Add(new RawText(string.Join("\n", curText), curStart));
            curText = [];
        }

        while (i < lines.Count)
        {
            string line = lines[i];
            string s = line.Trim();
            if (BoxClass.IsMatch(s))
                throw new ZSyntaxException($"line {LineNo(i)}: there are no box classes ('+=='); write an Object-Z class " +
                                           $"in brace form{(ctx == "top" ? " in a .oz file" : "")}: class Name {{ ... }}");
            var mc = ClassOpen.Match(s);
            if (mc.Success && ctx == "top")
                throw new ZSyntaxException($"line {LineNo(i)}: 'class' is Object-Z: name the file .oz or pass --dialect objectz");
            if (mc.Success && ctx == "class")
                throw new ZSyntaxException($"line {LineNo(i)}: a class can't be declared inside another class");
            if (mc.Success)
            {
                Flush();
                int start = LineNo(i);
                string name = mc.Groups[1].Value;
                var body = Dedent(CollectBraces(lines, ref i, mc.Groups[3].Value, $"class {name}", LineNo, keepLayout: true));
                var items = SplitLines(body, start, "class");
                var pars = mc.Groups[2].Success
                    ? mc.Groups[2].Value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList()
                    : [];
                raw.Add(new RawClass(name, pars, items, start));
                i++;
                continue;
            }
            if (ctx == "class")
            {
                var mv = VisibleRe.Match(s);
                if (mv.Success)
                {
                    Flush();
                    var names = mv.Groups[1].Value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    var bad = names.FirstOrDefault(x => !NameRe.IsMatch(x));
                    if (bad != null) throw new ZSyntaxException($"line {LineNo(i)}: visible lists names, not '{bad}'");
                    raw.Add(new RawVisible(names, LineNo(i)));
                    if (mv.Groups[2].Value.Trim().Length > 0) lines[i] = mv.Groups[2].Value; // more of the class on this line
                    else i++;
                    continue;
                }
                var mi = InheritRe.Match(s);
                if (mi.Success)
                {
                    Flush();
                    var renames = new Dictionary<string, string>();
                    foreach (var pair in (mi.Groups[2].Success ? mi.Groups[2].Value : "").Split(','))
                    {
                        if (pair.Trim().Length == 0) continue;
                        var m2 = RenameRe.Match(pair);
                        if (!m2.Success)
                            throw new ZSyntaxException($"line {LineNo(i)}: a renaming is new/old, as in inherit A[size/count]; found '{pair.Trim()}'");
                        renames[m2.Groups[2].Value] = m2.Groups[1].Value;
                    }
                    raw.Add(new RawInherit(mi.Groups[1].Value, renames, LineNo(i)));
                    i++;
                    continue;
                }
                if (s.StartsWith("inherit") || s.StartsWith("visible"))
                    throw new ZSyntaxException($"line {LineNo(i)}: can't read '{s}'; write 'visible (a, INIT, Op)' or 'inherit A' on a line of its own");
                var mm = MemberOpen.Match(s);
                if (mm.Success)
                {
                    Flush();
                    int start = LineNo(i);
                    string role = mm.Groups[2].Success ? "op" : mm.Groups[1].Value.ToLowerInvariant();
                    string name = mm.Groups[2].Success ? mm.Groups[2].Value : mm.Groups[1].Value;
                    string what = role == "op" ? $"op {name}" : name;
                    var rest = new List<string>();
                    var body = CollectBraces(lines, ref i, mm.Groups[3].Value, what, LineNo, after: rest);
                    var (decl, pred, divided) = SplitBraceBody(body);
                    if (role == "init" && !divided) { pred = decl; decl = []; } // INIT holds predicates only
                    raw.Add(new RawBox(name, decl, pred, start, role));
                    if (rest.Count > 0) lines[i] = rest[0]; // more of the class on this line
                    else i++;
                    continue;
                }
                if (LocalConst.IsMatch(s))
                {
                    // a class constant on one line:  capacity : N1 | capacity <= 5
                    Flush();
                    var (decl, pred, _) = SplitBraceBody([s]);
                    raw.Add(new RawBox(null, decl, pred, LineNo(i), "axdef"));
                    i++;
                    continue;
                }
            }
            var mb = BraceOpen.Match(s);
            if (mb.Success)
            {
                Flush();
                int start = LineNo(i);
                string? name = mb.Groups[1].Success ? mb.Groups[1].Value : null;
                string what = name != null ? $"schema {name}" : "axdef";
                var body = CollectBraces(lines, ref i, mb.Groups[2].Value, what, LineNo);
                var (decl, pred, _) = SplitBraceBody(body);
                raw.Add(new RawBox(name, decl, pred, start, name != null ? "schema" : "axdef"));
                i++;
                continue;
            }
            var m = BoxOpen.Match(s);
            if (m.Success)
            {
                Flush();
                string? name = m.Groups[1].Success ? m.Groups[1].Value : null;
                int start = LineNo(i);
                var decl = new List<string>();
                var pred = new List<string>();
                bool inPred = false, closed = false;
                i++;
                while (i < lines.Count)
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
                raw.Add(new RawBox(name, decl, pred, start, name != null ? "schema" : "axdef"));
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
                curStart = LineNo(i);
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

    public static List<Paragraph> Parse(string text, string dialect = "z")
    {
        var paras = new List<Paragraph>();
        var schemaNames = new HashSet<string>();
        foreach (var item in Split(text, dialect))
        {
            paras.AddRange(ParseRaw(item, schemaNames, inClass: false));
            foreach (var para in paras)
                if (para.Kind is "schema" or "schemaexpr") schemaNames.Add(para.Name!);
        }
        return paras;
    }

    static List<Paragraph> ParseRaw(RawPara item, HashSet<string> schemaNames, bool inClass)
    {
        switch (item)
        {
            case RawBox box:
            {
                if (box.Role == "state") return [ParseState(box.DeclLines, box.PredLines, box.Line)];
                var para = ParseBox(box.Name, box.DeclLines, box.PredLines, box.Line);
                if (box.Role is "init" or "op") para.Kind = box.Role;
                para.Text = string.Join("\n", box.DeclLines.Append("---").Concat(box.PredLines));
                return [para];
            }
            case RawClass c:
            {
                List<string>? visible = null;
                var parents = new List<(string, Dictionary<string, string>, int)>();
                var members = new List<Paragraph>();
                var localOps = new HashSet<string>();
                foreach (var it in c.Items)
                {
                    if (it is RawVisible v)
                    {
                        if (visible != null) throw new ZSyntaxException($"line {v.Line}: class {c.Name} has two visible lists");
                        visible = v.Names;
                    }
                    else if (it is RawInherit inh) parents.Add((inh.Name, inh.Renames, inh.Line));
                    else
                        foreach (var para in ParseRaw(it, [.. schemaNames, .. localOps], inClass: true))
                        {
                            members.Add(para);
                            if (para.Kind is "op" or "opexpr") localOps.Add(para.Name!);
                        }
                }
                return [new Paragraph { Kind = "class", Line = c.Line, Name = c.Name, Class = new ClassDef(c.Params, visible, parents, members) }];
            }
            case RawText t:
                return inClass ? ParseClassText(t.Text, t.Line, schemaNames) : ParseText(t.Text, t.Line, schemaNames);
            default:
                throw new InvalidOperationException();
        }
    }

    /// <summary>Whether an operation expression names one of the class's operations or uses an
    /// Object-Z operator (so it is not an ordinary abbreviation).</summary>
    static bool UsesOps(OpExpr e, HashSet<string> localOps) => e switch
    {
        OpRef r => localOps.Contains(r.Name),
        OpAnd a => UsesOps(a.Left, localOps) || UsesOps(a.Right, localOps),
        _ => true,
    };

    /// <summary>Local definitions inside a class: given sets, free types, abbreviations, and
    /// operations defined by expression (Name == A and b.Op ...).</summary>
    static List<Paragraph> ParseClassText(string text, int line, HashSet<string> localOps)
    {
        var p = new Parser(Lexer.Tokenize(text, line));
        var output = new List<Paragraph>();
        while (!p.Done())
        {
            int start = p.Peek().Line;
            if (p.At("[") || p.Peek(1).Value == "::=")
            {
                if (p.At("["))
                {
                    p.Next();
                    var names = new List<string> { p.Ident() };
                    while (p.At(",")) { p.Next(); names.Add(p.Ident()); }
                    p.Expect("]");
                    output.Add(new Paragraph { Kind = "given", Line = start, Names = names });
                }
                else
                {
                    string ft = p.Ident();
                    p.Expect("::=");
                    var consts = new List<string> { p.Ident() };
                    while (p.At("|")) { p.Next(); consts.Add(p.Ident()); }
                    output.Add(new Paragraph { Kind = "freetype", Line = start, Name = ft, Names = consts });
                }
                continue;
            }
            string name = p.Ident();
            p.Expect("==");
            int save = p.Position;
            ZSyntaxException? err = null;
            try
            {
                var e = p.OpExpression();
                if (p.Peek().Kind is not (TokKind.NL or TokKind.Eof)) throw p.Error("unexpected text after the operation expression");
                if (UsesOps(e, localOps))
                {
                    output.Add(new Paragraph { Kind = "opexpr", Line = start, Name = name, Op = e });
                    continue;
                }
            }
            catch (ZSyntaxException ex)
            {
                if (ex.Message.Contains("not supported yet")) throw;
                err = ex;
            }
            p.Position = save;
            try
            {
                var def = p.Expr();
                if (p.Peek().Kind is not (TokKind.NL or TokKind.Eof)) throw p.Error("unexpected text");
                output.Add(new Paragraph { Kind = "define", Line = start, Name = name, Define = def });
            }
            catch (ZSyntaxException)
            {
                throw err ?? new ZSyntaxException($"line {start}: can't read the definition of {name}");
            }
        }
        return output;
    }

    /// <summary>A class's state: declarations, then optionally a line 'Delta' and the secondary
    /// (derived) variables, then the invariant.</summary>
    static Paragraph ParseState(List<string> declLines, List<string> predLines, int line)
    {
        var primary = declLines;
        var secondary = new List<string>();
        int cut = -1;
        for (int k = 0; k < declLines.Count && cut < 0; k++)
            if (declLines[k].Split(';').Any(piece => piece.Trim() == "Delta")) cut = k;
        if (cut >= 0)
        {
            int at = declLines[cut].IndexOf("Delta", StringComparison.Ordinal);
            string before = declLines[cut][..at].TrimEnd().TrimEnd(';');
            string after = declLines[cut][(at + 5)..].TrimStart().TrimStart(';');
            primary = [.. declLines.Take(cut), before];
            secondary = [after, .. declLines.Skip(cut + 1)];
        }
        var box = ParseBox("state", primary, predLines, line);
        var sec = new List<Decl>();
        if (secondary.Count > 0)
        {
            var p = new Parser(Lexer.Tokenize(string.Join("\n", secondary), line + cut));
            sec = p.DeclList();
            if (!p.Done()) throw p.Error("unexpected text in the secondary variables");
        }
        return new Paragraph
        {
            Kind = "state", Line = line, Name = "state", Decls = box.Decls, Pred = box.Pred, Secondary = sec,
            Text = string.Join("\n", declLines.Append("---").Concat(predLines)),
        };
    }
}
