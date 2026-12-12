using dfparser;

namespace dfcompiler;

// Registrable (spec 11.2.1): a trait that extends it has a registry, a class <Trait>Registry made here, in the file and the namespace of
// the trait, before the names are resolved (the code of its library uses it). The static methods without a body of the trait are taken
// out of it (a trait has no static methods): the registry keeps what each class gives for them. Two functions link the registry with
// its classes, DfRegistryFill_<Trait> (adds every class) and DfRegistryMake_<Trait> (makes an object of a class by its index): they are
// written here as stubs; the program writes them for real (CodeGen.Registries.cs), and a library build only declares them, as the
// functions of the stdlib written in Dflat (spec 15.8), so the program that links the library defines them with all its classes.
sealed class RegistryDecl {
  public required Node Trait { get; init; }
  public required Node Registry { get; init; }
  public required Node Fill { get; init; }
  public required Node Make { get; init; }
  public required List<string> Statics { get; init; }
}

static class Registries {
  public static List<RegistryDecl> Declared { get; } = new();
  public static HashSet<Node> Generated { get; } = new();   // the nodes written here and in CodeGen.Registries.cs: no checks of use

  public static void Clear() {
    Declared.Clear();
    Generated.Clear();
  }

  public static void Mark(Node node) {
    Generated.Add(node);
    foreach (var child in node.Children) {
      Mark(child);
    }
  }

  public static bool ExtendsRegistrable(Node trait) =>
    trait.Children.FirstOrDefault(child => child.Kind == "Bases") is Node bases && bases.Children.Count > 0
      && bases.Children[0].Kind == "Type" && bases.Children[0].Text is "Registrable" or "Root.Registrable" or "root.Registrable";

  static Node Parse(string text, int line) => new Parser(new Lexer(text, line).Tokenize()).ParseProgram();

  // the placeholder types DfRegT0, DfRegT1 ... become the result types of the static methods
  static Node Substitute(Node node, List<Node> types) {
    for (int index = 0; index < node.Children.Count; index++) {
      var child = node.Children[index];
      if (child.Kind == "Type" && child.Text is string text && text.StartsWith("DfRegT") && int.TryParse(text["DfRegT".Length..], out int k)) {
        node.Children[index] = CodeGen.CopyNode(types[k]);
      } else {
        Substitute(child, types);
      }
    }
    return node;
  }

  // the registry of the trait, added to the file of the trait
  public static void Declare(Node file, Node trait) {
    string name = trait.Text!;
    var body = trait.Children.First(child => child.Kind == "Block");
    var statics = new List<(string Name, Node Type)>();
    foreach (var member in body.Children.Where(member => member.Kind == "Fun"
        && member.Children.FirstOrDefault(child => child.Kind == "Mods") is Node mods && mods.Text?.Split(' ').Contains("static") == true).ToList()) {
      if (!member.Children.Any(child => child.Kind == "NoBody")) {
        throw new CompileException($"the static method '{member.Text}' of the registered trait {name} has no body: each class defines it (spec 11.2.1)", member.Line);
      }
      if (member.Children.FirstOrDefault(child => child.Kind == "Params") is Node ps && ps.Children.Count > 0) {
        throw new CompileException($"the static method '{member.Text}' of the registered trait {name} takes no parameters: the registry calls it (spec 11.2.1)", member.Line);
      }
      var returns = member.Children.FirstOrDefault(child => child.Kind == "Returns");
      if (returns == null || returns.Children.Count != 1) {
        throw new CompileException($"the static method '{member.Text}' of the registered trait {name} gives one value: the registry keeps it (spec 11.2.1)", member.Line);
      }
      statics.Add((member.Text!, returns.Children[0]));
      body.Children.Remove(member);
    }
    var types = statics.Select(s => s.Type).ToList();
    var text = new System.Text.StringBuilder();
    text.Append($"public class {name}Registry {{\n");
    text.Append("  static bool started = false\n");
    text.Append("  static vec<string> names = vec<string>()\n");
    text.Append("  static vec<string> spaces = vec<string>()\n");
    text.Append("  static vec<bool> owns = vec<bool>()\n");
    for (int k = 0; k < statics.Count; k++) {
      text.Append($"  static vec<DfRegT{k}> kept{k} = vec<DfRegT{k}>()\n");
    }
    string extra = string.Concat(statics.Select((s, k) => $", ->DfRegT{k} {s.Name}"));
    text.Append($"  public static fun add(string name, string space, bool own{extra}) {{\n");
    text.Append("    names.add(name)\n    spaces.add(space)\n    owns.add(own)\n");
    for (int k = 0; k < statics.Count; k++) {
      text.Append($"    kept{k}.add(->{statics[k].Name})\n");
    }
    text.Append("  }\n");
    text.Append($"  static fun start() {{\n    if started {{ return }}\n    started = true\n    DfRegistryFill_{name}()\n  }}\n");
    text.Append("  public static fun uns count() {\n    start()\n    return names.len\n  }\n");
    text.Append("  public static fun string nameAt(uns index) {\n    start()\n    if index >= names.len { return \"\" }\n    return names[index]\n  }\n");
    text.Append("  public static fun string namespaceAt(uns index) {\n    start()\n    if index >= spaces.len { return \"\" }\n    return spaces[index]\n  }\n");
    // a name with its namespace finds that class; a bare name the class of the library of the trait, then the only class with it
    text.Append("  public static fun i64 find(string name) {\n    start()\n    string wanted = name.toLower()\n");
    text.Append("    for i in 0..names.len {\n      string full = spaces[i] + \".\" + names[i]\n      if full.toLower() == wanted { return (i64)i }\n    }\n");
    text.Append("    for i in 0..names.len {\n      if owns[i] && names[i].toLower() == wanted { return (i64)i }\n    }\n");
    text.Append("    i64 found = -1\n    for i in 0..names.len {\n      if names[i].toLower() == wanted {\n        if found >= 0 { return -1 }\n        found = (i64)i\n      }\n    }\n    return found\n  }\n");
    text.Append($"  public static fun ->{name} create(string name) {{\n    i64 i = find(name)\n    if i < 0 {{ return null }}\n    return DfRegistryMake_{name}((uns)i)\n  }}\n");
    for (int k = 0; k < statics.Count; k++) {
      text.Append($"  public static fun DfRegT{k} {statics[k].Name}(uns index) {{\n    start()\n    return kept{k}[index]\n  }}\n");
    }
    text.Append("}\n");
    text.Append($"fun DfRegistryFill_{name}() {{ }}\n");
    text.Append($"fun ->{name} DfRegistryMake_{name}(uns index) {{\n  return null\n}}\n");
    var parsed = Parse(text.ToString(), trait.Line);
    var registry = Substitute(parsed.Children[0], types);
    var fill = parsed.Children[1];
    var make = parsed.Children[2];
    foreach (var node in new[] { registry, fill, make }) {
      Mark(node);
      file.Children.Add(node);
    }
    Declared.Add(new RegistryDecl { Trait = trait, Registry = registry, Fill = fill, Make = make, Statics = statics.Select(s => s.Name).ToList() });
  }
}
