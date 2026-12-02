using dfparser;

namespace dfcompiler;

// A default value of a public function of a library that is not a constant (spec 15.8): i32 k = twice(). The interface cannot carry the
// expression (it can name what the library does not export), so the library build moves it into a public function of its own,
// dflt1_scaled_k(), and the default becomes a call to it. The interface writes that call, qualified with the namespace of the library, and
// the program that leaves the argument out calls the function of the library, which computes the value as the library would.
public sealed partial class CodeGen {
  // the calls that replaced a default: the interface writes them qualified (ConstantText)
  static readonly HashSet<Node> liftedDefaultCalls = new(ReferenceEqualityComparer.Instance);

  void LiftLibraryDefaults(Node program) {
    if (LibraryBuild == null) {
      return;
    }
    int count = 0;
    var lifted = new List<Node>();
    void Lift(Node fun, string owner) {
      if (SourceMap.LibraryOf(fun.Line) != LibraryBuild || !ModsOf(fun).Any(mod => mod is "public" or "unrestricted")) {
        return;
      }
      var ps = fun.Children.FirstOrDefault(child => child.Kind == "Params");
      foreach (var p in ps?.Children ?? new List<Node>()) {
        if (p.Children.FirstOrDefault(child => child.Kind == "Default") is not Node def || def.Children.Count == 0 || ConstantText(def.Children[0]) != null) {
          continue;
        }
        var typeNode = p.Children.FirstOrDefault(child => TypeNodeKinds.Contains(child.Kind));
        if (typeNode == null) {
          continue;
        }
        string name = $"dflt{++count}_{owner}{fun.Text}_{p.Text}";
        var value = def.Children[0];
        lifted.Add(Synthetic("Fun", fun, name)
          .Add(Synthetic("Mods", fun, "public"))
          .Add(Synthetic("Returns", fun).Add(CopyTree(typeNode)))
          .Add(Synthetic("Params", fun))
          .Add(Synthetic("Block", fun).Add(Synthetic("Return", value).Add(value))));
        var call = Synthetic("Call", value).Add(Synthetic("Name", value, name)).Add(Synthetic("Args", value));
        liftedDefaultCalls.Add(call);
        def.Children[0] = call;
      }
    }
    foreach (var statement in program.Children) {
      if (statement.Kind == "Fun") {
        Lift(statement, "");
      } else if (statement.Kind == "Class" && statement.Children.FirstOrDefault(child => child.Kind == "Block") is Node body) {
        foreach (var member in body.Children.Where(member => member.Kind is "Fun" or "Constructor")) {
          Lift(member, statement.Text + "_");
        }
      }
    }
    program.Children.AddRange(lifted);
  }

  // the text of a lifted default in the interface: the call of its function, qualified with the namespace of the library
  static string? LiftedDefaultText(Node n) =>
    liftedDefaultCalls.Contains(n) && n.Children[0] is { Kind: "Name" } callee
      ? (SourceMap.NamespaceOf(n.Line) is string ns && ns != "" ? ns + "." : "") + callee.Text + "()"
      : null;
}
