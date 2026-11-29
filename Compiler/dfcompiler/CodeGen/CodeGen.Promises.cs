using dfparser;

namespace dfcompiler;

// Promises (spec 20.18): promise<T> is a class of the library (PromisePrelude, CodeGen.IoStreams.cs) over the handle of a df_promise of the
// runtime, a private token that fires once and is taken once. A wait on it is compiled as the one on a token (WaitTargetCode, WaitOne); the
// value is read from the runtime after the wait took it. For now only an external library makes promises: readAsync gives promise<u64?>.
public sealed partial class CodeGen {
  // an instance of the class promise<T> of the library (its name is mangled)
  bool IsPromise(string type) => classInstanceArgs.TryGetValue(type, out var instance) && instance.Template.Name == "promise" && stdlibNames.Contains("promise");

  // T of promise<T>
  string PromiseValueType(string type) => classInstanceArgs[type].Args[0];

  // promise<T>(handle) is the constructor of the library: a program gets its promises from the calls that make them (spec 20.18)
  void CheckPromiseMaker(Node call) {
    if (call.Children[0] is { Kind: "GenericRef" } made && made.Children[0] is { Kind: "Name", Text: "promise" } && stdlibNames.Contains("promise")
        && !makingPromise && !(currentFun?.Class is ClassInfo cls && IsStdlibClass(cls))) {
      throw Error("a promise is made by the call that gives it (readAsync, spec 20.18), not by promise<T>(...)", call);
    }
  }

  // ---------------------------------------------------------------- the async methods of a task (spec 20.18)

  readonly Dictionary<Node, Node> asyncPromiseTypes = new(ReferenceEqualityComparer.Instance);   // the Fun of an async method -> its promise<T>
  bool makingPromise;   // the promise of a call through the handle is made by the compiler (CheckPromiseMaker lets it pass)

  // fun promise<T> m() in a class that runs as a task (it has taskRun()): the body returns T; the call through the handle gives the promise
  void LowerAsyncMethods(Node program) {
    foreach (var cls in program.Children.Where(c => c.Kind == "Class")) {
      var block = cls.Children.FirstOrDefault(c => c.Kind == "Block");
      var funs = block?.Children.Where(c => c.Kind == "Fun").ToList() ?? new List<Node>();
      if (!funs.Any(f => f.Text == "taskRun")) {
        continue;
      }
      foreach (var f in funs) {
        var returns = f.Children.FirstOrDefault(c => c.Kind == "Returns");
        if (returns?.Children is not [{ Kind: "Type", Text: "promise", Children: [{ } inner] } promiseType]) {
          continue;
        }
        if (f.Text == "taskRun") {
          throw Error("taskRun() is the task itself: it gives its value with return, not a promise (spec 20.18)", f);
        }
        CheckAsyncBody(f);
        asyncPromiseTypes[f] = promiseType;
        returns.Children[0] = inner;   // the body ends with return value of type T (spec 20.18)
      }
    }
  }

  // return! and return? belong to tasks and threads (spec 20.18)
  void CheckAsyncBody(Node node) {
    foreach (var child in node.Children) {
      if (child.Kind is "ReturnHold" or "ReturnPost") {
        throw Error($"{(child.Kind == "ReturnHold" ? "return!" : "return?")} belongs to tasks and threads: an async method ends once, with return value (spec 20.18)", child);
      }
      if (child.Kind is not ("Lambda" or "Fun")) {
        CheckAsyncBody(child);
      }
    }
  }

  bool IsAsyncMethod(FunSig f) => asyncPromiseTypes.ContainsKey(f.Node);

  // the end of a value the promise holds and nobody took: a C function, or NULL
  readonly Dictionary<string, string> promiseDrops = new();
  string PromiseDropOf(string type) {
    if (promiseDrops.TryGetValue(type, out var known)) {
      return known;
    }
    string drop = DropValueCode(type, $"(*({CType(type)}*)p)");
    string name = string.IsNullOrWhiteSpace(drop) ? "NULL" : "df_pdrop" + promiseDrops.Count;
    promiseDrops[type] = name;
    if (name != "NULL") {
      taskCallCode.Append($"static void {name}(void* p) {{\n  {drop}\n}}\n");
    }
    return name;
  }

  // t.m(args) of an async method (spec 20.18): the call is posted to the task, and gives the promise of its value
  Expr AsyncMethodCall(Node call, FunSig f, string code, string record, string rec, string handle, Scope scope) {
    string made = NewTemp();
    string refuse = $"if (!df_task_post_call({handle}, &{rec}->head)) {{ df_promise_release({made}); df_task_call_release(&{rec}->head); "
      + $"df_raise(&df_desc_CalledANotRunningTaskException, {fn!.NameConst}); {RaiseJump} }} ";
    string handleCode = $"{code}uint64_t {made} = df_promise_make(); {rec}->promise = (df_promise*)(uintptr_t){made}; {refuse}{made}; }})";
    var promiseType = asyncPromiseTypes[f.Node];
    var maker = Synthetic("GenericRef", call).Add(Synthetic("Name", call, "promise")).Add(CloneNode(promiseType.Children[0]));
    var value = Synthetic("CValue", call, handleCode).Add(Synthetic("Type", call, "u64"));
    bool before = makingPromise;
    makingPromise = true;
    try {
      return ExprOf(Synthetic("Call", call).Add(maker).Add(Synthetic("Args", call).Add(value)), scope);
    } finally {
      makingPromise = before;
    }
  }

  // what a promise carries (spec 20.18): any type but counted and weak values and what holds them; a function value is a usage of its own
  bool AsyncValueType(string t) => !HoldsCountedOrWeak(t) && !IsValueLend(t)
    && (TaskCallValueType(t) || IsFunType(t) || t.EndsWith("?") && TaskCallValueType(t[..^1]) || IsClass(t) || IsArr(t) || IsTuple(t) && TupleElems(t).All(e => AsyncValueType(e.Type)) || IsStruct(t));

  // @T, %T, and the classes, tuples and structs that hold them: never in a promise (spec 20.18)
  bool HoldsCountedOrWeak(string t, int depth = 0) {
    if (IsCountedType(t) || IsWeakType(t) || BoxInner(t) != null) {
      return true;
    }
    if (depth > 4) {
      return false;
    }
    if (IsTuple(t)) {
      return TupleElems(t).Any(e => HoldsCountedOrWeak(e.Type, depth + 1));
    }
    if (structs.TryGetValue(t, out var info)) {
      return info.Fields.Any(f => HoldsCountedOrWeak(f.Type, depth + 1));
    }
    if (IsClass(t) && classes.TryGetValue(t, out var cls)) {
      return cls.Fields.Any(f => !f.IsStatic && (f.IsCounted || f.IsWeak || HoldsCountedOrWeak(f.Type, depth + 1)));
    }
    return false;
  }

  // a value the waiter owns: it is new, the promise gave it away
  bool AsyncOwnedType(string t) => t == "string" || IsFunType(t) || IsClass(t) || IsArr(t) || IsTuple(t) && TupleHoldsArrays(t) || StructHoldsObjects(t);

  // the value an async method puts in its promise: a copy, unless the method gives it away (a new object, ->x: spec 20.18)
  string AsyncResultCopy(FunSig f, string place, Node at) {
    if (IsClass(f.Ret) && !f.ReturnsOwned) {
      if (NotClonableReason(ObjInfo(f.Ret)) is string reason) {
        throw Error($"{f.Name.Split('.')[^1]} gives a {DisplayName(f.Ret)} it does not give away, and the promise takes a copy: {DisplayName(f.Ret)} cannot be cloned, {reason}; return a new one or ->x (spec 20.18)", at);
      }
      cloneUsed = true;
      return $"{place} = {CloneValue(place, f.Ret, at)};";
    }
    if (IsArr(f.Ret) && !f.Gives.Contains(0)) {
      return $"{place} = {ArrCloneHelper(f.Ret, at)}({place});";
    }
    return "";
  }

  // the C value of a promise that a wait took, from the handle of its df_promise
  string PromiseValueCode(string handle, string type, Node at) {
    string t = PromiseValueType(type);
    string temp = NewTemp();
    string count = NewTemp();
    // the value of an async method of a task (a copy the promise holds), else the count of a library (below 0: null, the end of a stream)
    string library = t.EndsWith("?") && IsInt(t[..^1])
      ? $"int64_t {count} = df_promise_value({handle}); {temp} = {count} < 0 ? ({CType(t)}){{0}} : ({CType(t)}){{ true, ({CType(t[..^1])}){count} }}; "
      : IsInt(t) ? $"{temp} = ({CType(t)})df_promise_value({handle}); " : "";
    if (!AsyncValueType(t)) {
      throw Error(HoldsCountedOrWeak(t) ? $"a promise cannot carry {DisplayName(t)}: counted and weak values, and what holds them, are compile errors (spec 20.18)"
        : $"a promise of {DisplayName(t)} is not built yet (spec 20.18)", at);
    }
    return $"({{ {CType(t)} {temp} = {ZeroValue(t)}; if (!df_promise_take({handle}, &{temp}, sizeof({temp}))) {{ {library}}} {temp}; }})";
  }

  // var n = wait p timeout t [{ ... }] (spec 20.18, 20.2.8): the value of the promise; a promise taken already is skipped at once
  Expr PromiseWait(Node n, Expr waited, Node timeoutNode, Scope scope) {
    string ret = PromiseValueType(waited.Type);
    string fired = NewTemp();
    string slot = NewTemp();
    string take = $"if ({fired}) {{ {slot} = {PromiseValueCode(fired, waited.Type, n)}; }} ";
    string start = $"{CType(ret)} {slot} = {ZeroValue(ret)}; uint64_t {fired} = 0; ";
    if (n.Children.FirstOrDefault(c => c.Kind == "WaitDefault") is Node defaultNode) {
      // the value of the timeout block when the promise gives nothing (spec 20.2.8)
      var fallback = ExprOf(defaultNode.Children[0], scope, ret);
      string note = NewTemp();
      string waitCode = WaitOne(n, waited, "NULL, 0", timeoutNode, null, fired, scope, note);
      string other = Convert(fallback, ret, defaultNode);
      if (AsyncOwnedType(ret) && !fallback.Fresh && fallback.Type != "null" && !IsStaticStr(other)) {
        // the waiter owns what the wait gives: a value the block lends is copied (an object is cloned, spec 12.6)
        if (IsClass(ret) && NotClonableReason(ObjInfo(ret)) is string reason) {
          throw Error($"the timeout block lends a {DisplayName(ret)}, and the wait gives a value of its own: {DisplayName(ret)} cannot be cloned, {reason}; give a new one or ->x (spec 20.18)", defaultNode);
        }
        cloneUsed = true;
        other = CloneValue(other, ret, defaultNode);
      }
      return new Expr($"({{ {start}const df_descriptor* {note} = NULL; {waitCode} {take}if (!{fired}) {{ {slot} = {other}; }} {slot}; }})", ret, AsyncOwnedType(ret));
    }
    if (WaitNoteFlag(n) is string flag) {
      string silent = NewTemp();
      string noted = WaitOne(n, waited, "NULL, 0", timeoutNode, null, fired, scope, silent);
      return new Expr($"({{ {start}const df_descriptor* {silent} = NULL; {flag} = false; {noted} {flag} = !{fired}; {take}{slot}; }})", ret, AsyncOwnedType(ret));
    }
    string code = WaitOne(n, waited, "NULL, 0", timeoutNode, "", fired, scope);
    return new Expr($"({{ {start}{code} {take}{slot}; }})", ret, AsyncOwnedType(ret));   // what the waiter takes is its own
  }
}
