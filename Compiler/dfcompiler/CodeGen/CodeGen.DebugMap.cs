using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace dfcompiler;

// The map of the names of a --debug build (Compiler_Options.md): for each .df file, which C variable each Dflat variable is on which lines,
// in which C function, for the debugger of the editor (VS Code), which shows and evaluates the Dflat names. Each statement notes the
// variables it sees; a variable's lines are the first and the last statement that sees it, its declaration included. The same name in two
// blocks of a function (string x in the if and in the else) is two C variables (v_x_12, v_x_15), each with its own lines.
public sealed partial class CodeGen {
  public static string? DebugMap { get; private set; }   // the JSON of the last Compile, null without DebugInfo

  readonly Dictionary<(string File, string Function, string Name, string C), (int From, int To)> debugVars = new();
  readonly SortedDictionary<string, string> debugFunctions = new(StringComparer.Ordinal);   // C function -> its Dflat name, for the call stack
  static readonly Regex DebugName = new(@"^[A-Za-z_][A-Za-z0-9_]*$");

  void NoteDebugVars(Scope scope, int line) {
    var (file, real) = SourceMap.Place(line);
    string function = currentFun?.CName ?? "main";   // the C function, as the debugger names the frame
    debugFunctions.TryAdd(function, currentFun == null ? "main" : DebugFunctionName(currentFun));
    var seen = new HashSet<string>();
    for (var s = scope; s != null; s = s.Parent) {
      foreach (var (name, variable) in s.Vars) {
        if (!seen.Add(name) || variable.CName.Length == 0 || !DebugName.IsMatch(name)) {
          continue;
        }
        var key = (file, function, name, variable.CName);
        debugVars[key] = debugVars.TryGetValue(key, out var lines) ? (Math.Min(lines.From, real), Math.Max(lines.To, real)) : (real, real);
      }
    }
  }

  string BuildDebugMap() {
    var files = debugVars.GroupBy(entry => entry.Key.File).OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(
      group => group.Key.Replace('\\', '/'),
      group => group.OrderBy(entry => entry.Value.From).ThenBy(entry => entry.Key.Name, StringComparer.Ordinal)
        .Select(entry => new DebugVar(entry.Key.Name, entry.Key.C, entry.Key.Function, entry.Value.From, entry.Value.To)).ToList());
    return JsonSerializer.Serialize(new DebugMapFile(1, files, debugFunctions, debugCollections), new JsonSerializerOptions { WriteIndented = true });
  }

  // the name the call stack shows: Box.grow(i32), Box(i32) for a constructor, Box.atEnd, Box.visits R / W for the accessors of a property,
  // lambda at file.df:33
  string DebugFunctionName(FunSig f) {
    if (f.Name.StartsWith("lambda_")) {
      var (file, line) = SourceMap.Place(f.Node.Line);
      return $"lambda at {System.IO.Path.GetFileName(file)}:{line}";
    }
    int dot = f.Name.LastIndexOf('.', f.Name.EndsWith(".==") ? f.Name.Length - 3 : f.Name.Length - 1);
    string owner = dot > 0 ? f.Name[..dot] : "";
    string member = dot > 0 ? f.Name[(dot + 1)..] : f.Name;
    string parameters = "(" + string.Join(", ", f.Params.Select(p => DisplayName(p.Type))) + ")";
    if (member == "__dtor") {
      return owner + ".atEnd";
    }
    if (f.IsAccessor && (member.StartsWith("get_") || member.StartsWith("set_"))) {
      return $"{owner}.{member[4..].Replace("__", ".")} {(member[0] == 'g' ? "R" : "W")}";
    }
    if (member.StartsWith("__init") && owner.Length > 0) {
      return owner + parameters;
    }
    return f.Name + parameters;
  }

  // ---- the items of the collections (spec 19.4.2)

  const int DebugItems = 100;   // the items the debugger shows of a collection
  readonly Dictionary<string, string> debugArrays = new();   // the C type of an array type -> its item type (df_arr_i32 -> i32)
  readonly SortedDictionary<string, DebugCollection> debugCollections = new(StringComparer.Ordinal);

  // how the debugger reads each collection type of the program, by its C type: arr and vec through their buffer; list, map, set, hmap and hset
  // through a C function made here, df_dbg_<type>(collection, n), that copies the first n items (at most 100) into a buffer of its own and
  // gives the buffer: the debugger calls it. In the strings $ is the collection and $n the number of items
  string DebugCollectionHelpers() {
    if (!DebugInfo || ReleaseBuild) {
      return "";
    }
    var code = new StringBuilder();
    foreach (var (cName, elem) in debugArrays) {
      debugCollections[cName] = new DebugCollection(DisplayName("arr<" + elem + ">"), "arr", "($).len", "($).p", CType(elem));
    }
    foreach (var (type, instance) in classInstanceArgs.ToList()) {
      string kind = instance.Template.Name;
      if (kind is not ("vec" or "list" or "map" or "set" or "hmap" or "hset") || !classes.ContainsKey(type)) {
        continue;
      }
      string structC = CType(type).TrimEnd('*');
      string shown = DisplayName(type);
      if (kind == "vec") {
        debugCollections[structC] = new DebugCollection(shown, kind, $"($)->{VecField(type, "count")}", $"($)->{VecField(type, "items")}.p", CType(instance.Args[0]));
        continue;
      }
      string fn = "df_dbg_" + Regex.Replace(type, @"[^A-Za-z0-9_]", "_");
      if (kind == "list") {
        string node = ListNode(type);
        string item = CType(ListElem(type));
        code.Append($"__attribute__((used)) void* {fn}({structC}* c, uint64_t n) {{\n  static {item} buf[{DebugItems}];\n  uint64_t i = 0;\n"
          + $"  for ({node}* p = c != NULL ? c->{VecField(type, "first")} : NULL; p != NULL && i < n && i < {DebugItems}; p = p->next) {{\n"
          + $"    buf[i++] = p->value;\n  }}\n  return buf;\n}}\n\n");
        debugCollections[structC] = new DebugCollection(shown, kind, $"($)->{VecField(type, "count")}", $"{fn}($, $n)", item);
        continue;
      }
      if (!needs.Contains(IsHmap(type) ? "hmap" : "map")) {
        continue;   // a map type whose entries the program never reads or writes
      }
      bool isSet = IsSet(type);
      string entry = "df_dbg_e_" + Regex.Replace(type, @"[^A-Za-z0-9_]", "_");
      string cursor = NewTemp();
      string key = CursorKey(type, cursor);
      string valueField = "", valueSet = "";
      if (!isSet) {
        var value = UnboxRead(new Expr(ReadSlot(type, CursorValue("c", type, cursor)), MapValue(type)));
        valueField = $"  {CType(value.Type)} value;\n";
        valueSet = $"      buf[i].value = {value.Code};\n";
      }
      code.Append($"typedef struct {{\n  {CType(MapKey(type))} {(isSet ? "item" : "key")};\n{valueField}}} {entry};\n\n");
      code.Append($"__attribute__((used)) void* {fn}({structC}* c, uint64_t n) {{\n  static {entry} buf[{DebugItems}];\n  uint64_t i = 0;\n"
        + $"  if (c != NULL) {{\n    {EntryLoop("c", type, cursor, $" && i < n && i < {DebugItems}", ", i++")} {{\n"
        + $"      buf[i].{(isSet ? "item" : "key")} = {key};\n{valueSet}    }}\n  }}\n  return buf;\n}}\n\n");
      // a set: its entries are read as its items (one field, the same layout); a map: entries of key and value
      debugCollections[structC] = new DebugCollection(shown, kind, $"({MapTree("($)", type)})->count", $"{fn}($, $n)", isSet ? CType(MapKey(type)) : entry);
    }
    return code.ToString();
  }

  sealed record DebugCollection(string type, string kind, string count, string items, string item);
  sealed record DebugVar(string df, string c, string function, int from, int to);
  sealed record DebugMapFile(int version, Dictionary<string, List<DebugVar>> files, SortedDictionary<string, string> functions,
    SortedDictionary<string, DebugCollection> collections);
}
