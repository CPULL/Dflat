using dfparser;

namespace dfcompiler;

// Field groups (spec 11.1.4.1): pos { r32 x, r32 y } in a class is the fields "pos.x" and "pos.y". Before anything else the tree is
// lowered: the FieldGroup nodes become their Decl nodes, s.pos.x becomes the member "pos.x" of s (pos.x inside the class the name
// "pos.x"), s.pos = value becomes the multiple assignment s.pos.x, s.pos.y = value, and s.pos read as a value becomes the tuple
// (s.pos.x, s.pos.y).
public sealed partial class CodeGen {
  readonly Dictionary<string, List<string>?> groupFields = new();   // group name -> its fields; null when two classes disagree
  // the lowering goes by the name alone: s.size is lowered for the group size of some class even when s is a struct with a plain field
  // size. Each lowered node keeps the original, and the code of the function puts it back when the receiver turns out to be a value
  // without that group (GroupLoweredWrongly)
  readonly Dictionary<Node, (Node Original, Node? Receiver, string Group, List<string> Fields)> groupOriginals = new();
  // the group names that are also a plain member of a class (a field, a property, a method, a parameter of the primary constructor) or
  // a field of a struct: x.name is put back when the type of x has no such group, whatever the receiver (GroupLoweredWrongly)
  readonly HashSet<string> sharedGroupNames = new();

  void LowerFieldGroups(Node program) {
    var ownGroups = new Dictionary<Node, Dictionary<string, List<string>>>();
    var memberNames = new Dictionary<string, string>();   // the plain fields, methods and parameters of every class -> the class
    foreach (var type in program.Children.Where(statement => statement.Kind is "Class" or "Trait")) {
      var body = type.Children.FirstOrDefault(child => child.Kind == "Block");
      if (body == null) {
        continue;
      }
      var groups = new Dictionary<string, List<string>>();
      for (int i = 0; i < body.Children.Count; i++) {
        var member = body.Children[i];
        if (member.Kind != "FieldGroup") {
          if (member.Text != null) {
            memberNames.TryAdd(member.Text, type.Text!);
          }
          continue;
        }
        var mods = member.Children.FirstOrDefault(child => child.Kind == "Mods");
        if (groups.ContainsKey(member.Text!)) {
          throw Error($"the field group '{member.Text}' is declared twice", member);
        }
        var decls = member.Children.Where(child => child.Kind == "Decl").ToList();
        var names = decls.Select(decl => decl.Text![(member.Text!.Length + 1)..]).ToList();
        if (names.Distinct().Count() != names.Count) {
          throw Error($"the field group '{member.Text}' has the same field twice", member);
        }
        foreach (var decl in decls) {
          if (mods != null) {
            decl.Children.Insert(0, Synthetic("Mods", mods, mods.Text));
          }
        }
        body.Children.RemoveAt(i);
        body.Children.InsertRange(i, decls);
        i += decls.Count - 1;
        groups[member.Text!] = names;
        groupFields[member.Text!] = groupFields.TryGetValue(member.Text!, out var other) && (other == null || !other.SequenceEqual(names)) ? null : names;
      }
      foreach (var p in type.Children.Where(child => child.Kind == "PrimaryCtor").SelectMany(ps => ps.Children)) {
        if (p.Text != null) {
          memberNames.TryAdd(p.Text, type.Text!);
        }
      }
      if (groups.Count > 0) {
        ownGroups[type] = groups;
      }
    }
    if (groupFields.Count == 0) {
      return;
    }
    // a group name can also be a plain member of another class or a field of a struct: the lowering goes by the name, and the type of
    // the receiver decides later (GroupLoweredWrongly)
    foreach (var name in memberNames.Keys.Where(groupFields.ContainsKey)) {
      sharedGroupNames.Add(name);
    }
    foreach (var structNode in program.Children.Where(statement => statement.Kind == "Struct")) {
      foreach (var field in structNode.Children.FirstOrDefault(child => child.Kind == "Block")?.Children ?? new List<Node>()) {
        if (field.Text != null && groupFields.ContainsKey(field.Text)) {
          sharedGroupNames.Add(field.Text);
        }
      }
    }
    // a trait's groups are seen by its own code, by its sub-traits and by the classes that implement it (spec 11.1.4.1)
    var traitNodes = program.Children.Where(statement => statement.Kind == "Trait" && statement.Text != null)
      .GroupBy(statement => statement.Text!).ToDictionary(group => group.Key, group => group.First());
    Dictionary<string, List<string>> Visible(Node type, HashSet<Node> seen) {
      var all = ownGroups.TryGetValue(type, out var mine) ? new Dictionary<string, List<string>>(mine) : new Dictionary<string, List<string>>();
      foreach (var baseType in type.Children.FirstOrDefault(child => child.Kind == "Bases")?.Children ?? new List<Node>()) {
        if (baseType.Text != null && traitNodes.TryGetValue(baseType.Text, out var trait) && seen.Add(trait)) {
          foreach (var (name, fields) in Visible(trait, seen)) {
            all.TryAdd(name, fields);
          }
        }
      }
      return all;
    }
    foreach (var statement in program.Children) {
      var visible = statement.Kind is "Class" or "Trait" ? Visible(statement, new HashSet<Node> { statement }) : null;
      LowerGroups(statement, visible is { Count: > 0 } ? visible : null);
    }
  }

  void LowerGroups(Node node, Dictionary<string, List<string>>? own) {
    if (node.Kind == "Call" && node.Children.Count > 0 && node.Children[0] is { Kind: "Member" or "SafeMember" } callee) {
      // x.size(): a method, never a group (a group is not called); its receiver and the arguments are lowered
      foreach (var child in callee.Children) {
        LowerGroups(child, own);
      }
      foreach (var child in node.Children.Skip(1)) {
        LowerGroups(child, own);
      }
      return;
    }
    if (node.Kind == "Assign" && node.Text == "=" && node.Children.Count == 2 && GroupOf(node.Children[0], own) is { } target) {
      LowerGroups(node.Children[1], own);
      groupOriginals[node] = (CopyTree(node), target.Receiver, node.Children[0].Text!, target.Fields);
      AssignGroup(node, target.Receiver, target.Fields, own);
      return;
    }
    if (node.Kind is "Member" or "SafeMember" && node.Children.Count == 1) {
      var inner = node.Children[0];
      if (inner.Kind is "Member" or "SafeMember" && inner.Children.Count == 1 && groupFields.TryGetValue(inner.Text!, out var fields)
          && (fields == null || fields.Contains(node.Text!))) {
        // s.pos.x: the member "pos.x" of s
        if (fields != null) {
          groupOriginals[node] = (CopyTree(node), inner.Children[0], inner.Text!, fields);
        }
        node.Kind = inner.Kind;
        node.Text = inner.Text + "." + node.Text;
        node.Children[0] = inner.Children[0];
      } else if (inner.Kind == "Name" && own != null && own.TryGetValue(inner.Text!, out var ownFields) && ownFields.Contains(node.Text!)) {
        // pos.x inside the class: the field "pos.x"
        node.Kind = "Name";
        node.Text = inner.Text + "." + node.Text;
        node.Children.Clear();
        return;
      }
    }
    if (GroupOf(node, own) is { } read) {
      // the group as a value: a tuple of its fields
      var receiver = read.Receiver;
      string group = node.Text!;
      groupOriginals[node] = (CopyTree(node), receiver, group, read.Fields);
      node.Kind = "Tuple";
      node.Text = "group:" + string.Join(",", read.Fields);   // the names of the tuple (TupleLiteral)
      node.Children.Clear();
      foreach (string field in read.Fields) {
        node.Children.Add(FieldOfGroup(receiver, group, field, node));
      }
    }
    foreach (var child in node.Children) {
      LowerGroups(child, own);
    }
  }

  // s.pos or, inside the class, pos: the receiver (null for the class's own) and the fields of the group
  (Node? Receiver, List<string> Fields)? GroupOf(Node node, Dictionary<string, List<string>>? own) {
    if (node.Kind == "Member" && node.Children.Count == 1 && groupFields.TryGetValue(node.Text!, out var fields)) {
      if (fields == null) {
        throw Error($"'{node.Text}' is a field group of several classes with different fields: use its fields one by one", node);
      }
      return (node.Children[0], fields);
    }
    if (node.Kind == "Name" && own != null && own.TryGetValue(node.Text!, out var ownFields)) {
      return (null, ownFields);
    }
    return null;
  }

  // a node lowered for a field group whose receiver is a value without that group (a struct with a plain field of the same name, an
  // object of a class without it): it becomes its original again. Only a receiver made of names and members is looked at: its type is
  // found without compiling anything; any other receiver keeps the group
  void GroupLoweredWrongly(Node n, Scope scope) {
    if (!groupOriginals.TryGetValue(n, out var lowered) || lowered.Receiver == null) {
      return;
    }
    bool shared = sharedGroupNames.Contains(lowered.Group);
    string? type = IsSimpleReceiver(lowered.Receiver) ? ProbeType(lowered.Receiver, scope) : null;
    if (type == null && shared) {
      // fonts[0].size, make().size, a name ProbeType does not know: the receiver is compiled once more only for its type (as var x = ...
      // infers it first); its code is not used here
      type = ExprOf(CopyTree(lowered.Receiver), scope).Type;
    }
    type = type?.TrimStart('&', '@', '%').TrimEnd('?');
    if (type == null || IsClass(type) && FindField(ObjInfo(type), lowered.Group + "." + lowered.Fields[0]) != null) {
      return;
    }
    groupOriginals.Remove(n);
    n.Kind = lowered.Original.Kind;
    n.Text = lowered.Original.Text;
    n.Children.Clear();
    n.Children.AddRange(lowered.Original.Children);
  }

  // the nodes of a statement, assignment targets included (they are not compiled through ExprOf); a name declared deeper in the statement
  // is not known here (no type: nothing changes), its own statement looks again
  void GroupsLoweredWrongly(Node statement, Scope scope) {
    if (groupOriginals.Count == 0) {
      return;
    }
    GroupLoweredWrongly(statement, scope);
    foreach (var child in statement.Children.ToList()) {
      if (child.Kind is not ("Lambda" or "Fun")) {
        GroupsLoweredWrongly(child, scope);
      }
    }
  }

  // the type of a name or of a chain of members, from the declarations only; null when it is not known that way
  string? ProbeType(Node node, Scope scope) {
    if (node.Kind == "Name") {
      if (node.Text == "this") {
        return currentClass?.Name;
      }
      if (scope.Find(node.Text!) is VarInfo found) {
        return found.Type;
      }
      return currentClass != null ? FindField(currentClass, node.Text!)?.Type : null;
    }
    if (node.Kind == "Member" && node.Children.Count == 1 && ProbeType(node.Children[0], scope)?.TrimEnd('?') is string owner) {
      if (IsClass(owner)) {
        return FindField(ObjInfo(owner), node.Text!)?.Type;
      }
      if (IsStruct(owner)) {
        return structs[owner].Fields.FirstOrDefault(field => field.Name == node.Text)?.Type;
      }
    }
    return null;
  }

  static Node FieldOfGroup(Node? receiver, string group, string field, Node at) {
    return receiver == null
      ? Synthetic("Name", at, group + "." + field)
      : Synthetic("Member", at, group + "." + field).Add(CopyTree(receiver));
  }

  int groupReceivers;

  // s.pos = (a, b) (also another group, already a tuple): s.pos.x, s.pos.y = a, b. A tuple variable p: s.pos.x, s.pos.y = p.x, p.y,
  // by the names of the fields, until tuples can be indexed.
  // Any other receiver (f().pos, boxes[i].pos) is evaluated once: the fields are written through a holder, a third child GroupReceiver
  // of the MultiAssign that EmitMultiAssign evaluates first (H4)
  void AssignGroup(Node assign, Node? receiver, List<string> fields, Dictionary<string, List<string>>? own) {
    string group = assign.Children[0].Text!;
    Node? heldReceiver = null;
    if (receiver != null && !IsSimpleReceiver(receiver)) {
      heldReceiver = Synthetic("GroupReceiver", receiver, "__gr" + ++groupReceivers).Add(receiver);
      receiver = Synthetic("Name", receiver, heldReceiver.Text!);
    }
    var value = assign.Children[1];
    if (value.Kind == "Tuple" && value.Children.Count != fields.Count) {
      throw Error($"the field group '{group}' has {fields.Count} fields, the tuple {value.Children.Count} items", assign);
    }
    var targets = Synthetic("Targets", assign);
    foreach (string field in fields) {
      targets.Add(FieldOfGroup(receiver, group, field, assign));
    }
    var values = Synthetic("Values", assign);
    if (value.Kind == "Tuple") {
      values.Children.AddRange(value.Children);
    } else {
      // a struct (spec 11.1.5.8) is assigned field by field in order; a tuple variable by the names of the fields. The type is known only
      // when the assignment is compiled (EmitMultiAssign)
      values.Add(Synthetic("GroupValue", value, string.Join(",", fields)).Add(value));
    }
    assign.Kind = "MultiAssign";
    assign.Text = null;
    assign.Children.Clear();
    assign.Children.Add(targets);
    assign.Children.Add(values);
    if (heldReceiver != null) {
      assign.Children.Add(heldReceiver);
    }
  }

  // a receiver that can be written again without running anything twice: a name, this, or members of them
  static bool IsSimpleReceiver(Node node) {
    return node.Kind == "Name" || node.Kind == "Member" && node.Children.Count == 1 && IsSimpleReceiver(node.Children[0]);
  }

  static Node CopyTree(Node node) {
    var copy = Synthetic(node.Kind, node, node.Text);
    copy.Qualified = node.Qualified;
    foreach (var child in node.Children) {
      copy.Add(CopyTree(child));
    }
    return copy;
  }
}
