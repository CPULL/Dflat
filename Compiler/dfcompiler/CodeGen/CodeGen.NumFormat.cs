using System.Text;
using dfparser;

namespace dfcompiler;

// Number formatting and parsing (spec 8.1, 8.2, 9) for the integers and the reals: x.toStr(format), {x:format} and T.parse.
// The work is done by the C runtime (RuntimeNumber.cs); this side checks the formats written in the code, which must be
// valid at compile time (spec 8), and chooses the C function for the type.
public sealed partial class CodeGen {
  static string[] NumNeed => new[] { "numfmt" };

  static bool IsNumberType(string type) => IsInt(type) || RealTypes.Contains(type);

  // x.toStr(format) and {x:format} on a number or a nullable number; null when the value is of another type
  Expr? NumberFormat(Expr value, string? literalSpec, string specCode, Node at) {
    string type = BaseOf(value.Type);
    if (!IsNumberType(type)) {
      return null;
    }
    if (literalSpec != null) {
      string? problem = NumberFormatProblem(literalSpec);
      if (problem != null) {
        throw Error($"invalid number format \"{literalSpec}\": {problem}", at);
      }
    }
    NeedChunk("numfmt");
    return new Expr(WithTemp(new Expr(specCode, "string"), spec => {
      string Format(Expr number) {
        string t = number.Type;
        if (RealTypes.Contains(t)) {
          return $"df_fmt_r64((double)({number.Code}), {(t == "r32" ? "true" : "false")}, {spec})";
        }
        return SignedTypes.Contains(t)
          ? $"df_fmt_i64((int64_t)({number.Code}), {Bits(t)}, {spec})"
          : $"df_fmt_u64((uint64_t)({number.Code}), {Bits(t)}, {spec})";
      }
      if (!IsNullable(value.Type)) {
        return Format(value);
      }
      return WithTemp(value, temp => $"({temp}.has ? {Format(new Expr(temp + ".val", type))} : df_fmt_null({spec}))");
    }), "string", true);   // every df_fmt_ gives a new string: the caller owns it
  }

  static string FromCodePoints(List<int> codePoints) {
    var text = new StringBuilder();
    foreach (int cp in codePoints) {
      text.Append(char.ConvertFromUtf32(cp));
    }
    return text.ToString();
  }

  // a format of a parse call written as a literal: "<prefix>{spec}{spec}<suffix>"
  void CheckParseFormat(string format, Node at) {
    var specs = new List<string>();
    int index = 0;
    bool placeholders = false;
    bool suffix = false;
    var current = new StringBuilder();
    while (index < format.Length) {
      char c = format[index];
      if (c == '\\' && index + 1 < format.Length && format[index + 1] is '{' or '}' or '\\') {
        index += 2;
        suffix |= placeholders;
        continue;
      }
      if (c == '{') {
        if (suffix) {
          throw Error($"invalid format \"{format}\": static text between placeholders", at);
        }
        placeholders = true;
        int close = format.IndexOf('}', index + 1);
        if (close < 0 || format.IndexOf('{', index + 1) is int open and >= 0 && open < close) {
          throw Error($"invalid format \"{format}\": a placeholder is not closed", at);
        }
        specs.Add(format[(index + 1)..close]);
        index = close + 1;
        continue;
      }
      if (c == '}') {
        throw Error($"invalid format \"{format}\": '}}' without '{{' (write \\}})", at);
      }
      suffix |= placeholders;
      index++;
    }
    if (specs.Count == 0) {
      throw Error($"invalid format \"{format}\": it needs a placeholder, as in \"0x{{bh}}\"", at);
    }
    foreach (string spec in specs) {
      string? problem = NumberFormatProblem(spec);
      if (problem != null) {
        throw Error($"invalid format \"{format}\": {problem}", at);
      }
    }
  }

  // the same grammar as df_nf_parse in the runtime: null when the spec is valid, otherwise the reason
  static string? NumberFormatProblem(string spec) {
    var runes = spec.EnumerateRunes().Select(rune => rune.Value).ToList();
    int i = 0;
    int Peek() => i < runes.Count ? runes[i] : -1;
    int Get() => i < runes.Count ? runes[i++] : -1;
    bool Letter(int c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    bool Digit(int c) => c is >= '0' and <= '9';
    bool Symbol(int c) => c >= 0 && !Letter(c);
    int Number() {
      int digits = 0;
      while (Digit(Peek())) {
        i++;
        digits++;
      }
      return digits;
    }
    bool sci = false;
    while (i < runes.Count) {
      int c = Get();
      switch (c) {
        case 'b' or 'B': {
          int n = Get();
          if (n is 'h' or 'H' or 'd' or 'D' or 'b' or 'B' or 'o' or 'O') {
            break;
          }
          if (n == '6' && Get() == '4') {
            break;
          }
          return "after 'b' write d, h, H, b, o or 64";
        }
        case 'd' or 'D': {
          int n = Peek();
          if (n == '#') {
            i++;   // D#: the decimal symbol always (# is never the symbol)
            n = Peek();
          }
          if (n is 'l' or 'L') {
            i++;
          } else if (Symbol(n) && n != '#' && !Digit(n)) {
            i++;
          }
          Number();
          bool rounding = false;
          for (int k = 0; k < 2; k++) {   // the rounding and # (the decimal symbol always), in any order
            n = Peek();
            if (n == '#') {
              i++;
            } else if (!rounding && n is 'u' or 'b' or 'c' or 'f' or 't' or 'U' or 'B' or 'C' or 'F' or 'T') {
              i++;
              rounding = true;
            }
          }
          break;
        }
        case 's' or 'S': {
          int n = Peek();
          if (n is 't' or 'T') {
            i++;
            if (Get() is not ('-' or '+')) {
              return "St needs - or +";
            }
          } else if (n is '-' or '+') {
            i++;
          } else if (n == '(') {
            i++;
            if (Get() != ')') {
              return "S( needs )";
            }
          }
          break;
        }
        case 'w' or 'W':
          if (Number() == 0) {
            return "w needs a number";
          }
          break;
        case 'f' or 'F': {
          int n = Get();
          if (!Symbol(n)) {
            return n < 0 ? "f needs a fill character" : "a letter cannot be the fill character: it is an option";
          }
          break;
        }
        case 'a' or 'A': {
          int n = Get();
          if (n is not ('<' or '>' or '^' or '.')) {
            return "a needs <, >, ^ or .";
          }
          break;
        }
        case 'g' or 'G': {
          int n = Get();
          if (n is 'l' or 'L') {
            break;
          }
          if (!Symbol(n) || Digit(n)) {
            return "g needs a separator that is not a letter or a digit";
          }
          int size = Get();
          if (size is < '1' or > '9') {
            return "g needs a group size from 1 to 9 after the separator";
          }
          while (Peek() is >= '1' and <= '9') {
            i++;
            int separator = Get();
            if (!Symbol(separator) || Digit(separator)) {
              return "a group size needs a separator that is not a letter or a digit";
            }
          }
          if (Peek() is 'r' or 'R') {
            i++;
          }
          break;
        }
        case 'e' or 'E': {
          sci = true;
          if (Peek() == '[') {
            i++;
            while (true) {
              int n = Get();
              if (n < 0) {
                return "the text of e[...] is not closed";
              }
              if (n == ']') {
                break;
              }
              if (n == '\\' && Get() < 0) {
                return "the text of e[...] is not closed";
              }
            }
          }
          if (Peek() is '0' or '#') {
            i++;
            if (Number() == 0) {
              return "the exponent padding needs a number, as in e02";
            }
          }
          break;
        }
        default:
          return Letter(c) ? $"unknown option '{(char)c}'" : $"unexpected character '{char.ConvertFromUtf32(c)}'";
      }
    }
    _ = sci;
    return null;
  }

  // the standard library part: T.parse for the integers and the reals (spec 9)
  static void AddNumberStdlib(Action<string, StdFun> add) {
    foreach (string type in IntTypes.Concat(new[] { "r32", "r64" })) {
      string? silent = type[0] == 'r' ? null : type[0] == 'u' ? "OutOfRangeCastException,OverflowException" : "OutOfRangeCastException";
      string c = "df_parse_" + type;
      add($"{type}.parse", Fun(type, c, new[] { "string" }, "0", NumNeed, silent) with { Names = new[] { "text" } });
      add($"{type}.parse", Fun(type, c, new[] { "string", type }, "", NumNeed, silent) with { Names = new[] { "text", "default" } });
      add($"{type}.parse", Fun(type, c + "_f", new[] { "string", type, "string" }, "", NumNeed, silent) with { Names = new[] { "text", "default", "format" } });
      add($"{type}.parse", Fun(type, c + "_fmt", new[] { "string", "string" }, "", NumNeed, silent) with { Names = new[] { "text", "format" } });
    }
  }

  // T.tryParse(text, &result[, format]) for integers, reals, date and time (spec 9): the library takes the address of a
  // variable; & is required in the call. True and the value in the variable, or false and the variable unchanged.
  Expr? TryParseCall(string path, List<Node> args, Scope scope, Node at) {
    string type = path[..^".tryParse".Length];
    bool number = IntTypes.Contains(type) || type is "r32" or "r64";
    if (!number && type is not ("date" or "time")) {
      return null;
    }
    // named arguments: text, result, format
    var slots = new Node?[3];
    int next = 0;
    foreach (var arg in args.Where(arg => arg.Kind != "Named")) {
      if (next >= 3) {
        throw Error($"{type}.tryParse takes the text, &result and an optional format", at);
      }
      slots[next++] = arg;
    }
    foreach (var arg in args.Where(arg => arg.Kind == "Named")) {
      int index = Array.IndexOf(new[] { "text", "result", "format" }, arg.Text);
      if (index < 0 || slots[index] != null) {
        throw Error($"{type}.tryParse has no argument '{arg.Text}'", arg);
      }
      slots[index] = arg.Children[0];
    }
    if (slots[0] == null || slots[1] == null) {
      throw Error($"{type}.tryParse takes the text, &result and an optional format", at);
    }
    if (IsBarePlace(slots[1]!)) {
      slots[1] = Synthetic("WritableAddressOf", slots[1]!).Add(slots[1]!);   // tryParse(text, x): x receives the value (spec 8, 13.1)
    }
    if (slots[1]!.Kind != "WritableAddressOf") {
      throw Error($"the result of {type}.tryParse is a variable, a field or an item it writes", slots[1]!);
    }
    var target = LValue(slots[1]!.Children[0], scope);
    if (target.IsConst) {
      throw Error("the result of tryParse cannot be const", slots[1]!);
    }
    if (target.Type != type) {
      throw Error($"{type}.tryParse needs a {type} variable, not {target.Type}", slots[1]!);
    }
    string text = Convert(ExprOf(slots[0]!, scope, "string"), "string", slots[0]!);
    string? format = null;
    if (slots[2] != null) {
      var given = ExprOf(slots[2]!, scope, "string");
      if (given.Type != "string" && given.Type != "string?") {
        // tryParse(text, w, 100): a default was meant; only parse takes one (spec 9)
        throw Error($"the third argument of {type}.tryParse is the format (a string), not {Article(given.Type)} {given.Type}; for a default value use {type}.parse(text, default)", slots[2]!);
      }
      if (slots[2]!.Kind == "String") {
        CheckParseFormat(FromCodePoints(Unescape(slots[2]!.Text![1..^1], slots[2]!)), slots[2]!);
      }
      format = Convert(given, "string", slots[2]!);
    }
    MarkAssigned(target.Variable);
    var ordered = ArgsInOrder(new List<Node?> { slots[0], slots[2] }, format == null ? new List<string> { text } : new List<string> { text, format }, out string prefix);
    text = ordered[0];
    format = format == null ? null : ordered[1];
    if (number) {
      NeedChunk("numfmt");
      string call = format == null
        ? $"df_tryparse_{type}({text}, &{target.Code})"
        : $"df_tryparse_{type}_f({text}, &{target.Code}, {format})";
      return ArgsFirst(new Expr(call, "bool"), prefix);
    }
    NeedChunk("date");
    string nullCode = type == "date" ? "INT64_MIN" : "(-1)";
    string parse = format == null
      ? $"df_{type}_parse({text}, {nullCode})"
      : $"df_{type}_parse_f({text}, {nullCode}, {format})";
    string temp = NewTemp();
    return ArgsFirst(new Expr($"({{ {CType(type)} {temp} = {parse}; bool {temp}_ok = {temp} != {nullCode}; if ({temp}_ok) {{ {target.Code} = {temp}; }} {temp}_ok; }})", "bool"), prefix);
  }
}
