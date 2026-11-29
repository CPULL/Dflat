using System.Text;
using dfparser;

namespace dfcompiler;

// Nullables: T? values, null propagation, ?? ??= ?. and enforce.
// A T? is a C struct { bool has; T val; }. Strings have no separate null: "" and null are the same.
public sealed partial class CodeGen {
  // typed null for the other side of an operation: x + null → (x's type)? with no value
  Expr TypedNull(string otherType, Node at) {
    if (otherType == "null") {
      throw Error("cannot infer a type from null alone", at);
    }
    string type = BaseOf(otherType) + "?";
    return new Expr($"(({CType(type)}){{0}})", type);
  }

  // f(value) on a T?: null stays null
  Expr LiftUnary(Expr e, Func<Expr, Expr> apply) {
    string resultType = "";
    string code = WithTemp(e, temp => {
      var inner = apply(new Expr(temp + ".val", BaseOf(e.Type)));
      resultType = IsNullable(inner.Type) ? inner.Type : inner.Type + "?";
      string cType = CType(resultType);
      string value = IsNullable(inner.Type) ? inner.Code : $"(({cType}){{ true, {inner.Code} }})";
      return $"({temp}.has ? {value} : (({cType}){{0}}))";
    });
    return new Expr(code, resultType);
  }

  // arithmetic and bitwise operators: null in, null out
  Expr LiftBinary(string op, Expr l, Expr r, Node at) {
    if (l.Type == "null") {
      l = TypedNull(r.Type, at);
    }
    if (r.Type == "null") {
      r = TypedNull(l.Type, at);
    }
    bool leftNullable = IsNullable(l.Type);
    bool rightNullable = IsNullable(r.Type);
    string resultType = "";
    string code = WithTemp(l, leftTemp => WithTemp(r, rightTemp => {
      var leftValue = leftNullable ? new Expr(leftTemp + ".val", BaseOf(l.Type)) : new Expr(leftTemp, l.Type);
      var rightValue = rightNullable ? new Expr(rightTemp + ".val", BaseOf(r.Type)) : new Expr(rightTemp, r.Type);
      var inner = Combine(op, leftValue, rightValue, at);
      resultType = inner.Type + "?";
      string cType = CType(resultType);
      var checks = new List<string>();
      if (leftNullable) {
        checks.Add(leftTemp + ".has");
      }
      if (rightNullable) {
        checks.Add(rightTemp + ".has");
      }
      return $"(({string.Join(" && ", checks)}) ? (({cType}){{ true, {inner.Code} }}) : (({cType}){{0}}))";
    }));
    return new Expr(code, resultType);
  }

  // < <= > >= with nullables: null sorts first
  Expr OrderNullable(string op, Expr l, Expr r, Node at) {
    if (l.Type == "null") {
      l = TypedNull(r.Type, at);
    }
    if (r.Type == "null") {
      r = TypedNull(l.Type, at);
    }
    bool leftNullable = IsNullable(l.Type);
    bool rightNullable = IsNullable(r.Type);
    string code = WithTemp(l, leftTemp => WithTemp(r, rightTemp => {
      var leftValue = leftNullable ? new Expr(leftTemp + ".val", BaseOf(l.Type)) : new Expr(leftTemp, l.Type);
      var rightValue = rightNullable ? new Expr(rightTemp + ".val", BaseOf(r.Type)) : new Expr(rightTemp, r.Type);
      string compare = Combine(op, leftValue, rightValue, at).Code;
      string leftHas = leftNullable ? leftTemp + ".has" : "true";
      string rightHas = rightNullable ? rightTemp + ".has" : "true";
      return op switch {
        "<" => $"(!{leftHas} ? {rightHas} : ({rightHas} && {compare}))",
        "<=" => $"(!{leftHas} || ({rightHas} && {compare}))",
        ">" => $"(!{rightHas} ? {leftHas} : ({leftHas} && {compare}))",
        _ => $"(!{rightHas} || ({leftHas} && {compare}))"
      };
    }));
    return new Expr(code, "bool");
  }

  // a ?? b: the right side is evaluated only when a is null
  Expr Coalesce(Node n, Scope scope, string? expected) {
    var left = ExprOf(n.Children[0], scope, NumericContext(expected));
    if (left.Type == "null") {
      return ExprOf(n.Children[1], scope, expected);
    }
    if (left.Type == "string") {
      // the result is a string of its own: the side that is borrowed is copied (the other side is not evaluated)
      var other = ExprOf(n.Children[1], scope, "string");
      string fallback = StrOwnedAs(other, "string", Convert(other, "string", n));
      return new Expr(WithTemp(left, temp => $"(df_str_len({temp}) != 0 ? {StrOwnedAs(left, "string", temp)} : {fallback})"), "string", true);
    }
    if (left.Type == "string?") {
      return OptStrCoalesce(left, n, scope);   // spec 7.1
    }
    if (!IsNullable(left.Type)) {
      throw Error($"the left side of '??' is {left.Type}, which is never null", n);
    }
    string leftBase = BaseOf(left.Type);
    var right = ExprOf(n.Children[1], scope, leftBase);
    bool rightMayBeNull = IsNullable(right.Type) || right.Type == "null";
    string rightBase = right.Type == "null" ? leftBase : BaseOf(right.Type);
    string resultBase = Assignable(leftBase, rightBase) ? leftBase
      : Assignable(rightBase, leftBase) ? rightBase
      : throw Error($"'??' needs compatible sides, not {left.Type} and {right.Type}", n);
    string resultType = rightMayBeNull ? resultBase + "?" : resultBase;
    string rightCode = Convert(right, resultType, n);
    string code = WithTemp(left, temp => {
      string leftValue = rightMayBeNull
        ? Convert(new Expr(temp, left.Type), resultType, n)
        : Convert(new Expr(temp + ".val", leftBase), resultType, n);
      return $"({temp}.has ? {leftValue} : {rightCode})";
    });
    return new Expr(code, resultType);
  }

  // a ??= b: assigns only when a is null
  string CoalesceAssignCode(LValueInfo target, Node valueNode, Scope scope, Node at) {
    if (IsNullable(target.Type)) {
      string value = Convert(ExprOf(valueNode, scope, BaseOf(target.Type)), target.Type, at);
      return $"({target.Code}.has ? (void)0 : (void)({target.Code} = {value}))";
    }
    if (target.Type == "string") {
      string value = Convert(ExprOf(valueNode, scope, "string"), "string", at);
      return $"(df_str_len({target.Code}) != 0 ? (void)0 : (void)({target.Code} = {value}))";
    }
    throw Error($"'??=' needs a nullable target, not {target.Type}", at);
  }

  // x?.member and x?.method(args): null when x is null.
  // outer is the SafeMember node itself or the Call node around it.
  Expr SafeAccess(Node safeNode, Node outer, Scope scope) {
    var target = ExprOf(safeNode.Children[0], scope);
    if (target.Type is "null" or "void" || IsMulti(target.Type)) {
      throw Error("'?.' needs a value", safeNode);
    }
    bool canBeNull = IsNullable(target.Type) || target.Type == "string" || IsClass(target.Type);
    string valueType = BaseOf(target.Type);

    // evaluate "hidden.member" with hidden bound to the unwrapped value; '?' keeps it out of Dflat names
    tempCounter++;
    string hidden = "?safe" + tempCounter;
    var member = Synthetic("Member", safeNode, safeNode.Text).Add(Synthetic("Name", safeNode, hidden));
    var rebuilt = outer == safeNode ? member : Synthetic("Call", outer).Add(member).Add(outer.Children[1]);

    string resultType = "";
    string code = WithTemp(target, temp => {
      var innerScope = new Scope(scope);
      innerScope.Vars[hidden] = new VarInfo(valueType, IsNullable(target.Type) ? temp + ".val" : temp, true);
      var inner = ExprOf(rebuilt, innerScope);
      if (!canBeNull) {
        resultType = inner.Type;
        return inner.Code;
      }
      if (inner.Type == "void" || IsMulti(inner.Type)) {
        throw Error("'?.' needs a member with a single value", safeNode);
      }
      resultType = IsNullable(inner.Type) || IsClass(inner.Type) || NullByDefault(inner.Type) ? inner.Type : inner.Type + "?";
      string has = IsNullable(target.Type) ? $"{temp}.has" : IsClass(target.Type) ? $"{temp} != NULL" : $"df_str_len({temp}) != 0";
      string whenNull = Convert(new Expr("0", "null"), resultType, safeNode);
      return $"(({has}) ? {Convert(inner, resultType, safeNode)} : {whenNull})";
    });
    return new Expr(code, resultType);
  }

  // enforce a, b { a and b are plain values here } else { }
  // break, continue and jump that leave the block of an enforce are a compile error (spec 7.2.4); a loop or a switch inside the block keeps
  // its own. A labelled break is checked only for the loops of the block (it is an error at the top of the block)
  void CheckEnforceExits(Node node, int loops, int switches) {
    foreach (var child in node.Children) {
      switch (child.Kind) {
        case "Break" when loops == 0 && switches == 0:
        case "Continue" when loops == 0:
          throw Error($"'{child.Kind.ToLowerInvariant()}' cannot leave an enforce: return is the only way out of its block (spec 7.2.4)", child);
        case "Jump" when switches == 0:
          throw Error("'jump' cannot leave an enforce: return is the only way out of its block (spec 7.2.4)", child);
        case "Fun" or "Lambda" or "Class":
          continue;
        case "For" or "While" or "DoWhile":
          CheckEnforceExits(child, loops + 1, switches);
          continue;
        case "Switch" or "TypeSwitch":
          CheckEnforceExits(child, loops, switches + 1);
          continue;
      }
      CheckEnforceExits(child, loops, switches);
    }
  }

  // enforce a, b { } [else { } | null [on a] { } ...] (spec 7.2): each variable is checked in the order written (7.2.2): a T? has a value,
  // an object is not null and not destroyed, a counted object and a weak reference are alive. When a check fails the first null clause that
  // names the failing variable (or names none) runs, or the else branch; with no clause for it nothing runs. A &@T or &%T variable then
  // takes the lock of its object (7.2.2, df_rc_lock): a failure releases the locks already taken and runs the first lockfail clause that
  // names it, or default; on success the locks are released at the very end of the enforce (7.2.5), after the atEnd clauses
  // the catch and atEnd clauses (spec 7.2.3) become one block run when the checks pass: the enforce block as a nested statement, each
  // atEnd before the last clause as a statement (it runs when nothing is pending: an exception skips it on its way to the next catch that
  // matches), the catches where they are written (the usual catches of a block, 15.1), and an atEnd written last as the atEnd of this block
  // (it runs on every way out, like a finally). The temporary usages of the weak references wrap this block, so they end after it
  // catch E on x (spec 7.2.3): inside an enforce with such catches, a call whose receiver is x (x.f(), x.a.f()) sets the C variable of the
  // enforce to the position of x and restores it after the call, so an exception raised by the call carries x; the catch tests it
  (string Var, Dictionary<string, int> Positions)? enforceSource;
  readonly Dictionary<Node, string> catchOnCondition = new();

  static string? CallRoot(Node call) {
    if (call.Kind != "Call" || call.Children[0].Kind != "Member") {
      return null;
    }
    var node = call.Children[0].Children[0];
    while (node.Kind is "Member" or "Call" or "Index" or "Paren") {
      node = node.Children[0];
    }
    return node.Kind == "Name" ? node.Text : null;
  }

  Expr EnforceSourceCall(Node n, Expr e) {
    if (enforceSource is not (string variable, var positions) || CallRoot(n) is not string root || !positions.TryGetValue(root, out int position)) {
      return e;
    }
    string saved = NewTemp();
    if (e.Type == "void") {
      return e with { Code = $"({{ int {saved} = {variable}; {variable} = {position}; {e.Code}; {variable} = {saved}; }})" };
    }
    string result = NewTemp();
    return e with { Code = $"({{ int {saved} = {variable}; {variable} = {position}; __auto_type {result} = {e.Code}; {variable} = {saved}; {result}; }})" };
  }

  Node EnforceClausesBlock(Node s, Node block) {
    var clauses = s.Children.Where(child => child.Kind is "Catch" or "AtEnd").ToList();
    var defaultClause = s.Children.FirstOrDefault(child => child.Kind == "EnforceDefault");
    if (clauses.Count == 0 && defaultClause == null) {
      return block;
    }
    var outer = Synthetic("Block", s);
    Node? finallyBody = null;
    string? finallyFlag = null;
    if (clauses.Count > 0 && clauses[^1].Kind == "AtEnd") {
      // the finally: on the normal way out it is the last statement of the block (an exception it raises bubbles up, 7.2.3); on a return or
      // while an exception passes it is an atEnd of the block (a raise there is a Panic, 14.2). The flag keeps it from running twice
      finallyBody = clauses[^1].Children[0];
      clauses.RemoveAt(clauses.Count - 1);
      finallyFlag = "df_fin" + NewTemp();
      fn!.Decls.Append($"  bool {finallyFlag} = false;\n  (void){finallyFlag};\n");
      outer.Add(Synthetic("RawC", s, $"{finallyFlag} = false;"));
      var guarded = Synthetic("Block", s).Add(Synthetic("RawC", s, $"if (!{finallyFlag}) {{")).Add(finallyBody).Add(Synthetic("RawC", s, "}"));
      outer.Add(Synthetic("AtEnd", finallyBody, "enforce-finally").Add(guarded));
    }
    if (defaultClause != null) {
      // default takes the exceptions no catch matches (7.2.3), as a last catch Exception (silent exceptions stay silent, 15.4)
      clauses.Add(Synthetic("Catch", defaultClause, "Exception").Add(defaultClause.Children[0]));
    }
    // a return inside the block also runs the atEnd clauses written before the last one (7.2.4): they become an atEnd of the block that
    // runs only on a return (EmitAtEnd), in the order written
    var success = clauses.Where(clause => clause.Kind == "AtEnd").Select(clause => clause.Children[0]).ToList();
    if (success.Count > 0 && CollectReturns(block).Any()) {
      var onReturn = Synthetic("Block", block);
      onReturn.Children.AddRange(success);
      var wrapped = Synthetic("Block", block).Add(Synthetic("AtEnd", block, "enforce-return").Add(onReturn));
      wrapped.Children.AddRange(block.Children);
      block = wrapped;
    }
    outer.Add(block);
    foreach (var clause in clauses) {
      outer.Add(clause.Kind == "Catch" ? clause : clause.Children[0]);
    }
    if (finallyBody != null) {
      outer.Add(Synthetic("RawC", s, $"{finallyFlag} = true;"));
      outer.Add(finallyBody);
    }
    return outer;
  }

  // a field named bare inside a method of its class or trait, seen by enforce as a variable (spec 7.2.1): its C place, its counting and lock
  VarInfo? FieldAsEnforced(Node name, Scope scope) {
    if (currentClass == null || FindField(currentClass, name.Text!, name) is not FieldInfo field || field.HasAccessors || field.IsWeak) {
      return null;   // a weak field goes through WeakRef; a property with accessor blocks has no place to check
    }
    if (!field.IsStatic && scope.Find("this") == null) {
      return null;
    }
    var place = BareField(name.Text!, scope, name, true)!.Value;
    return new VarInfo(field.Type, place.Code, field.IsConst) { IsCounted = field.IsCounted, IsWritable = field.IsWritable };
  }

  void EmitEnforce(Node s, StringBuilder sb, Scope scope, int indent) {
    string pad = Pad(indent);
    var block = s.Children.First(child => child.Kind == "Block");
    CheckEnforceExits(block, 0, 0);
    block = EnforceClausesBlock(s, block);
    var elseNode = s.Children.FirstOrDefault(child => child.Kind == "Else");
    var names = s.Children.Where(child => child.Kind == "Name").ToList();
    var checks = new List<(string Name, string Condition, bool Lock)>();
    var locks = new List<(string Flag, string Unlock)>();
    var locked = new HashSet<string>();
    void AddLock(Node name, string blockCode) {
      // the lock of a read/write object (spec 7.2.2): the timeout written for this variable, or the default of the object (-1)
      string flag = "df_lk" + NewTemp();
      string held = "df_lkb" + NewTemp();
      fn!.Decls.Append($"  bool {flag} = false;\n  df_rc* {held} = NULL;\n  (void){flag};\n  (void){held};\n");
      string ms = "-1";
      if (name.Children.FirstOrDefault(child => child.Kind == "Timeout") is Node timeout) {
        var wait = ExprOf(timeout.Children[0], scope, "i64");
        if (!IsInt(wait.Type)) {
          throw Error($"timeout takes a whole number of milliseconds, not {wait.Type}", timeout);
        }
        ms = wait.Code;
      }
      checks.Add((name.Text!, Serving($"({flag} = df_rc_lock({held} = {blockCode}, (int64_t)({ms})))"), true));
      locks.Add((flag, $"df_rc_unlock({held})"));
      locked.Add(name.Text!);
    }
    var unwrapped = new Scope(scope);
    var upgrades = new Dictionary<string, (string Flag, string Held)>();   // the weak references made strong by the check (spec 12.7)
    var heldNow = new List<string>();   // the locks this enforce holds while its block runs (a &@string is read there, spec 12.7)
    var mutexesHere = new List<string>();
    var mutexNamesHere = new List<string>();   // their names: a reference to their data must not escape the block (spec 20.13)
    foreach (var name in names) {
      if (SemaphoreLockOf(name, scope) is string semLock) {
        // a semaphore (spec 20.14): one permit, or take(n); the timeout of the enforce, else the one of the semaphore
        var (semFlag, semCheck, semRelease) = SemaphoreLock(name, semLock, scope);
        checks.Add((name.Text!, Serving(semCheck), true));
        locks.Add((semFlag, semRelease));
        locked.Add(name.Text!);
        continue;
      }
      if (name.Children.Any(child => child.Kind == "Take")) {
        throw Error($"take(n) takes the permits of a semaphore: '{name.Text}' is not one (spec 20.14)", name);
      }
      if (MutexLockOf(name, scope) is string mutexLock) {
        // a mutex (spec 20.13): its lock, the timeout of the enforce or else the one of the mutex (-1)
        if (activeMutexes.Contains(mutexLock) || mutexesHere.Contains(mutexLock)) {
          throw Error($"'{name.Text}' is already locked by an enforce around this one: a mutex is not taken again inside its own enforce (spec 20.13)", name);
        }
        string mutexFlag = "df_lk" + NewTemp();
        fn!.Decls.Append($"  bool {mutexFlag} = false;\n  (void){mutexFlag};\n");
        string mutexMs = "-1";
        if (name.Children.FirstOrDefault(child => child.Kind == "Timeout") is Node mutexTimeout) {
          var wait = ExprOf(mutexTimeout.Children[0], scope, "i64");
          if (!IsInt(wait.Type)) {
            throw Error($"timeout takes a whole number of milliseconds, not {wait.Type}", mutexTimeout);
          }
          mutexMs = wait.Code;
        }
        checks.Add((name.Text!, Serving($"({mutexFlag} = df_mtx_lock(&{mutexLock}, (int64_t)({mutexMs})))"), true));
        locks.Add((mutexFlag, $"df_mtx_unlock(&{mutexLock})"));
        locked.Add(name.Text!);
        mutexesHere.Add(mutexLock);
        mutexNamesHere.Add(name.Text!);
        continue;
      }
      var variable = scope.Find(name.Text!);
      if (WeakRef(name, scope) == null && WeakResult(name, scope) is var (read, readWritable)) {
        // enforce scout { } on a weak property with accessor blocks: R: gives a weak reference of its own, let go once the usage is taken
        // (spec 11.1.4, 12.7); inside the block the name is the temporary usage, as for a weak variable
        string upFlag = "df_up" + NewTemp();
        string upHeld = "df_upb" + NewTemp();
        fn!.Decls.Append($"  bool {upFlag} = false;\n  df_rc* {upHeld} = NULL;\n  (void){upFlag};\n  (void){upHeld};\n");
        checks.Add((name.Text!, $"({{ {upHeld} = {read.Code}; {upFlag} = df_rc_upgrade({upHeld}); df_rc_unweak({upHeld}); {upFlag}; }})", false));
        upgrades[name.Text!] = (upFlag, upHeld);
        block = EnforcedWeakBlock(block, name.Text!, read.Type[1..], upHeld, readWritable);
        if (readWritable) {
          AddLock(name, upHeld);
        }
        continue;
      }
      if (WeakRef(name, scope) is CountedRefInfo weak) {
        // a weak reference (spec 12.7): the object must still be alive; inside the block the name is a temporary usage, read/write for a &%T,
        // which also takes the lock
        // the check takes the usage in one atomic step (df_rc_upgrade): a last user that lets go meanwhile cannot end the object under the block
        string upFlag = "df_up" + NewTemp();
        string upHeld = "df_upb" + NewTemp();
        fn!.Decls.Append($"  bool {upFlag} = false;\n  df_rc* {upHeld} = NULL;\n  (void){upFlag};\n  (void){upHeld};\n");
        checks.Add((name.Text!, $"({upFlag} = df_rc_upgrade({upHeld} = {weak.Code}))", false));
        upgrades[name.Text!] = (upFlag, upHeld);
        block = EnforcedWeakBlock(block, name.Text!, weak.Type, upHeld, IsWritableRef(weak));
        if (IsWritableRef(weak)) {
          AddLock(name, weak.Code);
        }
        continue;
      }
      if (s.Text == "expr" && (variable == null || variable.Type == "string" && !variable.IsCounted || !(IsNullable(variable.Type) || variable.IsCounted || IsClass(variable.Type)))) {
        continue;   // the expression form enforces only what can be checked: names of functions, types and plain values are skipped
      }
      if (variable == null && FieldAsEnforced(name, scope) is VarInfo fieldVar) {
        variable = fieldVar;   // enforce total { } with a field of the class or the trait, named bare inside its method (spec 7.2.1)
      }
      if (variable == null) {
        throw Error($"unknown variable '{name.Text}'", name);
      }
      if (IsNullable(variable.Type) && !variable.IsCounted) {
        checks.Add((name.Text!, $"{variable.CName}.has", false));
        unwrapped.Vars[name.Text!] = new VarInfo(BaseOf(variable.Type), variable.CName + ".val", variable.IsConst);
      } else if (variable.IsCounted) {
        checks.Add((name.Text!, $"DF_RC_ALIVE({variable.CName})", false));   // a counted variable: its object is alive while it holds a usage
        if (variable.IsWritable) {
          AddLock(name, variable.CName);   // &@T: its lock (spec 7.2.2)
          heldNow.Add(variable.CName);
        }
      } else if (IsClass(variable.Type) && !IsTraitType(variable.Type)) {
        checks.Add((name.Text!, $"({variable.CName} != NULL && !DF_IS_DEAD({variable.CName}))", false));   // objects are nullable (7.1)
      } else if (IsTraitType(variable.Type)) {
        checks.Add((name.Text!, $"({variable.CName} != NULL)", false));
      } else if (variable.Type == "string") {
        throw Error($"strings cannot be enforced ('{name.Text}')", name);
      } else {
        throw Error($"'{name.Text}' is {variable.Type}, which is never null", name);
      }
    }
    foreach (var name in names.Where(name => name.Children.Any(child => child.Kind == "Timeout" && child.Text != "shared") && !locked.Contains(name.Text!))) {
      throw Error($"'{name.Text}' has no lock: timeout is for the &@T and &%T variables of the enforce (spec 7.2.1)", name);
    }
    if (names.Any(name => name.Children.Any(child => child is { Kind: "Timeout", Text: "shared" })) && locked.Count == 0) {
      throw Error("this enforce takes no lock: timeout is for the &@T and &%T variables of the expression (spec 7.2.6)", names[0]);
    }
    if (locks.Count > 0) {
      // the locks end at the very end, after the atEnd clauses and default, on every way out (7.2.5)
      var unlock = Synthetic("Block", block).Add(Synthetic("RawC", block,
        string.Join(" ", locks.Select(l => $"if ({l.Flag}) {{ {l.Flag} = false; {l.Unlock}; }}"))));
      var guarded = Synthetic("Block", block).Add(Synthetic("AtEnd", block, "drop").Add(unlock));
      guarded.Children.AddRange(block.Children);
      block = guarded;
    }
    var known = names.Select(name => name.Text!).ToHashSet();
    var savedSource = enforceSource;
    var onCatches = s.Children.Where(child => child.Kind == "Catch" && child.Children.Any(c => c.Kind == "On")).ToList();
    if (onCatches.Count > 0) {
      string sourceVar = "df_enfsrc" + NewTemp();
      fn!.Decls.Append($"  int {sourceVar} = 0;\n  (void){sourceVar};\n");
      var positions = names.Select((name, index) => (name.Text!, index + 1)).ToDictionary(pair => pair.Item1, pair => pair.Item2);
      foreach (var onCatch in onCatches) {
        var listed = onCatch.Children.First(c => c.Kind == "On").Children;
        foreach (var name in listed.Where(name => !known.Contains(name.Text!))) {
          throw Error($"'{name.Text}' is not a variable of this enforce", name);
        }
        catchOnCondition[onCatch] = "(" + string.Join(" || ", listed.Select(name => $"{sourceVar} == {positions[name.Text!]}")) + ")";
      }
      enforceSource = (sourceVar, positions);
    }
    List<string> OnNames(Node clause) {
      var on = clause.Children.FirstOrDefault(child => child.Kind == "On");
      if (on == null) {
        return known.ToList();
      }
      foreach (var listed in on.Children.Where(child => !known.Contains(child.Text!))) {
        throw Error($"'{listed.Text}' is not a variable of this enforce", listed);
      }
      return on.Children.Select(child => child.Text!).ToList();
    }
    var lockClauses = s.Children.Where(child => child.Kind == "EnforceLockFail").Select(clause => (Clause: clause, On: OnNames(clause))).ToList();
    foreach (var (clause, on) in lockClauses) {
      // lockfail on x names only variables with a lock; lockfail alone needs at least one
      string? unlocked = clause.Children.Any(child => child.Kind == "On") ? on.FirstOrDefault(listed => !locked.Contains(listed))
        : locked.Count == 0 ? on.FirstOrDefault() ?? "" : null;
      if (unlocked != null) {
        throw Error($"'{unlocked}' has no lock: lockfail is for the &@T and &%T variables of the enforce (spec 7.2.2)", clause);
      }
    }
    var nullClauses = s.Children.Where(child => child.Kind == "EnforceNull").Select(clause => (Clause: clause, On: OnNames(clause))).ToList();
    var defaultClause = s.Children.FirstOrDefault(child => child.Kind == "EnforceDefault");
    var nullCatch = s.Text == "expr"
      ? s.Children.FirstOrDefault(child => child.Kind == "Catch" && !child.Children.Any(c => c.Kind == "On") && CatchTarget(child).Id == StandardExceptions["NullPointerException"])
      : null;

    foreach (var (flag, _) in locks) {
      sb.Append($"{pad}{flag} = false;\n");
    }
    foreach (var (flag, _) in upgrades.Values) {
      sb.Append($"{pad}{flag} = false;\n");
    }
    // a failed check: the locks taken end, and so do the usages taken by the weak references that were made strong
    string releaseLocks = string.Join(" ", locks.Select(l => $"if ({l.Flag}) {{ {l.Unlock}; }}")
      .Concat(upgrades.Values.Select(u => $"if ({u.Flag}) {{ {u.Flag} = false; df_rc_release({u.Held}); }}")));
    sb.Append($"{pad}if ({(checks.Count == 0 ? "1" : string.Join(" && ", checks.Select(check => check.Condition)))}) {{\n");
    var before = assign.Clone();
    var addedLocks = heldNow.Where(heldLocks.Add).ToList();
    var addedNames = known.Where(enforcedNames.Add).ToList();
    CheckMutexEscapes(block, mutexNamesHere, scope);   // spec 20.13, CodeGen.Mutex.cs
    CheckLockOrder(mutexesHere, mutexNamesHere, s);   // the locks are always taken in the same order (spec 20.13)
    activeMutexes.UnionWith(mutexesHere);   // the mutexes are used inside the block (spec 20.13)
    try {
      EmitBlock(block, sb, unwrapped, indent + 1);
    } finally {
      enforceSource = savedSource;
      heldLocks.ExceptWith(addedLocks);
      enforcedNames.ExceptWith(addedNames);
      activeMutexes.ExceptWith(mutexesHere);
    }
    var states = new List<AssignState> { assign };
    sb.Append(pad).Append('}');
    if (elseNode != null) {
      assign = before.Clone();
      sb.Append(" else {\n");
      if (releaseLocks != "") {
        sb.Append(Pad(indent + 1)).Append(releaseLocks).Append('\n');
      }
      EmitBlock(elseNode.Children[0], sb, scope, indent + 1);
      sb.Append(pad).Append('}');
      states.Add(assign);
    } else if (nullClauses.Count > 0 || lockClauses.Count > 0 || defaultClause != null) {
      // the first variable that fails picks the first null clause that names it (7.2.2), then (expression form) a catch
      // NullPointerException, then default
      sb.Append(" else {\n");
      string inner = Pad(indent + 1);
      if (releaseLocks != "") {
        sb.Append(inner).Append(releaseLocks).Append('\n');
      }
      bool first = true;
      int lockIndex = 0;
      foreach (var (name, condition, isLock) in checks) {
        // a lock check is not run again: its flag says whether the lock was taken
        var chosen = isLock ? lockClauses.FirstOrDefault(clause => clause.On.Contains(name)).Clause ?? defaultClause
          : nullClauses.FirstOrDefault(clause => clause.On.Contains(name)).Clause ?? nullCatch ?? defaultClause;
        string failed = isLock ? locks[lockIndex++].Flag : upgrades.TryGetValue(name, out var upgrade) ? upgrade.Flag : $"({condition})";
        sb.Append(inner).Append(first ? "" : "} else ").Append($"if (!{failed}) {{\n");
        first = false;
        assign = before.Clone();
        if (chosen != null) {
          EmitBlock(chosen.Children.First(child => child.Kind == "Block"), sb, scope, indent + 2);
        }
        states.Add(assign);
      }
      sb.Append(inner).Append("}\n").Append(pad).Append('}');
    } else {
      if (releaseLocks != "") {
        sb.Append($" else {{\n{Pad(indent + 1)}{releaseLocks}\n{pad}}}");
      }
      states.Add(before);
    }
    assign = AssignState.Merge(states);
    if (s.Text == "expr" && s.Children.First(child => child.Kind == "Block").Children[0] is { Kind: "Assign" } result && result.Children[0].Text is string target) {
      MarkAssigned(scope.Find(target));   // the expression form gives zero or null when nothing handles a failure (7.2.6): the target is set
    }
    sb.Append('\n');
  }

}
