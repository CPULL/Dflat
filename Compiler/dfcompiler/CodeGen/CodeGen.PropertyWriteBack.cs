using System.Text;
using dfparser;

namespace dfcompiler;

// The writes of a property that cannot go through its W: directly (H3, spec 11.1.4): &obj.prop given to a & parameter works on a copy
// that is written back through W: at the end of the statement:
//   f(&b.value)        ->  var __pw1 = b.value; f(&__pw1); b.value = __pw1
// The receiver is a name or a chain of fields (it is read again for the write-back); an exception in the statement skips the write-back.
public sealed partial class CodeGen {
  int propertyWriteBacks;

  // a target that is a property with R: and W:, on a receiver that can be read twice
  bool IsWriteBackProperty(Node target, Scope scope) {
    if (target.Kind == "Name" && scope.Find(target.Text!) == null && currentClass != null) {
      return FindField(currentClass, target.Text!) is { HasAccessors: true, CanRead: true, CanWrite: true };
    }
    if (target.Kind != "Member" || target.Children.Count != 1 || !PlainChain(target.Children[0])) {
      return false;
    }
    string? owner = TryExprType(target.Children[0], scope);
    return owner != null && IsClass(owner) && classes.TryGetValue(owner, out var cls)
      && FindField(cls, target.Text!) is { HasAccessors: true, CanRead: true, CanWrite: true, IsStatic: false };
  }

  static bool PlainChain(Node node) => node.Kind is "Name" or "This" || node.Kind == "Member" && node.Children.Count == 1 && PlainChain(node.Children[0]);

  // true when the statement was emitted with its copies and write-backs
  bool EmitPropertyWriteBack(Node s, StringBuilder sb, Scope scope, int indent) {
    if (s.Kind is not ("ExprStmt" or "Decl" or "Assign") || LibraryCode) {
      return false;
    }
    // &obj.prop arguments: a copy for the statement, written back after it
    var found = new List<(Node Holder, int Index, Node Target)>();
    void Find(Node node) {
      for (int i = 0; i < node.Children.Count; i++) {
        var child = node.Children[i];
        if (child.Kind == "WritableAddressOf" && child.Children.Count == 1 && IsWriteBackProperty(child.Children[0], scope)) {
          found.Add((child, 0, child.Children[0]));
        } else if (child.Kind is not ("Lambda" or "Fun")) {
          Find(child);
        }
      }
    }
    Find(s);
    if (found.Count == 0) {
      return false;
    }
    var backs = new List<Node>();
    foreach (var (holder, index, target) in found) {
      string held = "__pw" + ++propertyWriteBacks;
      EmitStmt(Synthetic("Decl", s, held).Add(Synthetic("Type", s, "var")).Add(Synthetic("Init", s).Add(CloneNode(target))), sb, scope, indent);
      holder.Children[index] = Synthetic("Name", target, held);
      backs.Add(Synthetic("Assign", s, "=").Add(CloneNode(target)).Add(Synthetic("Name", s, held)));
    }
    EmitStmt(s, sb, scope, indent);
    foreach (var back in backs) {
      EmitStmt(back, sb, scope, indent);
    }
    return true;
  }
}
