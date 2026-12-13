using dfparser;

namespace dfcompiler;

// The files of a compilation share one line numbering: the lines of file i start at i * Stride, so every node knows its file
// through its line. File 0 is the root file, whose lines keep their own numbers.
static class SourceMap {
  public const int Stride = 100000;
  static readonly List<string> files = new();

  public static int Add(string path) {
    files.Add(path);
    return files.Count - 1;
  }

  public static int Base(int index) => index * Stride;

  // a new compile in the same process (--check-each): nothing of the previous program stays
  public static void Reset() {
    files.Clear();
    libraries.Clear();
    libraryRoots.Clear();
    namespaces.Clear();
    hiddenNames.Clear();
    hiddenPattern = null;
    declNamespaces.Clear();
    remapped.Clear();
  }

  // the library each file belongs to (its folder name), for the files of the libraries only; the program and the stdlib have none
  static readonly Dictionary<int, string> libraries = new();
  static readonly HashSet<int> libraryRoots = new();

  public static void SetLibrary(int index, string library, bool isRoot) {
    libraries[index] = library;
    if (isRoot) {
      libraryRoots.Add(index);
    }
  }

  public static string? LibraryOf(int line) => libraries.TryGetValue(line / Stride, out var library) ? library : null;

  // the lib.df at the top of a library (spec 16)
  public static bool IsLibraryRoot(int line) => libraryRoots.Contains(line / Stride);

  // the namespace of each file (lower case, "" for a program without one), for the internal visibility (spec 1.6.1)
  static readonly Dictionary<int, string> namespaces = new();

  public static void SetNamespace(int index, string ns) => namespaces[index] = ns;

  public static string? NamespaceOf(int line) => namespaces.TryGetValue(line / Stride, out var ns) ? ns : null;

  // a name declared in several namespaces has a hidden name (spec 16): the messages show it qualified, the printing as written
  static readonly Dictionary<string, (string Shown, string Simple)> hiddenNames = new();
  static System.Text.RegularExpressions.Regex? hiddenPattern;

  public static void AddName(string hidden, string shown, string simple) {
    hiddenNames[hidden] = (shown, simple);
    hiddenPattern = null;
  }

  public static string ShowNames(string text) {
    if (hiddenNames.Count == 0) {
      return text;
    }
    hiddenPattern ??= new System.Text.RegularExpressions.Regex(@"\b(" + string.Join("|", hiddenNames.Keys.OrderByDescending(k => k.Length)
      .Select(System.Text.RegularExpressions.Regex.Escape)) + @")\b");
    return hiddenPattern.Replace(text, match => hiddenNames[match.Value].Shown);
  }

  // the namespace of every top-level declaration of the program, by its name in the merged program (for the hash, spec 6.2.1)
  static readonly Dictionary<string, string> declNamespaces = new();

  public static void AddDecl(string name, string ns) => declNamespaces[name] = ns;

  public static string? DeclNamespace(string name) => declNamespaces.TryGetValue(name, out var ns) ? ns : null;

  // the root namespaces of the compiled Dflat libraries the build reads (not the bindings): an interface written by a library imports the
  // ones of their namespaces it names (spec 15.8)
  static readonly HashSet<string> dflatLibraryRoots = new(StringComparer.OrdinalIgnoreCase);

  public static void AddDflatLibraryRoot(string ns) => dflatLibraryRoots.Add(ns);

  public static bool InDflatLibrary(string ns) => dflatLibraryRoots.Any(root => ns.Equals(root, StringComparison.OrdinalIgnoreCase)
    || ns.StartsWith(root + ".", StringComparison.OrdinalIgnoreCase));

  public static string PrintName(string name) => hiddenNames.TryGetValue(name, out var found) ? found.Simple : name;

  public static string? QualifiedName(string name) => hiddenNames.TryGetValue(name, out var found) ? found.Shown : null;

  public static int RealLine(int line) => line % Stride;

  // the lines of an interface that come from another file (the C variadic part of a binding comes from its .dfbind, spec 22): the
  // messages name that file and line
  static readonly Dictionary<int, (string Path, int Line)> remapped = new();

  public static void Remap(int line, string path, int real) => remapped[line] = (path, real);

  // the full path and the line of a line of the merged program (the #line of a debug build)
  public static (string Path, int Line) Place(int line) {
    var (path, real) = Shown(line);
    return (System.IO.Path.GetFullPath(path), real);
  }

  static (string Path, int Line) Shown(int line) => remapped.TryGetValue(line, out var place) ? place : (FileOf(line), RealLine(line));

  // the name of the file of a line, without its folder (the stack trace of a debug build, spec 15.2)
  public static string FileName(int line) => Path.GetFileName(Shown(line).Path);

  public static string FullPathOf(int line) => FileOf(line);

  static string FileOf(int line) {
    int index = line / Stride;
    return index < files.Count ? files[index] : files[0];
  }

  // "file(line)" and "file(line,col)"
  public static string Where(int line) => $"{Shown(line).Path}({Shown(line).Line})";

  // "name.df(line)", without the folder: a place named inside a message
  public static string Short(int line) => $"{Path.GetFileName(Shown(line).Path)}({Shown(line).Line})";

  public static string Where(int line, int col) => $"{Shown(line).Path}({Shown(line).Line},{col})";

  // a warning "(line): warning ..." of the lexer, the parser or the code generator, with its file
  public static string Fix(string warning) {
    int close = warning.IndexOf(')');
    if (warning.StartsWith('(') && close > 1 && int.TryParse(warning[1..close], out int line)) {
      return Where(line) + ShowNames(warning[(close + 1)..]);
    }
    return files[0] + ShowNames(warning);
  }
}

// an error of the loading of the files that is already written with its place
sealed class SourceException : Exception {
  public SourceException(string message) : base(message) {
  }
}

// Reads the root file and every file it reaches through `import` (spec 16): the roots are the folder of the program, the libraries
// given with include= and the stdlib. A multi-file project also compiles the other files of the folder of the root file. The files are
// merged into one program: the other files first, the root file last.
sealed partial class SourceLoader {
  sealed class SourceRoot {
    public SourceRoot(string folder, string ns, string what) {
      Folder = folder;
      Namespace = ns;
      What = what;
    }

    public string Folder { get; }
    public string? LibName { get; init; }   // a library: the name of its .dsprj, used by import lib (spec 16)
    public bool Compiled { get; init; }     // a compiled library: its namespaces come from its .dflib (spec 15.8)
    public bool Binding { get; init; }      // a built binding (spec 22): its namespace may be inside the one of the library that uses it
    public string Namespace { get; }    // lower case; "" for a program without a namespace line
    public string What { get; }         // for the messages
  }

  sealed class SourceFile {
    public SourceFile(string path, Node tree, int index) {
      Path = path;
      Tree = tree;
      Index = index;
    }

    public int Index { get; }
    public string Path { get; }
    public HashSet<string> ImportedLibs { get; } = new(StringComparer.OrdinalIgnoreCase);   // import lib <name> of a Dflat library (spec 16)
    public Node Tree { get; }
    public string Namespace { get; set; } = "";
  }

  static readonly HashSet<string> RootFileNames = new(StringComparer.OrdinalIgnoreCase) { "main.df", "program.df", "lib.df" };

  readonly IReadOnlyDictionary<string, PpVariable> variables;
  readonly IReadOnlyDictionary<string, PpValue> projectVariables;
  readonly Dictionary<string, SourceFile> parsed = new(StringComparer.OrdinalIgnoreCase);
  readonly HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
  readonly List<SourceFile> order = new();
  readonly List<SourceRoot> roots = new();

  // the Dflat libraries of the compilation: name, folder and root namespace (spec 16, 15.8)
  public IEnumerable<(string Name, string Folder, string Namespace)> DflatLibraries =>
    roots.Where(root => root.LibName != null).Select(root => (root.LibName!, root.Folder, root.Namespace));
  SourceFile? rootFile;

  public SourceLoader(IReadOnlyDictionary<string, PpVariable> variables, IReadOnlyDictionary<string, PpValue> projectVariables) {
    this.variables = variables;
    this.projectVariables = projectVariables;
  }

  // a library build (spec 19, 15.8): the root file is lib.df of the library itself; its name (name= of its project, or the fallback of spec 16)
  public bool LibraryBuild { get; init; }
  public string? LibraryBuildName { get; set; }

  // the warnings with their files, ready to print
  public List<string> Warnings { get; } = new();

  // the libraries reached through an import: their root namespace and folder
  public Dictionary<string, string> ImportedLibraries { get; } = new();

  // a multi-file compilation: a project whose root file is main.df, program.df or lib.df (spec 16)
  public static bool IsMultiFile(string? projectFile, string rootPath) {
    return projectFile != null && RootFileNames.Contains(System.IO.Path.GetFileName(rootPath));
  }

  // a binding build (spec 22): the .dfbind is the root file of a library
  public CLibrary? BindingBuild { get; private set; }

  public Node Load(string rootPath, bool multiFile, IReadOnlyList<string> libdirs, string? projectFile) {
    if (rootPath.EndsWith(".dfbind", StringComparison.OrdinalIgnoreCase)) {
      return LoadBinding(rootPath, libdirs);
    }
    rootFile = Parse(rootPath, displayPath: rootPath);
    if (multiFile && Namespaces(rootFile).Count == 0) {
      int firstLine = rootFile.Tree.Children.Count > 0 ? rootFile.Tree.Children[0].Line : 1;
      throw new CompileException("the root file of a multi-file project declares its namespace (namespace <name>)", firstLine);
    }
    string rootNs = RootNamespace(rootFile, "the root file");
    rootFile.Namespace = rootNs;
    string rootFolder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(rootPath))!;
    compilationFolder = System.IO.Path.Combine(rootFolder, ".compilation");   // the binaries taken out of a .dfc (spec 15.8)
    if (multiFile) {
      // a folder is a program or a library: one root file only (spec 16)
      var rootFiles = RootFileNames.Where(rootName => File.Exists(System.IO.Path.Combine(rootFolder, rootName))).OrderBy(rootName => rootName).ToList();
      if (rootFiles.Count > 1) {
        throw new SourceException($"{rootPath}: error: a folder has one root file only, program.df, main.df or lib.df: it has {string.Join(" and ", rootFiles)} (spec 16)");
      }
    }
    projectFolder = projectFile != null ? System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(projectFile))! : rootFolder;   // where the libraries are (spec 22)
    if (LibraryBuild) {
      if (Namespaces(rootFile).Count == 0) {
        throw new SourceException($"{rootPath}: error: the root file of a library declares its root namespace");
      }
      if (string.IsNullOrEmpty(LibraryBuildName)) {
        LibraryBuildName = rootNs[(rootNs.LastIndexOf('.') + 1)..];   // the fallback of spec 16
        Warnings.Add($"{projectFile ?? rootPath}: warning L1: the library {rootFolder} has no name (name= in its own .dsprj): it takes {LibraryBuildName}, the last part of its namespace (spec 16)");
      }
      roots.Add(new SourceRoot(rootFolder, rootNs, "the library " + LibraryBuildName) { LibName = LibraryBuildName });
    } else {
      roots.Add(new SourceRoot(rootFolder, rootNs, "the program"));
    }
    roots.Add(new SourceRoot("", "root", "the standard library"));

    // the libraries are found by their name in the project folder and in the folders of libdirs (spec 22)
    LibraryFolders.Add(projectFolder);
    SingleFileScan = !multiFile;
    if (multiFile) {
      foreach (string folder in libdirs) {
        if (!Directory.Exists(folder)) {
          throw new SourceException($"{projectFile}: error: the libdirs folder {folder} does not exist");
        }
        LibraryFolders.Add(System.IO.Path.GetFullPath(folder));
      }
    } else if (libdirs.Count > 0) {
      Warnings.Add($"{projectFile}: warning L2: libdirs= is ignored in a single-file compilation (the root file is not main.df, program.df or lib.df)");
    }
    CheckOverlaps();

    // a multi-file project also compiles the other files of the folder of the root file; a single file ignores them
    if (multiFile) {
      foreach (string sibling in Directory.GetFiles(rootFolder, "*.df").OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
        var file = Parse(sibling, sibling);
        if (file != rootFile) {
          file.Namespace = FileNamespace(file, rootNs);
          Visit(file, multiFile);
        }
      }
    }
    Visit(rootFile, multiFile);
    if (LibraryBuild) {
      // a built library holds all its namespaces, not only the ones lib.df imports: a program can import any of them (spec 15.8)
      foreach (string source in Directory.GetFiles(rootFolder, "*.df", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
        string relative = System.IO.Path.GetRelativePath(rootFolder, System.IO.Path.GetDirectoryName(source)!);
        if (relative.Split(System.IO.Path.DirectorySeparatorChar).Any(part => part.StartsWith('.') && part != "." || part.StartsWith("build."))) {
          continue;   // .compilation and the build folders
        }
        var file = Parse(source, source);
        if (file != rootFile && !visited.Contains(file.Path)) {
          // the namespace of its folder: the root namespace plus the folders below the library (spec 16)
          string folderNs = relative == "." ? rootNs : rootNs + "." + relative.Replace(System.IO.Path.DirectorySeparatorChar, '.').ToLowerInvariant();
          file.Namespace = FileNamespace(file, folderNs);
          Visit(file, multiFile);
        }
      }
    }
    VisitRequiredDeclarations(multiFile);

    return Finish(multiFile);
  }

  // vec<VkBuffer> in the stdlib line of a library: the program writes that copy for it (spec 15.8), so it needs the declarations of the
  // libraries the library requires (VkBuffer of vulkan) even when it does not import them. They are read, not imported: CheckLibraryImported
  // still refuses an import of their namespaces without import lib
  void VisitRequiredDeclarations(bool multiFile) {
    var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var queue = new Queue<CompiledLibrary>(CompiledLibraries.Where(library => library.Stdlib.Any(part => part.Contains('<'))));
    while (queue.Count > 0) {
      var library = queue.Dequeue();
      foreach (var (required, _, _) in library.Requires) {
        if (!done.Add(required) || CompiledLibraries.FirstOrDefault(other => string.Equals(other.Name, required, StringComparison.OrdinalIgnoreCase)) is not CompiledLibrary found) {
          continue;
        }
        string ns = found.Namespace.ToLowerInvariant();
        // its root namespace and the ones below it (a compiled Dflat library has one part per namespace)
        foreach (var file in libraryFiles.Select(entry => (entry.Key, Files: new List<SourceFile> { entry.Value })).Concat(compiledFiles.Select(entry => (entry.Key, Files: entry.Value)))
            .Where(entry => entry.Key == ns || entry.Key.StartsWith(ns + ".")).SelectMany(entry => entry.Files).ToList()) {
          Visit(file, multiFile);
        }
        queue.Enqueue(found);
      }
    }
  }

  // the binding of a C library built into a library (spec 22): its .dfbind is the root file; its folder is where the .dflib goes
  Node LoadBinding(string bindPath, IReadOnlyList<string> libdirs) {
    string folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(bindPath))!;
    projectFolder = folder;
    compilationFolder = System.IO.Path.Combine(folder, ".compilation");
    LibraryFolders.Add(folder);
    LibraryFolders.AddRange(libdirs.Select(System.IO.Path.GetFullPath));
    rootFile = ParseDflib(bindPath, 1, out var binding);
    BindingBuild = binding;
    LibraryBuildName = binding.Name;
    roots.Add(new SourceRoot(folder, binding.Namespace, "the library " + binding.Name) { LibName = binding.Name, Binding = true });
    roots.Add(new SourceRoot("", "root", "the standard library"));
    SourceMap.SetLibrary(rootFile.Index, binding.Name, false);
    Visit(rootFile, true);
    return Finish(true);
  }

  Node Finish(bool multiFile) {
    var rootFile = this.rootFile!;
    // a fully qualified name brings in its namespace without an import (spec 16); then the names are resolved
    LoadQualified(multiFile);
    order.Remove(rootFile);
    order.Add(rootFile);
    // a trait that extends Registrable gets its registry in its own file, before the names are resolved (spec 11.2.1, Registries.cs)
    Registries.Clear();
    foreach (var file in order.Where(file => !compiledFiles.Values.Any(parts => parts.Contains(file)) && !libraryFiles.ContainsValue(file)).ToList()) {
      foreach (var trait in file.Tree.Children.Where(child => child.Kind == "Trait" && Registries.ExtendsRegistrable(child)).ToList()) {
        Registries.Declare(file.Tree, trait);
      }
    }
    ResolveNames();

    // import Root.Tasks in any file turns on the multitasking runtime (spec 20.0): DF_TASKS in the generated C
    TasksImported = order.Any(file => file.Tree.Children.Any(statement => statement.Kind == "Import"
      && string.Equals(statement.Text, "root.tasks", StringComparison.OrdinalIgnoreCase)));

    // the program: the imported files first (their declarations are seen before they are used), then the root file
    var program = rootFile.Tree;
    var merged = new List<Node>();
    foreach (var file in order) {
      merged.AddRange(file.Tree.Children.Where(statement => statement.Kind != "Import"));
    }
    program.Children.Clear();
    program.Children.AddRange(merged);
    return program;
  }

  // preprocessor, lexer and parser of one file; its lines are numbered from its place in the source map
  SourceFile Parse(string path, string displayPath) {
    string full = System.IO.Path.GetFullPath(path);
    if (parsed.TryGetValue(full, out var known)) {
      return known;
    }
    int index = SourceMap.Add(displayPath);
    int lineBase = SourceMap.Base(index);
    var preprocessor = new Preprocessor(variables, projectVariables);
    string text;
    try {
      text = preprocessor.Process(File.ReadAllText(full));
    } catch (DfException ex) {
      throw new DfException(ex.Message, lineBase + ex.Line, ex.Col);
    }
    if (text.Count(c => c == '\n') >= SourceMap.Stride - 1) {
      throw new SourceException($"{displayPath}: error: a file can have at most {SourceMap.Stride - 2} lines");
    }
    var lexer = new Lexer(text, lineBase + 1);
    var parser = new Parser(lexer.Tokenize());
    var tree = parser.ParseProgram();
    if (full.EndsWith(".df", StringComparison.OrdinalIgnoreCase)) {
      ApplyFileHeader(tree, full);
    }
    ResolveEmbeds(tree, full);
    Warnings.AddRange(preprocessor.Warnings.Select(warning => SourceMap.Fix(Shift(warning, lineBase))));
    Warnings.AddRange(lexer.Warnings.Concat(parser.Warnings).Select(SourceMap.Fix));
    var file = new SourceFile(full, tree, index);
    parsed[full] = file;
    return file;
  }

  // embed "<file>" (spec 16.3): the file relative to the source file, otherwise the only file with that name in the project folder and
  // its subfolders (the project of the source: the nearest folder above it with a .dsprj); the node gets the full path
  void ResolveEmbeds(Node node, string sourcePath) {
    if (node.Kind == "Embed" && node.Text!.StartsWith('"')) {
      string name = node.Text[1..^1].Replace("\\\\", "\\").Replace('\\', '/');
      string sourceFolder = System.IO.Path.GetDirectoryName(sourcePath)!;
      string near = System.IO.Path.GetFullPath(System.IO.Path.Combine(sourceFolder, name));
      if (File.Exists(near)) {
        node.Text = near;
      } else {
        string project = EmbedProjectFolder(sourceFolder);
        string suffix = "/" + name.TrimStart('/');
        var found = Directory.EnumerateFiles(project, System.IO.Path.GetFileName(name), SearchOption.AllDirectories)
          .Where(file => file.Replace('\\', '/').EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            && !file.Replace('\\', '/').Contains("/.compilation/"))
          .ToList();
        if (found.Count == 0) {
          throw new CompileException($"embed: the file '{name}' is not found next to the source file or in its project folder and subfolders (spec 16.3)", node.Line);
        }
        if (found.Count > 1) {
          throw new CompileException($"embed: the project folder has {found.Count} files '{name}' ({string.Join(", ", found)}); write the path from the source file (spec 16.3)", node.Line);
        }
        node.Text = System.IO.Path.GetFullPath(found[0]);
      }
    }
    foreach (var child in node.Children) {
      ResolveEmbeds(child, sourcePath);
    }
  }

  string EmbedProjectFolder(string sourceFolder) {
    for (var dir = new DirectoryInfo(sourceFolder); dir != null; dir = dir.Parent) {
      if (dir.EnumerateFiles("*.dsprj").Any()) {
        return dir.FullName;
      }
    }
    return projectFolder != "" ? projectFolder : sourceFolder;
  }

  // the files whose header says unsafe (spec 16.2, 12.1)
  public HashSet<string> UnsafeFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

  static readonly HashSet<string> HeaderKinds = new() { "Namespace", "NamespaceLocal", "Import", "ImportGroup", "ImportLib", "FileUnsafe" };

  // the header of a file (spec 16.2): namespace, then the import lines and the unsafe line in any order, before the first line of code. An
  // unsafe header makes every function and class of the file unsafe, as if each were marked (spec 12.1)
  void ApplyFileHeader(Node tree, string path) {
    Node? firstCode = null;
    bool unsafeFile = false;
    foreach (var child in tree.Children) {
      if (!HeaderKinds.Contains(child.Kind)) {
        firstCode ??= child;
        continue;
      }
      if (firstCode != null && child.Kind != "Namespace" && child.Kind != "NamespaceLocal") {
        string what = child.Kind == "FileUnsafe" ? "unsafe" : child.Kind == "ImportLib" ? "import lib" : "import";
        throw new CompileException($"{what} goes in the header of the file, after namespace and before the first line of code (spec 16.2)", child.Line);
      }
      unsafeFile |= child.Kind == "FileUnsafe";
    }
    if (FindNested(tree, "FileUnsafe", true) is Node nested) {
      throw new CompileException("unsafe alone on a line goes in the header of the file (spec 16.2); a block is unsafe { ... }", nested.Line);
    }
    tree.Children.RemoveAll(child => child.Kind == "FileUnsafe");
    if (!unsafeFile) {
      return;
    }
    UnsafeFiles.Add(path);
    foreach (var declaration in tree.Children) {
      if (declaration.Kind is "Fun" or "Class") {
        MarkUnsafe(declaration);
      } else if (declaration.Kind is "Struct" or "Trait") {
        foreach (var member in declaration.Children.Where(member => member.Kind is "Fun" or "Constructor")) {
          MarkUnsafe(member);   // the methods of a struct or a trait, one by one
        }
      }
    }
  }

  static void MarkUnsafe(Node declaration) {
    var mods = declaration.Children.FirstOrDefault(child => child.Kind == "Mods");
    if (mods == null) {
      declaration.Children.Insert(0, new Node("Mods", new Token(TokenKind.Ident, "unsafe", declaration.Line, 1), "unsafe"));
    } else if (mods.Text?.Split(' ').Contains("unsafe") != true) {
      mods.Text = string.IsNullOrEmpty(mods.Text) ? "unsafe" : mods.Text + " unsafe";
    }
  }

  // the first node of that kind below the top level of the tree (nested: not the children of the root)
  static Node? FindNested(Node node, string kind, bool root) {
    foreach (var child in node.Children) {
      if (!root && child.Kind == kind) {
        return child;
      }
      if (FindNested(child, kind, false) is Node found) {
        return found;
      }
    }
    return null;
  }

  // the preprocessor counts the lines of its file from 1
  static string Shift(string warning, int lineBase) {
    int close = warning.IndexOf(')');
    if (warning.StartsWith('(') && close > 1 && int.TryParse(warning[1..close], out int line)) {
      return $"({lineBase + line}){warning[(close + 1)..]}";
    }
    return warning;
  }

  static List<Node> Namespaces(SourceFile file) {
    var found = file.Tree.Children.Where(statement => statement.Kind is "Namespace" or "NamespaceLocal").ToList();
    if (found.Count > 1) {
      throw new CompileException("a file has one namespace line only", found[1].Line);
    }
    return found;
  }

  // the namespace written in a root file; a program without it has the empty namespace
  static string RootNamespace(SourceFile file, string what) {
    var found = Namespaces(file);
    if (found.Count == 0) {
      return "";
    }
    if (found[0].Kind == "NamespaceLocal") {
      throw new CompileException($"{what} declares its namespace explicitly: namespace local needs a root namespace to start from", found[0].Line);
    }
    return found[0].Text!.ToLowerInvariant();
  }

  // the libraries the files import with import lib (not the ones they require): the requires: lines of a library build (spec 22)
  public HashSet<string> DirectLibraries { get; } = new(StringComparer.OrdinalIgnoreCase);

  // two roots with the same namespace, or one inside the other (the stdlib included), are an error
  void CheckOverlaps() {
    for (int i = 0; i < roots.Count; i++) {
      for (int j = i + 1; j < roots.Count; j++) {
        string a = roots[i].Namespace, b = roots[j].Namespace;
        if (a == "" || b == "" || roots[i].Binding || roots[j].Binding) {
          continue;   // a binding of a library has its namespace inside the one of the library (gfx.glfw for gfx)
        }
        if (a == b || a.StartsWith(b + ".") || b.StartsWith(a + ".")) {
          throw new SourceException($"error: the namespace '{a}' of {roots[i].What} and '{b}' of {roots[j].What} overlap: "
            + "two roots cannot have the same namespace or one inside the other");
        }
      }
    }
  }

  // a file and, before it, everything it imports
  void Visit(SourceFile file, bool multiFile) {
    if (!visited.Add(file.Path)) {
      return;
    }
    CheckFile(file);
    foreach (var importLib in file.Tree.Children.Where(statement => statement.Kind == "ImportLib").ToList()) {
      // import lib [static|dynamic] <name> [<version>]: the library found by its name, built first when it is a binding (spec 22)
      if (!string.Equals(importLib.Text, LibraryBuildName, StringComparison.OrdinalIgnoreCase)) {
        ResolveLibrary(importLib.Text!, importLib.Children.FirstOrDefault(child => child.Kind == "LibVersion")?.Text,
          importLib.Children.FirstOrDefault(child => child.Kind == "LibKind")?.Text, importLib.Line, null);
        DirectLibraries.Add(importLib.Text!);
      }
      if (roots.FirstOrDefault(root => string.Equals(root.LibName, importLib.Text, StringComparison.OrdinalIgnoreCase)) is SourceRoot dflatLibrary) {
        file.ImportedLibs.Add(dflatLibrary.LibName!);   // a Dflat library: its namespaces can be imported in this file (spec 16)
        // and its root namespace is imported in this file (decided by the user 2026-11-28): the node becomes an import of it, unless the
        // file imports it itself too
        if (file.Tree.Children.Any(statement => statement.Kind == "Import" && string.Equals(statement.Text, dflatLibrary.Namespace, StringComparison.OrdinalIgnoreCase))) {
          file.Tree.Children.Remove(importLib);
        } else {
          importLib.Kind = "Import";
          importLib.Text = dflatLibrary.Namespace;
          importLib.Children.Clear();
        }
        continue;
      }
      throw new CompileException($"the library {importLib.Text} is not known (spec 22)", importLib.Line);
    }
    foreach (var import in file.Tree.Children.Where(statement => statement.Kind == "Import")) {
      string path = import.Text!;
      CheckLibraryImported(file, path, import.Line);
      // a path that is not a folder may name one declaration of the namespace above it (import gfx.Context, spec 16.2): its folder is loaded
      var files = Resolve(path, import.Line, multiFile, quiet: path.Contains('.'))
        ?? Resolve(path[..path.LastIndexOf('.')], import.Line, multiFile, quiet: true)
        ?? (IsUnimportedLibraryNamespace(path)
          ? throw new CompileException($"unknown namespace '{path}': if it is the namespace of a library, import the library first: import lib <name> (spec 16)", import.Line)
          : throw NotFound(path, import.Line, multiFile));
      foreach (var imported in files) {
        Visit(imported, multiFile);
      }
    }
    order.Add(file);
  }

  // only the root file has top-level code
  void CheckFile(SourceFile file) {
    bool isRoot = file == rootFile && !LibraryBuild;   // a library has no top-level code (spec 16)
    // the files of a library know their library (its folder name): its globals are visible only inside it (spec 18.1)
    var library = roots.Where(root => root.What.StartsWith("the library ") && file.Path.StartsWith(root.Folder + System.IO.Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase)).OrderByDescending(root => root.Folder.Length).FirstOrDefault();
    bool isLibraryRoot = library != null && string.Equals(file.Path, System.IO.Path.Combine(library.Folder, "lib.df"), StringComparison.OrdinalIgnoreCase);
    if (library != null) {
      SourceMap.SetLibrary(file.Index, library.LibName ?? System.IO.Path.GetFileName(library.Folder), isLibraryRoot);
    }
    // atLibStart { } and atLibEnd { } of lib.df: hidden functions of the library, run at program start and end (spec 15.8, 14.2)
    for (int index = 0; index < file.Tree.Children.Count; index++) {
      var statement = file.Tree.Children[index];
      if (statement.Kind is "AtLibStart" or "AtLibEnd" && !isLibraryRoot) {
        string which = statement.Kind == "AtLibStart" ? "atLibStart is the startup code" : "atLibEnd is the end code";
        throw new CompileException($"{which} of a library: it is written only in lib.df (spec 15.8)", statement.Line);
      }
      if (isLibraryRoot && statement.Kind == "AtEnd") {
        throw new CompileException("the end code of a library is written atLibEnd { } (spec 14.2, 15.8)", statement.Line);
      }
      if (isLibraryRoot && statement.Kind is "AtLibStart" or "AtLibEnd") {
        bool start = statement.Kind == "AtLibStart";
        if (file.Tree.Children.Take(index).Any(other => start ? other.Kind == "Fun" && other.Text == "__libstart" : other.Kind == "Fun" && other.Text == "__libend")) {
          throw new CompileException($"a library has one {(start ? "atLibStart" : "atLibEnd")} block (spec 15.8)", statement.Line);
        }
        var fun = new Node("Fun", new Token(TokenKind.Ident, "", statement.Line, 0), start ? "__libstart" : "__libend");
        fun.Add(new Node("Params", new Token(TokenKind.Op, "(", statement.Line, 0)));
        fun.Add(statement.Children.First(child => child.Kind == "Block"));
        fun.Add(new Node(start ? "LibStart" : "LibEnd", new Token(TokenKind.Ident, "", statement.Line, 0), library!.LibName ?? System.IO.Path.GetFileName(library.Folder)));
        file.Tree.Children[index] = fun;
      }
    }
    foreach (var statement in file.Tree.Children) {
      bool compiled = library?.Compiled == true;   // the declarations of a .dfi: its globals and variables (spec 15.8)
      if (!isRoot && !isLibraryRoot && !compiled && statement.Kind == "Decl"
          && statement.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("global") == true) {
        throw new CompileException("a global can be declared only in the root file (program.df, main.df or lib.df) (spec 18.1)", statement.Line);
      }
      bool declaration = statement.Kind is "Fun" or "Alias" or "Enum" or "Class" or "Trait" or "GenericSet" or "Struct" or "Handle"
        or "Namespace" or "NamespaceLocal" or "Import" or "ImportLib" || IsConst(statement)
        || statement.Kind == "Decl" && statement.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("global") == true   // a global of a library (spec 18.1)
        || (isLibraryRoot || compiled) && statement.Kind == "Decl";   // a variable of a library: its state (spec 16)
      if (!isRoot && !declaration) {
        throw new CompileException("only the root file can have top-level code: this file can have only declarations", statement.Line);
      }
      if (!isRoot && statement.Kind == "Fun" && statement.Text == "main") {
        throw new CompileException("main can be only in the root file", statement.Line);
      }
    }
  }

  static string Show(string ns) => ns == "" ? "(none)" : ns;

  static bool IsConst(Node statement) {
    return statement.Kind == "Decl"
      && statement.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("const") == true;
  }

  // import a.b.c: the root whose namespace starts the path, then down its folders; all the .df files of the folder
  // quiet: a qualified name that may not be a namespace gives null instead of an error
  // a namespace of a library is known to a file only after import lib <name> (spec 16); the files of the library itself see it
  void CheckLibraryImported(SourceFile file, string path, int line) {
    string lower = path.ToLowerInvariant();
    var root = roots.Where(root => root.LibName != null && (lower == root.Namespace || lower.StartsWith(root.Namespace + "."))).OrderByDescending(root => root.Namespace.Length).FirstOrDefault();
    if (root == null || file.ImportedLibs.Contains(root.LibName!)
        || file.Path.StartsWith(root.Folder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
      return;
    }
    throw new CompileException($"unknown namespace '{path}': if it is the namespace of a library, import the library first: import lib <name> (spec 16)", line);
  }

  List<SourceFile>? Resolve(string name, int line, bool multiFile, bool quiet = false) {
    string lower = name.ToLowerInvariant();
    // the namespace of an imported C library (spec 22) and of a compiled Dflat library (from its .dfi, spec 15.8); a library and the
    // binding it requires can share their namespace (the Network library and sockets.dfbind): both
    var found = new List<SourceFile>();
    if (libraryFiles.TryGetValue(lower, out var libraryFile)) {
      found.Add(libraryFile);
    }
    if (compiledFiles.TryGetValue(lower, out var compiledParts)) {
      found.AddRange(compiledParts);
    }
    if (found.Count > 0) {
      return found;
    }
    SourceRoot? best = null;
    foreach (var root in roots) {
      bool matches = root.Namespace == "" || lower == root.Namespace || lower.StartsWith(root.Namespace + ".");
      if (matches && (best == null || root.Namespace.Length > best.Namespace.Length)) {
        best = root;
      }
    }
    if (best == null) {
      return quiet ? null : throw NotFound(name, line, multiFile);
    }
    if (best.Namespace == "root") {
      return new List<SourceFile>();   // the stdlib is part of the compiler
    }
    if (best.Compiled) {
      return quiet ? null : throw NotFound(name, line, multiFile);   // not a namespace of its .dfi
    }
    string rest = best.Namespace == "" ? lower : lower == best.Namespace ? "" : lower[(best.Namespace.Length + 1)..];
    string folder = best.Folder;
    var segments = new List<string>();
    foreach (string segment in rest.Split('.', StringSplitOptions.RemoveEmptyEntries)) {
      var matching = Directory.GetDirectories(folder)
        .Where(dir => string.Equals(System.IO.Path.GetFileName(dir), segment, StringComparison.OrdinalIgnoreCase)).ToList();
      if (matching.Count > 1) {
        throw new CompileException($"the folders {string.Join(" and ", matching.Select(System.IO.Path.GetFileName))} differ only by case", line);
      }
      if (matching.Count == 0) {
        return quiet ? null : throw NotFound(name, line, multiFile);
      }
      folder = matching[0];
      segments.Add(System.IO.Path.GetFileName(folder));
    }
    string expected = string.Join(".", new[] { best.Namespace }.Concat(segments.Select(s => s.ToLowerInvariant())).Where(s => s != ""));
    if (quiet && Directory.GetFiles(folder, "*.df").Length == 0) {
      return null;
    }
    if (best.What.StartsWith("the library ")) {
      ImportedLibraries[best.Namespace] = best.Folder;
    }
    var files = new List<SourceFile>();
    foreach (string path in Directory.GetFiles(folder, "*.df").OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
      var file = Parse(path, path);
      file.Namespace = FileNamespace(file, expected);
      files.Add(file);
    }
    if (files.Count == 0) {
      throw new CompileException($"the folder of the namespace '{name}' has no .df file", line);
    }
    return files;
  }

  // a file of a folder is in the namespace of the folder: written in full or as namespace local
  string FileNamespace(SourceFile file, string expected) {
    if (file == rootFile) {
      return file.Namespace;
    }
    var found = Namespaces(file);
    int firstLine = file.Tree.Children.Count > 0 ? file.Tree.Children[0].Line : SourceMap.Base(0);
    if (found.Count == 0) {
      throw new CompileException($"this file needs the line namespace {Show(expected)} (or namespace local)", firstLine);
    }
    if (found[0].Kind == "Namespace" && found[0].Text!.ToLowerInvariant() != expected) {
      throw new CompileException($"the namespace of this file is the one of its folder: {Show(expected)}, not {found[0].Text}", found[0].Line);
    }
    return expected;
  }

  static CompileException NotFound(string name, int line, bool multiFile) {
    string hint = multiFile ? "" : " (a single-file compilation can import only its own subfolders and the stdlib)";
    return new CompileException($"cannot find the namespace '{name}'{hint}", line);
  }
}
