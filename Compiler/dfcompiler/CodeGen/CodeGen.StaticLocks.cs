using System.Text;
using dfparser;

namespace dfcompiler;

// [15] G7 (spec 20, decided by the user 2026-11-28): with threads (import Root.Tasks), a static field of plain value type that the program
// writes has a lock; a static that is only read needs none. One lock for all of them (df_statics_lock), held only for the read or the write
// itself: a read copies the value under it; s = v and s op= v compute v first, then lock for the write (and the read of op=); s++ reads
// and writes under it. No call ever runs while it is held, so it cannot wait on another lock. A static is "written" when it is the target
// of =, op=, ++ / -- or & anywhere in the program (a local with the same name counts too: only an extra lock).
// A string static (spec 20.12): a write frees the old text under the lock, so a read copies the text under it (the reader owns its copy).
// A static that holds an object, an array, a collection, a function value or a struct / tuple that owns such parts (G7 left): it is locked
// when the program changes it (it is the root of a target of =, op=, ++ / --, &, ->, or the receiver of a method call). A statement that
// names it runs under the lock, released by a hidden atEnd (also at return, break and when an exception passes): the use is the statement,
// method calls included. A declaration that keeps a plain value reads it under the lock; one that may keep a borrow (an object, a string,
// an item) holds the lock to the end of its block. The lock is re-entrant (a call made under it takes it again at once) and is the only
// lock of the statics, so it cannot be taken in two orders; a blocking call under it is a level 1 warning, as inside enforce (spec 20.13).
public sealed partial class CodeGen {
  readonly HashSet<FieldInfo> lockedStatics = new();
  readonly HashSet<FieldInfo> lockedObjectStatics = new();   // statics of objects and collections that the program changes (G7)
  readonly HashSet<List<Node>> staticLockLists = new(ReferenceEqualityComparer.Instance);   // the statements of a locked block: not wrapped again
  bool insideStaticsLock;   // the code of a locked statement: its reads of locked statics are plain

  bool IsLockedStatic(FieldInfo field) => !insideStaticsLock && lockedStatics.Contains(field);

  void FindWrittenStatics(Node program) {
    if (!TasksMode) {
      return;
    }
    void Mark(Node target, ClassInfo? inside) {
      FieldInfo? field = null;
      if (target.Kind == "Member" && target.Children.Count == 1 && target.Children[0] is { Kind: "Name" } owner && classes.TryGetValue(owner.Text!, out var named)) {
        field = FindField(named, target.Text!);
      } else if (target.Kind == "Name" && inside != null) {
        field = FindField(inside, target.Text!);
      }
      if (field is { IsStatic: true, IsConst: false, HasAccessors: false, IsCounted: false, IsWeak: false, ImportedSymbol: null } && (IsPlainValueType(field.Type) || field.Type == "string")) {
        lockedStatics.Add(field);
      }
      MarkObject(target, inside);
    }
    // the static object or collection that a target, a moved value or the receiver of a call starts from
    void MarkObject(Node chain, ClassInfo? inside) {
      if (StaticAtRoot(chain, inside, null) is FieldInfo field && LockableObjectStatic(field)) {
        lockedObjectStatics.Add(field);
      }
    }
    void Visit(Node node, ClassInfo? inside) {
      if (node.Kind == "Class" && classes.TryGetValue(node.Text!, out var cls)) {
        inside = cls;
      }
      if (node.Kind == "Assign" && node.Children.Count > 0) {
        if (node.Children[0].Kind == "Targets") {
          node.Children[0].Children.ForEach(target => Mark(target, inside));
        } else {
          Mark(node.Children[0], inside);
        }
      } else if (node.Kind is "PreInc" or "PreDec" or "PostInc" or "PostDec" or "WritableAddressOf" && node.Children.Count > 0) {
        Mark(node.Children[0], inside);
      } else if (node.Kind == "Gift" && node.Children.Count > 0) {
        MarkObject(node.Children[0], inside);   // ->S.dog, ->S.items[0]
      } else if (node.Kind == "Call" && node.Children.Count > 0 && node.Children[0] is { Kind: "Member" or "SafeMember" } callee && callee.Children.Count > 0) {
        MarkObject(callee.Children[0], inside);   // S.items.add(x), S.dog.rename(...): a method can change it
      }
      foreach (var maybe in MaybeWrittenArgs(node)) {
        Mark(maybe, inside);   // f(S.count) where some f takes &: its & is known only when the call is compiled (CodeGen.ImpliedMarkers.cs)
      }
      foreach (var child in node.Children) {
        Visit(child, inside);
      }
    }
    Visit(program, null);
    if (lockedStatics.Count > 0 || lockedObjectStatics.Count > 0) {
      // one re-entrant lock for the static fields written by the program (spec 20.12, G7): its owner is the thread that holds it
      classGlobals.Append(@"#ifdef DF_TASKS
static df_mutex df_statics_m = DF_MUTEX_INIT;
static uintptr_t df_statics_owner = 0;
static int64_t df_statics_depth = 0;
static void df_slock(void) {
  uintptr_t me = (uintptr_t)&df_thread_mark;
  if (DF_ATOMIC_LOAD(df_statics_owner) == me) {
    df_statics_depth++;
    return;
  }
  df_mutex_lock(&df_statics_m);
  DF_ATOMIC_STORE(df_statics_owner, me);
  df_statics_depth = 1;
}
static void df_sunlock(void) {
  if (--df_statics_depth == 0) {
    DF_ATOMIC_STORE(df_statics_owner, (uintptr_t)0);
    df_mutex_unlock(&df_statics_m);
  }
}
#else
#define df_slock() ((void)0)
#define df_sunlock() ((void)0)
#endif
");
    }
  }

  // a static of an object, an array, a collection, a function value, or a struct or tuple that owns such parts
  bool LockableObjectStatic(FieldInfo field) =>
    field is { IsStatic: true, IsConst: false, HasAccessors: false, IsCounted: false, IsWeak: false, ImportedSymbol: null }
    && (IsClass(field.Type) || IsArr(field.Type) || IsFunType(field.Type) || StructHoldsObjects(field.Type) || TupleHoldsArrays(field.Type));

  // the static field a chain of members, items and calls starts from: Class.field, or a bare field name inside its class
  FieldInfo? StaticAtRoot(Node chain, ClassInfo? inside, Scope? scope) {
    while (true) {
      if (chain.Kind == "Member" && chain.Children.Count == 1 && chain.Children[0] is { Kind: "Name" } owner
          && (scope == null || scope.Find(owner.Text!) == null) && classes.TryGetValue(owner.Text!, out var named)
          && FindField(named, chain.Text!) is { IsStatic: true } found) {
        return found;
      }
      if (chain.Kind == "Name" && inside != null && (scope == null || scope.Find(chain.Text!) == null)) {
        return FindField(inside, chain.Text!) is { IsStatic: true } bare ? bare : null;
      }
      if (chain.Kind is "Member" or "SafeMember" or "Index" or "Paren" or "Copy" or "NotNull" && chain.Children.Count > 0) {
        chain = chain.Children[0];
        continue;
      }
      if (chain.Kind == "Call" && chain.Children.Count > 0 && chain.Children[0] is { Kind: "Member" or "SafeMember" } callee && callee.Children.Count > 0) {
        chain = callee.Children[0];
        continue;
      }
      return null;
    }
  }

  // a locked static object that a statement names, outside its blocks (each block locks its own statements) and its lambdas
  FieldInfo? NamedObjectStatic(Node node, Scope scope) {
    if (node.Kind is "Block" or "Lambda" or "Fun" or "Class") {
      return null;
    }
    if (node.Kind is "Member" or "Name" && StaticAtRoot(node, currentClass, scope) is FieldInfo field && lockedObjectStatics.Contains(field)) {
      return field;
    }
    foreach (var child in node.Children) {
      if (NamedObjectStatic(child, scope) is FieldInfo inner) {
        return inner;
      }
    }
    return null;
  }

  static bool ContainsBlocking(Node node) =>
    IsBlockingNode(node) || node.Kind is not ("Lambda" or "Fun") && node.Children.Any(ContainsBlocking);

  static Node StaticLockStmt(Node at, bool take) =>
    Synthetic("ExprStmt", at).Add(Synthetic("CValue", at, take ? "df_slock()" : "df_sunlock()").Add(Synthetic("Type", at, "void")));

  // the statements of a block, with the uses of the locked static objects under the lock (G7)
  List<Node> LockStaticUses(List<Node> statements, Scope scope, FrameKind kind) {
    if (lockedObjectStatics.Count == 0 || LibraryCode || staticLockLists.Contains(statements)) {
      return statements;
    }
    List<Node>? result = null;
    for (int index = 0; index < statements.Count; index++) {
      var statement = statements[index];
      if (statement.Kind is "AtEnd" or "Catch" or "Label" or "Block" || NamedObjectStatic(statement, scope) is not FieldInfo field) {
        result?.Add(statement);
        continue;
      }
      result ??= statements.Take(index).ToList();
      string name = field.Name;
      if (statement.Kind is "Decl" or "MultiAssign" && LockedValueDecl(statement, scope) is Node valueDecl) {
        result.Add(valueDecl);   // a plain value, read under the lock
        continue;
      }
      if (statement.Kind is "Decl" or "MultiAssign") {
        // the declaration may keep a borrow of the static: the lock is held to the end of the block (the catches stay with the block)
        var rest = statements.Skip(index).ToList();
        bool canHold = !(kind == FrameKind.Function && fn?.IsMain == true) && !rest.Any(r => r.Kind == "Label");
        if (!canHold && CopiedStaticDecl(statement) is Node copiedDecl) {
          result.Add(copiedDecl);   // the top level of the program: a borrow would outlive the lock, it gets a copy (spec 20.12)
          continue;
        }
        if (canHold) {
          var held = Synthetic("Block", statement).Add(StaticLockStmt(statement, true));
          held.Children.AddRange(rest.Where(r => r.Kind != "Catch"));
          held.Add(Synthetic("AtEnd", statement, "drop").Add(Synthetic("Block", statement).Add(StaticLockStmt(statement, false))));
          staticLockLists.Add(held.Children);
          if (rest.Any(ContainsBlocking)) {
            Warn($"a blocking call while the lock of the static {name} is held (it is lent to '{statement.Text ?? "a variable"}' until the end of the block): the threads that use the statics wait too (spec 20.12, 20.13)", statement, 1);
          }
          result.Add(held);
          result.AddRange(rest.Where(r => r.Kind == "Catch"));
          return result;
        }
      }
      // the statement is the use: under the lock, released at its end in any way
      if (kind == FrameKind.Function && (statement.Kind == "Return" || statement.Kind == "ExprStmt" && index == statements.Count - 1)) {
        statement = CopiedStaticResult(statement, scope);   // a lent result of a static would outlive the lock: the caller gets a copy (spec 20.12)
      }
      var locked = Synthetic("Block", statement).Add(StaticLockStmt(statement, true)).Add(statement);
      locked.Add(Synthetic("AtEnd", statement, "drop").Add(Synthetic("Block", statement).Add(StaticLockStmt(statement, false))));
      staticLockLists.Add(locked.Children);
      if (ContainsBlocking(statement)) {
        Warn($"a blocking call while the lock of the static {name} is held: the threads that use the statics wait too (spec 20.12, 20.13)", statement, 1);
      }
      result.Add(locked);
    }
    return result ?? statements;
  }

  // x! of a value that is not new: a borrow of the static becomes a copy the variable or the caller owns (spec 20.12)
  Node CopiedValue(Node value) => GuessOwner(value, null) || value.Kind is "Copy" or "Gift" ? value : Synthetic("Copy", value).Add(value);

  // Dog d = Registry.current where the lock cannot be held to the end of the block (the top level of the program, a block with labels):
  // the value is copied under the lock (null: not a declaration it can copy)
  Node? CopiedStaticDecl(Node statement) {
    if (statement.Kind == "Decl") {
      var init = statement.Children.FirstOrDefault(c => c.Kind is "Init" or "WeakInit");
      if (init is not { Kind: "Init" } || statement.Children.Any(c => c.Kind is "Counted" or "Weak")
          || statement.Children.FirstOrDefault(c => c.Kind == "Mods")?.Text?.Split(' ').Contains("const") == true) {
        return null;
      }
      var copy = Synthetic("Decl", statement, statement.Text);
      foreach (var child in statement.Children) {
        copy.Add(child == init ? Synthetic("Init", init, init.Text).Add(Synthetic("StaticLocked", init).Add(CopiedValue(init.Children[0]))) : child);
      }
      return copy;
    }
    if (statement.Children.Count != 2 || statement.Children[0].Children.Any(t => t.Kind != "Decl" || t.Children.Any(c => c.Kind is "Counted" or "Weak"))
        || statement.Children[1].Children.Count != statement.Children[0].Children.Count) {
      return null;
    }
    var values = Synthetic(statement.Children[1].Kind, statement.Children[1], statement.Children[1].Text);
    foreach (var value in statement.Children[1].Children) {
      values.Add(Synthetic("StaticLocked", value).Add(CopiedValue(value)));
    }
    return Synthetic("MultiAssign", statement, statement.Text).Add(statement.Children[0]).Add(values);
  }

  // return Registry.current (or the last expression) in a function whose result is lent: the caller gets a copy; plain values, results
  // written ->T and new values are left as they are
  Node CopiedStaticResult(Node statement, Scope scope) {
    if (currentFun is not FunSig f || f.DeclaresGift || f.Ret is "void" or "" || IsPlainValueType(f.Ret) || IsMulti(f.Ret)
        || statement.Children.Count != 1 || NamedObjectStatic(statement.Children[0], scope) == null) {
      return statement;
    }
    var value = statement.Children[0];
    var copied = CopiedValue(value);
    if (copied == value) {
      return statement;
    }
    return Synthetic(statement.Kind, statement, statement.Text).Add(copied);
  }

  // a declaration that keeps plain values: the same declaration, with each value read under the lock (null: it may keep a borrow)
  Node? LockedValueDecl(Node statement, Scope scope) {
    if (statement.Kind == "Decl") {
      var init = statement.Children.FirstOrDefault(c => c.Kind is "Init" or "WeakInit");
      if (init is not { Kind: "Init" } || statement.Children.FirstOrDefault(c => c.Kind == "Mods")?.Text?.Split(' ').Contains("const") == true) {
        return null;
      }
      string? type;
      try {
        type = TypeForHoist(statement, scope);
      } catch (CompileException) {
        return null;
      }
      if (type == null || !IsPlainValueType(type)) {
        return null;
      }
      var copy = Synthetic("Decl", statement, statement.Text);
      foreach (var child in statement.Children) {
        copy.Add(child == init ? Synthetic("Init", init, init.Text).Add(Synthetic("StaticLocked", init).Add(init.Children[0])) : child);
      }
      return copy;
    }
    // Pet a, i32 n = ...: only typed targets of plain values
    var targets = statement.Children[0].Children;
    if (targets.Any(t => t.Kind != "Decl")) {
      return null;
    }
    foreach (var target in targets) {
      if (target.Children.FirstOrDefault(child => TypeNodeKinds.Contains(child.Kind)) is not { } typeNode || typeNode.Text == "var"
          || TryResolveType(typeNode) is not string targetType || !IsPlainValueType(targetType)) {
        return null;
      }
    }
    var values = Synthetic(statement.Children[1].Kind, statement.Children[1], statement.Children[1].Text);
    foreach (var value in statement.Children[1].Children) {
      values.Add(Synthetic("StaticLocked", value).Add(value));
    }
    return Synthetic("MultiAssign", statement, statement.Text).Add(statement.Children[0]).Add(values);
  }

  // a value read under the lock of the statics; an exception inside releases it
  Expr StaticLockedExpr(Node n, Scope scope, string? expected) {
    string release = "sl_rel_" + NewTemp();
    string outer = Handler;
    string? saved = handlerOverride;
    handlerOverride = release;
    Expr e;
    try {
      e = ExprOf(n.Children[0], scope, expected);
    } finally {
      handlerOverride = saved;
    }
    string temp = NewTemp();
    string escape = $"if (0) {{ {release}: df_sunlock(); goto {outer}; }}";
    return e with { Code = $"({{ df_slock(); {escape} {CType(e.Type)} {temp} = {e.Code}; df_sunlock(); {temp}; }})" };
  }

  // the C of LockedStaticRead for a string: a copy the reader owns (StrNodeFresh)
  const string LockedStaticCopyStart = "({ df_slock(); df_string ";
  static bool IsLockedStaticCopy(string code) => code.StartsWith(LockedStaticCopyStart) && code.Contains("= df_str_dup(");

  // a read of a locked static: its value, copied under the lock (a string: a copy of its text, which the reader owns)
  Expr LockedStaticRead(FieldInfo field) {
    string temp = NewTemp();
    if (field.Type == "string") {
      return new Expr($"{LockedStaticCopyStart}{temp} = df_str_dup({field.CName}); df_sunlock(); {temp}; }})", "string", true);
    }
    return new Expr($"({{ df_slock(); {CType(field.Type)} {temp} = {field.CName}; df_sunlock(); {temp}; }})", field.Type);
  }

  // the static that the target of an assignment or of ++ / -- names, when it is locked
  FieldInfo? LockedStaticTarget(Node target, Scope scope) {
    if (lockedStatics.Count == 0 || insideStaticsLock) {
      return null;
    }
    FieldInfo? field = null;
    if (target.Kind == "Member" && target.Children.Count == 1 && target.Children[0] is { Kind: "Name" } owner && scope.Find(owner.Text!) == null
        && classes.TryGetValue(owner.Text!, out var named)) {
      field = FindField(named, target.Text!);
    } else if (target.Kind == "Name" && scope.Find(target.Text!) == null && currentClass != null) {
      field = FindField(currentClass, target.Text!);
    }
    return field != null && lockedStatics.Contains(field) ? field : null;
  }

  // s = v, s op= v on a locked static: v first (it can call anything), then the write under the lock; an exception inside releases it
  bool EmitLockedStaticAssign(Node s, StringBuilder sb, Scope scope, int indent) {
    if (s.Children.Count != 2 || s.Children[0].Kind == "Targets" || s.Text is "_=" or "??=" || LockedStaticTarget(s.Children[0], scope) == null) {
      return false;
    }
    string pad = Pad(indent);
    var value = ExprOf(s.Children[1], scope);
    string temp = NewTemp();
    string release = "sl_rel_" + NewTemp();
    string outer = Handler;
    sb.Append(pad).Append("{\n");
    sb.Append(pad).Append($"  {CType(value.Type)} {temp} = {value.Code};\n");
    sb.Append(pad).Append("  df_slock();\n");
    string? saved = handlerOverride;
    handlerOverride = release;
    insideStaticsLock = true;
    try {
      var inner = Synthetic("Assign", s, s.Text).Add(s.Children[0]).Add(CValue(new Expr(temp, value.Type), s));
      sb.Append(pad).Append("  {\n");
      EmitStmt(inner, sb, scope, indent + 2);
      sb.Append(pad).Append("  }\n");
    } finally {
      insideStaticsLock = false;
      handlerOverride = saved;
    }
    // a new text: the static took a copy of it (or a concatenation), so the temporary ends here, also when an exception leaves
    string freeTemp = value.Type == "string" && value.Fresh && !IsStaticStr(value.Code) ? $"df_str_free({temp}); " : "";
    sb.Append(pad).Append("  df_sunlock();\n");
    if (freeTemp != "") {
      sb.Append(pad).Append($"  {freeTemp}\n");
    }
    sb.Append(pad).Append($"  if (0) {{\n{pad}    {release}:\n{pad}    df_sunlock();\n{pad}    {freeTemp}goto {outer};\n{pad}  }}\n");
    sb.Append(pad).Append("}\n");
    return true;
  }

  // s++ (and the others) on a locked static: the read and the write under the lock, the value out of it
  Expr? LockedStaticIncDec(Node n, Scope scope) {
    if (LockedStaticTarget(n.Children[0], scope) == null) {
      return null;
    }
    string release = "sl_rel_" + NewTemp();
    string outer = Handler;
    string? saved = handlerOverride;
    handlerOverride = release;
    insideStaticsLock = true;
    Expr e;
    try {
      e = IncDec(n, scope);
    } finally {
      insideStaticsLock = false;
      handlerOverride = saved;
    }
    string temp = NewTemp();
    string escape = $"if (0) {{ {release}: df_sunlock(); goto {outer}; }}";
    return e with { Code = $"({{ df_slock(); {escape} {CType(e.Type)} {temp} = {e.Code}; df_sunlock(); {temp}; }})" };
  }
}
