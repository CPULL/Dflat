using dfparser;

namespace dfcompiler;

// atEnd after a statement (spec 14.2, form 3): S atEnd { B } becomes a block of its own
//   { T x (each local of S that B uses, declared here); atEnd { B }; S, where those declarations are assignments }
// so B sees the union of the scopes of S (a branch that was not taken leaves its zero value), runs once when the statement is left on any
// way out (the end, return, break, jump, a raise), after the atEnd blocks inside S, and keeps alive only the variables it uses.
// var x = e: the hoisted declaration takes the type of e, worked out when the scope of the new block is prepared (ResolveAtEndVarTypes);
// a declaration without a value becomes x = <the zero value of its type> each time it is reached.
public sealed partial class CodeGen {
  static readonly HashSet<string> OwnTrailingAtEnd = new() { "Fun", "Class", "Constructor", "Trait", "Struct", "Lambda" };   // forms 2, 4, 5
  readonly Dictionary<Node, (Node Statement, Node Assign)> atEndVarOrigins = new(ReferenceEqualityComparer.Instance);   // var x = e moved out

  void LowerTrailingAtEnds(Node node) {
    for (int index = 0; index < node.Children.Count; index++) {
      var child = node.Children[index];
      LowerTrailingAtEnds(child);
      if (OwnTrailingAtEnd.Contains(child.Kind) || child.Kind is "AtEnd" or "AtEndOf" or "Catch"
          || !child.Children.Any(part => part is { Kind: "AtEnd", Text: "trailing" })) {
        continue;
      }
      node.Children[index] = StatementWithAtEnd(child);
    }
  }

  Node? atEndStatement;   // the statement whose locals are moved out (StatementWithAtEnd)

  Node StatementWithAtEnd(Node statement) {
    atEndStatement = statement;
    var trailing = statement.Children.Where(part => part is { Kind: "AtEnd", Text: "trailing" }).ToList();
    statement.Children.RemoveAll(part => trailing.Contains(part));
    var used = new HashSet<string>();
    foreach (var atEnd in trailing) {
      CollectNames(atEnd, used);
    }
    // the declarations of S that the atEnd uses, at any depth (not inside a function or a class written in S)
    var declared = new Dictionary<string, (Node Decl, string Type)>();
    var outer = new List<Node>();
    void Visit(Node parent, Node? holder) {
      for (int index = 0; index < parent.Children.Count; index++) {
        var node = parent.Children[index];
        if (OwnTrailingAtEnd.Contains(node.Kind)) {
          continue;
        }
        if (node.Kind == "Decl" && node.Text != null && used.Contains(node.Text) && parent.Kind != "Params") {
          // a target of a multiple assignment (parent Targets, holder the MultiAssign): its place among the targets
          var multi = parent.Kind == "Targets" && holder?.Kind == "MultiAssign" ? (holder, index) : ((Node, int)?)null;
          parent.Children[index] = HoistedForAtEnd(node, parent.Kind == "Targets", declared, outer, multi);
          continue;
        }
        Visit(node, parent);
      }
    }
    Visit(statement, null);
    var block = Synthetic("Block", statement);
    foreach (var decl in outer) {
      block.Add(decl);
    }
    foreach (var atEnd in trailing) {
      block.Add(Synthetic("AtEnd", atEnd).Add(atEnd.Children[0]));   // a standalone atEnd of the new block: it runs when the block ends
    }
    return block.Add(statement);
  }

  // Dog d = Dog("x") inside S, used by the atEnd: Dog d is declared before S, and the declaration becomes d = Dog("x")
  Node HoistedForAtEnd(Node decl, bool target, Dictionary<string, (Node Decl, string Type)> declared, List<Node> outer, (Node Assign, int Index)? multi = null) {
    string name = decl.Text!;
    var typeNode = decl.Children.FirstOrDefault(child => TypeNodeKinds.Contains(child.Kind));
    bool isVar = typeNode is { Kind: "Type", Text: "var" };
    if (typeNode == null || isVar && (target ? multi == null : decl.Children.FirstOrDefault(child => child.Kind == "Init") == null)) {
      throw NotSupported($"'{name}' is used by the atEnd of its statement and declared with var {(target ? "among several targets" : "without a value")}: write its type (14.2)", decl);
    }
    if (decl.Children.Any(child => child.Kind is "AtEndOf" or "Size")) {
      throw NotSupported($"'{name}' is used by the atEnd of its statement and has its own atEnd or a size (14.2)", decl);
    }
    if (decl.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("const") == true) {
      throw NotSupported($"the const '{name}' used by the atEnd of its statement (14.2)", decl);
    }
    bool weak = decl.Children.Any(child => child.Kind is "Weak" or "WeakInit");
    if (decl.Children.Any(child => child.Kind == "ReadWrite") && !IsCountedDecl(decl) && !weak) {
      throw NotSupported($"the read/write reference '{name}' used by the atEnd of its statement (14.2)", decl);
    }
    var markers = decl.Children.Where(child => child.Kind is not ("Init" or "WeakInit")).ToList();
    static string Shape(Node n) => n.Kind + ":" + n.Text + "(" + string.Join(",", n.Children.Select(Shape)) + ")";
    string shape = string.Join(" ", markers.Where(child => child.Kind != "Mods").Select(Shape));   // the type and its markers
    if (isVar) {
      shape = "var";   // var x = e twice: the types are compared once they are known (ResolveAtEndVarTypes)
    }
    if (declared.TryGetValue(name, out var first)) {
      if (first.Type != shape) {
        throw Error($"'{name}' is declared with two types in a statement that has an atEnd (spec 14.2)", decl);
      }
    } else {
      var hoisted = Synthetic("Decl", decl, name);
      foreach (var child in markers) {
        hoisted.Add(child);
      }
      if (isVar && multi is var (multiAssign, part)) {
        // var a, var b = two(): the type of its part of the value; var a, var b = x, y: the type of its own value
        var values = multiAssign.Children[1].Children;
        hoisted.Add(values.Count == 1 ? Synthetic("TypeFrom", decl, "part" + part).Add(values[0]) : Synthetic("TypeFrom", decl).Add(values[part]));
      } else if (isVar) {
        hoisted.Add(Synthetic("TypeFrom", decl).Add(decl.Children.First(child => child.Kind == "Init").Children[0]));   // var x = e: the type of e
      }
      if (weak) {
        hoisted.Add(Synthetic("WeakInit", decl, "default").Add(Synthetic("Null", decl)));   // null until the statement sets it (spec 12.7)
      }
      declared[name] = (hoisted, shape);
      outer.Add(hoisted);
    }
    if (target) {
      if (isVar && multi is var (origin, _) && !atEndVarOrigins.ContainsKey(declared[name].Decl)) {
        atEndVarOrigins[declared[name].Decl] = (atEndStatement!, origin);   // where the value is: its type needs the locals around it
      }
      return Synthetic("Name", decl, name);   // a, d = f(): d is the variable declared before the statement
    }
    var init = decl.Children.FirstOrDefault(child => child.Kind is "Init" or "WeakInit");
    Node value;
    if (init is { Kind: "WeakInit", Text: "default" }) {
      value = Synthetic("Null", decl);
    } else if (init != null) {
      value = init.Children[0];
    } else if (IsClassTypeNode(typeNode)) {
      value = Synthetic("Null", decl);   // Dog d: null each time the declaration is reached
    } else {
      value = Synthetic("ZeroOf", decl).Add(CopyTree(typeNode));   // i32 n, string s, vec<i32> v: the zero value of the type each time it is reached
    }
    var assigned = Synthetic("Assign", decl, "=").Add(Synthetic("Name", decl, name)).Add(value);
    if (isVar && declared[name].Decl.Children.Any(child => child.Kind == "TypeFrom") && !atEndVarOrigins.ContainsKey(declared[name].Decl)) {
      atEndVarOrigins[declared[name].Decl] = (atEndStatement!, assigned);   // where the value is: its type needs the locals around it
    }
    return assigned;
  }

  // the locals of the statement that the value of a moved var x = e can see: the loop variables and the declarations written before it
  // in the blocks on the way to it (best effort: a local whose type cannot be worked out is left out)
  void AddPathLocals(Node node, Node target, Scope typing) {
    if (node == target) {
      return;
    }
    if (node.Kind == "For" && node.Children.Count >= 2 && node.Children[0] is { Kind: "Var" or "WritableVar" } loopVar && loopVar.Text != null) {
      try {
        string? type = null;
        var source = node.Children[1];
        if (loopVar.Children.Count > 0 && loopVar.Children[0] is { Kind: not "Type" } or { Kind: "Type", Text: not "var" }) {
          type = ResolveType(loopVar.Children[0]);
        } else if (source.Kind == "In" && source.Children[0].Kind == "Range") {
          type = RangeType(source.Children[0], typing, node);
        } else if (source.Kind == "In") {
          type = IndexCollectionElem(TypingExpr(source.Children[0], typing).Type);
        }
        if (type != null) {
          typing.Vars[loopVar.Text] = new VarInfo(type, "", false);
        }
      } catch (CompileException) {
        // left out
      }
    }
    foreach (var child in node.Children) {
      if (HoldsNode(child, target)) {
        if (child.Kind == "Block") {
          foreach (var before in child.Children.TakeWhile(statement => !HoldsNode(statement, target)).Where(statement => statement.Kind == "Decl" && statement.Text != null)) {
            try {
              typing.Vars[before.Text!] = new VarInfo(TypeForHoist(before, typing), "", false);
            } catch (CompileException) {
              // left out
            }
          }
        }
        AddPathLocals(child, target, typing);
        return;
      }
    }
  }

  static bool HoldsNode(Node node, Node target) => node == target || node.Children.Any(child => HoldsNode(child, target));

  Expr TypingExpr(Node value, Scope scope) {
    bool wasTyping = typingOnly;
    string? saved = handlerOverride;
    handlerOverride ??= "df_hoist_typing";
    hoistTyping++;
    typingOnly = true;
    try {
      return ExprOf(value, scope);
    } finally {
      typingOnly = wasTyping;
      hoistTyping--;
      handlerOverride = saved;
    }
  }

  // the zero value of a declared type, for a declaration without a value moved out of its statement (an object or a nullable: null)
  Expr ZeroOfExpr(Node n, Scope scope) {
    string type = ResolveType(n.Children[0]);
    if (IsClass(type) || IsNullable(type) && !IsSetValue(type)) {
      return ExprOf(Synthetic("Null", n), scope, type);
    }
    return new Expr(ZeroValue(type), type);
  }

  // var x = e of a statement with an atEnd: the declaration before the statement takes the type of e, in the scope of the new block (the
  // locals declared inside the statement are not visible here: e that uses them needs the type written)
  void ResolveAtEndVarTypes(List<Node> statements, Scope parentScope) {
    Scope? typing = null;
    foreach (var decl in statements.Where(statement => statement.Kind == "Decl" && statement.Children.Any(child => child.Kind == "TypeFrom"))) {
      typing ??= new Scope(parentScope);
      var from = decl.Children.First(child => child.Kind == "TypeFrom");
      var inner = new Scope(typing);
      if (atEndVarOrigins.TryGetValue(decl, out var origin)) {
        AddPathLocals(origin.Statement, origin.Assign, inner);   // the loop variables and the earlier locals of the statement
      }
      string type;
      try {
        type = TypingExpr(from.Children[0], inner).Type;
      } catch (CompileException) {
        throw NotSupported($"'{decl.Text}' is used by the atEnd of its statement and declared with var from a value whose type is known only inside the statement: write its type (14.2)", decl);
      }
      int? part = from.Text is string partText && partText.StartsWith("part") ? int.Parse(partText[4..]) : null;
      bool readWrite = false;
      if (part is int index && (IsMulti(type) || IsTuple(type)) && TupleElems(type) is var elems && index < elems.Count) {
        type = elems[index].Type;   // var a, var b = two(): the type of its part
        // a &@T part of a call (fun &@i32, bool f()): a read/write usage (spec 12.7)
        readWrite = IsCountedType(type) && from.Children[0] is { Kind: "Call" } partCall && CalleesOf(partCall, true) is { Count: > 0 } partCallees
          && partCallees.All(f => f.WritableCounted.Contains(index));
      } else if (part != null) {
        throw Error($"'{decl.Text}': the value of this statement does not give one part for each target", decl);
      } else if (IsCountedType(type) || IsWeakType(type)) {
        readWrite = from.Children[0] is { Kind: "Call" } call && CalleesOf(call, true) is { Count: > 0 } callees && callees.All(f => f.RetWritable);   // fun &@T, fun &%T
      }
      if (type is "void" or "null" || IsMulti(type)) {
        throw NotSupported($"'{decl.Text}' is used by the atEnd of its statement and declared with var from {(type is "void" or "null" ? "a value without a type" : "a multiple value")}: write its type (14.2)", decl);
      }
      int at = decl.Children.FindIndex(child => child is { Kind: "Type", Text: "var" });
      if (IsCountedType(type) || IsWeakType(type)) {
        // var x = make() with fun @T make(), var w = k.recent() with fun %T: a counted or weak variable (spec 12.7, 13.1)
        bool weak = IsWeakType(type);
        readWrite |= IsWritablePart(type);
        type = type[1..];
        decl.Add(Synthetic(weak ? "Weak" : "Counted", decl));
        if (readWrite) {
          decl.Add(Synthetic("ReadWrite", decl));
        }
        if (weak) {
          decl.Add(Synthetic("WeakInit", decl, "default").Add(Synthetic("Null", decl)));   // null until the statement sets it (spec 12.7)
        }
      }
      decl.Children[at] = Synthetic("ResolvedType", decl, type);
      decl.Children.Remove(from);
      typing.Vars[decl.Text!] = new VarInfo(type, "", false);
    }
  }

  bool IsClassTypeNode(Node typeNode) => typeNode is { Kind: "Type", Children.Count: 0, Text: string text } && (classes.ContainsKey(text) || traits.ContainsKey(text));
}
