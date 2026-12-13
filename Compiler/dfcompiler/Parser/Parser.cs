namespace dfparser;

// Hand-written recursive descent parser for a Dflat subset.
public sealed class Parser {
  static readonly HashSet<string> BuiltinTypes = new() {
    "i8", "i16", "i32", "i64", "i128", "i256",
    "u8", "u16", "u32", "u64", "u128", "u256",
    "r16", "r32", "r64", "r128", "int", "uns", "real",
    "dec", "bool", "char", "byte", "date", "clock", "lapse", "string",
    "vec", "list", "map", "hmap", "dfoot"
  };

  // ">>=" is handled separately (lexed as '>' '>=')
  static readonly HashSet<string> AssignOps = new() {
    "=", "_=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", "??="
  };

  static readonly HashSet<string> Modifiers = new() {
    "public", "internal", "atrium", "const", "static", "asparent", "unrestricted"
  };

  // Rust-style precedence, lowest first. "..", "??" and "? { }" sit below these.
  static readonly string[][] Levels = {
    new[] { "||" },
    new[] { "^^" },
    new[] { "&&" },
    new[] { "==", "!=", "<", "<=", ">", ">=" },
    new[] { "|" },
    new[] { "^" },
    new[] { "&" },
    new[] { "<<", ">>" },
    new[] { "+", "-" },
    new[] { "*", "/", "%" }
  };

  const int ComparisonLevel = 3;

  readonly List<Token> toks;
  bool classMember;   // the statement being read is a member of a class or trait body
  int pos;
  bool noBrace; // true while parsing if/while/for/switch headers: '{' starts the block
  bool noAngle; // true while parsing a value inside <...>: '>' closes the list

  // error recovery: a statement that fails is recorded and skipped, the parsing goes on with the next one. Not while a reading is only
  // tried (speculating > 0): there an error means "not this reading" and must reach the try
  public const int MaxErrors = 10;
  // the errors ParseAll records before it stops; the language server reads the documentation of the built-ins with a higher one
  public int ErrorLimit { get; set; } = MaxErrors;
  int speculating;
  bool recovering;    // ParseAll is running: a parser of an interpolation hole or of a type alone throws its first error
  bool Recovering => recovering && speculating == 0;
  bool endReported;   // an error was recorded at the end of the text: the blocks still open close without one more error each

  sealed class StopParsing : Exception { }   // more than ErrorLimit errors: the parsing stops

  public Parser(List<Token> tokens) {
    toks = tokens;
  }

  // a .dflib (spec 22): native declarations, named results and the -> mappings of the wrapper functions are allowed
  public bool DflibMode { get; set; }
  // the interface of a library (.dflib, spec 15.8, 22): the handles, the conventions of the callback types and the [~T name] parameters
  // of a built binding are written in it
  public bool InterfaceMode { get; set; }
  bool BindingSyntax => DflibMode || InterfaceMode;

  // "(line): warning L3: message"
  public List<string> Warnings { get; } = new();

  // ---------------------------------------------------------------- helpers

  Token Peek => toks[pos];

  Token PeekAt(int n) {
    return toks[Math.Min(pos + n, toks.Count - 1)];
  }

  Token Next() {
    var t = toks[pos];
    if (pos < toks.Count - 1) {
      pos++;
    }
    return t;
  }

  bool IsOp(string s) => Peek.Kind == TokenKind.Op && Peek.Text == s;
  bool IsKw(string s) => Peek.Kind == TokenKind.Keyword && Peek.Text == s;
  bool IsNewline => Peek.Kind == TokenKind.Newline;

  // the token n places ahead is '{', also after line breaks: Name followed by { on the next line, as a class or a function allows
  bool BraceAhead(int n) {
    while (PeekAt(n).Kind == TokenKind.Newline) {
      n++;
    }
    return PeekAt(n).Is("{");
  }
  bool AtEnd => Peek.Kind == TokenKind.Eof;

  bool AcceptOp(string s) {
    if (!IsOp(s)) {
      return false;
    }
    Next();
    return true;
  }

  Token ExpectOp(string s) {
    if (!IsOp(s)) {
      throw Error($"expected '{s}'");
    }
    return Next();
  }

  Token ExpectIdent() {
    CheckUnderscoreName();
    if (Peek.Kind != TokenKind.Ident) {
      throw Error("expected identifier");
    }
    return Next();
  }

  // '_' touching a name: a name cannot start with '_' (spec 1.1). Before a type and a name it was the old weak marker, now % (spec 12)
  void CheckUnderscoreName() {
    if (!IsOp("_") || PeekAt(1).Kind != TokenKind.Ident || PeekAt(1).Line != Peek.Line || PeekAt(1).Col != Peek.Col + 1) {
      return;
    }
    if (PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Line == Peek.Line) {
      throw ErrorAt($"a weak reference is written with %: %{PeekAt(1).Text} {PeekAt(2).Text} (spec 12.7)", Peek);
    }
    throw ErrorAt($"a name cannot start with '_': _{PeekAt(1).Text} (spec 1.1)", Peek);
  }

  // '%' touching a type that is followed by a name on the same line: the weak marker of %T name (spec 12)
  bool IsWeakMarker() {
    return IsOp("%") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line && PeekAt(1).Col == Peek.Col + 1
      && PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Line == Peek.Line;
  }

  // &@ or &% before a type: the read/write marker of &@T name and &%T name (spec 12.7)
  bool IsReadWriteMarker(string marker) {
    return IsOp("&") && PeekAt(1).Is(marker) && PeekAt(1).Line == Peek.Line && PeekAt(1).Col == Peek.Col + 1
      && PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Line == Peek.Line;
  }

  // the old markers ( & ), ( @ ), ( _ ), ( * ) written together are now &, &@, &%, &* (spec 13.1)
  void CheckOldMarker() {
    if (IsOp("(") && PeekAt(1).Text is "&" or "@" or "_" or "*" && PeekAt(2).Is(")")) {
      string now = PeekAt(1).Text switch { "&" => "&", "@" => "&@", "_" => "&%", _ => "&*" };
      throw Error($"({PeekAt(1).Text}) is now written {now} (spec 13.1)");
    }
  }

  // '@' touching a type: the counted marker of @T name (spec 12.7)
  bool IsCountedMarker() {
    return IsOp("@") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line && PeekAt(1).Col == Peek.Col + 1;
  }

  Token ExpectMember() {
    if (Peek.Kind != TokenKind.Ident && Peek.Kind != TokenKind.Int && Peek.Kind != TokenKind.Keyword) {   // libs.fun.counters.f(): a keyword segment of a path (spec 16)
      throw Error("expected member name");
    }
    return Next();
  }

  void SkipNewlines() {
    while (IsNewline) {
      Next();
    }
  }

  void SkipTerminators() {
    while (IsNewline || IsOp(";")) {
      Next();
    }
  }

  void SkipSeparators() {
    while (IsNewline || IsOp(";") || IsOp(",")) {
      Next();
    }
  }

  DfException Error(string msg) {
    return new DfException($"{msg}, found {Describe(Peek)}", Peek.Line, Peek.Col);
  }

  static DfException ErrorAt(string msg, Token t) {
    return new DfException(msg, t.Line, t.Col);
  }

  static string Describe(Token t) {
    return t.Kind switch {
      TokenKind.Newline => "end of line",
      TokenKind.Eof => "end of file",
      _ => $"'{t.Text}'"
    };
  }

  // '>' immediately followed by '>' or '>=' forms ">>" or ">>="
  string? PeekCompoundGt() {
    if (!IsOp(">")) {
      return null;
    }
    var n = PeekAt(1);
    if (n.Kind != TokenKind.Op || n.Line != Peek.Line || n.Col != Peek.Col + 1) {
      return null;
    }
    if (n.Text == ">") {
      return ">>";
    }
    if (n.Text == ">=") {
      return ">>=";
    }
    return null;
  }

  // the next token touches the previous one: *i32{count}
  bool Touching() {
    if (pos == 0) {
      return false;
    }
    var previous = toks[pos - 1];
    return Peek.Line == previous.Line && Peek.Col == previous.Col + previous.Text.Length;
  }

  // name<...>( ahead: a generic function name or a generic call
  bool IsGenericCallAhead(int offset) {
    if (PeekAt(offset).Kind != TokenKind.Ident || !PeekAt(offset + 1).Is("<")) {
      return false;
    }
    int depth = 0;
    for (int index = pos + offset + 1; index < toks.Count; index++) {
      var token = toks[index];
      if (token.Kind is TokenKind.Newline or TokenKind.Eof || token.Is("{") || token.Is("}") || token.Is(";")) {
        return false;
      }
      if (token.Is("<")) {
        depth++;
      } else if (token.Is(">")) {
        depth--;
        if (depth == 0) {
          return index + 1 < toks.Count && toks[index + 1].Is("(");
        }
      }
    }
    return false;
  }

  static bool StartsOperand(Token t) {
    switch (t.Kind) {
      case TokenKind.Ident:
      case TokenKind.Int:
      case TokenKind.Real:
      case TokenKind.String:
      case TokenKind.InterpString:
      case TokenKind.Char:
        return true;
      case TokenKind.Keyword:
        return t.Text is "true" or "false" or "null";
      case TokenKind.Op:
        return t.Text is "(" or "[" or "!" or "-" or "+" or "_" or "&" or "->" or "++" or "--";
      default:
        return false;
    }
  }

  // After "(UserType)" or "[type]": stricter, so "(a)-b" stays a subtraction
  static bool StartsCastOperand(Token t) {
    switch (t.Kind) {
      case TokenKind.Ident:
      case TokenKind.Int:
      case TokenKind.Real:
      case TokenKind.String:
      case TokenKind.InterpString:
      case TokenKind.Char:
        return true;
      case TokenKind.Keyword:
        return t.Text is "true" or "false" or "null";
      case TokenKind.Op:
        return t.Text == "(";
      default:
        return false;
    }
  }

  // a.b.c; a segment after a dot can be a keyword (libs.fun.counters, spec 16). namespacePath: the first one too (namespace, import, alias)
  string ParseQualifiedName(bool namespacePath = false) {
    var first = namespacePath && Peek.Kind == TokenKind.Keyword ? Next() : ExpectIdent();
    string name = first.Text;
    while (IsOp(".") && PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword) {
      Next();
      name += "." + Next().Text;
    }
    return name;
  }

  // ---------------------------------------------------------------- program and statements

  // the tree of the text; the first error is thrown, with the next ones in its Others (DfException)
  public Node ParseProgram() {
    var root = ParseAll();
    if (Errors.Count > 0) {
      var first = Errors[0];
      first.Others.AddRange(Errors.Skip(1).Take(MaxErrors - 1));
      first.More = Errors.Count > MaxErrors;
      throw first;
    }
    return root;
  }

  // the errors of ParseAll, in the order of the text; one more than ErrorLimit when there were more
  public List<DfException> Errors { get; } = new();

  // the tree of everything that parses (the statements with an error are left out) and the errors in Errors: for the language server
  public Node ParseAll() {
    var root = new Node("Program", Peek);
    recovering = true;
    try {
      SkipTerminators();
      while (!AtEnd) {
        int start = pos;
        var flags = (noBrace, noAngle, switchSubject, inTimeout);
        Node statement;
        try {
          statement = ParseStatement();
        } catch (DfException ex) {
          if (Recover(ex, start, flags)) {
            throw new StopParsing();
          }
          continue;
        }
        if (statement.Kind == "ImportGroup") {
          foreach (var import in statement.Children) {
            root.Add(import);   // import a, b: the same as two lines
          }
        } else {
          root.Add(statement);
        }
        SkipTerminators();
      }
      if (Errors.Count == 0) {
        CheckFinalizers(root, null);
      }
    } catch (StopParsing) {
      // more than ErrorLimit errors
    } catch (DfException ex) {
      Errors.Add(ex);   // CheckFinalizers
    }
    return root;
  }

  // a statement that started at start failed: the error is recorded, the statement skipped; the flags that a statement sets and restores
  // are put back as they were at its start (a failed if header leaves noBrace on). True when there are more than ErrorLimit errors: the
  // catch that called it throws StopParsing (as the Dflat port must: there a call that raises inside a catch body is a panic, spec 15)
  bool Recover(DfException ex, int start, (bool, bool, bool, bool) flags) {
    (noBrace, noAngle, switchSubject, inTimeout) = flags;
    if (AtEnd) {
      endReported = true;
    }
    Errors.Add(ex);
    if (Errors.Count > ErrorLimit) {
      return true;
    }
    SkipStatement(start);
    SkipTerminators();
    return false;
  }

  // from the start of the statement to the end of its line, past the brackets it opens and never before the place of the error (a
  // statement can go on over several lines: } else { ... } on the next ones); stops before a '}' that it did not open (the end of the
  // block around it)
  void SkipStatement(int start) {
    int errorAt = pos;
    pos = start;
    int depth = 0;
    while (!AtEnd) {
      var t = Peek;
      bool past = pos >= errorAt;
      if (past && depth == 0 && (t.Kind == TokenKind.Newline || t.Is(";"))) {
        break;
      }
      if (t.Is("{") || t.Is("(") || t.Is("[")) {
        depth++;
      } else if (t.Is("}") || t.Is(")") || t.Is("]")) {
        if (depth > 0) {
          depth--;
        } else if (past && t.Is("}")) {
          break;
        }
      }
      Next();
    }
    if (pos == start && !AtEnd) {
      Next();   // a '}' at the top level
    }
  }

  // "f is atEnd." releases an object: a statement only, never part of an expression (spec 12.4)
  static void CheckFinalizers(Node node, Node? parent) {
    if (node.Kind == "Finalize" && parent?.Kind != "ExprStmt") {
      throw new DfException("'is atEnd.' is a statement, not an expression", node.Line, 0);
    }
    if (node.Kind == "Done" && parent?.Kind != "ExprStmt") {
      throw new DfException("'is done.' is a statement, not an expression", node.Line, 0);
    }
    foreach (var child in node.Children) {
      CheckFinalizers(child, node);
    }
  }

  List<Token> ParseModifiers() {
    var mods = new List<Token>();
    // readonly and replace are modifiers only before a declaration and extern only before fun, so they are not reserved words
    // (spec 11.1, 11.1.4, 15.9): c.replace(i, v) is still a call
    while (Peek.Kind == TokenKind.Keyword && Modifiers.Contains(Peek.Text)
           || Peek.Kind == TokenKind.Ident && Peek.Text == "replace" && (PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword || PeekAt(1).Is("%") || PeekAt(1).Is("@") || PeekAt(1).Is("&"))
           || Peek.Kind == TokenKind.Ident && Peek.Text is "readonly" or "readwrite" or "writeonly" && (PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword || PeekAt(1).Is("%"))
           || Peek.Kind == TokenKind.Ident && Peek.Text == "extern" && PeekAt(1).Kind == TokenKind.Keyword && PeekAt(1).Text == "fun"
           // global Cache cache = Cache(1) (spec 18.1): global is a modifier only before a type and a name, so it is not a reserved word
           || Peek.Kind == TokenKind.Ident && Peek.Text == "global" && PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword && PeekAt(1).Line == Peek.Line
              && (PeekAt(2).Kind == TokenKind.Ident || PeekAt(2).Is("<"))
           || IsGlobalWithRefs()
           // mutex i32 counter = 0 timeout 1000 (spec 20.13): a modifier only before a type and a name
           || Peek.Kind == TokenKind.Ident && Peek.Text == "mutex" && PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword && PeekAt(1).Line == Peek.Line
              && (PeekAt(2).Kind == TokenKind.Ident || PeekAt(2).Is("<"))
           || Peek.Kind == TokenKind.Ident && Peek.Text == "notclonable" && PeekAt(1).Kind == TokenKind.Keyword && PeekAt(1).Text == "class"   // spec 11.1, 12.6
           // unsafe fun f(), unsafe class Device (spec 12.1): a modifier only before a keyword, so it is not a reserved word
           || Peek.Kind == TokenKind.Ident && Peek.Text == "unsafe" && PeekAt(1).Kind == TokenKind.Keyword) {
      bool withRefs = IsGlobalWithRefs();
      mods.Add(Next());
      if (withRefs) {
        mods.Add(Next());   // global@ Tree tree = Tree(): a global with references, the modifiers "global @" (spec 18.9)
      }
    }
    return mods;
  }

  // global@ Tree tree = Tree() (spec 18.9): the @ written right after global
  bool IsGlobalWithRefs() =>
    Peek.Kind == TokenKind.Ident && Peek.Text == "global" && PeekAt(1).Is("@") && PeekAt(1).Line == Peek.Line && PeekAt(1).Col == Peek.Col + 6
    && PeekAt(2).Kind is TokenKind.Ident or TokenKind.Keyword && (PeekAt(3).Kind == TokenKind.Ident || PeekAt(3).Is("<"));

  static Node WithMods(Node node, List<Token> mods) {
    if (mods.Count > 0) {
      node.Children.Insert(0, new Node("Mods", mods[0], string.Join(" ", mods.Select(m => m.Text))));
    }
    return node;
  }

  void EndStatement(bool caseBody) {
    if (IsNewline || IsOp(";") || IsOp("}") || AtEnd) {
      return;
    }
    // File f = open() atEnd of f { ... }   |   File f = open() atEnd { ... } (ParseStatement checks that a declaration comes before it)
    if (IsKw("atEnd") && (PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Text == "of" || PeekAt(1).Is("{"))) {
      return;
    }
    if (caseBody && IsOp(",")) {
      return;
    }
    CheckUnderscoreName();
    throw Error("expected end of statement");
  }

  // ownerName: class or trait whose constructors may appear in this block
  // A "} atEnd { }" on the same line as the closing brace, or with the atEnd on the next line, belongs to what it follows: a function,
  // a constructor, a class, or any other statement with a block (spec 14.2, forms 2 to 5). It becomes the last child, an AtEnd node with
  // the text "trailing". After an atEnd block or a catch, and anywhere else, an atEnd that starts a line is a standalone block.
  Node ParseStatement(string? ownerName = null, bool caseBody = false) {
    var statement = ParseStatementCore(ownerName, caseBody);
    // Some a = Some() atEnd { } is atEnd of a (spec 14.2), also after a declaration that ends with } and after a multiple declaration
    if (IsKw("atEnd") && PeekAt(1).Is("{") && pos > 0 && Peek.Line == toks[pos - 1].Line && DeclaredNames(statement) is { Count: > 0 } declared) {
      var at = Next();
      var of = new Node("AtEndOf", at, "decl");
      foreach (var name in declared) {
        of.Add(new Node("Name", at, name));
      }
      statement.Add(of.Add(ParseBlock()));
      return statement;
    }
    if (IsKw("atEnd") && PeekAt(1).Is("{") && pos > 0 && Peek.Line == toks[pos - 1].Line && !toks[pos - 1].Is("}")) {
      throw Error("expected end of statement: an atEnd { } on the same line follows a declaration (atEnd of x) or a closing brace");
    }
    while (pos > 0 && toks[pos - 1].Is("}") && statement.Kind is not ("AtEnd" or "AtEndOf" or "Catch")
           && (IsKw("atEnd") && PeekAt(1).Is("{") || AtEndOnNextLine())) {
      if (IsNewline) {
        Next();   // the atEnd on the line after the closing brace (spec 14.2)
      }
      var t = Next();
      statement.Add(new Node("AtEnd", t, "trailing").Add(ParseBlock()));
    }
    return statement;
  }

  // } then, on the next line, atEnd {
  bool AtEndOnNextLine() =>
    IsNewline && PeekAt(1).Kind == TokenKind.Keyword && PeekAt(1).Text == "atEnd" && PeekAt(2).Is("{")
    && PeekAt(1).Line == toks[pos - 1].Line + 1;

  // the variables a statement declares: a declaration, or the declarations of a multiple assignment
  static List<string> DeclaredNames(Node statement) => statement.Kind switch {
    "Decl" when statement.Text != null => new List<string> { statement.Text },
    "MultiAssign" => statement.Children[0].Children.Where(target => target.Kind == "Decl" && target.Text != null).Select(target => target.Text!).ToList(),
    _ => new List<string>()
  };

  Node ParseStatementCore(string? ownerName, bool caseBody) {
    classMember = ownerName != null;   // a field of a class can have accessor blocks (spec 11.1.4)
    if (ownerName == null && Peek.Kind == TokenKind.Ident && Peek.Text == "replace" && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line
        && PeekAt(2).Is("=")) {
      // replace message = s + num (spec 11.1.1): a field of a parent set by a constructor; a word here, not a keyword
      var word = Next();
      var field = Next();
      Next();
      return new Node("ReplaceField", word, field.Text).Add(ParseExpr());
    }
    if (ownerName == null && Peek.Kind == TokenKind.Ident && Peek.Text == "semaphore" && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line
        && (PeekAt(2).Is("=") || PeekAt(2).Kind is TokenKind.Newline or TokenKind.Eof || PeekAt(2).Is("}") || PeekAt(2).Is(";")
            || PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Text == "timeout")) {
      // semaphore pool = 12 timeout 1500 (spec 20.14): a word here, not a keyword
      Next();
      var name = Next();
      var sem = new Node("Semaphore", name, name.Text);
      if (AcceptOp("=")) {
        sem.Add(new Node("Init", name).Add(ParseExpr()));
      }
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout") {
        var word = Next();
        sem.Add(new Node("Timeout", word).Add(ParseTimeoutOperand()));
      }
      EndStatement(caseBody);
      return sem;
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "wait" && PeekAt(1).Line == Peek.Line && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Text == "on"
        && PeekAt(2).Kind == TokenKind.Ident) {
      // wait on ev [from x] as data [timeout t] { ... } (spec 20.4.7): the single-target form
      var start = Next();
      Next();   // on
      return ParseWaitStatement(start);
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "wait" && PeekAt(1).Kind is TokenKind.Newline && NextLineWord(1, "on")) {
      return ParseWaitMulti(Next());   // wait alone on its line, then the on branches (spec 20.2.1)
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "wait" && WaitStatementAhead()) {
      return ParseWaitStatement(Next());   // wait t as res { ... } timeout 1000 { ... } (spec 20.2.1): on is optional with one waitable
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "wait" && PeekAt(1).Line == Peek.Line
        && PeekAt(1).Kind is TokenKind.Ident or TokenKind.Int or TokenKind.Real or TokenKind.String && !PeekAt(2).Is("=")) {
      // wait delay, wait t timeout 500 (spec 20.2): a wait, not the declaration of a variable delay of a type wait
      var start = Peek;
      var waitStatement = new Node("ExprStmt", start).Add(ParseExpr());
      if (waitStatement.Children[0] is { Kind: "Wait", Children.Count: > 0 } waited && waited.Children[0].Kind != "Call") {
        // wait t timeout 50 [{ ... }] catch E { ... }: the statement form; without a block its clauses are on the same line
        var withClauses = new Node("WaitOn", start);
        withClauses.Children.AddRange(waited.Children);
        int before = withClauses.Children.Count;
        ParseWaitClauses(withClauses, withClauses.Children[^1].Kind == "TimeoutBlock");
        if (withClauses.Children.Count > before) {
          return withClauses;
        }
      }
      EndStatement(caseBody);
      return waitStatement;
    }
    if (ownerName == null && Peek.Kind == TokenKind.Ident && Peek.Text == "atLibStart" && PeekAt(1).Is("{")) {
      var start = Next();
      return new Node("AtLibStart", start).Add(ParseBlock());   // the startup code of a library, in lib.df (spec 15.8)
    }
    if (ownerName == null && Peek.Kind == TokenKind.Ident && Peek.Text == "atLibEnd" && PeekAt(1).Is("{")) {
      var end = Next();
      return new Node("AtLibEnd", end).Add(ParseBlock());   // the end code of a library, in lib.df (spec 14.2, 15.8)
    }
    if (DflibMode && ownerName == null && (Peek.Kind == TokenKind.Ident && Peek.Text == "native"
        || IsOp("[") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(2).Is("]") && PeekAt(3).Kind == TokenKind.Ident && PeekAt(3).Text == "native")) {
      return ParseNative();
    }
    if (BindingSyntax && ownerName == null && Peek.Kind == TokenKind.Ident && Peek.Text == "handle" && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line) {
      return ParseHandle();
    }
    if (DflibMode && ownerName == null && IsTargetBlock()) {
      return ParseTargetBlock();
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "unsafe" && PeekAt(1).Kind is TokenKind.Newline or TokenKind.Eof) {
      return new Node("FileUnsafe", Next());   // unsafe alone on a line of the file header: the whole file is unsafe (spec 16.2, 12.1)
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "unsafe" && PeekAt(1).Is("{")) {
      var word = Next();
      return new Node("Unsafe", word).Add(ParseBlock(ownerName));   // unsafe { ... } (spec 12.1)
    }
    var mods = ParseModifiers();
    if (DflibMode && ownerName == null && IsVariableMapping()) {
      return WithMods(ParseVariableMapping(), mods);
    }
    if (IsOp("_") && PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Line == Peek.Line) {
      CheckUnderscoreName();   // _Texture2D t: the old weak marker
    }
    if (IsKw("fun") && !IsFunTypeDecl()) {
      return WithMods(ParseFun(), mods);
    }
    if (IsKw("class")) {
      return WithMods(ParseClass(), mods);
    }
    if (IsKw("trait")) {
      return WithMods(ParseTrait(), mods);
    }
    if (IsKw("enum")) {
      return WithMods(ParseEnum(), mods);
    }
    // bitfield32 Name { Flag: bitPosition, ... } (spec 3.1.1)
    if (Peek.Kind == TokenKind.Ident && Peek.Text is "bitfield8" or "bitfield16" or "bitfield32" or "bitfield64"
        && PeekAt(1).Kind == TokenKind.Ident) {
      return WithMods(ParseEnum(), mods);
    }
    // struct Name { fields, methods }, struct<fixed> Name { ... } (spec 11.1.5); struct is a keyword only here
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "struct" && (PeekAt(1).Kind == TokenKind.Ident || PeekAt(1).Is("<"))) {
      return WithMods(ParseStruct(), mods);
    }
    // Generic Name { type, type, Set }: a named set of types (spec 11.3.6)
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "Generic" && PeekAt(1).Kind == TokenKind.Ident && BraceAhead(2)) {
      return WithMods(ParseGenericSet(), mods);
    }
    if (ownerName != null && Peek.Kind == TokenKind.Ident && Peek.Text == ownerName && PeekAt(1).Is("(")) {
      return WithMods(ParseConstructor(), mods);
    }
    // pos { r32 x, r32 y }: a field group of a class (spec 11.1.4.1)
    if (ownerName != null && Peek.Kind == TokenKind.Ident && BraceAhead(1)) {
      return WithMods(ParseFieldGroup(), mods);
    }
    // placeholder Item (inside a trait)
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "placeholder" && PeekAt(1).Kind == TokenKind.Ident) {
      var after = PeekAt(2);
      if (after.Kind is TokenKind.Newline or TokenKind.Eof || after.Is(";") || after.Is("}")) {
        Next();
        var name = Next();
        EndStatement(caseBody);
        return WithMods(new Node("Placeholder", name, name.Text), mods);
      }
    }
    if (mods.Count > 0) {
      var decl = ParseSimple(!caseBody);
      if (decl.Kind != "Decl") {
        throw ErrorAt("modifiers can only be applied to declarations", mods[0]);
      }
      EndStatement(caseBody);
      return WithMods(decl, mods);
    }
    if (IsOp("{")) {
      return ParseBlockStatement();
    }
    if (Peek.Kind == TokenKind.Label) {
      var l = Next();
      return new Node("Label", l, l.Text);
    }
    if (Peek.Kind == TokenKind.Keyword) {
      switch (Peek.Text) {
        case "namespace":
          return ParseNamespace();
        case "import":
          return ParseImport();
        case "alias":
          return ParseAlias();
        case "if":
          return ParseIf();
        case "while":
          return ParseWhile();
        case "for":
          return ParseFor();
        case "switch":
          return ParseSwitch();
        case "jump":
          return ParseJump(caseBody);
        case "break":
          return ParseBreak(caseBody);
        case "continue":
          return ParseContinue(caseBody);
        case "return":
          return ParseReturn(caseBody);
        case "throw":
          return ParseThrow(caseBody);
        case "catch":
          return ParseCatch();
        case "atEnd":
          return PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Text == "of" ? ParseAtEndOf() : ParseAtEnd();
        case "enforce":
          if (PeekAt(1).Kind == TokenKind.Ident && (PeekAt(2).Is(",") || BraceAhead(2) || PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Text == "timeout"
              || PeekAt(2).Is(".") && PeekAt(3).Kind == TokenKind.Ident && PeekAt(3).Text == "take" && PeekAt(4).Is("(") && EnforceTakeBlock())) {
            return ParseEnforce();
          }
          break;   // enforce <expression> as a statement (spec 7.2.6): ParseSimple reads it
      }
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "wait" && (PeekAt(1).Line != Peek.Line || PeekAt(1).Kind is TokenKind.Newline or TokenKind.Eof
        || PeekAt(1).Kind == TokenKind.Op && PeekAt(1).Text is "}" or ";")) {
      // a bare wait (spec 20.8): a checkpoint, it does not stop
      var bare = new Node("Wait", Next());
      EndStatement(caseBody);
      return bare;
    }
    var simple = ParseSimple(!caseBody);
    EndStatement(caseBody);
    return simple;
  }

  // wait t as ..., wait t { ...: after wait, a name (a.b.c) and then as, from or { on the same line (spec 20.2.1)
  bool WaitStatementAhead() {
    var first = PeekAt(1);
    if (first.Line != Peek.Line || first.Kind != TokenKind.Ident || first.Text == "on") {
      return false;
    }
    int at = 1;
    while (PeekAt(at + 1).Is(".") && PeekAt(at + 2).Kind == TokenKind.Ident) {
      at += 2;
    }
    var after = PeekAt(at + 1);
    if (after.Is("(")) {
      // wait t.getCount() as n { }: a call where a waitable is named, an error of ParseWaitTarget (spec 20.2.1)
      int depth = 0;
      do {
        at++;
        var token = PeekAt(at);
        if (token.Kind is TokenKind.Eof || token.Line != Peek.Line) {
          return false;
        }
        depth += token.Is("(") ? 1 : token.Is(")") ? -1 : 0;
      } while (depth > 0);
      after = PeekAt(at + 1);
    }
    return after.Line == Peek.Line && (after.Is("{") || after.Kind is TokenKind.Ident or TokenKind.Keyword && after.Text is "as" or "from");
  }

  // the first word on the next lines (after skip tokens of this line) is word
  bool NextLineWord(int skip, string word) {
    int save = pos;
    for (int i = 0; i < skip; i++) {
      Next();
    }
    SkipNewlines();
    bool found = Peek.Kind is TokenKind.Ident or TokenKind.Keyword && Peek.Text == word;
    pos = save;
    return found;
  }

  // timeout <operand> on the next line: the clause of a wait, not a statement that uses a variable named timeout
  bool TimeoutClauseOnNextLine() {
    int save = pos;
    SkipNewlines();
    bool found = Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" && PeekAt(1).Line == Peek.Line
      && PeekAt(1).Kind is TokenKind.Int or TokenKind.Real or TokenKind.Ident;
    pos = save;
    return found;
  }

  // the waitable of a branch: a variable or an object, never a call (spec 20.2.1)
  Node ParseWaitTarget() {
    bool savedBrace = noBrace;
    noBrace = true;
    var at = Peek;
    var target = ParseUnary();
    noBrace = savedBrace;
    if (target.Kind == "Call") {
      throw ErrorAt("a wait names a variable or an object, not a call: make the promise first, then wait on it (spec 20.2.1)", at);
    }
    return target;
  }

  // wait, then on its own lines: on x [, y] [from z] [as v] { ... } ..., then the clauses (spec 20.2.1); the word wait is read
  Node ParseWaitMulti(Token start) {
    var multi = new Node("WaitMulti", start);
    while (NextLineWord(0, "on")) {
      SkipNewlines();
      var on = Next();
      var branch = new Node("WaitBranch", on).Add(ParseWaitTarget());
      while (AcceptOp(",")) {
        branch.Add(ParseWaitTarget());
      }
      if (Peek.Kind is TokenKind.Ident or TokenKind.Keyword && Peek.Text == "from") {
        var word = Next();
        branch.Add(new Node("From", word).Add(ParseWaitTarget()));
      }
      if (Peek.Kind is TokenKind.Ident or TokenKind.Keyword && Peek.Text == "as") {
        Next();
        branch.Text = ExpectIdent().Text;
      }
      branch.Add(ParseBlock());
      multi.Add(branch);
    }
    ParseWaitClauses(multi, true);
    return multi;
  }

  // the clauses of a wait (spec 20.2.1): timeout t [{ ... }], catch E [ex] [on x], atEnd, default; after a closing brace they can be on the
  // next line (14.2)
  void ParseWaitClauses(Node wait, bool afterBrace) {
    while (true) {
      bool here = !IsNewline;
      if (here && Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" || afterBrace && TimeoutClauseOnNextLine()) {
        SkipNewlines();
        var word = Next();
        bool savedBrace = noBrace;
        noBrace = true;
        wait.Add(new Node("Timeout", word).Add(ParseTimeoutOperand()));
        noBrace = savedBrace;
        afterBrace = IsOp("{") && Peek.Line == word.Line;
        if (afterBrace) {
          wait.Add(new Node("TimeoutBlock", Peek).Add(ParseBlock()));
        }
        continue;
      }
      if ((here || afterBrace) && PeekEnforceClause()) {
        int save = pos;
        SkipNewlines();
        if (Peek.Text is "null" or "lockfail") {
          pos = save;
          return;
        }
        ParseOneEnforceClause(wait);
        afterBrace = true;
        continue;
      }
      return;
    }
  }

  // wait [on] x [from y] [as v] [{ ... }] [timeout t [{ ... }]] (spec 20.2.1); the word wait is read, on too
  Node ParseWaitStatement(Token start) {
    bool savedBrace = noBrace;
    var waitOn = new Node("WaitOn", start).Add(ParseWaitTarget());
    if (Peek.Kind is TokenKind.Ident or TokenKind.Keyword && Peek.Text == "from") {
      var word = Next();
      noBrace = true;
      waitOn.Add(new Node("From", word).Add(ParseUnary()));
      noBrace = savedBrace;
    }
    if (Peek.Kind is TokenKind.Ident or TokenKind.Keyword && Peek.Text == "as") {
      Next();
      waitOn.Text = ExpectIdent().Text;
    }
    if (IsOp("{")) {
      waitOn.Add(ParseBlock());
      if (!IsNewline || TimeoutClauseOnNextLine()) {
        SkipNewlines();   // } then timeout ... on the next line belongs to the wait, as atEnd (spec 20.2.1, 14.2)
      }
    }
    ParseWaitClauses(waitOn, waitOn.Children[^1].Kind == "Block");
    return waitOn;
  }

  Node ParseBlock(string? ownerName = null) {
    SkipNewlines();
    var open = ExpectOp("{");
    var block = new Node("Block", open);
    bool saved = noBrace;
    noBrace = false;
    SkipTerminators();
    while (!IsOp("}")) {
      if (AtEnd) {
        if (!Recovering) {
          throw ErrorAt("unclosed '{'", open);
        }
        // the block is kept (a function still being written stays in the tree); the blocks around it close without one more error
        if (!endReported) {
          endReported = true;
          Errors.Add(ErrorAt("unclosed '{'", open));
          if (Errors.Count > ErrorLimit) {
            throw new StopParsing();
          }
        }
        noBrace = saved;
        return block;
      }
      int start = pos;
      var flags = (noBrace, noAngle, switchSubject, inTimeout);
      try {
        block.Add(ParseStatement(ownerName));
      } catch (DfException ex) when (Recovering) {
        if (Recover(ex, start, flags)) {
          throw new StopParsing();
        }
        continue;
      }
      SkipTerminators();
    }
    Next();
    noBrace = saved;
    return block;
  }

  // { ... } or { ... } while cond
  Node ParseBlockStatement() {
    var block = ParseBlock();
    if (IsKw("while")) {
      var w = Next();
      var node = new Node("DoWhile", w).Add(block).Add(ParseCondition());
      EndStatement(false);
      return node;
    }
    return block;
  }

  Node ParseCondition() {
    bool saved = noBrace;
    noBrace = true;
    var e = ParseExpr();
    noBrace = saved;
    return e;
  }

  bool PeekElse() {
    int save = pos;
    SkipNewlines();
    bool found = IsKw("else");
    pos = save;
    return found;
  }

  bool AcceptElse() {
    if (!PeekElse()) {
      return false;
    }
    SkipNewlines();
    Next();
    return true;
  }

  // namespace a.b.c   |   namespace local
  Node ParseNamespace() {
    var t = Next();
    var name = ParseQualifiedName(true);
    EndStatement(false);
    return new Node(name == "local" ? "NamespaceLocal" : "Namespace", t, name == "local" ? null : name);
  }

  // [stdcall] native i32 MessageBoxW(Window owner, *u16 text) (spec 22): a C function of the library, no body; with no result type it returns
  // nothing (native CoTaskMemFree(CoMem p)). It is a Fun with the modifier extern and a Native child (the calling convention, if written)
  Node ParseNative() {
    string? convention = null;
    if (AcceptOp("[")) {
      convention = ExpectIdent().Text;
      ExpectOp("]");
    }
    var word = Next();
    var rets = new Node("Returns", word);
    if (!(Peek.Kind == TokenKind.Ident && PeekAt(1).Is("("))) {
      rets.Add(ParseType(false));
    }
    var name = ExpectIdent();
    var node = new Node("Fun", name, name.Text);
    node.Add(new Node("Mods", word, "extern"));
    if (rets.Children.Count > 0) {
      node.Add(rets);
    }
    node.Add(ParseParams());
    node.Add(new Node("NoBody", name));
    node.Add(new Node("Native", word, convention));
    EndStatement(false);
    return node;
  }

  // linux-x64, osx-arm64 { ... } | *-x64 { ... } | linux-* { ... } (spec 22): the items of some targets
  bool IsTargetBlock() =>
    (Peek.Kind == TokenKind.Ident || IsOp("*")) && PeekAt(1).Is("-") && (PeekAt(2).Kind == TokenKind.Ident || PeekAt(2).Is("*"))
    && PeekAt(1).Line == Peek.Line && PeekAt(2).Line == Peek.Line;

  Node ParseTargetBlock() {
    var start = Peek;
    var patterns = new List<string>();
    do {
      string system = IsOp("*") ? Next().Text : ExpectIdent().Text;
      ExpectOp("-");
      string cpu = IsOp("*") ? Next().Text : ExpectIdent().Text;
      patterns.Add(system + "-" + cpu);
    } while (AcceptOp(","));
    var node = new Node("TargetBlock", start, string.Join(",", patterns));
    node.Add(ParseBlock());
    return node;
  }

  // i32 total -> native i32 total | &i32 shared -> native i32 shared | i32 timezone -> _get_timezone(=timezone) (spec 22): a C variable
  bool IsVariableMapping() {
    int at = IsOp("&") ? 1 : 0;
    return PeekAt(at).Kind is TokenKind.Ident or TokenKind.Keyword && PeekAt(at + 1).Kind == TokenKind.Ident && PeekAt(at + 2).Is("->");
  }

  Node ParseVariableMapping() {
    bool writable = AcceptOp("&");
    var type = ParseType(false);
    var name = ExpectIdent();
    var arrow = ExpectOp("->");
    var node = new Node("VarMapping", name, name.Text).Add(type);
    if (writable) {
      node.Add(new Node("ReadWrite", name));
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "native") {
      Next();
      var cType = ParseType(false);
      var symbol = ExpectIdent();
      node.Add(new Node("NativeVar", symbol, symbol.Text).Add(cType));
      EndStatement(false);
      return node;
    }
    if (writable) {
      throw ErrorAt("a variable read through a function is read-only: write it without & (spec 22)", arrow);
    }
    node.Add(new Node("Mapping", arrow));
    if (IsOp("{")) {
      node.Add(ParseBlock());
    } else {
      var block = new Node("Block", arrow);
      block.Add(ParseStatement());
      node.Add(block);
    }
    return node;
  }

  // handle Db addr | handle File i32 invalid -1 (spec 22): a C handle, a type of the program
  Node ParseHandle() {
    var word = Next();
    var name = ExpectIdent();
    var node = new Node("Handle", name, name.Text);
    node.Add(new Node("Mods", word, "public"));
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "struct" && PeekAt(1).Is("{")) {
      throw Error("a handle made of a struct (handle T struct { ... }) is not built yet (spec 22)");
    }
    node.Add(ParseType(false));
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "invalid" && Peek.Line == name.Line) {
      var invalid = Next();
      node.Add(new Node("Invalid", invalid).Add(ParseExpr()));
    }
    EndStatement(false);
    return node;
  }

  // import lib zlib | import lib static zlib 2.0beta (spec 22): a C library, its .dflib and its binaries
  Node ParseImportLib(Token t) {
    Next();   // lib
    var node = new Node("ImportLib", t);
    if (Peek.Line == t.Line && (IsKw("static") || Peek.Kind == TokenKind.Ident && Peek.Text == "dynamic") && PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword
        && PeekAt(1).Line == t.Line) {
      node.Add(new Node("LibKind", Peek, Next().Text));
    }
    node.Text = ExpectIdent().Text;
    var version = new System.Text.StringBuilder();
    while (!IsNewline && !AtEnd && !IsOp(";") && Peek.Line == t.Line) {
      version.Append(Next().Text);   // 1.2.3, 2.0beta: the tokens as written, without spaces
    }
    if (version.Length > 0) {
      node.Add(new Node("LibVersion", t, version.ToString()));
    }
    EndStatement(false);
    return node;
  }

  // import a.b.c   |   import Root.Console   |   import gfx, Root.Math (spec 16.2): one Import node per path
  Node ParseImport() {
    var t = Next();
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "lib" && PeekAt(1).Line == t.Line && PeekAt(1).Kind is TokenKind.Ident or TokenKind.Keyword) {
      return ParseImportLib(t);
    }
    var imports = new List<Node> { new Node("Import", t, ParseQualifiedName(true)) };
    while (AcceptOp(",")) {
      imports.Add(new Node("Import", t, ParseQualifiedName(true)));
    }
    EndStatement(false);
    if (imports.Count == 1) {
      return imports[0];
    }
    var group = new Node("ImportGroup", t);
    foreach (var import in imports) {
      group.Add(import);
    }
    return group;
  }

  // alias Root as r   |   alias u8 as byte8   |   alias Root.Console.Log as log
  Node ParseAlias() {
    Next();
    var start = Peek;
    // alias [stdcall] fun i64(Hwnd, u32) as WndProc (spec 22): a function type, the type of a callback; the convention only in a .dflib
    if (IsKw("fun") || IsOp("[") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(2).Is("]")) {
      string? convention = null;
      if (AcceptOp("[")) {
        var conv = ExpectIdent();
        if (!BindingSyntax) {
          throw ErrorAt("a calling convention is written only in a .dfbind, on a native or a callback type (spec 22)", conv);
        }
        convention = conv.Text;
        ExpectOp("]");
      }
      if (!IsKw("fun")) {
        throw Error("expected a function type after the calling convention: alias [stdcall] fun i32(i32) as Name (spec 22)");
      }
      var funType = ParseType(false);
      if (!IsKw("as")) {
        throw Error("expected 'as' in alias");
      }
      Next();
      var aliasName = ExpectIdent();
      var funAlias = new Node("Alias", aliasName, aliasName.Text).Add(funType);
      if (BindingSyntax) {
        funAlias.Add(new Node("Native", start, convention));   // the library convention fills it when none is written
      }
      EndStatement(false);
      return funAlias;
    }
    int beforeOriginal = pos;
    string original = ParseQualifiedName();
    Node originalType = new Node("Type", start, original);
    if (IsOp("<")) {
      pos = beforeOriginal;
      originalType = ParseType(false);   // alias Source<string> as SourceString: a copy of a generic (spec 16)
    }
    if (!IsKw("as")) {
      throw Error("expected 'as' in alias");
    }
    Next();
    var name = ExpectIdent();
    var node = new Node("Alias", name, name.Text).Add(originalType);
    EndStatement(false);
    return node;
  }

  // if c { } else { }   |   if c then statement   (same line, no else)
  Node ParseIf() {
    var t = Next();
    var cond = ParseCondition();
    if (IsKw("then")) {
      var then = Next();
      if (Peek.Line != then.Line || IsNewline || AtEnd) {
        throw ErrorAt("the statement after 'then' must be on the same line", then);
      }
      if (IsOp("{")) {
        throw Error("'then' takes a single statement; use 'if cond { }' for blocks");
      }
      var body = ParseStatement();
      if (PeekElse()) {
        throw ErrorAt("'if ... then' cannot have 'else'; use braces", then);
      }
      return new Node("IfThen", t).Add(cond).Add(body);
    }
    var node = new Node("If", t).Add(cond).Add(ParseBlock());
    if (AcceptElse()) {
      var els = new Node("Else", t);
      els.Add(IsKw("if") ? ParseIf() : ParseBlock());
      node.Add(els);
    }
    return node;
  }

  Node ParseWhile() {
    var t = Next();
    return new Node("While", t).Add(ParseCondition()).Add(ParseBlock());
  }

  // for u8 i = 0..10 step i += 2 { }   |   for char c in s { }   |   for key in list.keys { }
  Node ParseFor() {
    var t = Next();
    var node = new Node("For", t);
    bool saved = noBrace;
    noBrace = true;
    if (Peek.Kind == TokenKind.Ident && (PeekAt(1).Is("in") || PeekAt(1).Is("="))) {
      // for i = 0..10: the type comes from the ends of the range, as with var (spec 10)
      var n = Next();
      node.Add(new Node("Var", n, n.Text));
    } else if (IsOp("(")) {
      // for (string key, i32 value) in m: the items of each tuple go into separate variables (spec 6.4)
      node.Add(ParseForDestructure(null, true));
    } else if (Peek.Kind == TokenKind.Ident && Peek.Text == "var" && PeekAt(1).Is("(")) {
      // for var (key, value) in m: every variable takes its type from the item
      var v = Next();
      node.Add(ParseForDestructure(new Node("Type", v, "var"), true));
    } else if (Peek.Kind == TokenKind.Ident && Peek.Text == "var" && PeekAt(1).Kind == TokenKind.Ident && PeekAt(2).Is(",")) {
      // for var key, value in m: the same without the parentheses
      var v = Next();
      node.Add(ParseForDestructure(new Node("Type", v, "var"), false));
    } else if (Peek.Kind == TokenKind.Ident && PeekAt(1).Is(",")) {
      // for key, value in m: names only, without the parentheses
      node.Add(ParseForDestructure(null, false));
    } else {
      CheckOldMarker();
      // for &Task task in tasks: a read/write borrow of each item (spec 6.4)
      bool writable = IsOp("&") && !PeekAt(1).Is("@") && !PeekAt(1).Is("%") && !PeekAt(1).Is("*") && AcceptOp("&");
      bool counted = !writable && IsCountedMarker();   // for @Dog dog in pack (spec 12.7): the same as for var dog in pack
      if (counted) {
        Next();
      }
      var type = ParseType();
      var n = ExpectIdent();
      var loopVar = new Node(writable ? "WritableVar" : "Var", n, n.Text).Add(type);
      if (counted) {
        loopVar.Add(new Node("Counted", n));
      }
      if (IsOp(",")) {
        // for i32 a, string b in c: several variables without the parentheses, as with several results (spec 6.4)
        var list = new Node("Destructure", n).Add(loopVar);
        Next();
        node.Add(ParseForDestructure(null, false, list));
      } else {
        node.Add(loopVar);
      }
    }
    if (IsKw("in")) {
      var tin = Next();
      node.Add(new Node("In", tin).Add(ParseExpr()));
    } else {
      var eq = ExpectOp("=");
      node.Add(new Node("From", eq).Add(ParseExpr()));
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "step") {   // a contextual word: only after the range of a for (spec 10.3)
        var st = Next();
        node.Add(new Node("Step", st).Add(ParseSimple(false)));
      }
    }
    noBrace = saved;
    node.Add(ParseBlock());
    return node;
  }

  // (type name, &type name, @type name, name, ...) of a for header: a Destructure node with one Var per name (WritableVar for &, a Counted
  // child for @: for (string k, @Dog d) in m, spec 12.7); a Var without a type takes the type given (var) or none
  Node ParseForDestructure(Node? sharedType, bool parens, Node? started = null) {
    var list = started ?? new Node("Destructure", parens ? ExpectOp("(") : Peek);
    do {
      CheckOldMarker();
      bool writable = AcceptOp("&");
      bool counted = !writable && IsCountedMarker();
      if (counted) {
        if (sharedType != null) {
          throw Error("for var (a, b): the names take their types from the items, so no type is written inside");
        }
        Next();
      }
      Node? type = sharedType;
      if (counted || !(Peek.Kind == TokenKind.Ident && (PeekAt(1).Is(",") || PeekAt(1).Is(")") || !parens && PeekAt(1).Is("in")))) {
        if (sharedType != null) {
          throw Error("for var (a, b): the names take their types from the items, so no type is written inside");
        }
        type = ParseType();
      }
      var name = ExpectIdent();
      var item = new Node(writable ? "WritableVar" : "Var", name, name.Text);
      if (type != null) {
        item.Add(type);
      }
      if (counted) {
        item.Add(new Node("Counted", name));
      }
      list.Add(item);
    } while (AcceptOp(","));
    if (parens) {
      ExpectOp(")");
    }
    return list;
  }

  // switch val { 1: a, 2: b \n 3, 4, 5: { ... } \n default: c }
  Node ParseSwitch() {
    var t = Next();
    bool savedSubject = switchSubject;
    switchSubject = true;
    var subject = ParseCondition();
    switchSubject = savedSubject;
    if (IsKw("is") && PeekAt(1).Is("?")) {
      return ParseTypeSwitchStatement(t, subject);
    }
    var node = new Node("Switch", t).Add(subject);
    SkipNewlines();
    var open = ExpectOp("{");
    bool saved = noBrace;
    noBrace = false;
    SkipSeparators();
    while (!IsOp("}")) {
      if (AtEnd) {
        throw ErrorAt("unclosed switch", open);
      }
      var c = new Node("Case", Peek);
      if (IsKw("default")) {
        c.Add(new Node("Default", Next()));
      } else {
        c.Add(ParseExpr());
        while (AcceptOp(",")) {
          SkipNewlines();
          c.Add(ParseExpr());
        }
      }
      var colon = ExpectOp(":");
      if (IsOp("{")) {
        c.Add(ParseBlock());
      } else if (Peek.Line != colon.Line) {
        c.Add(ParseCaseLines(colon));
      } else {
        c.Add(ParseStatement(null, true));
      }
      node.Add(c);
      SkipSeparators();
    }
    Next();
    noBrace = saved;
    return node;
  }

  bool switchSubject;   // the value of a switch is being read

  // switch value is ? { Type name: ..., Type, Type: { ... } \n default: ... } (spec 11.3.7): the bodies are the ones of switch
  Node ParseTypeSwitchStatement(Token t, Node subject) {
    Next();
    Next();
    var node = new Node("TypeSwitchStmt", t).Add(subject);
    var open = ExpectOp("{");
    bool saved = noBrace;
    noBrace = false;
    SkipSeparators();
    while (!IsOp("}")) {
      if (AtEnd) {
        throw ErrorAt("unclosed switch", open);
      }
      var arm = new Node("Case", Peek);
      var labels = new Node("Values", Peek);
      while (true) {
        labels.Add(IsKw("default") ? new Node("Default", Next()) : ParseType(false));
        if (Peek.Kind == TokenKind.Ident && PeekAt(1).Is(":")) {
          arm.Text = Next().Text;   // Dog x: the object as that type
        }
        if (!AcceptOp(",")) {
          break;
        }
        SkipNewlines();
      }
      var colon = ExpectOp(":");
      arm.Add(labels);
      if (IsOp("{")) {
        arm.Add(ParseBlock());
      } else if (Peek.Line != colon.Line) {
        arm.Add(ParseCaseLines(colon, true));
      } else {
        arm.Add(ParseStatement(null, true));
      }
      node.Add(arm);
      SkipSeparators();
    }
    Next();
    noBrace = saved;
    if (node.Children.Count < 2) {
      throw ErrorAt("a type switch needs at least one case", open);
    }
    return node;
  }

  // "default:", "Type name:" or "Type, Type, ...:" ahead
  bool AtTypeCaseLabel() {
    if (IsKw("default")) {
      return PeekAt(1).Is(":");
    }
    int save = pos;
    bool saved = noBrace;
    speculating++;   // only tried: an error means "not this reading" (ParseAll)
    try {
      while (true) {
        ParseType(false);
        if (Peek.Kind == TokenKind.Ident && PeekAt(1).Is(":")) {
          Next();
        }
        if (!AcceptOp(",")) {
          return IsOp(":");
        }
        SkipNewlines();
      }
    } catch (DfException) {
      return false;
    } finally {
      speculating--;
      pos = save;
      noBrace = saved;
    }
  }

  // case body on the following lines, up to the next case or the end of the switch
  Node ParseCaseLines(Token colon, bool types = false) {
    var block = new Node("Block", colon);
    SkipTerminators();
    while (!IsOp("}") && !AtEnd && !(types ? AtTypeCaseLabel() : AtCaseLabel())) {
      block.Add(ParseStatement());
      SkipTerminators();
    }
    return block;
  }

  // "default:" or "value, value, ...:" ahead
  bool AtCaseLabel() {
    if (IsKw("default")) {
      return PeekAt(1).Is(":");
    }
    int save = pos;
    bool saved = noBrace;
    speculating++;   // only tried: an error means "not this reading" (ParseAll)
    try {
      ParseExpr();
      while (AcceptOp(",")) {
        SkipNewlines();
        ParseExpr();
      }
      return IsOp(":");
    } catch (DfException) {
      return false;
    } finally {
      speculating--;
      pos = save;
      noBrace = saved;
    }
  }

  // jump name | jump #label# | jump default | jump <case value>
  Node ParseJump(bool caseBody) {
    var t = Next();
    var node = new Node("Jump", t);
    if (Peek.Kind == TokenKind.Label) {
      var l = Next();
      node.Add(new Node("Label", l, l.Text));
    } else if (IsKw("default")) {
      node.Add(new Node("Default", Next()));
    } else if (Peek.Kind == TokenKind.Ident) {
      var n = Next();
      node.Add(new Node("Target", n, n.Text));
    } else {
      node.Add(new Node("CaseValue", Peek).Add(ParseUnary()));
    }
    EndStatement(caseBody);
    return node;
  }

  // break | break Label | break #Label#
  Node ParseBreak(bool caseBody) {
    var t = Next();
    var node = new Node("Break", t);
    if (Peek.Line == t.Line && (Peek.Kind == TokenKind.Ident || Peek.Kind == TokenKind.Label)) {
      node.Text = Next().Text;
    }
    EndStatement(caseBody);
    return node;
  }

  Node ParseContinue(bool caseBody) {
    var t = Next();
    if (Peek.Line == t.Line && (Peek.Kind == TokenKind.Ident || Peek.Kind == TokenKind.Label)) {
      throw Error("'continue' takes no label; use 'jump'");
    }
    EndStatement(caseBody);
    return new Node("Continue", t);
  }

  // the value after timeout (enforce p timeout n, @T() timeout n, wait t timeout n): a time, never a wait, so a variable named wait
  // stays a name there (enforce timeout wait player.bump(2))
  bool inTimeout;

  Node ParseTimeoutOperand() {
    bool saved = inTimeout;
    inTimeout = true;
    try {
      return ParseUnary();
    } finally {
      inTimeout = saved;
    }
  }

  Node ParseReturn(bool caseBody) {
    var t = Next();
    var node = new Node("Return", t);
    // return! val and return? val (spec 20.1): the mark is written against return; return !flag is a negation
    if (Peek.Kind == TokenKind.Op && Peek.Text is "!" or "?" && Peek.Line == t.Line && Peek.Col == t.Col + t.Text.Length) {
      node = new Node(Next().Text == "!" ? "ReturnHold" : "ReturnPost", t);
    }
    bool empty = IsNewline || IsOp(";") || IsOp("}") || AtEnd || (caseBody && IsOp(","));
    if (!empty) {
      node.Add(ParseExpr());
      while (!caseBody && AcceptOp(",")) {
        node.Add(ParseExpr());
      }
    }
    EndStatement(caseBody);
    return node;
  }

  // throw Exception("msg")   |   throw Panic(3)
  Node ParseThrow(bool caseBody) {
    var t = Next();
    var node = new Node("Throw", t).Add(ParseExpr());
    EndStatement(caseBody);
    return node;
  }

  // catch { }   |   catch Exception { }   |   catch OverflowException ex { }   |   catch all ex { }   |   catch my.lib.Err e { }
  // in an enforce also: catch E [ex] on a, b { } (spec 7.2)
  Node ParseCatch(bool inEnforce = false) {
    var t = Next();
    var node = new Node("Catch", t);
    bool OnFollows() => Peek.Kind == TokenKind.Ident && Peek.Text == "on" && PeekAt(1).Kind == TokenKind.Ident;
    if (Peek.Kind == TokenKind.Ident) {
      var start = Peek;
      string first = ParseQualifiedName();
      if (Peek.Kind == TokenKind.Ident && !OnFollows()) {
        var name = Next();
        node.Text = name.Text;
        node.Add(new Node("Type", start, first));
      } else {
        if (first.Contains('.')) {
          throw Error("expected the exception variable name");
        }
        node.Text = first;
      }
    }
    if (OnFollows()) {
      if (!inEnforce) {
        throw Error("catch ... on is a clause of an enforce (spec 7.2): it lists the variables of the enforce");
      }
      node.Add(ParseOnList());
    }
    node.Add(ParseBlock());
    return node;
  }

  Node ParseAtEnd() {
    var t = Next();
    return new Node("AtEnd", t).Add(ParseBlock());
  }

  // atEnd of a, b { }: code tied to the listed variables (spec 14.2, form 1)
  Node ParseAtEndOf() {
    var t = Next();
    Next();   // of
    var node = new Node("AtEndOf", t);
    do {
      var name = ExpectIdent();
      node.Add(new Node("Name", name, name.Text));
    } while (AcceptOp(","));
    node.Add(ParseBlock());
    return node;
  }

  // enforce a, b { } else { }   |   enforce a, b { } null [on a] { } lockfail [on b] { } atEnd { } catch E [ex] [on a, b] { } ... (spec 7.2)
  // The clauses become children after the block: EnforceNull and EnforceLockFail (with an On child when they list variables), Catch,
  // and AtEnd with the text "enforce". else is valid only alone.
  // enforce pool.take(10) { (a semaphore, spec 20.14), not the enforce expression enforce list.take(3): a block follows the call
  bool EnforceTakeBlock() {
    int depth = 0;
    for (int at = pos + 5; at < toks.Count; at++) {   // past enforce name . take (
      if (toks[at].Is("(")) {
        depth++;
      } else if (toks[at].Is(")")) {
        if (depth == 0) {
          var next = at + 1 < toks.Count ? toks[at + 1] : null;
          return next != null && (next.Is("{") || next.Kind == TokenKind.Ident && next.Text == "timeout" || next.Is(","));
        }
        depth--;
      } else if (toks[at].Kind is TokenKind.Newline or TokenKind.Eof) {
        return false;
      }
    }
    return false;
  }

  Node ParseEnforce() {
    var t = Next();
    var node = new Node("Enforce", t);
    do {
      var n = ExpectIdent();
      var name = new Node("Name", n, n.Text);
      if (IsOp(".") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Text == "take" && PeekAt(2).Is("(")) {
        // enforce pool.take(10) { }: several permits of a semaphore (spec 20.14)
        Next();
        var take = Next();
        Next();
        name.Add(new Node("Take", take).Add(ParseExpr()));
        ExpectOp(")");
      }
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout") {
        // enforce p timeout 500: the longest wait for the lock of p (spec 7.2.1)
        var word = Next();
        bool savedBrace = noBrace;
        noBrace = true;
        name.Add(new Node("Timeout", word).Add(ParseTimeoutOperand()));
        noBrace = savedBrace;
      }
      node.Add(name);
    } while (AcceptOp(","));
    node.Add(ParseBlock());
    if (AcceptElse()) {
      node.Add(new Node("Else", t).Add(ParseBlock()));
    }
    ParseEnforceClauses(node);
    return node;
  }

  // the clauses after an enforce block or an enforce expression (spec 7.2.1): EnforceNull, EnforceLockFail, Catch, AtEnd "enforce",
  // EnforceDefault (at most one)
  void ParseEnforceClauses(Node node) {
    bool hasElse = node.Children.Any(child => child.Kind == "Else");
    while (PeekEnforceClause()) {
      SkipNewlines();
      if (hasElse) {
        throw Error("else is valid only when the enforce has no other clause (spec 7.2.1)");
      }
      ParseOneEnforceClause(node);
    }
    if (PeekElse()) {
      throw Error("else is valid only when the enforce has no other clause (spec 7.2.1)");
    }
  }

  void ParseOneEnforceClause(Node node) {
    var c = Next();
    if (c.Text == "catch") {
      pos--;
      node.Add(ParseCatch(true));
    } else if (c.Text == "default") {
      if (node.Children.Any(child => child.Kind == "EnforceDefault")) {
        throw Error("an enforce has at most one default (spec 7.2.1)");
      }
      node.Add(new Node("EnforceDefault", c).Add(ParseBlock()));
    } else if (c.Text == "atEnd") {
      node.Add(new Node("AtEnd", c, "enforce").Add(ParseBlock()));
    } else {
      var clause = new Node(c.Text == "null" ? "EnforceNull" : "EnforceLockFail", c);
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "on") {
        clause.Add(ParseOnList());
      }
      node.Add(clause.Add(ParseBlock()));
    }
  }

  // the next token, past the line breaks, starts a clause of an enforce: null [on], lockfail [on], catch, atEnd {
  bool PeekEnforceClause() {
    int at = pos;
    while (toks[at].Kind == TokenKind.Newline) {
      at++;
    }
    var first = toks[at];
    var second = toks[Math.Min(at + 1, toks.Count - 1)];
    bool opensOrOn = second.Is("{") || second.Kind == TokenKind.Ident && second.Text == "on";
    return first.Kind == TokenKind.Keyword && (first.Text == "catch" || first.Text is "atEnd" or "default" && second.Is("{") || first.Text == "null" && opensOrOn)
      || first.Kind == TokenKind.Ident && first.Text == "lockfail" && opensOrOn;
  }

  // on a, b: the variables of an enforce that a clause is about
  Node ParseOnList() {
    var on = new Node("On", Next());
    do {
      var n = ExpectIdent();
      on.Add(new Node("Name", n, n.Text));
    } while (AcceptOp(","));
    return on;
  }

  // Declaration, multiple assignment, assignment or expression
  Node ParseSimple(bool allowMulti) {
    var start = Peek;
    var first = ParseTarget();

    // a, b = b, a   |   i32 id, string name = getUser()
    if (allowMulti && IsOp(",")) {
      var targets = new Node("Targets", start).Add(first);
      while (AcceptOp(",")) {
        targets.Add(ParseTarget());
      }
      var eq = ExpectOp("=");
      SkipNewlines();
      var values = new Node("Values", eq).Add(ParseExpr());
      while (AcceptOp(",")) {
        SkipNewlines();
        values.Add(ParseExpr());
      }
      return new Node("MultiAssign", eq).Add(targets).Add(values);
    }

    if (first.Kind == "Decl") {
      if (classMember && BraceAhead(0)) {
        SkipNewlines();   // the accessor block on the next line (spec 11.1.4)
        ParseAccessors(first);
      }
      if (IsOp("_=")) {
        throw Error("'_=' is removed: a weak reference is made by a weak variable, %Dog w = first (spec 12.7)");
      }
      if (IsOp("=")) {
        var op = Next();
        SkipNewlines();
        first.Add(new Node("Init", op).Add(ParseExpr()));
      }
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" && pos > 0 && Peek.Line == toks[pos - 1].Line
          && first.Children.Any(child => child.Kind == "Counted") && first.Children.LastOrDefault() is { Kind: "Init" } countedInit
          && countedInit.Children[0].Kind != "CountedOf") {
        // &@Player p = Player() timeout 100: the default wait for the lock of the new object (spec 12.7), as @Player() timeout 100
        var timeoutAt = Next();
        countedInit.Children[0] = new Node("CountedOf", timeoutAt).Add(countedInit.Children[0]).Add(new Node("Timeout", timeoutAt).Add(ParseTimeoutOperand()));
      }
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" && pos > 0 && Peek.Line == toks[pos - 1].Line) {
        // mutex i32 counter = 0 timeout 1000 (spec 20.13)
        first.Add(new Node("Timeout", Next()).Add(ParseTimeoutOperand()));
      }
      return first;
    }

    string? opText = null;
    if (PeekCompoundGt() == ">>=") {
      opText = ">>=";
    } else if (Peek.Kind == TokenKind.Op && AssignOps.Contains(Peek.Text)) {
      opText = Peek.Text;
    }
    if (opText == "_=") {
      throw Error("'_=' is removed: a weak reference is assigned with =, w = %first (spec 12.7)");
    }
    if (opText != null) {
      var opTok = Next();
      if (opText == ">>=") {
        Next();
      }
      SkipNewlines();
      return new Node("Assign", opTok, opText).Add(first).Add(ParseExpr());
    }

    if (first.Kind == "Discard") {
      throw ErrorAt("'_' alone is only valid as an assignment target", start);
    }
    if (first.Kind is "Tuple" or "List" or "Map" or "MapLit") {
      // valid only as the single expression of a function body, its result (spec 13): the compiler decides
      return new Node("ExprStmt", start, "literal").Add(first);
    }
    return new Node("ExprStmt", start).Add(first);
  }

  // One target: "_" (discard), "Type name" (new variable), or an expression
  Node ParseTarget() {
    if (IsOp("_") && !StartsOperand(PeekAt(1))) {
      return new Node("Discard", Next());
    }
    var decl = TryParseDecl();
    if (decl != null) {
      return decl;
    }
    return ParseExpr();
  }

  // Speculative: "Type name" followed by '=', '_=', ',', or end of statement
  Node? TryParseDecl() {
    // %Texture2D texture: a weak reference (spec 12); the '%' touches the type
    CheckOldMarker();
    // &Dog dog: a read/write lend (a target of several results, bool here, &Dog dog = m.tryGet(k), spec 6.6, 13.1.1)
    bool plainReadWrite = IsOp("&") && PeekAt(1).Kind == TokenKind.Ident;
    bool readWrite = IsReadWriteMarker("@") || IsReadWriteMarker("%") || plainReadWrite;   // &@Dog first, &%Dog watcher: read/write (spec 12.7)
    bool weak = readWrite && !plainReadWrite ? PeekAt(1).Is("%") : IsWeakMarker();
    bool counted = readWrite && !plainReadWrite ? PeekAt(1).Is("@") : IsCountedMarker();   // @Dog first: a counted object (spec 12.7)
    bool startsType = weak || counted || plainReadWrite || Peek.Kind == TokenKind.Ident || IsOp("(") || IsOp("*") || IsOp("&") && PeekAt(1).Is("*") || IsKw("fun");
    if (!startsType) {
      return null;
    }
    if (IsOp("(") && FindMatchingParen(pos) is int close && close >= 0 && NextNonNewline(close + 1).Is("{")) {
      return null;   // (i32 a) { ... }(42): a lambda called where it is written (spec 13.3)
    }
    int save = pos;
    speculating++;   // only tried: an error means "not this reading" (ParseAll)
    try {
      if (readWrite) {
        Next();
      }
      if (weak || counted) {
        Next();
      }
      var type = ParseType();
      // arr<i32>[100] samples: the size or capacity on the declaration (spec 6.3)
      Node? size = null;
      if (IsOp("[") && type.Kind == "Type" && type.Text is "arr" or "vec" or "hmap" or "hset" or "set" or "bset" or "list" or "map" && type.Children.Count > 0) {
        var open = Next();
        bool savedBrace = noBrace;
        noBrace = false;
        size = new Node("Size", open).Add(ParseExpr());
        noBrace = savedBrace;
        ExpectOp("]");
      }
      if (Peek.Kind == TokenKind.Ident) {
        var name = Peek;
        var after = PeekAt(1);
        bool ends = after.Kind == TokenKind.Newline || after.Kind == TokenKind.Eof
          || after.Is("=") || after.Is("_=") || after.Is(",") || after.Is(";") || after.Is("}") || classMember && after.Is("{");
        // arr<*byte> names as persistent vulkanNames = ... (spec 12.1)
        bool persistent = after.Kind is TokenKind.Ident or TokenKind.Keyword && after.Text == "as" && PeekAt(2).Kind == TokenKind.Ident && PeekAt(2).Text == "persistent"
          && PeekAt(3).Kind == TokenKind.Ident && PeekAt(3).Line == name.Line;
        if (ends || persistent) {
          Next();
          var decl = new Node("Decl", name, name.Text).Add(type);
          if (persistent) {
            Next();
            Next();
            var id = Next();
            decl.Add(new Node("Persistent", id, id.Text));
          }
          if (weak) {
            decl.Add(new Node("Weak", name));
          }
          if (counted) {
            decl.Add(new Node("Counted", name));
          }
          if (readWrite) {
            decl.Add(new Node("ReadWrite", name));
          }
          return size == null ? decl : decl.Add(size);
        }
      }
    } catch (DfException) {
      // not a declaration
    } finally {
      speculating--;
    }
    pos = save;
    return null;
  }

  // ---------------------------------------------------------------- types

  static bool StartsTypeToken(Token token) {
    return token.Kind == TokenKind.Ident || token.Is("(") || token.Is("*") || token.Is("&") || token.Is("fun");
  }

  // a type alone, as the interface of a compiled library writes it (vec<(u32,bool)>, spec 15.8)
  public Node ParseTypeOnly() => ParseType();

  Node ParseType(bool allowCallback = true) {
    var start = Peek;
    Node type;
    // volatile *T | specific Shape (any is a plain name, spec 11.2)
    if (Peek.Kind == TokenKind.Ident && Peek.Text is "volatile" or "specific" && StartsTypeToken(PeekAt(1))) {
      var word = Next();
      string kind = word.Text switch {
        "volatile" => "Volatile",
        _ => "Specific"
      };
      return new Node(kind, word).Add(ParseType(allowCallback));
    }
    // *T read-only pointer, &*T writable pointer, optional bound: *i32{count}
    CheckOldMarker();
    if (IsOp("*") || IsOp("&") && PeekAt(1).Is("*")) {
      bool writable = IsOp("&");
      Next();
      if (writable) {
        Next();
      }
      type = new Node(writable ? "WritablePointer" : "Pointer", start).Add(ParseType(false));
      if (IsOp("{") && Touching()) {
        var open = Next();
        bool saved = noBrace;
        noBrace = false;
        var bound = new Node("Bound", open).Add(ParseExpr());
        noBrace = saved;
        ExpectOp("}");
        type.Add(bound);
      }
      return type;
    }
    if (IsKw("fun")) {
      // fun(i32, string)  or  fun i32(string)
      Next();
      type = new Node("FunType", start);
      if (!IsOp("(")) {
        type.Add(new Node("Returns", Peek).Add(ParseType(false)));
      }
      type.Add(ParseTypeList());
    } else if (IsOp("(")) {
      type = ParseTupleType();
    } else {
      string name = ParseQualifiedName();
      type = new Node("Type", start, name);
      if (IsOp("<")) {
        Next();
        do {
          type.Add(ParseTypeArg());
        } while (AcceptOp(","));
        ExpectOp(">");
      }
      // i32(string, u8): callback with return type
      if (allowCallback && IsOp("(")) {
        type = new Node("FunType", start).Add(new Node("Returns", start).Add(type)).Add(ParseTypeList());
      }
    }
    if (IsOp("?") && !PeekAt(1).Is("{")) {
      var q = Next();
      type = new Node("Nullable", q).Add(type);
    }
    return type;
  }

  // vec<4, i16> | Grid<Width * Height, Cell>: a type argument may be a count or a value expression
  Node ParseTypeArg() {
    if (IsOp("*") && (PeekAt(1).Is(",") || PeekAt(1).Is(">"))) {
      // Task<*, i32>: any class (spec 20.9); a pointer is *T, with its type after the star
      return new Node("AnyClass", Next(), "*");
    }
    if (Peek.Kind == TokenKind.Int && (PeekAt(1).Is(",") || PeekAt(1).Is(">"))) {
      var n = Next();
      return new Node("Count", n, n.Text);
    }
    if (IsCountedMarker()) {
      // list<@Dog>: a collection of counted objects (spec 12.7)
      var marker = Next();
      return new Node("CountedType", marker).Add(ParseType());
    }
    CheckOldMarker();
    if (IsReadWriteMarker("@")) {
      // list<&@Dog>: a collection of read/write counted objects (spec 12.7)
      var marker = Next();
      Next();
      return new Node("CountedType", marker).Add(ParseType()).Add(new Node("ReadWrite", marker));
    }
    if (IsOp("&") && PeekAt(1).Kind == TokenKind.Ident) {
      // pointer<&i32>: a writable pointer (spec 12.1)
      var marker = Next();
      return new Node("WritableType", marker).Add(ParseType());
    }
    int save = pos;
    speculating++;   // only tried: an error means "not this reading" (ParseAll)
    try {
      var type = ParseType();
      if (IsOp(",") || IsOp(">")) {
        return type;
      }
    } catch (DfException) {
      // not a type
    } finally {
      speculating--;
    }
    pos = save;
    var start = Peek;
    bool savedAngle = noAngle;
    noAngle = true;
    var value = ParseBinary(0);
    noAngle = savedAngle;
    return new Node("ValueArg", start).Add(value);
  }

  Node ParseTypeList() {
    var open = ExpectOp("(");
    var list = new Node("ParamTypes", open);
    if (!IsOp(")")) {
      do {
        // the parameter modes are part of a function type: string(&MyObj), fun(->Dog), fun(@Dog), fun(&%Dog) (spec 13.3.2)
        var at = Peek;
        string marker = ParseParamMarker(false);
        var type = ParseType();
        list.Add(marker == "" ? type : new Node("ModeType", at, marker).Add(type));
      } while (AcceptOp(","));
    }
    ExpectOp(")");
    return list;
  }

  // the marker in front of the type of a parameter: & -> @ &@ % &% (spec 13.1), "" when there is none. named: a parameter name follows
  // the type (a lambda parameter), otherwise the type stands alone (a function type)
  string ParseParamMarker(bool named) {
    CheckOldMarker();
    bool Touching(int index) => PeekAt(index).Line == Peek.Line && PeekAt(index).Col == PeekAt(index - 1).Col + 1;
    if (IsOp("&") && (PeekAt(1).Is("@") || PeekAt(1).Is("%")) && Touching(1) && PeekAt(2).Kind == TokenKind.Ident) {
      Next();
      return Next().Is("%") ? "&%" : "&@";
    }
    if (IsOp("@") && PeekAt(1).Kind == TokenKind.Ident && Touching(1)) {
      Next();
      return "@";
    }
    if (IsOp("%") && PeekAt(1).Kind == TokenKind.Ident && Touching(1) && (!named || PeekAt(2).Kind == TokenKind.Ident)) {
      Next();
      return "%";
    }
    if (IsOp("&") && !PeekAt(1).Is("*")) {
      Next();
      return "&";
    }
    return AcceptOp("->") ? "->" : "";
  }

  // a parameter node with its marker, as ParseParams writes it: &T name, ->T name, @T name, &@T name, %T name, &%T name
  static Node MarkedParam(string marker, Token name, Node type) {
    var p = new Node(marker switch { "&" => "WritableRefParam", "->" => "GiftParam", _ => "Param" }, name, name.Text).Add(type);
    if (marker is "@" or "&@") {
      p.Add(new Node("Counted", name));
    }
    if (marker is "%" or "&%") {
      p.Add(new Node("Weak", name));
    }
    if (marker is "&@" or "&%") {
      p.Add(new Node("ReadWrite", name));
    }
    return p;
  }

  // (i32, r128, string)  or  (i32 val, string name); at least 2 fields
  Node ParseTupleType() {
    var open = ExpectOp("(");
    var tuple = new Node("TupleType", open);
    do {
      Node fieldType;
      if (IsCountedMarker() || IsOp("%") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line && PeekAt(1).Col == Peek.Col + 1) {
        // (@Dog, i32), (%Dog, i32): a counted or weak part (spec 3.2, 12.7)
        var marker = Next();
        fieldType = new Node(marker.Text == "@" ? "CountedType" : "WeakType", marker).Add(ParseType());
      } else if (IsReadWriteMarker("@") || IsReadWriteMarker("%")) {
        // (&@Dog, i32), (&%Dog, i32): a read/write counted part or a weak reference to a read/write object
        var marker = Next();
        bool counted = Next().Text == "@";
        fieldType = new Node(counted ? "CountedType" : "WeakType", marker).Add(ParseType()).Add(new Node("ReadWrite", marker));
      } else if (IsOp("&") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line) {
        // (&Item value, bool isValid): a writable borrow inside a tuple, the result of writableNext() (spec 3.2, 6.7)
        var marker = Next();
        fieldType = new Node("LendType", marker).Add(ParseType());
      } else {
        fieldType = ParseType();
      }
      if (Peek.Kind == TokenKind.Ident) {
        var n = Next();
        tuple.Add(new Node("Field", n, n.Text).Add(fieldType));
      } else {
        tuple.Add(new Node("Field", open).Add(fieldType));
      }
    } while (AcceptOp(","));
    ExpectOp(")");
    if (tuple.Children.Count < 2) {
      throw ErrorAt("a tuple needs at least 2 elements", open);
    }
    return tuple;
  }

  // ---------------------------------------------------------------- declarations

  // fun [type[, type...]] name(params) { }   |   fun [type] name(params)   (no body: trait)
  // fun [type] name = lambda
  // Trait.name( after the results of a function header
  bool QualifiedFunNameAhead() =>
    Peek.Kind == TokenKind.Ident && PeekAt(1).Is(".") && PeekAt(2).Kind == TokenKind.Ident && PeekAt(3).Is("(");

  Node ParseFun() {
    var t = Next();
    var resultNames = new List<string>();
    var rets = new Node("Returns", t);
    var marks = new List<string>();   // fun ->Dog make() gives "g0", fun &Dog at(uns i) lends read/write "w0" (spec 13.1.1)
    while (!(Peek.Kind == TokenKind.Ident && (PeekAt(1).Is("(") || PeekAt(1).Is("=") || IsGenericCallAhead(0)))
           && !((IsOp("==") || IsOp("!=")) && PeekAt(1).Is("("))
           && !QualifiedFunNameAhead()) {
      if (AcceptOp("->")) {
        if (IsCountedMarker() || IsReadWriteMarker("@")) {
          throw Error("a counted result gives its usage already: write fun @T name(), without ->");
        }
        if (IsOp("&")) {
          throw Error("a result is given (->T) or lent read/write (&T), not both");
        }
        marks.Add("g" + rets.Children.Count);
      } else if (IsOp("&") && !PeekAt(1).Is("*") && !IsReadWriteMarker("@") && !IsReadWriteMarker("%")) {
        Next();
        marks.Add("w" + rets.Children.Count);   // &T: the caller writes the result in place (spec 13.1.1)
      }
      CheckOldMarker();
      if (IsOp("%") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == Peek.Line && PeekAt(1).Col == Peek.Col + 1 || IsReadWriteMarker("%")) {
        // fun %Dog recent(), fun &%Dog editor(): a weak result, read-only or read/write (spec 13.1, 12.7)
        bool readWrite = IsOp("&");
        Next();
        if (readWrite) {
          Next();
        }
        marks.Add((readWrite ? "q" : "k") + rets.Children.Count);
      }
      if (IsCountedMarker() || IsReadWriteMarker("@")) {
        // fun @Dog make(), fun &@Dog make(), fun @Dog, i32 pick(): a counted result, read-only or read/write (spec 12.7)
        bool readWrite = IsOp("&");
        Next();
        if (readWrite) {
          Next();
        }
        marks.Add((readWrite ? "r" : "c") + rets.Children.Count);
      }
      rets.Add(ParseType(false));
      if (!DflibMode && Peek.Kind == TokenKind.Ident && (PeekAt(1).Is(",") && PeekAt(2).Kind is TokenKind.Ident or TokenKind.Keyword && PeekAt(3).Kind == TokenKind.Ident
          || PeekAt(1).Kind == TokenKind.Ident && PeekAt(2).Is("("))) {
        throw Error("named results are written only in the mapping of a .dflib: fun T name f(...) -> ... (spec 22)");
      }
      // a .dflib: fun string v version(), fun ZResult res, uns written compress(...): the results have names (spec 22)
      if (DflibMode && Peek.Kind == TokenKind.Ident && (PeekAt(1).Is(",") || PeekAt(1).Kind == TokenKind.Ident && (PeekAt(2).Is("(") || PeekAt(2).Is("<")))) {
        resultNames.Add(Next().Text);
      } else if (DflibMode) {
        resultNames.Add("");
      }
      if (!AcceptOp(",")) {
        break;
      }
    }
    // fun bool ==(V other): the equality operator of a class (spec 11.1.3)
    if (IsOp("!=")) {
      throw Error("'!=' is the negation of '==' and cannot be overloaded");
    }
    // replace fun string SourceString.take(): the implementation of the method of one trait of the class (spec 11.2)
    Token? qualifier = null;
    if (QualifiedFunNameAhead()) {
      qualifier = Next();
      Next();
    }
    var name = IsOp("==") ? Next() : ExpectIdent();
    var node = new Node("Fun", name, name.Text);
    if (qualifier != null) {
      node.Add(new Node("ImplOf", qualifier, qualifier.Text));
    }
    if (rets.Children.Count == 1 && marks is ["c0"] or ["r0"]) {
      rets.Text = marks[0] == "r0" ? "counted-rw" : "counted";   // the only result is counted
    } else if (rets.Children.Count == 1 && marks is ["k0"] or ["q0"]) {
      rets.Text = marks[0] == "q0" ? "weak-rw" : "weak";   // the only result is weak
    } else if (marks.Count > 0) {
      rets.Text = "marks:" + string.Join(",", marks);
    }
    if (rets.Children.Count > 0) {
      node.Add(rets);
    }
    Node? generics = null;
    if (IsOp("<")) {
      generics = ParseGenericParams();
      node.Add(generics);
    }
    if (AcceptOp("=")) {
      node.Kind = "FunVar";
      node.Add(ParseExpr());
      return node;
    }
    node.Add(ParseParams());
    int save = pos;
    SkipNewlines();
    if (DflibMode && IsOp("->")) {
      // fun string v version() -> v = string(zlibVersion())   |   -> { ... }: the mapping of a wrapper function (spec 22)
      var arrow = Next();
      if (resultNames.Any(n => n != "")) {
        if (resultNames.Any(n => n == "")) {
          throw ErrorAt("a mapping names every result or none: fun i32 res, uns written f(...)", arrow);
        }
        node.Add(new Node("ResultNames", arrow, string.Join(",", resultNames)));
      }
      node.Add(new Node("Mapping", arrow));
      if (IsOp("{")) {
        node.Add(ParseBlock());
      } else {
        var block = new Node("Block", arrow);
        block.Add(ParseStatement());
        node.Add(block);
      }
      return node;
    }
    if (resultNames.Any(n => n != "")) {
      throw Error("named results are written only in the mapping of a .dflib: fun T name f(...) -> ... (spec 22)");
    }
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "where") {
      node.Add(ParseWhere());   // inline constraints and 'where' can be mixed (spec 11.3.1)
      save = pos;
      SkipNewlines();
    }
    if (IsOp("{")) {
      node.Add(ParseBlock());
    } else if (IsExecuteBlockAhead()) {
      node.Add(new Node("NoBody", name));
    } else {
      pos = save;
      node.Add(new Node("NoBody", name));
      EndStatement(false);
      return node;
    }
    ParseExecuteBlocks(node);
    return node;
  }

  // executeBefore { } / executeAfter { } after the signature or the body of a trait method (spec 11.2): contextual words, also on the next line
  bool IsExecuteBlockAhead() {
    int at = pos;
    while (toks[at].Kind == TokenKind.Newline) {
      at++;
    }
    return toks[at].Kind == TokenKind.Ident && toks[at].Text is "executeBefore" or "executeAfter" && toks[at + 1].Is("{");
  }

  void ParseExecuteBlocks(Node fun) {
    while (IsExecuteBlockAhead()) {
      SkipNewlines();
      var t = Next();
      string kind = t.Text == "executeBefore" ? "ExecuteBefore" : "ExecuteAfter";
      if (fun.Children.Any(child => child.Kind == kind)) {
        throw Error($"'{t.Text}' is written once on a function");
      }
      fun.Add(new Node(kind, t).Add(ParseBlock()));
    }
  }

  // <Item, Key : Hashable && Named, u64 Width>
  Node ParseGenericParams() {
    var open = ExpectOp("<");
    var node = new Node("GenericParams", open);
    do {
      SkipNewlines();
      if (Peek.Kind == TokenKind.Ident && PeekAt(1).Kind == TokenKind.Ident) {
        var valueType = ParseType(false);
        var valueName = ExpectIdent();
        node.Add(new Node("ValueParam", valueName, valueName.Text).Add(valueType));
        continue;
      }
      var name = ExpectIdent();
      var param = new Node("TypeParam", name, name.Text);
      if (AcceptOp(":")) {
        do {
          param.Add(ParseType(false));
        } while (AcceptOp("&&"));
      }
      node.Add(param);
    } while (AcceptOp(","));
    ExpectOp(">");
    return node;
  }

  // Generic Strings { char, string }   (members may be on several lines)
  Node ParseGenericSet() {
    Next();
    var name = Next();
    var node = new Node("GenericSet", name, name.Text);
    SkipNewlines();
    ExpectOp("{");
    SkipNewlines();
    while (!IsOp("}")) {
      node.Add(ParseType(false));
      SkipNewlines();
      if (!AcceptOp(",")) {
        break;
      }
      SkipNewlines();
    }
    SkipNewlines();
    ExpectOp("}");
    return node;
  }

  // where Source.Item : Numeric, Key : Named && Priced
  Node ParseWhere() {
    var word = Next();
    var node = new Node("Where", word);
    do {
      SkipNewlines();
      var constraint = new Node("Constraint", Peek).Add(ParseType(false));
      ExpectOp(":");
      do {
        constraint.Add(ParseType(false));
      } while (AcceptOp("&&"));
      node.Add(constraint);
    } while (AcceptOp(","));
    return node;
  }

  // (type name [= default], &type name, volatile type name, ->type name, @type name, %type name, ...) (spec 13.1)
  Node ParseParams() {
    var open = ExpectOp("(");
    var ps = new Node("Params", open);
    SkipNewlines();
    if (!IsOp(")")) {
      do {
        SkipNewlines();
        bool frees = false;
        if (BindingSyntax && IsOp("[") && PeekAt(1).Is("~")) {
          Next();
          Next();
          frees = true;   // [~Db db]: the function that frees the handle (spec 22)
        }
        bool isVariadic = AcceptOp("...");
        bool isVolatile = false;
        if (Peek.Kind == TokenKind.Ident && Peek.Text == "volatile" && PeekAt(1).Kind == TokenKind.Ident && PeekAt(2).Kind == TokenKind.Ident) {
          Next();
          isVolatile = true;   // volatile clock now: read through the reference every time (spec 12.3)
        }
        CheckOldMarker();
        string kind = "Param";
        bool readWriteParam = IsReadWriteMarker("@") || IsReadWriteMarker("%");   // &@T name, &%T name (spec 12.7)
        bool readWriteWeak = readWriteParam && PeekAt(1).Is("%");
        if (readWriteParam) {
          Next();
        }
        bool countedParam = readWriteParam ? !readWriteWeak : IsCountedMarker();   // @T name (spec 12.7)
        if (countedParam) {
          Next();
        }
        if (!readWriteParam && IsOp("&") && !PeekAt(1).Is("*")) {
          Next();
          kind = "WritableRefParam";   // &T name: a writable lend (spec 13.1)
        } else if (AcceptOp("->")) {
          kind = "GiftParam";
        }
        bool weakParam = readWriteWeak || kind == "Param" && IsWeakMarker();   // %T name (spec 12)
        if (weakParam) {
          Next();
        }
        if (isVariadic) {
          if (kind != "Param" || isVolatile) {
            throw Error("'...' takes a plain type: ...T name");
          }
          kind = "VariadicParam";
        }
        var type = ParseType();
        var name = ExpectIdent();
        if (IsOp("...")) {
          // T name...
          if (kind != "Param" || isVolatile) {
            throw Error("'...' takes a plain type: T name...");
          }
          Next();
          kind = "VariadicParam";
        }
        if (IsOp("!")) {
          throw Error("a copy is chosen by the caller: f(x!)");
        }
        var p = new Node(kind, name, name.Text).Add(type);
        if (frees) {
          ExpectOp("]");
          if (kind != "Param") {
            throw ErrorAt("the handle to free is written [~T name], with no other marker (spec 22)", name);
          }
          p.Add(new Node("Frees", name));
        }
        if (countedParam) {
          if (kind != "Param" || weakParam) {
            throw ErrorAt("a counted parameter is @T name, with no other marker", name);
          }
          p.Add(new Node("Counted", name));
        }
        if (weakParam) {
          if (kind != "Param") {
            throw ErrorAt("a weak parameter is %T name, with no other marker", name);
          }
          p.Add(new Node("Weak", name));
        }
        if (readWriteParam) {
          p.Add(new Node("ReadWrite", name));
        }
        if (isVolatile) {
          p.Add(new Node("Volatile", name));
        }
        // Collection collection as parent (spec 12.5): parent is a keyword only right after as
        if (IsKw("as") && PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Text == "parent") {
          var asWord = Next();
          Next();
          p.Add(new Node("AsParent", asWord));
        }
        if (IsOp("=")) {
          var eq = Next();
          p.Add(new Node("Default", eq).Add(ParseExpr()));
        }
        ps.Add(p);
        SkipNewlines();
      } while (AcceptOp(","));
    }
    ExpectOp(")");
    return ps;
  }

  // : Parent, TraitA, TraitB
  // owner: the class whose header can pass arguments to its parent, Animal(called, 4) (spec 11.1.1); kept on the class as ParentArgs
  Node ParseBases(Token at, Node? owner = null) {
    var bases = new Node("Bases", at);
    do {
      SkipNewlines();
      var baseStart = Peek;
      var baseType = ParseType(false);
      if (IsOp("(")) {
        if (owner == null) {
          throw Error("only the header of a class passes arguments, to its parent class (spec 11.1.1)");
        }
        owner.Add(new Node("ParentArgs", baseStart, baseType.Text).Add(ParseArgs()));
      }
      // Sequence with (Item is u32, Key is string)
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "with" && PeekAt(1).Is("(")) {
        var word = Next();
        Next();
        var with = new Node("With", word);
        do {
          SkipNewlines();
          var name = ExpectIdent();
          if (!IsKw("is")) {
            throw Error("expected 'is'");
          }
          Next();
          with.Add(new Node("Bind", name, name.Text).Add(ParseType()));
        } while (AcceptOp(","));
        ExpectOp(")");
        baseType.Add(with);
      }
      bases.Add(baseType);
    } while (AcceptOp(","));
    return bases;
  }

  // class Name(primary params) : Parent, Traits { members }
  Node ParseClass() {
    Next();
    var name = ExpectIdent();
    var node = new Node("Class", name, name.Text);
    if (IsOp("<")) {
      node.Add(ParseGenericParams());
    }
    // class JsonNode internal(...): the visibility of the primary constructor (spec 11.1), public when none is written
    Token? ctorVisibility = null;
    if (Peek.Kind == TokenKind.Keyword && Peek.Text is "public" or "internal" or "atrium" or "asparent" or "unrestricted" && PeekAt(1).Is("(")) {
      ctorVisibility = Next();
      if (ctorVisibility.Text is "asparent" or "unrestricted") {
        throw ErrorAt($"the primary constructor can be public, atrium or internal, not {ctorVisibility.Text}", ctorVisibility);
      }
    }
    if (IsOp("(")) {
      var ps = ParseParams();
      ps.Kind = "PrimaryCtor";
      node.Add(ps);
      if (ctorVisibility != null) {
        node.Add(new Node("PrimaryVisibility", ctorVisibility, ctorVisibility.Text));
      }
    }
    if (IsOp(":")) {
      node.Add(ParseBases(Next(), node));
    }
    // class Box<Item>(...) where Item : Named { }
    int afterHeader = pos;
    SkipNewlines();
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "where") {
      node.Add(ParseWhere());
    } else {
      pos = afterHeader;
    }
    node.Add(ParseBlock(name.Text));
    return node;
  }

  // { [visibility] R: { ... } [visibility] W: { ... } } after a field (spec 11.1.4): an Accessors node with a Getter and / or a Setter,
  // each with its block and, when written, a Mods child with its visibility
  void ParseAccessors(Node decl) {
    var open = ExpectOp("{");
    var accessors = new Node("Accessors", open);
    bool saved = noBrace;
    noBrace = false;
    SkipTerminators();
    while (!IsOp("}")) {
      Token? visibility = null;
      if (Peek.Kind == TokenKind.Keyword && Peek.Text is "public" or "internal" or "atrium") {
        visibility = Next();
      }
      if (Peek.Kind != TokenKind.Ident || Peek.Text is not ("R" or "W") || !PeekAt(1).Is(":")) {
        throw Error("an accessor block is R: { ... } or W: { ... }");
      }
      var which = Next();
      Next();
      string kind = which.Text == "R" ? "Getter" : "Setter";
      if (accessors.Children.Any(child => child.Kind == kind)) {
        throw ErrorAt($"{which.Text}: is written twice", which);
      }
      var accessor = new Node(kind, which);
      if (visibility != null) {
        accessor.Add(new Node("Mods", visibility, visibility.Text));
      }
      accessor.Add(ParseBlock());
      accessors.Add(accessor);
      SkipTerminators();
    }
    Next();
    noBrace = saved;
    decl.Add(accessors);
  }

  // name { type field [= value], ... }: a FieldGroup node with one Decl per field, named "group.field"
  Node ParseFieldGroup() {
    var name = ExpectIdent();
    var group = new Node("FieldGroup", name, name.Text);
    bool saved = noBrace;
    noBrace = false;
    SkipNewlines();
    ExpectOp("{");
    SkipNewlines();
    do {
      SkipNewlines();
      var type = ParseType();
      var field = ExpectIdent();
      var decl = new Node("Decl", field, name.Text + "." + field.Text).Add(type);
      if (BraceAhead(0)) {
        SkipNewlines();
        ParseAccessors(decl);
      }
      if (IsOp("=")) {
        decl.Add(new Node("Init", Next()).Add(ParseExpr()));
      }
      group.Add(decl);
      SkipNewlines();
    } while (AcceptOp(","));
    ExpectOp("}");
    noBrace = saved;
    EndStatement(false);
    if (group.Children.Count == 0) {
      throw ErrorAt("a field group needs at least one field", name);
    }
    return group;
  }

  // struct [<fixed|compact>] Name { type field [= value], ..., methods } (spec 11.1.5): a Struct node with an optional Layout child,
  // one Field per field (its type, an optional Size for arr<T>[N], an optional Init) and the Fun nodes of the methods
  Node ParseStruct() {
    Next();
    Node? layout = null;
    if (IsOp("<")) {
      Next();
      var tag = ExpectIdent();
      if (tag.Text is not ("fixed" or "compact" or "simd")) {
        throw ErrorAt("the layout of a struct is <fixed>, <compact> or <simd> (spec 11.1.5.6)", tag);
      }
      layout = new Node("Layout", tag, tag.Text);
      if (IsOp(",")) {
        Next();
        var extra = ExpectIdent();
        if (extra.Text != "tracked" || tag.Text == "simd") {
          if (tag.Text == "simd") {
            throw ErrorAt("<simd> is not combined with another tag (spec 11.1.5.6)", extra);
          }
          throw ErrorAt("after the layout of a struct only tracked can be written: struct<fixed, tracked> (spec 11.1.5.6)", extra);
        }
        layout.Add(new Node("Tracked", extra));   // its pointer fields are tracked and it cannot move (spec 12.1)
      }
      ExpectOp(">");
    }
    var name = ExpectIdent();
    var node = new Node("Struct", name, name.Text);
    if (layout != null) {
      node.Add(layout);
    }
    if (IsOp("<")) {
      // struct Pair<T> { T a, T b }, struct Ring<T, uns N> { arr<T>[N] items } (spec 11.1.5): not with a layout tag, whose layout is fixed for C
      if (layout != null) {
        throw Error("a struct with a layout tag (<fixed>, <compact>, <simd>) cannot be generic: its layout must be known without type arguments (spec 11.1.5)");
      }
      node.Add(ParseGenericParams());
      if (Peek.Kind == TokenKind.Ident && Peek.Text == "where") {
        node.Add(ParseWhere());
      }
    }
    if (IsOp("(")) {
      throw Error($"a struct has no constructors: it is created with {name.Text}(field: value) (spec 11.1.5.1)");
    }
    if (IsOp(":")) {
      throw Error("a struct has no inheritance and no traits (spec 11.1.5)");
    }
    bool saved = noBrace;
    noBrace = false;
    SkipNewlines();   // the brace on the next line, as for a class or a function
    var open = ExpectOp("{");
    bool needComma = false;   // a field was just read without its ','
    while (true) {
      SkipTerminators();
      if (IsOp("}")) {
        break;
      }
      if (AtEnd) {
        throw ErrorAt("unclosed '{'", open);
      }
      var mods = ParseModifiers();
      if (IsKw("fun") && !IsFunTypeDecl()) {   // fun(i32) onClick is a field of a function type (spec 13.3.2)
        node.Add(WithMods(ParseFun(), mods));
        needComma = false;
        continue;
      }
      if (mods.Count > 0) {
        throw ErrorAt(mods[0].Text is "public" or "internal" or "atrium" or "unrestricted" or "asparent"
          ? "the fields of a struct are always public: they take no visibility keyword (spec 11.1.5.1)"
          : $"'{mods[0].Text}' does not apply to the field of a struct (spec 11.1.5.1)", mods[0]);
      }
      if (needComma) {
        throw Error("the fields of a struct are separated by ',' (spec 11.1.5.1)");
      }
      var type = ParseType();
      Node? size = null;
      if (IsOp("[") && type.Kind == "Type" && type.Text == "arr" && type.Children.Count > 0) {
        var bracket = Next();
        size = new Node("Size", bracket).Add(ParseExpr());
        ExpectOp("]");
      }
      var fieldName = ExpectIdent();
      var field = new Node("Field", fieldName, fieldName.Text).Add(type);
      if (size != null) {
        field.Add(size);
      }
      if (IsOp("=")) {
        field.Add(new Node("Init", Next()).Add(ParseExpr()));
      }
      node.Add(field);
      if (AcceptOp(",")) {
        needComma = false;
        continue;
      }
      if (!IsNewline && !IsOp(";") && !IsOp("}")) {
        throw Error("the fields of a struct are separated by ',' (spec 11.1.5.1)");
      }
      needComma = true;
    }
    Next();
    noBrace = saved;
    return node;
  }

  // trait Name : SuperTrait { properties, methods, constructor }
  Node ParseTrait() {
    Next();
    var name = ExpectIdent();
    var node = new Node("Trait", name, name.Text);
    if (IsOp("<")) {
      node.Add(ParseGenericParams());
    }
    if (IsOp(":")) {
      var colon = Next();
      var bases = ParseBases(colon);
      if (bases.Children.Count > 1) {
        throw ErrorAt("a trait can extend only one trait", colon);
      }
      node.Add(bases);
    }
    node.Add(ParseBlock(name.Text));
    return node;
  }

  // Name(params) [: Name(args), Trait(args)] [{ body }]
  Node ParseConstructor() {
    var name = Next();
    var node = new Node("Constructor", name, name.Text).Add(ParseParams());
    if (IsOp(":")) {
      var colon = Next();
      var chain = new Node("Chain", colon);
      do {
        SkipNewlines();
        var start = Peek;
        string target = ParseQualifiedName();
        if (IsOp("<")) {
          throw Error($"a constructor chain names {target} without type arguments, : {target}(...): the header of the class gives them (spec 11.3.2)");
        }
        chain.Add(new Node("Call", start, target).Add(ParseArgs()));
      } while (AcceptOp(","));
      node.Add(chain);
    }
    int save = pos;
    SkipNewlines();
    if (IsOp("{")) {
      node.Add(ParseBlock());
    } else {
      pos = save;
    }
    return node;
  }

  // enum [ValueType] Name { A, B: value, ..., fun ... }
  // bitfield32 Name { Flag: position, ... } is an Enum node with a Bitfield child (text: bitfield32)
  Node ParseEnum() {
    var t = Next();
    Node? valueType = null;
    bool bitfield = t.Kind == TokenKind.Ident;
    bool nameOnly = bitfield || Peek.Kind == TokenKind.Ident && (PeekAt(1).Is("{") || PeekAt(1).Kind == TokenKind.Newline);
    if (!nameOnly) {
      valueType = ParseType(false);
    }
    var name = ExpectIdent();
    var node = new Node("Enum", name, name.Text);
    if (bitfield) {
      node.Add(new Node("Bitfield", t, t.Text));
    }
    if (valueType != null) {
      node.Add(new Node("ValueType", t).Add(valueType));
    }
    SkipNewlines();
    var open = ExpectOp("{");
    SkipSeparators();
    while (!IsOp("}")) {
      if (AtEnd) {
        throw ErrorAt("unclosed enum", open);
      }
      var mods = ParseModifiers();
      if (IsKw("fun")) {
        node.Add(WithMods(ParseFun(), mods));
      } else {
        var n = ExpectIdent();
        var entry = new Node("Entry", n, n.Text);
        if (AcceptOp(":")) {
          entry.Add(ParseExpr());
        }
        node.Add(entry);
      }
      SkipSeparators();
    }
    Next();
    return node;
  }

  // ---------------------------------------------------------------- expressions

  Node ParseExpr() {
    return ParseSwitchExpr();
  }

  // subject ? { 1: a, 2, 3: b, default: c }   |   cond ? { whenTrue, whenFalse }
  Node ParseSwitchExpr() {
    var subject = ParseCoalesce();
    if (!(IsOp("?") && PeekAt(1).Is("{"))) {
      return subject;
    }
    var q = Next();
    var open = Next();
    var sw = new Node("SwitchExpr", q).Add(subject);
    bool saved = noBrace;
    noBrace = false;
    var pending = new List<Node>();
    SkipNewlines();
    while (!IsOp("}")) {
      if (AtEnd) {
        throw ErrorAt("unclosed '{'", open);
      }
      var value = IsKw("default") ? new Node("Default", Next()) : ParseExpr();
      SkipNewlines();
      if (IsOp(":")) {
        var colon = Next();
        SkipNewlines();
        var labels = new Node("Values", colon);
        foreach (var p in pending) {
          labels.Add(p);
        }
        labels.Add(value);
        pending.Clear();
        sw.Add(new Node("Arm", colon).Add(labels).Add(ParseExpr()));
        SkipNewlines();
      } else {
        pending.Add(value);
      }
      if (!AcceptOp(",")) {
        SkipNewlines();
        if (!IsOp("}")) {
          throw Error("expected ',' or '}'");
        }
      }
      SkipNewlines();
    }
    Next();
    noBrace = saved;
    if (pending.Count > 0) {
      if (sw.Children.Count > 1) {
        throw ErrorAt("switch expression mixes labeled and unlabeled values", q);
      }
      if (pending.Count != 2) {
        throw ErrorAt("bool switch expression needs exactly 2 values: { whenTrue, whenFalse }", q);
      }
      sw.Kind = "BoolSwitchExpr";
      sw.Add(pending[0]).Add(pending[1]);
    }
    return sw;
  }

  Node ParseCoalesce() {
    var left = ParseRange();
    if (IsOp("??")) {
      var op = Next();
      SkipNewlines();
      return new Node("Binary", op, "??").Add(left).Add(ParseCoalesce());
    }
    return left;
  }

  // a..b  a..=b  a..  ..b  ..=b
  Node ParseRange() {
    if (IsOp("..") || IsOp("..=")) {
      var op = Next();
      return new Node("Range", op, op.Text).Add(new Node("Open", op)).Add(ParseBinary(0));
    }
    if (IsOp("...")) {
      throw Error("'...' is reserved");
    }
    var left = ParseBinary(0);
    if (IsOp("..") || IsOp("..=")) {
      var op = Next();
      var range = new Node("Range", op, op.Text).Add(left);
      if (StartsOperand(Peek)) {
        range.Add(ParseBinary(0));
      } else if (op.Text == "..=") {
        throw Error("an inclusive range needs an end");
      } else {
        range.Add(new Node("Open", op));
      }
      return range;
    }
    if (IsOp("...")) {
      throw Error("'...' is reserved");
    }
    return left;
  }

  Node ParseBinary(int level) {
    if (level == Levels.Length) {
      return ParseUnary();
    }
    var left = ParseBinary(level + 1);
    while (true) {
      if (level == ComparisonLevel && IsKw("is")) {
        if (switchSubject && noBrace && PeekAt(1).Is("?") && PeekAt(2).Is("{")) {
          return left;   // switch value is ? { }: the cases are read by ParseSwitch
        }
        left = ParseIs(left);
        continue;
      }
      string? op = MatchBinaryOp(Levels[level]);
      if (op == null) {
        return left;
      }
      var tok = Next();
      if (op == ">>") {
        Next();
      }
      SkipNewlines();
      left = new Node("Binary", tok, op).Add(left).Add(ParseBinary(level + 1));
    }
  }

  // x is null   |   x is ClassName   |   x is ClassName target
  Node ParseIs(Node subject) {
    var t = Next();
    if (IsKw("null")) {
      Next();
      return new Node("IsNull", t).Add(subject);
    }
    // f is atEnd.   (the final dot is mandatory; only the end of the statement may follow)
    if (IsKw("atEnd")) {
      Next();
      if (!IsOp(".")) {
        throw Error("the finalizer is written 'is atEnd.' with a final dot");
      }
      Next();
      if (!(IsNewline || IsOp(";") || IsOp("}") || AtEnd)) {
        throw Error("nothing can follow 'is atEnd.' on the same line");
      }
      return new Node("Finalize", t).Add(subject);
    }
    // x is done.   releases a usage or a weak reference (spec 12.7); written like the finalizer
    if (Peek.Kind == TokenKind.Ident && Peek.Text == "done" && PeekAt(1).Is(".")) {
      Next();
      Next();
      if (!(IsNewline || IsOp(";") || IsOp("}") || AtEnd)) {
        throw Error("nothing can follow 'is done.' on the same line");
      }
      return new Node("Done", t).Add(subject);
    }
    // value is ? { Numeric: (r64)value, string: r64.parse(value), default: 0.0 }   (the type switch of generics, spec 11.3.7)
    if (IsOp("?") && PeekAt(1).Is("{")) {
      return ParseTypeSwitch(subject);
    }
    var type = ParseType(false);
    var node = new Node("Is", t).Add(subject).Add(type);
    if (Peek.Kind == TokenKind.Ident && Peek.Line == t.Line) {
      node.Text = Next().Text;
    }
    return node;
  }

  // after 'is': ? { type, type: expression, default: expression }; several types can share one expression
  Node ParseTypeSwitch(Node subject) {
    Next();
    var open = Next();
    var sw = new Node("TypeSwitch", open).Add(subject);
    bool saved = noBrace;
    noBrace = false;
    var pending = new List<Node>();
    string? binding = null;
    SkipNewlines();
    while (!IsOp("}")) {
      if (AtEnd) {
        throw ErrorAt("unclosed '{'", open);
      }
      pending.Add(IsKw("default") ? new Node("Default", Next()) : ParseType(false));
      if (Peek.Kind == TokenKind.Ident && PeekAt(1).Is(":")) {
        binding = Next().Text;   // i32 x: ... binds the value as that type (spec 11.3.6.1, 11.3.7)
      }
      SkipNewlines();
      if (IsOp(":")) {
        var colon = Next();
        SkipNewlines();
        var labels = new Node("Values", colon);
        foreach (var label in pending) {
          labels.Add(label);
        }
        pending.Clear();
        sw.Add(new Node("Arm", colon, binding).Add(labels).Add(ParseExpr()));
        binding = null;
        SkipNewlines();
      } else if (!IsOp(",")) {
        throw Error("expected ':' after the type of a case");
      }
      if (!AcceptOp(",")) {
        SkipNewlines();
        if (!IsOp("}")) {
          throw Error("expected ',' or '}'");
        }
      }
      SkipNewlines();
    }
    Next();
    noBrace = saved;
    if (pending.Count > 0) {
      throw ErrorAt("the last type of the type switch has no expression", open);
    }
    if (sw.Children.Count < 2) {
      throw ErrorAt("a type switch needs at least one case", open);
    }
    return sw;
  }

  string? MatchBinaryOp(string[] ops) {
    if (Peek.Kind != TokenKind.Op) {
      return null;
    }
    if (noAngle && (IsOp(">") || IsOp(">="))) {
      return null; // closes the <...> list
    }
    string? gt = PeekCompoundGt();
    if (gt != null) {
      return gt == ">>" && ops.Contains(">>") ? ">>" : null;
    }
    return ops.Contains(Peek.Text) ? Peek.Text : null;
  }

  Node ParseUnary() {
    var t = Peek;
    if (t.Kind == TokenKind.Op) {
      switch (t.Text) {
        case "!":
          Next();
          return new Node("Not", t).Add(ParseUnary());
        case "-":
          Next();
          return new Node("Neg", t).Add(ParseUnary());
        case "+":
          Next();
          return new Node("Plus", t).Add(ParseUnary());
        case "++":
          Next();
          return new Node("PreInc", t).Add(ParseUnary());
        case "--":
          Next();
          return new Node("PreDec", t).Add(ParseUnary());
        case "&":
          Next();
          if (IsOp("*") && Peek.Line == t.Line && Peek.Col == t.Col + 1) {
            Next();
            return new Node("WritablePointerOf", t).Add(ParseUnary());   // &*x: a writable pointer (spec 12.1)
          }
          return new Node("WritableAddressOf", t).Add(ParseUnary());   // &x: a writable lend (spec 13.1)
        case "*":
          Next();
          return new Node("AddressOf", t).Add(ParseUnary());   // *x: a read-only pointer (spec 12.1)
        case "%":
          Next();
          return new Node("WeakOf", t).Add(ParseUnary());   // %first: a weak reference to a counted object (spec 12.7)
        case "->":
          Next();
          return new Node("Gift", t).Add(ParseUnary());
        case "~":
          Next();
          return new Node("BitNot", t).Add(ParseUnary());
        case "@":
          Next();
          var countedOf = new Node("CountedOf", t).Add(ParseUnary());   // @Dog(), @plain (spec 12.7)
          if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" && Peek.Line == t.Line) {
            countedOf.Add(new Node("Timeout", Next()).Add(ParseTimeoutOperand()));   // @Player() timeout 100: the default wait for its lock (spec 12.7)
          }
          return countedOf;
        case "_":
          if (PeekAt(1).Kind == TokenKind.Ident && PeekAt(1).Line == t.Line && PeekAt(1).Col == t.Col + 1) {
            throw ErrorAt($"a weak reference is made with %: %{PeekAt(1).Text} (spec 12.7)", t);
          }
          Next();
          return new Node("Discard", t);
        case "[":
          var transmute = TryParseTransmute();
          if (transmute != null) {
            return transmute;
          }
          break;
        case "(":
          CheckOldMarker();
          var cast = TryParseCast();
          if (cast != null) {
            return cast;
          }
          break;
      }
    }
    return ParsePostfix(ParsePrimary());
  }

  // [type]expr ; otherwise '[' starts a list literal
  Node? TryParseTransmute() {
    int save = pos;
    var open = Next();
    if (Peek.Kind == TokenKind.Ident || IsOp("*") || IsOp("&") && PeekAt(1).Is("*")) {
      speculating++;   // only tried: an error means "not this reading" (ParseAll)
      try {
        var type = ParseType(false);
        if (IsOp("]") && StartsCastOperand(PeekAt(1))) {
          Next();
          return new Node("Transmute", open).Add(type).Add(ParseUnary());
        }
      } catch (DfException) {
        // not a transmute
      } finally {
        speculating--;
      }
    }
    pos = save;
    return null;
  }

  // (type)expr
  Node? TryParseCast() {
    int save = pos;
    var open = Next();
    Node? type = null;
    bool isCast = false;
    // (*i16)p, (&*u8)p: a pointer cast (spec 12.1)
    bool pointerType = IsOp("*") || IsOp("&") && PeekAt(1).Is("*");
    if (Peek.Kind == TokenKind.Ident || pointerType) {
      bool builtin = !pointerType && BuiltinTypes.Contains(Peek.Text);
      speculating++;   // only tried: an error means "not this reading" (ParseAll)
      try {
        type = ParseType(false);
        if (IsOp(")")) {
          var after = PeekAt(1);
          isCast = builtin ? StartsOperand(after) : StartsCastOperand(after);
        }
      } catch (DfException) {
        isCast = false;
      } finally {
        speculating--;
      }
    }
    if (!isCast || type == null) {
      pos = save;
      return null;
    }
    Next();
    return new Node("Cast", open).Add(type).Add(ParseUnary());
  }

  Node ParsePostfix(Node e) {
    while (true) {
      var t = Peek;
      // method chain continued on the next line: "\n.where(...)"
      if (IsNewline && (PeekAt(1).Is(".") || PeekAt(1).Is("?."))) {
        Next();
        continue;
      }
      if (t.Kind != TokenKind.Op) {
        return e;
      }
      if (t.Text == "<" && !noAngle && e.Kind is "Name" or "Member") {
        var generic = TryParseGenericArgs(e);
        if (generic != null) {
          e = generic;
          continue;
        }
        return e;
      }
      switch (t.Text) {
        case "(":
          e = new Node("Call", t).Add(e).Add(e is { Kind: "Member", Text: "to" } && e.Children[0] is { Kind: "Name", Text: "pointer" } && TryParseFunRef() is Node funRef
            ? new Node("Args", t).Add(funRef) : ParseArgs());
          break;
        case ".":
        case "?.":
          Next();
          var m = ExpectMember();
          e = new Node(t.Text == "." ? "Member" : "SafeMember", m, m.Text).Add(e);
          break;
        case "[":
          Next();
          if (IsOp("]")) {
            // p[] = p[0]
            Next();
            e = new Node("Index", t).Add(e).Add(new Node("Empty", t));
            break;
          }
          bool saved = noBrace;
          noBrace = false;
          SkipNewlines();
          var idx = ParseExpr();
          SkipNewlines();
          ExpectOp("]");
          noBrace = saved;
          e = new Node("Index", t).Add(e).Add(idx);
          break;
        case "++":
          Next();
          e = new Node("PostInc", t).Add(e);
          break;
        case "--":
          Next();
          e = new Node("PostDec", t).Add(e);
          break;
        case "!":
          Next();
          e = new Node("Copy", t).Add(e);
          break;
        default:
          return e;
      }
    }
  }

  // name<type, ...>( : a generic call (lookahead); otherwise null and nothing is consumed
  Node? TryParseGenericArgs(Node target) {
    int save = pos;
    var open = Next();
    var generic = new Node("GenericRef", open).Add(target);
    speculating++;   // only tried: an error means "not this reading" (ParseAll)
    try {
      do {
        SkipNewlines();
        generic.Add(ParseTypeArg());
      } while (AcceptOp(","));
      // arr<i32>[100]: a collection created with a size
      bool sized = target.Kind == "Name" && target.Text is "arr" or "vec" or "hmap" or "hset" or "set" or "bset" && IsOp(">") && PeekAt(1).Is("[");
      if (sized) {
        Next();
        return generic;
      }
      // Stack<i32>.create(): a static member of a generic class (only plain types between the angle brackets)
      bool staticMember = IsOp(">") && PeekAt(1).Is(".") && target.Kind == "Name"
        && generic.Children.Skip(1).All(arg => arg.Kind is "Type" or "Nullable" or "TupleType");
      if (staticMember) {
        Next();
        return generic;
      }
      if (IsOp(">") && PeekAt(1).Is("(")) {
        Next();
        // a<b>(c) also reads as two comparisons when every argument could be a value (arr is a type too: c.transformTo<arr>()):
        // marked, so the compiler can say so if a is not a generic after all (no warning when it is)
        bool ambiguous = generic.Children.Skip(1).All(arg =>
          (arg.Kind == "Type" && arg.Children.Count == 0 && !BuiltinTypes.Contains(arg.Text!) && arg.Text != "arr") || arg.Kind == "Count");
        if (ambiguous) {
          generic.Text = "ambiguous";
        }
        return generic;
      }
    } catch (DfException) {
      // not a generic call
    } finally {
      speculating--;
    }
    pos = save;
    return null;
  }

  Node ParsePrimary() {
    var t = Peek;
    switch (t.Kind) {
      case TokenKind.Int:
        Next();
        return new Node("Int", t, t.Text);
      case TokenKind.Real:
        Next();
        return new Node("Real", t, t.Text);
      case TokenKind.String:
        Next();
        return new Node("String", t, t.Text);
      case TokenKind.InterpString:
        Next();
        return ParseInterpolated(t);
      case TokenKind.Char:
        Next();
        return new Node("Char", t, t.Text);
      case TokenKind.Ident:
        if (t.Text == "wait" && !inTimeout && PeekAt(1).Line == t.Line && (PeekAt(1).Kind is TokenKind.Ident or TokenKind.Int or TokenKind.Real or TokenKind.String
            || PeekAt(1).Kind == TokenKind.Keyword && PeekAt(1).Text is "this")) {
          // wait <target> [timeout <expr>] (spec 20.2): wait is a word here, not a keyword; wait(...) stays a call
          Next();
          var waited = new Node("Wait", t).Add(ParseUnary());
          if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" && Peek.Line == t.Line) {
            var word = Next();
            bool savedBrace = noBrace;
            noBrace = true;
            waited.Add(new Node("Timeout", word).Add(ParseTimeoutOperand()));
            noBrace = savedBrace;
            if (IsOp("{") && Peek.Line == word.Line) {
              // wait t timeout 500 { 0 } (spec 20.2.8): the block of the timeout
              waited.Add(new Node("TimeoutBlock", Peek).Add(ParseBlock()));
            }
          }
          return waited;
        }
        if (t.Text == "embed" && PeekAt(1).Kind == TokenKind.String && PeekAt(1).Line == t.Line) {
          // embed "<file>" (spec 16.3): the content of a file as an arr; embed is a word here, not a keyword
          Next();
          return new Node("Embed", t, Next().Text);
        }
        Next();
        return new Node("Name", t, t.Text);
      case TokenKind.Keyword:
        if (t.Text == "enforce") {
          // enforce <expression> clauses (spec 7.2.6): lowered to the statement form by the compiler
          Next();
          Node? sharedTimeout = null;
          if (Peek.Kind == TokenKind.Ident && Peek.Text == "timeout" && PeekAt(1).Kind is TokenKind.Int or TokenKind.Ident) {
            // enforce timeout 500 player.health(): one wait for every lock of the expression (spec 7.2.6)
            var word = Next();
            sharedTimeout = new Node("Timeout", word, "shared").Add(ParseTimeoutOperand());
          }
          var enforced = new Node("EnforceExpr", t).Add(ParseExpr());
          ParseEnforceClauses(enforced);
          if (sharedTimeout != null) {
            enforced.Add(sharedTimeout);
          }
          return enforced;
        }
        if (t.Text is "true" or "false") {
          Next();
          return new Node("Bool", t, t.Text);
        }
        if (t.Text == "null") {
          Next();
          return new Node("Null", t);
        }
        break;
      case TokenKind.Op:
        if (t.Text == "(") {
          return ParseParen();
        }
        if (t.Text == "[") {
          return ParseListLiteral();
        }
        if (t.Text == "{" && !noBrace) {
          return ParseMapLiteral();
        }
        if (t.Text == "...") {
          throw Error("'...' is reserved");
        }
        break;
    }
    throw Error("expected expression");
  }

  int FindMatchingParen(int start) {
    int depth = 0;
    for (int i = start; i < toks.Count; i++) {
      var t = toks[i];
      if (t.Kind == TokenKind.Eof) {
        return -1;
      }
      if (t.Kind != TokenKind.Op) {
        continue;
      }
      if (t.Text == "(") {
        depth++;
      } else if (t.Text == ")") {
        depth--;
        if (depth == 0) {
          return i;
        }
      }
    }
    return -1;
  }

  // fun(i32) f = ...: a variable of a function type (spec 13.3.2). A function with a tuple result, fun (i32, string) pair(), has its name and
  // its parameters after the closing parenthesis
  bool IsFunTypeDecl() {
    if (!PeekAt(1).Is("(")) {
      return false;
    }
    int close = FindMatchingParen(pos + 1);
    if (close < 0) {
      return false;
    }
    int at = toks[close + 1].Is("?") ? close + 2 : close + 1;   // fun (Dog, i32)? find(): a nullable tuple result
    var name = toks[at];
    var after = toks[at + 1];
    return !(name.Kind == TokenKind.Ident && (after.Is("(") || after.Is("<")));
  }

  Token NextNonNewline(int index) {
    while (toks[index].Kind == TokenKind.Newline) {
      index++;
    }
    return toks[index];
  }

  // (expr)  |  (a, b, ...) tuple  |  (params; captures) { body } lambda
  Node ParseParen() {
    if (!noBrace) {
      int close = FindMatchingParen(pos);
      if (close >= 0) {
        int after = close + 1;
        while (toks[after].Kind == TokenKind.Newline) {
          after++;
        }
        if (toks[after].Is("{")) {
          return ParseLambda();
        }
      }
    }
    var open = Next();
    bool saved = noBrace;
    noBrace = false;
    SkipNewlines();
    if (IsOp(")")) {
      Next();
      noBrace = saved;
      return new Node("EmptyNew", open);   // () builds an object of the type known from the context (spec 11.1.1)
    }
    var first = ParseExpr();
    SkipNewlines();
    if (!IsOp(",")) {
      ExpectOp(")");
      noBrace = saved;
      return new Node("Paren", open).Add(first);
    }
    var tuple = new Node("Tuple", open).Add(first);
    while (AcceptOp(",")) {
      SkipNewlines();
      tuple.Add(ParseExpr());
      SkipNewlines();
    }
    ExpectOp(")");
    noBrace = saved;
    return tuple;
  }

  // (a, b) { a < b }   |   (string name) { ... }   |   (x; limit!, ->owned, _weak) { ... }
  Node ParseLambda() {
    var open = ExpectOp("(");
    var ps = new Node("Params", open);
    var caps = new Node("Captures", open);
    SkipNewlines();
    if (!IsOp(")") && !IsOp(";")) {
      do {
        SkipNewlines();
        ps.Add(ParseLambdaParam());
        SkipNewlines();
      } while (AcceptOp(","));
    }
    if (AcceptOp(";")) {
      do {
        SkipNewlines();
        caps.Add(ParseCapture());
        SkipNewlines();
      } while (AcceptOp(","));
    }
    ExpectOp(")");
    var node = new Node("Lambda", open).Add(ps);
    if (caps.Children.Count > 0) {
      node.Add(caps);
    }
    return node.Add(ParseBlock());
  }

  Node ParseLambdaParam() {
    var after = PeekAt(1);
    bool untyped = Peek.Kind == TokenKind.Ident
      && (after.Is(",") || after.Is(")") || after.Is(";") || after.Kind == TokenKind.Newline);
    if (untyped) {
      var n = Next();
      return new Node("Param", n, n.Text);
    }
    string marker = ParseParamMarker(true);   // (&Dog d), (->Dog d), (@Dog d) ... as for functions (spec 13.3, 13.1)
    var type = ParseType();
    var name = ExpectIdent();
    return MarkedParam(marker, name, type);
  }

  // &limit (writable borrow) | limit! (copy) | ->limit (move) | @limit, &@limit (counted) | %limit, &%limit (weak) (spec 13.3.1); a plain
  // name is read as Capture, which the compiler rejects (an unlisted variable is the read-only borrow)
  Node ParseCapture() {
    if (IsOp("&") && (PeekAt(1).Is("@") || PeekAt(1).Is("%"))) {
      Next();
      bool weak = Next().Is("%");
      var n = ExpectIdent();
      return new Node(weak ? "WeakCapture" : "CountedCapture", n, n.Text).Add(new Node("ReadWrite", n));
    }
    if (AcceptOp("&")) {
      var n = ExpectIdent();
      return new Node("WritableCapture", n, n.Text);
    }
    if (AcceptOp("@")) {
      var n = ExpectIdent();
      return new Node("CountedCapture", n, n.Text);
    }
    if (AcceptOp("->")) {
      var n = ExpectIdent();
      return new Node("MoveCapture", n, n.Text);
    }
    if (AcceptOp("%")) {
      var n = ExpectIdent();
      return new Node("WeakCapture", n, n.Text);
    }
    var name = ExpectIdent();
    if (AcceptOp("!")) {
      return new Node("CopyCapture", name, name.Text);
    }
    return new Node("Capture", name, name.Text);
  }

  // (a, b, name: c)
  // pointer.to(onKey(i32, *char)) (spec 22): a function named with the types of its parameters, a callback for C; null (nothing consumed)
  // when the argument is not one. A pointer to the result of a call is never valid, so a name followed by types is always a function
  Node? TryParseFunRef() {
    int save = pos;
    speculating++;   // only tried: an error means "not this reading" (ParseAll)
    try {
      var open = ExpectOp("(");
      SkipNewlines();
      if (Peek.Kind != TokenKind.Ident) {
        pos = save;
        return null;
      }
      var start = Peek;
      string name = ParseQualifiedName();
      if (!IsOp("(")) {
        pos = save;
        return null;
      }
      var types = ParseTypeList();
      SkipNewlines();
      if (!IsOp(")")) {
        pos = save;
        return null;
      }
      Next();
      return new Node("FunRef", start, name).Add(types);
    } catch (DfException) {
      pos = save;
      return null;
    } finally {
      speculating--;
    }
  }

  Node ParseArgs() {
    var open = ExpectOp("(");
    var args = new Node("Args", open);
    bool saved = noBrace;
    noBrace = false;
    SkipNewlines();
    if (!IsOp(")")) {
      do {
        SkipNewlines();
        if (Peek.Kind == TokenKind.Ident && PeekAt(1).Is(":")) {
          var n = Next();
          Next();
          SkipNewlines();
          args.Add(new Node("Named", n, n.Text).Add(ParseExpr()));
        } else if (DflibMode && IsOp("=") && PeekAt(1).Kind == TokenKind.Ident) {
          var eq = Next();
          var target = ExpectIdent();
          args.Add(new Node("OutArg", eq, target.Text));   // =res: the native fills the named result res (spec 22)
        } else {
          args.Add(ParseExpr());
        }
        SkipNewlines();
      } while (AcceptOp(","));
    }
    ExpectOp(")");
    noBrace = saved;
    return args;
  }

  // [a, b, c], or a map literal [k: v, ...] (spec 6.3): a ':' after the first item makes it a MapLit of Entry (key, value) nodes; keys are expressions
  Node ParseListLiteral() {
    var open = Next();
    var list = new Node("List", open);
    bool saved = noBrace;
    noBrace = false;
    SkipNewlines();
    bool? isMap = null;
    while (!IsOp("]")) {
      if (AtEnd) {
        throw ErrorAt("unclosed '['", open);
      }
      var start = Peek;
      var item = ParseExpr();
      SkipNewlines();
      bool entry = IsOp(":");
      if (isMap != null && isMap != entry) {
        throw ErrorAt("a literal holds items or key: value entries, not both", start);
      }
      isMap = entry;
      if (entry) {
        Next();
        SkipNewlines();
        item = new Node("Entry", start).Add(item).Add(ParseExpr());
        SkipNewlines();
      }
      list.Add(item);
      if (!AcceptOp(",")) {
        break;
      }
      SkipNewlines();
    }
    ExpectOp("]");
    noBrace = saved;
    if (isMap == true) {
      var map = new Node("MapLit", open);
      map.Children.AddRange(list.Children);
      return map;
    }
    return list;
  }

  // { one: 1, 2: "two", "three": x, true: y }  keys are literals, bare names are strings
  Node ParseMapLiteral() {
    var open = Next();
    var map = new Node("Map", open);
    SkipNewlines();
    while (!IsOp("}")) {
      if (AtEnd) {
        throw ErrorAt("unclosed '{'", open);
      }
      var key = ParseMapKey();
      ExpectOp(":");
      SkipNewlines();
      map.Add(new Node("Entry", key.Item1).Add(key.Item2).Add(ParseExpr()));
      SkipNewlines();
      if (!AcceptOp(",")) {
        break;
      }
      SkipNewlines();
    }
    ExpectOp("}");
    return map;
  }

  (Token, Node) ParseMapKey() {
    var t = Peek;
    switch (t.Kind) {
      case TokenKind.Ident:
        Next();
        return (t, new Node("Key", t, "\"" + t.Text + "\""));
      case TokenKind.Int:
      case TokenKind.String:
      case TokenKind.Char:
        Next();
        return (t, new Node("Key", t, t.Text));
      case TokenKind.Keyword when t.Text is "true" or "false":
        Next();
        return (t, new Node("Key", t, t.Text));
      case TokenKind.Op when t.Text == "-" && PeekAt(1).Kind == TokenKind.Int:
        Next();
        var n = Next();
        return (t, new Node("Key", t, "-" + n.Text));
    }
    if (t.Kind == TokenKind.Real) {
      throw Error("real numbers cannot be map keys");
    }
    throw Error("map keys must be literals");
  }

  // ---------------------------------------------------------------- interpolation

  // $"text {expr} text {expr:spec}"
  Node ParseInterpolated(Token t) {
    string s = t.Text.Substring(2, t.Text.Length - 3);
    var node = new Node("Interp", t);
    var text = new System.Text.StringBuilder();
    int i = 0;
    while (i < s.Length) {
      char c = s[i];
      if (c == '\\') {
        int end = i + 2;
        if (end <= s.Length && (s[i + 1] == 'u' || s[i + 1] == '#')) {
          end = s.IndexOf('}', i) + 1;
        }
        text.Append(s, i, end - i);
        i = end;
        continue;
      }
      if (c != '{') {
        text.Append(c);
        i++;
        continue;
      }
      if (text.Length > 0) {
        node.Add(new Node("Text", t, "\"" + text + "\""));
        text.Clear();
      }
      int exprEnd = ScanHole(s, i + 1, true);
      string exprSrc = s.Substring(i + 1, exprEnd - i - 1);
      var hole = new Node("Hole", t).Add(ParseHoleExpr(exprSrc, t));
      i = exprEnd;
      if (s[i] == ':') {
        int specEnd = ScanHole(s, i + 1, false);
        hole.Add(new Node("Spec", t, s.Substring(i + 1, specEnd - i - 1)));
        i = specEnd;
      }
      node.Add(hole);
      i++; // '}'
    }
    if (text.Length > 0) {
      node.Add(new Node("Text", t, "\"" + text + "\""));
    }
    return node;
  }

  // Returns the index of the ':' (when allowed) or '}' that ends a hole section.
  static int ScanHole(string s, int i, bool stopAtColon) {
    int depth = 0;
    while (i < s.Length) {
      char c = s[i];
      if (c == '"' || c == '\'') {
        i++;
        while (i < s.Length && s[i] != c) {
          if (s[i] == '\\') {
            i++;
          }
          i++;
        }
        i++;
        continue;
      }
      if (c == '(' || c == '[' || c == '{') {
        depth++;
      } else if (c == ')' || c == ']') {
        depth--;
      } else if (c == '}') {
        if (depth == 0) {
          return i;
        }
        depth--;
      } else if (c == ':' && depth == 0 && stopAtColon) {
        return i;
      }
      i++;
    }
    return s.Length - 1;
  }

  static Node ParseHoleExpr(string src, Token at) {
    if (src.Trim().Length == 0) {
      throw ErrorAt("empty interpolation hole", at);
    }
    try {
      var tokens = new Lexer(src, at.Line).Tokenize();
      var p = new Parser(tokens);
      var e = p.ParseExpr();
      p.SkipNewlines();
      if (!p.AtEnd) {
        throw p.Error("unexpected text in interpolation hole");
      }
      return e;
    } catch (DfException ex) {
      throw new DfException($"in interpolation '{{{src}}}': {ex.Message}", at.Line, at.Col);
    }
  }
}
