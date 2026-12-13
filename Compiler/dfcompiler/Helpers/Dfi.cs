using dfparser;

namespace dfcompiler;

// A compiled library used by a program (spec 15.8, 22): its interface <name>.dflib, found by its name (LibraryIndex.cs), and the binary of
// each target in <folder>/<target>/ (<name>.lib on Windows, lib<name>.a elsewhere; <name>.dfbind.lib for a built binding). The DFLIB block
// says which compiler built it (another version is a compile error), its name, its root namespace, the runtime chunks and the stdlib parts
// the program must hold for it, the libraries it requires and, for a binding, its C binaries.
// The declarations follow, each under its namespace line; each namespace becomes one file of the program, reached by import.
sealed class CompiledLibrary {
  public required string Name { get; init; }
  public required string Namespace { get; init; }
  public required string Folder { get; init; }
  public required string DfiPath { get; init; }
  public required string Binary { get; init; }
  public List<string> Runtime { get; } = new();   // the runtime chunks (text, io, unicode-<table> ...)
  public List<string> Stdlib { get; } = new();    // the stdlib parts written in Dflat (File, StringEncoding ...)
  public (string Symbol, bool Error)? Start { get; set; }   // atLibStart -> df_libstart_<name>: called at program start
  public (string Symbol, bool Error)? End { get; set; }     // atEnd -> df_libend_<name>: called at program end
  public string? Ids { get; set; }                          // ids -> df_libids_<name>: takes the ids the program gives
  public bool IsBinding { get; init; }                      // built from a .dfbind (spec 22)
  public string? Version { get; init; }
  public string? Kind { get; set; }                         // static or dynamic: the C binaries of a binding, as the import asks
  public int Line { get; set; }                             // the import lib that brought it in (or the one of the library that requires it)
  public string? BinPath { get; init; }                     // a binding: the folder of its C binaries, one subfolder per target
  public List<(string Name, string? Kind, string? Version)> Requires { get; } = new();   // requires: <name> [static|dynamic] [<version>]
  public List<(string Target, string Kind, List<string> Files, int Line)> CBinaries { get; } = new();   // the LibName lines of a binding
  public Dictionary<string, string> OtherTargets { get; } = new();   // a name of the binding defined only for other targets -> those targets
}

sealed partial class SourceLoader {
  // the compiled Dflat libraries the program links (spec 15.8)
  public List<CompiledLibrary> CompiledLibraries { get; } = new();

  // a file of the program imports Root.Tasks (spec 20.0)
  public bool TasksImported { get; private set; }

  // the multitasking runtime is on (spec 20.0, 15.8): the program imports Root.Tasks, or a library built with it pulls it in (its
  // interface lists the runtime chunk "tasks"). Every library of such a program must be built with it: the runtime code compiled into a
  // library binary without it is not thread safe (and its state is not per thread)
  public bool TasksMode => TasksImported || CompiledLibraries.Any(library => library.Runtime.Contains("tasks"));

  // the libraries built without the multitasking runtime, in a program that has it: each one is a compile error
  public IEnumerable<CompiledLibrary> LibrariesWithoutTasks => TasksMode ? CompiledLibraries.Where(library => !library.Runtime.Contains("tasks")) : Enumerable.Empty<CompiledLibrary>();

  // the files made from the namespaces of a .dfi, by namespace (lower case)
  readonly Dictionary<string, List<SourceFile>> compiledFiles = new();   // a namespace -> its part in each compiled library (two can share it)

  // where the binaries taken out of a .dfc go: the .compilation folder of the program
  string compilationFolder = "";

  void AddCompiledLibrary(string folder, string dfiPath, string projectFile) {
    string full = System.IO.Path.GetFullPath(dfiPath);
    bool packed = full.EndsWith(".dfpack", StringComparison.OrdinalIgnoreCase);
    string[] lines;
    List<LibraryFiles.Binary> packedBinaries = new();
    if (packed) {
      // a .dfpack: the interface and the binary of each target in one file (spec 15.8)
      string text;
      try {
        (text, packedBinaries) = LibraryFiles.ReadDfc(full);
      } catch (InvalidDataException ex) {
        throw new SourceException(ex.Message.StartsWith(full + ": ") ? $"{full}: error: {ex.Message[(full.Length + 2)..]} (spec 15.8)" : $"{full}: error: {ex.Message} (spec 15.8)");
      }
      lines = text.Replace("\r\n", "\n").Split('\n');
    } else {
      lines = File.ReadAllLines(full);
    }
    int index = SourceMap.Add(full);
    int lineBase = SourceMap.Base(index);
    CompileException Bad(string message, int line) => new($"{message} (spec 15.8)", lineBase + line);

    // the DFLIB block: its first line, then key: value lines up to the closing brace
    if (lines.Length == 0 || lines[0].Trim() != "DFLIB {") {
      throw Bad(lines.Length > 0 && lines[0].Trim() == "DFI {" ? "an interface of an older compiler (DFI): build the library again"
        : "not a library interface: a .dflib starts with the DFLIB block (the binding of a C library is a .dfbind, spec 22)", 1);
    }
    var header = new Dictionary<string, string>();
    var requires = new List<(string Name, string? Kind, string? Version)>();
    var cBinaries = new List<(string Target, string Kind, List<string> Files, int Line)>();
    var otherTargets = new Dictionary<string, string>();
    int at = 1;
    for (; at < lines.Length && lines[at].Trim() != "}"; at++) {
      var libName = LibNameLine.Match(lines[at]);
      if (libName.Success) {
        cBinaries.Add((libName.Groups[1].Value, libName.Groups[2].Value, libName.Groups[3].Value.Split(',').Select(f => f.Trim()).Where(f => f != "").ToList(), lineBase + at + 1));
        continue;
      }
      int colon = lines[at].IndexOf(':');
      if (colon < 0) {
        throw Bad("a line of the DFLIB block is key: value", at + 1);
      }
      string key = lines[at][..colon].Trim();
      string value = lines[at][(colon + 1)..].Trim();
      if (key == "requires") {
        // requires: glfw dynamic 3.4 - a library this one imports: linked by the program too (spec 22)
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) {
          throw Bad("requires: <name> [static|dynamic] [<version>]", at + 1);
        }
        string? kind = parts.Count > 1 && parts[1] is "static" or "dynamic" ? parts[1] : null;
        string? version = parts.Skip(kind == null ? 1 : 2).FirstOrDefault();
        requires.Add((parts[0], kind, version));
      } else if (key == "hidden-native") {
        HiddenNatives.Add(value);
      } else if (key == "other-target") {
        int space = value.IndexOf(' ');
        if (space > 0) {
          otherTargets[value[..space]] = value[(space + 1)..].Trim();   // other-target: <name> <targets>
        }
      } else {
        header[key] = value;
      }
    }
    if (at == lines.Length) {
      throw Bad("the DFLIB block of the interface is not closed", 1);
    }
    foreach (string key in new[] { "compiler", "library", "namespace" }) {
      if (!header.ContainsKey(key) || header[key] == "") {
        throw Bad($"the DFLIB block has no {key}:", 1);
      }
    }
    string name = header["library"];
    string ns = header["namespace"].ToLowerInvariant();
    bool binding = header.GetValueOrDefault("source") == "dfbind";
    string binaryFolder = System.IO.Path.Combine(folder, Target);
    string binaryName = binding ? name + ".dfbind" : name;   // a built binding: never the name of its C binary (gfxcore.lib)
    string binary = System.IO.Path.Combine(binaryFolder, Target.StartsWith("win-") ? binaryName + ".lib" : "lib" + binaryName + ".a");
    if (packed) {
      // the binary of the target, taken out into the .compilation folder of the program and linked from there
      var inside = packedBinaries.FirstOrDefault(entry => entry.Target == Target)
        ?? throw new SourceException($"{projectFile}: error: the library {name} has no binary for {Target} in {System.IO.Path.GetFileName(full)}: it holds {(packedBinaries.Count == 0 ? "none" : string.Join(", ", packedBinaries.Select(entry => entry.Target)))} (build the library for this target, spec 15.8)");
      binary = System.IO.Path.Combine(compilationFolder, "libs", name, Target, inside.FileName);
      Directory.CreateDirectory(System.IO.Path.GetDirectoryName(binary)!);
      if (!File.Exists(binary) || !File.ReadAllBytes(binary).AsSpan().SequenceEqual(inside.Data)) {
        File.WriteAllBytes(binary, inside.Data);
      }
    } else if (!File.Exists(binary)) {
      throw new SourceException($"{projectFile}: error: the library {name} has no binary for {Target}: {binary} (build the library for this target, spec 15.8)");
    }
    if (header["compiler"] != Program.Version) {
      throw Bad($"the library {header["library"]} was built by the compiler {header["compiler"]}: this is {Program.Version}, build the library again", 2);
    }
    string? binPath = header.GetValueOrDefault("binpath") is string written && written != "" ? System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, written)) : null;
    var library = new CompiledLibrary { Name = name, Namespace = ns, Folder = System.IO.Path.GetFullPath(folder), DfiPath = full, Binary = binary,
      IsBinding = binding, Version = header.GetValueOrDefault("version"), BinPath = binPath };
    library.Requires.AddRange(requires);
    library.CBinaries.AddRange(cBinaries);
    foreach (var (otherName, targets) in otherTargets) {
      library.OtherTargets[otherName] = targets;
      OtherTargetNames[otherName] = targets;   // 'x' has no definition for this target, only for ... (spec 22)
    }
    library.Runtime.AddRange(List(header.GetValueOrDefault("runtime")));
    library.Stdlib.AddRange(List(header.GetValueOrDefault("stdlib")));
    CompiledLibraries.Add(library);
    if (!binding) {
      SourceMap.AddDflatLibraryRoot(ns);
    }
    roots.Add(new SourceRoot(library.Folder, ns, "the library " + name) { LibName = name, Compiled = true, Binding = binding });
    CheckOverlaps();

    // the sections: each namespace line starts one, up to the next; a class block runs from its class line to a line with only }
    var sections = new List<(string Ns, int First, int End)>();
    for (int line = at + 1; line < lines.Length; line++) {
      string text = lines[line].Trim();
      if (text.StartsWith("namespace ")) {
        if (sections.Count > 0) {
          sections[^1] = (sections[^1].Ns, sections[^1].First, line);
        }
        string part = text["namespace ".Length..].Trim().ToLowerInvariant();
        if (part != ns && !part.StartsWith(ns + ".")) {
          throw Bad($"the namespace {part} is not inside the namespace of the library, {ns}", line + 1);
        }
        sections.Add((part, line, lines.Length));
      }
    }
    bool firstNamespace = true;
    foreach (var (part, first, end) in sections) {
      // each namespace has its own index in the source map (its lines keep the numbers of the .dfi): its declarations know their namespace
      int nsIndex = firstNamespace ? index : SourceMap.Add(full);
      firstNamespace = false;
      int nsBase = SourceMap.Base(nsIndex);
      var kept = new string[lines.Length];
      Array.Fill(kept, "");
      kept[first] = lines[first];
      var symbols = new Dictionary<int, (string Symbol, bool Error)>();   // by the line of the declaration
      var taskUnsafe = new HashSet<int>();   // the functions that use what the code of a task cannot see (taskunsafe, spec 20.12)
      var cvars = new Dictionary<int, (string Symbol, bool Writable)>();   // the C variables of a binding (cvar lines)
      var getters = new HashSet<int>();
      var readParams = new Dictionary<int, string>();
      var traitDtors = new Dictionary<int, string>();   // the atEnd of a trait: by the line of its header   // the array parameters a function only reads: "0,2" (reads)                                    // the functions that read a C variable (getter)
      var sourceLines = new string[lines.Length];                          // source begin ... source end: the C variadic part of a binding, as source
      Array.Fill(sourceLines, "");
      bool inSource = false;
      string? sourceFile = null;   // the .dfbind of the source part, next to the .dflib
      int sourceLine = 0;
      var records = new Dictionary<int, (string Record, string? Layout)>();   // the classes: by the line of their header
      var ctorLines = new HashSet<int>();                                       // the constructors, written as static functions
      var propertyLines = new Dictionary<int, string>();                        // the properties: "r", "w" or "rw"
      string? className = null;
      int classLine = 0;
      bool inStruct = false;
      var traitRecords = new Dictionary<int, string>();   // the traits: by the line of their header, the descriptor of the library
      for (int line = first + 1; line < end; line++) {
        string text = lines[line].Trim();
        if (inSource) {
          inSource = text != "source end";
          if (inSource && text.StartsWith("source line ") && int.TryParse(text["source line ".Length..], out int startLine)) {
            sourceLine = startLine;   // the line of the .dfbind the next lines come from
          } else if (inSource) {
            sourceLines[line] = lines[line];
            if (sourceFile != null && sourceLine > 0) {
              SourceMap.Remap(nsBase + line + 1, sourceFile, sourceLine++);   // an error here names the .dfbind (spec 22)
            }
          }
          continue;
        }
        if (text == "source begin" || text.StartsWith("source begin ")) {
          inSource = true;
          string named = text["source begin".Length..].Trim();
          sourceFile = named == "" ? null : Path.Combine(Path.GetDirectoryName(full) ?? "", named);
          sourceLine = 0;
          continue;
        }
        if (inStruct) {
          // a public struct: its fields as they are written (spec 11.1.5); a method, as the ones of a class (its symbol is marked)
          var structMethod = DfiFunLine.Match(text);
          if (structMethod.Success) {
            kept[line] = structMethod.Groups["decl"].Value;
            symbols[nsBase + line + 1] = (structMethod.Groups["sym"].Value, structMethod.Groups["err"].Success);
            if (structMethod.Groups["reads"].Success) {
              readParams[nsBase + line + 1] = structMethod.Groups["reads"].Value.Trim()["reads".Length..].Trim();   // the arrays it only reads
            }
          } else {
            kept[line] = text;
          }
          inStruct = text != "}";
          continue;
        }
        if (text.StartsWith("import ")) {
          kept[line] = text;   // the other namespaces of the library, named by the declarations of this one
          continue;
        }
        if (text.StartsWith("public struct")) {
          kept[line] = text;
          inStruct = !text.EndsWith("}");
          continue;
        }
        // trait Node2D -> df_trait_Node2D {: a trait of the library, its fields and the declarations of its methods (spec 15.8)
        var traitHeader = DfiTraitLine.Match(text);
        if (className == null && traitHeader.Success) {
          className = traitHeader.Groups["name"].Value;
          classLine = nsBase + line + 1;
          kept[line] = $"public trait {className}{traitHeader.Groups["bases"].Value} {{";
          traitRecords[classLine] = traitHeader.Groups["record"].Value;
          continue;
        }
        if (className != null) {
          if (text == "}") {
            className = null;
            kept[line] = "}";
            continue;
          }
          if (text.StartsWith("atEnd ->")) {
            traitDtors[classLine] = text["atEnd ->".Length..].Trim();   // the atEnd of a trait: a class of the program runs it (spec 15.8)
            continue;
          }
          if (text.StartsWith("layout-")) {
            int colon = text.IndexOf(':');
            if (colon > 0 && text["layout-".Length..colon] == Target) {
              string layout = text[(colon + 1)..].Trim();
              records[classLine] = (records[classLine].Record, layout.StartsWith('{') && layout.EndsWith('}') ? layout[1..^1].Trim() : layout);
            }
            continue;
          }
          // public Point(i32 x, i32 y) -> symbol [error]: a constructor, read as a static function that the compiler turns into it
          var ctor = DfiCtorLine.Match(text);
          if (ctor.Success && ctor.Groups["name"].Value == className) {
            // in a trait (no static functions there): a plain function, only its parameters are read (RegisterImportedTraitInit)
            kept[line] = traitRecords.ContainsKey(classLine) ? $"public fun dfiCtor({ctor.Groups["params"].Value})"
              : $"public static fun {className} dfiCtor({ctor.Groups["params"].Value})";
            symbols[nsBase + line + 1] = (ctor.Groups["sym"].Value, ctor.Groups["err"].Success);
            ctorLines.Add(nsBase + line + 1);
            if (ctor.Groups["reads"].Success) {
              readParams[nsBase + line + 1] = ctor.Groups["reads"].Value.Trim()["reads".Length..].Trim();   // the arrays it only reads
            }
            continue;
          }
          var method = DfiFunLine.Match(text);
          if (method.Success) {
            kept[line] = method.Groups["decl"].Value;
            symbols[nsBase + line + 1] = (method.Groups["sym"].Value, method.Groups["err"].Success);
            if (method.Groups["unsafe"].Success) {
              taskUnsafe.Add(nsBase + line + 1);
            }
            if (method.Groups["reads"].Success) {
              readParams[nsBase + line + 1] = method.Groups["reads"].Value.Trim()["reads".Length..].Trim();   // the arrays it only reads
            }
            continue;
          }
          // public u64 groupCount property R: a property with accessor blocks, read and written through get_ / set_ (spec 11.1.4)
          var property = System.Text.RegularExpressions.Regex.Match(text, @"\s+property\s+(?<access>RW|R|W)\b");
          if (property.Success && !DfiFunLine.IsMatch(text)) {
            propertyLines[nsBase + line + 1] = property.Groups["access"].Value.ToLowerInvariant();
            text = text.Remove(property.Index, property.Length);
          }
          // public static i32 made -> s_Counter_made: a static field, the C variable of the library (spec 15.8)
          var staticField = DfiStaticFieldLine.Match(text);
          if (staticField.Success) {
            kept[line] = staticField.Groups["decl"].Value;
            symbols[nsBase + line + 1] = (staticField.Groups["sym"].Value, false);
            continue;
          }
          kept[line] = text;   // a public field
          continue;
        }
        // class Labeled : Point -> df_cls_... {
        var classHeader = DfiClassLine.Match(text);
        if (classHeader.Success) {
          className = classHeader.Groups["name"].Value;
          classLine = nsBase + line + 1;
          kept[line] = $"{(classHeader.Groups["internal"].Success ? "internal" : "public")} class {className}{classHeader.Groups["bases"].Value} {{";
          records[classLine] = (classHeader.Groups["record"].Value, null);
          continue;
        }
        if (text.StartsWith("public enum ") || text.StartsWith("public bitfield") || text.StartsWith("handle ") || text.StartsWith("alias ") || text.StartsWith("public const ")) {
          kept[line] = text;
          continue;
        }
        var cvar = DfiCVarLine.Match(text);
        if (cvar.Success) {
          kept[line] = $"public fun {cvar.Groups["type"].Value} {cvar.Groups["name"].Value}()";
          cvars[nsBase + line + 1] = (cvar.Groups["sym"].Value, cvar.Groups["rw"].Success);
          continue;
        }
        var fun = DfiFunLine.Match(text);
        if (fun.Success) {
          kept[line] = fun.Groups["decl"].Value;
          symbols[nsBase + line + 1] = (fun.Groups["sym"].Value, fun.Groups["err"].Success);
          if (fun.Groups["unsafe"].Success) {
            taskUnsafe.Add(nsBase + line + 1);
          }
          if (fun.Groups["getter"].Success) {
            getters.Add(nsBase + line + 1);
          }
          if (fun.Groups["reads"].Success) {
            readParams[nsBase + line + 1] = fun.Groups["reads"].Value.Trim()["reads".Length..].Trim();
          }
        }
        // public global Sequence Numbers -> gl_counters_Numbers lock 0: a global of the library (its lock is the library's)
        var global = DfiGlobalLine.Match(text);
        if (global.Success) {
          kept[line] = "public global " + global.Groups["decl"].Value;
          symbols[nsBase + line + 1] = (global.Groups["sym"].Value, false);
          continue;
        }
        // public string greeting -> g_forms_greeting: a variable of the library
        var variable = DfiVarLine.Match(text);
        if (variable.Success && !text.StartsWith("atLibStart") && !text.StartsWith("atEnd")) {
          kept[line] = "public " + variable.Groups["decl"].Value;
          symbols[nsBase + line + 1] = (variable.Groups["sym"].Value, false);
        }
        // atLibStart -> df_libstart_counters, atEnd -> df_libend_counters: the start and the end of the library (spec 15.8)
        var startEnd = System.Text.RegularExpressions.Regex.Match(text, @"^(atLibStart|atEnd|ids)\s*->\s*([A-Za-z_][A-Za-z0-9_]*)(\s+error)?\s*$");
        if (startEnd.Success) {
          var entry = (startEnd.Groups[2].Value, startEnd.Groups[3].Success);
          if (startEnd.Groups[1].Value == "ids") {
            library.Ids = entry.Item1;   // the ids of its classes and exceptions, given by the program (spec 15.8)
          } else if (startEnd.Groups[1].Value == "atLibStart") {
            library.Start = entry;
          } else {
            library.End = entry;
          }
        }
      }
      Node tree;
      try {
        var lexer = new Lexer(string.Join("\n", kept), nsBase + 1);
        tree = new Parser(lexer.Tokenize()) { InterfaceMode = true }.ParseProgram();
        if (sourceLines.Any(row => row != "")) {
          // the C variadic natives and mappings of a built binding: compiled by the program, as a .dfbind is (spec 22)
          var sourceLexer = new Lexer(string.Join("\n", sourceLines), nsBase + 1);
          var sourceTree = new Parser(sourceLexer.Tokenize()) { DflibMode = true }.ParseProgram();
          LowerDflib(sourceTree, header.GetValueOrDefault("convention") ?? "cdecl");
          tree.Children.AddRange(sourceTree.Children.Where(child => child.Kind is not ("Namespace" or "NamespaceLocal")));
        }
      } catch (DfException ex) {
        throw new CompileException($"the interface cannot be read: {ex.Message} (spec 15.8)", ex.Line);
      }
      void Mark(Node fun) {
        var where = new Token(TokenKind.Ident, "", fun.Line, 0);
        if (cvars.TryGetValue(fun.Line, out var cvar)) {
          var marker = new Node("NativeVar", where, cvar.Symbol);   // as LowerVariables leaves it (Dflib.cs)
          if (cvar.Writable) {
            marker.Add(new Node("ReadWrite", where));
          }
          fun.Add(marker);
          if (!fun.Children.Any(child => child.Kind == "NoBody")) {
            fun.Add(new Node("NoBody", where));
          }
          return;
        }
        if (getters.Contains(fun.Line)) {
          fun.Add(new Node("VarGetter", where));
        }
        if (fun.Kind == "Decl" && propertyLines.TryGetValue(fun.Line, out var access)) {
          fun.Add(new Node("Property", new Token(TokenKind.Ident, access, fun.Line, 0), access));   // as LowerAccessors leaves a property
        }
        if (symbols.TryGetValue(fun.Line, out var symbol)) {
          fun.Add(new Node("Imported", new Token(TokenKind.Ident, symbol.Symbol, fun.Line, 0), symbol.Symbol));
          if (symbol.Error) {
            fun.Add(new Node("ImportedError", new Token(TokenKind.Ident, "error", fun.Line, 0)));
          }
          if (taskUnsafe.Contains(fun.Line)) {
            fun.Add(new Node("ImportedTaskUnsafe", new Token(TokenKind.Ident, "taskunsafe", fun.Line, 0)));
          }
          if (readParams.TryGetValue(fun.Line, out var reads)) {
            fun.Add(new Node("ImportedReads", new Token(TokenKind.Ident, reads, fun.Line, 0), reads));
          }
          if (ctorLines.Contains(fun.Line)) {
            fun.Add(new Node("ImportedCtor", new Token(TokenKind.Ident, "", fun.Line, 0)));
          }
        }
      }
      foreach (var statement in tree.Children) {
        if (statement.Kind is "Fun" or "Decl") {
          Mark(statement);
        } else if (statement.Kind == "Struct") {
          foreach (var member in statement.Children.Where(member => member.Kind == "Fun")) {
            Mark(member);   // a method of a struct: its symbol in the library
          }
        } else if (statement.Kind == "Trait" && traitRecords.TryGetValue(statement.Line, out var traitRecord)) {
          statement.Add(new Node("ImportedRecord", new Token(TokenKind.Ident, "", statement.Line, 0), traitRecord));
          if (traitDtors.TryGetValue(statement.Line, out var traitDtor)) {
            statement.Add(new Node("ImportedDtor", new Token(TokenKind.Ident, traitDtor, statement.Line, 0), traitDtor));
          }
          foreach (var member in GroupsOpened(statement.Children.SelectMany(child => child.Kind == "Block" ? child.Children : new List<Node> { child })).Where(member => member.Kind is "Fun" or "Decl")) {
            Mark(member);   // a method with a body: the symbol of its default implementation; a property, a field of a group with accessors
          }
        } else if (statement.Kind == "Class" && records.TryGetValue(statement.Line, out var record)) {
          if (record.Layout == null) {
            throw new CompileException($"the class {statement.Text} of the library {name} has no layout for {Target} (layout-{Target}:): build the library for this target (spec 15.8)", statement.Line);
          }
          var where = new Token(TokenKind.Ident, "", statement.Line, 0);
          statement.Add(new Node("ImportedRecord", where, record.Record));
          statement.Add(new Node("ImportedLayout", where, record.Layout));
          foreach (var member in GroupsOpened(statement.Children.First(child => child.Kind == "Block").Children).Where(member => member.Kind is "Fun" or "Decl")) {
            Mark(member);
          }
        }
      }
      if (!compiledFiles.TryGetValue(part, out var parts)) {
        compiledFiles[part] = parts = new List<SourceFile>();
      }
      if (!parts.Any(known => known.Path == full + "#" + part)) {
        var partFile = new SourceFile(full + "#" + part, tree, nsIndex) { Namespace = part };
        foreach (var required in requires) {
          partFile.ImportedLibs.Add(required.Name);   // its declarations name those of the libraries it requires (class X : gfx.core.ImageCodec)
        }
        parts.Add(partFile);
      }
    }
  }

  // the members of a class or a trait, with the fields of its groups in place of the groups (pos { r32 x, r32 y } property RW: each field of
  // the group is a property, spec 11.1.4.1)
  static IEnumerable<Node> GroupsOpened(IEnumerable<Node> members) =>
    members.SelectMany(member => member.Kind == "FieldGroup" ? member.Children.Where(field => field.Kind == "Decl") : new[] { member });

  // trait Name [: Parent] -> <descriptor> {
  static readonly System.Text.RegularExpressions.Regex DfiTraitLine =
    new(@"^trait\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?<bases>(\s*:\s*[^-{]+?)?)\s*->\s*(?<record>[A-Za-z_][A-Za-z0-9_]*)\s*\{$");

  // [internal] class Name [: Parent, Trait] -> <record> {   (internal: a class the program holds through a field, never names)
  static readonly System.Text.RegularExpressions.Regex DfiClassLine =
    new(@"^(?<internal>internal\s+)?class\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?<bases>(\s*:\s*[^-{]+?)?)\s*->\s*(?<record>[A-Za-z_][A-Za-z0-9_]*)\s*\{$");

  // public Name(<params>) -> <symbol> [error]: a constructor
  static readonly System.Text.RegularExpressions.Regex DfiCtorLine =
    new(@"^public\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\((?<params>.*)\)\s*->\s*(?<sym>[A-Za-z_][A-Za-z0-9_]*)(?<err>\s+error)?(?<reads>\s+reads\s+[0-9,]+)?\s*$");

  // public static [const] <type> <name> -> <symbol>: a static field of a class
  static readonly System.Text.RegularExpressions.Regex DfiStaticFieldLine =
    new(@"^(?<decl>public\s+static\s+(?!fun\b)[^(]+?)\s*->\s*(?<sym>[A-Za-z_][A-Za-z0-9_]*)\s*$");

  // public global <Class> <name> -> <symbol> lock <rank>
  static readonly System.Text.RegularExpressions.Regex DfiGlobalLine =
    new(@"^public\s+global\s+(?<decl>.+?)\s*->\s*(?<sym>[A-Za-z_][A-Za-z0-9_]*)\s+lock\s+\d+\s*$");

  // public <type> <name> -> <symbol>: a variable
  static readonly System.Text.RegularExpressions.Regex DfiVarLine =
    new(@"^public\s+(?<decl>[^(]+?)\s*->\s*(?<sym>[A-Za-z_][A-Za-z0-9_]*)\s*$");

  // public [static] fun <results> <name>(<params>) -> <symbol> [error]   |   unrestricted fun ...
  static readonly System.Text.RegularExpressions.Regex DfiFunLine =
    new(@"^(?<decl>(public|unrestricted|internal)\s.*\bfun\b.*\))\s*->\s*(?<sym>[A-Za-z_][A-Za-z0-9_]*)(?<err>\s+error)?(?<unsafe>\s+taskunsafe)?(?<getter>\s+getter)?(?<reads>\s+reads\s+[0-9,]+)?\s*$");

  // cvar <type> <name> -> <symbol> [rw]: a C variable of a built binding (spec 22)
  static readonly System.Text.RegularExpressions.Regex DfiCVarLine =
    new(@"^cvar\s+(?<type>.+?)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*->\s*(?<sym>[A-Za-z_][A-Za-z0-9_]*)(?<rw>\s+rw)?\s*$");

  // a list of the header: split at the commas that are not inside <> or () (vec<(u32,bool)> is one part)
  static IEnumerable<string> List(string? text) {
    var parts = new List<string>();
    int depth = 0;
    int start = 0;
    string all = text ?? "";
    for (int i = 0; i <= all.Length; i++) {
      char c = i < all.Length ? all[i] : ',';
      if (c is '<' or '(') {
        depth++;
      } else if (c is '>' or ')') {
        depth--;
      } else if (c == ',' && depth <= 0) {
        string part = all[start..i].Trim();
        if (part.Length > 0) {
          parts.Add(part);
        }
        start = i + 1;
      }
    }
    return parts;
  }
}
