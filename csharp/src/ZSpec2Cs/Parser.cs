// Parser for ASCII Z expressions and predicates.
namespace ZSpec2Cs;

public class Parser(List<Tok> toks)
{
    public static readonly HashSet<string> RelOps = ["=", "/=", "<", "<=", ">", ">=", "in", "notin", "subseteq", "subset"];
    public static readonly HashSet<string> Arrows = ["<->", "-->", "-+>", ">->", ">+>", "-->>", ">->>"];
    static readonly HashSet<string> PrefixFns =
    [
        "dom", "ran", "#", "P", "P1", "F", "F1", "seq", "seq1", "iseq", "head",
        "tail", "last", "front", "rev", "first", "second", "max", "min",
    ];
    // binary expression operators: precedence (higher binds tighter)
    static readonly Dictionary<string, int> BinPrec = new()
    {
        ["|->"] = 2, [".."] = 3,
        ["+"] = 4, ["-"] = 4, ["union"] = 4, ["\\"] = 4, ["^"] = 4,
        ["*"] = 5, ["div"] = 5, ["mod"] = 5, ["inter"] = 5,
        ["++"] = 6,
        ["<|"] = 7, ["<-|"] = 7, ["|>"] = 7, ["|>>"] = 7,
    };

    int i;

    // -- helpers ------------------------------------------------------------------------
    public Tok Peek(int k = 0) => toks[Math.Min(i + k, toks.Count - 1)];
    public bool At(params string[] values) { var t = Peek(); return t.IsSym && values.Contains(t.Value); }
    public Tok Next() { var t = Peek(); i++; return t; }
    public int Position { get => i; set => i = value; }

    public Tok Expect(string value)
    {
        var t = Next();
        if (t.Value != value || !t.IsSym)
            throw new ZSyntaxException($"line {t.Line}: expected '{value}', found '{t.Value}'");
        return t;
    }

    public string Ident()
    {
        var t = Next();
        if (t.Kind != TokKind.Ident)
            throw new ZSyntaxException($"line {t.Line}: expected a name, found '{t.Value}'");
        return t.Value;
    }

    public void SkipNl() { while (Peek().Kind == TokKind.NL) i++; }
    public bool Done() { SkipNl(); return Peek().Kind == TokKind.Eof; }

    public ZSyntaxException Error(string msg)
    {
        var t = Peek();
        return new ZSyntaxException($"line {t.Line}: {msg} (at '{t.Value}')");
    }

    // -- declarations ---------------------------------------------------------------------
    /// <summary>Declarations separated by ';' or newlines.</summary>
    public List<Decl> DeclList(params string[] stop)
    {
        var items = new List<Decl>();
        while (true)
        {
            SkipNl();
            if (Peek().Kind == TokKind.Eof || At(stop)) break;
            if (At("Delta") && Peek(1).Kind == TokKind.Op && Peek(1).Value == "(")
            {
                // Object-Z delta list: Delta(x, y) names the variables an operation may change
                Next();
                Next();
                var names = new List<string>();
                if (!At(")")) names.Add(Ident());
                while (At(",")) { Next(); names.Add(Ident()); }
                Expect(")");
                items.Add(new DeltaDecl([.. names]));
            }
            else if (At("Delta", "Xi"))
            {
                string mode = Next().Value;
                items.Add(new InclDecl(mode, Ident(), false));
            }
            else if (Peek().Kind == TokKind.Ident && Peek(1).Kind == TokKind.Op && Peek(1).Value is "," or ":")
            {
                var names = new List<string> { Ident() };
                while (At(",")) { Next(); names.Add(Ident()); }
                Expect(":");
                var ty = Expr();
                foreach (var n in names) items.Add(new VarDecl(n, ty));
            }
            else if (Peek().Kind == TokKind.Ident)
            {
                string name = Ident();
                items.Add(new InclDecl("", name.TrimEnd('\''), name.EndsWith('\'')));
            }
            else throw Error("expected a declaration");

            if (At(";")) Next();
            else if (Peek().Kind == TokKind.NL) continue;
            else if (Peek().Kind == TokKind.Eof || At(stop)) break;
            else throw Error("expected ';' or end of declaration");
        }
        return items;
    }

    // -- predicates -------------------------------------------------------------------------
    /// <summary>Newline/semicolon separated predicates, conjoined.</summary>
    public Node PredicateBlock()
    {
        var parts = new List<Node>();
        while (!Done())
        {
            parts.Add(Pred());
            if (At(";")) Next();
            else if (Peek().Kind is not (TokKind.NL or TokKind.Eof)) throw Error("unexpected token after predicate");
        }
        return Conj(parts);
    }

    public Node Pred()
    {
        if (At("forall", "exists", "exists1"))
        {
            string q = Next().Value;
            var decls = DeclList("|", "@");
            Node? cond = null;
            if (At("|")) { Next(); cond = Pred(); }
            Expect("@");
            var body = Pred();
            return Node.Quant(q, decls.ToArray(), cond, body);
        }
        return IffP();
    }

    Node IffP()
    {
        var left = ImpliesP();
        while (At("<=>")) { Next(); left = Node.Iff(left, ImpliesP()); }
        return left;
    }

    Node ImpliesP()
    {
        var left = Disj();
        if (At("=>")) { Next(); return Node.Implies(left, PredTail(ImpliesP)); }
        return left;
    }

    // allow a quantifier on the right of a connective
    Node PredTail(Func<Node> fallback) => At("forall", "exists", "exists1") ? Pred() : fallback();

    Node Disj()
    {
        var left = ConjP();
        while (At("or")) { Next(); left = Node.Or(left, PredTail(ConjP)); }
        return left;
    }

    Node ConjP()
    {
        var left = Negation();
        while (At("and")) { Next(); left = Node.And(left, PredTail(Negation)); }
        return left;
    }

    Node Negation()
    {
        if (At("not")) { Next(); return Node.Not(PredTail(Negation)); }
        return AtomicPred();
    }

    Node AtomicPred()
    {
        if (At("true")) { Next(); return Node.True; }
        if (At("false")) { Next(); return Node.False; }
        if (At("("))
        {
            int save = i;
            try
            {
                Next();
                var p = Pred();
                Expect(")");
                if (!(RelOps.Contains(Peek().Value) || BinPrec.ContainsKey(Peek().Value))) return p;
            }
            catch (ZSyntaxException) { }
            i = save;
        }
        var left = Expr();
        if (Peek().IsSym && RelOps.Contains(Peek().Value))
        {
            string op = Next().Value;
            var right = Expr();
            var node = Node.Rel(op, left, right);
            // chained comparisons: a < b < c
            while (Peek().IsSym && RelOps.Contains(Peek().Value))
            {
                string op2 = Next().Value;
                var r2 = Expr();
                node = Node.And(node, Node.Rel(op2, right, r2));
                right = r2;
            }
            return node;
        }
        if (left.Kind == "name") return Node.SchemaRef(left.S!);
        if (left.Kind == "dot" && !left.S!.EndsWith('\'')) return Node.Promote(left[0]!, left.S); // Object-Z a.Op, a.INIT
        throw Error("expected a predicate");
    }

    // -- expressions ----------------------------------------------------------------------
    public Node Expr()
    {
        if (At("if"))
        {
            Next();
            var c = Pred();
            Expect("then");
            var a = Expr();
            Expect("else");
            var b = Expr();
            return Node.Ite(c, a, b);
        }
        var left = CrossExpr();
        if (Peek().Kind == TokKind.Op && Arrows.Contains(Peek().Value))
        {
            string op = Next().Value;
            var right = Expr(); // right associative
            return Node.Arrow(op, left, right);
        }
        return left;
    }

    Node CrossExpr()
    {
        var items = new List<Node> { Binary(1) };
        while (At("cross")) { Next(); items.Add(Binary(1)); }
        return items.Count == 1 ? items[0] : Node.Cross(items.ToArray());
    }

    Node Binary(int minPrec)
    {
        var left = Unary();
        while (true)
        {
            var t = Peek();
            if (!t.IsSym || !BinPrec.TryGetValue(t.Value, out int prec) || prec < minPrec) return left;
            Next();
            var right = Binary(prec + 1);
            left = Node.Bin(t.Value, left, right);
        }
    }

    Node Unary()
    {
        var t = Peek();
        if (t.IsSym && PrefixFns.Contains(t.Value)) { Next(); return Node.Prefix(t.Value, Unary()); }
        if (At("-")) { Next(); return Node.Neg(Unary()); }
        var nxt = Peek(1);
        if (t.Kind == TokKind.Ident && t.Value is "poly" or "own"
            && (nxt.Kind == TokKind.Ident || (nxt.Kind == TokKind.Kw && PrefixFns.Contains(nxt.Value))))
        {
            Next(); // Object-Z type modifiers: poly C (C or a subclass), own C
            return Node.Prefix(t.Value, Unary());
        }
        return Postfix();
    }

    Node Postfix()
    {
        var e = Primary();
        while (true)
        {
            if (At("("))
            {
                Next();
                var args = new List<Node> { Expr() };
                while (At(",")) { Next(); args.Add(Expr()); }
                Expect(")");
                e = Node.Apply(e, args.Count == 1 ? args[0] : Node.Tuple(args.ToArray()));
            }
            else if (At("(|"))
            {
                Next();
                var s = Expr();
                Expect("|)");
                e = Node.Image(e, s);
            }
            else if (At("~")) { Next(); e = Node.Inverse(e); }
            else if (At(".")) { Next(); e = Node.Dot(e, Ident()); } // Object-Z: a.x, a.x', a.Op, a.INIT
            else return e;
        }
    }

    Node Primary()
    {
        var t = Peek();
        if (t.Kind == TokKind.Ident) { Next(); return Node.Name(t.Value); }
        if (t.Kind == TokKind.Num) { Next(); return Node.Number(long.Parse(t.Value)); }
        if (t.Kind == TokKind.Kw && t.Value is "N" or "N1" or "Z") { Next(); return Node.Name(t.Value); }
        if (At("("))
        {
            Next();
            var items = new List<Node> { Expr() };
            while (At(",")) { Next(); items.Add(Expr()); }
            Expect(")");
            return items.Count == 1 ? items[0] : Node.Tuple(items.ToArray());
        }
        if (At("<>")) { Next(); return Node.SeqLit([]); }
        if (At("<"))
        {
            Next();
            var items = new List<Node> { Expr() };
            while (At(",")) { Next(); items.Add(Expr()); }
            Expect(">");
            return Node.SeqLit(items.ToArray());
        }
        if (At("{"))
        {
            Next();
            if (At("}")) { Next(); return Node.SetLit([]); }
            if (LooksLikeDecl())
            {
                var decls = DeclList("|", "@", "}");
                Node? cond = null, term = null;
                if (At("|")) { Next(); cond = Pred(); }
                if (At("@")) { Next(); term = Expr(); }
                Expect("}");
                return Node.SetComp(decls.ToArray(), cond, term);
            }
            var items = new List<Node> { Expr() };
            while (At(",")) { Next(); items.Add(Expr()); }
            Expect("}");
            return Node.SetLit(items.ToArray());
        }
        throw Error("expected an expression");
    }

    // -- Object-Z operation expressions --------------------------------------------------------
    /// <summary>An Object-Z operation expression.</summary>
    /// <summary>An Object-Z operation expression. Binding, tightest first: and, then || and
    /// ||!, then [] (or), then ;;.</summary>
    public OpExpr OpExpression()
    {
        var left = OpChoiceLevel();
        while (AtSeq())
        {
            Next(); Next();
            left = new OpCompose(";;", left, OpChoiceLevel());
        }
        return left;
    }

    bool AtSeq() => At(";") && Peek(1).Value == ";";

    OpExpr OpChoiceLevel()
    {
        var left = OpPar();
        while (At("or") || AtChoice())
        {
            if (!At("or")) Next();
            Next();
            left = new OpChoice(left, OpPar());
        }
        return left;
    }

    OpExpr OpPar()
    {
        var left = OpConj();
        while (true)
        {
            if (At("||!")) { Next(); left = new OpCompose("||!", left, OpConj()); }
            else if (At("|") && Peek(1).Value == "|") { Next(); Next(); left = new OpCompose("||", left, OpConj()); }
            else return left;
        }
    }

    bool AtChoice() => At("[") && Peek(1).Kind == TokKind.Op && Peek(1).Value == "]";

    OpExpr OpConj()
    {
        var left = OpUnary();
        while (At("and")) { Next(); left = new OpAnd(left, OpUnary()); }
        return left;
    }

    OpExpr OpUnary()
    {
        if (At("("))
        {
            Next();
            var e = OpExpression();
            Expect(")");
            return e;
        }
        if (At("[") && !AtChoice()) // scope enrichment [D | P] @ Op
        {
            Next();
            var decls = DeclList("|", "]");
            var preds = new List<Node>();
            if (At("|"))
            {
                Next();
                while (true)
                {
                    SkipNl();
                    preds.Add(Pred());
                    if (At(";")) { Next(); continue; }
                    break;
                }
                SkipNl();
            }
            Expect("]");
            Expect("@");
            return new OpScope(decls, Conj(preds), OpExpression());
        }
        if (AtSeq()) throw Error("distributed sequential composition (;; x : S @ Op) is not supported yet");
        if (At("and") || AtChoice()) // distributed: and x : S @ Op
        {
            string q = At("and") ? "and" : "[]";
            Next();
            if (q == "[]") Next();
            var decls = DeclList("@");
            Expect("@");
            return new OpDist(q, decls, OpExpression());
        }
        var t = Next();
        if (t.Kind != TokKind.Ident) throw new ZSyntaxException($"line {t.Line}: expected an operation, found '{t.Value}'");
        if (At(".")) { Next(); return new OpPromote(Node.Name(t.Value), Ident()); }
        return new OpRef(t.Value);
    }

    bool LooksLikeDecl()
    {
        int k = 0;
        while (true)
        {
            if (Peek(k).Kind != TokKind.Ident) return false;
            var nxt = Peek(k + 1);
            if (nxt.Value == ":" && nxt.Kind == TokKind.Op) return true;
            if (nxt.Value == "," && nxt.Kind == TokKind.Op) { k += 2; continue; }
            return false;
        }
    }

    public static Node Conj(IEnumerable<Node?> parts)
    {
        var ps = parts.Where(p => p != null && !p.IsTrue).Cast<Node>().ToList();
        if (ps.Count == 0) return Node.True;
        var output = ps[0];
        foreach (var p in ps.Skip(1)) output = Node.And(output, p);
        return output;
    }
}
