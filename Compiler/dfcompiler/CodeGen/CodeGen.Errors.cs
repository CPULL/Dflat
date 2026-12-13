using System.Text;
using dfparser;

namespace dfcompiler;

enum FrameKind {
  Function,
  Block,
  LoopBody,
  CatchBody,
  AtEndBody
}

// One block scope being compiled: its catches, its atEnd blocks, its labels and where its exceptions go.
sealed class Frame {
  public Frame(int id, FrameKind kind, Frame? parent, Scope parentScope) {
    Id = id;
    Kind = kind;
    Parent = parent;
    ParentScope = parentScope;
  }

  public int Id { get; }
  public FrameKind Kind { get; }
  public Frame? Parent { get; }
  public Scope ParentScope { get; }
  public Scope? StatementScope { get; set; }
  public List<Node> Statements { get; } = new();
  public List<Node> AtEnds { get; } = new();
  public List<(int Index, Node Node)> Catches { get; } = new();
  public HashSet<string> Labels { get; } = new();
  public Dictionary<string, VarInfo> Hoisted { get; } = new();
  public Scope? AtEndScope { get; set; }
  public int CurrentIndex { get; set; } = -1;
  public AssignState? StartAssign { get; set; }
  public string OuterHandler { get; set; } = "";
  public string? RanFlag { get; set; }
  public string? CaughtVar { get; set; }   // catch bodies: the C variable that holds the exception the catch owns (released when the body is left)

  // atEnd bodies: the scope they belong to, their position (1 = first written) and the exit kind
  public Frame? Owner { get; set; }
  public int AtEndIndex { get; set; }
  public bool ExceptionMode { get; set; }

  public string PendingVar => $"df_pend{Id}";
  public string ExcLabel(int step) => $"f{Id}_exc{step}";
  public string DispatchLabel(int ordinal) => $"f{Id}_dispatch{ordinal}";
  public string CatchLabel(int ordinal) => $"f{Id}_catch{ordinal}";
  public string LoopExcLabel => $"f{Id}_loopexc";
  public string CLabel(string name) => $"lbl_{name}_{Id}";

  // exception leaving the scope: run its atEnd blocks (exception mode), then the outer handler
  public string ExceptionExit => AtEnds.Count > 0 ? ExcLabel(AtEnds.Count) : OuterHandler;

  // where an exception raised at the current statement goes
  public string HandlerAt() {
    for (int ordinal = 0; ordinal < Catches.Count; ordinal++) {
      if (Catches[ordinal].Index > CurrentIndex) {
        return DispatchLabel(ordinal);
      }
    }
    return ExceptionExit;
  }
}

sealed class FunctionContext {
  public FunctionContext(int id, string header, string retType, bool isMain) {
    Id = id;
    Header = header;
    RetType = retType;
    IsMain = isMain;
    // every function has its own exception: the handlers of the scopes look at these
    Decls.Append("  df_exception* df_err = NULL;\n  bool df_err_thrown = false;\n  (void)df_err;\n  (void)df_err_thrown;\n");
  }

  // the function returns its result and its exception (see CodeGen.ExcFlow.cs); the function, for the name of the pair
  public FunSig? PairOf { get; set; }

  public int Id { get; }
  public string Header { get; }
  public string RetType { get; }
  public bool IsMain { get; }
  public string NameConst => $"df_fn{Id}";
  public string FailLabel => $"fn{Id}_fail";
  public string PanicLabel => $"fn{Id}_panic";
  public string RetVar => $"df_ret{Id}";
  public bool UsesRetVar { get; set; }
  public bool UsesTmp { get; set; }      // the function frees temporary strings (df_tmp): it takes the mark df_tm when it starts
  public StringBuilder Decls { get; } = new();
}

// catch, throw, Exception, Panic, atEnd (spec 10).
public sealed partial class CodeGen {
  static readonly Dictionary<string, int> StandardExceptions = new() {
    ["Exception"] = 10,
    ["NullPointerException"] = 11,
    ["OverflowException"] = 12,
    ["InvalidCastException"] = 13,
    ["DivisionByZeroException"] = 14,
    ["OutOfMemoryException"] = 15,
    // 16 is retired (spec 15.3): there is one kind of counting
    ["OutOfRangeCastException"] = 17,
    ["InvalidCharacterCodePointException"] = 18,
    ["IndexOutOfRangeException"] = 19,
    ["ModifyingProtectedSourceException"] = 20,
    // 21 to 23 are retired (spec 15.3): the collections use fallbacks without an exception
    ["InvalidDateTimeFormatException"] = 24,
    // Root.IO (spec 17.6.6)
    ["FileNotFoundException"] = 25,
    ["InvalidFileAccessException"] = 26,
    ["StringTruncatedException"] = 56,   // spec 4.5
    ["PrecisionLostException"] = 57,   // spec 3.5.1
    ["FileAccessException"] = 27,
    ["DirectoryNotEmptyException"] = 28,
    ["FileNameAlreadyExistsException"] = 29,
    ["InvalidPathException"] = 30,
    ["FullPathNotFoundException"] = 31,
    ["SeekBeforeBeginException"] = 32,
    ["FileAlreadyExistsException"] = 33,
    ["FileAccessToADirectoryException"] = 34,
    ["ReadOnlyItemCannotBeWrittenException"] = 35,
    ["ConflictingSharingException"] = 36,
    ["InvalidStreamModesException"] = 37,
    ["NoMoreResourcesException"] = 38,
    ["AccessToAClosedStreamException"] = 39,
    ["StreamModeNotAllowedException"] = 40,
    ["SeekNotSupportedByStreamException"] = 41,
    ["InvalidBufferRangeException"] = 42,
    ["GenericIOErrorException"] = 43,
    ["FileRemovedWhileOpenException"] = 44,
    ["StreamCloseFailureException"] = 45,
    ["ModifyingIteratedCollectionException"] = 46,
    ["InvalidIteratorReleaseException"] = 47,   // spec 6.4: a release of the counter of open iterators when it is zero
    ["UsageOfDestroyedObjectException"] = 48,  // spec 12.5: an adopted child whose parent ended
    ["ObjectNotClonableException"] = 49,       // spec 12.6: tryClone()
    ["WritingOnRefCountWithoutLockingException"] = 50,  // spec 12.7: a write to a &@T without its lock
    ["UnassignedFunctionCallException"] = 51,   // spec 13.3.2: a call of a null function value (a child of NullPointerException)
    ["ModifiedObjectUsedAsKeyException"] = 52,   // spec 11.2.1: the hash of a Keyable key changed (raised when Keyable is built)
    ["UnassignedTypeException"] = 53,   // spec 11.3.6.1: a type switch without default on a set value never assigned
    ["CallingGlobalDefinedAfterException"] = 54,   // spec 18.5: a call to a global that does not rank below every global lock held
    ["ReadLockBecameWriteLockException"] = 55,   // spec 18.5: the read lock of a global held, its write lock asked
    ["TaskAlreadyTerminatedException"] = 59,   // spec 20.1: a wait on a task that is no more running (silent)
    ["TaskWasNotStartedException"] = 60,   // spec 20.1: a wait on a task that was not started (silent)
    ["CalledANotRunningTaskException"] = 61,   // spec 20.1: a call through the handle of a task that is not running
    ["TaskAlreadyStartedException"] = 62,   // spec 20.1: a second start() of the same task
    ["ReturnProvidedOutsideATaskException"] = 63,   // spec 20.1: return! or return? in a taskRun() that does not run as a task
    ["ThreadStartedByAThreadException"] = 65,   // spec 20.1: start() of a thread inside a thread
    ["SignalModeMismatchException"] = 66,   // spec 20.3: a signal made again with another mode
    ["ExclusiveSignalBusyException"] = 67,   // spec 20.3: a second listener of an Exclusive signal
    ["ReservedSignalException"] = 68,   // spec 20.3: a number below 4096 that KnownSignals does not name
    ["WaitingOnANotOwnedTaskException"] = 70,   // spec 20.2.6: a wait by a runnable that neither owns nor borrows the handle
    ["TokenAlreadyRegisteredException"] = 71,   // spec 20.3.2: a token registered again with the same name
    ["IncompatibleTypeInGenericException"] = 72,   // spec 11.3.6.1: a set value read as a type its member does not convert to
    ["MissingWritableIteratorForCustomCollectionException"] = 73,   // spec 6.7: for &x on a custom collection whose iterator has no writableNext()
    ["WritingOnALockedBufferException"] = 74,   // stdlib 6.8.5, spec 20.18: an item written while an async read writes into the array
    ["YouCanPromiseOnlyOnceException"] = 75,   // spec 20.18.1: a second fire or fail of a PromiseSource
    ["YouDidNotKeepYourPromiseException"] = 76,   // spec 20.18.1: the PromiseSource of a promise ended without firing it
    ["InvalidZeroTimeoutException"] = 77,   // spec 15.3: a timeout of 0 given to an operation that waits (libraries raise it)
    ["DuplicateEventNameWithDataMismatchException"] = 69   // spec 20.4.3: an event name used with another struct
  };

  readonly Stack<Frame> frames = new();
  readonly StringBuilder functionNames = new();
  readonly HashSet<FunSig> failingFuns = new();
  FunctionContext? fn;
  string? handlerOverride;

  // label an exception raised here jumps to
  string Handler => handlerOverride ?? frames.Peek().HandlerAt();

  // exception name (also root.X / Root.X) → its id: a standard exception, an exception class, or -2 for the
  // SilentException trait (every silent exception)
  int? ExceptionId(string name) {
    foreach (var prefix in new[] { "Root.", "root." }) {
      if (name.StartsWith(prefix)) {
        name = name[prefix.Length..];
      }
    }
    if (StandardExceptions.TryGetValue(name, out int id) || customExceptionIds.TryGetValue(name, out id)) {
      return id;
    }
    return name == "SilentException" ? -2 : null;
  }

  static string ExceptionName(int id) => StandardExceptions.First(pair => pair.Value == id).Key;

  // a member access on an object may find null: NullPointerException (only when the program has classes)
  bool MemberMayRaise(Node member) {
    if (classes.Count == 0) {
      return false;
    }
    int hops = 0;
    var current = member.Children[0];
    while (current.Kind == "Member") {
      hops++;
      current = current.Children[0];
    }
    if (current.Kind == "Name") {
      string root = current.Text!;
      if (hops == 0 && root is "this" or "parent") {
        return false;
      }
      bool staticRoot = root is "Root" or "root" || nameAliases.ContainsKey(root, current) || IsEnum(root);
      if (staticRoot) {
        return false;
      }
      if (classes.ContainsKey(root)) {
        return hops >= 1;
      }
      // p.x of a struct parameter: a value, never null (spec 11.1.5); a field of a field may be an object
      if (hops == 0 && currentFlowFun?.Params.FirstOrDefault(p => p.Name == root) is ParamSig param && IsStruct(param.Type) && !IsNullable(param.Type)) {
        return false;
      }
      return true;
    }
    return current.Kind is not ("String" or "Interp" or "Int" or "Real" or "Char" or "Bool");
  }

  // a program with equals or an operator == in a class: any comparison may call it
  bool hasObjectEquality => classes.Values.Any(cls => cls.EqualsNode != null || funs.ContainsKey(cls.Name + ".=="));

  // after code of the runtime that may raise: it left the exception in df_pending; take it into df_err and go to the handler
  string CheckRaise(string code, string type) {
    string jump = $"{{ df_err = df_pending; df_pending = NULL; df_err_thrown = false; goto {Handler}; }}";
    if (type == "void") {
      return $"({{ {code}; if (df_pending) {jump} }})";
    }
    string temp = NewTemp();
    return $"({{ {CType(type)} {temp} = {code}; if (df_pending) {jump} {temp}; }})";
  }

  // "i32 divide(i32, i32)"
  static string FunHeader(FunSig f) {
    string ret = f.Ret == "void" ? "" : (IsMulti(f.Ret) ? string.Join(", ", TupleElems(f.Ret).Select(elem => elem.Type)) : f.Ret) + " ";
    return $"{ret}{f.Name}({string.Join(", ", f.Params.Select(p => p.Type))})";
  }

  // a debug build: the frame of the function in the call stack (spec 15.2), popped on every way out; the code of the library has none
  string DebugFrame(int line, string? name) {
    if (ReleaseBuild || line <= 0 || line >= LibraryLine) {
      return "";
    }
    string file = CQuoted(CodePoints(SourceMap.FileName(line)), out _);
    // a constructor shows as Dog(string), not by the name of its C function (Dog.__init)
    string? shown = name ?? (fn!.Header.Contains(".__init(") ? fn.Header.Replace(".__init(", "(") : null);
    string function = shown != null ? CQuoted(CodePoints(shown), out _) : fn!.NameConst;
    return $"  df_frame df_fr __attribute__((cleanup(df_frame_pop))) = {{ {file}, {function}, {SourceMap.RealLine(line)}, df_frame_top }};\n  df_frame_top = &df_fr;\n";
  }

  FunctionContext NewFunctionContext(string header, string retType, bool isMain) {
    tempCounter++;
    var context = new FunctionContext(tempCounter, header, retType, isMain);
    string quoted = CQuoted(CodePoints(header), out _);
    functionNames.Append($"static const char {context.NameConst}[] = {quoted};\n");
    return context;
  }

  // ---------------------------------------------------------------- frames

  Frame PrepareFrame(List<Node> statements, Scope parentScope, FrameKind kind) {
    ResolveAtEndVarTypes(statements, parentScope);   // var x = e moved before a statement with an atEnd (CodeGen.TrailingAtEnd.cs)
    statements = LockStaticUses(statements, parentScope, kind);   // the statics of objects written by threads (G7, CodeGen.StaticLocks.cs)
    statements = LowerDestructuredResults(statements.Select(statement => statement.Kind == "AtEndOf" ? NormalizeAtEndOf(statement) : statement).ToList());
    tempCounter++;
    var frame = new Frame(tempCounter, kind, frames.Count > 0 ? frames.Peek() : null, parentScope);
    frame.Statements.AddRange(statements);
    RecordFollowingStatements(statements);   // the lends of the block (spec 12)
    for (int index = 0; index < statements.Count; index++) {
      var statement = statements[index];
      switch (statement.Kind) {
        case "AtEnd":
          frame.AtEnds.Add(statement);
          break;
        case "Catch":
          frame.Catches.Add((index, statement));
          break;
        case "Label":
          frame.Labels.Add(statement.Text!);
          break;
      }
    }
    if (frames.Count > 0 && kind is FrameKind.Block or FrameKind.LoopBody) {
      frame.OuterHandler = Handler;
    }
    // the objects of the scope end with it (after the atEnd blocks that were written)
    bool writtenAtEnds = frame.AtEnds.Any(atEnd => atEnd.Text != "drop");
    HashSet<Node>? ownerDecls = null;
    ResolveFrameVarTargets(statements, parentScope);   // var a, var b = two(): the types the drops and the hoisting need
    if (kind is not (FrameKind.AtEndBody or FrameKind.LoopBody)) {
      ownerDecls = AddImplicitDrops(frame, statements);
    }
    if (frame.AtEnds.Count > 0) {
      HoistDeclarations(frame, writtenAtEnds ? null : ownerDecls);
      fn!.Decls.Append($"  df_exception* {frame.PendingVar} = NULL;\n");
      if (kind == FrameKind.LoopBody) {
        frame.RanFlag = $"f{frame.Id}_ran";
      }
    }
    return frame;
  }

  // var b = a of a struct that holds strings or objects (maybeStructObjDecls): hoisted as an owner, so its drop sees it; any other type is
  // an ordinary declaration
  bool HoistsAsStructOwner(Node decl, Scope typingScope) {
    if (!maybeStructObjDecls.Contains(decl)) {
      return false;
    }
    try {
      return StructHoldsObjects(TypeForHoist(decl, typingScope));
    } catch (CompileException) {
      return false;
    }
  }

  // atEnd sees every variable of its scope, wherever declared: they are created at the start
  // of the scope with their default value
  void HoistDeclarations(Frame frame, HashSet<Node>? only) {
    // the type of 'var x = Foo(n)' needs the variables declared before it in this scope
    var typingScope = new Scope(frame.ParentScope);
    void Hoist(Node decl) {
      if (only != null && !only.Contains(decl) && !HoistsAsStructOwner(decl, typingScope)) {
        try {
          typingScope.Vars[decl.Text!] = new VarInfo(TypeForHoist(decl, typingScope), "", false);
        } catch (CompileException) {
          // a type that cannot be worked out yet: the name is simply not visible to the later declarations
        }
        return;
      }
      string name = decl.Text!;
      if (frame.Hoisted.ContainsKey(name)) {
        throw Redeclared(name, decl);
      }
      var mods = decl.Children.FirstOrDefault(child => child.Kind == "Mods");
      bool isConst = mods?.Text?.Split(' ').Contains("const") == true;
      string type = TypeForHoist(decl, typingScope);
      if (IsCountedType(type)) {
        type = CountedBase(type);   // var x = make() with a counted result: a counted variable of the plain type (spec 12.7)
      }
      bool weakResult = IsWeakType(type);
      if (weakResult) {
        type = type[1..];   // var w = k.recent() with a weak result: a weak variable, read/write when the call gives &%T (spec 13.1, 12.7)
      }
      if (decl.Children.Any(child => child.Kind == "ReadWrite") && !IsCountedDecl(decl) && !decl.Children.Any(child => child.Kind is "Weak" or "WeakInit")
          && LendsAsAddress(type)) {
        // &i32 s = f(): the variable is the place it lends, through a pointer (spec 13.1.1)
        string pointer = $"l_{name}_{frame.Id}";
        frame.Hoisted[name] = new VarInfo(type, $"(*{pointer})", false) { LendPointer = pointer, RefSlot = type == "string" };
        typingScope.Vars[name] = frame.Hoisted[name];
        return;
      }
      if (bigStructDecls.Contains(decl)) {
        // a struct above 64 KB: the variable is the block on the heap (spec 11.1.5.5)
        frame.Hoisted[name] = new VarInfo(type, $"(*v_{name}_{frame.Id})", isConst) { HeapName = $"v_{name}_{frame.Id}" };
        typingScope.Vars[name] = frame.Hoisted[name];
        return;
      }
      frame.Hoisted[name] = StringVar(new VarInfo(type, $"v_{name}_{frame.Id}", isConst) {
        Own = declOwner.TryGetValue(decl, out bool owns) && owns,
        IsWeak = weakResult || decl.Children.Any(child => child.Kind is "WeakInit" or "Weak"),   // Weak: %Dog w, i32 n = f() (spec 13.1)
        IsCounted = IsCountedDecl(decl),
        IsWritable = decl.Children.Any(child => child.Kind == "ReadWrite"),
        ArrFlag = mixedArrayDecls.Contains(decl) ? $"oa_v_{name}_{frame.Id}" : null,
        HandoverTo = arrHandover.TryGetValue(decl, out var taker) ? taker : null
      });
      typingScope.Vars[name] = frame.Hoisted[name];
    }
    foreach (var statement in frame.Statements) {
      if (statement.Kind == "Decl") {
        Hoist(statement);
        NoteHoistedTask(statement, typingScope);   // var r = wait t timeout 500: the type of r comes from what t is
      } else if (statement.Kind == "MultiAssign") {
        foreach (var target in statement.Children[0].Children.Where(target => target.Kind == "Decl")) {
          Hoist(target);
        }
      }
    }
    var atEndScope = new Scope(frame.ParentScope);
    foreach (var (name, variable) in frame.Hoisted) {
      atEndScope.Vars[name] = variable;
    }
    frame.AtEndScope = atEndScope;
  }

  // the var targets of the multiple assignments of a frame, with the declarations before them in view (as the hoisting types them)
  void ResolveFrameVarTargets(List<Node> statements, Scope parentScope) {
    if (!statements.Any(statement => statement.Kind == "MultiAssign")) {
      return;
    }
    var typingScope = new Scope(parentScope);
    foreach (var statement in statements) {
      if (statement.Kind == "MultiAssign") {
        ResolveVarTargets(statement, typingScope);
        foreach (var target in statement.Children[0].Children.Where(target => target.Kind == "Decl" && !IsCountedDecl(target))) {
          try {
            typingScope.Vars[target.Text!] = new VarInfo(ResolveType(target.Children.First(child => TypeNodeKinds.Contains(child.Kind))), "", false);
          } catch (CompileException) {
            // reported when the statement is compiled
          }
        }
      } else if (statement.Kind == "Decl" && statement.Text != null) {
        try {
          typingScope.Vars[statement.Text] = new VarInfo(TypeForHoist(statement, typingScope), "", false);
        } catch (CompileException) {
          // a type that cannot be worked out yet: the name is simply not visible to the later statements
        }
      }
    }
  }

  // var a, var b = two() | var x, i32 y = record | var p, var q = 1, "one": each var target takes the type of its value (spec 1.5), written
  // in the target as a ResolvedType before the scope is prepared. A counted value keeps the written form (@T x)
  void ResolveVarTargets(Node multi, Scope scope) {
    var targets = multi.Children[0].Children;
    bool IsVarTarget(Node target) => target.Kind == "Decl" && target.Children.FirstOrDefault(child => TypeNodeKinds.Contains(child.Kind)) is { Kind: "Type", Text: "var" };
    if (!targets.Any(IsVarTarget)) {
      return;
    }
    var values = multi.Children[1].Children;
    string? saved = handlerOverride;
    handlerOverride ??= "df_hoist_typing";
    hoistTyping++;
    bool wasTyping = typingOnly;
    typingOnly = true;
    List<string> types;
    try {
      if (values.Count == 1 && values[0].Kind == "Tuple") {
        types = values[0].Children.Select(value => ExprOf(value, scope).Type).ToList();
      } else if (values.Count == 1) {
        var source = values[0].Kind == "Gift" && values[0].Children.Count == 1 ? values[0].Children[0] : values[0];
        string type = ExprOf(source, scope).Type;
        if (!IsTuple(type) && !IsMulti(type)) {
          return;   // the usual code reports the count
        }
        types = TupleElems(type).Select(elem => elem.Type).ToList();
      } else {
        types = values.Select(value => ExprOf(value, scope).Type).ToList();
      }
    } catch (CompileException) {
      return;   // reported when the statement is compiled
    } finally {
      typingOnly = wasTyping;
      hoistTyping--;
      handlerOverride = saved;
    }
    if (types.Count != targets.Count) {
      return;
    }
    for (int index = 0; index < targets.Count; index++) {
      if (!IsVarTarget(targets[index])) {
        continue;
      }
      string type = types[index];
      if (IsValueLend(type)) {
        type = type[1..];   // var a = k.pick() with a &T result: a copy of the value
      }
      if (type == "null" || IsMulti(type) && values.Count > 1) {
        throw Error($"cannot infer the type of '{targets[index].Text}' from this value: write its type", targets[index]);
      }
      if (IsCountedType(type) || IsWeakType(type)) {
        throw Error($"'{targets[index].Text}' takes a counted or weak value: write its type (@T, &@T, %T)", targets[index]);
      }
      var typeNode = targets[index].Children.First(child => TypeNodeKinds.Contains(child.Kind));
      targets[index].Children[targets[index].Children.IndexOf(typeNode)] = Synthetic("ResolvedType", typeNode, type);
    }
  }

  // the type of a declaration while the scope is prepared: only the type is wanted, so the code the expression makes is dropped
  // (it needs a label for exceptions, and the frame that has them is not open yet)
  string TypeForHoist(Node decl, Scope scope) {
    string? saved = handlerOverride;
    handlerOverride ??= "df_hoist_typing";
    hoistTyping++;
    try {
      return ResolveDeclType(decl, scope);
    } finally {
      hoistTyping--;
      handlerOverride = saved;
    }
  }

  void EmitHoists(Frame frame, StringBuilder sb, string pad) {
    foreach (var variable in frame.Hoisted.Values) {
      if (variable.LendPointer is string lendPointer) {
        sb.Append($"{pad}{CType(variable.Type)}* {lendPointer} = NULL;\n");   // &i32 s = f() (spec 13.1.1)
        continue;
      }
      if (variable.HeapName is string heap) {
        sb.Append($"{pad}{CType(variable.Type)}* {heap} = ({CType(variable.Type)}*)df_calloc(1, sizeof({CType(variable.Type)}));\n");   // spec 11.1.5.5
        continue;
      }
      if (StructHoldsObjects(variable.Type)) {
        sb.Append($"{pad}{CType(variable.Type)} {variable.CName} = {{0}};\n");   // its declaration makes its strings and objects (spec 11.1.5.3)
        continue;
      }
      sb.Append(variable.IsCounted || variable.IsWeak ? $"{pad}df_rc* {variable.CName} = NULL;\n" : $"{pad}{CType(variable.Type)} {variable.CName} = {ZeroValue(variable.Type)};\n");
      if (variable.OwnFlag != null) {
        sb.Append($"{pad}bool {variable.OwnFlag} = false;\n");
      }
      if (variable.ArrFlag != null) {
        sb.Append($"{pad}bool {variable.ArrFlag} = false;\n");
      }
    }
    if (frame.RanFlag != null) {
      sb.Append($"{pad}bool {frame.RanFlag} = false;\n");
    }
  }

  // a block with its own scope (the caller writes the braces)
  void EmitBlock(Node block, StringBuilder sb, Scope scope, int indent) {
    var frame = PrepareFrame(block.Children, scope, FrameKind.Block);
    EmitHoists(frame, sb, Pad(indent));
    EmitFrameBody(frame, sb, indent);
  }

  // a single statement compiled as a block (if-then, case bodies)
  void EmitStatementAsBlock(Node statement, StringBuilder sb, Scope scope, int indent) {
    var block = statement.Kind == "Block" ? statement : Synthetic("Block", statement).Add(statement);
    EmitBlock(block, sb, scope, indent);
  }

  void EmitFrameBody(Frame frame, StringBuilder sb, int indent) {
    foreach (var (variable, to) in pendingMoves) {
      movedVars.TryAdd(variable, to);   // a move in the statement that holds this body (if take(->d) { }) happened before it
    }
    pendingMoves.Clear();
    var movesBefore = new Dictionary<VarInfo, string>(movedVars);
    try {
      EmitFrameStatements(frame, sb, indent);
    } finally {
      // the moves inside a branch, a loop or another body may not have happened: after it only the earlier ones count
      movedVars.Clear();
      foreach (var (variable, to) in movesBefore) {
        movedVars[variable] = to;
      }
      pendingMoves.Clear();
    }
  }

  void EmitFrameStatements(Frame frame, StringBuilder sb, int indent) {
    string pad = Pad(indent);
    frames.Push(frame);
    var scope = new Scope(frame.ParentScope);
    frame.StatementScope = scope;
    frame.StartAssign = assign.Clone();
    int catchOrdinal = 0;
    for (int index = 0; index < frame.Statements.Count; index++) {
      frame.CurrentIndex = index;
      var statement = frame.Statements[index];
      if (statement.Kind == "AtEnd") {
        continue; // compile-time: placed at every exit of the scope
      }
      if (statement.Kind == "Catch") {
        EmitCatch(frame, catchOrdinal, statement, sb, indent);
        catchOrdinal++;
        continue;
      }
      int start = sb.Length;
      EmitStmt(statement, sb, scope, indent);
      EmitTmpRelease(sb, start, pad);
    }
    frame.CurrentIndex = frame.Statements.Count;

    bool isLoop = frame.Kind == FrameKind.LoopBody;
    if (!isLoop) {
      // normal end of the scope
      for (int step = frame.AtEnds.Count; step >= 1; step--) {
        EmitAtEnd(frame, step, false, sb, indent);
      }
      if (frame.AtEnds.Count > 0) {
        sb.Append($"{pad}df_dtor_check();\n");   // a destructor that failed while the scope ended: the panic, now that all is released (spec 11.4)
      }
    }
    bool hasTail = frame.Catches.Count > 0 || (!isLoop && frame.AtEnds.Count > 0);
    if (hasTail) {
      string done = $"f{frame.Id}_done";
      sb.Append($"{pad}goto {done};\n");
      EmitDispatch(frame, sb, pad);
      if (!isLoop) {
        EmitExceptionChain(frame, sb, indent);
      }
      sb.Append($"{pad}{done}: ;\n");
    }
    frames.Pop();
  }

  // ---------------------------------------------------------------- catch

  // the exception of a catch belongs to it and ends with it (spec 15.1): the variable cannot be stored, returned or moved out of the catch
  void CheckCatchVariableStays(Node node, string name) {
    bool IsVariable(Node n) => n.Kind == "Name" && n.Text == name;
    if (node.Kind == "Call" && node.Children[0] is { Kind: "Member", Text: "fail" } && node.Children.Count > 1
        && node.Children[1].Children is [{ Kind: "Gift" } gift] && IsVariable(gift.Children[0])) {
      catchFailGifts.Add(gift);   // source.fail(->ex): the promise takes it (spec 15.1, 20.18.1); any other fail refuses it (the Gift)
      CheckCatchVariableStays(node.Children[0], name);
      return;
    }
    bool escapes = node.Kind switch {
      "Return" => node.Children.Any(child => IsVariable(child)),
      "Decl" => node.Children.FirstOrDefault(child => child.Kind is "Init" or "WeakInit") is { } init && IsVariable(init.Children[0]),
      "Assign" => node.Text == "=" && node.Children.Count == 2 && IsVariable(node.Children[1]),
      "Gift" => IsVariable(node.Children[0]),
      "List" or "Tuple" => node.Children.Any(child => IsVariable(child)),
      _ => false
    };
    if (escapes) {
      throw Error($"the exception '{name}' belongs to its catch and ends with it: it cannot be stored, returned or moved out; copy its id and message, or throw it", node);
    }
    foreach (var child in node.Children) {
      CheckCatchVariableStays(child, name);
    }
  }

  // (exception id or null for everything, variable name or null)
  (int? Id, string? Variable) CatchTarget(Node catchNode) {
    var typeNode = catchNode.Children.FirstOrDefault(child => child.Kind == "Type");
    string? name = catchNode.Text;
    if (typeNode != null) {
      string typeName = ResolveCatchName(typeNode.Text!, typeNode.Line);
      if (typeName == "all") {
        return (null, name);
      }
      if (ExceptionId(typeName) is null && CatchTrait(typeName, catchNode) is not null) {
        return (CatchByTrait, name);   // catch NetError ex: every exception class that implements the trait (spec 15.1)
      }
      return (ExceptionId(typeName) ?? throw UnknownException(typeName, catchNode), name);
    }
    if (name == null) {
      return (null, null);              // catch { }: same as catch all
    }
    if (name == "all") {
      return (null, null);              // catch all { }
    }
    string resolved = ResolveCatchName(name, catchNode.Line);
    if (ExceptionId(resolved) is int id) {
      return (id, null);                // catch DivisionByZeroException { }
    }
    if (CatchTrait(resolved, catchNode) is not null) {
      return (CatchByTrait, null);      // catch NetError { }
    }
    // a catch starts with an exception type: there is no shorthand with the variable alone (spec 15.1)
    throw Error($"unknown exception type '{name}': a catch names an exception type, then an optional variable (catch Exception {name} gets any exception)", catchNode);
  }

  const int CatchByTrait = -3;   // the id of a catch that names a trait of the program (CatchTrait gives the trait)

  // the trait of the program a catch names (catch NetError ex), or null; it is remembered for the dispatch
  readonly Dictionary<Node, ClassInfo> catchTraits = new();

  ClassInfo? CatchTrait(string name, Node catchNode) {
    if (catchTraits.TryGetValue(catchNode, out var known)) {
      return known;
    }
    if (name == "SilentException" || !traits.TryGetValue(name, out var trait)) {
      return null;
    }
    return catchTraits[catchNode] = trait;
  }

  // first segment through name aliases: r.DivisionByZeroException → Root.DivisionByZeroException
  string ResolveCatchName(string name, int line) {
    int dot = name.IndexOf('.');
    string first = dot < 0 ? name : name[..dot];
    if (nameAliases.TryGetValue(first, line, out var target)) {
      return target + (dot < 0 ? "" : name[dot..]);
    }
    return name;
  }

  static CompileException UnknownException(string name, Node at) {
    return Error($"unknown exception type '{name}'", at);
  }

  // the class named by a catch (catch MyException ex), when the exception is a class of the program
  ClassInfo? CatchClass(Node catchNode) {
    var typeNode = catchNode.Children.FirstOrDefault(child => child.Kind == "Type");
    if (typeNode == null) {
      return null;
    }
    string typeName = ResolveCatchName(typeNode.Text!, typeNode.Line);
    return classes.TryGetValue(typeName, out var cls) && cls.IsException ? cls : null;
  }

  void EmitCatch(Frame frame, int ordinal, Node catchNode, StringBuilder sb, int indent) {
    string pad = Pad(indent);
    var (id, variable) = CatchTarget(catchNode);
    if (ReleaseBuild && id is 19 or 46) {
      Warn($"a catch for {ExceptionName(id!.Value)} is ignored in a release build: the program ends", catchNode, 3);
    }
    if (catchNode.Text == null && !catchNode.Children.Any(child => child.Kind == "Type")) {
      Warn("'catch { }' catches everything, like 'catch all { }'", catchNode, 2);
    }
    string skip = $"f{frame.Id}_skip{ordinal}";
    string cbexit = $"f{frame.Id}_cbexit{ordinal}";
    string cbdone = $"f{frame.Id}_cbdone{ordinal}";
    sb.Append($"{pad}goto {skip};\n");
    sb.Append($"{pad}{frame.CatchLabel(ordinal)}: {{\n");
    tempCounter++;
    string caught = $"df_caught{tempCounter}";
    sb.Append($"{pad}  df_exception* {caught} = df_err;\n");
    var catchScope = new Scope(frame.StatementScope);
    // the catch runs from any point above it: assignments made there may be missing
    var normalFlow = assign;
    assign = frame.StartAssign!.Clone();
    if (variable != null) {
      CheckNotShadowing(variable, catchScope, catchNode);
      tempCounter++;
      string cname = $"v_{variable}_{tempCounter}";
      string variableType = CatchClass(catchNode)?.Name ?? "Exception";
      sb.Append($"{pad}  {CType(variableType)} {cname} = ({CType(variableType)}){caught};\n");
      catchScope.Vars[variable] = new VarInfo(variableType, cname, true);
      catchCaughtVars[cname] = caught;   // fail(->ex) takes it from the catch (spec 15.1, 20.18.1)
      catchBlocks[cname] = catchNode.Children.First(child => child.Kind == "Block");
      CheckCatchVariableStays(catchNode.Children.First(child => child.Kind == "Block"), variable);
    }
    sb.Append($"{pad}  df_err = NULL;\n");
    var block = catchNode.Children.First(child => child.Kind == "Block");
    var body = PrepareFrame(block.Children, catchScope, FrameKind.CatchBody);
    body.OuterHandler = cbexit;
    body.CaughtVar = caught;
    EmitHoists(body, sb, pad + "  ");
    EmitFrameBody(body, sb, indent + 1);
    sb.Append($"{pad}  df_exc_release({caught});\n");
    sb.Append($"{pad}  goto {cbdone};\n");
    // a throw goes to the enclosing level (later catches don't see it); any other error is a panic. The exception the catch owned is released
    // unless the body threw that same one again
    sb.Append($"{pad}  {cbexit}: if (df_err_thrown) {{ if (df_err != {caught}) {{ df_exc_release({caught}); }} goto {frame.ExceptionExit}; }}\n");
    sb.Append($"{pad}  goto {fn!.PanicLabel};\n");
    sb.Append($"{pad}  {cbdone}: ;\n");
    sb.Append($"{pad}}}\n");
    sb.Append($"{pad}{skip}: ;\n");
    assign = AssignState.Merge(new[] { normalFlow, assign });
  }

  // catches are checked in order; the first one that handles the type runs
  void EmitDispatch(Frame frame, StringBuilder sb, string pad) {
    for (int ordinal = 0; ordinal < frame.Catches.Count; ordinal++) {
      sb.Append($"{pad}{frame.DispatchLabel(ordinal)}:\n");
      if (TasksMode) {
        sb.Append($"{pad}  if (df_err->descriptor == &df_desc_Cancelled) goto {frame.ExceptionExit};\n");   // the soft kill: no catch takes it (spec 20.10)
      }
      bool caughtAll = false;
      for (int next = ordinal; next < frame.Catches.Count; next++) {
        var (id, _) = CatchTarget(frame.Catches[next].Node);
        string? on = catchOnCondition.TryGetValue(frame.Catches[next].Node, out var condition) ? condition : null;   // catch E on x (spec 7.2.3)
        if (id == null && on == null) {
          sb.Append($"{pad}  goto {frame.CatchLabel(next)};\n");
          caughtAll = true;
          break;
        }
        string test = id == null ? on! : (id == -2 ? "df_err->descriptor->silent"
          : id == CatchByTrait ? $"(df_err->cls != NULL && df_has_trait(df_err, &{catchTraits[frame.Catches[next].Node].TraitSymbol}))"   // an exception object whose class has the trait
          : $"df_exc_is(df_err, {ExceptionIdCode(id.Value)})") + (on != null ? $" && {on}" : "");
        sb.Append($"{pad}  if ({test}) goto {frame.CatchLabel(next)};\n");
      }
      if (!caughtAll) {
        sb.Append($"{pad}  goto {frame.ExceptionExit};\n");
      }
    }
  }

  // ---------------------------------------------------------------- atEnd

  // exception leaving the scope: atEnd blocks from last to first, then the outer handler.
  // Entering at step k (an atEnd that raised) runs only the earlier ones.
  void EmitExceptionChain(Frame frame, StringBuilder sb, int indent) {
    if (frame.AtEnds.Count == 0) {
      return;
    }
    string pad = Pad(indent);
    for (int step = frame.AtEnds.Count; step >= 1; step--) {
      sb.Append($"{pad}{frame.ExcLabel(step)}: if (df_err) {{ {frame.PendingVar} = df_err; df_err = NULL; }}\n");
      EmitAtEnd(frame, step, true, sb, indent);
    }
    // reached with an error of its own (an atEnd that failed at the normal end) it keeps that error
    sb.Append($"{pad}{frame.ExcLabel(0)}: if (df_err == NULL) {{ df_err = {frame.PendingVar}; }} {frame.PendingVar} = NULL;\n");
    sb.Append($"{pad}df_dtor_check();\n");   // spec 11.4
    sb.Append($"{pad}goto {frame.OuterHandler};\n");
  }

  // the atEnd body, inlined at an exit of its scope
  bool returnUnwinding;   // EmitReturnUnwind is placing the atEnd blocks of a return

  void EmitAtEnd(Frame owner, int step, bool exceptionMode, StringBuilder sb, int indent) {
    if (owner.AtEnds[step - 1].Text == "enforce-return" && (exceptionMode || !returnUnwinding)) {
      return;   // the success atEnd clauses of an enforce on a return only (spec 7.2.4)
    }
    if (owner.AtEnds[step - 1].Text == "enforce-finally" && !exceptionMode && !returnUnwinding) {
      return;   // the last atEnd of an enforce: its normal way is a statement of the block (EnforceClausesBlock)
    }
    string pad = Pad(indent);
    var block = owner.AtEnds[step - 1].Children[0];
    int savedLoopDepth = loopDepth;
    var savedSwitches = switches.ToArray();
    string? savedOverride = handlerOverride;
    loopDepth = 0;
    switches.Clear();
    handlerOverride = null;
    var savedAssign = assign;
    assign = assign.Clone();
    atEndDepth++;

    var frame = PrepareFrame(LoopStatements(block.Children), owner.AtEndScope!, FrameKind.AtEndBody);   // its locals end with it
    frame.Owner = owner;
    frame.AtEndIndex = step;
    frame.ExceptionMode = exceptionMode;
    // an atEnd block has no error part (spec 15.7.6): an exception that is not silent and is not handled inside it is a panic,
    // whether or not another exception is passing through
    frame.OuterHandler = fn!.PanicLabel;
    sb.Append($"{pad}{{\n");
    EmitHoists(frame, sb, pad + "  ");
    EmitFrameBody(frame, sb, indent + 1);
    sb.Append($"{pad}}}\n");

    atEndDepth--;
    assign = savedAssign;
    loopDepth = savedLoopDepth;
    foreach (var context in savedSwitches.Reverse()) {
      switches.Push(context);
    }
    handlerOverride = savedOverride;
  }

  // loop body scope: its atEnd blocks run once, after the loop, and only if the body ran
  void EmitLoopTail(Frame body, StringBuilder sb, int indent) {
    if (body.AtEnds.Count == 0) {
      return;
    }
    string pad = Pad(indent);
    sb.Append($"{pad}if ({body.RanFlag}) {{\n");
    for (int step = body.AtEnds.Count; step >= 1; step--) {
      EmitAtEnd(body, step, false, sb, indent + 1);
    }
    sb.Append($"{pad}}}\n");
    string done = $"f{body.Id}_loopdone";
    sb.Append($"{pad}goto {done};\n");
    // an error in the loop header after the body ran also ends the body scope
    sb.Append($"{pad}{body.LoopExcLabel}: if ({body.RanFlag}) goto {body.ExcLabel(body.AtEnds.Count)};\n");
    sb.Append($"{pad}goto {body.OuterHandler};\n");
    EmitExceptionChain(body, sb, indent);
    sb.Append($"{pad}{done}: ;\n");
  }

  // ---------------------------------------------------------------- leaving scopes

  // break, continue, jump: run the atEnd blocks of every scope left, up to (not including) stop
  void EmitUnwindTo(Frame? stop, StringBuilder sb, int indent, Node at) {
    for (var frame = frames.Peek(); frame != stop; frame = frame.Parent) {
      if (frame == null) {
        throw Error("internal error: scope not found", at);
      }
      if (frame.Kind == FrameKind.AtEndBody) {
        throw Error("'break' and 'jump' can only move inside the atEnd block", at);
      }
      for (int step = frame.AtEnds.Count; step >= 1; step--) {
        EmitAtEnd(frame, step, false, sb, indent);
      }
      if (frame.Kind == FrameKind.CatchBody && frame.CaughtVar != null) {
        sb.Append($"{Pad(indent)}df_exc_release({frame.CaughtVar});\n");   // leaving the catch: the exception it owned ends
      }
    }
  }

  Frame FindLoopFrame(Node at, string keyword) {
    for (var frame = frames.Peek(); frame != null; frame = frame.Parent) {
      if (frame.Kind == FrameKind.LoopBody) {
        return frame;
      }
      if (frame.Kind == FrameKind.AtEndBody) {
        break;
      }
    }
    throw Error($"'{keyword}' outside a loop", at);
  }

  Frame FindLabelFrame(string name, Node at) {
    for (var frame = frames.Peek(); frame != null; frame = frame.Parent) {
      if (frame.Labels.Contains(name)) {
        return frame;
      }
      if (frame.Kind == FrameKind.AtEndBody) {
        throw Error($"'jump' can only move inside the atEnd block; #{name}# is outside", at);
      }
    }
    throw Error($"label #{name}# not found in this block or an outer one", at);
  }

  void EmitJumpToLabel(string name, StringBuilder sb, int indent, Node at) {
    var target = FindLabelFrame(name, at);
    EmitUnwindTo(target, sb, indent, at);
    sb.Append($"{Pad(indent)}goto {target.CLabel(name)};\n");
  }

  // does a return from here pass any atEnd block?
  bool ReturnPassesAtEnd() {
    for (var frame = frames.Peek(); frame != null; frame = frame.Parent) {
      if (frame.AtEnds.Count > 0 || frame.Kind is FrameKind.AtEndBody or FrameKind.CatchBody) {
        return true;
      }
    }
    return false;
  }

  // inside an atEnd block run while an exception passes through: a return value is ignored
  bool ReturnIgnored() {
    for (var frame = frames.Peek(); frame != null; frame = frame.Kind == FrameKind.AtEndBody ? frame.Owner!.Parent : frame.Parent) {
      if (frame.Kind == FrameKind.AtEndBody) {
        return frame.ExceptionMode;
      }
    }
    return false;
  }

  // return: atEnd blocks of every scope up to the function, then return the stored value
  void EmitReturnUnwind(StringBuilder sb, int indent) {
    bool saved = returnUnwinding;
    returnUnwinding = true;
    try {
      EmitReturnUnwindFrames(sb, indent);
    } finally {
      returnUnwinding = saved;
    }
  }

  void EmitReturnUnwindFrames(StringBuilder sb, int indent) {
    string pad = Pad(indent);
    var frame = frames.Peek();
    while (frame != null) {
      for (int step = frame.AtEnds.Count; step >= 1; step--) {
        EmitAtEnd(frame, step, false, sb, indent);
      }
      if (frame.Kind == FrameKind.CatchBody && frame.CaughtVar != null) {
        sb.Append($"{pad}df_exc_release({frame.CaughtVar});\n");
      }
      if (frame.Kind == FrameKind.AtEndBody) {
        var owner = frame.Owner!;
        if (frame.ExceptionMode) {
          // the exception keeps propagating through the earlier atEnd blocks
          sb.Append($"{pad}goto {owner.ExcLabel(frame.AtEndIndex - 1)};\n");
          return;
        }
        for (int step = frame.AtEndIndex - 1; step >= 1; step--) {
          EmitAtEnd(owner, step, false, sb, indent);
        }
        frame = owner.Parent;
        continue;
      }
      frame = frame.Parent;
    }
    sb.Append($"{pad}df_dtor_check();\n");   // spec 11.4
    if (fn!.IsMain) {
      sb.Append($"{pad}return (int){fn.RetVar};\n");
    } else if (fn.PairOf != null) {
      sb.Append($"{pad}return {PairValue(fn.PairOf, fn.RetVar)};\n");
    } else if (fn.RetType == "void") {
      sb.Append($"{pad}return;\n");
    } else {
      sb.Append($"{pad}return {fn.RetVar};\n");
    }
  }

  // ---------------------------------------------------------------- throw

  // throw Exception("message") | throw DivisionByZeroException() | throw ex | throw Panic(code)
  // true when the statement leaves: a silent exception that nothing can catch does nothing
  bool EmitThrow(Node s, StringBuilder sb, Scope scope, string pad) {
    var value = s.Children[0];
    if (value.Kind == "Name" && scope.Find(value.Text!) is VarInfo variable) {
      if (variable.Type != "Exception" && !IsExceptionClass(variable.Type)) {
        throw Error($"'{value.Text}' is not an exception", s);
      }
      // a local that owns its exception gives it to the throw: the end of its scope must not drop it
      string release = variable.Own ? $" {variable.CName} = NULL;" : "";
      string rethrow = $"{{ df_err = (df_exception*){variable.CName};{release} df_err_thrown = true; goto {Handler}; }}";
      bool mayBeSilent = variable.Type == "Exception" || (IsExceptionClass(variable.Type) && IsSilentClass(classes[variable.Type]));
      if (!mayBeSilent || (currentFun?.CanEmitSilent == true && atEndDepth == 0)) {
        sb.Append($"{pad}{rethrow}\n");
        return true;
      }
      // a silent exception cannot leave here (constructor, destructor, entry point): only a catch of this function sees it
      string silentTest = silentBit.Count > 0
        ? $"!((df_exception*){variable.CName})->descriptor->silent || ({ObservedMask()} & df_obs_bit((df_exception*){variable.CName}))"
        : $"!((df_exception*){variable.CName})->descriptor->silent";
      sb.Append($"{pad}if ({silentTest}) {rethrow}\n");
      return false;
    }
    if (value.Kind != "Call") {
      throw Error("throw needs an exception, e.g. throw Exception(\"message\")", s);
    }
    var args = value.Children[1].Children;
    string name = Path(value.Children[0]) ?? throw Error("throw needs an exception, e.g. throw Exception(\"message\")", s);
    if (classes.ContainsKey(name)) {
      return ThrowObject(s, value, name, sb, scope, pad);
    }
    if (args.Any(arg => arg.Kind == "Named")) {
      throw Error("exceptions take no named arguments yet", s);
    }
    if (name == "Panic") {
      if (args.Count != 1) {
        throw Error("Panic takes one exit code", s);
      }
      var code = ExprOf(args[0], scope, "i64");
      if (!IsInt(code.Type)) {
        throw Error("the Panic exit code must be an integer", s);
      }
      sb.Append($"{pad}df_panic((int64_t)({code.Code}));\n");
      return true;
    }
    int id = ExceptionId(name) ?? throw UnknownException(name, s);
    if (id < 0) {
      throw Error("SilentException is a trait: throw an exception class", s);
    }
    string? condition = SilentStandard.Contains(id) ? SilentThrowCondition(id) : "";
    if (condition == null) {
      return false;
    }
    if (args.Count > 1) {
      throw Error($"{ExceptionName(id)} takes only an optional message", s);
    }
    if (ReleaseBuild && id is 19 or 46) {
      // an index outside a collection, and a collection changed while it is iterated, are panics in a release build (spec 6.1, 6.4)
      sb.Append($"{pad}df_raise(&df_desc_{ExceptionName(id)}, {fn!.NameConst});\n");
      return true;
    }
    var given = args.Count == 1 ? ExprOf(args[0], scope, "string") : (Expr?)null;
    string message = given is Expr text ? Convert(text, "string", s) : "df_str_lit(\"\", 0)";
    string temp = NewTemp();
    // the exception keeps a C copy of the message: a new message string ends here, with the temporaries of the statement (the jump
    // skips the statement's own drop)
    string messageEnd = (given is not Expr g || FreshCode(g, message) == "true" ? $"df_str_free({temp}); " : "") + (fn!.UsesTmp ? "df_tmp_drop(df_tm); " : "");
    string raise = $"{{ df_string {temp} = {message}; "
      + $"df_err = df_new_exception(&df_desc_{ExceptionName(id)}, df_view({temp}).p, df_str_len({temp}), {fn!.NameConst}); {messageEnd}"
      + $"df_err_thrown = true; goto {Handler}; }}";
    sb.Append(condition == "" ? $"{pad}{raise}\n" : $"{pad}if ({condition}) {raise}\n");
    return condition == "";
  }

  // the members of every exception (spec 15.2); also reserved as field names of an exception class
  static readonly string[] ExceptionMembers = { "id", "message", "function", "line", "stackTrace" };

  // ex.stackTrace (spec 15.2): a new arr<DebugLine> made from the calls copied when the exception was raised; null in release
  Expr StackTraceExpr(Expr exception, Node at) {
    if (!structs.ContainsKey("DebugLine")) {
      throw Error("stackTrace needs the struct DebugLine of the library (spec 15.2)", at);
    }
    string arrType = "arr<DebugLine>";
    string arrC = CType(arrType), itemC = CType("DebugLine");
    string e = NewTemp(), a = NewTemp(), i = NewTemp();
    return new Expr($"({{ df_exception* {e} = (df_exception*)({exception.Code}); {arrC} {a} = {{ 0 }}; "
      + $"if ({e}->trace) {{ {a}.p = ({itemC}*)df_calloc({e}->traceLen, sizeof({itemC})); {a}.len = (df_uns){e}->traceLen; "
      + $"for (uint64_t {i} = 0; {i} < {e}->traceLen; {i}++) {{ {a}.p[{i}].f_file = df_s1k_from_cstr({e}->trace[{i}].file); "
      + $"{a}.p[{i}].f_lineNum = (df_uns){e}->trace[{i}].line; {a}.p[{i}].f_column = 0; "
      + $"{a}.p[{i}].f_function = df_s1k_from_cstr({e}->trace[{i}].function); }} }} df_silent_desc = NULL; {a}; }})", arrType, true);
  }

  // ex.id, ex.message, ex.function, ex.line, ex.stackTrace
  Expr ExceptionMember(Expr exception, string member, Node at) {
    return member switch {
      "id" => new Expr($"(({exception.Code})->id)", "u64"),
      "message" => new Expr($"df_str_dup_cstr(({exception.Code})->message)", "string", true),   // a new string: read only, it ends with the statement
      "function" => new Expr($"df_str_dup_cstr(({exception.Code})->function)", "string", true),
      "line" => new Expr($"(({exception.Code})->line)", "u64"),
      "stackTrace" => StackTraceExpr(exception, at),
      _ when ExceptionMembers.FirstOrDefault(known => known.Equals(member, StringComparison.OrdinalIgnoreCase)) is string known
        => throw Error($"Exception has no member '{member}': write {known} (spec 15.2)", at),
      _ => throw Error($"member '{member}' of Exception is not supported yet", at)
    };
  }
}
