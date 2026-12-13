using System.Globalization;
using System.Numerics;
using System.Text;
using dfparser;

namespace dfcompiler;

public sealed class CompileException : Exception {
  public CompileException(string message, int line) : base(message) {
    Line = line;
  }

  public int Line { get; }
}

sealed class FunSig {
  public FunSig(string name, string ret, List<ParamSig> ps, Node node, string? enumName) {
    Name = name;
    Ret = ret;
    Params = ps;
    Node = node;
    EnumName = enumName;
    Root = this;
  }

  public string Name { get; }
  public int OverloadIndex { get; set; }
  // an extern C function is called through its wrapper dfx_<name>, which converts strings and arrays (spec 15.9)
  // an overload after the first is named after its parameter types, not its position: the same name in every unit that declares it
  // (separately compiled libraries, spec 15.8)
  public string CName => ImportedSymbol ?? (IsExtern ? "dfx_" + Name : "f_" + Name.Replace('.', '_').Replace("==", "op_eq")
    + (OverloadIndex > 0 ? "_o" + CodeGen.StableId(string.Join(",", Params.Select(p => p.Type)) + "|" + GenericT + "|" + CVariadicFixed) : ""));
  public bool IsExtern { get; init; }
  // a public function of a compiled Dflat library (spec 15.8): no body here, the C symbol of its .dfi, its error part as the .dfi says
  public string? ImportedSymbol { get; init; }
  public bool IsImported => ImportedSymbol != null;       // extern fun: a C function of a library, no body, never returns an error (spec 15.8, 15.9)
  public string? CSymbol { get; init; }     // a native of a .dflib: the name of the C function (its Dflat name may differ, spec 22)
  public string? Convention { get; init; }  // ... and its calling convention: cdecl, stdcall, fastcall, vectorcall
  public string Ret { get; }
  public HashSet<int> Gives { get; init; } = new();   // the results written ->T: the caller owns them (spec 13.1.1)
  public bool DeclaresGift { get; init; }            // its first result is written ->T in the declaration (not inferred)
  public HashSet<int> Writes { get; init; } = new();  // the results written &T: lent read/write, the caller changes them in place
  public HashSet<int> WritableCounted { get; init; } = new();   // several results: the ones written &@T (read/write counted, spec 12.7)
  public List<ParamSig> Params { get; }
  public Node Node { get; }
  public string? EnumName { get; }

  // classes
  public ClassInfo? Class { get; set; }
  public StructInfo? Struct { get; set; }    // a method of a struct: its first C parameter is the struct itself, self (spec 11.1.5.2)
  public bool IsStatic { get; set; }
  public bool IsOverride { get; set; }
  public bool IsCtor { get; set; }
  public bool IsInit { get; set; }
  public FunSig? CtorInit { get; set; }       // a constructor: the init function it runs on the new object (spec 11.1.1)
  public FunSig? ParentInit { get; set; }     // an init function: the init function of the parent its prologue runs (null: none, or a chain calls one)
  public bool ChainsToSelf { get; set; }      // an init function that starts with : Foo(...), another constructor of its class
  public bool IsStaticInit { get; set; }
  public Vis Visibility { get; set; } = Vis.Public;
  public int Slot { get; set; } = -1;
  public bool ReturnsOwned { get; set; }      // returns new or moved objects (false: borrowed ones)
  public bool RetWritable { get; set; }       // fun &@T make(): the counted result is read/write (spec 12.7)
  public bool ReturnsOwnedSet { get; set; }
  public bool IsDtor { get; set; }            // the atEnd of a class
  public bool IsAccessor { get; set; }        // get_ / set_ of a property with accessor blocks: no error part, what it lets out is a Panic (spec 11.1.4)
  // can a silent throw leave this function? Constructors, init functions, destructors, == operators and the entry point never return
  // a silent exception (spec 15.7.6): there it is seen only by a catch of the same function and otherwise does nothing
  public bool CanEmitSilent => !IsImported && !IsCtor && !IsInit && !IsStaticInit && !IsDtor && !IsAccessor && !IsAbstract && !IsExtern && GenericT == null && !Name.EndsWith(".==") && Name != "main";
  public bool IsAbstract { get; set; }   // a trait function without a body
  public bool IsAsParent { get; set; }   // asparent: called only by the children of the object, through their parent reference (spec 12.5)
  public bool IsUnrestricted { get; set; }   // unrestricted: public, and also callable through a read-only reference (spec 12.5)
  public int TSlot { get; set; } = -1;   // position among the functions of its trait
  public string? GenericT { get; set; } // a copy of equals(T other) made for this T
  public FunSig Root { get; set; }
  public int GroupSize { get; set; }   // on a root: how many functions override it
  public int? CVariadicFixed { get; set; }   // the copy of a C variadic function for one shape: how many parameters are not the '...' (spec 22)
  public int InstanceDepth { get; set; }      // a copy of a generic function: how deep the chain of copies is
  public string InstanceChain { get; set; } = "";
  internal List<TypeParam>? TemplateParams { get; set; }   // a copy of a generic function: the type parameters of its template (spec 12.4)
  public string? LambdaCtx { get; set; }      // a lambda (spec 13.3.5): the C struct of its context, the hidden first parameter df_ctx
  public List<(string Name, VarInfo Var)> LambdaVars { get; } = new();   // its captures, as the body sees them
  public ClassInfo? LambdaClass { get; set; }   // a lambda of a method that uses properties or the parent: its body sees the class (spec 13.3.1)
  public bool LambdaSelf { get; set; }          // ... and borrows the object: the context keeps it (p_self)
  public HashSet<string> LambdaReadOnlyMembers { get; } = new();   // the properties it uses without listing them: read-only
}

sealed class ParamSig {
  public ParamSig(string name, string type, Node? def) {
    Name = name;
    Type = type;
    Default = def;
  }

  public string Name { get; }
  public string Type { get; }
  public Node? Default { get; }
  public bool IsVariadic { get; init; }   // T name...: an arr<T> filled from the extra arguments
  public bool IsGift { get; init; }       // ->T name: the function owns the object it is given
  public bool IsTupleGift { get; init; }  // ->T name where T is a tuple that owns objects or arrays: a collection of the library takes it (spec 3.2)
  public bool IsImplicitGift { get; init; }   // a plain primary parameter used as a field: given without -> in the call (spec 11.1.1)
  public string? GivenTo { get; init; }    // its class, for the error of a use after the call
  public int Ref { get; init; }           // 0 a copy, 1 a read-only reference, 2 &T name (writable reference, the call writes &x)
  public bool IsParent { get; init; }     // T name as parent: the object pointer is kept in a field (spec 12.5)
  public bool IsWeak { get; init; }       // _T name (spec 12): a weak reference, used through enforce
  public bool IsWritable { get; init; }   // &@T name, &%T name (spec 12.7): read/write, the object has a lock
  public int Pointer { get; init; }       // an extern function: 1 for *S name (the address, read-only), 2 for &*S name (writable) (spec 11.1.5.6)
  public bool Frees { get; init; }        // [~T name]: the function that frees the handle T (spec 22)
  public bool IsHandleGift { get; init; } // ->T name of a handle: the function owns it (spec 22)
}

sealed class VarInfo {
  public string? PersistentGroup { get; set; }   // arr<T> name as persistent id: its block is not freed when it ends (spec 12.1)
  public VarInfo(string type, string cname, bool isConst) {
    Type = type;
    CName = cname;
    IsConst = isConst;
  }

  public bool OwnsArray { get; set; }   // a local array that ends with its scope; return moves it out (spec 6.8.1)
  public string? ArrFlag { get; set; }   // an owned local array that is also assigned borrowed ones (a = b): the C flag "it holds its own array"
  public string? HandoverTo { get; set; }   // an owned local array lent with a = b: the a that takes the array when this one lets it go
  public bool BorrowsArray { get; set; }   // an array parameter, or a local made from another array: ->x cannot take its block
  public bool OwnsTuple { get; set; }   // a typed local tuple that holds arrays: its arrays are its own and end with it (spec 6.8.1)

  public string Type { get; }
  public string CName { get; }
  public bool IsConst { get; }
  public BigInteger? ConstValue { get; set; }   // a const with an integer literal value: usable where a constant is needed (a tuple index)
  public bool Own { get; set; }       // the variable owns its object: it is destroyed when the scope ends
  public bool IsWeak { get; set; }    // a weak reference: used only through enforce
  public bool IsCounted { get; set; } // @T name (spec 12.7): the C variable holds the counting block (df_rc*); reading it gives the object
  public bool IsWritable { get; set; } // &@T name, &%T name (spec 12.7): read/write, its object has a lock taken by enforce
  public bool ReadOnlyRef { get; set; }   // a read-only reference to an object or a collection (spec 1.6.2)
  public bool IsLocal { get; set; }       // declared in the body of a function: it ends with the function (spec 13.1.1)
  public bool IsParam { get; set; }       // a parameter of the function
  public string? LentFromLocal { get; set; }   // the local of the function it borrows from: it cannot be lent as a result
  public bool RefSlot { get; set; }       // &T name of an object, a string or an array: the caller's variable, which owns its value; assigning it ends
                                          // the old value and the caller owns the new one (spec 13.1)
  public long? KnownLength { get; set; }   // an array that starts from a literal or arr<T>[n] and is never assigned again: its length is known
  public string? OwnFlag { get; set; }     // a string variable: the C flag that says whether it owns its string (CodeGen.Strings.cs)
  public bool ReadOnlyString { get; set; } // a string parameter or loop variable: a read-only borrow, never changed in place (spec 4.1)
  public bool LoopVar { get; set; }        // the plain variable of a for loop: a read-only lend of each item (spec 6.4)
  public bool BorrowsUsage { get; set; }   // a counted loop variable: the collection holds the usage of the item, the variable reads it
  public bool FnWrites { get; set; }       // a function value with a & capture (spec 13.3.3)
  public bool FnBorrows { get; set; }      // a function value that may borrow (a lambda with a borrowed capture, or a parameter): it is not
                                           // stored past its variables or returned (spec 13.3.4)
  public List<VarInfo>? FnBorrowed { get; set; }   // ... and the variables it borrows, when they are known (null: not known)
  public bool CapturedReadOnly { get; set; } // inside a lambda: an unlisted capture, a read-only borrow (spec 13.3.1)
  public string? HeapName { get; set; }      // a local struct above 64 KB: the C pointer to its block on the heap (spec 11.1.5.5)
  public bool OwnsStruct { get; set; }       // a struct variable that owns its strings and objects: they end with it (spec 11.1.5.3)
  public bool ReadOnlyStruct { get; set; }   // a plain struct parameter: a read-only lend, its fields are not written (spec 11.1.5.2)
  public string? LendPointer { get; set; }   // &i32 s = f(): the C pointer to the place it lends; CName is (*pointer) (spec 13.1.1)
  public long? PointerCount { get; set; }   // a pointer made from one value and never assigned again: its bounds are known (spec 12.1)
}

sealed class Scope {
  public Scope(Scope? parent) {
    Parent = parent;
  }

  public Scope? Parent { get; }
  public Dictionary<string, VarInfo> Vars { get; } = new();

  public VarInfo? Find(string name) {
    for (var s = this; s != null; s = s.Parent) {
      if (s.Vars.TryGetValue(name, out var v)) {
        return v;
      }
    }
    return null;
  }
}

// Type strings: "i32", "string", "Status" (enum), "i32?" (nullable),
// "(i32 id,string name)" (tuple), "*(i32,string)" (multiple return values), "null" (the null literal)
// Fresh: the value is a new object or a moved one (its owner is whoever receives it)
readonly record struct Expr(string Code, string Type, bool Fresh = false);

// Type checks a Dflat syntax tree (first subset) and emits C.
// Split in partial files: CodeGen.Types.cs, CodeGen.Switch.cs, CodeGen.Nulls.cs, CodeGen.Tuples.cs
public sealed partial class CodeGen {
  static readonly HashSet<string> SignedTypes = new() { "i8", "i16", "i32", "i64" };
  static readonly HashSet<string> UnsignedTypes = new() { "u8", "u16", "u32", "u64" };
  static readonly HashSet<string> RealTypes = new() { "r32", "r64" };
  static readonly HashSet<string> TypeNodeKinds = new() {
    "Type", "ResolvedType", "Nullable", "TupleType", "FunType", "Pointer", "WritablePointer", "Volatile", "Specific"
  };

  // the keys that Console.readKey gives for the keys without a character (stdlib 2)
  static readonly Dictionary<string, int> ConsoleKeys = new() {
    ["KEY_LEFT"] = 0x2190, ["KEY_UP"] = 0x2191, ["KEY_RIGHT"] = 0x2192, ["KEY_DOWN"] = 0x2193,
    ["KEY_ENTER"] = 0x0A, ["KEY_ESC"] = 0x1B, ["KEY_BACKSPACE"] = 0x08, ["KEY_TAB"] = 0x09
  };

  // Console.setColors(Color? text, Color? background): each value is its number (0-15) or -1 for the default colour (stdlib 2)
  Expr SetColorsCall(List<Node> args, Scope scope, Node at) {
    if (args.Count != 2 || args.Any(arg => arg.Kind == "Named")) {
      throw Error("setColors takes the colour of the text and the colour of the background: Console.setColors(Console.Color.White, null)", at);
    }
    var codes = new List<string>();
    foreach (var arg in args) {
      var value = ExprOf(arg, scope, "ConsoleColor?");
      if (value.Type == "null") {
        codes.Add("-1");
      } else if (value.Type == "ConsoleColor") {
        codes.Add($"(int)({value.Code})");
      } else if (value.Type == "ConsoleColor?") {
        codes.Add(WithTemp(value, held => $"({held}.has ? (int){held}.val : -1)"));
      } else {
        throw Error($"setColors takes Console.Color values or null, not {value.Type}", arg);
      }
    }
    codes = ArgsInOrder(args.Cast<Node?>().ToList(), codes, out string prefix);
    return ArgsFirst(new Expr($"df_console_set_colors({codes[0]}, {codes[1]})", "void"), prefix);
  }

  static readonly Dictionary<string, string> MathConsts = new() {
    ["PI"] = "3.141592653589793",
    ["PI_HALF"] = "1.5707963267948966",
    ["PI2"] = "6.283185307179586",
    ["E"] = "2.718281828459045",
    ["SQRT2"] = "1.4142135623730951",
    ["R2D"] = "57.29577951308232",
    ["D2R"] = "0.017453292519943295"
  };

  readonly Dictionary<string, List<FunSig>> funs = new();   // name → overloads
  readonly AliasTable nameAliases = new();   // per file (spec 16)
  readonly AliasTable typeAliases = new();
  readonly List<string> warnings = new();
  string? currentRet;
  int loopDepth;
  bool specWarned;
  int tempCounter;

  public IReadOnlyList<string> Warnings => warnings;

  static CompileException Error(string msg, Node at) {
    return new CompileException(msg, at.Line);
  }

  // level 1 = most important, 3 = least (spec 19.1); 0 = tool notice without a level
  void Warn(string msg, Node at, int level = 0) {
    if (at.Line >= LibraryLine) {
      return;   // code of the compiler's own libraries (vec): not the program's business
    }
    string tag = level > 0 ? $"warning L{level}" : "warning";
    string text = $"({at.Line}): {tag}: {msg}";
    if (!warnings.Contains(text)) {
      warnings.Add(text);   // the same warning on the same line once (a value can be compiled more than once, var x = ... infers it first)
    }
  }

  string NewTemp() {
    tempCounter++;
    return "t_" + tempCounter;
  }

  // a node built by the compiler (not from source), reported at the line of 'at'
  static Node Synthetic(string kind, Node at, string? text = null) {
    return new Node(kind, new Token(TokenKind.Ident, text ?? "", at.Line, 0), text);
  }

  // ---------------------------------------------------------------- entry

  public string Generate(Node program) {
    programNode = program;
    CheckRedeclarations(program);   // a name declared again: the error at the second declaration, before the passes that read names
    LowerIntegerLimits(program);   // uns.MAX, i8.MIN (spec 2.1)
    LowerMutexDecls(program);   // mutex T name = v timeout ms (spec 20.13, CodeGen.Mutex.cs)
    if (TasksMode) {
      LowerTasksTypeNames(program);   // Root.Tasks.Task written in full as a type (spec 16.1, 20)
      LowerTaskStarts(program);   // Task(MyTask).start(): one new handle (spec 20.1, CodeGen.TaskOwners.cs)
      LowerWaitMulti(program, new List<Node>());   // the scopes of the waits on several waitables (spec 20.2.4, CodeGen.WaitMulti.cs)
      LowerWaitDefaults(program);   // enforce wait ... default { v } (spec 20.2, CodeGen.Tasks.cs)
      LowerTaskHandleTypes(program);   // Task<MyTask>, Task<*, i32> (spec 20.9)
      LowerEventTypes(program);   // Event<Size>, Sender<T> (spec 20.4, CodeGen.Events.cs)
    }
    LowerEnforceExprs(program, null);   // enforce expressions become enforce statements (spec 7.2.6)
    CheckTopLevelFeatures(program);
    LowerFieldGroups(program);
    LowerWeakDecls(program);
    LowerTrailingAtEnds(program);   // atEnd after a statement (spec 14.2, form 3, CodeGen.TrailingAtEnd.cs)
    LowerCountedDecls(program);
    LowerCountedTypeArgs(program);
    cloneUsed = UsesClone(program);
    LowerAccessors(program);
    // the runtime chunks and the stdlib parts the linked libraries need (spec 15.8): the program holds them for them
    foreach (var library in LinkedLibraries) {
      needs.UnionWith(library.Runtime.Where(chunk => !chunk.StartsWith("unicode-")));
      unicodeNeeds.UnionWith(library.Runtime.Where(chunk => chunk.StartsWith("unicode-")).Select(chunk => chunk["unicode-".Length..]));
    }
    if (TasksMode) {
      NeedChunk("tasks");   // spec 20.0: the multitasking runtime (DF_TASKS)
    }
    var libraryParts = new Node("LibraryParts", new Token(TokenKind.Ident, "", 0, 0));
    // each name of a part: vec<string> mentions vec and string
    foreach (string part in LinkedLibraries.SelectMany(library => library.Stdlib)
        .SelectMany(part => System.Text.RegularExpressions.Regex.Matches(part, "[A-Za-z_][A-Za-z0-9_]*").Select(match => match.Value)).Distinct()) {
      libraryParts.Add(new Node("Name", new Token(TokenKind.Ident, part, 0, 0), part));   // AddPrelude adds what a program mentions
    }
    program.Children.Add(libraryParts);
    AddPrelude(program);
    program.Children.Remove(libraryParts);
    LowerRegistries(program);   // Registrable (spec 11.2.1): the classes of each registry, the checks, the fill of a program (CodeGen.Registries.cs)
    if (TasksMode) {
      LowerAsyncMethods(program);   // fun promise<T> m() of a task: the body returns T (spec 20.18, CodeGen.Promises.cs)
    }
    ProgramNode = program;
    definedTypes.Add("df_arr_string");   // defined by the runtime
    definedTypes.Add("df_arr_u8");
    foreach (var statement in program.Children) {
      if (statement.Kind == "Enum") {
        DeclareEnum(statement);
      }
    }
    DeclareHandles(program);   // spec 22
    LiftLibraryDefaults(program);   // a default that is not a constant: a function of the library (spec 15.8)
    RewriteSizedArrays(program);
    DeclareStructs(program);
    RegisterGenerics(program);
    DeclareClasses(program);
    foreach (var statement in program.Children) {
      if (statement.Kind == "Alias") {
        RegisterAlias(statement);
      }
    }
    foreach (var statement in program.Children) {
      if (statement.Kind == "Enum") {
        RegisterEnum(statement);
      }
    }
    RegisterStructs();
    PrepareTracked();   // struct<fixed, tracked> (spec 12.1): before the classes and functions, whose types are checked
    CollectPersistentGroups(program);   // the ids of as persistent (spec 12.1)
    RegisterClasses();
    LinkedGenericCopies();   // the copies of the stdlib generics the compiled libraries use (spec 15.8)
    RegisterStructMethods();
    CountOwnedSets();   // set values that own strings (spec 11.3.6.1): once the classes of the members are known
    CheckClassInstances();
    DeclareImportedVars(program);   // the globals and variables of the compiled libraries (spec 15.8)
    DeclareGlobalConsts(program);
    DeclareGlobals(program);   // spec 18
    DeclareFileVars(program);   // the top-level variables its functions use (spec 14.1)
    DeclareTopSemaphores(program);   // the top-level semaphores, seen by the functions (spec 20.14)
    CheckGlobalUses(program);
    foreach (var statement in program.Children) {
      if (statement.Kind == "Fun") {
        if (RegisterNativeVariable(statement)) {
          continue;   // T x -> native T x: a C variable (spec 22)
        }
        if (IsGenericFunNode(statement)) {
          RegisterGenericFun(statement);
        } else {
          RegisterFun(statement, null);
        }
      }
    }

    LinkFreeingFunctions();   // [~T name] (spec 22)
    CheckCallbackAliases();   // spec 22
    if (SymbolsOnly) {
      return DumpSymbols(program);   // --symbols: the declarations, no bodies (CodeGen.Symbols.cs)
    }
    FinishFileVars(program);   // the top-level var declarations whose type needs the functions (spec 14.1)
    PlanFileTaskHandles(program);   // what the top-level Task variables hold, for the functions that name them (spec 20.9)
    InferGivenResults();   // spec 13.1.1: a plain result that is built here is given
    ImplyCallMarkers(program);   // spec 13.1: f(x) takes the marker of its parameter (CodeGen.ImpliedMarkers.cs)
    FindWrittenStatics(program);   // with threads, the static fields the program writes have a lock (G7); after the markers of the calls
    if (lockedObjectStatics.Count > 0) {
      InferGivenResults();   // spec 20.12: a result that lends a static object written by threads gives a copy (StaticResultRoot)
      cloneUsed = true;   // those results and the top-level declarations that read such a static are copies (CodeGen.StaticLocks.cs)
    }
    CollectArgsOfReadCalls(program, null);   // spec 6.8.1: new arrays lent to calls whose result is only read
    ClassifyReturns();
    LowerGlobalAccesses(program);   // spec 18.3: copies of lent results, the locks of field reads and writes
    LowerCountedVars(program);
    WarnCountedCycles();
    FindFailingFunctions();

    var protos = new StringBuilder();
    protos.Append(nativeVarDecls);   // the C variables of the .dflib files (spec 22)
    var bodies = new StringBuilder();
    // (a snapshot: compiling a body can make copies of generic functions, which are added to funs)
    foreach (var fun in funs.Values.SelectMany(overloads => overloads).Where(fun => !fun.IsAbstract).ToList()) {
      if (fun.IsExtern) {
        protos.Append(ExternDeclarations(fun));   // the C prototype and the wrapper (CodeGen.Extern.cs)
        continue;
      }
      if (fun.IsImported) {
        protos.Append(Signature(fun)["static ".Length..]).Append(";\n");   // defined by the binary of its library (spec 15.8)
        continue;
      }
      if (IsCVariadic(fun) && fun.CVariadicFixed == null) {
        continue;   // a mapping that gives its '...' on to a native: only its copies for each shape are compiled (spec 22)
      }
      protos.Append(Signature(fun)).Append(";\n");
      string emitted = fun.IsCtor ? EmitConstructor(fun) : EmitFun(fun);
      bodies.Append(lockedMethods.Contains(fun) ? LockedMethodCode(fun, emitted, protos) : emitted).Append('\n');   // spec 18.4
    }

    if (LibraryBuild != null) {
      // a library has no main: its start and its end are functions the program calls (spec 15.8): the statics, variables and globals of
      // the library with its atLibStart, then its atEnd and their end
      var library = new StringBuilder();
      library.Append(LibraryExports());
      library.Append(LibraryIdsFunction());
      library.Append($"void df_libstart_{LibraryBuild}(void) {{\n{StaticInitCode()}}}\n");
      library.Append($"void df_libend_{LibraryBuild}(void) {{\n{StaticEndCode()}}}\n");
      return Assemble(protos, bodies, library);
    }

    // a main function is the entry point (spec 14.1); otherwise the top-level statements are
    var topLevel = program.Children.Where(statement =>
      statement.Kind is not ("Fun" or "Alias" or "Enum" or "Class" or "Trait" or "GenericSet" or "Namespace" or "NamespaceLocal" or "Struct" or "Handle")).ToList();
    if (funs.TryGetValue("main", out var mains)) {
      if (topLevel.Count > 0) {
        throw Error("a program starts either from top-level code or from a main function, not both", topLevel[0]);
      }
      return Assemble(protos, bodies, EntryPoint(mains));
    }

    // top-level statements: main(); an exception reaching the top level is a panic
    fn = NewFunctionContext("main()", "i32", true);
    assign = new AssignState();
    currentRet = null;
    var statements = program.Children.Where(statement => statement.Kind is not ("Fun" or "Alias" or "Enum" or "Class" or "Trait" or "GenericSet" or "Struct" or "Handle")).ToList();
    var root = PrepareFrame(statements, new Scope(fileScope.Vars.Count > 0 ? fileScope : null), FrameKind.Function);
    root.OuterHandler = fn.PanicLabel;
    var mainBody = new StringBuilder();
    EmitHoists(root, mainBody, "  ");
    EmitFrameBody(root, mainBody, 1);
    var main = new StringBuilder();
    main.Append("int main(int argc, char** argv) {\n");
    main.Append("  df_init();\n  df_set_args(argc, argv);\n");
    main.Append(LinkedStartCode());   // the compiled libraries first (spec 15.8)
    main.Append(StaticInitCode());
    if (fn.UsesTmp) {
      fn.Decls.Append("  size_t df_tm = df_tmp_top;\n  (void)df_tm;\n");
    }
    main.Append(fn.Decls);
    // the first line of the root file: the namespace lines of the other files come first in the merged program
    var firstStatement = statements.FirstOrDefault(statement => statement.Kind is not ("Namespace" or "NamespaceLocal"));
    main.Append(DebugFrame(firstStatement?.Line ?? 0, "Main()"));
    if (fn.UsesRetVar) {
      main.Append($"  int32_t {fn.RetVar} = 0;\n");
    }
    main.Append(mainBody);
    main.Append(TasksEndCode());   // the soft kill of the runnables still running (spec 20.10)
    main.Append(StaticEndCode());
    main.Append(LinkedEndCode());   // the compiled libraries last, in reverse order (spec 15.8)
    main.Append(EventsEndCode());   // the registry of the events, at the very end (spec 20.4)
    main.Append("  return 0;\n");
    main.Append($"  {fn.PanicLabel}: df_panic_unhandled(df_err);\n");
    main.Append("  return 0;\n}\n");
    fn = null;
    return Assemble(protos, bodies, main);
  }

  string Assemble(StringBuilder protos, StringBuilder bodies, StringBuilder main) {
    TaskRunFunctions(protos, bodies);   // the functions the task threads call (spec 20.1, CodeGen.Tasks.cs)
    string debugHelpers = DebugCollectionHelpers();   // --debug: what the debugger calls to list the items of the collections
    // the copies of equals the program needs (found while compiling everything else), then the class tables
    while (pendingInstances.Count > 0) {
      var instance = pendingInstances[0];
      pendingInstances.RemoveAt(0);
      protos.Append(Signature(instance)).Append(";\n");
      bodies.Append(EmitFun(instance)).Append('\n');
    }
    CheckTaskAccess();   // what the code of a task uses, threads started by threads (spec 20.12, 20.1)
    protos.Append(variadicWrappers);   // the wrappers of the shapes of the C variadic calls, after every prototype (spec 22)
    protos.Append(callbackWrappers);   // the C functions that C calls back, which call the Dflat functions (CodeGen.Callbacks.cs)
    KeyableFieldWarnings();   // spec 11.2.1
    EmitClassTables();
    EmitKidsHelpers(protos, bodies);   // the list of the adopted children of a parent seen through a trait (F8, CodeGen.ParentTraits.cs)
    foreach (var cls in classOrder.Where(IsStdlibClass)) {
      stdlibSymbols.Add(cls.Descriptor);   // the record of a stdlib class: one, in the program (spec 15.8)
    }
    var output = new StringBuilder();
    output.Append("/* generated by dfcompiler */\n");
    output.Append($"#define DF_UNS_BITS {Bits(NativeUns)}\n");
    if (needs.Contains("tasks")) {
      output.Append("#define DF_TASKS 1\n");   // spec 20.0: import Root.Tasks, the runtime is thread safe (Runtime.cs)
    }
    output.Append(RuntimeLinkage.Apply(Runtime.Source, RuntimeMode)).Append('\n');   // spec 15.8: one runtime per program
    output.Append(RuntimeLinkage.Apply(OptionalRuntime(), RuntimeMode));
    output.Append("/* ---- program ---- */\n\n");
    output.Append(literalCode).Append('\n');
    output.Append(typeDefs);
    output.Append(listNodeTypes);
    foreach (var cls in classOrder.Where(cls => cls.ParentField != null)) {
      output.Append($"#define DF_ADOPTED_{cls.Name} {(adoptedClasses.Contains(cls.Name) ? 1 : 0)}\n");
    }
    output.Append(ObservedBitTable());
    output.Append(functionNames).Append('\n');
    output.Append(enumCode);
    output.Append(structProtos);   // the prototypes of the struct helpers: the array helpers call them, they call the array helpers
    output.Append(arrayCode);
    output.Append(structCode);   // the printers, clones and drops of the structs (CodeGen.Structs.cs)
    output.Append(ExportLinkage(classGlobals.ToString())).Append('\n');
    output.Append(StdlibLinkage(protos.ToString())).Append('\n');
    output.Append(ExportLinkage(StdlibLinkage(classCode.ToString())));
    output.Append(tupleItemCode);   // the copies and ends of tuple items (CodeGen.TupleArrays.cs)
    output.Append(lambdaHelpers);   // the comparers of sort(lambda) (CodeGen.Functional.cs)
    output.Append(StdlibLinkage(bodies.ToString()));
    output.Append(debugHelpers);
    output.Append(main);
    return output.ToString();
  }

  // the C main that calls the Dflat main function (spec 14.1): main(), main(arr<string> args), main(string args...)
  StringBuilder EntryPoint(List<FunSig> mains) {
    if (mains.Count > 1) {
      throw Error("more than one main function", mains[1].Node);
    }
    var entry = mains[0];
    if (entry.Params.Count > 1 || (entry.Params.Count == 1 && entry.Params[0].Type != "arr<string>")) {
      throw Error("main takes no parameters, or arr<string> args, or string args...", entry.Node);
    }
    if (entry.Ret is not ("void" or "i32")) {
      throw Error("main returns int or nothing", entry.Node);
    }
    var main = new StringBuilder();
    main.Append("int main(int argc, char** argv) {\n");
    main.Append("  df_init();\n  df_set_args(argc, argv);\n");
    main.Append(LinkedStartCode());   // the compiled libraries first (spec 15.8)
    main.Append(StaticInitCode());
    var entryArgs = new List<string>();
    if (entry.Params.Count == 1) {
      entryArgs.Add("df_args");
    }
    string call = $"{entry.CName}({string.Join(", ", entryArgs)})";
    if (PairReturn(entry)) {
      // main returns its exit code with its exception: an exception nobody handled is a panic
      if (entry.Ret == "void") {
        main.Append($"  df_exception* error = {call};\n");
      } else {
        main.Append($"  {ResultPair("int32_t")} result = {call};\n  df_exception* error = result.err;\n  int32_t code = result.value;\n");
      }
      main.Append("  if (error) {\n    df_panic_unhandled(error);\n  }\n");
    } else if (entry.Ret == "void") {
      main.Append($"  {call};\n");
    } else {
      main.Append($"  int32_t code = {call};\n");
    }
    main.Append(TasksEndCode());   // the soft kill of the runnables still running (spec 20.10)
    main.Append(StaticEndCode());
    main.Append(LinkedEndCode());   // the compiled libraries last, in reverse order (spec 15.8)
    main.Append(EventsEndCode());   // the registry of the events, at the very end (spec 20.4)
    main.Append(entry.Ret == "void" ? "  return 0;\n}\n" : "  return (int)code;\n}\n");
    return main;
  }

  void RegisterAlias(Node a) {
    var target = a.Children[0];
    if (target.Kind == "FunType") {
      RegisterFunAlias(a, target);   // alias [stdcall] fun i32(i32) as Name: a function type, the type of a callback (spec 22)
      return;
    }
    if (target.Kind == "Type" && target.Children.Count > 0 && genericClasses.ContainsKey(target.Text!)) {
      typeAliases.Set(a.Text!, ResolveType(target), a.Line);   // alias Source<string> as SourceString: the copy (spec 16)
      return;
    }
    if (target.Kind != "Type" || target.Children.Count > 0) {
      throw Error("alias target must be a plain name or type", a);
    }
    string t = target.Text!;
    if (IsKnownType(t)) {
      typeAliases.Set(a.Text!, Normalize(t), a.Line);
    } else {
      nameAliases.Set(a.Text!, t, a.Line);
    }
  }

  // enumName: set for static methods declared inside an enum
  FunSig? RegisterFun(Node funNode, string? enumName, ClassInfo? cls = null, StructInfo? owner = null) {
    string name = owner != null ? owner.Name + "." + funNode.Text : cls != null ? cls.Name + "." + funNode.Text : enumName == null ? funNode.Text! : enumName + "." + funNode.Text;
    if (cls == null && enumName == null && owner == null && classes.ContainsKey(name)) {
      throw Error($"a function cannot be named like the class '{name}'", funNode);
    }
    foreach (var child in funNode.Children) {
      if (child.Kind is "GenericParams" or "Where") {
        throw NotSupported("Generics", child);
      }
    }
    string ret = "void";
    var rets = funNode.Children.FirstOrDefault(child => child.Kind == "Returns");
    if (rets != null) {
      if (rets.Children.Count == 1) {
        // the exit code of main is an int, given to the system as an i32
        bool isMainInt = enumName == null && funNode.Text == "main" && rets.Children[0] is { Kind: "Type", Text: "int" };
        if (HasPointerBound(rets.Children[0])) {
          throw NotSupported("a bound in the type of a result (*T{count} is for declarations)", rets);
        }
        ret = isMainInt ? "i32" : ResolveType(rets.Children[0]);
        if (funNode.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("extern") == true) {
          ret = CPointersOf(ret, rets);   // extern fun **byte names(): C returns a char**, read item by item as C pointers (spec 12.1)
        }
        if (rets.Text is "counted" or "counted-rw") {
          ret = CountedTypeOf(ret, rets, true);   // fun @Dog make(): the caller receives the usage (spec 12.7)
        }
        if (rets.Text is "weak" or "weak-rw") {
          if (!IsClass(ret)) {
            throw Error("only objects have weak references", rets);
          }
          ret = "_" + ret;   // fun %Dog recent(): the caller receives a weak reference of its own (spec 13.1, 12.7)
        }
      } else {
        var resultMarks = rets.Text is string text && text.StartsWith("marks:") ? text[6..].Split(',') : Array.Empty<string>();
        ret = "*" + MakeTuple(rets.Children.Select((typeNode, index) => {
          string type = ResolveType(typeNode);
          bool counted = resultMarks.Contains("c" + index) || resultMarks.Contains("r" + index);   // fun @Dog, i32 pick(), fun &@i32, bool get()
          bool weak = resultMarks.Contains("k" + index) || resultMarks.Contains("q" + index);   // fun %Dog, i32 recent(), fun &%Dog, i32 editor()
          if (weak && !IsClass(type)) {
            throw Error("only objects have weak references", typeNode);
          }
          return (counted ? CountedTypeOf(type, typeNode, true) : weak ? (resultMarks.Contains("q" + index) ? "~" : "_") + type : type, (string?)null);
        }));
      }
    }
    if (rets != null) {
      CheckTrackedResult(ret, rets);   // a tracked struct cannot move (spec 12.1)
    }
    var ps = new List<ParamSig>();
    var paramsNode = funNode.Children.First(child => child.Kind == "Params");
    foreach (var p in paramsNode.Children) {
      if (ParamFeatures.TryGetValue(p.Kind, out var feature)) {
        throw NotSupported(feature, p);
      }
      if (p.Kind == "VariadicParam" && paramsNode.Children.Count(other => other.Kind == "VariadicParam") > 1) {
        throw Error("a function has at most one variadic parameter (T name...) (spec 13.4)", p);
      }
      if (p.Kind == "VariadicParam" && p != paramsNode.Children[^1]) {
        throw Error("a variadic parameter (T name...) must be the last one", p);
      }
      if (p.Children.Any(child => child.Kind == "Volatile")) {
        throw NotSupported("Pointers", p);
      }
      if (p.Children.Any(child => child.Kind == "AsParent")) {
        throw Error("'as parent' goes on a parameter in the header of a class (spec 12.5)", p);
      }
      if (ps.Any(existing => existing.Name == p.Text)) {
        throw Error($"duplicate parameter '{p.Text}'", p);
      }
      var def = p.Children.FirstOrDefault(child => child.Kind == "Default");
      int pointer = 0;
      if (p.Children[0].Kind is "Pointer" or "WritablePointer" && funNode.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("extern") == true
          && TryResolveType(p.Children[0].Children[0]) is string pointed && IsStruct(pointed)) {
        pointer = p.Children[0].Kind == "Pointer" ? 1 : 2;   // extern fun f(*Vec2 v): the address of the struct (spec 11.1.5.6)
        p.Children[0] = p.Children[0].Children[0];
      }
      if (HasPointerBound(p.Children[0])) {
        throw NotSupported("a bound in the type of a parameter (*T{count} is for declarations)", p);
      }
      string paramType = ResolveType(p.Children[0]);
      if (funNode.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("extern") == true) {
        paramType = CPointersOf(paramType, p);   // extern fun f(**byte names): C receives a char** (spec 12.1)
      }
      CheckTrackedCollection(paramType, p);   // vec<T> of a tracked struct (spec 12.1)
      // a constructor of the body takes a set value, as the primary one (spec 11.3.6): it is not copied per member
      if (IsSetValue(paramType) && cls != null && !classInstanceArgs.ContainsKey(cls.Name) && funNode.Line < LibraryLine && p.Children[0] is { Kind: "Type" } setNode && setNode.Text == paramType
          && funNode.Text?.StartsWith("__init") != true) {
        throw NotSupported("A set as the type of a parameter of a method (one copy per type: a generic method, spec 11.3.6)", p);
      }
      bool variadic = p.Kind == "VariadicParam";
      if (variadic) {
        CheckVariadicParam(p, paramType);   // spec 13.4
      }
      // &T: a writable lend (spec 13.1); a plain parameter keeps the old behaviour until the read-only lend is built (1.6.2)
      int reference = p.Kind == "WritableRefParam" ? 2 : 0;
      if (reference == 0 && p.Kind == "Param" && IsBigStruct(paramType)) {
        reference = 1;   // a struct above 64 KB is lent by its address (spec 11.1.5.5)
      }
      if (reference == 2 && def != null) {
        throw Error($"the writable reference '{p.Text}' cannot have a default value: it needs a variable", p);
      }
      bool weakParam = p.Children.Any(child => child.Kind == "Weak");
      if (weakParam && !IsClass(paramType)) {
        throw Error("only objects have weak references", p);
      }
      if (p.Children.Any(child => child.Kind == "Counted")) {
        paramType = CountedTypeOf(paramType, p, true);   // @Dog dog, @i32 n: the function holds its own usage (spec 12.7)
      }
      if (weakParam) {
        paramType = "_" + paramType;   // _Dog dog: the function holds its own weak reference (spec 12.7)
      }
      if (p.Children[0] is { Kind: "Type", Text: "Task" or "Thread" } taskType && taskTypeSpecs.ContainsKey(taskType)) {
        taskParamTypes[(funNode, p.Text!)] = taskType;   // Task<MyTask> t (spec 20.9)
      }
      if (p.Children[0] is { Kind: "Type", Text: "Event" } eventType && eventTypeSpecs.ContainsKey(eventType)) {
        eventParamTypes[(funNode, p.Text!)] = eventType;   // Event<Size> e (spec 20.4)
      }
      ps.Add(new ParamSig(p.Text!, variadic ? "arr<" + paramType + ">" : paramType, def?.Children[0]) {
        IsWritable = p.Children.Any(child => child.Kind == "ReadWrite"),
        IsVariadic = variadic,
        IsGift = p.Kind == "GiftParam" && (IsClass(paramType) || paramType == "string" || IsArr(paramType) || StructHoldsObjects(paramType) || SetOwns(paramType)
          || (IsFunType(paramType) || paramType == "string?") && funNode.Line < LibraryLine),   // ->fun, ->string? of the program (the collections of the library copy their items)
        IsTupleGift = p.Kind == "GiftParam" && TupleHoldsArrays(paramType),
        Ref = reference,
        IsWeak = weakParam,
        Pointer = pointer,
        Frees = p.Children.Any(child => child.Kind == "Frees"),
        IsHandleGift = p.Kind == "GiftParam" && IsHandle(paramType)
      });
      bool nativeOut = reference == 2 && funNode.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("extern") == true;
      if (IsHandle(paramType) && (reference != 0 && !nativeOut || weakParam || variadic || p.Children.Any(child => child.Kind is "Counted" or "ReadWrite"))) {
        throw NotSupported("a handle parameter other than T name, ->T name or [~T name] (spec 22)", p);
      }
    }
    bool isExtern = funNode.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("extern") == true;
    bool noBody = funNode.Children.Any(child => child.Kind == "NoBody");
    if ((IsCountedType(ret) || ps.Any(param => IsCountedType(param.Type))) && isExtern) {
      // C knows no counting block: an extern function takes and gives plain values (spec 15.9); a counted variable is passed by its value
      throw Error("an extern function takes and gives plain values, not counted ones (@T): pass the value itself (spec 12.7, 15.9)", funNode);
    }
    if (isExtern) {
      CheckExtern(funNode, cls, enumName, ret, ps, noBody);
    } else if (noBody && cls?.IsTrait != true && !funNode.Children.Any(child => child.Kind == "Imported")) {
      throw Error("functions without a body are only valid in traits", funNode);
    }
    if (!funs.TryGetValue(name, out var overloads)) {
      overloads = new List<FunSig>();
      funs[name] = overloads;
    }
    if (overloads.Count > 0 && (isExtern || overloads.Any(existing => existing.IsExtern))) {
      throw Error($"'{name}' is an extern C function: C has no overloads, so the name can be used once", funNode);
    }
    // overloads differ by number, order or types of parameters; the return type alone doesn't count
    if (overloads.Any(existing => existing.Params.Select(param => param.Type).SequenceEqual(ps.Select(param => param.Type)))) {
      throw Error($"function '{name}' with these parameter types is already defined", funNode);
    }
    static string Unmarked(string type) => type.TrimStart('@', '_', '^', '~');
    if (overloads.Any(existing => existing.Params.Select(param => Unmarked(param.Type)).SequenceEqual(ps.Select(param => Unmarked(param.Type))))) {
      // f(Dog d) and f(@Dog d), f(@Dog d) and f(%Dog d): the call needs no marker, so it cannot choose between them (spec 13.2)
      throw Error($"function '{name}' differs from another '{name}' only by the markers of its parameters: a call needs no marker, so it cannot choose (spec 13.2)", funNode);
    }
    if (ret != "void" && !IsMulti(ret) && !isExtern && !noBody) {
      MarkImplicitReturn(funNode);   // before ClassifyReturns, so a last expression that makes an object moves it
    }
    var marked = rets?.Text is string marks && marks.StartsWith("marks:") ? marks[6..].Split(',') : Array.Empty<string>();
    var gives = marked.Where(mark => mark[0] == 'g').Select(mark => int.Parse(mark[1..])).ToHashSet();
    var writableCounted = marked.Where(mark => mark[0] == 'r').Select(mark => int.Parse(mark[1..])).ToHashSet();
    var writes = marked.Where(mark => mark[0] == 'w').Select(mark => int.Parse(mark[1..])).ToHashSet();
    var lentParts = new HashSet<int>();
    foreach (int written in writes) {
      string writtenType = IsMulti(ret) ? TupleElems(ret)[written].Type : ret;
      if (!(IsClass(writtenType) || IsArr(writtenType))) {
        if (IsMulti(ret)) {
          lentParts.Add(written);   // fun &i32, string pick(): that result is the address of a place (spec 13.1.1)
          continue;
        }
        ret = "&" + ret;   // fun &i32 scoreRef(): the address of the place (spec 13.1.1)
      }
    }
    if (lentParts.Count > 0) {
      var parts = TupleElems(ret);
      ret = "*(" + string.Join(",", parts.Select((part, index) => (lentParts.Contains(index) ? "&" : "") + part.Type + (part.Name != null ? " " + part.Name : ""))) + ")";
    }
    foreach (int given in gives) {
      string givenType = IsMulti(ret) ? TupleElems(ret)[given].Type : ret;
      if (IsNumeric(givenType) || givenType is "bool" or "char" || enums.ContainsKey(givenType)) {
        Warn($"-> on a {DisplayName(givenType)} result is ignored: a basic value is a copy (spec 13.1.1)", rets!, 1);
      }
    }
    var native = funNode.Children.FirstOrDefault(child => child.Kind == "Native");   // a native of a .dflib (spec 22)
    var imported = funNode.Children.FirstOrDefault(child => child.Kind == "Imported");   // a function of a compiled library (spec 15.8)
    var fun = new FunSig(name, ret, ps, funNode, enumName) { OverloadIndex = overloads.Count, IsExtern = isExtern, ImportedSymbol = imported?.Text, RetWritable = rets?.Text is "counted-rw" or "weak-rw", Gives = gives, DeclaresGift = gives.Contains(0), Writes = writes, WritableCounted = writableCounted,
      CSymbol = native?.Children.FirstOrDefault(child => child.Kind == "CSymbol")?.Text, Convention = native?.Text };
    overloads.Add(fun);
    return fun;
  }

  // a & parameter is the address of the caller's variable, so the function can replace its value (spec 13.1); a read-only reference to an
  // object is the object pointer itself, to any other type the address of the variable; a parent is the object pointer (spec 12.5)
  bool IsByPointer(ParamSig p) => !p.IsParent && (p.Ref == 2 || p.Ref != 0 && !IsClass(p.Type));
  string ParamCType(ParamSig p) => IsByPointer(p) ? (p.Ref == 1 ? "const " : "") + CType(p.Type) + "*" : CType(p.Type);
  string ParamName(ParamSig p) => (IsByPointer(p) ? "p_" : "v_") + p.Name;

  string Signature(FunSig f) {
    var list = f.Params.Select(p => $"{ParamCType(p)} {ParamName(p)}").ToList();
    if (f.LambdaCtx != null) {
      list.Insert(0, "void* df_ctx");   // a lambda receives its context (spec 13.3.5)
    }
    if (f.Class != null && !f.IsStatic && !f.IsCtor) {
      list.Insert(0, $"{CType(f.Class.Name)} self");
    }
    if (f.Struct != null && !f.IsStatic) {
      list.Insert(0, $"{(f.IsUnrestricted ? "const " : "")}{f.Struct.CName}* self");   // the struct itself, changed in place (spec 11.1.5.2)
    }
    string ps = list.Count == 0 ? "void" : string.Join(", ", list);
    if (IsSharedStdlib(f) || IsRegistryLink(f)) {
      stdlibSymbols.Add(f.CName);   // defined once, in the program, when libraries are linked (spec 15.8, 11.2.1)
    }
    return $"static {RetCType(f)} {f.CName}({ps})";
  }

  // "an i32", "an r64", "an Item", "a u64", "a string"
  static string Article(string type) =>
    type.Length > 0 && ("aeioAEIO".Contains(type[0]) || type[0] == 'r' && type.Length > 1 && char.IsDigit(type[1])) ? "an" : "a";

  // a body that is a single expression returns its value (spec 13): written as a return, so it is checked, moved and cleaned up like one.
  // A longer body returns only with return
  static void MarkImplicitReturn(Node funNode) {
    if (funNode.Children.FirstOrDefault(child => child.Kind == "Block") is not Node block || block.Children.Count != 1) {
      return;
    }
    var last = block.Children[^1];
    if (last.Kind == "ExprStmt" && last.Children[0].Kind is not ("Finalize" or "Done")) {
      block.Children[^1] = Synthetic("Return", last, "implicit").Add(last.Children[0]);
    }
  }

  string EmitFun(FunSig f) {
    if (f.Ret != "void" && !IsMulti(f.Ret) && !f.IsCtor && !f.IsInit && !f.IsStaticInit) {
      MarkImplicitReturn(f.Node);   // also the functions made by the compiler (equals)
    }
    fn = NewFunctionContext(FunHeader(f), f.Ret, false);
    fn.PairOf = PairReturn(f) ? f : null;
    assign = new AssignState();
    currentRet = f.Ret;
    currentEnum = f.EnumName;
    currentClass = f.Class ?? f.LambdaClass;
    currentFun = f;
    currentGenericT = f.GenericT;
    initializing = f.IsInit || f.IsStaticInit || f.Class is { IsTrait: true } && f.Name.EndsWith(TraitInitSuffix);   // a trait constructor too (spec 11.2)
    var scope = new Scope(FileScopeFor(f));
    callScope = scope;
    if (f.Class != null && !f.IsStatic) {
      scope.Vars["this"] = new VarInfo(f.Class.Name, "self", true);
    }
    currentStruct = f.Struct;
    if (f.Struct != null && !f.IsStatic) {
      // this is the struct itself; an unrestricted method only reads it (spec 11.1.5.2)
      scope.Vars["this"] = new VarInfo(f.Struct.Name, "(*self)", f.IsUnrestricted) { ReadOnlyStruct = f.IsUnrestricted, IsParam = true };
    }
    if (f.LambdaCtx != null) {
      fn.Decls.Append($"  {f.LambdaCtx}* c = ({f.LambdaCtx}*)df_ctx;\n  (void)c;\n");
      if (f.LambdaClass != null && f.LambdaSelf) {
        // the object of the method the lambda was written in: its properties and its parent are reached through it (spec 13.3.1)
        fn.Decls.Append($"  {CType(f.LambdaClass.Name)} self = ({CType(f.LambdaClass.Name)})c->p_self;\n  (void)self;\n");
        scope.Vars["this"] = new VarInfo(f.LambdaClass.Name, "self", true);
      }
      foreach (var (name, variable) in f.LambdaVars) {
        scope.Vars[name] = variable;   // the captures (spec 13.3.1)
      }
    }
    foreach (var p in f.Params) {
      if (IsCountedType(p.Type)) {
        scope.Vars[p.Name] = new VarInfo(CountedBase(p.Type), "v_" + p.Name, false) { IsCounted = true, IsWritable = p.IsWritable };   // spec 12.7
        continue;
      }
      if (IsWeakType(p.Type)) {
        scope.Vars[p.Name] = new VarInfo(p.Type[1..], "v_" + p.Name, false) { IsWeak = true, IsWritable = p.IsWritable };   // spec 12.7
        continue;
      }
      // a reference parameter is a pointer in C; the body reads and writes through it, a read-only one cannot be assigned
      scope.Vars[p.Name] = IsByPointer(p)
        ? new VarInfo(p.Type, $"(*{ParamName(p)})", p.Ref == 1) { ReadOnlyStruct = p.Ref == 1 && IsStruct(p.Type), ReadOnlyRef = p.Ref == 1 && IsArr(p.Type), RefSlot = p.Ref == 2 && (IsClass(p.Type) || IsArr(p.Type) || p.Type == "string" || IsFunType(p.Type) || p.Type == "string?"), BorrowsArray = p.Ref == 2 && IsArr(p.Type) }
        : StringVar(new VarInfo(p.Type, "v_" + p.Name, false) { Own = p.IsGift || p.IsHandleGift, ReadOnlyRef = PlainLend(p), ReadOnlyString = p.Type == "string" && !p.IsGift, IsWeak = p.IsWeak, BorrowsArray = IsArr(p.Type) && !p.IsGift, OwnsArray = OwnsGivenArray(f, p), ReadOnlyStruct = IsStruct(p.Type) && !p.IsGift, OwnsStruct = p.IsGift && IsStruct(p.Type) });
      scope.Vars[p.Name].IsParam = true;
      scope.Vars[p.Name].FnBorrows = IsFunType(p.Type) && !p.IsGift;   // a function parameter may borrow (spec 13.3.4); one given with -> owns its captures
      if (scope.Vars[p.Name].OwnFlag is string flag) {
        // a parameter borrows its string (one taken with -> owns it); assigned again, it may own the new one
        fn.Decls.Append($"  bool {flag} = {(p.IsGift ? "true" : "false")};\n  (void){flag};\n");
      }
    }
    NoteTaskParams(f, scope);   // Task<MyTask> t knows its task (spec 20.9)
    NoteEventParams(f, scope);   // Event<Size> e knows its data (spec 20.4)
    var block = f.Node.Children.First(c => c.Kind == "Block");
    // the atEnd after the function body is its final cleanup; a parameter taken with -> ends with the function
    var statements = new List<Node>(block.Children);
    var trailing = f.Node.Children.FirstOrDefault(c => c.Kind == "AtEnd" && c.Text == "trailing");
    if (trailing != null) {
      statements.Insert(0, Synthetic("AtEnd", trailing).Add(trailing.Children[0]));
    }
    foreach (var p in f.Params.Where(p => p.IsGift && SetOwns(p.Type) && f.Node.Line < LibraryLine)) {
      statements.Insert(0, SetDropNode(p.Name, f.Node));   // ->Pets p: its value ends with the function (spec 11.3.6.1)
    }
    foreach (var p in f.Params.Where(p => p.IsGift && !IsArr(p.Type) && !(p.Type == "string" && !IsByPointer(p)) && !IsStruct(p.Type) && !SetOwns(p.Type) && !IsFunType(p.Type) && p.Type != "string?")) {
      statements.Insert(0, DropNode(p.Name, f.Node));
    }
    foreach (var p in f.Params.Where(p => p.IsGift && p.Type == "string?" && !IsByPointer(p))) {
      // ->string? s: the text ends with the function, unless it was moved on (spec 7.1)
      statements.Insert(0, Synthetic("AtEnd", f.Node, "drop").Add(Synthetic("Block", f.Node).Add(Synthetic("RawC", f.Node, $"df_opt_str_drop(&v_{p.Name});"))));
    }
    foreach (var p in f.Params.Where(p => p.IsGift && IsFunType(p.Type) && !IsByPointer(p))) {
      // ->fun() h: the usage of the function value ends with the function, unless it was moved on (->h leaves it empty, spec 13.3.2)
      string held = $"v_{p.Name}";
      statements.Insert(0, Synthetic("AtEnd", f.Node, "drop").Add(Synthetic("Block", f.Node).Add(Synthetic("RawC", f.Node, $"df_fn_release({held}); {held} = (df_fn){{0}};"))));
    }
    foreach (var p in f.Params.Where(p => p.IsGift && StructHoldsObjects(p.Type))) {
      statements.Insert(0, StructDropNode(p.Name, f.Node));   // ->S p: its strings and objects end with the function (spec 11.1.5.3)
    }
    foreach (var p in f.Params.Where(p => OwnsGivenArray(f, p))) {
      // ->arr<T> p: the array ends with the function, unless it was moved on (spec 6.8.1)
      statements.Insert(0, Synthetic("AtEnd", f.Node, "drop").Add(Synthetic("Block", f.Node).Add(Synthetic("ArrDrop", f.Node, p.Name))));
    }
    foreach (var p in f.Params.Where(p => p.IsHandleGift)) {
      statements.Insert(0, HandleDropNode(p.Name, f.Node));   // ->Db db: the handle ends with the function (spec 22)
    }
    foreach (var p in f.Params.Where(p => IsCountedType(p.Type) || IsWeakType(p.Type))) {
      statements.Insert(0, DoneDropNode(p.Name, f.Node));   // the usage or weak reference of the parameter is released when the function ends
    }
    foreach (var p in f.Params.Where(p => p.Type == "string" && !IsByPointer(p) && (p.IsGift || AssignedAgain(p.Name)))) {
      statements.Insert(0, StrDropNode(p.Name, f.Node));
    }
    foreach (var p in f.Params.Where(p => usesTracked && !IsByPointer(p) && p.Pointer == 0 && IsTrackedHolder(p.Type))) {
      // a tracked struct received by value is a copy: it registers its fields, and leaves the table when the function ends (spec 12.1)
      statements.Insert(0, Synthetic("AtEnd", f.Node, "drop").Add(Synthetic("Block", f.Node).Add(Synthetic("RawC", f.Node, $"df_pt_end((void*)&v_{p.Name}, sizeof(v_{p.Name}));"))));
      statements.Insert(0, Synthetic("RawC", f.Node, $"{TrackedAdoptHelper(p.Type)}(&v_{p.Name});"));
    }
    var root = PrepareFrame(statements, scope, FrameKind.Function);
    root.OuterHandler = fn.FailLabel;
    var body = new StringBuilder();
    if (f.IsInit) {
      body.Append(InitPrologue(f));
    }
    EmitHoists(root, body, "  ");
    EmitFrameBody(root, body, 1);
    if (f.GenericT != null && !assign.Unreachable) {
      throw Error($"every path of equals must return a value (checked for T = {f.GenericT})", f.Node);
    }
    if (f.Ret != "void" && !assign.Unreachable && !f.IsCtor && !f.IsInit && !f.IsStaticInit && !f.IsDtor) {
      // a body longer than one expression gives its result only with return (spec 13)
      throw Error($"this function must return {Article(f.Ret)} {DisplayName(f.Ret)}: the end of its body is reached without return (only a body that is a single expression returns it by itself, spec 13)", f.Node);
    }

    var sb = new StringBuilder();
    sb.Append(Signature(f)).Append(" {\n");
    if (fn.UsesTmp) {
      fn.Decls.Append("  size_t df_tm = df_tmp_top;\n  (void)df_tm;\n");
    }
    sb.Append(fn.Decls);
    sb.Append(DebugFrame(f.Node.Line, null));
    if (fn.UsesRetVar) {
      sb.Append($"  {CType(f.Ret)} {fn.RetVar} = {ZeroValue(f.Ret)};\n");
    }
    sb.Append(body);
    // an exception leaving the function is returned with it. A destructor leaves it for the runtime that called it; a function that
    // returns only its result cannot let one out (the analysis said so): reaching here is an internal error, a panic.
    string failValue = f.Ret == "void" ? "" : " " + ZeroValue(f.Ret);
    if (fn.PairOf != null) {
      sb.Append($"  {fn.FailLabel}: return {PairError(f)};\n");
    } else {
      sb.Append($"  return{failValue};\n  {fn.FailLabel}: df_panic_unhandled(df_err);\n");
    }
    if (f.IsDtor) {
      sb.Replace($"  {fn.FailLabel}: df_panic_unhandled(df_err);\n", $"  {fn.FailLabel}: df_dtor_fail(df_err);\n  return;\n");   // the cleanup goes on, the panic waits for the end of the scope (spec 11.4)
    }
    sb.Append($"  {fn.PanicLabel}: df_panic_unhandled(df_err);\n");
    if (fn.PairOf != null) {
      sb.Append($"  return {PairError(f)};\n");
    } else if (f.Ret != "void") {
      sb.Append($"  return{failValue};\n");
    }
    sb.Append("}\n");
    currentRet = null;
    currentEnum = null;
    currentClass = null;
    currentStruct = null;
    currentFun = null;
    currentGenericT = null;
    initializing = false;
    fn = null;
    callScope = null;
    return sb.ToString();
  }

  // ---------------------------------------------------------------- statements

  static string Pad(int indent) => new(' ', indent * 2);

  // variables given away without -> (Ken(rex) with a plain primary parameter used as a field, spec 11.1.1): a later use is a compile error.
  // The move takes effect at the next statement, so the arguments of the same call still see the variable; = gives it a value again
  readonly Dictionary<VarInfo, string> movedVars = new();
  readonly List<(VarInfo Variable, string To)> pendingMoves = new();

  void EmitStmt(Node s, StringBuilder sb, Scope scope, int indent) {
    callScope = scope;
    EmitStmtCore(s, sb, scope, indent);
    if (DebugInfo && !ReleaseBuild && s.Line > 0 && s.Line < LibraryLine) {
      NoteDebugVars(scope, s.Line);   // after the statement: a declaration sees its own variable (CodeGen.DebugMap.cs)
    }
  }

  void EmitStmtCore(Node s, StringBuilder sb, Scope scope, int indent) {
    if (s.Kind is "PreInc" or "PreDec" or "PostInc" or "PostDec") {
      TaskPropertyWrite(s, scope);   // t.count++: a compile error (spec 20.1)
    }
    GroupsLoweredWrongly(s, scope);   // i.size = 3, i.size += 2 of a struct, lowered for a field group of the same name (CodeGen.FieldGroups.cs)
    foreach (var (variable, to) in pendingMoves) {
      movedVars.TryAdd(variable, to);
    }
    pendingMoves.Clear();
    WarnLoopWithoutCheckpoint(s);   // spec 20.8, level 1
    EmitStrDetaches(s, sb, scope, Pad(indent));   // strings behave as values (spec 4, CodeGen.StringValues.cs)
    EmitCheckpoint(s, sb, Pad(indent));   // a checkpoint of taskRun(): the calls through the handle are served (spec 20.8, CodeGen.Tasks.cs)
    if (EmitPropertyWriteBack(s, sb, scope, indent)) {
      return;   // &obj.prop to a & parameter: a copy written back through W: (H3, spec 11.1.4, CodeGen.PropertyWriteBack.cs)
    }
    if (s.Kind == "Wait") {
      sb.Append(Pad(indent)).Append(TaskWait(s, scope).Code).Append(";\n");   // a bare wait, wait t, wait 250 (spec 20.8)
      return;
    }
    if (s.Kind is "WaitOn" or "WaitMulti" && s.Children.Any(c => c.Kind is "Catch" or "AtEnd" or "EnforceDefault")) {
      EmitWaitClauses(s, sb, scope, indent);   // catch E on x, atEnd, default (spec 20.2.7, CodeGen.WaitMulti.cs)
      return;
    }
    if (s.Kind == "WaitOn") {
      EmitWaitOn(s, sb, scope, indent);   // wait on ev as data { } (spec 20.4.7, CodeGen.Events.cs)
      return;
    }
    if (s.Kind == "WaitMulti") {
      EmitWaitMulti(s, sb, scope, indent);   // spec 20.2.1 (CodeGen.WaitMulti.cs)
      return;
    }
    if (s.Kind == "WaitBranchBody") {
      EmitWaitBranchBody(s, sb, scope, indent);
      return;
    }
    if (s.Kind == "WaitSetEnd") {
      EmitWaitSetEnd(s, sb, Pad(indent));   // the scope of a wait on several waitables ends (spec 20.2.4)
      return;
    }
    if (s.Kind == "Semaphore") {
      EmitSemaphore(s, sb, scope, Pad(indent));   // spec 20.14 (CodeGen.Semaphore.cs)
      return;
    }
    if (globalWrites.TryGetValue(s, out var writtenGlobal) && wrappingGlobal.Add(s)) {
      try {
        EmitGlobalWrite(s, writtenGlobal, sb, scope, indent);   // g.f = v under the write lock (spec 18.3)
      } finally {
        wrappingGlobal.Remove(s);
      }
      return;
    }
    if (s.Kind == "Assign" && s.Text == "=" && s.Children[0].Kind == "Name" && scope.Find(s.Children[0].Text!) is VarInfo reassigned) {
      movedVars.Remove(reassigned);   // rex = Dog("new"): usable again
    }
    NoteTaskAssign(s, scope);   // t = ... for a Task (spec 20.9, CodeGen.TaskHandles.cs)
    string pad = Pad(indent);
    if (!ReleaseBuild && s.Line > 0 && s.Line < LibraryLine && s.Kind is not ("AtEnd" or "Catch" or "Label")) {
      if (DebugInfo) {
        var (dfPath, dfLine) = SourceMap.Place(s.Line);
        sb.Append($"#line {dfLine} \"{DebugLines.CPath(dfPath)}\"\n");   // the debugger shows this statement on its .df line (DebugLines.cs)
        NoteDebugVars(scope, s.Line);   // the variables this statement sees (CodeGen.DebugMap.cs)
      }
      sb.Append($"{pad}DF_LINE({SourceMap.RealLine(s.Line)});\n");   // the line of the statement, for the stack trace (spec 15.2)
    }
    if (s.Children.Any(child => child.Kind == "AtEnd" && child.Text == "trailing")) {
      throw NotSupported("atEnd after this statement (14.2, form 3)", s);   // the others are lowered by LowerTrailingAtEnds
    }
    switch (s.Kind) {
      case "Namespace":
      case "NamespaceLocal":
        sb.Append($"{pad}/* {s.Kind} {s.Text} */\n");
        return;

      case "Decl":
        if (mutexDecls.TryGetValue(s, out var mutexTimeout)) {
          EmitMutexDecl(s, mutexTimeout, sb, scope, pad);   // spec 20.13
          return;
        }
        EmitDecl(s, sb, scope, pad);
        EmitTrackedDecl(s, sb, scope, pad);   // a tracked struct in place: its pointer fields registered (spec 12.1)
        EmitPersistentDecl(s, sb, scope, pad);   // arr<T> name as persistent id (spec 12.1)
        NoteTaskVar(s, scope);   // a Task variable made on its line knows its class (spec 20.9)
        NoteEventVar(s, scope);   // Event<Size> (spec 20.4)
        return;

      case "ReturnHold":
      case "ReturnPost":
        EmitTaskGive(s, sb, scope, pad);   // return! and return? (spec 20.1)
        return;

      case "StrDrop":
        EmitStrDrop(s, sb, scope, pad);
        return;
      case "PtrDrop":
        EmitPointerDrop(s, sb, scope, pad);   // spec 12.1
        return;
      case "HandleDrop":
        EmitHandleDrop(s, sb, scope, pad);   // spec 22
        return;
      case "SetDrop":
        EmitSetDrop(s, sb, scope, pad);   // spec 11.3.6.1
        return;

      case "TupleDrop":
        if (scope.Find(s.Text!) is VarInfo tuple && (TupleHoldsArrays(tuple.Type) || IsOwningNullableTuple(tuple.Type))) {
          sb.Append(pad).Append(OwnedTupleDrop(tuple.Type, tuple.CName)).Append('\n');   // spec 6.8.1
        }
        return;

      case "ArrDrop":
        if (scope.Find(s.Text!) is VarInfo { PersistentGroup: not null } kept && IsArr(kept.Type)) {
          sb.Append(pad).Append($"{kept.CName}.p = NULL; {kept.CName}.len = 0;\n");   // persistent: the block stays in its group (spec 12.1)
          return;
        }
        if (scope.Find(s.Text!) is VarInfo array && IsArr(array.Type)) {
          string drop = array.ArrFlag != null ? $"if ({array.ArrFlag}) {{ {ArrDropHelper(array.Type)}({array.CName}); }} {array.ArrFlag} = false;"
            : $"{HandoverDrop(array, array.CName, scope)}";
          sb.Append(pad).Append($"{drop} {array.CName}.p = NULL; {array.CName}.len = 0;\n");   // spec 6.8.1
        }
        return;

      case "StructDrop":
        if (scope.Find(s.Text!) is VarInfo held && StructHoldsObjects(held.Type)) {
          sb.Append(pad).Append(StructDropCode(held.Type, held.CName)).Append('\n');   // spec 11.1.5.3
        }
        if (scope.Find(s.Text!) is { HeapName: string heap }) {
          sb.Append(pad).Append($"free({heap}); {heap} = NULL;\n");   // a struct above 64 KB (spec 11.1.5.5)
        }
        return;

      case "RawC":
        sb.Append(pad).Append(s.Text).Append('\n');   // C made by the compiler (the release of a loop's counter, EmitForEach)
        return;

      case "PartRef": {
        // for (&Dog d, i32 n) in c: d is the place of the part, as for &Dog d in c (spec 6.4); assigning it ends what it held (13.1)
        var place = LValue(s.Children[1], scope);
        string type = s.Children[0].Text!;
        CheckNotShadowing(s.Text!, scope, s);
        string pointer = $"l_{s.Text}_{++tempCounter}";
        sb.Append(pad).Append($"{CType(type)}* {pointer} = &({place.Code});\n");
        scope.Vars[s.Text!] = new VarInfo(type, $"(*{pointer})", false) { RefSlot = true, OwnsTuple = TupleHoldsArrays(type), IsWritable = true, OwnsStruct = StructHoldsObjects(type) };   // a struct of objects: replaced, the old one ends (the item keeps the new)
        return;
      }

      case "Assign":
        if (TaskPropertyWrite(s, scope) is Node posted) {
          EmitStmt(Synthetic("ExprStmt", s).Add(posted), sb, scope, indent);   // t.delay = 10: the setter, posted through the handle (spec 20.1)
          return;
        }
        if (EmitLockedStaticAssign(s, sb, scope, indent)) {
          return;   // a static written by threads: the value first, then the write under its lock (G7)
        }
        if (ItemNullAssign(s, scope) is Node nullAssign) {
          EmitStmt(nullAssign, sb, scope, indent);   // a[i] ??= v: if a[i] == null { a[i] = v } (spec 7.1)
          return;
        }
        if (SetOwnedAssignCode(s, scope) is string setAssign) {
          sb.Append(pad).Append(setAssign).Append(";\n");   // the old value ends (spec 11.3.6.1)
          return;
        }
        if (HandleAssignCode(s, scope) is string handleAssign) {
          sb.Append(pad).Append(handleAssign).Append(";\n");   // the old handle ends (spec 22)
          return;
        }
        if (CollectionOperator(s, scope) is Node written) {
          EmitStmt(written, sb, scope, indent);   // m += x, s -= x ...: the calls of the members (spec 6.6)
          return;
        }
        if (EmitPointerItemAssign(s, sb, scope, pad)) {
          return;   // names[i] = pointer.to(->c): the block the item owned ends, the array owns the new one (spec 12.1)
        }
        if (EmitTrackedAssign(s, sb, scope, pad)) {
          return;   // a pointer field of a tracked struct, or a tracked struct put in place (spec 12.1)
        }
        sb.Append(pad).Append(AssignCode(s, scope)).Append(";\n");
        return;

      case "MultiAssign":
        EmitMultiAssign(s, sb, scope, pad);
        return;

      case "FileVarCell": {
        // a top-level @T / &@T value used by the functions: its line makes the cell (spec 12.7, 14.1, CodeGen.Classes.cs DeclareFileVar)
        var variable = fileScope.Vars[s.Text!];
        var init = s.Children.FirstOrDefault();
        string code = init == null
          ? (IsNullable(variable.Type) ? "NULL" : NewCell(new Expr(ZeroValue(BaseOf(variable.Type)), BaseOf(variable.Type)), variable.Type, s))
          : CountedCellValue(init.Children[0], scope, variable.Type, variable.IsWritable, init);
        string old = NewTemp();
        sb.Append($"{pad}{{ df_rc* {old} = {variable.CName}; {variable.CName} = {code}; df_rc_release({old}); }}\n");
        return;
      }

      case "ReplaceField":
        EmitReplaceField(s, sb, scope, indent);   // replace message = ... in a constructor (spec 11.1.1)
        return;

      case "ExprStmt": {
        if (s.Text == "literal") {
          throw Error("a literal must be assigned, passed or returned (or be the single expression of a function that returns it)", s);
        }
        if (s.Children[0].Kind == "Finalize") {
          EmitFinalize(s.Children[0], sb, scope, pad);
          return;
        }
        if (s.Children[0].Kind == "Done") {
          EmitDone(s.Children[0], sb, scope, pad);
          return;
        }
        if (s.Children[0].Kind == "TrackedEnd") {
          EmitTrackedEnd(s.Children[0], sb, scope, pad);   // the memory of a local leaves the table of tracked pointers (spec 12.1)
          return;
        }
        if (BitfieldInPlace(s.Children[0], scope) is Node bitfieldAssign) {
          sb.Append(pad).Append(AssignCode(bitfieldAssign, scope)).Append(";\n");
          return;   // f.set(Flags.Two) alone changes f (spec 3.1.1)
        }
        if (s.Children[0].Kind == "Call" && EmitInPlaceStatement(s.Children[0], sb, scope, pad)) {
          return;   // s.trim() alone changes s (spec 4.1)
        }
        var e = ExprOf(s.Children[0], scope);
        if (IsCountedType(e.Type)) {
          // a counted result nobody keeps: its usage is released at once
          sb.Append(pad).Append(CheckRaise($"df_rc_release({e.Code})", "void")).Append(";\n");
          return;
        }
        string k = s.Children[0].Kind;
        if (DroppedSetCode(e, s) is string droppedSet) {
          sb.Append(pad).Append(droppedSet).Append('\n');   // a new set value nobody keeps ends here (spec 11.3.6.1)
          return;
        }
        if (DroppedHandleCode(e) is string droppedHandle) {
          sb.Append(pad).Append(droppedHandle).Append('\n');   // a new handle nobody keeps ends here (spec 22)
          return;
        }
        if (DroppedStructCode(e) is string droppedStruct) {
          sb.Append(pad).Append(droppedStruct).Append(";\n");   // a struct nobody keeps: its strings and objects end here (spec 11.1.5.3)
        } else if (DroppedResultCode(s.Children[0], e) is string dropped) {
          sb.Append(pad).Append(dropped).Append(";\n");   // the new arrays of a result nobody keeps end here (spec 6.8.1)
        } else if (k == "Call" && IsWeakType(e.Type)) {
          sb.Append(pad).Append($"df_rc_unweak({e.Code});\n");   // a weak reference nobody keeps (fun %T, spec 13.1) lets its block go
        } else if (k is "Call" or "Wait" && e.Fresh && IsClass(e.Type)) {
          // a new object nobody keeps ends here
          sb.Append(pad).Append(CheckRaise($"df_drop((void*)({e.Code}))", "void")).Append(";\n");
        } else if (k is "Call" or "Wait" && e.Type == "string") {
          // a string nobody keeps ends here
          sb.Append(pad).Append(e.Fresh ? $"df_str_free({e.Code});\n" : $"(void)({e.Code});\n");
        } else if (k is "Call" or "Wait" or "CtorChain" or "PostInc" or "PostDec" or "PreInc" or "PreDec" or "CValue") {
          // a result nobody keeps: say so to the C compiler (a call that checks an exception is a statement expression)
          sb.Append(pad).Append(e.Type == "void" || IsMulti(e.Type) ? e.Code : $"(void)({e.Code})").Append(";\n");
        } else {
          if (e.Type != "void") {
            Warn("expression result is not used", s);
          }
          sb.Append(pad).Append($"(void)({e.Code});\n");
        }
        return;
      }

      case "Unsafe":
        unsafeDepth++;   // unsafe { } (spec 12.1)
        try {
          sb.Append(pad).Append("{\n");
          EmitBlock(s.Children[0], sb, scope, indent + 1);
          sb.Append(pad).Append("}\n");
        } finally {
          unsafeDepth--;
        }
        return;
      case "Block":
        sb.Append(pad).Append("{\n");
        EmitBlock(s, sb, scope, indent + 1);
        sb.Append(pad).Append("}\n");
        return;

      case "If":
        if (TypeBranch(s, sb, scope, indent)) {
          return;
        }
        EmitIf(s, sb, scope, indent, false);
        return;

      case "IfThen": {
        if (TypeBranch(s, sb, scope, indent)) {
          return;
        }
        var thenScope = scope;
        string condition;
        Node? usage = null;
        if (s.Children[0].Kind == "Is" && s.Children[0].Text != null) {
          (condition, thenScope, usage) = IsBinding(s.Children[0], scope);   // if x is Circle c then ...
        } else {
          condition = BoolOf(ExprOf(s.Children[0], scope), s);
        }
        sb.Append($"{pad}if ({condition}) {{\n");
        var before = assign.Clone();
        if (usage != null) {
          EmitBlock(WithUsage(s.Children[1], usage), sb, thenScope, indent + 1);   // a counted binding (spec 12.7)
        } else {
          EmitStatementAsBlock(s.Children[1], sb, thenScope, indent + 1);
        }
        assign = AssignState.Merge(new[] { assign, before });
        sb.Append(pad).Append("}\n");
        return;
      }

      case "While":
        EmitWhile(s, sb, scope, indent, false);
        return;

      case "DoWhile":
        EmitWhile(s, sb, scope, indent, true);
        return;

      case "For":
        EmitFor(s, sb, scope, indent);
        return;

      case "Switch":
        EmitSwitch(s, sb, scope, indent);
        return;

      case "TypeSwitchStmt":
        EmitTypeSwitch(s, sb, scope, indent);   // switch value is ? { } (spec 11.3.7)
        return;

      case "Enforce":
        EmitEnforce(s, sb, scope, indent);
        return;

      case "Break":
        if (s.Text != null) {
          EmitJumpToLabel(s.Text, sb, indent, s);
        } else {
          if (loopDepth == 0) {
            throw Error("'break' outside a loop", s);
          }
          EmitUnwindTo(FindLoopFrame(s, "break"), sb, indent, s);
          sb.Append(pad).Append("break;\n");
        }
        assign.Unreachable = true;
        return;

      case "Continue":
        if (loopDepth == 0) {
          throw Error("'continue' outside a loop", s);
        }
        EmitUnwindTo(FindLoopFrame(s, "continue"), sb, indent, s);
        sb.Append(pad).Append("continue;\n");
        assign.Unreachable = true;
        return;

      case "Label":
        sb.Append($"{pad}{frames.Peek().CLabel(s.Text!)}: ;\n");
        assign.Unreachable = false; // reachable from jumps
        return;

      case "Jump":
        EmitJump(s, sb, indent);
        assign.Unreachable = true;
        return;

      case "Return":
        EmitReturn(s, sb, scope, indent);
        assign.Unreachable = true;
        return;

      case "Catch":
      case "AtEnd":
        throw Error($"'{s.Kind}' must be written directly inside a block", s);

      case "Throw":
        if (EmitThrow(s, sb, scope, pad)) {
          assign.Unreachable = true;
        }
        return;

      case "Fun":
      case "Alias":
      case "Enum":
        throw Error($"'{s.Kind}' is only supported at the top level for now", s);

      default:
        if (NodeFeatures.TryGetValue(s.Kind, out var feature)) {
          throw NotSupported(feature, s);
        }
        throw Error($"'{s.Kind}' is not supported yet", s);
    }
  }

  void EmitDecl(Node s, StringBuilder sb, Scope scope, string pad) {
    var mods = s.Children.FirstOrDefault(c => c.Kind == "Mods");
    bool isConst = mods?.Text?.Split(' ').Contains("const") == true;
    if (s.Children.Any(c => c.Kind == "Size")) {
      throw NotSupported("Sized declarations (arr<T>[n] name)", s);
    }
    CheckWaitGivesValue(s, scope);   // var x = wait t on a plain Task (spec 20.9)
    string type = ResolveDeclType(s, scope);
    CheckTrackedCollection(type, s);   // vec<T> of a tracked struct (spec 12.1)
    if (!LibraryCode) {
      CheckTupleItems(type, s);
      CheckStructItems(type, s);
    }
    if (scope.Vars.ContainsKey(s.Text!)) {
      throw Redeclared(s.Text!, s);
    }
    if (!s.Children.Any(c => c.Kind == "EnforceUse")) {
      CheckNotShadowing(s.Text!, scope, s);   // the temporary usage of enforce w { } has the name of w (spec 12.7)
    }
    var init = s.Children.FirstOrDefault(c => c.Kind is "Init" or "WeakInit");
    if (IsOwnedHandle(type)) {
      EmitHandleDecl(s, type, init, sb, scope, pad, isConst);   // spec 22
      return;
    }
    if (setOwnedTypes > 0 && !LibraryCode && SetOwns(type) && !isConst) {
      EmitSetOwnedDecl(s, type, init, sb, scope, pad);   // spec 11.3.6.1
      return;
    }
    if (s.Children.Any(c => c.Kind == "ReadWrite") && !IsCountedDecl(s) && !s.Children.Any(c => c.Kind is "Weak" or "WeakInit")
        && LendsAsAddress(ResolveDeclType(s, scope))) {
      EmitLendDecl(s, ResolveDeclType(s, scope), s.Children.FirstOrDefault(c => c.Kind == "Init"), sb, scope, pad);   // &i32 s = f() (spec 13.1.1)
      return;
    }
    if (IsCountedDecl(s)) {
      EmitCountedDecl(s, type, init, sb, scope, pad);
      return;
    }
    if (IsCountedType(type)) {
      throw Error($"the value is a counted {CountedBase(type)}: declare the variable as @{CountedBase(type)} {s.Text} (spec 12.7)", s);
    }
    if (init?.Kind == "WeakInit") {
      EmitWeakDecl(s, IsWeakType(type) ? type[1..] : type, init, sb, scope, pad);   // _Dog w = _first, var w = k.recent() (spec 12.7, 13.1)
      return;
    }
    string code;
    Expr? initValue = null;
    bool weak = false;
    if (init == null) {
      if (isConst) {
        throw Error("a const needs a value", s);
      }
      code = ZeroValue(type);
    } else {
      if (!weak && IsClass(type)) {
        CheckNotBorrowOfCounted(init.Children[0], scope, s.Text!, s);   // Dog view = first, &Dog view = first
      }
      var savedLocking = lockingPointerInit;
      lockingPointerInit = IsPointer(type) ? init.Children[0] : null;   // pointer p = pointer.to(v) counts on v (spec 12.1)
      Expr value;
      try {
        value = ExprOf(init.Children[0], scope, type);
      } finally {
        lockingPointerInit = savedLocking;
      }
      initValue = value;
      code = tupleArrDecls.Contains(s) ? TupleOwnedCode(init.Children[0], value, type, init) : Convert(value, type, init);
      if (structObjDecls.Contains(s) || maybeStructObjDecls.Contains(s) && StructHoldsObjects(type)) {
        code = StructOwnedCode(value, type, init);   // its own strings and objects (spec 11.1.5.3)
      }
    }
    if (init != null && IsPointer(type) && s.Children.First(c => TypeNodeKinds.Contains(c.Kind)) is { Kind: "Pointer" or "WritablePointer" } boundedType && boundedType.Children.Count > 1) {
      code = PointerBound(code, type, boundedType.Children[1].Children[0], scope);   // *i32{count} p = ... (spec 12.1)
    }
    if (StructHoldsObjects(type) && !structObjDecls.Contains(s) && !maybeStructObjDecls.Contains(s) && !LibraryCode) {
      throw NotSupported($"this declaration of a struct that holds strings or objects (write its type: {type} {s.Text} = ...)", s);
    }
    if (IsFunType(type)) {
      code = FnDeclCode(s, initValue, code);   // the variable holds a usage of the function value (spec 13.3.5)
    }
    if (type == "string?") {
      if (!IsOwnedOptStringDecl(s) && !LibraryCode) {
        throw NotSupported("a string? declared with var: write string? " + s.Text + " (spec 7.1)", s);
      }
      if (initValue != null) {
        code = OptStrOwned(initValue.Value, init!);   // the variable owns its string
      }
    }
    // an owner must receive an object nobody else owns (the same decision was made when the scope was prepared)
    bool owns = declOwner.TryGetValue(s, out bool guessed) && guessed;
    if (owns && IsClass(type) && initValue is Expr given && !(given.Fresh || given.Type == "null")) {
      throw Error($"'{s.Text}' would own an object that something else owns: write ->x to move it, or start from a new object", s);
    }
    VarInfo variable;
    string ownsString = type == "string" && initValue is Expr stringValue ? FreshCode(stringValue, code) : "false";
    if (type == "string" && ownsString == "false" && code.Contains(MapBorrowMark)) {
      // a string read in place from a map moves with its leaf (spec 6.8.4.1): the variable keeps a copy
      code = $"df_str_dup({code})";
      ownsString = "true";
    }
    if (type == "string" && init != null) {
      (code, ownsString) = StrKept(null, init.Kind == "Init" ? init.Children[0] : init, code, ownsString, scope);
    }
    if (frames.Peek().Hoisted.TryGetValue(s.Text!, out var hoisted)) {
      // already created at the start of the scope (the scope has atEnd blocks)
      variable = hoisted;
      if (hoisted.HeapName != null && (init == null || init.Children[0] is { Kind: "Call" } created && created.Children[0] is { Kind: "Name" } createdName
          && createdName.Text == type && scope.Find(type) == null)) {
        sb.Append(BigStructFill(hoisted.CName, structs[type], init?.Children[0], scope, pad));   // spec 11.1.5.5
      } else {
        sb.Append($"{pad}{hoisted.CName} = {code};\n");
      }
      if (hoisted.OwnFlag != null) {
        sb.Append($"{pad}{hoisted.OwnFlag} = {ownsString};\n");
      }
      if (hoisted.ArrFlag != null) {
        // a new array, a moved one or null: its own; arr<T> c = b only borrows
        sb.Append($"{pad}{hoisted.ArrFlag} = {(init != null && init.Children[0].Kind == "Name" ? "false" : "true")};\n");
      }
    } else {
      variable = StringVar(new VarInfo(type, "v_" + s.Text, isConst));
      if (isConst && init != null && IntLiteralValue(init.Children[0]) is BigInteger constValue) {
        variable.ConstValue = constValue;
      }
      sb.Append($"{pad}{(isConst && variable.OwnFlag == null ? "const " : "")}{CType(type)} {variable.CName} = {code};\n");
      if (variable.OwnFlag != null) {
        sb.Append($"{pad}bool {variable.OwnFlag} = {ownsString};\n{pad}(void){variable.OwnFlag};\n");
      }
    }
    variable.IsWeak = weak;
    variable.FnBorrows = IsFunType(type) && init != null && FnMayBorrow(init.Children[0], scope);
    variable.FnBorrowed = variable.FnBorrows ? FnBorrowedOf(init!.Children[0], scope) : null;
    variable.FnWrites = IsFunType(type) && init != null && FnMayWrite(init.Children[0], scope);
    if (init != null && !weak && IsArr(type) && ConstantArrayLength(init.Children[0]) is long length && !AssignedAgain(s.Text!)) {
      variable.KnownLength = length;
    }
    if (ownedArrayDecls.Contains(s)) {
      variable.OwnsArray = true;
    }
    if (tupleArrDecls.Contains(s) && (init?.Children[0].Kind != "Wait" || TupleHoldsArrays(type) || IsOwningNullableTuple(type))) {
      variable.OwnsTuple = true;   // spec 6.8.1
    }
    if (structObjDecls.Contains(s) || maybeStructObjDecls.Contains(s) && StructHoldsObjects(type)) {
      variable.OwnsStruct = true;   // spec 11.1.5.3
    }
    if (IsArr(type) && init != null && !GivesOwnArray(init.Children[0])) {
      variable.BorrowsArray = true;   // arr<T> b = a borrows (spec 6.8.1)
    }
    scope.Vars[s.Text!] = variable;
    variable.IsLocal = currentFun != null && !fn!.IsMain;
    NotePointerDecl(s, variable, init?.Children[0], scope, s.Text!);   // spec 12.1
    CheckBorrowLock(s, type, init?.Children[0], variable, scope);   // spec 12
    CheckCaptureLock(s, init?.Children[0]);   // fun() f = (; &a) { ... }: a is the lambda's until the last use of f (spec 13.3.4)
    SetBorrowAccess(s, type, init?.Children[0], variable, scope);   // read-only or read/write borrow (spec 13.1.1)
    if (IsArr(type) && init?.Children[0].Kind == "Embed") {
      variable.ReadOnlyRef = true;   // arr<byte> b = embed "f": the array lives in the binary and is read-only (spec 16.3)
    }
    if (init == null) {
      assign.Unassigned.Add(variable);
    } else {
      assign.Unassigned.Remove(variable);
    }
  }

  void EmitIf(Node s, StringBuilder sb, Scope scope, int indent, bool isElseIf) {
    string pad = Pad(indent);
    var thenScope = scope;
    string condition;
    Node? usage = null;
    if (s.Children[0].Kind == "Is" && s.Children[0].Text != null) {
      (condition, thenScope, usage) = IsBinding(s.Children[0], scope);   // if v is Circle c { }
    } else if (SetIsAndBinding(s.Children[0], scope) is var (andCondition, andScope)) {
      (condition, thenScope) = (andCondition, andScope);   // if k is i32 x && x > 3 { } (spec 11.3.6.1)
    } else {
      condition = BoolOf(ExprOf(s.Children[0], scope), s);
    }
    string head = $"if ({condition}) {{\n";
    sb.Append(isElseIf ? head : pad + head);
    var before = assign.Clone();
    EmitBlock(WithUsage(s.Children[1], usage), sb, thenScope, indent + 1);
    var afterThen = assign;
    assign = before.Clone();
    sb.Append(pad).Append('}');
    if (s.Children.Count > 2) {
      var els = s.Children[2].Children[0];
      if (els.Kind == "If") {
        sb.Append(" else ");
        EmitIf(els, sb, scope, indent, true);
        assign = AssignState.Merge(new[] { afterThen, assign });
        return;
      }
      sb.Append(" else {\n");
      EmitBlock(els, sb, scope, indent + 1);
      sb.Append(pad).Append('}');
    }
    assign = AssignState.Merge(new[] { afterThen, assign });
    sb.Append('\n');
  }

  // while cond { } | { } while cond
  void EmitWhile(Node s, StringBuilder sb, Scope scope, int indent, bool doWhile) {
    string pad = Pad(indent);
    var block = doWhile ? s.Children[0] : s.Children[1];
    var condNode = doWhile ? s.Children[1] : s.Children[0];
    var body = PrepareFrame(LoopStatements(block.Children), scope, FrameKind.LoopBody);
    bool cleanup = body.AtEnds.Count > 0;
    int inner = indent;
    if (cleanup) {
      sb.Append($"{pad}{{\n");
      inner = indent + 1;
      EmitHoists(body, sb, Pad(inner));
    }
    string innerPad = Pad(inner);
    string Condition() {
      handlerOverride = cleanup ? body.LoopExcLabel : null;
      string code = BoolOf(ExprOf(condNode, scope), s);
      handlerOverride = null;
      return code;
    }
    var before = assign.Clone();
    sb.Append(doWhile ? $"{innerPad}do {{\n" : $"{innerPad}while ({Condition()}) {{\n");
    if (cleanup) {
      sb.Append($"{innerPad}  {body.RanFlag} = true;\n");
    }
    loopDepth++;
    EmitFrameBody(body, sb, inner + 1);
    loopDepth--;
    sb.Append(doWhile ? $"{innerPad}}} while ({Condition()});\n" : $"{innerPad}}}\n");
    // assignments inside the loop body don't count after the loop
    assign = before;
    if (cleanup) {
      EmitLoopTail(body, sb, inner);
      sb.Append($"{pad}}}\n");
    }
  }

  // for T i = start..end [step ...] { }: counts down when start > end
  string RangeType(Node range, Scope scope, Node at) {
    static bool IsLiteral(Node end) => end.Kind == "Int" || end.Kind is "Unary" or "Paren" && end.Children.Count == 1 && IsLiteral(end.Children[0]);
    var typed = range.Children.Take(2).Where(end => !IsLiteral(end)).Select(end => ExprOf(end, scope).Type).ToList();
    string type = typed.Count == 0 ? NativeInt : typed.Count == 1 ? typed[0] : Unify(typed[0], typed[1], "..", at);
    if (!IsInt(type)) {
      throw Error($"a 'for' range variable must be an integer, and this range is {type}", at);
    }
    return type;
  }

  void EmitFor(Node s, StringBuilder sb, Scope scope, int indent) {
    string pad = Pad(indent);
    var varNode = s.Children[0];
    var source = s.Children[1];
    var step = s.Children.FirstOrDefault(c => c.Kind == "Step");
    var block = s.Children.Last();

    if (source.Kind == "In" && source.Children[0].Kind != "Range") {
      EmitForEach(s, sb, scope, indent);
      return;
    }
    if (varNode.Kind == "WritableVar") {
      throw Error($"for &{varNode.Text}: a counting loop has no items to borrow; & is for the items of a collection (spec 6.4)", s);
    }
    var range = source.Children[0];
    if (range.Kind != "Range") {
      throw Error("'for x = ...' needs a range such as 0..10 (two dots)", s);
    }
    if (range.Children[0].Kind == "Open" || range.Children[1].Kind == "Open") {
      throw Error("a 'for' range needs a start and an end", s);
    }
    // for var i = a..b and for i = a..b: the type of the ends; a literal end takes the type of the other end, two literals the native int (spec 10)
    string type = varNode.Children.Count == 0 || varNode.Children[0] is { Kind: "Type", Text: "var" }
      ? RangeType(range, scope, s)
      : ResolveType(varNode.Children[0]);
    if (!IsInt(type)) {
      throw Error("a 'for' range variable must be an integer", s);
    }
    CheckNotShadowing(varNode.Text!, scope, s);
    string startCode = ForConvert(ExprOf(range.Children[0], scope, type), type, range);   // always to the type of the variable (spec 10)
    string endCode = ForConvert(ExprOf(range.Children[1], scope, type), type, range);

    var innerScope = new Scope(scope);
    string cname = "v_" + varNode.Text;
    innerScope.Vars[varNode.Text!] = new VarInfo(type, cname, false);
    var body = PrepareFrame(LoopStatements(block.Children), innerScope, FrameKind.LoopBody);
    bool cleanup = body.AtEnds.Count > 0;

    tempCounter++;
    string endVar = $"df_end{tempCounter}";
    string downVar = $"df_down{tempCounter}";
    string goVar = $"df_go{tempCounter}";
    bool inclusive = range.Text == "..=";
    string init = $"{cname} = {startCode}, {endVar} = {endCode}, {downVar} = ({cname} > {endVar})";
    string condition;
    string update;
    if (step == null) {
      // inclusive: stop after the end value; exclusive: stop on reaching it
      init += $", {goVar} = {(inclusive ? "1" : $"({cname} != {endVar})")}";
      condition = goVar;
      update = inclusive
        ? $"{goVar} = ({cname} != {endVar}), {goVar} ? ({downVar} ? {cname}-- : {cname}++) : 0"
        : $"{downVar} ? {cname}-- : {cname}++, {goVar} = ({cname} != {endVar})";
    } else {
      string cmpDown = inclusive ? ">=" : ">";
      string cmpUp = inclusive ? "<=" : "<";
      condition = $"({downVar} ? {cname} {cmpDown} {endVar} : {cname} {cmpUp} {endVar})";
      handlerOverride = cleanup ? body.LoopExcLabel : null;
      update = StepCode(step.Children[0], innerScope);
      handlerOverride = null;
    }
    string variables = step == null ? $"{cname}, {endVar}, {downVar}, {goVar}" : $"{cname}, {endVar}, {downVar}";

    int inner = indent;
    if (cleanup) {
      // the loop variable lives outside the loop: the atEnd blocks run after it
      sb.Append($"{pad}{{\n");
      inner = indent + 1;
      EmitHoists(body, sb, Pad(inner));
      sb.Append($"{Pad(inner)}{CType(type)} {variables};\n");
      sb.Append($"{Pad(inner)}for ({init}; {condition}; {update}) {{\n");
      sb.Append($"{Pad(inner)}  {body.RanFlag} = true;\n");
    } else {
      sb.Append($"{pad}for ({CType(type)} {init}; {condition}; {update}) {{\n");
    }
    var before = assign.Clone();
    loopDepth++;
    EmitFrameBody(body, sb, inner + 1);
    loopDepth--;
    assign = before;
    sb.Append(Pad(inner)).Append("}\n");
    if (cleanup) {
      EmitLoopTail(body, sb, inner);
      sb.Append($"{pad}}}\n");
    }
  }

  string StepCode(Node step, Scope scope) {
    if (step.Kind == "Assign") {
      return AssignCode(step, scope);
    }
    if (step.Kind == "ExprStmt") {
      return ExprOf(step.Children[0], scope).Code;
    }
    throw Error("unsupported 'step' expression", step);
  }

  void EmitReturn(Node s, StringBuilder sb, Scope scope, int indent) {
    string pad = Pad(indent);
    string? value = HandleReturnValue(s, scope) ?? SetOwnedReturnValue(s, scope) ?? ReturnValueCode(s, scope, sb, pad);
    if (value != null && !fn!.IsMain && currentRet != null && currentRet != "void" && UsesTemporaries(value)) {
      // the temporaries of the value end before the function returns (they would stay on the stack of temporaries otherwise)
      string kept = NewTemp();
      sb.Append($"{pad}{CType(currentRet)} {kept} = {value};\n{pad}df_tmp_drop(df_tm);\n");
      value = kept;
    }
    if (!ReturnPassesAtEnd()) {
      if (fn!.IsMain) {
        sb.Append($"{pad}return {value ?? "0"};\n");
      } else if (fn.PairOf != null) {
        sb.Append($"{pad}return {PairValue(fn.PairOf, value ?? "0")};\n");
      } else {
        sb.Append(value == null ? $"{pad}return;\n" : $"{pad}return {value};\n");
      }
      return;
    }
    // the value is computed first, then the atEnd blocks run
    if (ReturnIgnored()) {
      if (value != null) {
        sb.Append($"{pad}(void)({value});\n");
      }
    } else if (value != null || fn!.IsMain) {
      fn!.UsesRetVar = true;
      sb.Append($"{pad}{fn.RetVar} = {value ?? "0"};\n");
    }
    EmitReturnUnwind(sb, indent);
  }

  static bool UsesTemporaries(string code) => code.Contains("df_tmp(") || code.Contains("df_tmpo(") || code.Contains("df_tmpf(") || code.Contains("df_fn_tmp(") || code.Contains("df_opt_str_tmp(");

  // a result that is a new value (a new object, string or array, or a local that owns one) goes to the caller, who owns it: the function says so
  // with fun ->T (spec 13.1.1). A plain result lends (built later); until then only the new values are checked
  void CheckGivenResults(Node s, Scope scope) {
    if (LibraryCode || currentFun == null || currentFun.IsCtor || currentFun.IsInit || IsCountedType(currentRet!) || s.Text == "hook-result"
        || currentFun.Name.Split('.')[^1].StartsWith("get_")) {   // an R accessor gives what it computes (spec 13.1.1)
      return;
    }
    var types = IsMulti(currentRet!) ? TupleElems(currentRet!).Select(elem => elem.Type).ToList() : new List<string> { currentRet! };
    if (types.Count != s.Children.Count) {
      return;   // a forwarded call or a wrong count: reported by the return itself
    }
    for (int index = 0; index < types.Count; index++) {
      string type = types[index];
      if (currentFun.Gives.Contains(index) || !(IsClass(type) || IsArr(type) || type == "string")) {
        continue;
      }
      if (!IsNewResult(s.Children[index], type, scope)) {
        CheckLentResult(s.Children[index], type, scope);   // a plain result lends (spec 13.1.1)
        if (currentFun.Writes.Contains(index)) {
          CheckWritableLend(s.Children[index], type, scope);
        }
        continue;
      }
      if (currentFun.Writes.Contains(index)) {
        throw Error($"this result is a new {DisplayName(type)}: a & result lends something that exists; a new value is given with ->{DisplayName(type)} (spec 13.1.1)", s.Children[index]);
      }
      string shown = types.Count == 1 ? $"fun ->{DisplayName(type)} {(currentFun.Node.Text ?? currentFun.Name).Split("__")[0]}(...)" : $"->{DisplayName(type)} for this result";
      throw Error($"this result is a new {DisplayName(type)} that the caller owns: write {shown} (spec 13.1.1)", s.Children[index]);
    }
  }

  // the value is a new one: built here, or held by a local (or a ->T parameter) that owns it
  bool IsNewResult(Node value, string type, Scope scope) => value.Kind switch {
    "Paren" => IsNewResult(value.Children[0], type, scope),
    "Gift" or "Copy" => true,
    "List" => IsArr(type),
    "Interp" => type == "string",
    "Binary" => type == "string" && value.Text == "+",
    "Call" => value.Children[0] is { Kind: "Name" } callee && classes.ContainsKey(callee.Text!)
      || CalleesOf(value, true) is { Count: > 0 } callees && callees.All(f => f.Gives.Contains(0)) || IsArr(type) && IsNewArray(value)   // a ->T result of a compiled library too
      || (type == "string" || IsArr(type)) && CalleesOf(value).Count == 0,   // s.trim(), the members of the runtime: a new string or array
    "Name" => scope.Find(value.Text!) is VarInfo held && !held.IsCounted && !held.IsWeak
      && (IsClass(type) && held.Own || IsArr(type) && held.OwnsArray || type == "string" && held.OwnFlag != null && !held.ReadOnlyString && !held.RefSlot),
    _ => false
  };

  // checks the returned value against the function; null when there is none
  string? ReturnValueCode(Node s, Scope scope, StringBuilder sb, string pad) {
    if (fn!.IsMain) {
      if (s.Children.Count > 1) {
        throw Error("the program exit code is a single integer", s);
      }
      if (s.Children.Count == 0) {
        return null;
      }
      var e = ExprOf(s.Children[0], scope, "i32");
      if (!IsInt(e.Type)) {
        throw Error("the program exit code must be an integer", s);
      }
      return $"(int)({e.Code})";
    }
    if (currentRet == "void") {
      if (s.Children.Count > 0) {
        throw Error("this function returns nothing", s);
      }
      return null;
    }
    if (s.Children.Count == 0) {
      throw Error($"this function must return {Article(currentRet!)} {currentRet}", s);
    }
    CheckGivenResults(s, scope);
    if (IsMulti(currentRet!)) {
      return MultiReturnCode(s, scope, sb, pad);
    }
    if (s.Children.Count > 1) {
      throw Error("this function returns one value", s);
    }
    CheckPointerResult(s.Children[0], currentRet!, scope, s);   // spec 12.1
    if (IsCountedType(currentRet!)) {
      return CountedReturnCode(s.Children[0], scope, s);
    }
    if (IsWeakType(currentRet!)) {
      // fun %Dog recent() { lastSeen }: one more weak reference for the caller; fun &%Dog: a read/write one (spec 13.1, 12.7)
      return WeakValue(s.Children[0], scope, currentRet![1..], s, currentFun?.RetWritable == true);
    }
    if (IsValueLend(currentRet!)) {
      return LendReturnCode(s.Children[0], scope);   // fun &i32 scoreRef() { score }: the address of score (spec 13.1.1)
    }
    var returned = ExprOf(s.Children[0], scope, currentRet);
    if (s.Children[0].Kind == "Name" && scope.Find(s.Children[0].Text!) is { OwnsArray: true } owned) {
      // return a: the array moves to the caller, the local is emptied so its end frees nothing (spec 6.8.1); a local that may borrow
      // (a = b) moves its own array, or gives the caller a copy of the borrowed one
      string moved = NewTemp();
      returned = returned with { Code = owned.ArrFlag is string flag && !LibraryCode
        ? $"({{ {CType(owned.Type)} {moved}; if ({flag}) {{ {moved} = {owned.CName}; {owned.CName}.p = NULL; {owned.CName}.len = 0; }} else {{ {moved} = {ArrCloneHelper(owned.Type, s)}({owned.CName}); }} {moved}; }})"
        : $"({{ {CType(owned.Type)} {moved} = {owned.CName}; {owned.CName}.p = NULL; {owned.CName}.len = 0; {moved}; }})" };
    }
    if ((TupleHoldsArrays(currentRet!) || IsOwningNullableTuple(currentRet!)) && !LibraryCode) {
      returned = new Expr(TupleOwnedCode(s.Children[0], returned, currentRet!, s), currentRet!);   // the caller gets its own arrays (spec 6.8.1)
    }
    if (StructHoldsObjects(currentRet!) && !LibraryCode) {
      returned = new Expr(StructOwnedCode(returned, currentRet!, s), currentRet!, true);   // the caller gets its own strings and objects (spec 11.1.5.3)
    }
    if (returned.Type == "void" && s.Text == "implicit") {
      throw Error($"this function must return {Article(currentRet!)} {currentRet}: its single expression gives nothing", s);
    }
    returned = CheckReturnOwnership(returned, s.Children[0], scope, s);
    if (currentRet == "string") {
      returned = StrReturned(returned, s.Children[0], scope);
    }
    if (currentRet == "string?") {
      return OptStrReturned(returned, s.Children[0], scope, s);   // the caller owns it (spec 7.1)
    }
    if (IsFunType(currentRet!)) {
      return FnReturned(returned, s.Children[0], scope, s);   // the caller gets a usage (spec 13.3)
    }
    return Convert(returned, currentRet!, s);
  }

  // Something that can be written: a variable or a tuple field
  readonly record struct LValueInfo(string Code, string Type, bool IsConst, VarInfo? Variable = null, bool IsField = false, bool IsWeakField = false, bool IsStatic = false);

  LValueInfo LValue(Node target, Scope scope) {
    if (target.Kind == "RawField") {
      return RawFieldLValue(target);
    }
    if (target.Kind == "Name") {
      var variable = scope.Find(target.Text!);
      CheckMutexUse(variable?.CName ?? "", target.Text!, target, true);   // a mutex is changed only inside its enforce (spec 20.13)
      if (variable == null && StructBareField(target, scope) is Node viaThis) {
        return LValue(viaThis, scope);   // x = 1 inside a method of a struct: this.x (spec 11.1.5.2)
      }
      if (variable == null && currentClass != null && FindField(currentClass, target.Text!, target) is FieldInfo ownField) {
        var bare = BareField(target.Text!, scope, target, true)!.Value;
        if (ownField.IsCounted && !countedFieldWrite && IsCountedValueType(ownField.Type)) {
          return CountedValueFieldPlace(bare.Code, ownField, target);   // hits += 1 inside the class (spec 12.7)
        }
        if ((ownField.IsCounted || ownField.IsWeak) && !countedFieldWrite) {
          throw NotSupported($"This use of the counted field '{ownField.Name}' (->, &, swap, out arguments)", target);
        }
        CheckTraitFieldWrite(ownField, target);
        if (ownField.HasAccessors) {
          throw NotSupported($"this kind of write to the property '{ownField.Name}' (it would skip its W:)", target);
        }
        if (ownField.IsParentRef) {
          // the reference to the parent: set once, by the constructor
          return initializing ? new LValueInfo(bare.Code, bare.Type, false) : throw Error($"'{target.Text}' is the reference to the parent: only the constructor sets it", target);
        }
        if (ownField.IsStatic) {
          NoteStaticUse(ownField, target);   // spec 20.12
        }
        return new LValueInfo(bare.Code, bare.Type, ownField.IsConst && !initializing, null, true, ownField.IsWeak, ownField.IsStatic);   // a static too: written as a field, its old value ends
      }
      if (variable == null && globalConsts.TryGetValue(target.Text!, out var global) && IsFileVarHere(target.Text!, target)) {
        NoteTopVarUse(target.Text!, target);   // spec 20.12
        return libraryVars.Contains(target.Text!) || fileVars.ContainsKey(target.Text!) ? new LValueInfo(global.CName, global.Type, false, null, true)   // a library variable: written as a field, its old value ends (spec 16)
          : new LValueInfo(global.CName, global.Type, !initializing);
      }
      if (variable == null && globals.TryGetValue(target.Text!, out var globalObject)) {
        return GlobalLValue(globalObject, target);   // spec 18.3
      }
      if (variable == null && importedGlobals.ContainsKey(target.Text!)) {
        throw Error($"'{target.Text}' is a global of a library: it is never replaced (spec 18.1)", target);
      }
      if (variable == null && NativeVariablePlace(target) is LValueInfo nativePlace) {
        return nativePlace;   // &i32 x -> native i32 x (spec 22)
      }
      if (variable == null) {
        throw Error($"unknown variable '{target.Text}'", target);
      }
      if (IsCountedValueVar(variable)) {
        return CountedValuePlace(variable, target);   // &@i32 n: the cell, written in place (spec 12.7)
      }
      if (variable.IsCounted) {
        // the C variable is the counting block: only =, is done. and the reads are built (spec 12.7)
        throw NotSupported($"This use of the counted variable '{target.Text}' (->, &, ++, swap, out arguments)", target);
      }
      if (variable.IsWeak && !countedFieldWrite) {
        throw Error($"'{target.Text}' is a weak reference: use it through enforce {target.Text} {{ }} else {{ }} (spec 12.7)", target);
      }
      if (variable is { IsParam: true, Own: false, IsWeak: false } && !variable.CName.StartsWith("(*") && !LibraryCode
          && !IsClass(variable.Type) && !IsArr(variable.Type) && variable.Type is not ("string" or "string?") && !IsStruct(variable.Type)) {
        // a plain parameter of a value lends it read-only, also numbers, bool, char, enums, bitfields (spec 13.1)
        throw Error($"'{target.Text}' is a plain parameter: it is read-only (spec 13.1); copy it into a local ({DisplayName(variable.Type)} v = {target.Text}) or take &{DisplayName(variable.Type)} {target.Text}", target);
      }
      return new LValueInfo(variable.CName, variable.Type, variable.IsConst, variable);
    }
    if (target.Kind == "Call" && ExprOf(target, scope) is { } lentPlace && lentPlace.Code.StartsWith("(*")
        && CalleesOf(target) is { Count: > 0 } lendingCallees && lendingCallees.All(f => IsValueLend(f.Ret))) {
      return new LValueInfo(lentPlace.Code, lentPlace.Type, false, null, lentPlace.Type == "string");   // board.scoreRef() += 1 (spec 13.1.1)
    }
    if (target.Kind == "CellItem" && (CountedItemRef(target.Children[0], scope) ?? TuplePartRef(target.Children[0], scope, true)) is CountedRefInfo cellItem) {
      return CountedValueItemPlace(cellItem, target.Children[0]);   // the shared cell of a list<&@i32> item (spec 12.7)
    }
    if (target.Kind == "Paren") {
      return LValue(target.Children[0], scope);   // (x).f = v
    }
    if (target.Kind == "Index" && PointerItemLValue(target, scope) is LValueInfo pointerItem) {
      return pointerItem;   // p[i] = v, p[] = v (spec 12.1)
    }
    if (target.Kind == "Transmute" && StructTransmuteLValue(target, scope) is LValueInfo view) {
      return view;   // ([Whole]pair).value = 5: written through the view (spec 11.1.5.7)
    }
    if (target.Kind == "Member") {
      if (ClassLValue(target, scope) is LValueInfo classTarget) {
        return classTarget;
      }
      if (target.Children[0].Kind == "Index" && PointerItemLValue(target.Children[0], scope) is LValueInfo pointed) {
        return StructLValue(pointed, target, scope);   // p[].x = v (spec 12.1)
      }
      if (target.Children[0].Kind == "Index" && StructItemLValue(target.Children[0], scope, true) is LValueInfo item) {
        if (IsTuple(item.Type)) {
          // v[0].1 = 5: a part of a tuple item, written in place; the collection owns it as a class owns a field (spec 3.2)
          int part = TupleFieldIndex(item.Type, target.Text!, target);
          return new LValueInfo($"{item.Code}.e{part}", TupleElems(item.Type)[part].Type, false, null, true);
        }
        return StructLValue(item, target, scope);   // ps[2].b = 4 (spec 11.1.5)
      }
      var owner = LValue(target.Children[0], scope);
      if (IsStruct(owner.Type)) {
        return StructLValue(owner, target, scope);   // s.x = v (spec 11.1.5)
      }
      if (!IsTuple(owner.Type)) {
        throw Error("only variables and tuple fields can be assigned for now", target);
      }
      int index = TupleFieldIndex(owner.Type, target.Text!, target);
      string partType = TupleElems(owner.Type)[index].Type;
      // x.0 = Pet(...) with for &(Pet, i32) x in c: the part of the item is owned by the collection, as a field (the old struct ends, F12)
      bool itemPart = StructHoldsObjects(partType) && owner.Variable is { OwnsStruct: true, IsWritable: true };
      return new LValueInfo($"{owner.Code}.e{index}", partType, owner.IsConst, null, itemPart);
    }
    throw Error("only variables and tuple fields can be assigned for now", target);
  }

  string AssignCode(Node s, Scope scope) {
    string code = AssignCodeOf(s, scope);
    return WriteLockCheck(s.Children[0], scope) is string check ? $"({{ {check}{code}; }})" : code;
  }

  string AssignCodeOf(Node s, Scope scope) {
    var targetNode = s.Children[0];
    CheckUnrestrictedWrite(targetNode, scope);   // spec 1.6.2
    if (targetNode.Kind == "Member" && structs.Count > 0 && BufferAssign(s, scope) is string buffer) {
      return buffer;   // s.m = [ ... ] (spec 11.1.5.4)
    }
    if (targetNode.Kind == "Index" && !LibraryCode && CountedItemRef(targetNode, scope) is { Writable: true } cellItem && IsCountedValueRef(cellItem)) {
      // team[0] += 1 on a list<&@i32>: writes the shared cell of the item, with its lock (spec 12.7)
      targetNode = Synthetic("CellItem", targetNode).Add(targetNode);
      s = Synthetic("Assign", s, s.Text).Add(targetNode).Add(s.Children[1]);
    } else if (targetNode.Kind == "Index" && !TupleIndexTarget(targetNode, scope) && !IsPointerNode(targetNode.Children[0], scope)) {
      return IndexAssign(s, scope);
    } else if (targetNode.Kind == "Member" && !LibraryCode && TuplePartRef(targetNode, scope, true) is { Writable: true } cellPart && IsCountedValueRef(cellPart)) {
      // t.0 += 1 on a (&@i32, string) tuple: writes the shared cell of the part, with its lock (spec 3.2, 12.7)
      targetNode = Synthetic("CellItem", targetNode).Add(targetNode);
      s = Synthetic("Assign", s, s.Text).Add(targetNode).Add(s.Children[1]);
    }
    if (PropertyTarget(targetNode, scope) is var (propertyObj, property)) {
      return PropertyAssign(s, targetNode, propertyObj, property, scope);   // through the setter (spec 11.1.4)
    }
    if (targetNode.Kind == "Member" && !LibraryCode && TuplePartAssign(s, scope) is string partAssign) {
      return partAssign;   // t.0 = @other on a (@Dog, i32) tuple (spec 3.2, 12.7)
    }
    if (targetNode.Kind == "Name" && scope.Find(targetNode.Text!) is VarInfo { IsCounted: true } counted) {
      if (!IsCountedValueVar(counted)) {
        return CountedAssign(s, counted, scope);   // spec 12.7
      }
      if (CountedValueAssign(s, counted, scope) is string valueAssign) {
        return valueAssign;   // a read-only @T value: a new cell with a copy
      }
      // a &@T value: written in place below, through the place of its cell
    }
    if (CountedRef(targetNode, scope) is { Field: not null } countedField) {
      if (!IsCountedValueRef(countedField)) {
        return CountedFieldAssign(s, scope);   // k.friend = value (spec 12.7)
      }
      if (initializing || !IsWritableRef(countedField)) {
        return CountedValueFieldRebind(s, countedField, scope);   // a start value, or = on a read-only @T field: a cell of its own
      }
      // a &@T value field: written in place below, through its cell
    }
    if (WeakRef(targetNode, scope) != null) {
      return WeakAssign(s, scope);   // w = _first, k.watcher = w (spec 12.7)
    }
    var target = LValue(targetNode, scope);
    if (target.IsConst) {
      throw ConstWrite(target, targetNode, s);
    }
    string op = s.Text!;
    if (target.Type == "string?") {
      return OptStrAssign(target, targetNode, op, s.Children[1], scope, s);   // spec 7.1
    }
    if (IsFunType(target.Type)) {
      return FnAssign(target, targetNode, op, s.Children[1], scope, s);   // spec 13.3
    }
    if (op == "=" && target.Type == "string" && InPlaceAssign(targetNode, s.Children[1], scope, s) is string inPlace) {
      return inPlace;   // x = x.trim() changes x (spec 4.1)
    }
    if (op == "+=" && target.Type == "string1k") {
      // in place, cut like a conversion (spec 4.5)
      var added = ExprOf(s.Children[1], scope);
      return "(void)" + SilentCall($"df_s1k_append(&{target.Code}, {StrReadOf(added, s)})", "bool", "StringTruncatedException", s);
    }
    if (op == "+=" && target.Type == "string1k?") {
      // a null string1k? adds to "" (spec 4.5)
      var added = ExprOf(s.Children[1], scope);
      string append = SilentCall($"df_s1k_append(&({target.Code}).val, {StrReadOf(added, s)})", "bool", "StringTruncatedException", s);
      return $"({{ if (!({target.Code}).has) {{ {target.Code} = {ZeroValue("string1k?")}; ({target.Code}).has = true; }} (void){append}; }})";
    }
    if (op == "+=" && target.Type == "string" && StrAppendAssign(targetNode, s.Children[1], scope, s) is string appended) {
      return appended;   // always in place
    }
    if (op == "=" && IsStructOwner(target)) {
      return StructAssign(target, s.Children[1], scope, s);   // the struct owns its strings and objects (spec 11.1.5.3)
    }
    if (op == "=" && StructHoldsObjects(target.Type) && !LibraryCode) {
      throw Error(target.Variable is { ReadOnlyStruct: true }
        ? $"'{targetNode.Text}' is a read-only parameter: it cannot be replaced; declare it &{target.Type} {targetNode.Text} to change it (spec 13.1, 11.1.5.3)"
        : $"'{targetNode.Text}' does not own its struct: it cannot be replaced", s);
    }
    if (op == "=" && IsTupleOwner(target)) {
      return TupleAssign(target, s.Children[1], scope, s);   // the tuple owns its arrays (spec 6.8.1)
    }
    if (op == "=" && target.Variable is { ArrFlag: not null } && !LibraryCode) {
      return MixedArrAssign(target, s.Children[1], scope, s);   // a local that owns or borrows (spec 6.8.1)
    }
    if (op == "=" && IsArr(target.Type) && (target.IsField || target.IsStatic || target.Variable is { OwnsArray: true } or { RefSlot: true } || IsOwnedTupleItem(targetNode, scope)) && !LibraryCode) {
      return ArrFieldAssign(target, targetNode, s.Children[1], scope, s);   // spec 6.8.1: fields, statics and owned locals free their old array
    }
    if (op == "=" && IsArr(target.Type) && target.Variable != null && !GivesOwnArray(s.Children[1])) {
      target.Variable.BorrowsArray = true;   // a = b: a borrows from now on (spec 6.8.1)
    }
    if (op == "=") {
      CheckPointerAssign(target, targetNode, s.Children[1], scope, s);   // spec 12.1
      if (IsClass(target.Type)) {
        CheckNotBorrowOfCounted(s.Children[1], scope, targetNode.Text ?? "x", s);   // view = first, holder.dog = first
      }
      var savedLocking = lockingPointerInit;
      lockingPointerInit = IsPointer(target.Type) && target.Variable != null ? s.Children[1] : null;   // p = pointer.to(v) (spec 12.1)
      Expr assigned;
      try {
        assigned = ExprOf(s.Children[1], scope, target.Type);
      } finally {
        lockingPointerInit = savedLocking;
      }
      if (IsClass(target.Type) && (target.Variable != null || target.IsField)) {
        return OwnedAssign(target, targetNode, assigned, s);
      }
      string value = Convert(assigned, target.Type, s);
      MarkAssigned(target.Variable);
      if (IsPointer(target.Type)) {
        return PointerAssign(target, value);   // the old value gives back its count (spec 12.1)
      }
      if (target.Type == "string") {
        var kept = (Code: value, Fresh: FreshCode(assigned, value));
        if (target.Variable?.OwnFlag != null && targetNode.Kind == "Name") {
          kept = StrKept(targetNode.Text, s.Children[1], kept.Code, kept.Fresh, scope);
        }
        return StrAssign(target, kept.Fresh, kept.Code);
      }
      return $"{target.Code} = {value}";
    }
    if (op == "_=") {
      throw Error($"'{targetNode.Text}' is not a weak reference: declare it with %{target.Type} {targetNode.Text}", s);
    }
    ReadCheck(target.Variable, targetNode.Text ?? "", targetNode);
    if (op == "??=") {
      string code = CoalesceAssignCode(target, s.Children[1], scope, s);
      MarkAssigned(target.Variable);
      return code;
    }
    string bin = op[..^1];
    var left = new Expr(target.Code, target.Type);
    var result = BinaryOp(bin, left, s.Children[1], scope, s);
    if (target.Type == "string") {
      string converted = Convert(result, target.Type, s);
      return StrAssign(target, FreshCode(result, converted), converted);
    }
    return $"{target.Code} = {Convert(result, target.Type, s)}";
  }

  // ---------------------------------------------------------------- expressions

  // a string says whether it is new (CodeGen.Strings.cs)
  Expr ExprOf(Node n, Scope scope, string? expected = null) {
    callScope = scope;
    GroupLoweredWrongly(n, scope);   // i.size of a struct, lowered for a field group of the same name (CodeGen.FieldGroups.cs)
    if (prebuilt.TryGetValue(n, out var built)) {
      return built;   // a value evaluated before the lock of a global, held in a C temporary (spec 18.5)
    }
    if (n.Kind == "Call" && n.Children.Count > 1 && n.Children[1].Children is [{ Kind: "FunRef" } funRef] && PointerToCallNode(n, scope)) {
      return FunRefPointer(funRef, scope, expected);   // pointer.to(onKey(i32)): the expected callback type gives the convention (spec 22)
    }
    if (n.Kind == "Call" && n.Children.Count > 1 && n.Children[1].Children is [{ Kind: "Lambda" } lambdaArg] && PointerToCallNode(n, scope)) {
      return LambdaPointer(lambdaArg, scope, expected);   // pointer.to((i32 a) { ... }): the expected callback type gives its result and convention
    }
    if (n.Kind is "Member" or "Index" or "Call" && !readingUnderObjectLock && CountedHeapChainRead(n, scope, expected) is Expr heapRead) {
      return heapRead;   // a heap field of a counted object read outside enforce: under its lock, a copy (spec 12.7, CodeGen.CountedReads.cs)
    }
    if (globalReads.TryGetValue(n, out var readGlobal) && wrappingGlobal.Add(n)) {
      try {
        return GlobalReadExpr(n, readGlobal.Global, readGlobal.Write, scope, expected);   // g.f under the lock (spec 18.3)
      } finally {
        wrappingGlobal.Remove(n);
      }
    }
    if (expected != null && IsSetValue(expected) && SetValueLiteral(n, scope, expected) is Expr setLiteral) {
      return setLiteral;   // Nums k = 5 (spec 11.3.6.1)
    }
    if (expected != null && n.Kind == "Call" && classInstanceArgs.TryGetValue(expected, out var declaredInstance) && declaredInstance.Args.Any(IsSetValue)) {
      declaredSetTarget = expected;   // Box<Num> b = Box<Num>(5): the copy keeps the set (spec 11.3.6)
    }
    NoteStrCopyReads(n, scope);   // spec 2.5, 4: f(k.label, k.change())
    var e = ExprOfNode(n, scope, expected);
    e = EnforceSourceCall(n, e);
    if (expected != null && e.Type != expected && IsSetValue(e.Type) && !IsSetValue(expected) && SetReadable(expected) && !LibraryCode) {
      return SetValueRead(e, expected, n, false);   // i32 v = k, string s = k (spec 11.3.6.1)
    }
    if (IsFunType(e.Type) && n.Kind == "Call") {
      return e with { Fresh = true };   // a call gives a usage of the function value it returns (spec 13.3)
    }
    if (e.Type == "string?") {
      return StrCopyRead(n, e with { Fresh = n.Kind == "Call" || (n.Kind is not ("Name" or "Member" or "Index" or "SafeMember") && e.Fresh) });   // a call gives a new string? (spec 7.1)
    }
    return e.Type == "string" ? StrCopyRead(n, e with { Fresh = StrNodeFresh(n, e) }) : e;
  }

  Expr ExprOfNode(Node n, Scope scope, string? expected) {
    switch (n.Kind) {
      case "Int":
        return IntLiteral(n, expected, false);
      case "Real":
        return RealLiteral(n.Text!, expected);
      case "String":
        return new Expr(CString(Unescape(n.Text![1..^1], n)), "string");
      case "Char": {
        var cps = Unescape(n.Text![1..^1], n);
        return new Expr($"((uint32_t){cps[0]}u)", "char");
      }
      case "Bool":
        return new Expr(n.Text!, "bool");
      case "Null":
        return new Expr("0", "null");
      case "RawField":
        return RawFieldExpr(n);
      case "Wait":
        return TaskWait(n, scope);   // spec 20.2
      case "Embed":
        return EmbedExpr(n, expected, scope);   // spec 16.3 (CodeGen.Embed.cs)
      case "CValue":
        return new Expr(n.Text!, n.Children[0].Text!);
      case "ZeroOf":
        return ZeroOfExpr(n, scope);   // the zero value of a declared type (CodeGen.TrailingAtEnd.cs)
      case "GlobalShare":
        return GlobalShareExpr(n, scope);   // @g.part, %g.part of a global with references (spec 18.9, CodeGen.Globals.cs)
      case "GlobalShareTake":
        return GlobalShareTake(n, scope);
      case "StaticLocked":
        return StaticLockedExpr(n, scope, expected);   // a value read under the lock of the statics (G7, CodeGen.StaticLocks.cs)
      case "Name": {
        var v = scope.Find(n.Text!);
        if (v == null && currentClass != null && scope.Find("this") != null && FindField(currentClass, n.Text!) is { HasAccessors: true } ownProperty) {
          return PropertyGet(new Expr("self", currentClass.Name), ownProperty, scope, n);
        }
        if (v != null) {
          if (v.IsWeak) {
            throw Error($"'{n.Text}' is a weak reference: use it through enforce {n.Text} {{ }} else {{ }}", n);
          }
          ReadCheck(v, n.Text!, n);
          if (!nullCheckRead && movedVars.TryGetValue(v, out var movedTo)) {
            throw Error(movedTo.StartsWith("the constructor")
              ? $"'{n.Text}' was given to {movedTo}: it cannot be used after it (spec 11.1.1)"
              : $"'{n.Text}' was {movedTo}: it cannot be used until it gets a new value (spec 12.4)", n);
          }
          if (IsCountedValueVar(v)) {
            return CountedValueRead(v, n);   // the value of the cell (spec 12.7)
          }
          if (v.IsCounted) {
            return new Expr($"DF_RC_OBJ({CType(v.Type)}, {v.CName})", v.Type);   // the object of the counting block (spec 12.7)
          }
          CheckMutexUse(v.CName, n.Text!, n, true);   // spec 20.13
          return new Expr(v.CName, v.Type);
        }
        if (StructBareField(n, scope) is Node viaThis) {
          return ExprOf(viaThis, scope);   // x inside a method of a struct: this.x (spec 11.1.5.2)
        }
        if (BareField(n.Text!, scope, n) is Expr field) {
          CheckWeakFieldRead(FindField(currentClass!, n.Text!), n);
          return field;
        }
        if (globalConsts.TryGetValue(n.Text!, out var global) && IsFileVarHere(n.Text!, n)) {   // a top-level variable: only in its own file (spec 14.1)
          CheckMutexUse(global.CName, n.Text!, n, true);   // spec 20.13
          NoteTopVarUse(n.Text!, n);   // spec 20.12
          return new Expr(global.CName, global.Type);
        }
        if (globals.TryGetValue(n.Text!, out var globalObject)) {
          return new Expr(globalObject.CName, globalObject.Type);   // spec 18: the object of the global, borrowed
        }
        if (importedGlobals.TryGetValue(n.Text!, out var libraryGlobal)) {
          return new Expr(libraryGlobal.CName, libraryGlobal.Type);   // a global of a compiled library, borrowed (spec 15.8)
        }
        if (NativeVariableRead(n, scope) is Expr nativeVariable) {
          return nativeVariable;   // a C variable of a .dflib (spec 22)
        }
        if (BareEnumEntry(n.Text!) == null && OtherTargetNames.TryGetValue(n.Text!, out var otherTargets)) {
          throw Error($"'{n.Text}' has no definition for this target in its .dfbind, only for {otherTargets} (spec 22)", n);
        }
        if (scope.Find("this") is VarInfo self && (traits.TryGetValue(n.Text!, out var viewed)
            || classes.TryGetValue(self.Type, out var selfClass) && QualifiedTrait(selfClass, n.Text!, n) is ClassInfo copy && (viewed = copy) != null)
            && IsSubtype(self.Type, viewed.Name)) {
          return new Expr("self", viewed.Name);   // TraitName.member inside a class that implements it (also an alias of a copy, spec 11.3.2)
        }
        if (n.Text == "parent" && currentClass?.Parent != null && scope.Find("this") != null) {
          return new Expr($"(({CType(currentClass.Parent.Name)})self)", currentClass.Parent.Name);
        }
        return BareEnumEntry(n.Text!) ?? throw Error(currentFun != null && currentFun == globalConstsInit
          ? $"unknown name '{n.Text}': a top-level const is set at program start, so it can use literals, other consts, functions and statics, not variables"
          : n.Text is "field" or "value" ? $"'{n.Text}' exists only inside the accessor blocks of a property (R: and W:, spec 11.1.4)"
          : $"unknown name '{n.Text}'", n);
      }
      case "Paren": {
        var e = ExprOf(n.Children[0], scope, expected);
        return new Expr($"({e.Code})", e.Type, e.Fresh);
      }
      case "Gift":
        if (catchFailGifts.Contains(n)) {
          throw Error($"the exception '{n.Children[0].Text}' belongs to its catch and ends with it: it cannot be stored, returned or moved out; copy its id and message, throw it, or give it to source.fail (spec 15.1)", n);
        }
        if (usesTracked && n.Children.Count > 0 && IsPlaceNode(n.Children[0])) {
          CheckTrackedGift(TypingExpr(n.Children[0], scope).Type, n);   // ->s of a tracked struct (spec 12.1)
        }
        var given = HandleGift(n, scope) ?? (setOwnedTypes > 0 ? SetGift(n, scope) : null) ?? GiftExpr(n, scope);   // ->h of a handle: it leaves h (spec 22)
        if (n.Children[0] is { Kind: "Name" } movedName && scope.Find(movedName.Text!) is { PersistentGroup: not null } && IsArr(given.Type)) {
          // ->names of a persistent array: its block leaves its group, the new owner frees it (spec 12.1)
          string moved = NewTemp();
          return given with { Code = $"({{ {CType(given.Type)} {moved} = {given.Code}; df_persist_forget((void*){moved}.p); {moved}; }})" };
        }
        return given;
      case "Lambda":
        return LambdaExpr(n, scope, expected);   // spec 13.3
      case "CountedOf":
        throw NotSupported("@x outside the value of a counted variable (@T x = @e, var x = @e, x = @e)", n);
      case "WeakOf":
        throw Error("%x makes a weak reference: it is the value of a weak variable, field or parameter (%T w = x, spec 12.7)", n);
      case "Tuple":
        return TupleLiteral(n, scope, expected);
      case "EmptyNew":
        return EmptyNew(n, scope, expected);
      case "Interp":
        return Interpolated(n, scope);
      case "Binary":
        return HandleCompare(n, scope) ?? Binary(n, scope, expected);   // h == null (spec 22)
      case "Not":
        return new Expr($"(!{BoolOf(ExprOf(n.Children[0], scope), n)})", "bool");
      case "Neg": {
        if (n.Children[0].Kind == "Int") {
          return IntLiteral(n.Children[0], expected, true);
        }
        if (n.Children[0].Kind == "Real") {
          var r = RealLiteral(n.Children[0].Text!, expected);
          return new Expr($"(-{r.Code})", r.Type);
        }
        var e = ExprOf(n.Children[0], scope, expected);
        if (IsNullable(e.Type)) {
          return LiftUnary(e, value => Negate(value, n));
        }
        return Negate(e, n);
      }
      case "Plus":
        return ExprOf(n.Children[0], scope, expected);
      case "BitNot": {
        var e = ExprOf(n.Children[0], scope, expected);
        if (IsNullable(e.Type)) {
          return LiftUnary(e, value => BitNot(value, n));
        }
        return BitNot(e, n);
      }
      case "PostInc":
      case "PostDec":
      case "PreInc":
      case "PreDec":
        TaskPropertyWrite(n, scope);   // t.count++: a compile error (spec 20.1)
        return LockedStaticIncDec(n, scope) ?? IncDec(n, scope);   // a static written by threads: under its lock (G7)
      case "Cast":
        return CastExpr(ExprOf(n.Children[1], scope), ResolveType(n.Children[0]), n);
      case "Transmute":
        return Transmute(n, scope);
      case "Call":
        CheckGlobalCall(n, scope);   // spec 18.3
        return SetDispatch(n, scope) ?? DerefLend(RemoveCountingCall(n, scope) ?? CloneCall(n, scope) ?? Call(n, scope));   // a &T result of a value: (*address)
      case "CtorChain":
        return CtorChainCall(n, scope);
      case "Member":
        return EventDataMember(n, scope) ?? CountsMember(n, scope) ?? MemberValue(n, scope);
      case "SafeMember":
        return SafeAccess(n, n, scope);
      case "AnyAlive":
        return AnyAlive(n, scope);   // atEnd of (spec 14.2)
      case "ZeroLike":
        return ZeroLike(n, scope);   // the start value of an enforce expression moved out of a statement (spec 7.2.6)
      case "SwitchExpr":
        return SwitchExpr(n, scope, expected);
      case "TypeSwitch":
        return TypeSwitch(n, scope, expected);
      case "BoolSwitchExpr":
        return BoolSwitchExpr(n, scope, expected);
      case "IsNull":
        return new Expr(EqualsCode(ExprOf(n.Children[0], scope), new Expr("0", "null"), n), "bool");
      case "Is":
        return IsExpr(n, scope);
      case "List":
        if (expected != null && IsArr(expected)) {
          var literal = ArrayLiteral(n, scope, expected);
          if (IsCPtr(ArrElem(expected))) {
            // [pointer.to(->a), ...]: the array owns the blocks its items took (spec 12.1)
            string built = NewTemp();
            string i = NewTemp();
            return literal with { Code = $"({{ {CType(expected)} {built} = {literal.Code}; for (df_uns {i} = 0; {i} < {built}.len; {i}++) {{ df_own_adopt((void*){built}.p, (void*){built}.p[{i}]); }} {built}; }})" };
          }
          return literal;
        }
        if (expected != null && IsVec(expected)) {
          return VecLiteral(n, scope, expected);
        }
        if (expected != null && IsList(expected)) {
          return ListLiteral(n, scope, expected);
        }
        if (expected != null && IsMap(expected)) {
          return MapEmptyLiteral(n, expected);
        }
        if (expected != null && IsSet(expected)) {
          return SetLiteral(n, scope, expected);
        }
        if (n.Children.Count == 0 && expected == null) {
          throw Error("an empty literal needs a declared type: arr<T>, vec<T>, map<K, V> ...", n);
        }
        throw Error("a list needs a declared type: arr<T> name = [...]", n);
      case "MapLit":
        // [k: v, ...] (spec 6.3, CodeGen.Map.cs)
        return MapLiteral(n, scope, expected != null && IsMap(expected) ? expected : expected == null ? InferMapType(n, scope, n)
          : throw Error($"a map literal [k: v] cannot be a {DisplayName(expected)}", n));
      case "Map":
        throw Error("map literals are written [k: v, ...] (spec 6.3): the { k: v } form is removed", n);
      case "Index":
        if (n.Children.Count == 2 && n.Children[0].Kind != "GenericRef" && n.Children[1].Kind != "Range" && PointerItemRead(n, scope) is Expr pointerItem) {
          return IsCPtr(pointerItem.Type) ? CPtrItemRead(pointerItem, n) : pointerItem;   // p[i], p[] (spec 12.1); of a **T, a C pointer
        }
        if (n.Children[1].Kind == "Empty") {
          throw Error("x[] is the first item of a pointer: write x[0] for other values (spec 12.1)", n);
        }
        var indexed = UnboxRead(IndexExpr(n, scope), n);
        return IsCPtr(indexed.Type) ? CPtrItemRead(indexed, n) : indexed;   // names[i] of an arr<*T> (spec 12.1)
      case "AddressOf":
        if (MethodValueExpr(n.Children[0], scope, expected, n) is Expr methodValue) {
          return methodValue;   // *Gauge.setLevel: the method as a function (spec 13.3.2.1)
        }
        return PointerOf(n.Children[0], false, scope, n, expected != null && IsPointer(expected) ? PointedType(expected) : null);   // *x (spec 12.1)
      case "WritablePointerOf":
        return PointerOf(n.Children[0], true, scope, n);   // &*x (spec 12.1)
      case "Copy": {
        CheckTaskCopy(n, scope);   // t!: a handle has one owner (spec 20.1)
        if (IsOwnedHandle(HandlePlaceType(n.Children[0], scope))) {
          throw Error("a handle with a destructor cannot be copied, only moved with -> (spec 22)", n);
        }
        if (setOwnedTypes > 0 && SetCopy(n, scope) is Expr setCopy) {
          return setCopy;   // k!: its own copy of the string (spec 11.3.6.1)
        }
        // m.keys! and m.values!: a vec with a copy of them (spec 6.6)
        if (MapViewOf(n.Children[0], scope) is (Expr viewMap, bool viewKeys)) {
          return MapViewCopy(viewMap, viewKeys, n);
        }
        if (n.Children[0] is { Kind: "Index" } ranged && ranged.Children.Count == 2 && ranged.Children[1].Kind == "Range" && ranged.Children[0].Kind != "GenericRef") {
          return CopyRange(ranged, scope);   // c[a..b]!: a new collection with the items of the range (spec 12.6)
        }
        // a! of a string: a copy (the objects need cloning, spec 12.6)
        var copied = ExprOf(n.Children[0], scope);
        if (n.Text == "global" && (copied.Fresh || !LendsHeapValue(copied.Type))) {
          return copied;   // a value that comes out of a global: copied only when it is lent (spec 18.3)
        }
        if (MapViewKind(copied.Type) is string viewKind) {
          return MapViewCopy(MapOfView(copied), viewKind == "mapKeys", n);
        }
        if (copied.Type == "string") {
          return new Expr(copied.Fresh ? copied.Code : $"df_str_dup({copied.Code})", "string", true);
        }
        if (IsFunType(copied.Type)) {
          if (FnMayWrite(n.Children[0], scope)) {
            throw Error("this lambda has a & capture: a copy would be a second writable borrow of the same variable; share it with = instead of ! (spec 13.3.3)", n);
          }
          // f!: a new context, with what the lambda owns cloned (spec 13.3.3)
          return new Expr(copied.Fresh ? copied.Code : $"df_fn_clone({copied.Code})", copied.Type, true);
        }
        if (IsStruct(copied.Type)) {
          // s!: a copy with its own strings and objects (spec 11.1.5.3)
          return new Expr(StructHoldsObjects(copied.Type) && !copied.Fresh ? $"{StructCloneHelper(copied.Type)}({copied.Code})" : copied.Code, copied.Type, true);
        }
        if (IsArr(copied.Type)) {
          cloneUsed = true;   // the items that are objects are cloned through their classes
          return new Expr($"{ArrCloneHelper(copied.Type, n)}({copied.Code})", copied.Type, true);   // a! of an array: a new block, items cloned (12.6)
        }
        if (IsNumeric(copied.Type) || copied.Type is "bool" or "char" || enums.ContainsKey(copied.Type)) {
          return new Expr(copied.Code, copied.Type, true);   // x! of a native value: the value itself (spec 13.1)
        }
        if (IsPointer(copied.Type) || copied.Type == "addr") {
          // [addr]p! is [addr](p!): the ! is on the pointer, not on the text string(...) reads
          throw Error($"a {DisplayName(copied.Type)} cannot be copied with !; to copy the C text it points to, put the ! on the addr given to string: string(([addr]p)!) (spec 4.4.6)", n);
        }
        return CopyObject(n, copied, scope);   // a! of an object: a clone (spec 12.6)
      }
      default:
        if (NodeFeatures.TryGetValue(n.Kind, out var feature)) {
          throw NotSupported(feature, n);
        }
        throw Error($"'{n.Kind}' expressions are not supported yet", n);
    }
  }

  // a + b, a - b, a * b of integers with the overflow raised as a silent OverflowException (only used where a catch of the function handles it)
  string CheckedArithmetic(string builtin, string cType, string left, string right) {
    string result = NewTemp();
    return $"({{ {cType} {result}; if ({builtin}({left}, {right}, &{result})) {{ df_raise(&df_desc_OverflowException, {fn!.NameConst}); {RaiseJump} }} {result}; }})";
  }

  Expr Negate(Expr e, Node at) {
    if (IsSimd(e.Type)) {
      return SimdNegate(e);   // -v (spec 11.1.5.6)
    }
    if (!IsNumeric(e.Type)) {
      throw Error($"cannot negate {e.Type}", at);
    }
    if (SignedTypes.Contains(e.Type) && SilentCaught(StandardExceptions["OverflowException"])) {
      return new Expr(CheckedArithmetic("__builtin_sub_overflow", CType(e.Type), $"(({CType(e.Type)})0)", e.Code), e.Type);
    }
    return new Expr(IsInt(e.Type) ? $"(({CType(e.Type)})(-{e.Code}))" : $"(-{e.Code})", e.Type);
  }

  Expr BitNot(Expr e, Node at) {
    if (IsBitfield(e.Type)) {
      // flips only the defined bits
      return new Expr($"(({CType(e.Type)})(~{e.Code} & {IntConstCode(enums[e.Type].Mask, enums[e.Type].ValueType)}))", e.Type);
    }
    if (!IsInt(e.Type)) {
      throw Error("'~' (bitwise not) needs an integer", at);
    }
    return new Expr($"(({CType(e.Type)})~{e.Code})", e.Type);
  }

  Expr IncDec(Node n, Scope scope) {
    var e = IncDecOf(n, scope);
    return n.Children[0].Kind is "Member" or "Name" && WriteLockCheck(n.Children[0], scope) is string check ? e with { Code = $"({{ {check}{e.Code}; }})" } : e;
  }

  Expr IncDecOf(Node n, Scope scope) {
    var targetNode = n.Children[0];
    CheckUnrestrictedWrite(targetNode, scope);   // spec 1.6.2
    if (PropertyTarget(targetNode, scope) is var (propertyObj, property)) {
      return PropertyIncDec(n, propertyObj, property, scope);
    }
    if (targetNode.Kind == "Index") {
      // a[i]++, l[1][0]--: the same as a[i] += 1, as a statement (its value is not used)
      var step = Synthetic("Assign", n, n.Kind is "PostInc" or "PreInc" ? "+=" : "-=").Add(targetNode).Add(Synthetic("Int", n, "1"));
      return new Expr(AssignCode(step, scope), "void");
    }
    var target = LValue(targetNode, scope);
    ReadCheck(target.Variable, targetNode.Text ?? "", targetNode);
    if (!IsNumeric(target.Type)) {
      throw Error($"++ and -- need a number, not {target.Type}", n);
    }
    if (target.IsConst) {
      throw ConstWrite(target, targetNode, n);
    }
    if (IsInt(target.Type) && SilentCaught(StandardExceptions["OverflowException"])) {
      // the step overflows: raise it; the variable wraps, as it does when nobody catches
      string builtin = n.Kind is "PostInc" or "PreInc" ? "__builtin_add_overflow" : "__builtin_sub_overflow";
      string type = CType(target.Type);
      string old = NewTemp();
      string result = n.Kind is "PostInc" or "PostDec" ? old : target.Code;
      return new Expr($"({{ {type} {old} = {target.Code}; if ({builtin}({old}, ({type})1, &{target.Code})) {{ df_raise(&df_desc_OverflowException, {fn!.NameConst}); {RaiseJump} }} {result}; }})", target.Type);
    }
    string code = n.Kind switch {
      "PostInc" => $"{target.Code}++",
      "PostDec" => $"{target.Code}--",
      "PreInc" => $"++{target.Code}",
      _ => $"--{target.Code}"
    };
    return new Expr(code, target.Type);
  }

  // ---------------------------------------------------------------- literals

  static bool IsUntypedLiteral(Node n) {
    if (n.Kind is "Paren" or "Neg") {
      return IsUntypedLiteral(n.Children[0]);
    }
    if (n.Kind == "Int") {
      string t = n.Text!.ToLowerInvariant();
      return !t.StartsWith("0x") && !(t.StartsWith("0b") && t.Length > 2 && t[2] is '0' or '1')
        && char.IsDigit(t[^1]);
    }
    return n.Kind == "Real" && char.IsDigit(n.Text![^1]);
  }

  Expr IntLiteral(Node n, string? expected, bool negative) {
    expected = expected == null ? null : BaseOf(expected);
    string raw = n.Text!.Replace("_", "").ToLowerInvariant();
    BigInteger value;
    string type;

    bool isHex = raw.StartsWith("0x");
    bool isBin = raw.StartsWith("0b") && raw.Length > 2 && (raw[2] == '0' || raw[2] == '1');
    if (isHex || isBin) {
      bool unsigned = raw.EndsWith('u');
      string digits = raw[2..].TrimEnd('u');
      int bits;
      if (isHex) {
        value = BigInteger.Parse("0" + digits, NumberStyles.HexNumber);
        bits = digits.Length <= 2 ? 8 : digits.Length <= 4 ? 16 : digits.Length <= 8 ? 32 : digits.Length <= 16 ? 64 : 0;
      } else {
        value = BigInteger.Zero;
        foreach (char ch in digits) {
          value = value * 2 + (ch - '0');
        }
        bits = digits.Length <= 8 ? 8 : digits.Length <= 16 ? 16 : digits.Length <= 32 ? 32 : digits.Length <= 64 ? 64 : 0;
      }
      if (bits == 0) {
        throw Error("literals wider than 64 bits are not supported yet", n);
      }
      if (negative) {
        throw Error("hex and binary literals cannot be negated; they are raw bits", n);
      }
      type = (unsigned ? "u" : "i") + bits;
      string hex = value.ToString("X");
      return new Expr($"(({CType(type)})0x{hex}ULL)", type);
    }

    int end = raw.Length;
    while (end > 0 && char.IsLetter(raw[end - 1])) {
      end--;
    }
    string suffix = raw[end..];
    value = BigInteger.Parse(raw[..end], CultureInfo.InvariantCulture);
    if (negative) {
      value = -value;
    }

    if (suffix == "") {
      if (expected != null && RealTypes.Contains(expected)) {
        string lit = value.ToString(CultureInfo.InvariantCulture) + ".0";
        return new Expr(expected == "r32" ? $"({lit}f)" : $"({lit})", expected);
      }
      // the native size (spec 1.3); a value that does not fit takes the smallest wider type that does
      type = expected != null && IsInt(expected) ? expected : NativeInt;
      if (type == "i32" && expected == null && (value < int.MinValue || value > int.MaxValue)) {
        type = "i64";
      }
    } else {
      type = suffix switch {
        "u" => "u32",
        "l" => "i64",
        "ul" or "lu" => "u64",
        "s" => "i16",
        "us" or "su" => "u16",
        "b" or "ub" or "bu" => "u8",
        LimitI8 => "i8",
        LimitI32 => "i32",
        _ => throw Error($"unknown suffix '{suffix}'", n)
      };
    }

    var (min, max) = IntRange(type);
    if (value < min || value > max) {
      throw Error($"{value} doesn't fit in {type}", n);
    }
    return new Expr(IntConstCode(value, type), type);
  }

  // the suffixes of i8.MAX and i32.MAX: no literal of the program has them
  const string LimitI8 = "\uFF42";
  const string LimitI32 = "\uFF49";

  // type.MIN and type.MAX of the integer types (spec 2.1): the literal of that type, a constant everywhere
  static void LowerIntegerLimits(Node node) {
    for (int index = 0; index < node.Children.Count; index++) {
      var child = node.Children[index];
      if (child is { Kind: "Member", Text: "MIN" or "MAX", Children: [{ Kind: "Name", Text: string written }] } && Normalize(written) is string type && IntTypes.Contains(type)) {
        var (min, max) = IntRange(type);
        var value = child.Text == "MIN" ? min : max;
        string suffix = type switch { "i8" => LimitI8, "i16" => "s", "i32" => LimitI32, "i64" => "l", "u8" => "b", "u16" => "us", "u32" => "u", _ => "ul" };
        var literal = Synthetic("Int", child, BigInteger.Abs(value) + suffix);
        node.Children[index] = value < 0 ? Synthetic("Paren", child).Add(Synthetic("Neg", child).Add(literal)) : literal;
        continue;
      }
      if (child is { Kind: "Member", Text: "MIN" or "MAX", Children: [{ Kind: "Name", Text: "r32" or "r64" or "real" or "bool" or "char" or "string" }] }) {
        throw Error($"{child.Text} is a constant of the integer types, not of {child.Children[0].Text} (spec 2.1)", child);
      }
      LowerIntegerLimits(child);
    }
  }

  static (BigInteger, BigInteger) IntRange(string t) {
    int bits = Bits(t);
    if (SignedTypes.Contains(t)) {
      var half = BigInteger.One << (bits - 1);
      return (-half, half - 1);
    }
    return (BigInteger.Zero, (BigInteger.One << bits) - 1);
  }

  static Expr RealLiteral(string text, string? expected) {
    expected = expected == null ? null : BaseOf(expected);
    string raw = text.Replace("_", "");
    bool isFloat = raw.EndsWith('f') || raw.EndsWith('F');
    if (isFloat) {
      raw = raw[..^1];
    }
    double d = double.Parse(raw, CultureInfo.InvariantCulture);
    string type = isFloat || expected == "r32" ? "r32" : expected == "r64" ? "r64" : NativeReal;   // unsuffixed: the native real (spec 2.1)
    string lit = d.ToString("R", CultureInfo.InvariantCulture);
    if (!lit.Contains('.') && !lit.Contains('E')) {
      lit += ".0";
    }
    return new Expr(type == "r32" ? $"({lit}f)" : $"({lit})", type);
  }

  // Dflat escapes → list of code points
  List<int> Unescape(string raw, Node at) {
    var cps = new List<int>();
    int i = 0;
    while (i < raw.Length) {
      char c = raw[i];
      if (c != '\\') {
        int cp = char.ConvertToUtf32(raw, i);
        cps.Add(cp);
        i += char.IsSurrogatePair(raw, i) ? 2 : 1;
        continue;
      }
      char e = raw[i + 1];
      i += 2;
      switch (e) {
        case 'n': cps.Add(10); break;
        case 'r': cps.Add(13); break;
        case 't': cps.Add(9); break;
        case '0': cps.Add(0); break;
        case '\\': cps.Add('\\'); break;
        case '\'': cps.Add('\''); break;
        case '"': cps.Add('"'); break;
        case '{': cps.Add('{'); break;
        case '}': cps.Add('}'); break;
        case 'u':
        case '#': {
          int close = raw.IndexOf('}', i);
          string digits = raw[(i + 1)..close];
          cps.Add(e == 'u' ? int.Parse(digits, NumberStyles.HexNumber) : int.Parse(digits));
          i = close + 1;
          break;
        }
        default:
          throw Error($"unknown escape '\\{e}'", at);
      }
    }
    return cps;
  }

  static List<int> CodePoints(string text) {
    return text.EnumerateRunes().Select(rune => rune.Value).ToList();
  }

  // a string literal is a read-only class 11 object (spec 4.4.3), one per text, written before the program; "" is NULL
  string CString(List<int> cps) {
    if (cps.Count == 0) {
      return "((df_string)0)";
    }
    string text = CQuoted(cps, out int byteCount);
    if (!literalNames.TryGetValue(text, out var name)) {
      name = $"df_lit{literalNames.Count}";
      literalNames[text] = name;
      literalCode.Append($"static const struct {{ uint8_t h[4]; uint32_t w[4]; char t[{byteCount + 1}]; }} {name} = ");
      literalCode.Append($"{{ {{ 11, 0, 0, 0 }}, {{ {cps.Count}u, 0, {byteCount}u, 0 }}, {text} }};\n");
    }
    return $"((df_string)&{name})";
  }

  // the UTF-8 bytes of the text as a C string literal, with its quotes
  static string CQuoted(List<int> cps, out int byteCount) {
    var bytes = new List<byte>();
    foreach (int cp in cps) {
      bytes.AddRange(Encoding.UTF8.GetBytes(char.ConvertFromUtf32(cp)));
    }
    var sb = new StringBuilder("\"");
    foreach (byte b in bytes) {
      if (b >= 0x20 && b < 0x7F && b != '"' && b != '\\' && b != '?') {
        sb.Append((char)b);
      } else {
        sb.Append('\\').Append(System.Convert.ToString(b, 8).PadLeft(3, '0'));
      }
    }
    byteCount = bytes.Count;
    return sb.Append('"').ToString();
  }

  // The holes are evaluated one after the other, left to right: C leaves the order of function arguments open, so with two or
  // more holes each one goes into a temporary first.
  // The result is a new string: the pieces that are new strings are freed as they are joined.
  Expr Interpolated(Node n, Scope scope) {
    string code = "df_str_lit(\"\", 0)";
    bool first = true;
    bool codeFresh = false;
    var pieces = new List<(string Code, bool Fresh)>();
    var setup = new StringBuilder();
    bool ordered = n.Children.Count(part => part.Kind != "Text") > 1;
    foreach (var part in n.Children) {
      string piece;
      bool pieceFresh = false;
      if (part.Kind == "Text") {
        piece = CString(Unescape(part.Text![1..^1], part));
      } else {
        var hole = ExprOf(part.Children[0], scope);
        var formatted = part.Children.Count > 1 ? FormattedHole(hole, part.Children[1], part) : null;
        if (part.Children.Count > 1 && formatted == null && !specWarned) {
          Warn("format specs apply to numbers, dates and times only; ignored for other values", part);
          specWarned = true;
        }
        piece = formatted?.Code ?? StrOf(hole, part);
        pieceFresh = formatted != null || hole.Type != "string" || hole.Fresh;
        if (ordered) {
          string temp = NewTemp();
          setup.Append($"df_string {temp} = {piece}; ");
          piece = temp;
        }
      }
      pieces.Add((piece, pieceFresh && !IsStaticStr(piece)));
    }
    foreach (var (piece, pieceFresh) in pieces) {
      if (first) {
        code = piece;
        codeFresh = pieceFresh;
      } else {
        code = codeFresh ? $"{(pieceFresh ? "df_str_catx" : "df_str_cat")}({code}, {piece})"
          : $"df_str_concat({code}, {(pieceFresh ? StrRead(new Expr(piece, "string", true)) : piece)})";
        codeFresh = true;
      }
      first = false;
    }
    if (!codeFresh && !IsStaticStr(code)) {
      code = $"df_str_dup({code})";   // $"{name}": a string of its own
    }
    return new Expr(ordered ? $"({{ {setup}{code}; }})" : code, "string", true);
  }

  // ---------------------------------------------------------------- operators

  // a moved variable compared with null: it reads as null (spec 12.4), this is not a use after the move
  bool nullCheckRead;

  Expr Binary(Node n, Scope scope, string? expected) {
    if (n.Text is "==" or "!=" && n.Children.Count == 2 && (n.Children[0].Kind == "Null" || n.Children[1].Kind == "Null")
        && (n.Children[0].Kind == "Name" || n.Children[1].Kind == "Name") && !nullCheckRead) {
      nullCheckRead = true;
      try {
        return Binary(n, scope, expected);
      } finally {
        nullCheckRead = false;
      }
    }
    string op = n.Text!;
    if (op is "&&" or "||" or "^^") {
      string l = BoolOf(ExprOf(n.Children[0], scope), n);
      string r = BoolOf(ExprOf(n.Children[1], scope), n);
      return op == "^^" ? new Expr($"({l} != {r})", "bool") : new Expr($"({l} {op} {r})", "bool");
    }
    if (op == "??") {
      return Coalesce(n, scope, expected);
    }
    // an untyped literal adapts to the other side; two literals adapt to the expected type
    string? context = NumericContext(expected);
    if (IsUntypedLiteral(n.Children[0]) && !IsUntypedLiteral(n.Children[1])) {
      var right = ExprOf(n.Children[1], scope, context);
      var lit = ExprOf(n.Children[0], scope, OperandContext(right.Type));
      return Combine(op, lit, right, n);
    }
    var left = ExprOf(n.Children[0], scope, context);
    if ((HasEffects(n.Children[0]) && !IsLiteralNode(n.Children[1]) || HasEffects(n.Children[1]) && !IsLiteralNode(n.Children[0])) && left.Type is not ("void" or "null")) {
      // twice(&t) + t: the left side runs first, then the right one reads (left to right; C leaves the order open)
      string held = NewTemp();
      var combined = BinaryOp(op, left with { Code = held }, n.Children[1], scope, n);
      return combined with { Code = $"({{ __auto_type {held} = {left.Code}; {combined.Code}; }})" };
    }
    return BinaryOp(op, left, n.Children[1], scope, n);
  }

  // a part of an expression that can change something: a call, an assignment, ++ / --, &x, ->x (a lambda written there runs later)
  static bool HasEffects(Node node) =>
    node.Kind is "Call" or "Assign" or "PreInc" or "PreDec" or "PostInc" or "PostDec" or "Gift" or "WritableAddressOf"
    || node.Kind is not ("Lambda" or "Fun") && node.Children.Any(HasEffects);

  // a value that nothing can change: reading it before or after the other parts gives the same result
  static bool IsLiteralNode(Node node) => node.Kind is "Int" or "Real" or "String" or "Char" or "Bool" or "Null"
    || node.Kind is "Paren" or "Neg" && node.Children.Count == 1 && IsLiteralNode(node.Children[0]);

  // the arguments of a call run from left to right: when one of them can change something and another is read, each argument is computed
  // into a temporary, in order (C leaves the order of the arguments open)
  static List<string> ArgsInOrder(List<Node?> args, List<string> codes, out string prefix) {
    prefix = "";
    bool needed = false;
    for (int first = 0; first < args.Count && !needed; first++) {
      for (int second = 0; second < args.Count && !needed; second++) {
        needed = first != second && args[first] is Node effect && HasEffects(effect) && args[second] is Node read && !IsLiteralNode(read);
      }
    }
    if (!needed) {
      return codes;
    }
    var held = new List<string>();
    var sb = new StringBuilder();
    for (int index = 0; index < codes.Count; index++) {
      string name = $"df_arg{index}_{System.Threading.Interlocked.Increment(ref argOrderCounter)}";
      sb.Append($"__auto_type {name} = {codes[index]}; ");
      held.Add(name);
    }
    prefix = sb.ToString();
    return held;
  }

  static int argOrderCounter;

  // the call after the arguments computed in order (ArgsInOrder); the same call when they were not needed
  static Expr ArgsFirst(Expr call, string prefix) => prefix == "" ? call : call with { Code = $"({{ {prefix}{call.Code}; }})" };

  Expr BinaryOp(string op, Expr left, Node rightNode, Scope scope, Node at) {
    var right = ExprOf(rightNode, scope, OperandContext(left.Type));
    return Combine(op, left, right, at);
  }

  Expr Combine(string op, Expr l, Expr r, Node at) {
    if (SimdCombine(op, l, r, at) is Expr vector) {
      return vector;   // v + w, v * 2 on a struct<simd> (spec 11.1.5.6)
    }
    if (PointerCombine(op, l, r, at) is Expr pointers) {
      return pointers;   // p == q, p == null (spec 12.1)
    }
    // string1k (spec 4.5): == between two of them on the buffers; every other operation on the string it converts to
    if (l.Type == "string1k" && r.Type == "string1k" && op is "==" or "!=") {
      string same = $"df_s1k_eq({l.Code}, {r.Code})";
      return new Expr(op == "==" ? same : $"(!{same})", "bool");
    }
    if (l.Type == "string1k") {
      l = new Expr(StrRead(new Expr($"df_s1k_to_str({l.Code})", "string", true)), "string");
    }
    if (r.Type == "string1k") {
      r = new Expr(StrRead(new Expr($"df_s1k_to_str({r.Code})", "string", true)), "string");
    }
    if (CompareObjects(op, l, r, at) is Expr ordered) {
      return ordered;   // < <= > >= on objects with the trait Comparable (spec 11.2.1)
    }
    if ((IsSetValue(l.Type) || IsSetValue(r.Type)) && op is not ("==" or "!=")) {
      throw Error($"no operator works directly on a value of a set: read it with if k is T x {{ }} or k is ? {{ }} (spec 11.3.6.1)", at);
    }
    // string building
    if (op == "+" && (l.Type is "string" or "char" || r.Type is "string" or "char")) {
      return new Expr($"df_str_concat({StrReadOf(l, at)}, {StrReadOf(r, at)})", "string", true);
    }
    if (op is "==" or "!=" or "<" or "<=" or ">" or ">=" && (l.Type, r.Type) is ("string", "char") or ("char", "string")) {
      // string with char: the char is a one-character string; == only when the string is exactly that character (spec 2.5)
      string ls = StrReadOf(l, at);
      string rs = StrReadOf(r, at);
      return op switch {
        "==" => new Expr($"df_str_eq({ls}, {rs})", "bool"),
        "!=" => new Expr($"(!df_str_eq({ls}, {rs}))", "bool"),
        _ => new Expr($"(df_str_order({ls}, {rs}) {op} 0)", "bool")
      };
    }
    if (op is "==" or "!=" or "<" or "<=" or ">" or ">=" && (l.Type == "char" && IsInt(r.Type) || IsInt(l.Type) && r.Type == "char")) {
      // char with integer: by code point, level 2 warning (spec 2.5)
      Warn($"{l.Type} {op} {r.Type} compares the code point of the char", at, 2);
      return new Expr($"(((int64_t){l.Code}) {op} ((int64_t){r.Code}))", "bool");
    }
    if (op is "<" or "<=" or ">" or ">=" && l.Type == "string" && r.Type == "string") {
      // by bytes, the same as code point order in UTF-8 (spec 6.2.2)
      return new Expr($"(df_str_order({StrReadOf(l, at)}, {StrReadOf(r, at)}) {op} 0)", "bool");
    }
    l = StrReadExpr(l);
    r = StrReadExpr(r);
    if (IsTimeType(l.Type) || IsTimeType(r.Type)) {
      return TimeOp(op, l, r, at);
    }
    if (SignalEquality(op, l, r) is Expr sameSignal) {
      return sameSignal;   // spec 20.3 (CodeGen.Signals.cs)
    }
    if (op is "==" or "!=") {
      string equal = EqualsCode(l, r, at);
      return new Expr(op == "==" ? equal : $"(!{equal})", "bool");
    }
    bool withNull = IsNullable(l.Type) || IsNullable(r.Type) || l.Type == "null" || r.Type == "null";
    if (op is "<" or "<=" or ">" or ">=") {
      if (withNull) {
        return OrderNullable(op, l, r, at);
      }
      if (IsEnum(l.Type) || IsEnum(r.Type)) {
        if (l.Type != r.Type) {
          throw Error($"cannot compare {l.Type} and {r.Type}", at);
        }
        return new Expr($"({l.Code} {op} {r.Code})", "bool");
      }
      if (l.Type == "char" && r.Type == "char") {
        return new Expr($"({l.Code} {op} {r.Code})", "bool");   // by code point ('a'..='z')
      }
    } else if (withNull) {
      return LiftBinary(op, l, r, at);
    }
    if (IsTuple(l.Type) || IsTuple(r.Type)) {
      throw Error($"operator '{op}' doesn't apply to tuples", at);
    }
    if (IsBitfield(l.Type) || IsBitfield(r.Type)) {
      if (op is not ("|" or "&" or "^")) {
        throw Error($"operator '{op}' doesn't apply to a bitfield; combine flags with | & ^ or cast to an integer", at);
      }
      if (l.Type != r.Type) {
        throw Error($"cannot apply '{op}' to {l.Type} and {r.Type}", at);
      }
      return new Expr($"(({CType(l.Type)})({l.Code} {op} {r.Code}))", l.Type);
    }
    if (op is "<<" or ">>") {
      if (!IsInt(l.Type) || !IsInt(r.Type)) {
        throw Error("shifts need integers", at);
      }
      return new Expr($"(({CType(l.Type)})({l.Code} {op} {r.Code}))", l.Type);
    }

    string t = Unify(l.Type, r.Type, op, at);
    var arithmetic = Arithmetic(op, l, r, t, at);
    if (t == WideInt && arithmetic.Type == WideInt) {
      // the operand types of a calculation in 128 bits, for its warnings: the first mixed pair of a chain (y * w + x: i32 and u64)
      wideOrigins[WideKey(arithmetic.Code)] =l.Type == WideInt ? WideOrigin(l) : r.Type == WideInt ? WideOrigin(r) : $"{DisplayName(l.Type)} and {DisplayName(r.Type)}";
    }
    return arithmetic;
  }

  Expr Arithmetic(string op, Expr l, Expr r, string t, Node at) {
    string lc = l.Type == t ? l.Code : $"(({CType(t)}){l.Code})";
    string rc = r.Type == t ? r.Code : $"(({CType(t)}){r.Code})";

    switch (op) {
      case "<":
      case "<=":
      case ">":
      case ">=":
        return new Expr($"({lc} {op} {rc})", "bool");
      case "+":
      case "-":
      case "*":
        if (IntLike(t) && SilentCaught(StandardExceptions["OverflowException"])) {
          // a catch of this function handles the overflow: raise it (without one the result wraps and nothing is raised, spec 15.4)
          string builtin = op == "+" ? "__builtin_add_overflow" : op == "-" ? "__builtin_sub_overflow" : "__builtin_mul_overflow";
          return new Expr(CheckedArithmetic(builtin, CType(t), lc, rc), t);
        }
        return IntLike(t)
          ? new Expr($"(({CType(t)})({lc} {op} {rc}))", t)
          : new Expr($"({lc} {op} {rc})", t);
      case "/":
        return IntLike(t)
          ? new Expr(CheckRaise($"df_div_{t}({lc}, {rc}, {fn!.NameConst})", t), t)
          : new Expr($"({lc} / {rc})", t);
      case "%":
        return IntLike(t)
          ? new Expr(CheckRaise($"df_mod_{t}({lc}, {rc}, {fn!.NameConst})", t), t)
          : new Expr(t == "r32" ? $"fmodf({lc}, {rc})" : $"fmod({lc}, {rc})", t);
      case "&":
      case "|":
      case "^":
        if (!IntLike(t)) {
          throw Error($"'{op}' needs integers", at);
        }
        return new Expr($"(({CType(t)})({lc} {op} {rc}))", t);
      default:
        throw Error($"operator '{op}' is not supported yet", at);
    }
  }

  string Unify(string a, string b, string op, Node at) {
    if (a == b && IntLike(a)) {
      return a;
    }
    if (a == b && IsNumeric(a)) {
      return a;
    }
    if (a == WideInt || b == WideInt) {
      // a calculation between i64 and u64 with another number: 128 bits with an integer, the real with a real (spec 3.5.1)
      string other = a == WideInt ? b : a;
      if (IsInt(other)) {
        return WideInt;
      }
      if (RealTypes.Contains(other)) {
        return other;
      }
      throw new CompileException($"cannot apply '{op}' to {a} and {b}; use a cast", at.Line);
    }
    // an integer with a real: the integer becomes the real, with no warning (spec 2)
    if (IsNumeric(a) && IsNumeric(b) && (Family(a) == "real") != (Family(b) == "real")) {
      return Family(a) == "real" ? a : b;
    }
    if (IsNumeric(a) && IsNumeric(b) && Family(a) == Family(b)) {
      return Bits(a) >= Bits(b) ? a : b;
    }
    // unsigned widens to a larger signed type
    if (Family(a) == "unsigned" && Family(b) == "signed" && Bits(a) < Bits(b)) {
      return b;
    }
    if (Family(b) == "unsigned" && Family(a) == "signed" && Bits(b) < Bits(a)) {
      return a;
    }
    // signed with an unsigned as wide or wider (i32 - u64): a signed type that holds every value of both; only the result converts,
    // to the type it goes to (spec 3.5.1)
    if (IsInt(a) && IsInt(b) && Family(a) != Family(b)) {
      int bits = 2 * Bits(Family(a) == "unsigned" ? a : b);
      return bits <= 64 ? "i" + bits : WideInt;
    }
    throw new CompileException($"cannot apply '{op}' to {a} and {b}; use a cast", at.Line);
  }

  Expr CastExpr(Expr e, string to, Node n) {
    if (UserDataCast(e, to, n) is Expr userData) {
      return userData;   // (addr)obj, (T)a: an object given to C as user data (spec 22)
    }
    if (IsPointer(to) || IsPointer(e.Type)) {
      return e.Type == "null" ? new Expr(Convert(e, to, n), to) : PointerCast(e, to, n);   // (*i16)p (spec 12.1)
    }
    if (e.Type == to) {
      return e;
    }
    if (IsSetValue(e.Type) && !IsSetValue(to) && SetReadable(to)) {
      return SetValueRead(e, to, n, true);   // (i32)k (spec 11.3.6.1)
    }
    if (e.Type == "null") {
      return new Expr(Convert(e, to, n), to);
    }
    if (IsHandle(to)) {
      return HandleCast(e, to, n);   // (VkSurfaceKHR)n: a handle from the value it is made of, in unsafe code (spec 22)
    }
    // null stays null: (i32)maybe gives an i32?
    if (IsNullable(to)) {
      string toBase = BaseOf(to);
      if (IsNullable(e.Type)) {
        return LiftUnary(e, value => CastExpr(value, toBase, n));
      }
      var inner = CastExpr(e, toBase, n);
      return new Expr(Convert(inner, to, n), to);
    }
    if (IsNullable(e.Type)) {
      return LiftUnary(e, value => CastExpr(value, to, n));
    }
    if (to == "time" && IsInt(e.Type)) {
      return CastToTime(e, n);
    }
    if (enums.TryGetValue(to, out var target)) {
      var inner = CastExpr(e, target.ValueType, n);
      // a bitfield never holds undefined bits
      return new Expr(target.Bitfield ? $"(({CType(to)})({inner.Code} & {IntConstCode(target.Mask, target.ValueType)}))" : inner.Code, to);
    }
    if (enums.TryGetValue(e.Type, out var source)) {
      return CastExpr(new Expr(e.Code, source.ValueType), to, n);
    }
    if (IsTuple(to) || IsTuple(e.Type)) {
      if (IsTuple(to) && IsTuple(e.Type) && Assignable(to, e.Type)) {
        return new Expr(Convert(e, to, n), to);
      }
      throw Error($"cannot cast {e.Type} to {to}", n);
    }
    if (to == "string") {
      return new Expr(StrOf(e, n), "string");
    }
    if (to == "bool") {
      return new Expr(BoolOf(e, n), "bool");
    }
    if (IsInt(to)) {
      string src = SignedTypes.Contains(e.Type) ? $"_i((int64_t)({e.Code}))"
        : e.Type == WideInt ? $"_w((df_i128)({e.Code}))"   // a calculation between i64 and u64 (spec 3.5.1)
        : e.Type is "date" or "time" ? $"_i((int64_t)({e.Code}))"
        : UnsignedTypes.Contains(e.Type) || e.Type is "char" ? $"_u((uint64_t)({e.Code}))"
        : RealTypes.Contains(e.Type) ? $"_r((double)({e.Code}))"
        : e.Type == "bool" ? $"_u((uint64_t)({e.Code}))"
        : throw Error($"cannot cast {e.Type} to {to}", n);
      if (SilentCaught(StandardExceptions["OutOfRangeCastException"])) {
        // a catch of this function handles a value that does not fit: it is raised (the cast still saturates)
        return new Expr(SilentCall($"df_satc_{to}{src}", to, "OutOfRangeCastException", n), to);
      }
      return new Expr($"df_sat_{to}{src}", to);
    }
    if (RealTypes.Contains(to)) {
      if (!IsNumeric(e.Type) && e.Type != WideInt) {
        throw Error($"cannot cast {e.Type} to {to}", n);
      }
      return new Expr($"(({CType(to)})({e.Code}))", to);
    }
    if (to == "char" && IsInt(e.Type)) {
      return new Expr($"((uint32_t)({e.Code}))", "char");
    }
    throw Error($"cannot cast {e.Type} to {to}", n);
  }

  // [type]x: same bits, low bits kept or zero-extended
  Expr Transmute(Node n, Scope scope) {
    string to = ResolveType(n.Children[0]);
    var e = ExprOf(n.Children[1], scope);
    if (PointerTransmute(to, e, n) is Expr pointerBits) {
      return pointerBits;   // [addr]p, [*i32]a (spec 12.1)
    }
    if (IsStructTransmute(to, e.Type)) {
      return StructTransmuteExpr(n, to, e, scope);   // [Whole]pair: the same bytes, another layout (spec 11.1.5.7)
    }
    if (to == "bool") {
      // 0, null, "", NaN and '\0' are false, anything else is true
      return new Expr(BoolOf(e, n), "bool");
    }
    string targetType = to;
    if (enums.TryGetValue(to, out var target)) {
      targetType = target.ValueType;
    }
    string sourceType = enums.TryGetValue(e.Type, out var source) ? source.ValueType : e.Type;
    // a lapse is its raw 64 bits, value * 8 + code (spec 3.4): it transmutes to and from the integers like an i64
    bool fromInt = IsInt(sourceType) || sourceType is "char" or "bool" or "lapse";
    if (fromInt && (IsInt(targetType) || targetType is "char" or "lapse")) {
      int bits = sourceType is "char" ? 32 : sourceType is "bool" ? 8 : sourceType is "lapse" ? 64 : Bits(sourceType);
      string converted = $"(({CType(targetType)})(uint{bits}_t)({e.Code}))";
      if (enums.TryGetValue(to, out var bitfield) && bitfield.Bitfield) {
        converted = $"(({CType(targetType)})({converted} & {IntConstCode(bitfield.Mask, bitfield.ValueType)}))";
      }
      return new Expr(converted, to);
    }
    if (fromInt && targetType == "bool") {
      return new Expr($"(({e.Code}) != 0)", "bool");
    }
    throw Error($"transmute from {e.Type} to {to} is not supported yet", n);
  }

  // ---------------------------------------------------------------- calls and members

  // a.b.c → "a.b.c" with the first segment resolved through aliases
  string? Path(Node n) {
    if (n.Kind == "GenericRef") {
      return GenericRefClass(n);   // Stack<i32>.create(): the copy of the generic class
    }
    if (n.Kind == "Name") {
      if (nameAliases.TryGetValue(n.Text!, n, out var name)) {
        return name;
      }
      return typeAliases.TryGetValue(n.Text!, n, out var type) && IsEnum(type) ? type : n.Text;
    }
    if (n.Kind == "Member") {
      var p = Path(n.Children[0]);
      if (p == "String" && n.Text == "StringEncoding") {
        return "StringEncoding";   // String.StringEncoding.UTF16
      }
      if (p == "Root.IO" && IsEnum(n.Text!)) {
        return n.Text;             // fs.StreamOpenMode.OpenExisting with alias Root.IO as fs
      }
      return p == null ? null : p + "." + n.Text;
    }
    return null;
  }

  Expr Call(Node n, Scope scope) {
    var callee = n.Children[0];
    var args = n.Children[1].Children;
    if (EventDataMember(n, scope) is Expr propagation) {
      return propagation;   // data.setProcessed(), data.stopPropagation() (spec 20.4.5)
    }
    if (EventSend(n, scope) is Expr sent) {
      return sent;   // ev.send(data) (spec 20.4)
    }
    if (EventMaker(n, scope) is Expr eventMade) {
      return eventMade;   // Event.register(...), Event(name) (spec 20.4.3)
    }
    CheckPromiseMaker(n);   // promise<T>(...) only in the library (spec 20.18, CodeGen.Promises.cs)
    if (PromiseSourceCall(n, scope) is Expr promised) {
      return promised;   // source.fire(value), source.fail(ex) (spec 20.18.1, CodeGen.Promises.cs)
    }
    if (TokenMaker(n, scope) is Expr token) {
      return token;   // Token.register(name), Token(name) (spec 20.3.2, CodeGen.Signals.cs)
    }
    if (RunnableSignalCall(n, scope) is Expr signalled) {
      return signalled;   // t.signal(s) (spec 20.3.1, CodeGen.Signals.cs)
    }
    if (SignalGroupCreate(n, scope) is Expr group) {
      return group;   // Signal.group(...) (spec 20.3, CodeGen.Signals.cs)
    }
    if (TaskCreate(n, scope) is Expr task) {
      return task;   // Task(MyTask, ...) (spec 20.1, CodeGen.Tasks.cs)
    }
    if (ThreadCreate(n, scope) is Expr thread) {
      return thread;   // Thread(runThis, ...) (spec 20.1, CodeGen.Threads.cs)
    }
    if (PersistentsCall(n, scope) is Expr release) {
      return release;   // persistents.release(id) (spec 12.1)
    }
    if (PointerToCall(n, scope) is Expr pointerTo) {
      return pointerTo;   // pointer.to(x), pointer.to(&x) (spec 12.1)
    }
    if (PointerMethodCall(n, scope) is Expr pointerMethod) {
      return pointerMethod;   // p.add(1), p.getOffset() ... (spec 12.1)
    }
    if (AlignmentCall(n, scope) is Expr alignment) {
      return alignment;   // Root.Alignment.isAligned(p) ... (spec 12.2)
    }
    if (callee.Kind == "GenericRef") {
      if (callee.Children[0] is { Kind: "Member", Text: "map" } mapping && callee.Children.Count == 2) {
        // c.map<U>(f) (spec 6.6)
        var mapped = ExprOf(mapping.Children[0], scope);
        if (IndexCollectionElem(mapped.Type) != null) {
          CheckReadOnlyCall(mapping.Children[0], mapped, "map", scope, n);
          return FunctionalCall(mapped, "map", args, callee.Children[1], scope, n);
        }
      }
      if (callee.Children[0] is { Kind: "Member", Text: "transformTo" } transform) {
        if (ExprOf(transform.Children[0], scope) is var source && (IsVec(source.Type) || IsList(source.Type))) {
          CheckCountedItemsMember(ObjInfo(source.Type), "transformTo", n);   // spec 12.7
        }
        return TransformTo(transform.Children[0], callee.Children.Skip(1).ToList(), args, scope, n);
      }
      var typeArgs = callee.Children.Skip(1).ToList();
      if (callee.Children[0] is { Kind: "Member" } staticRef && staticRef.Children[0] is { Kind: "Name" } owner && scope.Find(owner.Text!) == null
          && classes.TryGetValue(owner.Text!, out var ownerClass)) {
        // Util.pick<i32>(a, b): the copy of a static generic method for the types written (spec 11.3.1.1)
        return MethodCall(ownerClass, staticRef.Text!, null, false, args, scope, n, typeArgs);
      }
      if (callee.Children[0] is { Kind: "Member" } structStaticRef && structStaticRef.Children[0] is { Kind: "Name" } structOwner
          && scope.Find(structOwner.Text!) == null && structs.TryGetValue(structOwner.Text!, out var ownerStruct)) {
        return StructStaticCall(ownerStruct, structStaticRef.Text!, args, scope, n, typeArgs);   // Vec.make<i32>(...) (spec 11.3.1.1)
      }
      if (callee.Children[0] is { Kind: "Member" } structMethodRef && StructMethodCall(structMethodRef, args, scope, n, typeArgs) is Expr structGeneric) {
        return structGeneric;   // v.scaled<i32>(3) (spec 11.3.1.1)
      }
      if (callee.Children[0] is { Kind: "Member" } methodRef && ExprOf(methodRef.Children[0], scope) is var receiver && IsClass(receiver.Type)) {
        // obj.addSize<i32>(5): the copy of the generic method for the types written (spec 11.3.1)
        return MethodCall(ObjInfo(receiver.Type), methodRef.Text!, TempObject(receiver).Code, false, args, scope, n, typeArgs);
      }
      if (callee.Children[0] is { Kind: "Name" } bareRef && currentClass != null && GenericMethodOf(currentClass, bareRef.Text!) != null && scope.Find("this") != null) {
        // addSize<i32>(5) inside the class: this.addSize<i32>(5)
        var self = ExprOf(Synthetic("Name", n, "this"), scope);
        return MethodCall(ObjInfo(self.Type), bareRef.Text!, self.Code, false, args, scope, n, typeArgs);
      }
      if (callee.Children[0] is not { Kind: "Name" } genericName) {
        throw NotSupported("Generics", callee);
      }
      if (genericFuns.TryGetValue(genericName.Text!, out var explicitFun)) {
        return UserCall(InstantiateForCall(explicitFun, callee.Children.Skip(1).ToList(), args, scope, n), args, scope, n);
      }
      if (GenericRefClass(callee, args, scope) is string instanceName) {
        // Stack<i32>(args): the constructor of the copy
        return Call(Synthetic("Call", n).Add(Synthetic("Name", n, instanceName)).Add(n.Children[1]), scope);
      }
      throw Error($"'{genericName.Text}' is not a generic function or class"
        + (callee.Text == "ambiguous" ? $": a<b>(c) is read as a generic call; for comparisons write ({genericName.Text} < ...) > (...)" : ""), callee);
    }
    if (callee.Kind == "SafeMember") {
      return SafeAccess(callee, n, scope);
    }
    // Pair(1, 2): a generic struct with its type arguments inferred from the values of its fields (spec 11.1.5, 11.3.5)
    if (callee.Kind == "Name" && scope.Find(callee.Text!) == null && genericClasses.TryGetValue(callee.Text!, out var structTemplate)
        && structTemplate.Node.Kind == "Struct") {
      string copy = ClassInstanceName(structTemplate, InferStructTypeArgs(structTemplate, args, scope, n), n);
      return StructCreate(structs[copy], args, scope, n);
    }
    // Box(5): a generic class with its type arguments inferred from the arguments of its primary constructor (spec 11.3.5)
    if (callee.Kind == "Name" && scope.Find(callee.Text!) == null && genericClasses.TryGetValue(callee.Text!, out var classTemplate)
        && classTemplate.Node.Kind == "Class" && !classTemplate.HasPlaceholders) {
      string copy = ClassInstanceName(classTemplate, InferClassTypeArgs(classTemplate, args, scope, n), n);
      return Call(Synthetic("Call", n).Add(Synthetic("Name", n, copy)).Add(n.Children[1]), scope);
    }
    // Vec3(x: 2.0), Vec3(1.0, 2.0, 3.0): a new struct (spec 11.1.5.1)
    if (callee.Kind == "Name" && structs.TryGetValue(callee.Text!, out var created) && scope.Find(callee.Text!) == null) {
      return StructCreate(created, args, scope, n);
    }
    if (TryFnValueCall(callee, args, scope, n) is Expr fnCall) {
      return fnCall;   // f(3), (i32 a) { ... }(42) (spec 13.3)
    }

    // parent.name(): the parent's version of an overridden function
    if (callee.Kind == "Member" && callee.Children[0] is { Kind: "Name", Text: "parent" } && scope.Find("parent") == null) {
      return ParentCall(callee.Text!, args, scope, n);
    }

    // TraitName.name(): the trait's own function, inside a class that implements it
    if (callee.Kind == "Member" && callee.Children[0] is { Kind: "Name" } traitName && scope.Find(traitName.Text!) == null && scope.Find("this") is VarInfo selfVar
        && (traits.TryGetValue(traitName.Text!, out var qualified)
          || classes.TryGetValue(selfVar.Type, out var selfOwner) && QualifiedTrait(selfOwner, traitName.Text!, traitName) is ClassInfo copyTrait && (qualified = copyTrait) != null)) {
      return TraitDirectCall(qualified, callee.Text!, args, scope, n);
    }

    // s.clear() and s.shrink(): in place on a string variable, field or item
    if (StrInPlaceCall(n, scope) is string inPlace) {
      return new Expr(inPlace, "void");
    }

    // x.toStr() and x.toStr(format)
    if (callee.Kind == "Member" && callee.Text == "toStr" && args.Count <= 1) {
      var value = ExprOf(callee.Children[0], scope);
      return args.Count == 0 ? new Expr(StrOf(value, n), "string", value.Type != "string" || value.Fresh) : FormatCall(value, args, scope, n);
    }

    // x.get_hash() of a class without an override: the default of Root.Class, as x.hash (CodeGen.Hash.cs)
    if (callee is { Kind: "Member", Text: "get_hash" } && args.Count == 0) {
      var hashed = ExprOf(callee.Children[0], scope);
      if (classes.TryGetValue(hashed.Type, out var hashedClass) && HashOverride(hashedClass) == null) {
        return HashOf(hashed, n);
      }
    }

    // m.keys.has(k), m.values.has(v): the map itself, no view object (CodeGen.Map.cs)
    if (callee.Kind == "Member" && callee.Text == "has" && MapViewOf(callee.Children[0], scope) is (Expr viewMap, bool viewKeys)) {
      return ObjectCall(viewMap, viewKeys ? "hasKey" : "has", args, scope, n) ?? throw Error("no has", n);
    }

    // Vec2.dot(a, b): a static function of a struct (spec 11.1.5.2)
    if (callee is { Kind: "Member" } && callee.Children[0] is { Kind: "Name" } structName && structs.TryGetValue(structName.Text!, out var staticOwner)
        && scope.Find(structName.Text!) == null) {
      return StructStaticCall(staticOwner, callee.Text!, args, scope, n);
    }
    // s.len(): a method of a struct (spec 11.1.5.2)
    if (callee.Kind == "Member" && StructMethodCall(callee, args, scope, n) is Expr structCall) {
      return structCall;
    }
    // a function of a value: "text".Trim(), c.IsDigit(), d.addDays(1), numbers.has(3)
    if (callee.Kind == "Member" && IsValueReceiver(callee.Children[0], scope)) {
      var receiver = ExprOf(callee.Children[0], scope);
      if (IsStruct(receiver.Type)) {
        // f.twice().get(), Colors.Red.toHtml(): a struct that only its type shows (spec 11.1.5.2)
        return (Expr)StructMethodCall(callee, args, scope, n, null, receiver)!;
      }
      if (IsCountedType(receiver.Type)) {
        string countedClass = CountedBase(receiver.Type);
        if (callee.Children[0].Kind != "Call" || LibraryCode) {
          throw Error($"this call gives a counted {countedClass}: keep it in a counted variable (@{countedClass} x = ...) to use it (spec 12.7)", n);
        }
        // make().bark(): the usage lives for the statement; without a variable there is no lock, so only what reads (spec 12.7)
        var direct = IsClass(countedClass) ? LookupMethods(ObjInfo(countedClass), callee.Text!) : new List<FunSig>();
        if (direct.Count > 0 && !direct.All(f => f.IsUnrestricted || f.IsStatic) && callee.Text != "getIterator") {
          throw Error($"'{callee.Text}' is not unrestricted: a counted {countedClass} used directly from a call is read-only; keep it in a counted variable "
            + $"(&@{countedClass} x = ...) to call it{DefinedAt(direct, callee.Text!)} (spec 12.7)", n);
        }
        receiver = CountedResultUse(receiver);
      }
      CheckReadOnlyCall(callee.Children[0], receiver, callee.Text!, scope, n);
      CheckUnrestrictedValueCall(callee.Children[0], receiver, callee.Text!, scope, n);   // spec 1.6.2
      var called = UnboxTupleResult(TryReceiverCall(receiver, callee.Text!, args, scope, n)
        ?? throw Error($"{receiver.Type} has no function '{callee.Text}'", n));   // it.next() of an iterator of counted objects (spec 12.7)
      // a method that is not unrestricted, called through a &@T, needs its lock (spec 12.7)
      return MethodNeedsLock(receiver, callee.Text!) && WriteLockCheck(callee, scope) is string check ? called with { Code = $"({{ {check}{called.Code}; }})" } : called;
    }

    string? path = Path(callee);
    if (path != null && scope.Find(path.Split('.')[0]) == null) {
      if (path == "string" && callee.Kind == "Name") {
        return StringFromAddr(args, scope, n);   // string(addr), string(->addr) (spec 4.4.6)
      }
      if (path == "Root.Console.setColors") {
        return SetColorsCall(args, scope, n);   // stdlib 2
      }
      if (path == "Root.Random.shuffle") {
        return ShuffleCall(args, scope, n);
      }
      if (path.EndsWith(".tryParse") && TryParseCall(path, args, scope, n) is Expr tried) {
        return tried;
      }
      if (path == "Root.Time.wait") {
        // Root.Time.wait(250): the same call as wait 250, a checkpoint (spec 20.8)
        if (args.Count != 1 || args[0].Kind == "Named") {
          throw Error("Root.Time.wait takes the time to wait: Root.Time.wait(250) (spec 20.8)", n);
        }
        var timed = ExprOf(args[0], scope);
        if (!IsNumeric(timed.Type) && timed.Type != "lapse") {
          throw Error($"Root.Time.wait takes a number of milliseconds or a lapse, not {DisplayName(timed.Type)} (spec 20.8)", args[0]);
        }
        return TaskWait(Synthetic("Wait", n).Add(args[0]), scope);
      }
      if (Stdlib.TryGetValue(path, out var stdOverloads)) {
        return StdCall(path, stdOverloads, args, scope, n);
      }
      if (callee.Kind == "Member" && LibraryStaticPath(path) is string library && StaticCall(library, args, scope, n) is Expr libraryCall) {
        return libraryCall;
      }
      if (callee.Kind == "Name" && !callee.Qualified && BareMethodCall(callee.Text!, args, scope, n) is Expr bare) {
        return bare;
      }
      if (callee.Kind == "Member" && StaticCall(path, args, scope, n) is Expr staticCall) {
        return staticCall;
      }
      if (callee.Kind == "Name" && genericFuns.TryGetValue(path, out var inferredFun)) {
        return UserCall(InstantiateForCall(inferredFun, new List<Node>(), args, scope, n), args, scope, n);
      }
      // Root.IO.File("x"), fs.File("x") with alias Root.IO as fs: the constructor of the library class, as the type is written
      if (callee.Kind == "Member" && StripLibraryQualifier(path, n.Line) is string ownName && ownName != path && classes.ContainsKey(ownName)
          && funs.TryGetValue(ownName, out var libraryCtors) && libraryCtors.Count > 0) {
        return UserCall(ResolveOverload(libraryCtors, args, scope, n), args, scope, n);
      }
      bool enumMethod = callee.Kind == "Member" && IsEnum(path.Split('.')[0]);
      if ((callee.Kind == "Name" || enumMethod) && funs.TryGetValue(path, out var overloads)) {
        if (overloads.Count == 0 && classes.TryGetValue(path, out var closed)) {
          // a class of a compiled library whose constructors are all internal or private: its interface lists none (spec 15.8, 1.6.1)
          throw Error($"{DisplayName(closed.Name)} has no constructor the program can call: its constructors are internal or private to its library", n);
        }
        return UserCall(ResolveOverload(overloads, args, scope, n), args, scope, n);
      }
      // inside an enum method, sibling methods without the enum name
      if (callee.Kind == "Name" && currentEnum != null && funs.TryGetValue(currentEnum + "." + path, out var siblings)) {
        return UserCall(ResolveOverload(siblings, args, scope, n), args, scope, n);
      }
    }
    // log(...) where the stdlib has Root.Console.log: the member is reached through its class (spec 16.2)
    string? member = path != null && !path.Contains('.') ? StdlibPaths().Where(full => full.EndsWith("." + path) && full.Count(c => c == '.') == 2).OrderBy(full => full).FirstOrDefault() : null;
    if (path != null && (funs.Keys.Any(key => key == "__n_" + path || key.EndsWith(".__n_" + path)) || HiddenNatives.Contains(path.Split('.')[^1]))) {
      throw Error($"'{path}' is a native of a .dfbind: only the code on the right of a -> mapping calls it (spec 22)", n);
    }
    if (path != null && OtherTargetNames.TryGetValue(path.Split('.')[^1], out var otherTargets)) {
      throw Error($"'{path}' has no definition for this target in its .dfbind, only for {otherTargets} (spec 22)", n);
    }
    if (path != null && path.Contains('.') && UnimportedLibraryNamespaces.FirstOrDefault(ns => path.ToLowerInvariant().StartsWith(ns + ".")) is string libraryNs) {
      throw Error($"unknown namespace '{libraryNs}': if it is the namespace of a library, import the library first: import lib <name> (spec 16)", n);
    }
    throw Error($"unknown function '{path ?? callee.Kind}'" + (member != null ? $": the standard library has {member}, written {member[5..]} with import Root or import {member[..member.LastIndexOf('.')]}" : ""), n);
  }

  // positional arguments in order, named ones anywhere, defaults for the rest
  // a plain parameter of an object, a collection or an array lends it read-only (spec 13.1, 1.6.2); not the parent reference of a
  // constructor, which keeps its own rule (12.5)
  bool PlainLend(ParamSig p) => p.Ref == 1 && IsClass(p.Type)
    || p.Ref == 0 && !p.IsGift && !p.IsWeak && !p.IsParent && (IsClass(p.Type) || IsArr(p.Type));

  // the index of a method of the collections the compiler writes (insert, removeAt, takeAt ... of vec and list): converted as the
  // index of [i], so a negative value or one of a mixed calculation in 128 bits is outside every collection and the method raises
  // IndexOutOfRangeException, instead of saturating to 0 (spec 6.6). Not StringIterator.moveTo, which goes to the end (spec 4.6)
  string? BuiltinIndexArg(FunSig f, ParamSig param, Node arg, Scope scope) {
    if (param.Name != "index" || f.Node.Line < LibraryLine || f.Class == null || f.Class.Name == "StringIterator" || !IsInt(param.Type)) {
      return null;
    }
    var value = ExprOf(arg, scope, param.Type);
    return IntLike(value.Type) ? IndexValue(value, arg) : null;
  }

  Expr UserCall(FunSig f, List<Node> args, Scope scope, Node at, string? self = null) {
    if (CVariadicCall(f, args, scope, at, self) is Expr shaped) {
      return shaped;   // printf(format, name, 42): the copy for the types of the extra arguments (spec 22)
    }
    CheckUnsafeClassUse(f.Class, at);   // spec 12.1
    if (f.IsExtern && IsPointer(f.Ret)) {
      CheckUnsafeCPointer($"'{f.Name}' returns a pointer from C", at);   // pointers from outside are always unsafe (spec 12.1)
    }
    if (f.IsCtor && f.Visibility == Vis.Private && currentClass != f.Class && !LibraryCode) {
      // a private constructor (spec 11.1.1): only the code of its class calls it, its static functions included
      throw Error($"this constructor of {DisplayName(f.Class!.Name)} is private: only the code of {DisplayName(f.Class.Name)} can call it", at);
    }
    if (f.IsCtor && f.Visibility is Vis.Internal or Vis.Atrium) {
      CheckAccess(f.Visibility, f.Class!, $"{DisplayName(f.Class!.Name)}({string.Join(", ", f.Params.Select(p => DisplayName(p.Type)))})", at);   // internal (spec 1.6.1): its namespace only
    }
    var (slots, problem) = MapArgs(f, args);
    if (slots == null) {
      throw Error(problem!, at);
    }
    var codes = new List<string>();
    var given = new List<Node?>();
    for (int index = 0; index < f.Params.Count; index++) {
      var param = f.Params[index];
      Node arg = slots[index] ?? param.Default!;
      given.Add(arg);
      if (VariadicLend(param, arg, scope) is string lent) {
        codes.Add(lent);   // an arr, a vec or a view given alone to T name... (spec 13.4)
        continue;
      }
      codes.Add(ArgCode(param, arg, scope, f, index));
      CheckStoredFunction(f, param, arg, scope);   // after the value: a lambda says whether it borrows once it is compiled
    }
    codes = ArgsInOrder(given, codes, out string prefix);
    if (self != null) {
      codes.Insert(0, self);   // a method of a struct: the address of the struct (spec 11.1.5.2)
    }
    string call = $"{f.CName}({string.Join(", ", codes)})";
    return ArgsFirst(new Expr(UserCallCode(f, call), f.Ret, IsClass(f.Ret) && (f.IsCtor || f.ReturnsOwned) || StructHoldsObjects(f.Ret) || SetOwns(f.Ret)), prefix);
  }

  Expr MemberValue(Node n, Scope scope) {
    CheckTaskFieldAccess(n, scope);   // t.count on a Task: never through the handle (spec 20.1, CodeGen.Tasks.cs)
    string? path = Path(n);
    if (path != null && scope.Find(path.Split('.')[0]) == null) {
      string name = path[(path.LastIndexOf('.') + 1)..];
      if (path.StartsWith("Root.Console.Color.") && path.Split('.').Length == 4 && enums.ContainsKey("ConsoleColor")) {
        return EnumEntryExpr("ConsoleColor", name) ?? throw Error($"Console.Color has no colour '{name}'", n);   // stdlib 2
      }
      if (path.StartsWith("Root.Console.") && ConsoleKeys.TryGetValue(name, out int keyCode)) {
        return new Expr($"((uint32_t){keyCode}u)", "char");   // Console.KEY_LEFT ... (stdlib 2)
      }
      if (AlignmentValue(path) is Expr alignmentValue) {
        return alignmentValue;   // Root.Alignment.arch, Root.Alignment.cache (spec 12.2)
      }
      if (path.StartsWith("Root.Math.") && MathConsts.TryGetValue(name, out var v)) {
        return new Expr($"({v})", "r64");
      }
      if (path.StartsWith("Root.Math32.") && MathConsts.TryGetValue(name, out var v32)) {
        return new Expr($"({v32}f)", "r32");
      }
      string[] parts = SplitMemberPath(path, n.Text);
      if (parts.Length == 2 && parts[1] == "hash" && IsKnownType(parts[0]) && !(classes.TryGetValue(parts[0], out var hashOwner) && FindField(hashOwner, "hash") != null)) {
        return TypeHash(Normalize(parts[0]));   // i32.hash, Dog.hash: the hash of the type (spec 6.2.1)
      }
      if (parts.Length == 2 && classes.TryGetValue(parts[0], out var staticOwner)) {
        return StaticField(staticOwner, parts[1], n, scope);
      }
      if (parts.Length == 2 && parts[1] == "sizeof" && structs.ContainsKey(parts[0])) {
        return StructSizeof(parts[0]);   // Vec2.sizeof (spec 11.1.5.6)
      }
      if (parts.Length == 2 && IsEnum(parts[0])) {
        return EnumEntryExpr(parts[0], parts[1]) ?? throw Error($"'{parts[0]}' has no entry '{parts[1]}'", n);
      }
    }
    if (n.Text == "len" && MapViewOf(n.Children[0], scope) is (Expr viewMap, _)) {
      return MapLen(viewMap);   // m.keys.len: the map itself, no view object (CodeGen.Map.cs)
    }
    var obj = TempStruct(TempTuple(TempObject(ExprOf(n.Children[0], scope)), n.Children[0]));   // Dog("a").name, f().0: the new value ends with the statement
    if (IsCountedType(obj.Type) && n.Children[0].Kind == "Call" && !LibraryCode) {
      obj = CountedResultUse(obj);   // make().name: the usage lives for the statement (spec 12.7)
    }
    if (IsStruct(obj.Type)) {
      return StructMember(obj, n);   // s.x (spec 11.1.5)
    }
    if (n.Text == "hash") {
      return HashOf(obj, n);   // every type has it, the nullable ones too (CodeGen.Hash.cs)
    }
    if (IsNullable(obj.Type)) {
      throw Error($"'{n.Text}': the {obj.Type} may be null; use '?.'", n);
    }
    if (IsTuple(obj.Type)) {
      int index = TupleFieldIndex(obj.Type, n.Text!, n);
      string partType = TupleElems(obj.Type)[index].Type;
      if (IsCountedType(partType) && !LibraryCode) {
        // t.pet of a (@Dog pet, i32) tuple: its object, or the value of its cell (spec 3.2, 12.7)
        string plain = CountedBase(partType);
        return IsCountedValueType(plain)
          ? new Expr(CellRead($"({obj.Code}).e{index}", plain), plain)
          : new Expr($"DF_RC_OBJ({CType(plain)}, ({obj.Code}).e{index})", plain);
      }
      if (IsValueLend(partType)) {
        return new Expr($"(*({obj.Code}).e{index})", partType[1..]);   // t.value of a (&T value, bool) tuple: the place it borrows (spec 3.2)
      }
      if (IsWeakType(partType) && !LibraryCode && !typingOnly) {
        throw Error($"'{SourceText(n)}' is a weak reference: copy it into a weak variable ({(IsWritablePart(partType) ? "&%" : "%")}{DisplayName(partType[1..])} w = {SourceText(n)}) and use that through enforce (spec 12.7)", n);
      }
      return new Expr($"({obj.Code}).e{index}", partType);
    }
    if (obj.Type == "Exception") {
      return ExceptionMember(obj, n.Text!, n);
    }
    if ((IsVec(obj.Type) || IsList(obj.Type)) && n.Text == "sizeof") {
      return CollectionSizeof(obj);
    }
    if ((IsMap(obj.Type) || IsSet(obj.Type)) && n.Text == "sizeof") {
      return MapSizeof(obj);
    }
    if (IsClass(obj.Type)) {
      // a read-only property of a library class: x.size calls its get_size()
      var owner = ObjInfo(obj.Type);
      // (a private field of the same name does not hide the property from outside the class: readMode of a stream)
      var named = FindField(owner, n.Text!);
      bool reachable = named != null && (named.Visibility != Vis.Private
        || (currentClass != null && (currentClass == named.Owner || IsSubclass(currentClass.Name, named.Owner.Name))));
      if (!reachable && LookupMethods(owner, "get_" + n.Text).Count > 0) {
        var got = ObjectCall(obj, "get_" + n.Text, new List<Node>(), scope, n) ?? throw Error("no property", n);
        // f.name: a function gives a string of its own (a field it returns is copied), so the reader owns it (StrNodeFresh)
        return got.Type == "string" ? got with { Code = GivenGetterMark + got.Code, Fresh = true } : got;
      }
      if (TraitView(obj, n.Text!, n) is Expr view) {
        return view;
      }
      if (named is { HasAccessors: true }) {
        return PropertyGet(obj, named, scope, n);
      }
      CheckWeakFieldRead(named, n);
      return ObjectField(obj, n.Text!, n);   // x.field
    }
    if (obj.Type == "string" && n.Text == "len") {
      return new Expr($"df_str_chars({StrRead(obj)})", "u64");
    }
    if (obj.Type == "string1k" && n.Text is "len" or "sizeof") {
      return n.Text == "len" ? new Expr($"df_s1k_len({obj.Code})", "u64") : new Expr("((uint64_t)1024)", "u64");   // spec 4.5
    }
    if (IsArr(obj.Type) && n.Text == "len") {
      return new Expr($"(({obj.Code}).len)", NativeUns);
    }
    if (DateTimeProperty(obj, n.Text!, n) is Expr property) {
      return property;
    }
    if (obj.Type == "string" && n.Text == "sizeof") {
      return new Expr($"df_str_len({StrRead(obj)})", "u64");
    }
    if (IsArr(obj.Type) && n.Text == "sizeof") {
      return CollectionSizeof(obj);
    }
    if (n.Text == "sizeof" && (IsInt(obj.Type) || obj.Type is "r32" or "r64" or "bool" or "char" || IsEnum(obj.Type))) {
      // the bytes of a native value (spec 6.6): its C size; the value itself is not read
      return new Expr($"((uint64_t)sizeof({CType(obj.Type)}))", "u64");
    }
    throw Error($"member '{n.Text}' of {obj.Type} is not supported yet", n);
  }
}
