using System.Text;
using System.Text.RegularExpressions;
using dfparser;

namespace dfcompiler;

// The interface of a compiled Dflat library (.dfi, spec 15.8): what a program needs to use the binary of the library, for the compiler only.
// It starts with the DFI block (the compiler that built it, the library, its namespace, the runtime chunks and the stdlib parts it needs),
// then the public declarations in Dflat, each with the C symbol it maps to (-> as in a .dflib, spec 22) and "error" when the function
// returns an error part, then "taskunsafe" when it uses (at any depth) top-level variables or static fields that the code of a task cannot
// see (spec 20.12). A class gives its record, then its C layout for the target it was built for (layout-<target>: { ... }), then its
// public members. Example:
//
//   DFI {
//    compiler: 0.0.173alpha
//    library: counters
//    namespace: libs.fun.counters
//    runtime: text,io
//    stdlib: File
//   }
//   namespace libs.fun.counters
//   class Sequence -> df_cls_libs__fun__counters__Sequence {
//     layout-win-x64: { const df_class* cls; int32_t m_next; }
//     public fun i32 take() -> f_Sequence_take
//   }
//   public global Sequence Numbers -> gl_Numbers lock 0
//   public fun i32 nextNumber() -> f_nextNumber error
public sealed partial class CodeGen {
  // the library whose interface this compilation writes (null: none); the text it wrote (point 5 of step 2 makes this the library build)
  public static string? InterfaceLibrary { get; set; }
  public static string? InterfaceNamespace { get; set; }
  public static string TargetName { get; set; } = "win-x64";
  public static string? InterfaceText { get; private set; }

  // a library build (spec 15.8, 19): the name of the library; its C has no main, its public symbols are exported with its name
  public static string? LibraryBuild { get; set; }

  // the C symbol a program uses for a public function of the library being built: an exported wrapper of the function
  string ExportName(FunSig f) => LibraryBuild == null ? f.CName
    : f.CName.StartsWith("f_") ? $"f_{LibraryBuild}_{f.CName["f_".Length..]}" : $"f_{LibraryBuild}_{f.CName}";   // a 1 to 1 native of a binding: its C name

  // the lines a build adds to the DFLIB block (spec 15.8, 22): requires:, and for a binding its binpath and LibName lines
  public static List<string> InterfaceHeaderLines { get; } = new();

  // the classes the interface writes only because a field it writes has them (not public, named by no public declaration): written
  // internal, so the program holds them through those fields and never names them (spec 1.6.1, 15.8)
  readonly HashSet<string> fieldOnlyClasses = new();

  // the public items of a library: the functions outside the classes, the classes (public, or named by a public declaration) with
  // their public methods, the public globals and the public variables
  (List<FunSig> TopFuns, List<ClassInfo> Classes, List<FunSig> Methods, List<GlobalInfo> Globals, List<(string Name, string Type, string Library)> Vars)
      InterfaceItems(string library) {
    bool Mine(int line) => SourceMap.LibraryOf(line) == library;
    var topFuns = funs.Values.SelectMany(list => list)
      .Where(f => f.Class == null && f.Struct == null && Mine(f.Node.Line) && ModsOf(f.Node).Any(mod => mod is "public" or "unrestricted") && f.LambdaCtx == null && !f.IsStaticInit
        && f.Name is not ("__libstart" or "__libend") && !f.Name[(f.Name.LastIndexOf('.') + 1)..].StartsWith("__n_")   // not the hidden natives of a binding
        && !(f.IsExtern && f.Params.Any(p => p.Ref == 2 || p.IsWritable || p.IsVariadic))   // nor a native with out parameters: its mappings use it
        && !f.Node.Children.Any(child => child.Kind == "NativeVar"))   // a C variable is written as one (cvar)
      .ToList();
    topFuns.RemoveAll(IsCVariadic);   // a C variadic native or mapping travels as source (VariadicSource): a copy for each shape of its calls
    var publicGlobals = globalOrder.Where(global => global.Library == library && global.IsPublic).ToList();
    var publicVars = libraryVarOrder.Where(variable => variable.Library == library && ModsOf(VarDecl(variable.Name)).Contains("public")).ToList();
    var named = new HashSet<string>();
    void Names(string type) {
      foreach (Match match in Regex.Matches(type, @"[A-Za-z_][A-Za-z0-9_]*")) {
        named.Add(match.Value);
      }
    }
    foreach (var f in topFuns) {
      Names(f.Ret);
      f.Params.ForEach(p => Names(p.Type));
    }
    publicGlobals.ForEach(global => Names(global.Type));
    publicVars.ForEach(variable => Names(variable.Type));
    // the classes of the fields the interface writes (a public field of a class, any field of a trait): a class of the program that
    // implements the trait holds them, so the program needs their record and layout, even when they are not public (spec 15.8)
    var namedByDeclarations = named.ToHashSet();   // the classes the program names through the public declarations: written as before
    List<ClassInfo> classes;
    while (true) {
      classes = classOrder.Where(cls => !cls.IsTrait && Mine(cls.Node.Line) && !IsStdlibClass(cls)
        && (ModsOf(cls.Node).Contains("public") || named.Contains(cls.Name))).ToList();
      var used = classes.SelectMany(AllTraits).ToHashSet();
      var traits = traitOrder.Where(trait => Mine(trait.Node.Line) && !IsStdlibClass(trait)
        && (ModsOf(trait.Node).Contains("public") || used.Contains(trait))).ToList();
      int before = named.Count;
      foreach (var cls in classes) {
        cls.Fields.Where(field => field.Visibility == Vis.Public && !field.Hidden && field.Owner == cls).ToList().ForEach(field => Names(field.Type));
      }
      foreach (var trait in traits) {
        trait.Fields.Where(field => !field.Hidden && !field.IsStatic).ToList().ForEach(field => Names(field.Type));
      }
      if (named.Count == before) {
        break;
      }
    }
    fieldOnlyClasses.Clear();
    fieldOnlyClasses.UnionWith(classes.Where(cls => !ModsOf(cls.Node).Contains("public") && !namedByDeclarations.Contains(cls.Name)).Select(cls => cls.Name));
    // the traits the classes implement are named by them: they are written too (spec 15.8)
    foreach (var cls in classes) {
      foreach (var trait in AllTraits(cls)) {
        named.Add(trait.Name);
      }
    }
    var methods = funs.Values.SelectMany(list => list)
      .Where(f => f.Class != null && classes.Contains(f.Class) && f.Visibility == Vis.Public && !f.IsInit && !f.IsDtor && !f.IsStaticInit && f.LambdaCtx == null && !f.IsAbstract)
      .ToList();
    methods.AddRange(PublicStructMethods(library));   // the methods of the public structs (spec 11.1.5.2, 15.8)
    return (topFuns, classes, methods, publicGlobals, publicVars);
  }

  // a line of the source of the library: its .df files, or the .dfbind of a binding build (a library uses the bindings it imports as built
  // libraries, spec 22: their declarations are in their own interface)
  static bool InLibrarySource(int line, string library) => SourceMap.LibraryOf(line) == library;

  // the public structs of the library and their public methods
  List<StructInfo> PublicStructs(string library) =>
    structs.Values.Where(info => info.Node != null && InLibrarySource(info.Node.Line, library) && ModsOf(info.Node).Contains("public")).ToList();

  List<FunSig> PublicStructMethods(string library) {
    var mine = PublicStructs(library).ToHashSet();
    return funs.Values.SelectMany(list => list).Where(f => f.Struct != null && mine.Contains(f.Struct) && f.Visibility == Vis.Public && f.LambdaCtx == null).ToList();
  }

  // the traits of the library that its interface writes: the public ones and the ones its public classes implement
  List<ClassInfo> InterfaceTraits(string library) {
    var (_, classes, _, _, _) = InterfaceItems(library);
    var used = classes.SelectMany(AllTraits).ToHashSet();
    return traitOrder.Where(trait => InLibrarySource(trait.Node.Line, library) && !IsStdlibClass(trait)
      && (ModsOf(trait.Node).Contains("public") || used.Contains(trait))).ToList();
  }

  // the public fields of a class, a trait or a struct, as Dflat declarations: the markers of counted and weak fields, the fields of a
  // group written as the group (pos { r32 x, r32 y }), a property with its access
  string FieldLines(IEnumerable<FieldInfo> fields, string pad) {
    var sb = new StringBuilder();
    var list = fields.ToList();
    var groupsDone = new HashSet<string>();
    foreach (var field in list) {
      int dot = field.Name.IndexOf('.');
      string mods = $"{(field.IsStatic ? "static " : "")}{(field.IsConst ? "const " : "")}{(field.IsReadOnly ? "readonly " : "")}";
      if (dot > 0) {
        string group = field.Name[..dot];
        if (!groupsDone.Add(group)) {
          continue;
        }
        var groupFields = list.Where(other => other.Name.StartsWith(group + ".")).ToList();
        var members = groupFields.Select(other => $"{FieldType(other)} {other.Name[(dot + 1)..]}{FieldDefault(other)}");
        // fields with accessor blocks (spec 11.1.4.1): the group is written as a property, read and written through the get_ and set_ of
        // each field (pos { r32 x, r32 y } property RW)
        var accessed = groupFields.FirstOrDefault(other => other.HasAccessors);
        string groupAccess = accessed == null ? "" : " property " + (accessed.CanRead ? "R" : "") + (accessed.CanWrite ? "W" : "");
        sb.Append($"{pad}public {mods}{group} {{ {string.Join(", ", members)} }}{groupAccess}\n");
        continue;
      }
      // readonly: the program reads it, only the class writes it (spec 11.1.4); property R / W / RW: a property with accessor blocks,
      // read and written through its exported get_ and set_ (its storage is the class's)
      string access = !field.HasAccessors ? "" : " property " + (field.CanRead ? "R" : "") + (field.CanWrite ? "W" : "");
      sb.Append($"{pad}{(field.Visibility == Vis.Public ? "public" : "internal")} {mods}{FieldType(field)} {field.Name}{(field.HasAccessors ? "" : FieldDefault(field))}{access}{(field.IsStatic ? " -> " + field.CName : "")}\n");
    }
    return sb.ToString();
  }

  // @T, &@T, %T, &%T: the marker of a counted or a weak field (spec 12.7)
  string FieldType(FieldInfo field) =>
    (field.IsCounted ? (field.IsWritable ? "&@" : "@") : field.IsWeak ? (field.IsWritable ? "&%" : "%") : "") + DisplayName(field.Type);

  // the start value of a field, when it is a constant (a struct field: the program builds the value, so it needs it)
  static string FieldDefault(FieldInfo field) => "";   // a class or trait field: its start value is the library's (it runs in its constructor)

  // a library build: the exported symbols (the records, globals and variables of the interface) and the exported wrappers of its
  // public functions, which call the functions of the library (their own names stay inside the library)
  readonly HashSet<string> exportedSymbols = new();

  string LibraryExports() {
    var (topFuns, classes, methods, publicGlobals, publicVars) = InterfaceItems(LibraryBuild!);
    classes.ForEach(cls => exportedSymbols.Add(cls.Descriptor));
    InterfaceTraits(LibraryBuild!).ForEach(trait => exportedSymbols.Add(trait.TraitSymbol));   // the program uses the descriptor of the library
    classes.Where(cls => cls.IsException).ToList().ForEach(cls => exportedSymbols.Add(cls.ExcDescriptor));   // a program catches them (spec 15.8)
    publicGlobals.ForEach(global => exportedSymbols.Add(global.CName));
    // the lock of each public global, for a program that reads or writes its fields (spec 15.8, 18.3)
    var globalLocks = new StringBuilder();
    foreach (var global in publicGlobals) {
      exportedSymbols.Add($"df_gle_{global.CName}");
      exportedSymbols.Add($"df_glx_{global.CName}");
      globalLocks.Append($"bool df_gle_{global.CName}(bool write, const char* function) {{ return df_gl_enter_raising({LockOf(global)}, write, function); }}\n");
      globalLocks.Append($"void df_glx_{global.CName}(void) {{ df_gl_exit(); }}\n");
    }
    publicVars.ForEach(variable => exportedSymbols.Add(globalConsts[variable.Name].CName));
    // the public static fields of its classes: the program reads and writes the variable of the library (spec 15.8)
    classes.ForEach(cls => cls.Fields.Where(field => field.IsStatic && field.Visibility == Vis.Public && !field.Hidden).ToList().ForEach(field => exportedSymbols.Add(field.CName)));
    var sb = new StringBuilder("/* the public functions of the library, exported with its name (spec 15.8) */\n");
    sb.Append(globalLocks);
    var traitMethods = InterfaceTraits(LibraryBuild!).SelectMany(InterfaceTraitMethods).Where(f => !f.IsAbstract)   // their default bodies
      .Concat(InterfaceTraits(LibraryBuild!).SelectMany(TraitInitFuns))   // their constructors and atEnd, for the classes of the program
      .Concat(InterfaceTraits(LibraryBuild!).Where(trait => trait.Dtor is { IsImported: false }).Select(trait => trait.Dtor!));
    foreach (var f in topFuns.Concat(methods).Concat(traitMethods)) {
      string head = Signature(f)["static ".Length..].Replace($" {f.CName}(", $" {ExportName(f)}(");
      var args = f.Params.Select(ParamName).ToList();
      if (f.Class != null && !f.IsStatic && !f.IsCtor || f.Struct != null && !f.IsStatic) {
        args.Insert(0, "self");   // the object, or the struct of a struct method (spec 11.1.5.2)
      }
      string call = $"{f.CName}({string.Join(", ", args)})";
      if (f.Class != null && !f.IsStatic && !f.IsCtor && f.Slot >= 0 && f.Root.GroupSize > 0) {
        // a method that a subclass replaces: through the record of the object, as a call inside the library (spec 15.8)
        var types = new List<string> { CType(f.Class.Name) }.Concat(f.Params.Select(ParamCType));
        call = $"(({RetCType(f)}(*)({string.Join(", ", types)}))(self->cls->vtable[{f.Slot}]))({string.Join(", ", args)})";
      }
      sb.Append($"{head} {{ {(RetCType(f) == "void" ? call + ";" : "return " + call + ";")} }}\n");
    }
    return sb.ToString();
  }

  // a library build: the program gives the ids of its classes and exceptions (spec 15.8); this function writes them in the records and the
  // descriptors, from next on, and returns the first id it did not use. The program calls it before any library starts
  string LibraryIdsFunction() {
    var sb = new StringBuilder($"uint64_t df_libids_{LibraryBuild}(uint64_t next) {{\n");
    foreach (var cls in classOrder.Where(cls => !IsStdlibClass(cls) && !cls.IsImported)) {
      sb.Append($"  {cls.Descriptor}.id = next++;\n");
      if (cls.IsException) {
        sb.Append($"  {cls.ExcDescriptor}.id = next++;\n");
      }
    }
    sb.Append("  return next;\n}\n");
    return sb.ToString();
  }

  // the statics this unit starts and ends: in a library build, not the ones of the stdlib (the program owns them)
  // (the static fields of a class of a compiled library are its library's: started and ended there, spec 15.8)
  IEnumerable<FieldInfo> OwnStatics => staticOrder.Where(item => (LibraryBuild == null || !IsStdlibClass(item.Owner)) && !item.Owner.IsImported);

  // a name of the library (a global, a variable): with the name of the library, so it never meets a name of the program
  static string LibraryPrefixed(string prefix, string name, int line) =>
    SourceMap.LibraryOf(line) is string library ? $"{prefix}{library}_{name}" : $"{prefix}{name}";

  string ExportLinkage(string code) =>
    LibraryBuild == null ? code : RuntimeLinkage.Apply(code, RuntimeLinkageMode.Exported, exportedSymbols.Contains);

  string BuildInterface(string library, string ns, string cCode) {
    bool Mine(int line) => SourceMap.LibraryOf(line) == library;
    var sb = new StringBuilder();
    var runtime = needs.OrderBy(need => need, StringComparer.Ordinal).Concat(unicodeNeeds.OrderBy(need => need, StringComparer.Ordinal).Select(table => "unicode-" + table));
    var stdlib = classOrder.Where(IsStdlibClass).Select(cls => DisplayName(cls.Name)).Concat(stdlibEnums).Distinct().OrderBy(name => name, StringComparer.Ordinal);
    sb.Append("DFLIB {\n");
    sb.Append($" compiler: {Program.Version}\n");
    sb.Append($" library: {library}\n");
    sb.Append($" namespace: {ns}\n");
    sb.Append($" runtime: {string.Join(",", runtime)}\n");
    sb.Append($" stdlib: {string.Join(",", stdlib)}\n");
    foreach (string extra in InterfaceHeaderLines) {
      sb.Append(' ').Append(extra).Append('\n');
    }
    // the natives only the mappings of a binding call: a program that names one is told so (spec 22)
    foreach (string hidden in funs.Keys.Select(key => key[(key.LastIndexOf('.') + 1)..]).Where(key => key.StartsWith("__n_")).Distinct().OrderBy(key => key, StringComparer.Ordinal)) {
      sb.Append($" hidden-native: {hidden["__n_".Length..]}\n");
    }
    sb.Append("}\n");
    // each declaration goes under its own namespace (the root namespace of the library, or a sub-namespace of its folders)
    var entries = new List<(string Ns, string Text)>();
    string NsOf(int line) => SourceMap.NamespaceOf(line) ?? ns;

    var (topFuns, classes, allMethods, publicGlobals, publicVars) = InterfaceItems(library);
    // the handles of a binding (spec 22): as they are declared
    foreach (var handle in handles.Values.Where(handle => Mine(handle.Node.Line))) {
      string invalid = handle.Node.Children.FirstOrDefault(child => child.Kind == "Invalid") is Node given
        ? " invalid " + (given.Children[0].Kind == "Neg" ? "-" + given.Children[0].Children[0].Text : given.Children[0].Text) : "";
      entries.Add((NsOf(handle.Node.Line), $"handle {handle.Name} {handle.Base}{invalid}\n"));
    }
    // the callback types of a binding, with their calling convention (spec 22)
    foreach (var (fun, at) in callbackAliasNodes.Where(alias => Mine(alias.At.Line))) {
      string shown = DisplayName(fun);
      entries.Add((NsOf(at.Line), $"alias [{callbackConventions[at.Text!]}] {(shown.StartsWith("fun") ? shown : "fun " + shown)} as {at.Text}\n"));
    }
    // the public enums and bitfields, with the value of each entry (the bit position of a flag)
    foreach (var (enumName, node) in enumNodes.Where(pair => Mine(pair.Value.Line) && ModsOf(pair.Value).Contains("public"))) {
      var info = enums[enumName];
      var written = info.Bitfield
        ? info.Entries.Where(entry => entry.Name is not ("NONE" or "ALL")).Select(entry => $"{entry.Name}: {BitPosition(entry.Value)}")
        : info.Entries.Select(entry => $"{entry.Name}: {entry.Value}");
      string kind = info.Bitfield ? "bitfield" + Bits(info.ValueType) : "enum";
      entries.Add((NsOf(node.Line), $"public {kind} {SourceMap.PrintName(enumName)} {{ {string.Join(", ", written)} }}\n"));
    }
    foreach (var cls in classes) {
      var cb = new StringBuilder();
      string parents = string.Join(", ", new[] { cls.Parent?.Name ?? (cls.IsException ? "Exception" : null) }.Concat(cls.Traits.Select(trait => trait.Name)).Where(name => name != null).Select(name => DisplayName(name!)));
      // a class named only by a field the interface writes: internal, the program does not name it (spec 1.6.1, 15.8)
      string hiddenClass = fieldOnlyClasses.Contains(cls.Name) ? "internal " : "";
      cb.Append($"{hiddenClass}class {DeclaredName(cls.Name)}{(parents == "" ? "" : " : " + parents)} -> {cls.Descriptor} {{\n");
      cb.Append($"  layout-{TargetName}: {{ {Layout(cls, cCode)} }}\n");
      // the fields the class declares (the ones of its traits are written with the traits)
      cb.Append(FieldLines(cls.Fields.Where(field => field.Visibility == Vis.Public && !field.Hidden && field.Owner == cls), "  "));
      foreach (var method in allMethods.Where(f => f.Class == cls)) {
        cb.Append("  ").Append(FunLine(method)).Append('\n');
      }
      cb.Append("}\n");
      entries.Add((NsOf(cls.Node.Line), cb.ToString()));
    }
    // the traits (spec 15.8): their fields and their methods (declarations: a call finds the implementation in the class of the object)
    foreach (var trait in InterfaceTraits(library)) {
      var tb = new StringBuilder();
      string super = trait.Super != null ? " : " + DisplayName(trait.Super.Name) : "";
      tb.Append($"trait {DeclaredName(trait.Name)}{super} -> {trait.TraitSymbol} {{\n");
      // all its fields, the internal ones too: a class of the program that implements the trait holds them (spec 1.6.1, 11.2)
      tb.Append(FieldLines(trait.Fields.Where(field => !field.Hidden && !field.IsStatic), "  "));
      foreach (var method in InterfaceTraitMethods(trait)) {
        tb.Append("  ").Append(TraitMethodLine(method)).Append('\n');
      }
      // the constructors and the atEnd of the trait: a class of the program that implements it runs them, as a class of the library does
      foreach (var init in TraitInitFuns(trait)) {
        tb.Append($"  public {DeclaredName(trait.Name)}({string.Join(", ", init.Params.Select(ParamText))}) -> {ExportName(init)}{(PairReturn(init) ? " error" : "")}\n");
      }
      if (trait.Dtor != null && !trait.Dtor.IsImported) {
        tb.Append($"  atEnd -> {ExportName(trait.Dtor)}\n");
      }
      tb.Append("}\n");
      entries.Add((NsOf(trait.Node.Line), tb.ToString()));
    }
    // the public structs: their fields (a struct is a value: the program builds it, so it needs its layout, spec 11.1.5)
    var structMethods = PublicStructMethods(library);
    foreach (var info in PublicStructs(library)) {
      string layoutTag = info.Layout != null ? $"<{info.Layout}>" : "";
      var fields = string.Join(",\n", info.Fields.Select(field => $"  {DisplayName(field.Type)}{(field.Buffer is long size ? $"[{size}]" : "")} {field.Name}{(field.Init != null && ConstantText(field.Init) is string text ? " = " + text : "")}"));
      var methodLines = string.Concat(structMethods.Where(f => f.Struct == info).Select(f => "\n  " + FunLine(f)));
      entries.Add((NsOf(info.Node.Line), $"public struct{layoutTag} {SourceMap.PrintName(info.Name)} {{\n{fields}{methodLines}\n}}\n"));
    }
    foreach (var global in publicGlobals) {
      entries.Add((NsOf(global.Decl.Line), $"public global {DisplayName(global.Type)} {SourceMap.PrintName(global.Name)} -> {global.CName} lock {global.Rank}\n"));
    }
    // the C variadic natives of a binding and the mappings that give their arguments on (spec 22): a copy is made for each shape of the
    // calls, so they travel as source, as the public generics do (spec 15.8), with the Generic sets they take
    var variadicText = VariadicSource(library);
    if (variadicText != null) {
      entries.Add((ns, variadicText));
    }
    // the C variables of a binding mapped 1 to 1 (spec 22): the program reads (and with rw writes) the variable of the C library
    foreach (var node in funNodesWithNativeVar.Where(node => Mine(node.Line))) {
      var variable = nativeVars[node.Text!];
      entries.Add((NsOf(node.Line), $"cvar {DisplayName(variable.Type)} {node.Text} -> {variable.Symbol}{(variable.Writable ? " rw" : "")}\n"));
    }
    // the public constants: their value, the program has its own copy (spec 15.8)
    foreach (string name in globalConstOrder.Where(name => constDecls.TryGetValue(name, out var constDecl) && Mine(constDecl.Line) && ModsOf(constDecl).Contains("public"))) {
      var constDecl = constDecls[name];
      var value = constDecl.Children.First(child => child.Kind == "Init").Children[0];
      string text = IntLiteralValue(value) is System.Numerics.BigInteger number ? number.ToString() : ConstantText(value)
        ?? throw NotSupported("a public constant whose value is not a literal, in the interface of a compiled library", constDecl);
      entries.Add((NsOf(constDecl.Line), $"public const {DisplayName(globalConsts[name].Type)} {SourceMap.PrintName(name)} = {text}\n"));
    }
    foreach (var (name, type, _) in publicVars) {
      entries.Add((NsOf(VarDecl(name).Line), $"public {DisplayName(type)} {SourceMap.PrintName(name)} -> {globalConsts[name].CName}\n"));
    }
    foreach (var f in topFuns) {
      entries.Add((NsOf(f.Node.Line), FunLine(f) + "\n"));
    }
    if (LibraryBuild != null) {
      // the start and the end of a built library: its statics, variables and globals with its atLibStart, then its atEnd and their end
      entries.Add((ns, $"ids -> df_libids_{library}\n"));   // the ids of its classes and exceptions: given by the program at start
      entries.Add((ns, $"atLibStart -> df_libstart_{library}\n"));
      entries.Add((ns, $"atEnd -> df_libend_{library}\n"));
    } else {
      if (libraryStarts.TryGetValue(library, out var start) && funs.TryGetValue(start, out var starts)) {
        entries.Add((ns, $"atLibStart -> {starts[0].CName}{(PairReturn(starts[0]) ? " error" : "")}\n"));
      }
      if (libraryEnds.TryGetValue(library, out var end) && funs.TryGetValue(end, out var ends)) {
        entries.Add((ns, $"atEnd -> {ends[0].CName}{(PairReturn(ends[0]) ? " error" : "")}\n"));
      }
    }
    // the root namespace first, then the others in the order they come
    var groups = new[] { ns }.Concat(entries.Select(entry => entry.Ns)).Distinct().ToList();
    // the namespaces of the other Dflat libraries whose declarations it names (class StbImageCodec : ImageCodec, of gfx.core): imported,
    // so the program that reads the interface finds them (the library requires them; a binding is read by the library alone)
    var outside = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in entries) {
      foreach (Match match in Regex.Matches(entry.Text, @"[A-Za-z_][A-Za-z0-9_]*")) {
        if (SourceMap.DeclNamespace(match.Value) is string other && SourceMap.InDflatLibrary(other) && !groups.Contains(other, StringComparer.OrdinalIgnoreCase)) {
          outside.Add(other);
        }
      }
    }
    foreach (string group in groups) {
      sb.Append($"namespace {group}\n");
      // the declarations name the types of the standard library as the library wrote them, bare (class TCPStream : Stream)
      if (needs.Contains("io")) {
        sb.Append("import Root.IO\n");
      }
      if (TasksMode) {
        sb.Append("import Root.Tasks\n");
      }
      foreach (string other in groups.Where(other => other != group)) {
        sb.Append($"import {other}\n");   // the declarations of a namespace can name the ones of the others (gfx.core names gfx.g2d.Sprite)
      }
      foreach (string other in outside) {
        sb.Append($"import {other}\n");
      }
      foreach (var entry in entries.Where(entry => entry.Ns == group)) {
        sb.Append(SourceMap.ShowNames(entry.Text));   // a name declared in two namespaces of the library is written qualified (gfx.g2d.Label)
      }
    }
    return sb.ToString();
  }

  // the name a declaration has in its own namespace: Label, not the hidden Label_ns_gfx_ui of a name declared in two namespaces (spec 16)
  string DeclaredName(string name) => SourceMap.QualifiedName(name) != null ? SourceMap.PrintName(name) : DisplayName(name);

  string? VariadicSource(string library) {
    var variadic = funs.Values.SelectMany(list => list).Where(f => SourceMap.LibraryOf(f.Node.Line) == library && IsCVariadic(f)).ToList();
    if (variadic.Count == 0) {
      return null;
    }
    var lines = new SortedDictionary<int, string>();
    var fileLines = new Dictionary<string, string[]>();
    string[] TextOf(int line) {
      string path = SourceMap.FullPathOf(line);
      if (!fileLines.TryGetValue(path, out var text)) {
        fileLines[path] = text = File.ReadAllLines(path);
      }
      return text;
    }
    foreach (var f in variadic) {
      var text = TextOf(f.Node.Line);
      // the statement: its line, and the lines of its block up to the brace that closes it
      int row = SourceMap.RealLine(f.Node.Line) - 1;
      int depth = 0;
      for (int next = row; next < text.Length; next++) {
        lines[f.Node.Line + (next - row)] = text[next];
        depth += text[next].Count(c => c == '{') - text[next].Count(c => c == '}');
        if (depth <= 0) {
          break;
        }
      }
      // the Generic set of its variadic part, as it is written in the binding
      string elem = ArrElem(f.Params[^1].Type);
      if (IsSetName(elem)) {
        int at = Array.FindIndex(text, row => Regex.IsMatch(row, $@"^\s*(public\s+)?Generic\s+{Regex.Escape(SourceMap.PrintName(elem))}\b"));
        if (at >= 0) {
          lines[f.Node.Line - SourceMap.RealLine(f.Node.Line) + at + 1] = text[at];
        }
      }
    }
    // the file of the binding and, before each run of lines, the line it starts at: an error in this part names the .dfbind (spec 22)
    var sb = new StringBuilder($"source begin {System.IO.Path.GetFileName(SourceMap.FullPathOf(variadic[0].Node.Line))}\n");
    int previous = int.MinValue;
    foreach (var (key, row) in lines) {
      if (key != previous + 1) {
        sb.Append($"source line {SourceMap.RealLine(key)}\n");
      }
      sb.Append(row).Append('\n');
      previous = key;
    }
    return sb.Append("source end\n").ToString();   // the braces of a mapping stay inside
  }

  // the bit position of a flag of a bitfield (its value is 1 << position)
  static int BitPosition(System.Numerics.BigInteger value) {
    int position = 0;
    while (value > 1) {
      value >>= 1;
      position++;
    }
    return position;
  }

  // the declaration node of a library variable (its modifiers say whether it is public)
  Node VarDecl(string name) => libraryVarDecls[name];

  // the fields of the C struct of a class as this compilation made it: "const df_class* cls; int32_t m_next;"
  static string Layout(ClassInfo cls, string cCode) {
    var match = Regex.Match(cCode, $@"\nstruct {Regex.Escape(cls.StructName)} {{\n(.*?)\n}};", RegexOptions.Singleline);
    if (!match.Success) {
      throw new InvalidOperationException($"no C struct for {cls.Name}");
    }
    return string.Join(" ", match.Groups[1].Value.Split('\n').Select(line => Regex.Replace(line.Trim(), @"\s*/\*.*?\*/", "")).Where(line => line != ""));
  }

  // public [static] [unrestricted] fun <results> <name>(<params>) -> <symbol> [error]
  string FunLine(FunSig f) {
    var sb = new StringBuilder();
    var mods = ModsOf(f.Node);
    sb.Append(mods.Contains("unrestricted") ? "unrestricted " : "public ");
    if (mods.Contains("unsafe")) {
      sb.Append("unsafe ");   // its result reads memory the library keeps (spec 22)
    }
    if (f.IsStatic) {
      sb.Append("static ");
    }
    string name = SourceMap.PrintName(f.Name[(f.Name.LastIndexOf('.') + 1)..]);
    if (f.IsCtor) {
      sb.Append(DeclaredName(f.Class!.Name));
    } else {
      sb.Append("fun ");
      if (IsMulti(f.Ret)) {
        sb.Append(string.Join(", ", TupleElems(f.Ret).Select((elem, index) => Marker(f, index) + DisplayName(elem.Type) + (elem.Name == null ? "" : " " + elem.Name)))).Append(' ');
      } else if (f.Ret != "void") {
        sb.Append(f.RetWritable && (IsCountedType(f.Ret) || IsWeakType(f.Ret)) ? "&" : Marker(f, 0)).Append(DisplayName(f.Ret)).Append(' ');   // fun &@T, fun &%T (spec 12.7)
      }
      sb.Append(name);
    }
    sb.Append('(').Append(string.Join(", ", f.Params.Select(ParamText))).Append(')');
    sb.Append(" -> ").Append(ExportName(f));
    if (PairReturn(f)) {
      sb.Append(" error");
    }
    if (f.Node.Children.Any(child => child.Kind == "VarGetter")) {
      sb.Append(" getter");   // a C variable of a binding read through this function: the program writes x, not x() (spec 22)
    }
    if (TasksMode && !f.IsCtor && (taskUnsafeCache ??= TaskUnsafeFuns()).Contains(f)) {
      sb.Append(" taskunsafe");   // it uses what the code of a task cannot see (spec 20.12)
    }
    var reads = Enumerable.Range(0, f.Params.Count).Where(position => IsArr(f.Params[position].Type) && ParamStaysLocal(f, position)).ToList();
    if (reads.Count > 0) {
      sb.Append(" reads ").Append(string.Join(",", reads));   // the array parameters it only reads: the program can lend an owned array (spec 15.8)
    }
    return sb.ToString();
  }

  // the public methods of a trait that its interface writes, with the get_ and set_ of its properties (the classes of the program and of
  // the library that implement the trait call them, as the methods of a class); not its init functions
  // every method of the trait, in the order of its slots: a class of the program that implements the trait has them all in its record
  // (the internal ones are written internal: the program does not see them, spec 1.6.1)
  IEnumerable<FunSig> InterfaceTraitMethods(ClassInfo trait) =>
    funs.Values.SelectMany(list => list).Where(f => f.Class == trait && !f.IsInit && !f.IsStaticInit
      && f.LambdaCtx == null && !f.Name.Split('.')[^1].StartsWith("__")).OrderBy(f => f.TSlot);

  // the __tinit functions of a trait of the library: its property initializers and constructors (RegisterTraitInit)
  List<FunSig> TraitInitFuns(ClassInfo trait) =>
    funs.TryGetValue(trait.Name + TraitInitSuffix, out var inits) ? inits.Where(init => !init.IsImported).ToList() : new List<FunSig>();

  // a method of a trait in the interface: an abstract one, the declaration only (a call goes through the class of the object); one with
  // a body, with its symbol (the default implementation the classes of the trait use)
  string TraitMethodLine(FunSig f) {
    string line = FunLine(f);
    if (f.Visibility != Vis.Public && line.StartsWith("public ")) {
      line = "internal " + line["public ".Length..];
    }
    return f.IsAbstract ? line[..line.LastIndexOf(" -> ")] : line;
  }

  // the get_ and set_ functions of a property: the property itself is written, as a field
  static bool IsAccessorFun(FunSig f) => f.Node.Children.Any(child => child.Kind == "AccessorFun");

  // ->T for a result the caller owns, &T for one lent writable (spec 13.1.1)
  static string Marker(FunSig f, int index) => f.Gives.Contains(index) ? "->" : f.Writes.Contains(index) ? "&" : "";

  string ParamText(ParamSig p) {
    string marker = p.IsGift || p.IsHandleGift ? "->" : p.Ref == 2 || p.IsWritable && (IsCountedType(p.Type) || IsWeakType(p.Type)) ? "&" : "";   // &@T, &%T (spec 12.7)
    string text = p.IsVariadic ? $"{DisplayName(ArrElem(p.Type))} {p.Name}..." : p.Frees ? $"[~{DisplayName(p.Type)} {p.Name}]" : $"{marker}{DisplayName(p.Type)} {p.Name}";
    if (p.Default != null) {
      text += " = " + (ConstantText(p.Default) ?? throw NotSupported("a default value that is not a constant, in the interface of a compiled library", p.Default));
    }
    return text;
  }

  // a default value written in the interface: literals and enum entries
  static string? ConstantText(Node n) => LiftedDefaultText(n) ?? n.Kind switch {
    "Int" or "Real" or "String" or "Char" or "Bool" => n.Text,
    "Null" => "null",
    "Neg" when ConstantText(n.Children[0]) is string inner => "-" + inner,
    "Name" => n.Text,
    "Member" when n.Children.Count == 1 && ConstantText(n.Children[0]) is string owner => owner + "." + n.Text,
    // (0, 0), (x: 1, y: 2): a tuple of constants (spec 15.8)
    "Tuple" when n.Children.All(item => ConstantText(item) != null) => "(" + string.Join(", ", n.Children.Select(item => ConstantText(item))) + ")",
    "Named" when n.Children.Count == 1 && ConstantText(n.Children[0]) is string value => n.Text + ": " + value,
    "Paren" when n.Children.Count == 1 && ConstantText(n.Children[0]) is string inner => "(" + inner + ")",
    _ => null
  };
}
