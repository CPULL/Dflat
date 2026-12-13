using dfparser;

namespace dfcompiler;

// One standard library function (spec 18). Params are Dflat type names; "any" takes any value as text.
// A variadic function repeats Params[0] (MinArgs or more) and folds the C function over the arguments.
// Tail: C arguments added after the given ones (the defaults of omitted parameters).
// Silent: a silent standard exception the C function can leave a note of (spec 15.4).
// Needs: runtime parts the C function uses ("text", "date", "u:<unicode table>").
// Names: parameter names for named arguments (caseSensitive: false).
// NamedOnly: the form that skips a parameter with a default, reached only by name (text.indexOf("x", caseSensitive: false)).
// A parameter or a result of type int or uns has the native size of the target.
sealed record StdFun(string[] Params, string Ret, string CName, bool Variadic = false, int MinArgs = 0,
  string Tail = "", string? Silent = null, string[]? Needs = null, string[]? Names = null, bool NamedOnly = false, bool Fresh = false);

// Standard library: Program, Console, Time, Math, Math32, Random, the string and char functions and the date and time
// members. Built into the compiler; the C side is in Runtime.cs, RuntimeText.cs, RuntimeDate.cs and UnicodeTables.cs.
public sealed partial class CodeGen {
  static readonly string[] IntTypes = { "i8", "i16", "i32", "i64", "u8", "u16", "u32", "u64" };

  static readonly Dictionary<string, string> RealUnary = new() {
    ["sqrt"] = "sqrt", ["cbrt"] = "cbrt", ["sin"] = "sin", ["cos"] = "cos", ["tan"] = "tan",
    ["asin"] = "asin", ["acos"] = "acos", ["atan"] = "atan", ["sinh"] = "sinh", ["cosh"] = "cosh",
    ["tanh"] = "tanh", ["exp"] = "exp", ["ln"] = "log", ["log10"] = "log10", ["floor"] = "floor",
    ["ceil"] = "ceil", ["round"] = "round", ["trunc"] = "trunc", ["abs"] = "fabs"
  };

  static readonly Dictionary<string, string> RealBinary = new() {
    ["atan2"] = "atan2", ["pow"] = "pow", ["fmod"] = "fmod"
  };

  static readonly Dictionary<string, List<StdFun>> Stdlib = BuildStdlib();

  // every name of the standard library with its full path (Root.Console.log, Root.IO.File ...), for the imports (spec 16.1)
  public static HashSet<string> StdlibPaths() {
    var paths = new HashSet<string>(Stdlib.Keys.Where(path => !path.Contains(".Native.")));
    foreach (string name in IoLibraryNames) {
      paths.Add("Root.IO." + name);
    }
    foreach (string name in ConsoleKeys.Keys) {
      paths.Add("Root.Console." + name);
    }
    foreach (string name in MathConsts.Keys) {
      paths.Add("Root.Math." + name);
      paths.Add("Root.Math32." + name);
    }
    foreach (string name in IoPathFunctions) {
      paths.Add("Root.IO." + name);
    }
    foreach (string name in ExecFunctions) {
      paths.Add("Root.ExecProcess." + name);
    }
    foreach (string name in TasksLibraryNames) {
      paths.Add("Root.Tasks." + name);   // spec 20
    }
    paths.UnionWith(new[] { "Root.Console.Color", "Root.Console.setColors", "Root.ExecProcess.RunResult" });
    paths.UnionWith(new[] { "Root.Hash.sha1", "Root.Conversion.Base64.encode", "Root.Conversion.Base64.decode" });   // stdlib 8, 9 (CodeGen.Digests.cs)
    paths.UnionWith(new[] { "Root.Alignment.type", "Root.Alignment.arch", "Root.Alignment.cache", "Root.Alignment.isAligned", "Root.Alignment.isAlignedCache" });   // spec 12.2
    return paths;
  }

  static Dictionary<string, List<StdFun>> BuildStdlib() {
    var table = new Dictionary<string, List<StdFun>>();
    void Add(string path, StdFun fun) {
      if (!table.TryGetValue(path, out var overloads)) {
        overloads = new List<StdFun>();
        table[path] = overloads;
      }
      overloads.Add(fun);
    }
    StdFun Fixed(string ret, string cname, params string[] ps) => new(ps, ret, cname);

    Add("Root.getArgs", Fixed("arr<string>", "df_get_args"));
    Add("Root.exit", Fixed("void", "df_exit", "i64"));

    Add("Root.Console.log", Fixed("void", "df_console_log", "any"));
    Add("Root.Console.logError", Fixed("void", "df_console_log_error", "any"));
    Add("Root.Console.print", Fixed("void", "df_console_print", "any"));
    Add("Root.Console.read", Fixed("char?", "df_console_read"));
    Add("Root.Console.readKey", Fixed("char?", "df_console_read_key"));
    Add("Root.Console.moveCursor", Fixed("void", "df_console_move_cursor", "i32", "i32"));
    Add("Root.Console.readLine", Fixed("string", "df_console_get_input"));
    Add("Root.Console.clear", Fixed("void", "df_console_clear"));

    Add("Root.Time.now", Fixed("date", "df_time_now"));
    Add("Root.Time.clock", Fixed("clock", "df_time_clock"));
    Add("Root.Time.sleep", Fixed("void", "df_time_sleep", "lapse"));
    Add("Root.Time.wait", Fixed("void", "df_time_sleep", "lapse"));   // compiled as wait <time> (spec 20.8, Call)

    Add("Root.ExecProcess.getEnv", new StdFun(new[] { "string" }, "string", "df_exec_get_env", Needs: new[] { "exec" }, Names: new[] { "name" }));

    Add("Root.Random.seed", Fixed("void", "df_rand_seed", "u64"));
    Add("Root.Random.int", Fixed("i64", "df_rand_int", "i64", "i64"));
    Add("Root.Random.realRange", Fixed("r64", "df_rand_real_range", "r64", "r64"));
    Add("Root.Random.real", Fixed("r64", "df_rand_real"));

    foreach (var (ns, rt) in new[] { ("Math", "r64"), ("Math32", "r32") }) {
      string f = rt == "r32" ? "f" : "";
      string root = "Root." + ns + ".";
      foreach (var (name, c) in RealUnary) {
        Add(root + name, Fixed(rt, c + f, rt));
        if (name is "asin" or "acos" or "atan") {
          Add(root + "a" + char.ToUpperInvariant(name[1]) + name[2..], Fixed(rt, c + f, rt));   // aSin, aCos, aTan as the stdlib file writes them
        }
      }
      foreach (var (name, c) in RealBinary) {
        Add(root + name, Fixed(rt, c + f, rt, rt));
        if (name == "atan2") {
          Add(root + "aTan2", Fixed(rt, c + f, rt, rt));
        }
      }
      Add(root + "log", Fixed(rt, "df_logbase_" + rt, rt, rt));
      Add(root + "sign", Fixed(rt, "df_sign_" + rt, rt));
      Add(root + "clamp", Fixed(rt, "df_clamp_" + rt, rt, rt, rt));
      Add(root + "lerp", Fixed(rt, "df_lerp_" + rt, rt, rt, rt));
      Add(root + "inverseLerp", Fixed(rt, "df_invlerp_" + rt, rt, rt, rt));
      Add(root + "min", new StdFun(new[] { rt }, rt, "df_min_" + rt, true, 2));
      Add(root + "max", new StdFun(new[] { rt }, rt, "df_max_" + rt, true, 2));
      Add(root + "hypot", new StdFun(new[] { rt }, rt, "hypot" + f, true, 1));
    }

    // integer versions (Math only): Abs and Sign for signed types, Min, Max and Clamp for all
    foreach (string t in IntTypes) {
      Add("Root.Math.min", new StdFun(new[] { t }, t, "df_min_" + t, true, 2));
      Add("Root.Math.max", new StdFun(new[] { t }, t, "df_max_" + t, true, 2));
      Add("Root.Math.clamp", Fixed(t, "df_clamp_" + t, t, t, t));
      if (SignedTypes.Contains(t)) {
        Add("Root.Math.abs", Fixed(t, "df_abs_" + t, t));
        Add("Root.Math.sign", Fixed(t, "df_sign_" + t, t));
      }
    }
    AddDateStdlib(Add);
    AddNumberStdlib(Add);
    AddIoStdlib(Add);
    AddExecStdlib(Add);
    AddTasksStdlib(Add);
    AddSignalsStdlib(Add);   // spec 20.3 (CodeGen.Signals.cs)
    AddEventsStdlib(Add);   // spec 20.4 (CodeGen.Events.cs)
    AddStringIteratorStdlib(Add);   // spec 4.6 (CodeGen.StringIterator.cs)
    return table;
  }

  // Root.ExecProcess.Native: the C side of run and exec (RuntimeExec); the Dflat side is ExecPrelude (CodeGen.Exec)
  static void AddExecStdlib(Action<string, StdFun> add) {
    var exec = new[] { "exec" };
    void Native(string name, string ret, string cname, params string[] ps) {
      add("Root.ExecProcess.Native." + name, new StdFun(ps, ret, cname, false, 0, "", null, exec));
    }
    Native("Run", "i64", "df_exec_run", "string", "arr<string>", "string", "string", "lapse");
    Native("Exec", "i64", "df_exec_exec", "string", "arr<string>", "string");
    Native("Error", "u64", "df_exec_error");
    Native("Output", "string", "df_exec_output");
    Native("Errors", "string", "df_exec_errors");
    Native("TimedOut", "bool", "df_exec_timedout");
    Native("Failure", "Exception", "df_exec_failure", "string", "string");
    Native("Release", "void", "df_exec_release", "Exception");
  }

  // functions of a library namespace that are static functions of a library class written in Dflat: Root.IO.getFullPath is
  // File.getFullPath (IoPrelude), Root.ExecProcess.run is ExecProcess.run (ExecPrelude)
  static readonly HashSet<string> IoPathFunctions = new() { "getCurrentDir", "setCurrentDir", "getFullPath", "getRelativePath" };
  static readonly HashSet<string> ExecFunctions = new() { "run", "exec" };

  static string? LibraryStaticPath(string path) {
    string name = path[(path.LastIndexOf('.') + 1)..];
    if (path == "Root.IO." + name && IoPathFunctions.Contains(name)) {
      return "File." + name;
    }
    if (path == "Root.ExecProcess." + name && ExecFunctions.Contains(name)) {
      return "ExecProcess." + name;
    }
    if (path == "Root.Hash.sha1") {
      return "Hash.sha1";
    }
    if (path is "Root.Conversion.Base64.encode" or "Root.Conversion.Base64.decode") {
      return "Base64." + name;
    }
    return null;
  }

  // Root.IO.Native: the C side of the File class (RuntimeIO). The File class itself is Dflat code added by AddPrelude (IoPrelude);
  // these functions report failures through Error(), which the class reads after each call.
  static void AddIoStdlib(Action<string, StdFun> add) {
    var io = new[] { "io" };
    void Native(string name, string ret, string cname, params string[] ps) {
      add("Root.IO.Native." + name, new StdFun(ps, ret, cname, false, 0, "", null, io));
    }
    Native("Error", "u64", "df_io_error");
    Native("Normalize", "string", "df_io_normalize", "string");
    Native("Name", "string", "df_io_name", "string");
    Native("Extension", "string", "df_io_extension", "string");
    Native("ParentPath", "string", "df_io_parent_path", "string");
    Native("Combine", "string", "df_io_combine", "string", "string");
    Native("Kind", "i32", "df_io_kind", "string");
    Native("Exists", "bool", "df_io_exists", "string");
    Native("Size", "u64", "df_io_size", "string");
    Native("Created", "date", "df_io_created", "string");
    Native("Modified", "date", "df_io_modified", "string");
    Native("Accessed", "date", "df_io_accessed", "string");
    Native("ReadOnly", "bool", "df_io_readonly", "string");
    Native("Delete", "bool", "df_io_delete", "string", "i32");
    Native("Copy", "bool", "df_io_copy", "string", "string", "bool");
    Native("Move", "bool", "df_io_move", "string", "string", "bool");
    Native("MakeDir", "i32", "df_io_mkdir", "string");
    Native("List", "arr<string>", "df_io_list", "string", "bool", "i32", "string");
    Native("CurrentDir", "string", "df_io_current_dir");
    Native("SetCurrentDir", "bool", "df_io_set_current_dir", "string");
    Native("FullPath", "string", "df_io_full_path", "string");
    Native("RelativePath", "string", "df_io_relative_path", "string", "string");
    Native("TempDir", "string", "df_io_temp_dir");
    Native("TempName", "string", "df_io_temp_name");
    Native("ReadAll", "arr<u8>", "df_io_read_all", "string");
    Native("ReadAllText", "string", "df_io_read_all_text", "string", "i32");
    Native("WriteAll", "bool", "df_io_write_all", "string", "arr<u8>", "i32");
    Native("WriteAllText", "bool", "df_io_write_all_text", "string", "string", "i32", "i32");
    Native("StreamOpen", "u64", "df_io_stream_open", "string", "i32", "i32", "i32");
    Native("StreamRead", "i64", "df_io_stream_read", "u64", "arr<u8>", "u64", "u64", "u64");
    Native("StreamWrite", "i64", "df_io_stream_write", "u64", "arr<u8>", "u64", "u64");
    Native("StreamReadByte", "i32", "df_io_stream_read_byte", "u64");
    Native("StreamWriteByte", "bool", "df_io_stream_write_byte", "u64", "u8");
    Native("StreamLength", "u64", "df_io_stream_length", "u64");
    Native("StreamPosition", "u64", "df_io_stream_position", "u64");
    Native("StreamSeek", "u64", "df_io_stream_seek", "u64", "i64", "i32");
    Native("StreamFlush", "bool", "df_io_stream_flush", "u64", "bool");
    Native("StreamClose", "bool", "df_io_stream_close", "u64");
    Native("ConsoleOpen", "u64", "df_io_console_open", "i32");   // ConsoleStream (stdlib 6.8.6): 0 the standard input, 1 the output
    Native("ConsoleClose", "bool", "df_io_console_close", "u64");
    // readAsync and its promise (stdlib 6.8.5, spec 20.18: RuntimeIoAsync, the promise in RuntimeTasks)
    var ioAsync = new[] { "ioasync" };
    add("Root.IO.Native.StreamReadAsync", new StdFun(new[] { "u64", "arr<u8>", "u64", "u64", "u64" }, "u64", "df_io_stream_read_async", false, 0, "", null, ioAsync));
  }

  // receiver: the C code of the value a method is called on (it becomes the first C argument)
  Expr StdCall(string path, List<StdFun> overloads, List<Node> args, Scope scope, Node at, string? receiver = null) {
    overloads = overloads.Select(f => !f.Params.Contains("uns") && f.Ret != "int" ? f
      : f with { Params = f.Params.Select(p => p == "uns" ? NativeUns : p).ToArray(), Ret = f.Ret == "int" ? NativeInt : f.Ret }).ToList();
    if (!args.Any(arg => arg.Kind == "Named")) {
      overloads = overloads.Where(f => !f.NamedOnly).ToList();
    } else {
      // each overload orders the arguments its own way; the ones that cannot take these names drop out
      var viable = new List<(StdFun Fun, List<Node> Args)>();
      foreach (var overload in overloads) {
        var ordered = NamedOrder(overload, args);
        if (ordered != null) {
          viable.Add((overload, ordered));
        }
      }
      if (viable.Count == 0) {
        throw Error($"no overload of {path} takes these argument names", at);
      }
      var picked = viable.Count == 1 ? viable[0] : PickByCost(path, viable, scope, at);
      overloads = new List<StdFun> { picked.Fun };
      args = picked.Args;
    }
    bool CountFits(StdFun f) => f.Variadic ? args.Count >= f.MinArgs : args.Count == f.Params.Length;
    var sameCount = overloads.Where(CountFits).ToList();
    if (sameCount.Count == 0) {
      var first = overloads[0];
      string expected = first.Variadic ? $"at least {first.MinArgs}" : first.Params.Length.ToString();
      throw Error($"{path} takes {expected} argument(s), not {args.Count}", at);
    }

    StdFun chosen;
    if (sameCount.Count == 1) {
      chosen = sameCount[0];
    } else {
      var costs = new List<(StdFun Fun, int Cost)>();
      foreach (var f in sameCount) {
        int total = 0;
        bool fits = true;
        for (int index = 0; index < args.Count && fits; index++) {
          string paramType = f.Variadic ? f.Params[0] : f.Params[index];
          int? cost = ArgCost(args[index], paramType, scope);
          if (cost == null) {
            fits = false;
          } else {
            total += cost.Value;
          }
        }
        if (fits) {
          costs.Add((f, total));
        }
      }
      if (costs.Count == 0) {
        // the only one that the automatic conversions reach (spec 3.5.1)
        var reached = sameCount.Where(f => args.Select((arg, index) => (arg, index))
          .All(a => AutoFits(a.arg, f.Variadic ? f.Params[0] : f.Params[a.index], scope))).ToList();
        if (reached.Count > 1) {
          throw Error($"ambiguous call to {path}: several versions take these arguments through automatic conversions; write the cast (spec 3.5.1)", at);
        }
        costs.AddRange(reached.Select(f => (f, 0)));
      }
      if (costs.Count == 0) {
        throw Error($"no overload of {path} matches these arguments", at);
      }
      int best = costs.Min(entry => entry.Cost);
      var winners = costs.Where(entry => entry.Cost == best).ToList();
      if (winners.Count != 1) {
        throw Error($"ambiguous call to {path}; use a cast or a suffix on the literal", at);
      }
      chosen = winners[0].Fun;
    }

    var codes = new List<string>();
    if (receiver != null) {
      codes.Add(receiver);
    }
    for (int index = 0; index < args.Count; index++) {
      string paramType = chosen.Variadic ? chosen.Params[0] : chosen.Params[index];
      if (chosen.CName.StartsWith("df_parse_") && (chosen.CName.EndsWith("_f") || chosen.CName.EndsWith("_fmt"))
          && index == args.Count - 1 && args[index].Kind == "String") {
        CheckParseFormat(FromCodePoints(Unescape(args[index].Text![1..^1], args[index])), args[index]);
      }
      // a library function only reads the strings it gets: a new one is a temporary
      if (paramType == "any") {
        codes.Add(StrReadOf(ExprOf(args[index], scope), args[index]));
      } else {
        var value = ExprOf(args[index], scope, paramType);
        string converted = Convert(value, paramType, args[index]);
        codes.Add(paramType == "string" ? StrRead(new Expr(converted, "string", FreshCode(value, converted) == "true" && !IsStaticStr(converted))) : converted);
      }
    }
    // the object, then the arguments in the order of the parameters (spec 2.5)
    var parts = new List<Node?>(args);
    if (receiver != null) {
      parts.Insert(0, ReceiverOf(at));
    }
    codes = ArgsInOrder(parts, codes, out string prefix);
    if (chosen.Tail != "") {
      codes.Add(chosen.Tail);
    }
    foreach (string need in chosen.Needs ?? Array.Empty<string>()) {
      NeedChunk(need);
    }
    string call;
    if (chosen.Variadic) {
      call = codes[0];
      for (int index = 1; index < codes.Count; index++) {
        call = $"{chosen.CName}({call}, {codes[index]})";
      }
    } else {
      call = $"{chosen.CName}({string.Join(", ", codes)})";
    }
    if (chosen.Silent != null) {
      call = SilentCall(call, chosen.Ret, chosen.Silent, at);
    }
    if (IsNullable(chosen.Ret)) {
      // a nullable result: the C function gives an int64_t, negative for null
      string temp = NewTemp();
      call = $"({{ int64_t {temp} = {call}; (({CType(chosen.Ret)}){{ {temp} >= 0, ({CType(BaseOf(chosen.Ret))}){temp} }}); }})";
    }
    return ArgsFirst(new Expr(call, chosen.Ret, chosen.Fresh), prefix);   // Fresh: a native that gives a new string (StringIterator.textFrom)
  }

  // x of x.name(...)
  static Node? ReceiverOf(Node call) => call is { Kind: "Call" } && call.Children[0] is { Kind: "Member", Children.Count: > 0 } member ? member.Children[0] : null;

  // the arguments in the order of the parameters, or null when the names do not fit
  static List<Node>? NamedOrder(StdFun f, List<Node> args) {
    if (f.Names == null || f.Variadic) {
      return null;
    }
    var slots = new Node?[f.Params.Length];
    int next = 0;
    foreach (var arg in args.Where(arg => arg.Kind != "Named")) {
      if (next >= slots.Length) {
        return null;
      }
      slots[next++] = arg;
    }
    foreach (var arg in args.Where(arg => arg.Kind == "Named")) {
      int index = Array.IndexOf(f.Names, arg.Text);
      if (index < 0 || index >= slots.Length || slots[index] != null) {
        return null;
      }
      slots[index] = arg.Children[0];
    }
    return slots.Any(slot => slot == null) ? null : slots.Select(slot => slot!).ToList();
  }

  (StdFun Fun, List<Node> Args) PickByCost(string path, List<(StdFun Fun, List<Node> Args)> candidates, Scope scope, Node at) {
    var costs = new List<((StdFun Fun, List<Node> Args) Candidate, int Cost)>();
    foreach (var candidate in candidates) {
      int total = 0;
      bool fits = true;
      for (int index = 0; index < candidate.Args.Count && fits; index++) {
        int? cost = ArgCost(candidate.Args[index], candidate.Fun.Params[index], scope);
        if (cost == null) {
          fits = false;
        } else {
          total += cost.Value;
        }
      }
      if (fits) {
        costs.Add((candidate, total));
      }
    }
    if (costs.Count == 0) {
      var reached = candidates.Where(candidate => candidate.Args.Select((arg, index) => (arg, index))
        .All(a => AutoFits(a.arg, candidate.Fun.Params[a.index], scope))).ToList();
      if (reached.Count > 1) {
        throw Error($"ambiguous call to {path}: several versions take these arguments through automatic conversions; write the cast (spec 3.5.1)", at);
      }
      costs.AddRange(reached.Select(candidate => (candidate, 0)));
    }
    if (costs.Count == 0) {
      throw Error($"no overload of {path} matches these arguments", at);
    }
    int best = costs.Min(entry => entry.Cost);
    var winners = costs.Where(entry => entry.Cost == best).ToList();
    if (winners.Count != 1) {
      throw Error($"ambiguous call to {path}; use a cast or a suffix on the literal", at);
    }
    return winners[0].Candidate;
  }

  // A call that may leave a note of a silent exception: raised only when a catch for it can be reached
  // from here (same function); otherwise the call just returns its fallback value (spec 15.4).
  string SilentCall(string call, string type, string exceptionName, Node at) {
    // several names, separated by commas: the call may leave a note of any of them; only the ones a catch can reach are raised
    var names = exceptionName.Split(',').ToList();
    var caught = names.Where(name => SilentCaught(ExceptionId(name) ?? throw Error($"unknown exception {name}", at))).ToList();
    string temp = NewTemp();
    if (caught.Count == 0) {
      return $"({{ {CType(type)} {temp} = {call}; df_silent_desc = NULL; {temp}; }})";
    }
    string note = NewTemp();
    string test = caught.Count == names.Count ? note : $"({string.Join(" || ", caught.Select(name => $"{note} == &df_desc_{name}"))})";
    return $"({{ {CType(type)} {temp} = {call}; const df_descriptor* {note} = df_silent_desc; df_silent_desc = NULL; "
      + $"if ({test}) {{ df_raise({note}, {fn!.NameConst}); {RaiseJump} }} {temp}; }})";
  }

  // is there a catch above this statement, in this function, that handles this silent exception id? (its own class or a parent,
  // Exception, the SilentException trait, or catch all; the catches of a block do not see what their own bodies throw)
  bool SilentCaught(int id) {
    if (handlerOverride != null || frames.Count == 0) {
      return false;
    }
    bool skipCatches = false;
    for (var frame = frames.Peek(); frame != null; frame = frame.Parent) {
      if (!skipCatches) {
        foreach (var (index, node) in frame.Catches) {
          if (index > frame.CurrentIndex && CatchHandles(CatchTarget(node).Id, id, true)) {
            return true;
          }
        }
      }
      if (frame.Kind == FrameKind.AtEndBody) {
        break;   // an atEnd block is not covered by the catches around its scope (it has no error part)
      }
      skipCatches = frame.Kind == FrameKind.CatchBody;
    }
    return false;
  }

  // the silent exceptions that the catches around this call observe, as the C mask passed to the functions that take one
  string ObservedMask() {
    ulong mask = 0;
    foreach (var (id, bit) in silentBit) {
      if (SilentCaught(id)) {
        mask |= 1UL << bit;
      }
    }
    return mask == 0 ? "0" : $"UINT64_C({mask})";
  }

  // a throw of a silent exception: "" when it raises (a catch of this function handles it, or the function returns it to its caller like any
  // exception), null when it cannot leave this function and no catch of it handles it (the statement does nothing and the function goes on)
  string? SilentThrowCondition(int id) {
    if (SilentCaught(id) || (currentFun?.CanEmitSilent == true && atEndDepth == 0)) {
      return "";    // inside an atEnd block a silent throw cannot leave: only a catch inside the block sees it
    }
    return null;
  }

  // the C test that says a silent exception returned by a call is ignored here: no catch around the call handles it
  string SilentIgnored(string error) {
    return silentBit.Count == 0
      ? $"{error}->descriptor->silent"
      : $"({error}->descriptor->silent && !({ObservedMask()} & df_obs_bit({error})))";
  }
}
