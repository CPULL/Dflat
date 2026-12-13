using System.Text;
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
        && !makingPromise && !InStdlibClass()) {
      throw Error("a promise is made by the call that gives it (readAsync, spec 20.18), not by promise<T>(...)", call);
    }
  }

  // ---------------------------------------------------------------- PromiseSource (spec 20.18.1)

  // the code compiled now is a class of the library, or a copy of a generic class of the library (promise<i32>, PromiseSource<Dog>)
  bool InStdlibClass() => currentFun?.Class is ClassInfo cls
    && (IsStdlibClass(cls) || classInstanceArgs.TryGetValue(cls.Name, out var instance) && stdlibNames.Contains(instance.Template.Name));

  // an instance of the class PromiseSource<T> of the library
  bool IsPromiseSource(string type) => classInstanceArgs.TryGetValue(type, out var instance) && instance.Template.Name == "PromiseSource" && stdlibNames.Contains("PromiseSource");

  // source.fire(value), source.fail(ex): the promise of the source fires once; a second time raises YouCanPromiseOnlyOnceException
  Expr? PromiseSourceCall(Node call, Scope scope) {
    if (call.Children[0] is { Kind: "Member", Text: "fire" or "fail" } member && call.Children[0].Children.Count == 1) {
      if (!TasksMode || !stdlibNames.Contains("PromiseSource")) {
        return null;
      }
      if (member.Children[0] is { Kind: "Name" } owner && scope.Find(owner.Text!) == null && currentClass?.Fields.Any(f => f.Name == owner.Text) != true) {
        return null;   // a name that is not a variable or a field: a class, a namespace
      }
      var receiver = ExprOf(member.Children[0], scope);
      string type = receiver.Type;
      if (!IsPromiseSource(type)) {
        return null;
      }
      var args = call.Children[1].Children;
      if (args.Count != 1 || args[0].Kind == "NamedArg") {
        throw Error($"{member.Text} takes one value: source.{member.Text}({(member.Text == "fire" ? "value" : "ex")}) (spec 20.18.1)", call);
      }
      // the handle of the source: the receiver is read once, through its property sourceHandle
      var handle = MethodCall(ObjInfo(type), "get_sourceHandle", TempObject(receiver).Code, false, new List<Node>(), scope, call);
      string h = NewTemp();
      string raise = $"df_raise(&df_desc_YouCanPromiseOnlyOnceException, {fn!.NameConst}); {RaiseJump}";
      if (member.Text == "fail") {
        string error = SourceErrorCode(args[0], scope, call);
        string e = NewTemp();
        return new Expr($"({{ uint64_t {h} = {handle.Code}; df_exception* {e} = {error}; if (!df_psource_fail({h}, {e})) {{ df_exc_release({e}); {raise} }} }})", "void");
      }
      string valueType = classInstanceArgs[type].Args[0];
      if (!AsyncValueType(valueType)) {
        throw Error(HoldsCountedOrWeak(valueType) ? $"a promise cannot carry {DisplayName(valueType)}: counted and weak values, and what holds them, are compile errors (spec 20.18)"
          : $"a promise of {DisplayName(valueType)} is not built yet (spec 20.18)", call);
      }
      if (TaskGiveOwnedType(valueType) && CheckHandOver(args[0], call,
          name => $"'{name}' is used after this fire: the waiter owns what the promise gives, write fire(->{name}) to give it away or fire({name}!) for a copy (spec 20.18.1)",
          what => $"fire gives {what}, which stays here: the waiter owns what the promise gives, write fire(->x) to give it away or fire(x!) for a copy (spec 20.18.1)")) {
        args[0] = Synthetic("Gift", args[0]).Add(args[0]);
      }
      var value = ExprOf(args[0], scope, valueType);
      string code = Convert(value, valueType, call);
      if (valueType == "string") {
        code = StrOwned(value, code);   // strings are values: the promise keeps its own (spec 20.1)
      } else if (valueType == "string?") {
        code = OptStrItem(value, code);
      } else if (IsFunType(valueType)) {
        code = FnOwned(value with { Code = code });
      }
      string drop = PromiseDropOf(valueType);
      string v = NewTemp();
      string undo = drop == "NULL" ? "" : $"{drop}(&{v}); ";
      return new Expr($"({{ uint64_t {h} = {handle.Code}; {CType(valueType)} {v} = {code}; "
        + $"if (!df_psource_fire({h}, &{v}, sizeof({v}), {drop})) {{ {undo}{raise} }} }})", "void");
    }
    if (call.Children[0] is { Kind: "GenericRef" } made && made.Children[0] is { Kind: "Name", Text: "PromiseSource" } && stdlibNames.Contains("PromiseSource")
        && call.Children[1].Children.Count > 0 && !InStdlibClass()) {
      throw Error("PromiseSource<T>() takes no arguments: it makes a new promise (spec 20.18.1)", call);
    }
    return null;
  }

  // the exception of source.fail(ex): the promise owns it (spec 20.18.1), with the rule of fire: a new exception, ->ex, ex!, or a variable
  // nothing uses after (it moves). The exception of a catch can be given or copied this way (spec 15.1)
  string SourceErrorCode(Node arg, Scope scope, Node at) {
    while (arg.Kind == "Paren") {
      arg = arg.Children[0];
    }
    if (arg.Kind == "Gift" && ExceptionVariable(arg.Children[0], scope) is VarInfo given) {
      return TakeException(given);
    }
    if (arg.Kind == "Copy" && ExceptionVariable(arg.Children[0], scope) is not null || arg.Kind == "Copy" && IsExceptionValue(arg.Children[0], scope)) {
      var source = ExprOf(arg.Children[0], scope);
      string from = NewTemp();
      excCopyUsed = true;
      return $"({{ const df_exception* {from} = (const df_exception*)({source.Code}); if ({from} == NULL) {{ df_raise(&df_desc_NullPointerException, {fn!.NameConst}); {RaiseJump} }} df_exc_copy_any({from}); }})";
    }
    if (ExceptionVariable(arg, scope) is VarInfo named) {
      string variable = arg.Text!;
      bool catchVariable = catchCaughtVars.ContainsKey(named.CName);
      if (!catchVariable && !IsOwnLocal(variable)) {
        throw Error($"fail gives '{variable}', which stays here: the promise owns the exception, write fail(->{variable}) to give it away or fail({variable}!) for a copy (spec 20.18.1)", at);
      }
      // the variable of a catch lives in its catch: only the code after the fail in that catch can use it again
      Node? root = catchVariable ? catchBlocks[named.CName] : currentFun?.Node;
      if (root == null || UsedAfter(root, at, variable)) {
        throw Error($"'{variable}' is used after this fail: the promise owns the exception, write fail(->{variable}) to give it away or fail({variable}!) for a copy (spec 20.18.1)", at);
      }
      return TakeException(named);
    }
    if (arg.Kind == "Call" && Path(arg.Children[0]) is string name) {
      // fail(MyException("message", 3)), fail(Exception("message")): a new exception, made as throw makes it (spec 15.2)
      if (classes.TryGetValue(name, out var cls) && cls.IsException) {
        var created = ExprOf(arg, scope);
        string obj = NewTemp();
        return $"({{ {CType(name)} {obj} = {created.Code}; free({obj}->function); {obj}->function = df_cstr_truncated({fn!.NameConst}, strlen({fn.NameConst}), 1024); "
          + $"df_exc_trace((df_exception*){obj}); (df_exception*){obj}; }})";
      }
      if (ExceptionId(name) is int id && id >= 0) {
        var args = arg.Children[1].Children;
        if (args.Count > 1 || args.Any(a => a.Kind == "Named")) {
          throw Error($"{ExceptionName(id)} takes only an optional message", at);
        }
        var messageExpr = args.Count == 1 ? ExprOf(args[0], scope, "string") : (Expr?)null;
        string message = messageExpr is Expr written ? Convert(written, "string", at) : "df_str_lit(\"\", 0)";
        string text = NewTemp();
        string made = NewTemp();
        // the exception keeps a C copy of the message: a new message string ends here
        string release = messageExpr is not Expr g || FreshCode(g, message) == "true" ? $"df_str_free({text}); " : "";
        return $"({{ df_string {text} = {message}; df_exception* {made} = df_new_exception(&df_desc_{ExceptionName(id)}, df_view({text}).p, df_str_len({text}), {fn!.NameConst}); {release}{made}; }})";
      }
    }
    var error = ExprOf(arg, scope);
    if (error.Type != "Exception" && !IsExceptionClass(error.Type)) {
      throw Error($"fail takes an exception, not {DisplayName(error.Type)} (spec 20.18.1)", at);
    }
    if (!error.Fresh) {
      throw Error("the promise owns the exception of fail: give a new one, fail(Exception(\"...\")), or ->ex (spec 20.18.1)", at);
    }
    return $"(df_exception*)({error.Code})";
  }

  // a variable that holds an exception (a catch variable, a local, a parameter, a field), or null
  VarInfo? ExceptionVariable(Node node, Scope scope) =>
    node.Kind == "Name" && scope.Find(node.Text!) is VarInfo held && (held.Type == "Exception" || IsExceptionClass(held.Type)) ? held : null;

  bool IsExceptionValue(Node node, Scope scope) => TryExprType(node, scope) is string type && (type == "Exception" || IsExceptionClass(type));

  // ->ex for fail: the variable lets the exception go; the exception of a catch is no longer ended by the catch
  string TakeException(VarInfo held) {
    string taken = NewTemp();
    string leaves = catchCaughtVars.TryGetValue(held.CName, out var caught) ? $" {caught} = NULL;" : "";
    return $"({{ df_exception* {taken} = (df_exception*){held.CName}; if ({taken} == NULL) {{ df_raise(&df_desc_NullPointerException, {fn!.NameConst}); {RaiseJump} }} {held.CName} = NULL;{leaves} {taken}; }})";
  }

  readonly Dictionary<string, string> catchCaughtVars = new();   // the C variable of a catch variable -> the exception the catch ends (EmitCatch)
  readonly Dictionary<string, Node> catchBlocks = new();          // the C variable of a catch variable -> the block of its catch
  readonly HashSet<Node> catchFailGifts = new(ReferenceEqualityComparer.Instance);   // ->ex of a catch variable in x.fail(->ex): only a PromiseSource takes it
  bool excCopyUsed;   // fail(ex!): the copies of the exceptions are emitted (ExceptionCopyFunctions)

  // fail(ex!): a copy of the exception with its own message and trace; an exception class copies its fields as a clone does (spec 20.18.1)
  void ExceptionCopyFunctions(StringBuilder protos, StringBuilder bodies) {
    if (!excCopyUsed) {
      return;
    }
    cloneUsed = true;
    protos.Append("static df_exception* df_exc_copy_any(const df_exception* from);\n");
    var dispatch = new StringBuilder();
    foreach (var cls in classes.Values.Where(c => c.IsException && !c.IsTrait)) {
      string name = $"df_exccopy_{cls.Name}";
      bodies.Append($"static df_exception* {name}(const df_exception* p) {{\n");
      bodies.Append($"  const {cls.StructName}* o = (const {cls.StructName}*)p;\n  {cls.StructName}* c = ({cls.StructName}*)df_calloc(1, sizeof({cls.StructName}));\n");
      bodies.Append("  df_exc_copy_into((df_exception*)c, p);\n");
      foreach (var field in AllInstanceFields(cls).Where(f => !f.Hidden && !ExceptionMembers.Contains(f.Name))) {
        string source = $"o->{field.CName}";
        string copied = field.IsCounted ? $"df_rc_use({source})" : field.IsWeak ? $"df_rc_weak({source})" : CloneValue(source, field.Type, field.At);
        bodies.Append($"  c->{field.CName} = {copied};\n");
      }
      bodies.Append("  (void)o;\n  return (df_exception*)c;\n}\n");
      dispatch.Append($"  if (from->cls == (const df_class*)&{cls.Descriptor}) {{\n    return {name}(from);\n  }}\n");
    }
    bodies.Append("static df_exception* df_exc_copy_any(const df_exception* from) {\n").Append(dispatch);
    bodies.Append("  df_exception* copy = (df_exception*)df_alloc(sizeof(df_exception));\n  df_exc_copy_into(copy, from);\n  return copy;\n}\n");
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
  // a handle without a destructor is a plain identifier, as a number: the promise of a C library gives it (spec 22.9)
  bool AsyncValueType(string t) => !HoldsCountedOrWeak(t) && !IsValueLend(t)
    && (TaskCallValueType(t) || IsHandle(t) && !IsOwnedHandle(t) || IsFunType(t) || t.EndsWith("?") && TaskCallValueType(t[..^1]) || IsClass(t) || IsArr(t) || IsTuple(t) && TupleElems(t).All(e => AsyncValueType(e.Type)) || IsStruct(t));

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

  // the waiter owns what an async method gives (spec 20.18): a new object, ->x, x! or a local of the method moves to it; nothing is copied in
  // secret, so a field of the task or anything else the task keeps is a compile error
  void CheckAsyncResult(FunSig f, Node at) {
    var locals = new Dictionary<string, Node>();
    CollectDeclarations(f.Node, locals);
    Node? kept = null;
    if (IsClass(f.Ret) && !f.ReturnsOwned) {
      kept = CollectReturns(f.Node).FirstOrDefault(r => r.Children.Count > 0 && ReturnKind(r.Children[0], locals, new Dictionary<FunSig, int>()) == false);
    } else if (IsArr(f.Ret)) {
      kept = CollectReturns(f.Node).FirstOrDefault(r => r.Children.Count == 1 && !AsyncArrayGiven(r.Children[0], locals));
    }
    if (IsClass(f.Ret) && !f.ReturnsOwned || kept != null) {
      string what = kept?.Children[0] is { Kind: "Name" } name ? $"'{name.Text}'" : $"{Article(f.Ret)} {DisplayName(f.Ret)}";
      throw Error($"{f.Name.Split('.')[^1]} gives {what}, which the task keeps: the waiter owns what it receives, write return ->x to give it away or return x! for a copy (spec 20.18)", kept ?? f.Node);
    }
  }

  // an array an async method can give: new, ->x, x!, or a local of the method (the parameters and the fields are kept)
  static bool AsyncArrayGiven(Node value, Dictionary<string, Node> locals) => value.Kind switch {
    "Paren" => AsyncArrayGiven(value.Children[0], locals),
    "Gift" or "Copy" or "List" or "Null" or "Call" => true,
    "Index" => value.Children[0].Kind == "GenericRef",
    "Name" => locals.ContainsKey(value.Text!),
    _ => false,
  };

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
      CheckWaitDefault(defaultNode, n, ret);
      var fallback = ExprOf(defaultNode.Children[0], scope, ret);
      string note = NewTemp();
      string waitCode = WaitOne(n, waited, "NULL, 0", timeoutNode, null, fired, scope, note);
      string other = Convert(fallback, ret, defaultNode);
      if (AsyncOwnedType(ret) && !TaskGiveOwnedType(ret) && !fallback.Fresh && fallback.Type != "null" && !IsStaticStr(other)) {
        // a string or a function value the block lends: the waiter gets its own copy (strings are values); objects, arrays and owning
        // structs are given or copied by the code (CheckWaitDefault)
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
