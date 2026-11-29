using System.Text;
using dfparser;

namespace dfcompiler;

// [15] G7 (spec 20, decided by the user 2026-11-28): with threads (import Root.Tasks), a static field of plain value type that the program
// writes has a lock; a static that is only read needs none. One lock for all of them (df_statics_lock), held only for the read or the write
// itself: a read copies the value under it; s = v and s op= v compute v first, then lock for the write (and the read of op=); s++ reads
// and writes under it. No call ever runs while it is held, so it cannot wait on another lock. A static is "written" when it is the target
// of =, op=, ++ / -- or & anywhere in the program (a local with the same name counts too: only an extra lock).
// A string static (spec 20.12): a write frees the old text under the lock, so a read copies the text under it (the reader owns its copy).
// Not covered: statics that hold objects or collections (a read would hold the lock for the whole use, a method call included).
public sealed partial class CodeGen {
  readonly HashSet<FieldInfo> lockedStatics = new();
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
      }
      foreach (var child in node.Children) {
        Visit(child, inside);
      }
    }
    Visit(program, null);
    if (lockedStatics.Count > 0) {
      classGlobals.Append("#ifdef DF_TASKS\nstatic df_mutex df_statics_lock = DF_MUTEX_INIT;   /* the static fields written by the program (spec 20, G7) */\n#endif\n");
    }
  }

  // a read of a locked static: its value, copied under the lock (a string: a copy of its text, which the reader owns)
  Expr LockedStaticRead(FieldInfo field) {
    string temp = NewTemp();
    if (field.Type == "string") {
      return new Expr($"({{ DF_LOCK(df_statics_lock); df_string {temp} = df_str_dup({field.CName}); DF_UNLOCK(df_statics_lock); {temp}; }})", "string", true);
    }
    return new Expr($"({{ DF_LOCK(df_statics_lock); {CType(field.Type)} {temp} = {field.CName}; DF_UNLOCK(df_statics_lock); {temp}; }})", field.Type);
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
    sb.Append(pad).Append("  DF_LOCK(df_statics_lock);\n");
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
    sb.Append(pad).Append("  DF_UNLOCK(df_statics_lock);\n");
    sb.Append(pad).Append($"  if (0) {{\n{pad}    {release}:\n{pad}    DF_UNLOCK(df_statics_lock);\n{pad}    goto {outer};\n{pad}  }}\n");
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
    string escape = $"if (0) {{ {release}: DF_UNLOCK(df_statics_lock); goto {outer}; }}";
    return e with { Code = $"({{ DF_LOCK(df_statics_lock); {escape} {CType(e.Type)} {temp} = {e.Code}; DF_UNLOCK(df_statics_lock); {temp}; }})" };
  }
}
