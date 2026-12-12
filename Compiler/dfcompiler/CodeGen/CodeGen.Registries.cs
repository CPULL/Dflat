using dfparser;

namespace dfcompiler;

// Registrable (spec 11.2.1), after the names are resolved: the classes that go up to a registered trait, the checks, and in a program the
// two functions that link the registry with its classes (Registries.cs writes the registry and their stubs):
//   DfRegistryFill_T: TRegistry.add("Div", "gfx.ui", true, Div.registerProperties(), Div.registerEvents()) for each class
//   DfRegistryMake_T: the object of the class at an index (the order of the fill)
// They catch everything, so the stubs of a library (no exception) have the same C signature. A library build only declares them, as the
// stdlib written in Dflat (Signature, stdlibSymbols): the program that links it defines them with its classes and those of its libraries.
public sealed partial class CodeGen {
  static bool IsRegistryLink(FunSig f) => f.Class == null && f.LambdaCtx == null
    && (f.Name.StartsWith("DfRegistryFill_") || f.Name.StartsWith("DfRegistryMake_"));

  void LowerRegistries(Node program) {
    var traitNodes = new Dictionary<string, Node>();
    foreach (var trait in program.Children.Where(child => child.Kind == "Trait" && child.Text != null)) {
      traitNodes.TryAdd(trait.Text!, trait);
    }
    var classNodes = program.Children.Where(child => child.Kind == "Class" && child.Text != null
      && !child.Children.Any(c => c.Kind is "GenericParams" or "Where")).ToList();
    var classByName = new Dictionary<string, Node>();
    foreach (var cls in classNodes) {
      classByName.TryAdd(cls.Text!, cls);
    }
    static List<string> BasesOf(Node node) =>
      node.Children.FirstOrDefault(child => child.Kind == "Bases")?.Children.Where(b => b.Kind == "Type" && b.Text != null).Select(b => b.Text!).ToList()
        ?? new List<string>();
    bool TraitUp(string trait, string target, HashSet<string> seen) {
      for (string? t = trait; t != null && seen.Add(t); t = traitNodes.TryGetValue(t, out var node) ? BasesOf(node).FirstOrDefault() : null) {
        if (t == target) {
          return true;
        }
      }
      return false;
    }
    bool GoesUp(Node cls, string target, HashSet<string> seen) {
      foreach (string b in BasesOf(cls)) {
        if (b == target || traitNodes.ContainsKey(b) && TraitUp(b, target, new HashSet<string>())
            || classByName.TryGetValue(b, out var parent) && seen.Add(b) && GoesUp(parent, target, seen)) {
          return true;
        }
      }
      return false;
    }
    bool DefinesStatic(Node cls, string method, HashSet<string> seen) {
      var body = cls.Children.FirstOrDefault(child => child.Kind == "Block");
      if (body != null && body.Children.Any(m => m.Kind == "Fun" && m.Text == method && ModsOf(m).Contains("static"))) {
        return true;
      }
      return BasesOf(cls).Any(b => classByName.TryGetValue(b, out var parent) && seen.Add(b) && DefinesStatic(parent, method, seen));
    }

    foreach (var trait in traitNodes.Values.Where(Registries.ExtendsRegistrable)) {
      string name = trait.Text!;
      var registry = classNodes.FirstOrDefault(cls => cls.Text == name + "Registry")
        ?? classNodes.FirstOrDefault(cls => SourceMap.PrintName(cls.Text!) == SourceMap.PrintName(name) + "Registry");
      if (registry == null) {
        continue;
      }
      var add = registry.Children.First(child => child.Kind == "Block").Children.FirstOrDefault(m => m.Kind == "Fun" && m.Text == "add");
      var statics = add?.Children.FirstOrDefault(child => child.Kind == "Params")?.Children.Skip(3).Select(p => p.Text!).ToList() ?? new List<string>();
      string? traitLibrary = SourceMap.LibraryOf(trait.Line);
      var members = classNodes.Where(cls => cls != registry && GoesUp(cls, name, new HashSet<string>())).ToList();
      var memberNames = members.Select(cls => cls.Text!).ToHashSet();
      foreach (var cls in members.Where(cls => !cls.Children.Any(child => child.Kind == "ImportedRecord"))) {
        foreach (string method in statics.Where(method => !DefinesStatic(cls, method, new HashSet<string>()))) {
          throw Error($"the class {DisplayName(cls.Text!)} implements {DisplayName(name)}, a registered trait: it defines static fun {method}() (spec 11.2.1)", cls);
        }
      }
      CheckRegistryUses(program, registry.Text!, name, traitLibrary, memberNames, statics.ToHashSet());
      if (LibraryBuild != null) {
        continue;   // the program that links the library writes the fill with all the classes
      }
      program.Children.RemoveAll(stub => stub.Kind == "Fun" && stub.Text is string stubName
        && (stubName == "DfRegistryFill_" + name || stubName == "DfRegistryMake_" + name));   // the stubs of a trait of the program (Registries.cs)
      var fill = ParseOne($"fun DfRegistryFill_{name}() {{\n  catch all {{ }}\n}}\n", trait.Line);
      var make = ParseOne($"fun ->{name} DfRegistryMake_{name}(uns index) {{\n  return null\n  catch all {{ return null }}\n}}\n", trait.Line);
      var fillBody = fill.Children.First(child => child.Kind == "Block");
      var makeBody = make.Children.First(child => child.Kind == "Block");
      for (int index = 0; index < members.Count; index++) {
        var cls = members[index];
        string simple = SourceMap.PrintName(cls.Text!);
        string space = SourceMap.DeclNamespace(cls.Text!) ?? SourceMap.NamespaceOf(cls.Line) ?? "";
        bool own = SourceMap.LibraryOf(cls.Line) == traitLibrary;
        string results = string.Concat(statics.Select(method => $", {cls.Text}.{method}()"));
        var addCall = ParseOne($"{registry.Text}.add(\"{simple}\", \"{space}\", {(own ? "true" : "false")}{results})\n", cls.Line);
        fillBody.Children.Insert(fillBody.Children.Count - 1, addCall);   // before the catch
        var choose = ParseOne($"if index == {index} {{ return {cls.Text}() }}\n", cls.Line);
        makeBody.Children.Insert(index, choose);
      }
      Registries.Mark(fill);
      Registries.Mark(make);
      program.Children.Add(fill);
      program.Children.Add(make);
    }
  }

  static Node ParseOne(string text, int line) => new Parser(new Lexer(text, line).Tokenize()).ParseProgram().Children[0];

  // the registry is for the library that declares the trait, the static methods of the trait for the registry (spec 11.2.1)
  void CheckRegistryUses(Node program, string registry, string trait, string? traitLibrary, HashSet<string> members, HashSet<string> statics) {
    void Walk(Node node, Node? cls) {
      if (Registries.Generated.Contains(node)) {
        return;
      }
      if (node.Kind is "Name" or "Type" && node.Text == registry && SourceMap.LibraryOf(node.Line) != traitLibrary) {
        throw Error($"{DisplayName(registry)} is used only by the code that declares {DisplayName(trait)} ({(traitLibrary != null ? "the library " + traitLibrary : "the program")}) (spec 11.2.1)", node);
      }
      if (node.Kind == "Call" && node.Children.Count > 0) {
        var callee = node.Children[0];
        bool registered = callee is { Kind: "Member" } member && statics.Contains(member.Text!) && member.Children[0] is { Kind: "Name" } owner && members.Contains(owner.Text!)
          || callee is { Kind: "Name" } bare && statics.Contains(bare.Text!) && cls != null && members.Contains(cls.Text!);
        if (registered) {
          throw Error($"'{(callee.Kind == "Member" ? callee.Text : callee.Text)}' of a class of {DisplayName(trait)} is called only by its registry (spec 11.2.1)", node);
        }
      }
      foreach (var child in node.Children) {
        Walk(child, node.Kind == "Class" ? node : cls);
      }
    }
    foreach (var statement in program.Children) {
      Walk(statement, null);
    }
  }
}
