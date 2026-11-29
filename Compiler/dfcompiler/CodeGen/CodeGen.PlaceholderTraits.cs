using dfparser;

namespace dfcompiler;

// A parent trait with placeholders (spec 11.3.3, 11.3.4): its placeholders are placeholders of the child trait too. The child can fix one with
// 'with' (trait Countdowns : Sequence with (Item is u32)): inside the child the name is that type, and its classes do not write it. A
// placeholder the child does not fix stays open: the child gets 'placeholder Item' of its own and its header 'with (Item is Item)', so each copy
// of the child (made for the class that fixes it) names the copy of the parent with the same type. Declaring again a placeholder of the parent
// is a compile error. This runs on the tree, before the generic traits are registered (RegisterGenerics), parents first.
public sealed partial class CodeGen {
  void InheritPlaceholders(Node program) {
    var traitNodes = program.Children.Where(child => child.Kind == "Trait" && child.Text != null)
      .GroupBy(child => child.Text!).ToDictionary(group => group.Key, group => group.First());
    var done = new HashSet<Node>();
    void Visit(Node trait, HashSet<Node> path) {
      if (done.Contains(trait) || !path.Add(trait)) {
        return;   // a cycle of traits is reported by RegisterTraits
      }
      var baseType = trait.Children.FirstOrDefault(child => child.Kind == "Bases")?.Children.FirstOrDefault();
      if (baseType is { Kind: "Type" } && baseType.Text != null && traitNodes.TryGetValue(baseType.Text, out var parent)) {
        Visit(parent, path);
        var inherited = PlaceholdersOf(parent);
        if (inherited.Count > 0) {
          var body = trait.Children.First(child => child.Kind == "Block");
          foreach (var own in PlaceholdersOf(trait).Where(own => inherited.Any(p => p.Text == own.Text))) {
            throw Error($"'{own.Text}' is already a placeholder of the parent trait {parent.Text}: the child has it, do not declare it again (spec 11.3.4)", own);
          }
          var with = baseType.Children.FirstOrDefault(child => child.Kind == "With");
          foreach (var bind in with?.Children ?? new List<Node>()) {
            if (!inherited.Any(p => p.Text == bind.Text)) {
              throw Error($"'{bind.Text}' is not a placeholder of {parent.Text}", bind);
            }
          }
          if (with == null) {
            with = Synthetic("With", baseType);
            baseType.Add(with);
          }
          int at = 0;
          foreach (var placeholder in inherited) {
            if (with.Children.FirstOrDefault(bind => bind.Text == placeholder.Text) is Node fixedBind) {
              SubstituteTypeName(body, placeholder.Text!, fixedBind.Children[0]);   // fixed by the child: the type, inside the child
              continue;
            }
            // left open: a placeholder of the child, passed on to the parent with the type its classes give
            body.Children.Insert(at++, Synthetic("Placeholder", placeholder, placeholder.Text));
            with.Add(Synthetic("Bind", placeholder, placeholder.Text).Add(Synthetic("Type", placeholder, placeholder.Text)));
          }
        }
      }
      path.Remove(trait);
      done.Add(trait);
    }
    foreach (var trait in traitNodes.Values) {
      Visit(trait, new HashSet<Node>());
    }
  }

  // the type name 'name' (a plain Type node) becomes a copy of 'type' everywhere in the tree
  static void SubstituteTypeName(Node node, string name, Node type) {
    for (int index = 0; index < node.Children.Count; index++) {
      var child = node.Children[index];
      if (child is { Kind: "Type", Children.Count: 0 } && child.Text == name) {
        node.Children[index] = CopyTree(type);
        continue;
      }
      SubstituteTypeName(child, name, type);
    }
  }
}
