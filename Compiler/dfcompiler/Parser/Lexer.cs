namespace dfparser;

public enum TokenKind {
  Ident,
  Keyword,
  Int,
  Real,
  String,
  InterpString,
  Char,
  Label,
  Op,
  Newline,
  Eof
}

public sealed class Token {
  public Token(TokenKind kind, string text, int line, int col) {
    Kind = kind;
    Text = text;
    Line = line;
    Col = col;
  }

  public TokenKind Kind { get; }
  public string Text { get; }
  public int Line { get; }
  public int Col { get; }

  public bool Is(string text) {
    return (Kind == TokenKind.Op || Kind == TokenKind.Keyword) && Text == text;
  }

  public override string ToString() {
    string shown = Kind switch {
      TokenKind.Newline => "\\n",
      TokenKind.Eof => "<eof>",
      _ => Text
    };
    return $"{Line,4}:{Col,-4} {Kind,-12} {shown}";
  }
}

public sealed class DfException : Exception {
  public DfException(string message, int line, int col) : base(message) {
    Line = line;
    Col = col;
  }

  public int Line { get; }
  public int Col { get; }
  // the parser recovers from its errors: the first one is thrown, the next ones (up to Parser.MaxErrors in all) come with it, and More says
  // that there were more than that
  public List<DfException> Others { get; } = new();
  public bool More { get; set; }
}

public sealed class Lexer {
  static readonly HashSet<string> Keywords = new() {
    "fun", "class", "trait", "enum", "alias", "as", "namespace", "import",
    "public", "internal", "atrium", "const", "static", "asparent", "unrestricted",
    "if", "then", "else", "while", "for", "in", "step", "switch", "default",
    "jump", "break", "continue", "return", "throw", "catch", "atEnd", "enforce",
    "is", "true", "false", "null"
  };

  // Longest first. ">>" and ">>=" are not tokens: the parser joins adjacent '>'
  // so that generics like list<list<i32>> close correctly.
  static readonly string[] Ops = {
    "..=", "...", "??=", "<<=",
    "->", "_=", "==", "!=", "<=", ">=", "&&", "||", "^^", "++", "--",
    "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<", "?.", "??", "..",
    "+", "-", "*", "/", "%", "&", "|", "^", "!", "~", "@", "_", "=", "<", ">",
    "(", ")", "{", "}", "[", "]", ",", ";", ":", ".", "?"
  };

  readonly string src;
  readonly List<Token> tokens = new();
  int pos;
  int line = 1;
  int col = 1;

  // firstLine: for code inside an interpolated string, the line of the string
  public Lexer(string source, int firstLine = 1) {
    src = source;
    line = firstLine;
  }

  // "(line): warning L3: message"
  public List<string> Warnings { get; } = new();

  char Cur => pos < src.Length ? src[pos] : '\0';

  char At(int n) {
    return pos + n < src.Length ? src[pos + n] : '\0';
  }

  void Advance() {
    if (Cur == '\n') {
      line++;
      col = 1;
    } else {
      col++;
    }
    pos++;
  }

  static DfException Error(string msg, int l, int c) {
    return new DfException(msg, l, c);
  }

  public List<Token> Tokenize() {
    while (pos < src.Length) {
      char c = Cur;
      if (c == '\n') {
        AddNewline();
        Advance();
        continue;
      }
      if (char.IsWhiteSpace(c)) {
        Advance();
        continue;
      }
      if (c == '/' && At(1) == '/') {
        while (pos < src.Length && Cur != '\n') {
          Advance();
        }
        continue;
      }
      if (c == '/' && At(1) == '*') {
        SkipBlockComment();
        continue;
      }

      int l = line;
      int cl = col;
      int start = pos;

      if (char.IsLetter(c)) {
        while (char.IsLetterOrDigit(Cur) || Cur == '_') {
          Advance();
        }
        string word = src[start..pos];
        Add(Keywords.Contains(word) ? TokenKind.Keyword : TokenKind.Ident, word, l, cl);
        continue;
      }
      if (char.IsDigit(c)) {
        LexNumber(l, cl);
        continue;
      }
      // ".9" is the real 0.9 where no operand ends before the dot; after one, "t.0" is a tuple item (spec 1.3, 3.2)
      if (c == '.' && char.IsDigit(At(1)) && !EndsOperand()) {
        LexNumber(l, cl, leadingDot: true);
        continue;
      }
      if (c == '$' && At(1) == '"') {
        LexInterpolated(l, cl);
        continue;
      }
      if (c == '"') {
        LexQuoted('"', TokenKind.String, l, cl);
        continue;
      }
      if (c == '\'') {
        LexQuoted('\'', TokenKind.Char, l, cl);
        continue;
      }
      if (c == '`') {
        LexRaw(l, cl);
        continue;
      }
      if (c == '#') {
        LexLabel(l, cl);
        continue;
      }
      LexOp(l, cl);
    }
    AddNewline();
    tokens.Add(new Token(TokenKind.Eof, "", line, col));
    return tokens;
  }

  void Add(TokenKind kind, string text, int l, int c) {
    tokens.Add(new Token(kind, text, l, c));
  }

  // JavaScript-style: a line break ends a statement only after a token that can end one.
  void AddNewline() {
    if (tokens.Count == 0) {
      return;
    }
    var last = tokens[^1];
    // "f is atEnd." and "x is done." end the statement with their dot
    bool finalizer = last.Is(".") && tokens.Count > 2
      && (tokens[^2].Kind == TokenKind.Keyword && tokens[^2].Text == "atEnd"
          || tokens[^2].Kind == TokenKind.Ident && tokens[^2].Text == "done" && tokens[^3].Kind == TokenKind.Keyword && tokens[^3].Text == "is");
    if (last.Kind != TokenKind.Newline && (EndsStatement(last) || finalizer)) {
      tokens.Add(new Token(TokenKind.Newline, "\n", line, col));
    }
  }

  static bool EndsStatement(Token t) {
    return t.Kind switch {
      TokenKind.Ident or TokenKind.Int or TokenKind.Real or TokenKind.String
        or TokenKind.InterpString or TokenKind.Char or TokenKind.Label => true,
      TokenKind.Keyword => t.Text is "return" or "break" or "continue" or "default"
        or "true" or "false" or "null",
      TokenKind.Op => t.Text is ")" or "]" or "}" or "++" or "--" or "!",
      _ => false
    };
  }

  void SkipBlockComment() {
    int l = line;
    int c = col;
    Advance();
    Advance();
    bool sawNewline = false;
    while (!(Cur == '*' && At(1) == '/')) {
      if (pos >= src.Length) {
        throw Error("unterminated comment", l, c);
      }
      if (Cur == '\n') {
        sawNewline = true;
      }
      Advance();
    }
    Advance();
    Advance();
    if (sawNewline) {
      AddNewline();
    }
  }

  // ---------------------------------------------------------------- numbers

  static bool IsBinDigit(char c) => c == '0' || c == '1';

  // digits with '_' separators: '_' must sit between two digits
  void ReadDigits(Func<char, bool> isDigit) {
    while (true) {
      if (isDigit(Cur)) {
        Advance();
      } else if (Cur == '_' && isDigit(At(1)) && pos > 0 && isDigit(src[pos - 1])) {
        Advance();
      } else {
        return;
      }
    }
  }

  // the token before a '.' ends an operand: the '.' is a member, never the start of a real
  bool EndsOperand() {
    if (tokens.Count == 0) {
      return false;
    }
    Token last = tokens[^1];
    return last.Kind switch {
      TokenKind.Ident or TokenKind.Int or TokenKind.Real or TokenKind.String or TokenKind.InterpString or TokenKind.Char => true,
      TokenKind.Keyword => last.Text is "this" or "base" or "null" or "true" or "false",
      TokenKind.Op => last.Text is ")" or "]" or "}",
      _ => false
    };
  }

  void LexNumber(int l, int c, bool leadingDot = false) {
    int start = pos;
    var kind = TokenKind.Int;

    if (leadingDot) {
      kind = TokenKind.Real;
      Advance();
      ReadDigits(char.IsDigit);
      LexRealRest(start, kind, l, c, "0");
      return;
    }

    if (Cur == '0' && (At(1) == 'x' || At(1) == 'X')) {
      Advance();
      Advance();
      if (!char.IsAsciiHexDigit(Cur)) {
        throw Error("invalid hex number", l, c);
      }
      ReadDigits(char.IsAsciiHexDigit);
      ReadSuffix("u", l, c);
      Add(kind, src[start..pos], l, c);
      return;
    }

    // "0b101" is binary; "0b" alone is zero with the byte suffix
    if (Cur == '0' && (At(1) == 'b' || At(1) == 'B') && IsBinDigit(At(2))) {
      Advance();
      Advance();
      ReadDigits(IsBinDigit);
      ReadSuffix("u", l, c);
      Add(kind, src[start..pos], l, c);
      return;
    }

    ReadDigits(char.IsDigit);
    // t.0.1: after a member '.' the number is a tuple item, never a real; the next '.' is another member (spec 3.2)
    if (tokens.Count > 0 && tokens[^1] is { Kind: TokenKind.Op, Text: "." }) {
      Add(kind, src[start..pos], l, c);
      return;
    }
    // "0..10" is a range, "1.5" is a real
    if (Cur == '.' && char.IsDigit(At(1))) {
      kind = TokenKind.Real;
      Advance();
      ReadDigits(char.IsDigit);
    }
    LexRealRest(start, kind, l, c, "");
  }

  // after the digits (and the decimals): the check of "0.", the exponent, the suffix; prefix "0" writes ".9" as 0.9
  void LexRealRest(int start, TokenKind kind, int l, int c, string prefix) {
    // "0." is not a real: a real needs a digit after the dot (spec 1.3); "5.toStr()" and "0..10" go on
    if (Cur == '.' && At(1) != '.' && !char.IsLetter(At(1)) && At(1) != '_') {
      throw Error($"a real needs a digit after the dot: {src[start..pos]}.0 (spec 1.3)", l, c);
    }
    bool exp = Cur == 'e' || Cur == 'E';
    bool expDigits = char.IsDigit(At(1)) || ((At(1) == '+' || At(1) == '-') && char.IsDigit(At(2)));
    if (exp && expDigits) {
      kind = TokenKind.Real;
      Advance();
      if (Cur == '+' || Cur == '-') {
        Advance();
      }
      ReadDigits(char.IsDigit);
    }

    if (kind == TokenKind.Real) {
      ReadSuffix("f", l, c);
    } else {
      // f on an integer literal makes it a real: 2f
      if ((Cur == 'f' || Cur == 'F') && !char.IsLetterOrDigit(At(1))) {
        Advance();
        kind = TokenKind.Real;
      } else {
        ReadSuffix("ulbs", l, c);
      }
    }
    Add(kind, prefix + src[start..pos], l, c);
  }

  // Suffix letters (case-insensitive), each at most once, at most two.
  void ReadSuffix(string allowed, int l, int c) {
    var seen = new HashSet<char>();
    while (char.IsLetter(Cur)) {
      char s = char.ToLowerInvariant(Cur);
      if (!allowed.Contains(s) || seen.Contains(s) || seen.Count == 2) {
        if (char.IsLetterOrDigit(At(1)) || At(1) == '_') {
          throw Error("a name must start with a letter, not a digit (spec 1.1)", l, c);   // 9lives
        }
        throw Error($"invalid number suffix '{Cur}'", line, col);
      }
      seen.Add(s);
      Advance();
    }
    if (Cur == '_' || char.IsDigit(Cur)) {
      throw Error("invalid character in number", line, col);
    }
    // l (64), s (16) and b (8) are sizes: at most one of them
    int sizes = (seen.Contains('l') ? 1 : 0) + (seen.Contains('s') ? 1 : 0) + (seen.Contains('b') ? 1 : 0);
    if (sizes > 1) {
      throw Error("conflicting number suffixes", l, c);
    }
  }

  // ---------------------------------------------------------------- strings

  // Validates one escape starting at '\'.
  void ReadEscape(int l, int c, bool interpolated) {
    Advance(); // backslash
    char e = Cur;
    switch (e) {
      case 'n':
      case 'r':
      case 't':
      case '\\':
      case '\'':
      case '"':
      case '0':
        Advance();
        return;
      case '{':
      case '}':
        if (!interpolated) {
          throw Error($"'\\{e}' is only valid in interpolated strings", line, col);
        }
        Advance();
        return;
      case 'u':
        Advance();
        ReadCodePoint(16, l, c);
        return;
      case '#':
        Advance();
        ReadCodePoint(10, l, c);
        return;
      default:
        throw Error($"unknown escape '\\{e}'", line, col);
    }
  }

  void ReadCodePoint(int radix, int l, int c) {
    if (Cur != '{') {
      throw Error(radix == 16 ? "code point escape is \\u{hex}" : "code point escape is \\#{decimal}", line, col);
    }
    Advance();
    int start = pos;
    while (radix == 16 ? char.IsAsciiHexDigit(Cur) : char.IsDigit(Cur)) {
      Advance();
    }
    string digits = src[start..pos];
    if (Cur != '}' || digits.Length == 0) {
      throw Error("malformed code point escape", line, col);
    }
    Advance();
    long value;
    try {
      value = Convert.ToInt64(digits, radix);
    } catch (Exception) {
      throw Error("code point out of range", l, c);
    }
    if (value > 0x10FFFF || (value >= 0xD800 && value <= 0xDFFF)) {
      throw Error("invalid Unicode code point", l, c);
    }
  }

  void LexQuoted(char quote, TokenKind kind, int l, int c) {
    int start = pos;
    Advance();
    int chars = 0;
    while (Cur != quote) {
      if (pos >= src.Length || Cur == '\n') {
        throw Error(kind == TokenKind.String ? "unterminated string" : "unterminated char", l, c);
      }
      if (Cur == '\\') {
        ReadEscape(l, c, false);
      } else {
        Advance();
      }
      chars++;
    }
    Advance();
    if (kind == TokenKind.Char && chars != 1) {
      throw Error(chars == 0 ? "empty char literal" : "char literal holds one character", l, c);
    }
    Add(kind, src[start..pos], l, c);
  }

  // `text`: a raw string (spec 1.4): nothing inside is an escape, `` is one backtick, a line break is \n (a \r of the source is dropped). It becomes the
  // token of the ordinary string with the same text ("..." with \\, \" and the control characters escaped), so the rest reads it as usual
  void LexRaw(int l, int c) {
    Advance(); // `
    var text = new System.Text.StringBuilder("\"");
    while (true) {
      if (pos >= src.Length) {
        throw Error("unterminated raw string", l, c);
      }
      char current = Cur;
      if (current == '`') {
        if (At(1) != '`') {
          Advance();
          break;
        }
        Advance();   // `` is one backtick
      }
      if (current == '\r') {
        Advance();   // a line break is \n, whatever the line ends of the file (spec 1.4)
        continue;
      }
      text.Append(current switch {
        '\\' => "\\\\",
        '"' => "\\\"",
        '\n' => "\\n",
        '\r' => "\\r",
        '\t' => "\\t",
        < ' ' => $"\\u{{{(int)current:X}}}",
        _ => current.ToString()
      });
      Advance();
    }
    text.Append('"');
    Add(TokenKind.String, text.ToString(), l, c);
  }

  // $"text {expr:spec} text": braces nest, and quotes inside braces are nested strings
  void LexInterpolated(int l, int c) {
    int start = pos;
    Advance(); // $
    Advance(); // "
    int depth = 0;
    while (true) {
      if (pos >= src.Length || Cur == '\n') {
        throw Error("unterminated interpolated string", l, c);
      }
      char ch = Cur;
      if (ch == '\\') {
        ReadEscape(l, c, true);
        continue;
      }
      if (depth == 0 && ch == '"') {
        Advance();
        break;
      }
      if (depth > 0 && (ch == '"' || ch == '\'')) {
        SkipNested(ch, l, c);
        continue;
      }
      if (ch == '{') {
        depth++;
      } else if (ch == '}') {
        if (depth == 0) {
          throw Error("unmatched '}' in interpolated string (use \\})", line, col);
        }
        depth--;
      }
      Advance();
    }
    if (depth != 0) {
      throw Error("unclosed '{' in interpolated string", l, c);
    }
    Add(TokenKind.InterpString, src[start..pos], l, c);
  }

  void SkipNested(char quote, int l, int c) {
    Advance();
    while (Cur != quote) {
      if (pos >= src.Length || Cur == '\n') {
        throw Error("unterminated string inside interpolation", l, c);
      }
      if (Cur == '\\') {
        Advance();
      }
      Advance();
    }
    Advance();
  }

  // ---------------------------------------------------------------- directives, labels and operators

  static bool IsLabelChar(char ch) {
    return char.IsLetterOrDigit(ch) || ch is '_' or '-' or '+' or '!' or '?' or '$' or '%';
  }

  // #name#: letters, digits, _ - + ! ? $ %, at least one letter
  void LexLabel(int l, int c) {
    Advance();
    int start = pos;
    bool hasLetter = false;
    while (pos < src.Length && IsLabelChar(Cur)) {
      hasLetter |= char.IsLetter(Cur);
      Advance();
    }
    string name = src[start..pos];
    if (Cur != '#' || name.Length == 0) {
      throw Error("labels are written #name# (letters, digits, _ - + ! ? $ %)", l, c);
    }
    if (!hasLetter) {
      throw Error("a label needs at least one letter", l, c);
    }
    Advance();
    Add(TokenKind.Label, name, l, c);
  }

  void LexOp(int l, int c) {
    foreach (var op in Ops) {
      if (string.CompareOrdinal(src, pos, op, 0, op.Length) == 0) {
        for (int i = 0; i < op.Length; i++) {
          Advance();
        }
        Add(TokenKind.Op, op, l, c);
        return;
      }
    }
    throw Error($"unexpected character '{Cur}'", l, c);
  }
}
