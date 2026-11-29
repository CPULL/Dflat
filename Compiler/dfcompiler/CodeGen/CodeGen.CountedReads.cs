using dfparser;

namespace dfcompiler;

// H16 (spec 12.7): a field held on the heap (a string, an object, an array, a collection, a function value, a struct or a tuple that owns
// such parts) of a counted object can be freed by a write of another runnable while it is read. Outside enforce, a chain that starts with
// such a field of a counted object (n.name, n.pet.age, n.items[0], n.pet.bark()) runs under the lock of the object; what comes out is a
// copy when it is a value held on the heap, so nothing of the object is used after the lock is let go. Inside enforce n { } the lock is
// held: the chain reads directly. The thread that holds the lock already reads at once (df_rc_read_lock). Plain values need no lock.
public sealed partial class CodeGen {
  bool readingUnderObjectLock;   // the code of a chain already under the lock of its counted object
  readonly HashSet<Node> countedHeapCopies = new(ReferenceEqualityComparer.Instance);   // the values of declarations that are such copies

  // Dog d = n.pet, arr<i32> a = n.items with a counted n, outside enforce: the value is a copy, so the variable owns it. Decided before the
  // scope is compiled (the drops), from the chain: a counted root (a variable around, or one declared earlier in the block) and a heap field
  void NoteCountedHeapCopies(List<Node> statements, Scope scope) {
    if (LibraryCode) {
      return;
    }
    var countedHere = new Dictionary<string, Node>();
    foreach (var statement in statements) {
      if (statement.Kind == "Decl" && statement.Text != null && IsCountedDecl(statement)) {
        countedHere[statement.Text] = statement;
        continue;
      }
      if (statement.Kind != "Decl" || statement.Children.FirstOrDefault(c => c.Kind == "Init") is not { } init) {
        continue;
      }
      var value = init.Children[0];
      var node = value;
      Node? hop = null;
      while (node.Kind is "Member" or "Index" && node.Children.Count >= 1) {
        hop = node;
        node = node.Children[0];
      }
      if (node.Kind != "Name" || hop is not { Kind: "Member" }) {
        continue;
      }
      string? rootType = null;
      if (scope.Find(node.Text!) is { IsCounted: true } outer) {
        if (heldLocks.Contains(outer.CName)) {
          continue;   // inside enforce of it: read directly
        }
        rootType = outer.Type;
      } else if (countedHere.TryGetValue(node.Text!, out var declared)
                 && declared.Children.FirstOrDefault(c => TypeNodeKinds.Contains(c.Kind)) is { } typeNode && TryResolveType(typeNode) is string declaredType) {
        rootType = declaredType.StartsWith('@') ? declaredType[1..] : declaredType;
      }
      if (rootType != null && IsClass(rootType) && FindField(ObjInfo(rootType), hop.Text!) is { IsStatic: false, HasAccessors: false, IsCounted: false, IsWeak: false } field
          && HeapFieldType(field.Type)) {
        countedHeapCopies.Add(value);
      }
    }
  }

  HashSet<string>? countedFieldNames;
  int countedFieldClasses = -1;   // the classes seen when the names were collected: a generic instance made later adds its fields
  HashSet<string> CountedFieldNames() {
    if (countedFieldNames == null || countedFieldClasses != classes.Count + traits.Count) {
      countedFieldClasses = classes.Count + traits.Count;
      countedFieldNames = classes.Values.Concat(traits.Values).SelectMany(c => c.Fields).Where(f => f.IsCounted && !f.IsStatic).Select(f => f.Name).ToHashSet();
    }
    return countedFieldNames;
  }

  // a field read through the counted object needs the lock: its value lives on the heap
  bool HeapFieldType(string type) =>
    type is "string" or "string?" || IsClass(type) || IsArr(type) || IsFunType(type) || StructHoldsObjects(type) || TupleHoldsArrays(type);

  // the counted object a chain starts from, when its first step is a heap field of it (null: not such a chain)
  CountedRefInfo? CountedHeapChainRoot(Node n, Scope scope) {
    var hops = new List<Node>();
    var node = n;
    while (true) {
      hops.Add(node);
      if (node.Kind is "Member" or "Index" or "Paren" && node.Children.Count >= 1) {
        node = node.Children[0];
      } else if (node.Kind == "Call" && node.Children.Count > 0 && node.Children[0] is { Kind: "Member" } callee && callee.Children.Count == 1) {
        hops.Add(callee);
        node = callee.Children[0];
      } else {
        break;
      }
    }
    hops.Add(node);
    // from the bottom: the first counted receiver whose next step is a heap field of its object
    for (int index = hops.Count - 1; index >= 1; index--) {
      var root = hops[index];
      var hop = hops[index - 1];
      if (hop is not { Kind: "Member" } || hop.Children.Count != 1 || hop.Children[0] != root || root.Kind is not ("Name" or "Member" or "Index")) {
        continue;
      }
      if (root is { Kind: "Name" } && scope.Find(root.Text!) is not { IsCounted: true }) {
        continue;   // a plain variable, a class name, a global: not a counted object
      }
      if (root is { Kind: "Member" } && !CountedFieldNames().Contains(root.Text!)) {
        continue;   // k.boss: only a field declared counted somewhere can be one (cheap test before CountedRef)
      }
      if (root is { Kind: "Index" } && !(root.Children[0] is { Kind: "Name" } items && scope.Find(items.Text!) is VarInfo held && held.Type.Contains('@'))) {
        continue;   // team[0]: a collection of counted items held in a variable
      }
      CountedRefInfo? counted;
      try {
        counted = CountedRef(root, scope);
      } catch (CompileException) {
        counted = null;
      }
      if (counted is not CountedRefInfo found || IsCountedValueRef(found) || heldLocks.Contains(found.Code) || !IsClass(found.Type)) {
        continue;
      }
      if (FindField(ObjInfo(found.Type), hop.Text!) is { IsStatic: false, HasAccessors: false, IsCounted: false, IsWeak: false } field && HeapFieldType(field.Type)) {
        return found;
      }
    }
    return null;
  }

  // n.name, n.pet.age, n.items[0], n.pet.bark(): the chain under the lock of the counted object, a copy of what comes out when it is a
  // value held on the heap (null: not such a chain)
  Expr? CountedHeapChainRead(Node n, Scope scope, string? expected) {
    if (readingUnderObjectLock || LibraryCode || n.Kind is not ("Member" or "Index" or "Call") || CountedHeapChainRoot(n, scope) is not CountedRefInfo counted) {
      return null;
    }
    string block = NewTemp();
    string taken = NewTemp();
    string release = "rl_rel_" + NewTemp();
    string outer = Handler;
    string? saved = handlerOverride;
    handlerOverride = release;
    readingUnderObjectLock = true;
    Expr e;
    try {
      e = ExprOf(n, scope, expected);
    } finally {
      readingUnderObjectLock = false;
      handlerOverride = saved;
    }
    string enter = $"df_rc* {block} = {counted.Code}; bool {taken} = df_rc_read_lock({block}); "
      + $"if (0) {{ {release}: if ({taken}) {{ df_rc_unlock({block}); }} goto {outer}; }} ";
    string leave = $"if ({taken}) {{ df_rc_unlock({block}); }} ";
    if (e.Type == "void") {
      return e with { Code = $"({{ {enter}{e.Code}; {leave}}})" };
    }
    string value = e.Code;
    bool fresh = e.Fresh;
    if (!e.Fresh && HeapFieldType(e.Type)) {
      // the value leaves the lock: a copy of its own (spec 12.7, 12.6)
      if (IsClass(e.Type) && !IsTraitType(e.Type) && NotClonableReason(ObjInfo(e.Type)) is string reason) {
        throw Error($"this field of a counted object is read outside enforce, so it comes out as a copy, and {DisplayName(e.Type)} cannot be cloned: {reason}; "
          + $"read it inside enforce {counted.Name} {{ }} (spec 12.7)", n);
      }
      cloneUsed = true;
      value = IsFunType(e.Type) ? $"df_fn_retain({e.Code})" : CloneValue(e.Code, e.Type, n);
      fresh = true;
    }
    string temp = NewTemp();
    return e with { Code = $"({{ {enter}{CType(e.Type)} {temp} = {value}; {leave}{temp}; }})", Fresh = fresh };
  }
}
