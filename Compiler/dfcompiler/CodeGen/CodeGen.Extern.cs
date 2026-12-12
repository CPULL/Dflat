using System.Text;
using dfparser;

namespace dfcompiler;

// Extern C functions (spec 15.9): extern fun addr gfx_create() is a function of a C library. The program calls the wrapper dfx_<name>,
// which takes the Dflat values and calls the C function: a string becomes a const char* (UTF-8, ended by a 0, valid during the call), an
// arr<T> becomes a T* and a size_t length. The other types go as they are; addr is a void*.
public sealed partial class CodeGen {
  bool IsExternValueType(string type) => IsNumeric(type) || type is "bool" or "addr" || IsHandle(type) || IsStruct(type) && structs[type].Layout != null || IsPointer(type);   // a pointer: its cursor (spec 12.1)

  void CheckExtern(Node funNode, ClassInfo? cls, string? enumName, string ret, List<ParamSig> ps, bool noBody) {
    if (IsCallbackPointer(ret)) {
      throw Error("a C function gives a function pointer as an addr: cast it in unsafe code, (pointer<F>)a (spec 22)", funNode);
    }
    if (cls != null || enumName != null) {
      throw Error("an extern function is declared at the top level, not in a class or an enum", funNode);
    }
    if (!noBody) {
      throw Error("an extern function has no body: the C library gives it", funNode);
    }
    if (ret != "void" && !IsExternValueType(ret)) {
      throw Error(IsStruct(ret)
        ? $"a struct given to C needs a layout: struct<fixed> {ret} or struct<compact> {ret} (spec 11.1.5.6)"
        : $"an extern function returns a number, bool, addr or a struct<fixed> / <compact>, not {ret} (spec 15.9)", funNode);
    }
    var paramsNode = funNode.Children.First(child => child.Kind == "Params");
    if (ps.Count(param => IsPromiseSource(param.Type)) > 1) {
      throw Error("a native takes one PromiseSource: the arrays of the call are held by it (spec 22.9)", funNode);
    }
    foreach (var (param, node) in ps.Zip(paramsNode.Children)) {
      if (IsPromiseSource(param.Type)) {
        CheckNativeSource(funNode, param, node);   // the async operations of a C library (spec 22.9)
        continue;
      }
      if (param.IsVariadic && param == ps[^1]) {
        CheckCVariadicParam(param, node);   // the C '...' (spec 22)
        continue;
      }
      if (node.Kind != "Param" && !(node.Kind == "WritableRefParam" && IsHandle(param.Type)) || param.IsWeak) {
        throw Error($"the parameters of an extern function are plain values: '{param.Name}'", node);
      }
      bool ok = IsExternValueType(param.Type) || param.Type == "string"
        || IsArr(param.Type) && (IsNumeric(ArrElem(param.Type)) || ArrElem(param.Type) == "bool");
      if (IsStruct(param.Type) && structs[param.Type].Layout == null) {
        throw Error($"a struct given to C needs a layout: struct<fixed> {param.Type} or struct<compact> {param.Type} (spec 11.1.5.6)", node);
      }
      if (!ok) {
        throw Error($"'{param.Name}' is {param.Type}: an extern function takes numbers, bool, addr, string and arr of numbers (spec 15.9)", node);
      }
    }
  }

  // a PromiseSource<T> parameter (spec 22.9): only on a native of a .dfbind, given with ->, T a plain C value or a nullable of one
  void CheckNativeSource(Node funNode, ParamSig param, Node node) {
    if (!funNode.Children.Any(child => child.Kind == "Native")) {
      throw Error($"'{param.Name}' is a PromiseSource: only a native of a .dfbind takes one (spec 22.9)", node);
    }
    if (node.Kind != "GiftParam") {
      throw Error($"'{param.Name}' is a PromiseSource: C owns it, write ->{DisplayName(param.Type)} {param.Name} (spec 22.9)", node);
    }
    string valueType = classInstanceArgs[param.Type].Args[0];
    string plain = IsNullable(valueType) ? BaseOf(valueType) : valueType;
    if (!IsExternValueType(plain) || IsPointer(plain) || IsStruct(plain) && structs[plain].Layout == null) {
      throw Error($"a C library fires plain C values: a number, bool, addr, a handle, a struct<fixed> / <compact> or a nullable of one, not {DisplayName(valueType)}; "
        + "a promise of an object is made in Dflat (spec 22.9)", node);
    }
    NeedChunk("cpromise");
  }

  // the Failure: function of a binding build (spec 22.9): it makes the exception of a failed operation, on the thread of the waiter
  public static string? BindingFailure { get; set; }

  string? failureMaker;   // the C function the runtime calls with the code and the message

  string FailureMaker(Node at) {
    if (BindingFailure == null) {
      return "NULL";
    }
    if (failureMaker != null) {
      return failureMaker;
    }
    var candidates = funs.Values.SelectMany(list => list)
      .Where(f => f.Class == null && !f.IsExtern && (f.Name == BindingFailure || f.Name.EndsWith("." + BindingFailure))).ToList();
    const string form = "fun ->Exception name(i32 code, string message)";
    if (candidates.Count != 1) {
      throw Error(candidates.Count == 0
        ? $"Failure: names {BindingFailure}, which is not a function of the .dfbind: write {form} (spec 22.9)"
        : $"Failure: names {BindingFailure}, which has several overloads: keep one, {form} (spec 22.9)", at);
    }
    var maker = candidates[0];
    if (maker.Params.Count != 2 || maker.Params[0].Type != "i32" || maker.Params[1].Type != "string" || maker.Params.Any(p => p.Ref != 0 || p.IsGift)
        || maker.Ret != "Exception" && !IsExceptionClass(maker.Ret) || !maker.DeclaresGift) {
      throw Error($"the Failure: function {BindingFailure} is written {form} (spec 22.9)", maker.Node);
    }
    failureMaker = "df_cfail_maker";
    string call = $"{maker.CName}(code, message)";
    string body = PairReturn(maker)
      ? $"  {RetCType(maker)} r = {call};\n  return r.err ? r.err : (df_exception*)r.value;\n"
      : $"  return (df_exception*){call};\n";
    callbackWrappers.Append($"static df_exception* df_cfail_maker(int32_t code, df_string message) {{\n{body}}}\n");
    return failureMaker;
  }

  // string(addr) borrows a C text (UTF-8 ended by a 0) and never frees it; string(->addr) takes it and frees it with free() when the string
  // ends or changes; string(addr!) copies it at once and never frees it (spec 4.4.6, 15.9). The result is a string?: a null addr gives null,
  // and string s = string(p) takes "" for it. ->x empties the variable or field x (it no longer owns the text); ->f() takes the result.
  // A StringEncoding (UTF8 by default) can follow: any encoding but UTF8 reads the text in that encoding and copies it (taken: freed at once).
  // string(->h) on a handle made of addr takes the text and frees it with the freeing function of the handle (spec 4.4.6, 22.5)
  Expr StringFromAddr(List<Node> args, Scope scope, Node at) {
    const string forms = "string(addr) borrows a C text, string(->addr) takes it, string(addr!) copies it; a StringEncoding can follow (spec 4.4.6)";
    if (args.Count is < 1 or > 2 || args[0].Kind == "Named" || args.Count == 2 && args[1].Kind == "Named" && args[1].Text != "encoding") {
      throw Error($"string(...) takes one addr and an optional StringEncoding: {forms}", at);
    }
    var arg = args[0];
    bool owned = arg.Kind == "Gift";
    bool copied = arg.Kind == "Copy";
    var operand = owned || copied ? arg.Children[0] : arg;
    var value = ExprOf(operand, scope);
    if (IsPointer(value.Type) && PointedType(value.Type) is "char" or "u8" or "i8" && !owned) {
      value = new Expr($"((void*)({value.Code}).cur)", "addr");   // a C text a native gave as *char (spec 22): its address
    }
    string freer = "NULL";   // the text is freed with free()
    string? handleMove = null;
    if (handles.TryGetValue(value.Type, out var handle)) {
      string name = DisplayName(handle.Name);
      if (!owned) {
        throw Error($"a C text in a handle is taken with string(->h), which frees it with the freeing function of {name} (spec 4.4.6)", at);
      }
      if (handle.Base != "addr") {
        throw Error($"string(->h) takes a handle made of addr, the address of a C text: {name} is made of {handle.Base} (spec 4.4.6)", at);
      }
      if (handle.Free == null) {
        throw Error($"string(->h) frees the C text with the freeing function of its handle, and {name} has none: a fun with [~{name} name] (spec 4.4.6, 22.5)", at);
      }
      freer = HandleTextFreer(handle);
      handleMove = operand.Kind is "Name" or "Member" ? HandleMoveOut(operand, value.Type, scope, at) : value.Code;
    } else if (value.Type is not ("addr" or "null")) {
      throw Error($"string(...) takes an addr, not {value.Type}: {forms}", at);
    }
    string? encoding = null;
    if (args.Count == 2) {
      var encNode = args[1].Kind == "Named" ? args[1].Children[0] : args[1];
      var enc = ExprOf(encNode, scope);
      if (enc.Type != "StringEncoding") {
        throw Error($"the second argument of string(...) is a StringEncoding, not {enc.Type}: {forms}", args[1]);
      }
      encoding = enc.Code;
    }
    if (value.Type == "null") {
      return new Expr("((df_opt_string){0})", "string?", true);
    }
    string code = handleMove != null ? $"((void*)({handleMove}))" : value.Code;
    if (handleMove == null && owned && operand.Kind is "Name" or "Member" or "Index") {
      var target = LValue(operand, scope);
      if (target.IsConst) {
        throw Error("a const cannot be moved", operand);
      }
      string slot = NewTemp();
      string taken = NewTemp();
      code = $"({{ void** {slot} = &({target.Code}); void* {taken} = *{slot}; *{slot} = NULL; {taken}; }})";
    }
    if (encoding != null || copied) {
      NeedChunk("text");   // df_str_from_c_enc (RuntimeText.cs)
      return new Expr($"df_str_from_c_enc({code}, (int32_t)({encoding ?? "0"}), {(owned ? 1 : copied ? 2 : 0)}, {freer})", "string?", true);
    }
    return new Expr($"df_str_from_c_opt({code}, {(owned ? "true" : "false")}, {freer})", "string?", true);   // a null addr is null (spec 7.1)
  }

  readonly HashSet<string> handleTextFreers = new();   // the df_hfree_ functions already written

  // the C function a string calls to free a C text it took from a handle: it calls the freeing function of the handle (spec 4.4.6, 22.5)
  string HandleTextFreer(HandleInfo handle) {
    string fn = "df_hfree_" + new string(handle.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
    if (handleTextFreers.Add(fn)) {
      callbackWrappers.Append($"static void {fn}(void* p) {{\n  (void){handle.Free!.CName}(({CType(handle.Name)})p);\n}}\n");
    }
    return fn;
  }

  readonly HashSet<string> conventionsDefined = new();   // the DF_CC_ macros already written

  // the prototype of the C function and the wrapper the program calls
  string ExternDeclarations(FunSig f) {
    foreach (var pointerType in f.Params.Where(p => p.Pointer == 0 && IsPointer(p.Type)).Select(p => p.Type).Append(f.Ret).Where(IsPointer)) {
      CheckExternPointer(pointerType, f.Node);   // spec 12.1
    }
    string ret = f.Ret == "void" ? "void" : CType(f.Ret);
    string cRet = IsPointer(f.Ret) ? CType(PointedType(f.Ret)) + "*" : ret;   // a C pointer; the program gets it unbounded
    bool variadicPrototype = f.Params.Count > 0 && f.Params[^1].IsVariadic;   // the C function with '...': its prototype, no wrapper (spec 22)
    var cParams = new List<string>();
    foreach (var p in (variadicPrototype ? f.Params.Take(f.Params.Count - 1) : f.CVariadicFixed is int fixedCount ? f.Params.Take(fixedCount) : f.Params)) {
      if (IsCallbackPointer(p.Type)) {
        cParams.Add(CallbackFnType(PointedType(p.Type)));   // a callback: the C function pointer with its convention (spec 22)
      } else if (IsPromiseSource(p.Type)) {
        cParams.Add("dflat_promisesource*");   // the source C ends once (spec 22.9)
      } else if (IsPointer(p.Type)) {
        // only the cursor crosses (spec 12.1); a **T read-only is T* const* (the const goes after a pointed type that is itself a pointer)
        cParams.Add(IsWritablePointer(p.Type) ? CType(PointedType(p.Type)) + "*"
          : IsCPtr(PointedType(p.Type)) || CType(PointedType(p.Type)).EndsWith('*') ? CType(PointedType(p.Type)) + " const*" : "const " + CType(PointedType(p.Type)) + "*");   // also an addr handle (VkCommandBuffer)
      } else if (p.Pointer != 0) {
        cParams.Add((p.Pointer == 1 ? "const " : "") + CType(p.Type) + "*");
      } else if (p.Ref == 2) {
        cParams.Add(CType(p.Type) + "*");   // &Db db: C writes the handle (spec 22)
      } else if (p.Type == "string") {
        cParams.Add("const char*");
      } else if (IsArr(p.Type)) {
        cParams.Add(CType(ArrElem(p.Type)) + "*");
        cParams.Add("size_t");
      } else {
        cParams.Add(CType(p.Type));
      }
    }
    var sb = new StringBuilder();
    string symbol = f.CSymbol ?? f.Name;
    string convention = ConventionKeyword(f.Convention);   // the calling convention of a native (spec 22), defined with the types
    if (variadicPrototype) {
      sb.Append($"extern {cRet} {convention}{symbol}({string.Join(", ", cParams.Append("..."))});\n");
      return sb.ToString();
    }
    if (f.CVariadicFixed == null) {
      sb.Append($"extern {cRet} {convention}{symbol}({(cParams.Count == 0 ? "void" : string.Join(", ", cParams))});\n");
    }
    string wrapperParams = f.Params.Count == 0 ? "void" : string.Join(", ", f.Params.Select(p =>
      p.Pointer != 0 ? $"{(p.Pointer == 1 ? "const " : "")}{CType(p.Type)}* v_{p.Name}" : p.Ref == 2 ? $"{CType(p.Type)}* v_{p.Name}" : $"{CType(p.Type)} v_{p.Name}"));
    sb.Append($"static {ret} {f.CName}({wrapperParams}) {{\n");
    var args = new List<string>();
    var frees = new List<string>();
    if (f.Params.FirstOrDefault(p => IsPromiseSource(p.Type)) is ParamSig sourceParam) {
      // spec 22.9: C takes the usage of the source the Dflat object holds (the object ends here without failing the promise), the shape of T,
      // and the arrays of the call, held until C ends the source
      string maker = FailureMaker(f.Node);
      if (maker != "NULL") {
        sb.Insert(0, "static df_exception* df_cfail_maker(int32_t code, df_string message);\n");
      }
      string valueType = classInstanceArgs[sourceParam.Type].Args[0];
      bool nullable = IsNullable(valueType);
      string full = CType(valueType);
      string inner = CType(nullable ? BaseOf(valueType) : valueType);
      string source = "v_" + sourceParam.Name;
      sb.Append($"  dflat_promisesource* c_{sourceParam.Name} = df_cps_make({source}->m_handle, sizeof({full}), sizeof({inner}), "
        + $"{(nullable ? $"offsetof({full}, val)" : "0")}, {(nullable ? "true" : "false")}, {maker});\n");
      sb.Append($"  {source}->m_handle = 0;\n  {TuplePartDrop(sourceParam.Type, source)}\n");
      foreach (var p in f.Params) {
        if (IsArr(p.Type)) {
          sb.Append($"  df_cps_hold(c_{sourceParam.Name}, v_{p.Name}.p);\n");
        } else if (IsPointer(p.Type) && !IsCallbackPointer(p.Type) && p.Pointer == 0) {
          sb.Append($"  df_cps_hold(c_{sourceParam.Name}, v_{p.Name}.base);\n");   // a pointer into an array: its block
        }
      }
    }
    foreach (var p in f.Params) {
      if (IsPromiseSource(p.Type)) {
        args.Add("c_" + p.Name);
      } else if (p.Type == "string") {
        sb.Append($"  char* k_{p.Name}; df_sv s_{p.Name} = df_view_keep(v_{p.Name}, &k_{p.Name});\n");
        args.Add($"s_{p.Name}.p");
        frees.Add($"  free(k_{p.Name});\n");
      } else if (IsArr(p.Type)) {
        args.Add($"v_{p.Name}.p");
        args.Add($"(size_t)v_{p.Name}.len");
      } else if (IsCallbackPointer(p.Type)) {
        args.Add($"({CallbackFnType(PointedType(p.Type))})(void*)v_{p.Name}.cur");
      } else if (IsPointer(p.Type)) {
        args.Add($"v_{p.Name}.cur");
      } else {
        args.Add($"v_{p.Name}");
      }
    }
    string call = $"{symbol}({string.Join(", ", args)})";
    if (ret == "void") {
      sb.Append($"  {call};\n");
      frees.ForEach(free => sb.Append(free));
    } else if (IsPointer(f.Ret)) {
      sb.Append($"  {cRet} r = {call};\n");
      frees.ForEach(free => sb.Append(free));
      sb.Append($"  return ({ret}){{ r, r, -1, NULL }};\n");   // unbounded (spec 12.1)
    } else {
      sb.Append($"  {ret} r = {call};\n");
      frees.ForEach(free => sb.Append(free));
      sb.Append("  return r;\n");
    }
    sb.Append("}\n");
    return sb.ToString();
  }
}

// C variables of a .dflib (spec 22): T x -> native T x is read (and with &T written) in place; T x -> code is read through its getter
public sealed partial class CodeGen {
  sealed record NativeVariable(string Type, string Symbol, bool Writable);

  readonly Dictionary<string, NativeVariable> nativeVars = new();
  readonly List<Node> funNodesWithNativeVar = new();   // their declarations, for the interface of a built binding
  readonly StringBuilder nativeVarDecls = new();

  // the Fun nodes LowerVariables made for T x -> native T x: a variable, not a function
  bool RegisterNativeVariable(Node statement) {
    if (statement.Children.FirstOrDefault(child => child.Kind == "NativeVar") is not Node marker) {
      return false;
    }
    string type = ResolveType(statement.Children.First(child => child.Kind == "Returns").Children[0]);
    if (!IsExternValueType(type) || IsPointer(type) || IsStruct(type)) {
      throw Error($"a C variable is a number, bool, addr or a handle, not {DisplayName(type)} (spec 22)", statement);
    }
    nativeVars[statement.Text!] = new NativeVariable(type, marker.Text!, marker.Children.Any(child => child.Kind == "ReadWrite"));
    funNodesWithNativeVar.Add(statement);
    nativeVarDecls.Append($"extern {CType(type)} {marker.Text};\n");
    return true;
  }

  // x of a C variable: the variable itself, or a call of its getter
  Expr? NativeVariableRead(Node name, Scope scope) {
    if (nativeVars.TryGetValue(name.Text!, out var variable)) {
      return new Expr(variable.Symbol, variable.Type);
    }
    if (funs.TryGetValue(name.Text!, out var overloads) && overloads.Count == 1 && overloads[0].Node.Children.Any(child => child.Kind == "VarGetter")) {
      return ExprOf(Synthetic("Call", name).Add(Synthetic("Name", name, name.Text)).Add(Synthetic("Args", name)), scope);
    }
    return null;
  }

  LValueInfo? NativeVariablePlace(Node name) {
    if (!nativeVars.TryGetValue(name.Text!, out var variable)) {
      if (funs.TryGetValue(name.Text!, out var overloads) && overloads.Any(f => f.Node.Children.Any(child => child.Kind == "VarGetter"))) {
        throw Error($"'{name.Text}' is a C variable read through a function: it is read-only (spec 22)", name);
      }
      return null;
    }
    if (!variable.Writable) {
      throw Error($"'{name.Text}' is a read-only C variable: &{DisplayName(variable.Type)} {name.Text} -> native ... makes it writable (spec 22)", name);
    }
    return new LValueInfo(variable.Symbol, variable.Type, false);
  }

  // =res in the native call of a mapping (spec 22): the address of the named result, as the native parameter wants it
  Node OutArgument(ParamSig param, Node arg) {
    var name = Synthetic("Name", arg, arg.Text);
    if (IsPointer(param.Type)) {
      return Synthetic("WritablePointerOf", arg).Add(name);   // &*i32 res
    }
    if (param.Ref == 2) {
      return Synthetic("WritableAddressOf", arg).Add(name);   // &Db db
    }
    throw Error($"={arg.Text} needs a native parameter that C writes: &*T or &T of a handle, not '{param.Name}' (spec 22)", arg);
  }
}
