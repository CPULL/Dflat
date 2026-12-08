using System.Text;
using dfparser;

namespace dfcompiler;

// --symbols: the declarations of the program once they are registered, before any body is compiled. nativeCompiler prints the same
// (symbols.df), and its compare.ps1 -Symbols checks the two on every test file. One declaration per line, its members indented, in the
// order of the source; @n is the line of the declaration in its file. Only the declarations of the program: not the ones the compiler
// adds (vec, map ..., at LibraryLine) and not the ones of compiled libraries.
// Step 1a: enums, bitfields, aliases, structs and the functions (top level and enum methods).
public sealed partial class CodeGen {
  // set by --symbols: Generate stops once the declarations are registered and gives the dump in place of the C code
  public static bool SymbolsOnly { get; set; }

  // the declarations of the stdlib the compiler adds to the program, parsed from its own text (AddPrelude)
  readonly HashSet<Node> stdlibNodes = new();

  string DumpSymbols(Node program) {
    var sb = new StringBuilder();
    foreach (var statement in program.Children.Where(statement => statement.Line < LibraryLine && !stdlibNodes.Contains(statement))) {
      string at = " @" + SourceMap.RealLine(statement.Line);
      switch (statement.Kind) {
        case "Enum" when enums.TryGetValue(statement.Text!, out var info):
          sb.Append($"{(info.Bitfield ? "bitfield" : "enum")} {info.Name} {info.ValueType}{at}\n");
          foreach (var (entryName, value) in info.Entries) {
            sb.Append($"  {entryName} {value}\n");
          }
          foreach (var method in statement.Children.Where(child => child.Kind == "Fun")) {
            DumpFuns(sb, info.Name + "." + method.Text, method, "  ");
          }
          break;
        case "Alias":
          if (typeAliases.TryGetValue(statement.Text!, statement, out var aliasedType)) {
            sb.Append($"alias {statement.Text} type {aliasedType}{at}\n");
          } else if (nameAliases.TryGetValue(statement.Text!, statement, out var aliasedName)) {
            sb.Append($"alias {statement.Text} name {aliasedName}{at}\n");
          }
          break;
        case "Struct" when structs.TryGetValue(statement.Text!, out var structInfo):
          sb.Append($"struct {structInfo.Name}{(structInfo.Layout != null ? " " + structInfo.Layout : "")}{(structInfo.Tracked ? " tracked" : "")}{at}\n");
          foreach (var field in structInfo.Fields) {
            sb.Append($"  field {field.Name} {field.Type}{(field.Buffer != null ? $" [{field.Buffer}]" : "")}\n");
          }
          break;
        case "Fun":
          DumpFuns(sb, statement.Text!, statement, "");
          break;
      }
    }
    return sb.ToString();
  }

  // the overload of name that was registered from this node
  void DumpFuns(StringBuilder sb, string name, Node node, string indent) {
    if (!funs.TryGetValue(name, out var overloads) || overloads.FirstOrDefault(fun => fun.Node == node) is not FunSig fun) {
      return;
    }
    var ps = fun.Params.Select(p => (p.IsGift || p.IsHandleGift ? "->" : p.Ref == 2 ? "&" : p.Ref == 1 ? "ro " : "") + p.Type + " " + p.Name
      + (p.IsVariadic ? "..." : "") + (p.Default != null ? " = default" : ""));
    var flags = new StringBuilder();
    if (fun.IsExtern) {
      flags.Append(" extern");
    }
    if (fun.Gives.Count > 0) {
      flags.Append(" gives " + string.Join(",", fun.Gives.Order()));
    }
    if (fun.Writes.Count > 0) {
      flags.Append(" writes " + string.Join(",", fun.Writes.Order()));
    }
    sb.Append($"{indent}fun {name}({string.Join(", ", ps)}) {fun.Ret}{flags} @{SourceMap.RealLine(node.Line)}\n");
  }
}
