using System.Text;
using dfparser;

namespace dfcompiler;

// embed "<file>" (spec 16.3): the content of a file, read when the program is compiled, as a read-only arr of the type where it goes.
// The bytes are a static const C array (aligned on 16, zero bytes up to a multiple of 16), one per file; the arr points into it, and
// its length is the size of the file rounded up to whole items (the last item filled with zero bytes)
public sealed partial class CodeGen {
  readonly Dictionary<string, (string Name, long Size)> embedded = new(StringComparer.OrdinalIgnoreCase);

  Expr EmbedExpr(Node n, string? expected, Scope scope) {
    if (expected != null && IsClass(expected)) {
      return EmbedIntoClass(n, expected, scope);
    }
    if (expected != null && IsStruct(expected)) {
      throw new CompileException($"embed \"<file>\" goes to {DisplayName(expected)}, a struct: it goes to an arr, or to a class with a public constructor from arr<byte> (spec 16.3)", n.Line);
    }
    if (expected == null || !IsArr(expected) || !IsNumeric(ArrElem(expected))) {
      throw new CompileException("embed \"<file>\" gives an arr of a native integer or real type, taken from where it goes: arr<byte> data = embed \"file\" (spec 16.3)", n.Line);
    }
    string elem = ArrElem(expected);
    if (!embedded.TryGetValue(n.Text!, out var data)) {
      byte[] bytes = File.ReadAllBytes(n.Text!);
      data = ("df_embed_" + embedded.Count, bytes.LongLength);
      embedded[n.Text!] = data;
      long padded = Math.Max(16, (bytes.LongLength + 15) / 16 * 16);
      var code = new StringBuilder();
      code.Append($"/* embed \"{System.IO.Path.GetFileName(n.Text!)}\" (spec 16.3): {bytes.LongLength} bytes */\n");
      code.Append($"static const _Alignas(16) unsigned char {data.Name}[{padded}] = {{");
      for (long i = 0; i < bytes.LongLength; i++) {
        if (i % 32 == 0) {
          code.Append("\n  ");
        }
        code.Append(bytes[i]).Append(',');
      }
      if (bytes.LongLength == 0) {
        code.Append('0');
      }
      code.Append("\n};\n\n");
      typeDefs.Append(code);
    }
    string elemC = CType(elem);
    return new Expr($"(({ArrCType(elem)}){{({elemC}*){data.Name}, (df_uns)(({data.Size} + sizeof({elemC}) - 1) / sizeof({elemC}))}})", expected);
  }

  // T x = embed "f" with T a class (spec 16.3): T(<the bytes of f>), through the public constructor of T that takes one arr<byte>
  Expr EmbedIntoClass(Node n, string cls, Scope scope) {
    bool found = funs.TryGetValue(cls, out var list) && list.Any(f => f.IsCtor && f.Visibility == Vis.Public && f.Params.Count == 1
      && IsArr(f.Params[0].Type) && Normalize(ArrElem(f.Params[0].Type)) == "u8");
    if (!found) {
      throw new CompileException($"embed \"<file>\" goes to {DisplayName(cls)}: it needs a public constructor {DisplayName(cls)}(arr<byte>) (spec 16.3)", n.Line);
    }
    Node call = FirstOfKind(ParseOne($"{cls}(df_embed_bytes)", n.Line), "Call")
      ?? throw new CompileException("embed: the constructor call could not be made", n.Line);
    ReplaceName(call, "df_embed_bytes", n);   // the embed node itself: it takes arr<byte> from the parameter
    return ExprOf(call, scope, cls);
  }

  static Node? FirstOfKind(Node node, string kind) {
    if (node.Kind == kind) {
      return node;
    }
    foreach (var child in node.Children) {
      if (FirstOfKind(child, kind) is Node found) {
        return found;
      }
    }
    return null;
  }

  static void ReplaceName(Node node, string name, Node with) {
    for (int i = 0; i < node.Children.Count; i++) {
      if (node.Children[i] is { Kind: "Name" } child && child.Text == name) {
        node.Children[i] = with;
      } else {
        ReplaceName(node.Children[i], name, with);
      }
    }
  }
}
