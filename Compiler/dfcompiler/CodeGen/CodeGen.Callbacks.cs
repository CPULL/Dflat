using System.Text;
using dfparser;

namespace dfcompiler;

// Callbacks (spec 22): a pointer to a Dflat function that C calls. The .dflib declares the type of the callback with its calling
// convention, alias [stdcall] fun i64(Hwnd, u32) as WndProc (the library convention when none is written); the program makes the
// pointer with pointer.to(onKey(i32, *char)), naming the function and the types of its parameters, which choose among the overloads.
//
// Inside the compiler the pointed type is "[conv]fun(R)(P1,P2)" (the C type df_cbfn, one byte, so the pointer struct of spec 12.1 can hold
// it): the pointer is a pointer<[conv]fun(R)(P)>, with the cursor on a small C function written here, df_cbN, which has the convention and
// the C types of the callback and calls the Dflat function. Only plain functions and static methods; their parameters and result are plain
// C values (numbers, bool, addr, handles, pointers, struct<fixed> / <compact>). C cannot receive an exception: a function that can let a
// non-silent exception out is a compile error, a silent one stops in the wrapper as at any caller (spec 15.4).
public sealed partial class CodeGen {
  // how the runtime goes into this unit (spec 15.8, RuntimeLinkage.cs)
  // a library build declares the runtime and the stdlib of the program it is linked with (spec 15.8)
  // a program that links compiled libraries defines it for them (exported)
  public RuntimeLinkageMode RuntimeMode { get; set; } = LibraryBuild != null ? RuntimeLinkageMode.Imported
    : RuntimeLinkage.Forced ?? (LinkedLibraries.Count > 0 ? RuntimeLinkageMode.Exported : RuntimeLinkageMode.Static);

  // the compiled Dflat libraries the program links (spec 15.8, Dfi.cs): the runtime chunks and the stdlib parts they need are in the program
  internal static IReadOnlyList<CompiledLibrary> LinkedLibraries { get; set; } = new List<CompiledLibrary>();

  // the multitasking runtime (spec 20.0): the program imports Root.Tasks or links a library built with it. The runtime chunk "tasks"
  // defines DF_TASKS in the generated C, and a library build lists it in its interface
  public static bool TasksMode { get; set; }

  // the stdlib written in Dflat goes with the runtime (spec 15.8): its functions (the copies of its generics included) and the records of
  // its classes are defined in the program and only declared in a compiled library. Its lambdas and pure helpers (printers, vtables, array
  // helpers) stay in each unit: their names are numbered in the unit, or they hold no state
  readonly HashSet<string> stdlibSymbols = new();

  readonly HashSet<string> stdlibNames = new();
  readonly HashSet<string> stdlibEnums = new();   // the enums of the stdlib preludes   // the classes, traits and functions of the stdlib preludes written with ordinary lines

  bool IsStdlibClass(ClassInfo cls) => (cls.Node.Line >= LibraryLine || stdlibNames.Contains(cls.Name)
      || classInstanceArgs.TryGetValue(cls.Name, out var instance) && stdlibNames.Contains(instance.Template.Name))   // promise<u32?>, PromiseSource<i64>
    && !IsLibraryLocalCopy(cls);

  bool IsSharedStdlib(FunSig f) => f.LambdaCtx == null && !f.IsExtern
    && (f.Class != null ? IsStdlibClass(f.Class) : f.Node.Line >= LibraryLine || stdlibNames.Contains(f.Name));

  // a library build: a copy of a stdlib generic over a type the interface does not hold (a class or a struct of the library that is
  // not public: vec<RxSet>) is the library's own. The library defines it (its code, its record, its id), and it is not listed for the
  // program, which could not make it: it does not know the type (spec 15.8)
  bool IsLibraryLocalCopy(ClassInfo cls) =>
    LibraryBuild != null && classInstanceArgs.TryGetValue(cls.Name, out var instance) && instance.Args.Any(MentionsLibraryLocalType);

  bool MentionsLibraryLocalType(string type) {
    foreach (System.Text.RegularExpressions.Match name in System.Text.RegularExpressions.Regex.Matches(type, @"[A-Za-z_][A-Za-z0-9_]*")) {
      Node? declared = classes.TryGetValue(name.Value, out var cls) ? cls.Node : structs.TryGetValue(name.Value, out var st) ? st.Node : null;
      if (declared != null && declared.Line < LibraryLine && SourceMap.LibraryOf(declared.Line) == LibraryBuild && !ModsOf(declared).Contains("public")) {
        return true;
      }
      if (classes.TryGetValue(name.Value, out var nested) && classInstanceArgs.TryGetValue(nested.Name, out var inner) && inner.Args.Any(MentionsLibraryLocalType)) {
        return true;   // vec<vec<RxSet>>: a copy over a local copy
      }
    }
    return false;
  }

  string StdlibLinkage(string code) =>
    RuntimeMode == RuntimeLinkageMode.Static ? code : RuntimeLinkage.Apply(code, RuntimeMode, stdlibSymbols.Contains);

  readonly Dictionary<string, string> callbackConventions = new();   // a callback type of a .dflib → its calling convention
  readonly Dictionary<string, int> callbackIds = new();               // a pointed type [conv]fun(...) → its number (C names)
  readonly Dictionary<(string Fun, string Pointee), string> callbackWrapperNames = new();
  readonly StringBuilder callbackWrappers = new();                    // after every prototype: they call the Dflat functions
  readonly HashSet<FunSig> nonSilentLeakers = new();                  // the functions a non-silent exception can leave (CodeGen.Leaks.cs)
  int callbackSignatureDepth;                                         // resolving the types of a callback: *arr<char> is *char there

  static bool IsCallbackPointee(string pointed) => pointed.StartsWith('[') && pointed.Contains("]fun(");
  static bool IsCallbackPointer(string type) => IsPointer(type) && IsCallbackPointee(PointedType(type));

  static (string Convention, string Fun) CallbackParts(string pointee) {
    int close = pointee.IndexOf(']');
    return (pointee[1..close], pointee[(close + 1)..]);
  }

  // alias [stdcall] fun i32(i32) as Name: a function type; in a .dflib it is also the type of a callback, with its convention
  void RegisterFunAlias(Node a, Node funType) {
    var native = a.Children.FirstOrDefault(child => child.Kind == "Native");
    if (native != null) {
      callbackSignatureDepth++;
    }
    string fun;
    try {
      fun = ResolveFunType(funType);
    } finally {
      if (native != null) {
        callbackSignatureDepth--;
      }
    }
    typeAliases.SetEverywhere(a.Text!, fun);   // a callback type: a declaration, seen everywhere (spec 22)
    if (native != null) {
      callbackConventions[a.Text!] = native.Text ?? "cdecl";
      callbackAliasNodes.Add((fun, a));   // checked once the structs are known (CheckCallbackAliases)
    }
  }

  readonly List<(string Fun, Node At)> callbackAliasNodes = new();

  void CheckCallbackAliases() {
    foreach (var (fun, at) in callbackAliasNodes) {
      CheckCallbackSignature(fun, at);
    }
  }

  // pointer<WndProc>, pointer<fun i32(i32)>: the pointed type of a callback pointer; null when the type argument is no function type
  string? CallbackPointee(Node pointedNode, Node at, bool writable) {
    string? pointee = null;
    string? shown = null;
    if (pointedNode is { Kind: "Type", Children.Count: 0 } named && StripLibraryQualifier(named.Text!, named.Line) is string name && typeAliases.TryGetValue(name, named, out var aliased) && IsFunType(aliased)) {
      pointee = $"[{callbackConventions.GetValueOrDefault(name, "cdecl")}]{aliased}";
      shown = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;
    } else if (pointedNode.Kind == "FunType") {
      callbackSignatureDepth++;
      try {
        string fun = ResolveFunType(pointedNode);
        pointee = $"[cdecl]{fun}";
        shown = FunDisplay(fun);
      } finally {
        callbackSignatureDepth--;
      }
    }
    if (pointee == null) {
      return null;
    }
    if (writable) {
      throw Error("a callback pointer is not writable: pointer<F>, not pointer<&F> (spec 22)", at);
    }
    CheckCallbackSignature(CallbackParts(pointee).Fun, at);
    NoteCallbackDisplay(pointee, shown!);
    return pointee;
  }

  void NoteCallbackDisplay(string pointee, string shown) {
    displayNames.TryAdd(pointee, shown);
    displayNames.TryAdd(PointerType(pointee, false), $"pointer<{shown}>");
  }

  int CallbackId(string pointee) {
    if (!callbackIds.TryGetValue(pointee, out int id)) {
      id = callbackIds.Count;
      callbackIds[pointee] = id;
    }
    return id;
  }

  // what C can give to a callback and take back from it (spec 22)
  bool IsCallbackValue(string type) =>
    IsNumeric(type) || type is "bool" or "addr" || IsHandle(type) || IsStruct(type) && structs[type].Layout != null;

  void CheckCallbackSignature(string fun, Node at) {
    var (ret, ps) = FunParts(fun);
    foreach (string p in ps) {
      if (p.StartsWith("->") || p.StartsWith('&') || IsCountedType(p) || IsWeakType(p)) {
        throw Error($"the parameters of a callback are plain C values, not {DisplayName(p)} (spec 22)", at);
      }
      if (IsPointer(p)) {
        continue;   // a pointer, a callback pointer too: C gives its address
      }
      if (!IsCallbackValue(p)) {
        throw Error(p == "char"
          ? "a callback takes no char: a C char is an i8 or a u8, a C text a *char (spec 22)"
          : $"a callback takes numbers, bool, addr, handles, pointers and struct<fixed> / <compact>, not {DisplayName(p)} (spec 22)", at);
      }
    }
    if (ret != "void" && !IsCallbackValue(ret)) {
      throw Error($"a callback returns a number, bool, addr, a handle or a struct<fixed> / <compact>, not {DisplayName(ret)} (spec 22)", at);
    }
  }

  // the calling convention in a C declaration: nothing for cdecl (the C default), otherwise a macro that is empty where the keyword means
  // nothing: only 32-bit x86 has several conventions, vectorcall exists on x64 Windows too (spec 22)
  string ConventionKeyword(string? convention) {
    if (convention is null or "cdecl") {
      return "";
    }
    if (conventionsDefined.Add(convention)) {
      string condition = convention == "vectorcall" ? "defined(_WIN32) && (defined(__i386__) || defined(__x86_64__))" : "defined(__i386__)";
      typeDefs.Append($"#if {condition}\n#define DF_CC_{convention} __attribute__(({convention}))\n#else\n#define DF_CC_{convention}\n#endif\n");
    }
    return $"DF_CC_{convention} ";
  }

  // the C type of a parameter of a callback, as C sees it
  string CallbackCParam(string type) {
    if (IsPointer(type)) {
      return (IsWritablePointer(type) ? "" : "const ") + CType(PointedType(type)) + "*";
    }
    return CType(type);
  }

  // typedef R (conv *df_cbtN)(P...): the C function pointer of a callback type
  string CallbackFnType(string pointee) {
    string name = $"df_cbt{CallbackId(pointee)}";
    if (definedTypes.Add(name)) {
      var (convention, fun) = CallbackParts(pointee);
      var (ret, ps) = FunParts(fun);
      string keyword = ConventionKeyword(convention);
      string list = ps.Count == 0 ? "void" : string.Join(", ", ps.Select(CallbackCParam));
      typeDefs.Append($"typedef {(ret == "void" ? "void" : CType(ret))} ({keyword}*{name})({list});\n");
    }
    return name;
  }

  // pointer.to(onKey(i32, *char)): the callback pointer; expected (a pointer<WndProc> parameter or variable) gives the convention
  Expr FunRefPointer(Node funRef, Scope scope, string? expected) {
    string name = funRef.Text!;
    string shownName = name;
    if (scope.Find(name) != null) {
      throw Error($"'{name}' is a variable: a callback is a plain function or a static method; lambdas come later (spec 22)", funRef);
    }
    var typeNodes = funRef.Children.First(child => child.Kind == "ParamTypes").Children;
    var types = new List<string>();
    callbackSignatureDepth++;
    try {
      foreach (var typeNode in typeNodes) {
        if (typeNode.Kind == "ModeType") {
          throw Error($"the parameters of a callback are plain C values: pointer.to({shownName}(T, ...)) names their types alone (spec 22)", typeNode);
        }
        types.Add(ResolveType(typeNode));
      }
    } finally {
      callbackSignatureDepth--;
    }
    string written = $"{shownName}({string.Join(", ", types.Select(DisplayName))})";
    if (genericFuns.ContainsKey(name)) {
      throw Error($"'{name}' is generic: a callback is one function, not a generic one (spec 22)", funRef);
    }
    if (!funs.TryGetValue(name, out var overloads)) {
      throw Error($"unknown function '{name}' in pointer.to({written}) (spec 22)", funRef);
    }
    var f = overloads.FirstOrDefault(candidate => candidate.Params.Count == types.Count && candidate.Params.Zip(types).All(pair => pair.First.Type == pair.Second));
    if (f == null) {
      throw Error($"no function {written}: the types in pointer.to(...) are the types of its parameters, in order (spec 22)", funRef);
    }
    if (f.IsExtern) {
      throw Error($"'{name}' is a native: it is already a C function; a callback is a Dflat function (spec 22)", funRef);
    }
    if (f.Class != null && !f.IsStatic || f.Struct != null && !f.IsStatic || f.LambdaCtx != null) {
      throw Error($"'{name}' is a method: a callback is a plain function or a static method (spec 22)", funRef);
    }
    foreach (var p in f.Params) {
      if (p.Ref == 2 || p.IsWritable || p.IsWeak || p.IsVariadic || p.IsParent || p.IsGift && Giftable(p.Type)) {
        throw Error($"'{p.Name}' of {written} is not a plain parameter: C gives a callback plain values (spec 22)", funRef);
      }
    }
    if (nonSilentLeakers.Contains(f)) {
      throw Error($"{written} can let an exception out, and C cannot receive it: catch it inside the function to use it as a callback (spec 22)", funRef);
    }
    string fun = MakeFunType(f.Ret, types);
    CheckCallbackSignature(fun, funRef);
    string convention = "cdecl";
    if (expected != null && IsCallbackPointer(expected) && CallbackParts(PointedType(expected)) is var wanted && wanted.Fun == fun) {
      convention = wanted.Convention;
    }
    string pointee = $"[{convention}]{fun}";
    NoteCallbackDisplay(pointee, FunDisplay(fun));
    string type = PointerType(pointee, false);
    string wrapper = CallbackWrapper(f, pointee);
    string cType = CType(type);
    return new Expr($"(({cType}){{ (df_cbfn*)(void*){wrapper}, (df_cbfn*)(void*){wrapper}, 1, NULL }})", type);
  }

  (FunSig Sig, bool CaptureFree)? lastLambda;   // the last lambda LambdaExpr made

  // pointer.to((i32 a, i32 b) { a * b }): a lambda without captures (constants and enums are not captures) as a callback; its result
  // type comes from the callback type expected (a parameter, a typed variable), void without one (spec 22)
  Expr LambdaPointer(Node lambdaNode, Scope scope, string? expected) {
    string? wantedFun = expected != null && IsCallbackPointer(expected) ? CallbackParts(PointedType(expected)).Fun : null;
    callbackSignatureDepth++;
    try {
      lastLambda = null;
      LambdaExpr(lambdaNode, scope, wantedFun);
    } finally {
      callbackSignatureDepth--;
    }
    var (f, captureFree) = lastLambda!.Value;
    if (!captureFree) {
      throw Error("a lambda with captures cannot be a callback: its body uses only its parameters, constants and enums; C reaches the data of the program through the user data, (addr)obj (spec 22)", lambdaNode);
    }
    foreach (var p in f.Params) {
      if (p.Ref == 2 || p.IsWritable || p.IsWeak || p.IsVariadic || p.IsGift && Giftable(p.Type)) {
        throw Error($"'{p.Name}' is not a plain parameter: C gives a callback plain values (spec 22)", lambdaNode);
      }
    }
    string fun = MakeFunType(f.Ret, f.Params.Select(p => p.Type));
    CheckCallbackSignature(fun, lambdaNode);
    string convention = "cdecl";
    if (expected != null && IsCallbackPointer(expected) && CallbackParts(PointedType(expected)) is var wanted && wanted.Fun == fun) {
      convention = wanted.Convention;
    }
    string pointee = $"[{convention}]{fun}";
    NoteCallbackDisplay(pointee, FunDisplay(fun));
    string type = PointerType(pointee, false);
    string wrapper = CallbackWrapper(f, pointee);
    return new Expr($"(({CType(type)}){{ (df_cbfn*)(void*){wrapper}, (df_cbfn*)(void*){wrapper}, 1, NULL }})", type);
  }

  // (addr)obj: the address of an object, for C to give back as user data (safe); (T)a: an addr read as the object T, only in unsafe code.
  // The object is not owned by what the cast gives: keeping it alive while C holds the address is the job of the program (spec 22)
  Expr? UserDataCast(Expr e, string to, Node n) {
    if (to == "addr" && IsClass(e.Type)) {
      if (IsCountedType(e.Type) || IsWeakType(e.Type)) {
        throw Error($"(addr) takes a plain object, not {DisplayName(e.Type)} (spec 22)", n);
      }
      if (e.Fresh) {
        throw Error("(addr) of a new object: nothing would keep it alive; keep it in a variable first (spec 22)", n);
      }
      return new Expr($"((void*)({e.Code}))", "addr");
    }
    if (e.Type == "addr" && IsClass(to)) {
      if (IsCountedType(to) || IsWeakType(to)) {
        throw Error($"an addr is read as a plain object, not {DisplayName(to)} (spec 22)", n);
      }
      if (!InUnsafe && !LibraryCode) {
        throw Error($"({DisplayName(to)})a reads an address as an object the compiler cannot check: only in unsafe code (unsafe {{ }}, an unsafe function or class) (spec 22)", n);
      }
      return new Expr($"(({CType(to)})({e.Code}))", to);
    }
    return null;
  }

  // (pointer<Proc>)a: the addr of a C function becomes a callback pointer, only in unsafe code: the signature cannot be checked (spec 22)
  Expr CallbackFromAddr(Expr e, string to, Node n) {
    if (!InUnsafe && !LibraryCode) {
      throw Error($"({DisplayName(to)})a makes a function pointer the compiler cannot check: only in unsafe code (unsafe {{ }}, an unsafe function or class) (spec 22)", n);
    }
    string temp = NewTemp();
    return new Expr($"({{ df_cbfn* {temp} = (df_cbfn*)(void*)({e.Code}); ({CType(to)}){{ {temp}, {temp}, {temp} ? 1 : 0, NULL }}; }})", to);
  }

  // fp(1, 2): a call through a callback pointer, with the convention and the C types of its type; a null one raises NullPointerException
  Expr CallbackPointerCall(Expr callee, List<Node> args, Scope scope, Node at) {
    string pointee = PointedType(callee.Type);
    var (ret, types) = FunParts(CallbackParts(pointee).Fun);
    if (args.Any(arg => arg.Kind == "Named")) {
      throw Error("a callback pointer takes its arguments by position", at);
    }
    if (args.Count != types.Count) {
      throw Error($"this callback takes {types.Count} argument{(types.Count == 1 ? "" : "s")}, not {args.Count} ({DisplayName(callee.Type)})", at);
    }
    var codes = new List<string>();
    for (int i = 0; i < args.Count; i++) {
      var value = ExprOf(args[i], scope, types[i]);
      string code = Convert(value, types[i], args[i]);
      codes.Add(IsPointer(types[i]) ? $"({CallbackCParam(types[i])})({code}).cur" : code);
    }
    codes = ArgsInOrder(args.Cast<Node?>().ToList(), codes, out string prefix);
    string temp = NewTemp();
    string call = $"(({CallbackFnType(pointee)})(void*){temp}.cur)({string.Join(", ", codes)})";
    return new Expr($"({{ {prefix}{CType(callee.Type)} {temp} = {callee.Code}; if (!{temp}.cur) {{ df_raise(&df_desc_NullPointerException, {fn!.NameConst}); {RaiseJump} }} {call}; }})", ret);
  }

  // the C function C calls: the convention and the C types of the callback, a call of the Dflat function inside
  string CallbackWrapper(FunSig f, string pointee) {
    if (callbackWrapperNames.TryGetValue((f.CName, pointee), out var known)) {
      return known;
    }
    string name = $"df_cb{callbackWrapperNames.Count}";
    callbackWrapperNames[(f.CName, pointee)] = name;
    var (convention, fun) = CallbackParts(pointee);
    var (ret, ps) = FunParts(fun);
    string keyword = ConventionKeyword(convention);
    var cParams = new List<string>();
    var args = new List<string>();
    for (int i = 0; i < ps.Count; i++) {
      string t = ps[i];
      cParams.Add($"{CallbackCParam(t)} a{i}");
      if (IsPointer(t)) {
        string elemC = CType(PointedType(t));
        args.Add($"(({CType(t)}){{ ({elemC}*)a{i}, ({elemC}*)a{i}, -1, NULL }})");   // unbounded: it comes from C (spec 12.1)
      } else if (IsByPointer(f.Params[i])) {
        args.Add($"&a{i}");
      } else {
        args.Add($"a{i}");
      }
    }
    string cRet = ret == "void" ? "void" : CType(ret);
    bool lambda = f.LambdaCtx != null;
    string call = lambda ? $"{f.CName}({string.Join(", ", args.Prepend("NULL"))})" : $"{f.CName}({string.Join(", ", args)})";   // a lambda: no context
    var sb = new StringBuilder();
    sb.Append($"static {cRet} {keyword}{name}({(cParams.Count == 0 ? "void" : string.Join(", ", cParams))}) {{\n");
    if (lambda) {
      // a lambda always returns its exception; C cannot receive one: a silent one stops here (spec 15.4), any other is unhandled
      if (ret == "void") {
        sb.Append($"  df_exception* e = {call};\n  if (e) {{ if (e->descriptor->silent) {{ df_exc_release(e); }} else {{ df_panic_unhandled(e); }} }}\n");
      } else {
        sb.Append($"  {ResultPair(cRet)} r = {call};\n  if (r.err) {{ if (r.err->descriptor->silent) {{ df_exc_release(r.err); }} else {{ df_panic_unhandled(r.err); }} }}\n  return r.value;\n");
      }
    } else if (PairReturn(f)) {
      // only a silent exception can come out (the others are a compile error): it stops here, as at any caller (spec 15.4)
      if (ret == "void") {
        sb.Append($"  df_exception* e = {call};\n  if (e) {{ df_exc_release(e); }}\n");
      } else {
        sb.Append($"  {ResultPair(cRet)} r = {call};\n  if (r.err) {{ df_exc_release(r.err); }}\n  return r.value;\n");
      }
    } else if (ret == "void") {
      sb.Append($"  {call};\n");
    } else {
      sb.Append($"  return {call};\n");
    }
    sb.Append("}\n");
    callbackWrappers.Append(sb);
    return name;
  }
}
