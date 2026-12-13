using System.Diagnostics;
using dfparser;

namespace dfcompiler;

public static class Program {
  public const string Version = "0.0.351alpha";

  // the version of the specification this compiler was built for: the variable `version` of the preprocessor (spec 19.1)
  public const string LanguageVersion = "0.0.42";

  // the os and cpu pairs the compiler builds for, and the clang triple of each (a target equal to this machine passes none: clang's own default)
  static readonly Dictionary<string, string> Triples = new() {
    ["windows_x64"] = "x86_64-pc-windows-msvc",
    ["windows_x86"] = "i686-pc-windows-msvc",
    ["linux_x64"] = "x86_64-unknown-linux-gnu",
    ["linux_arm64"] = "aarch64-unknown-linux-gnu",
    ["osx_x64"] = "x86_64-apple-darwin",
    ["osx_arm64"] = "arm64-apple-darwin"
  };

  // the native sizes of int and uns that --native-int accepts (Compiler_Options.md), and the ones the compiler builds
  static readonly int[] NativeSizes = { 8, 16, 32, 64, 128, 256 };
  static readonly int[] BuiltNativeSizes = { 32, 64 };

  const string Usage = "usage: dfcompiler <file.df | project.dsprj | folder> [--output <file>] [--target <target>] [--os <os>] [--cpu <cpu>] "
    + "[--native-int <bits>] [--native-real <bits>] [--emit-c] [--cc <path-to-clang>] [--coptlev <0-3>] [--coptmode <size|speed>] [--debug | --release] "
    + "[--programmode <console|window|service>] [--run [-- program arguments]] | --tokens <file.df> | --ast <file.df> | --symbols <file.df> | --version\n"
    + "  target: win-x64 win-x32 linux-x64 linux-arm64 osx-x64 osx-arm64, or CL:<options passed as they are to clang>\n"
    + "  os: windows linux osx; cpu: x86 x64 arm64 (the other cpus of the specification are not supported yet)\n"
    + "  option names are not case sensitive; --run must be the last option, the program arguments follow --";

  // the options of a build, from the command line or from a project file (a value that is null was not given)
  sealed class Settings {
    public string? Source { get; set; }
    public string? Output { get; set; }
    public string? Target { get; set; }
    public string? Os { get; set; }
    public string? Cpu { get; set; }
    public int? NativeInt { get; set; }
    public int? NativeReal { get; set; }
    public string? Cc { get; set; }
    public bool? EmitC { get; set; }
    public int? OptLevel { get; set; }
    public string? OptMode { get; set; }
    public string? Build { get; set; }
    public string? ProgramMode { get; set; }        // --programmode / ProgramMode=: console (default), window, service (spec 19.2)
    public bool Run { get; set; }
    public bool Symbols { get; set; }                // --symbols: print the declarations once they are registered, compile no C (CodeGen.Symbols.cs)
    public string? Dump { get; set; }                // --tokens / --ast: print the tokens or the syntax tree of the file, compile nothing
    public List<string> ProgramArgs { get; } = new();
    public List<string> LibDirs { get; } = new();    // libdirs= / --libdirs: folders added to the scan for libraries (spec 22)
    public List<string> CSources { get; } = new();   // csource= of the project file: C files compiled with the program (temporary, spec 15.9)
    public string? Name { get; set; }                // name= of the project file: the name of a library (spec 16)
    public bool ForceLib { get; set; }               // --force-lib: build the folder as a library (spec 19)
    public bool? EmbedBinaries { get; set; }         // --embed-binaries: a library build gives one .dfpack (spec 15.8)
    public bool? NoLostPrecisionWarning { get; set; }   // --nolostprecisionwarning: no warning for a conversion to a smaller number (spec 3.5.1)
    public Dictionary<string, int> Limits { get; } = new();
    public long? DoubleGrowLimit { get; set; }   // --double-grow-limit 8mb (spec 6.8.2)
    public long? GrowStep { get; set; }          // --fixed-grow-step 64: a vec grows by this many items each time, for small targets (spec 6.8.2)
    public int? GrowExtra { get; set; }          // --further-grow-factor 1.25: what the capacity adds, in thousandths (250)   // --max-vec-copies 32, max-copies=8 ...: the limits of the generated copies (spec 11.3.12)
  }

  // --check-each a.df b.df ...: for the tests of the programs that must not compile. Each file (or project folder) is compiled to C in
  // this same process, one after the other, so .NET starts once for all of them; what each compile prints is written between
  // "==== <file>" and "==== exit <code>"
  static int CheckEach(List<string> inputs) {
    var stdout = Console.Out;
    var stderr = Console.Error;
    foreach (string input in inputs) {
      var captured = new StringWriter();
      int code;
      Console.SetOut(captured);
      Console.SetError(captured);
      try {
        SourceMap.Reset();
        code = Main(new[] { input, "--emit-c" });
      } catch (Exception ex) {
        captured.WriteLine($"internal error: {ex.Message}");
        code = 3;
      } finally {
        Console.SetOut(stdout);
        Console.SetError(stderr);
      }
      stdout.WriteLine($"==== {input}");
      stdout.Write(captured.ToString());
      stdout.WriteLine($"==== exit {code}");
    }
    return 0;
  }

  sealed class UsageException : Exception {
    public UsageException(string message) : base(message) {
    }
  }

  public static int Main(string[] args) {
    if (args.Length > 0 && args[0].Equals("--check-each", StringComparison.OrdinalIgnoreCase)) {
      return CheckEach(args.Skip(1).ToList());
    }
    var cli = new Settings();
    string? input = null;
    try {
      input = ReadCommandLine(args, cli);
    } catch (UsageException ex) {
      Console.Error.WriteLine($"{ex.Message}\n{Usage}");
      return 2;
    }
    if (input == null && args.Length == 1 && args[0].Equals("--version", StringComparison.OrdinalIgnoreCase)) {
      Console.WriteLine($"dfcompiler {Version} (language version {LanguageVersion})");
      return 0;
    }
    if (input == null) {
      Console.Error.WriteLine(Usage);
      return 2;
    }

    // a project file: its options are the defaults, the command line wins (spec 19, Compiler_Options.md)
    var project = new Settings();
    var projectVariables = new Dictionary<string, PpValue>();
    string? projectFile = null;
    if (Directory.Exists(input)) {
      var files = Directory.GetFiles(input, "*.dsprj");
      if (files.Length == 0) {
        Console.Error.WriteLine($"no .dsprj file in the folder {input}");
        return 2;
      }
      if (files.Length > 1) {
        Console.Error.WriteLine($"the folder {input} has several .dsprj files: give the one to use");
        return 2;
      }
      projectFile = files[0];
    } else if (input.EndsWith(".dsprj", StringComparison.OrdinalIgnoreCase)) {
      projectFile = input;
    }
    if (projectFile != null) {
      if (!File.Exists(projectFile)) {
        Console.Error.WriteLine($"file not found: {projectFile}");
        return 2;
      }
      try {
        ReadProject(projectFile, project, projectVariables);
      } catch (UsageException ex) {
        Console.Error.WriteLine($"{ex.Message}");
        return 2;
      }
      if (project.Source == null) {
        // no source=: the root file is the first of program.df, main.df, lib.df in the folder of the project (spec 19)
        string projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFile))!;
        project.Source = new[] { "program.df", "main.df", "lib.df" }.Select(rootName => Path.Combine(projectDir, rootName)).FirstOrDefault(File.Exists);
        if (project.Source == null) {
          Console.Error.WriteLine($"{projectFile}: the project needs the file to compile: source=<file.df>, or a program.df, main.df or lib.df next to it");
          return 2;
        }
      }
    } else {
      cli.Source = input;
    }

    string path = cli.Source ?? project.Source!;
    string? output = cli.Output ?? project.Output;
    string? target = cli.Target ?? project.Target;
    string? cc = cli.Cc ?? project.Cc ?? Environment.GetEnvironmentVariable("DFLAT_CC");
    bool emitOnly = cli.EmitC ?? project.EmitC ?? false;
    int optLevel = cli.OptLevel ?? project.OptLevel ?? 2;
    string optMode = cli.OptMode ?? project.OptMode ?? "speed";
    string build = cli.Build ?? project.Build ?? "debug";
    // debug information for a native debugger only when --debug is written (or build=debug in the project): the default debug build stays
    // optimized and without it (Compiler_Options.md)
    bool debugInfo = (cli.Build ?? project.Build) == "debug";
    CodeGen.DebugInfo = debugInfo;
    bool run = cli.Run;
    // a lib.df root builds a library (spec 19): its binary and its interface (spec 15.8); --force-lib for another root
    // a .dfbind builds the binding of a C library into a library (spec 22)
    bool bindingBuild = path.EndsWith(".dfbind", StringComparison.OrdinalIgnoreCase);
    bool libraryBuild = bindingBuild || string.Equals(Path.GetFileName(path), "lib.df", StringComparison.OrdinalIgnoreCase) || cli.ForceLib || project.ForceLib;
    string? libraryName = null;
    string? libraryInterface = null;   // a library build: its interface, written with its binary
    string? libraryFolder = null;
    bool embedBinaries = cli.EmbedBinaries ?? project.EmbedBinaries ?? false;
    var programArgs = cli.ProgramArgs;

    if (!File.Exists(path)) {
      Console.Error.WriteLine($"file not found: {path}");
      return 2;
    }

    // the os and the cpu: --os / --cpu, then --target, then os= / cpu= of the project, then its target, then this machine;
    // CL:<text> is passed to clang as it is (the os and the cpu then only set the preprocessor and the sizes)
    var (hostOs, hostCpu) = HostOsCpu();
    bool custom = target != null && target.StartsWith("CL:");
    (string? Os, string? Cpu) cliTarget, projectTarget;
    try {
      cliTarget = SplitTarget(cli.Target);
      projectTarget = SplitTarget(project.Target);
    } catch (UsageException ex) {
      Console.Error.WriteLine(ex.Message);
      return 2;
    }
    string os = cli.Os ?? cliTarget.Os ?? project.Os ?? projectTarget.Os ?? hostOs;
    string cpu = cli.Cpu ?? cliTarget.Cpu ?? project.Cpu ?? projectTarget.Cpu ?? hostCpu;
    var cpuInfo = PpVariables.FindCpu(cpu);
    if (!PpVariables.Os.Contains(os)) {
      Console.Error.WriteLine($"unknown os '{os}': use {string.Join(", ", PpVariables.Os)}");
      return 2;
    }
    if (cpuInfo == null) {
      Console.Error.WriteLine($"unknown cpu '{cpu}': use {string.Join(", ", PpVariables.Cpus.Select(c => c.Name))}");
      return 2;
    }
    if (!cpuInfo.Built) {
      Console.Error.WriteLine($"error: <{cpu}> is not yet a supported cpu");
      return 2;
    }
    if (!custom && !Triples.ContainsKey(os + "_" + cpu)) {
      Console.Error.WriteLine($"error: {os} on <{cpu}> is not yet supported");
      return 2;
    }

    // the native size of int and uns: --native-int, then native-int= of the project, then the size of the cpu
    int nativeInt = cli.NativeInt ?? project.NativeInt ?? cpuInfo.Bits;
    // the native size of real and of the unsuffixed real literals: --native-real, then native-real= of the project, then the size of the cpu
    int nativeReal = cli.NativeReal ?? project.NativeReal ?? (cpuInfo.Bits >= 64 ? 64 : 32);
    CodeGen.NativeReal = nativeReal == 64 ? "r64" : "r32";
    CodeGen.NoLostPrecisionWarning = cli.NoLostPrecisionWarning ?? project.NoLostPrecisionWarning ?? false;
    var limits = new Dictionary<string, int>(project.Limits);   // the limits of the generated copies: the command line wins over the project
    foreach (var (limitKey, limitValue) in cli.Limits) {
      limits[limitKey] = limitValue;
    }
    if (!BuiltNativeSizes.Contains(nativeInt)) {
      Console.Error.WriteLine($"error: a native int of {nativeInt} bits is not yet supported (use {string.Join(" or ", BuiltNativeSizes)})");
      return 2;
    }

    string effective = custom ? "custom" : TargetName(os, cpu);
    bool forHost = !custom && os == hostOs && cpu == hostCpu;
    bool forWindows = !custom && os == "windows";

    // the generated C goes to .compilation and the executable to build.<target>, both next to the source file
    string sourceDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
    string name = Path.GetFileNameWithoutExtension(path);
    string cPath = Path.Combine(sourceDir, ".compilation", name + ".c");
    // the name of the executable (Compiler_Options.md, --output): the name of the project, else the name of the project file, else the
    // name of the source file; an output that ends with a separator is a folder that receives it
    string exeName = libraryBuild ? name : project.Name ?? (projectFile != null ? Path.GetFileNameWithoutExtension(projectFile) : name);
    string exeFile = forWindows ? exeName + ".exe" : exeName;
    if (output != null && (output.EndsWith('/') || output.EndsWith('\\'))) {
      output = Path.Combine(output, exeFile);
    }
    output ??= Path.Combine(sourceDir, "build." + effective, exeFile);
    // ProgramMode (spec 19.2): console (the default), window or service; a library has none
    string programMode = libraryBuild ? "console" : cli.ProgramMode ?? project.ProgramMode ?? "console";
    // a window program on macOS is an .app bundle: <name>.app/Contents/MacOS/<name>, with its Info.plist
    string? appBundle = null;
    if (programMode == "window" && !custom && os == "osx") {
      appBundle = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetFileName(output) + ".app");
      output = Path.Combine(appBundle, "Contents", "MacOS", Path.GetFileName(output));
    }

    var importedLibraries = new Dictionary<string, string>();
    var libraryArgs = new List<string>();   // the binaries of the C libraries (spec 22): given to clang after the generated C
    var runFiles = new List<string>();      // ... and the ones copied next to the program
    try {
      // the preprocessor (spec 19.1) builds the code that is compiled; its variables come from the options
      var variables = PpVariables.Build(os, cpu, nativeInt, build, optLevel, optMode, LanguageVersion, nativeReal);
      if (cli.Dump != null) {
        return DumpFile(path, cli.Dump, variables, projectVariables);
      }
      Preprocessor preprocessor;
      try {
        preprocessor = new Preprocessor(variables, projectVariables);
      } catch (DfException ex) {
        Console.Error.WriteLine($"{projectFile}: error: {ex.Message}");
        return 1;
      }
      // the root file and the files it imports (spec 16), merged into one program
      CodeGen.TasksMode = false;   // --check-each compiles many projects in one process
      var loader = new SourceLoader(variables, projectVariables) { Target = effective, LibraryBuild = libraryBuild, LibraryBuildName = project.Name };
      bool multiFile = SourceLoader.IsMultiFile(projectFile, path);
      Node tree;
      try {
        tree = loader.Load(path, multiFile, project.LibDirs.Concat(cli.LibDirs).ToList(), projectFile);
        importedLibraries = loader.ImportedLibraries;
        CodeGen.LinkedLibraries = loader.CompiledLibraries;
        // DFLAT_FORCE_TASKS=1 (environment variable, for the tests): every program gets the multitasking runtime, to check that it changes nothing
        CodeGen.TasksMode = loader.TasksMode || Environment.GetEnvironmentVariable("DFLAT_FORCE_TASKS") == "1";
        if (loader.LibrariesWithoutTasks.FirstOrDefault() is CompiledLibrary withoutTasks) {
          // spec 15.8, 20.0: a library binary built without the multitasking runtime cannot run in a program that has it
          throw new SourceException($"{projectFile}: error: the library {withoutTasks.Name} was built without Root.Tasks, and this program uses it ({(loader.TasksImported ? "import Root.Tasks" : "a library built with Root.Tasks")}): build the library again with import Root.Tasks (spec 15.8)");
        }
        if (!libraryBuild) {
          libraryArgs.AddRange(loader.CompiledLibraries.Select(library => library.Binary));   // the binaries of the compiled libraries (spec 15.8); a library build only archives its own
        }
        CodeGen.OtherTargetNames = loader.OtherTargetNames;
        CodeGen.HiddenNatives = loader.HiddenNatives;
        CodeGen.UnimportedLibraryNamespaces = loader.UnimportedLibraryNamespaces;
        if (!libraryBuild) {
          // the C binaries of the bindings the program links (spec 22), directly or through the libraries that require them
          var cLibraries = loader.CompiledLibraries.Where(library => library.CBinaries.Count > 0).Select(library => {
            var cLibrary = new CLibrary { Name = library.Name, Namespace = library.Namespace, Path = library.DfiPath, Line = library.Line, Kind = library.Kind,
              BinFolder = library.BinPath ?? library.Folder };
            cLibrary.Binaries.AddRange(library.CBinaries);
            return cLibrary;
          }).ToList();
          LibraryBinaries(cLibraries, effective, Path.GetDirectoryName(Path.GetFullPath(projectFile ?? path))!, os, libraryArgs, runFiles, loader.Warnings, loader.FindBinary);
        }
        // the lines the interface of a library build adds to its DFLIB block (spec 15.8, 22)
        CodeGen.InterfaceHeaderLines.Clear();
        CodeGen.BindingFailure = loader.BindingBuild?.Failure;   // the Failure: function of a binding build (spec 22.9)
        if (loader.BindingBuild is CLibrary binding) {
          CodeGen.InterfaceHeaderLines.Add("source: dfbind");
          CodeGen.InterfaceHeaderLines.Add("convention: " + binding.Convention);
          if (binding.Version != null) {
            CodeGen.InterfaceHeaderLines.Add("version: " + binding.Version);
          }
          if (binding.BinPath != null) {
            CodeGen.InterfaceHeaderLines.Add("binpath: " + binding.BinPath);
          }
          foreach (var (binTarget, binKind, binFiles, _) in binding.Binaries) {
            CodeGen.InterfaceHeaderLines.Add($"LibName, {binTarget}, {binKind}: {string.Join(", ", binFiles)}");
          }
          foreach (var (otherName, otherTargets) in loader.OtherTargetNames) {
            CodeGen.InterfaceHeaderLines.Add($"other-target: {otherName} {otherTargets}");
          }
        }
        foreach (var required in loader.CompiledLibraries.Where(library => loader.DirectLibraries.Contains(library.Name))) {
          CodeGen.InterfaceHeaderLines.Add($"requires: {required.Name}{(required.Kind != null ? " " + required.Kind : "")}{(required.Version != null ? " " + required.Version : "")}");
        }
      } finally {
        foreach (var warning in loader.Warnings) {
          Console.Error.WriteLine(warning);
        }
      }
      // the interface of a library (spec 15.8): asked with DFLAT_EMIT_DFI=<library> until the library build exists (step 2, point 5)
      CodeGen.TargetName = effective;
      if (libraryBuild) {
        libraryName = loader.LibraryBuildName;
      }
      CodeGen.LibraryBuild = libraryName;   // null for a program: --check-each compiles many projects in one process
      CodeGen.UnsafeTopLevel = loader.UnsafeFiles.Contains(Path.GetFullPath(path));   // unsafe in the header of the root file (spec 16.2)
      string? dfiLibrary = libraryBuild ? libraryName : Environment.GetEnvironmentVariable("DFLAT_EMIT_DFI");
      (string Name, string Folder, string Namespace)? dfiRoot = dfiLibrary == null ? null : loader.DflatLibraries.Cast<(string Name, string Folder, string Namespace)?>().FirstOrDefault(lib => string.Equals(lib!.Value.Name, dfiLibrary, StringComparison.OrdinalIgnoreCase));
      CodeGen.InterfaceLibrary = dfiRoot?.Name;
      CodeGen.InterfaceNamespace = dfiRoot?.Namespace;
      if (libraryBuild && libraryName != null && !cli.Symbols) {
        // one compiler at a time writes the files of a library: another one may be building it for a project that includes it (LibraryIndex.cs)
        SourceLoader.LockDirectBuild(Path.Combine(dfiRoot?.Folder ?? sourceDir, libraryName + (embedBinaries && !bindingBuild ? ".dfpack" : ".dflib")));
      }
      CodeGen.SymbolsOnly = cli.Symbols;
      var (c, genWarnings) = CodeGen.Compile(tree, build == "release", nativeInt, limits, cli.DoubleGrowLimit ?? project.DoubleGrowLimit ?? 4 * 1024 * 1024, cli.GrowExtra ?? project.GrowExtra ?? 500,
        cli.GrowStep ?? project.GrowStep ?? 0);
      foreach (var warning in genWarnings) {
        Console.Error.WriteLine(SourceMap.Fix(warning));
      }
      if (cli.Symbols) {
        foreach (string line in c.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
          Console.WriteLine(line);   // --symbols: the declarations (CodeGen.Symbols.cs), no C
        }
        return 0;
      }
      Directory.CreateDirectory(Path.GetDirectoryName(cPath)!);
      if (debugInfo) {
        c = DebugLines.Finish(c, cPath);   // the prologues and the code after the functions (DebugLines.cs)
      }
      File.WriteAllText(cPath, c);
      if (libraryBuild) {
        libraryInterface = CodeGen.InterfaceText;   // written when the binary is built (spec 15.8)
        libraryFolder = dfiRoot?.Folder;
      } else if (dfiRoot != null && CodeGen.InterfaceText != null) {
        string dfiPath = Path.Combine(dfiRoot.Value.Folder, dfiRoot.Value.Name + ".dflib");
        File.WriteAllText(dfiPath, CodeGen.InterfaceText);
        Console.WriteLine($"Interface: {dfiPath}");
      }
    } catch (DfException ex) {
      ReportErrors(ex, error => $"{SourceMap.Where(error.Line, error.Col)}: error: {SourceMap.ShowNames(error.Message)}");
      return 1;
    } catch (CompileException ex) {
      Console.Error.WriteLine($"{SourceMap.Where(ex.Line)}: error: {SourceMap.ShowNames(ex.Message)}");
      return 1;
    } catch (SourceException ex) {
      Console.Error.WriteLine(ex.Message);
      return 1;
    }

    Console.WriteLine($"C code: {cPath}");
    if (emitOnly) {
      return 0;
    }


    string? clang = FindClang(cc);
    if (clang == null) {
      Console.Error.WriteLine("clang not found: add it to PATH, set DFLAT_CC, or pass --cc <path>");
      return 1;
    }

    if (!libraryBuild) {
      Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);   // a library writes its binary in <libpath>/<target>/
    }
    // --debug: no optimization unless --coptlev / --coptmode is given, so the lines and the variables stay as written
    string optimization = debugInfo && cli.OptLevel == null && project.OptLevel == null && cli.OptMode == null && project.OptMode == null ? "-O0"
      : optMode == "size" ? "-Os" : "-O" + optLevel;
    var ccArgs = new List<string> {
      "-std=c11", optimization, "-fwrapv", "-Wno-unused-function",
      "-Wno-parentheses-equality", "-Wno-tautological-compare", "-o", output, cPath
    };
    if (debugInfo) {
      // the debug information: CodeView and a .pdb next to the exe on Windows (clang passes /DEBUG to the linker), DWARF elsewhere
      ccArgs.Insert(0, "-g");
      if (forWindows) {
        ccArgs.Insert(1, "-gcodeview");
      }
    }
    foreach (string cSource in project.CSources) {
      if (!File.Exists(cSource)) {
        Console.Error.WriteLine($"{projectFile}: error: the C file {cSource} does not exist");
        return 1;
      }
      ccArgs.Add(cSource);   // the C functions declared with extern fun (spec 15.9)
    }
    ccArgs.AddRange(libraryArgs);
    if (debugInfo) {
      ccArgs.Insert(0, "-DDF_KEEP_DEAD");   // --debug: an object that ends keeps its memory, marked dead (Runtime df_drop)
    }
    if (build == "release") {
      ccArgs.Insert(0, "-DDF_RELEASE");   // an index outside a collection is a panic (spec 6.1)
    }
    if (programMode != "console") {
      ccArgs.Insert(0, "-DDF_PROGRAM_QUIET");   // window and service: nothing printed, the input at its end (spec 19.2)
      if (forWindows) {
        ccArgs.Add("-Wl,/subsystem:windows,/entry:mainCRTStartup");   // no console window; main stays the entry point
      }
    }
    if (custom) {
      // the text after CL: as it is, split at the spaces; nothing else is added for the target
      ccArgs.AddRange(target!["CL:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries));
    } else {
      if (!forHost) {
        ccArgs.Insert(0, "--target=" + Triples[os + "_" + cpu]);
      }
      if (forWindows) {
        ccArgs.Insert(0, "-D_CRT_SECURE_NO_WARNINGS");
      } else {
        ccArgs.Add("-lm");
        if (CodeGen.TasksMode) {
          ccArgs.Add("-pthread");   // the threads of Root.Tasks (spec 20)
        }
      }
    }
    // the system headers (windows.h above all) come from a header precompiled once for this clang and these flags: parsing them is
    // a large part of the time of a small program. Only for a program alone (no C files, no libraries, no CL: target)
    if (libraryBuild) {
      // a .dfpack takes the binary inside: it is built in .compilation; otherwise in <target>/ next to the .dflib; the binary of a binding is
      // <name>.dfbind.lib, never the name of its C binary (spec 22)
      string binaryRoot = embedBinaries && !bindingBuild ? Path.GetDirectoryName(cPath)! : sourceDir;
      int built = BuildLibraryBinary(clang, ccArgs, output, cPath, binaryRoot, effective, libraryName! + (bindingBuild ? ".dfbind" : ""), forWindows, !embedBinaries || bindingBuild, out string binaryPath);
      if (built != 0 || libraryInterface == null || libraryFolder == null) {
        return built;
      }
      WriteLibraryInterface(libraryFolder, libraryName!, effective, libraryInterface, embedBinaries && !bindingBuild ? binaryPath : null);
      return 0;
    }
    string? pch = custom || project.CSources.Count > 0 ? null : SystemHeaderPch(clang, ccArgs, cPath, output);
    int code;
    if (pch != null) {
      code = RunProcess(clang, new List<string>(ccArgs) { "-include-pch", pch });
      if (code != 0) {
        code = RunProcess(clang, ccArgs);   // a precompiled header that does not fit: the plain build
      }
    } else {
      code = RunProcess(clang, ccArgs);
    }
    if (code != 0) {
      Console.Error.WriteLine($"clang failed with exit code {code}");
      return 1;
    }
    foreach (string runFile in runFiles) {
      // a dynamic library goes next to the program, which loads it from there (spec 22)
      File.Copy(runFile, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, Path.GetFileName(runFile)), true);
    }
    if (appBundle != null) {
      WriteInfoPlist(appBundle, Path.GetFileName(output));
      Console.WriteLine($"App bundle: {appBundle}");
    }
    if (programMode == "window" && !custom && os == "linux") {
      // the launcher of the desktop: started without a terminal
      string desktop = Path.ChangeExtension(Path.GetFullPath(output), null) + ".desktop";
      File.WriteAllText(desktop, $"[Desktop Entry]\nType=Application\nName={Path.GetFileName(output)}\nExec=\"{Path.GetFullPath(output)}\"\nTerminal=false\n");
      Console.WriteLine($"Desktop file: {desktop}");
    }
    Console.WriteLine($"Executable: {output}");
    if (CodeGen.DebugMap != null) {
      // the Dflat names of the C variables, for the debugger of the editor: <exe without extension>.dfdebug.json (CodeGen.DebugMap.cs)
      File.WriteAllText(Path.ChangeExtension(Path.GetFullPath(output), null) + ".dfdebug.json", CodeGen.DebugMap);
    }

    if (run) {
      if (!forHost) {
        Console.Error.WriteLine($"not run: the program is built for {effective} and this machine is {TargetName(hostOs, hostCpu)}");
        return 0;
      }
      Console.WriteLine("---- run ----");
      int exit = RunProcess(Path.GetFullPath(output), programArgs);
      Console.WriteLine($"---- exit code {exit} ----");
    }
    return 0;
  }

  // --tokens / --ast: the file after the preprocessor (spec 19.1), as tokens or as its syntax tree; nothing is compiled
  static int DumpFile(string path, string what, Dictionary<string, PpVariable> variables, Dictionary<string, PpValue> projectVariables) {
    try {
      var preprocessor = new Preprocessor(variables, projectVariables);
      var lexer = new Lexer(preprocessor.Process(File.ReadAllText(path)));
      var tokens = lexer.Tokenize();
      if (what == "tokens") {
        foreach (var token in tokens) {
          Console.WriteLine(token);
        }
        return 0;
      }
      var parser = new Parser(tokens);
      var tree = parser.ParseProgram();
      foreach (var warning in preprocessor.Warnings.Concat(lexer.Warnings).Concat(parser.Warnings)) {
        Console.Error.WriteLine(path + warning);
      }
      tree.Dump(Console.Out, 0);
      return 0;
    } catch (DfException ex) {
      ReportErrors(ex, error => $"{path}({error.Line},{error.Col}): error: {error.Message}");
      return 1;
    }
  }

  // an error and the ones the parser found after it (up to Parser.MaxErrors), one per line
  static void ReportErrors(DfException first, Func<DfException, string> format) {
    foreach (var error in first.Others.Prepend(first)) {
      Console.Error.WriteLine(format(error));
    }
    if (first.More) {
      Console.Error.WriteLine($"Only the first {Parser.MaxErrors} errors are shown");
    }
  }

  // the command line: the input (a .df file, a .dsprj file or a folder) and the options; the options are not case sensitive
  static string? ReadCommandLine(string[] args, Settings settings) {
    string? input = null;

    // every option starts with two dashes; those that take a value read the next argument
    string Value(ref int index, string option) {
      if (index + 1 >= args.Length) {
        throw new UsageException($"{option} needs a value");
      }
      return args[++index];
    }

    for (int i = 0; i < args.Length; i++) {
      if (args[i] == "--") {
        // everything after -- goes to the program, and only --run (the last option) can have arguments
        if (!settings.Run) {
          throw new UsageException("the program arguments after -- need --run as the last option before them");
        }
        settings.ProgramArgs.AddRange(args.Skip(i + 1));
        break;
      }
      // option names are not case sensitive (what follows CL: and the file names are not options)
      string option = args[i].StartsWith("--") ? args[i].ToLowerInvariant() : args[i];
      switch (option) {
        case "--version":
          if (args.Length != 1) {
            throw new UsageException("--version is used alone");
          }
          return null;
        case "--emit-c":
          settings.EmitC = true;
          break;
        case "--tokens":
        case "--ast":
          settings.Dump = option[2..];
          break;
        case "--symbols":
          settings.Symbols = true;
          break;
        case "--force-lib":
          settings.ForceLib = true;
          break;
        case "--embed-binaries":
          settings.EmbedBinaries = true;
          break;
        case "--nolostprecisionwarning":
          settings.NoLostPrecisionWarning = true;
          break;
        case "--libdirs":
          settings.LibDirs.Add(Path.GetFullPath(Value(ref i, "--libdirs")));
          break;
        case "--run":
          settings.Run = true;
          if (i + 1 < args.Length && args[i + 1] != "--") {
            throw new UsageException("--run must be the last option: write the program arguments after --, as in --run -- first second");
          }
          break;
        case "--output":
          settings.Output = Value(ref i, "--output");
          break;
        case "--target":
          settings.Target = Value(ref i, "--target");
          break;
        case "--os":
          settings.Os = Value(ref i, "--os").ToLowerInvariant();
          break;
        case "--cpu":
          settings.Cpu = Value(ref i, "--cpu").ToLowerInvariant();
          break;
        case "--native-int":
          settings.NativeInt = ParseNativeSize(Value(ref i, "--native-int"), "--native-int");
          break;
        case "--native-real":
          settings.NativeReal = ParseNativeReal(Value(ref i, "--native-real"), "--native-real");
          break;
        case "--cc":
          settings.Cc = Value(ref i, "--cc");
          break;
        case "--coptlev":
          settings.OptLevel = ParseOptLevel(Value(ref i, "--COptLev"));
          break;
        case "--coptmode":
          settings.OptMode = ParseOptMode(Value(ref i, "--COptMode"));
          break;
        case "--debug":
          settings.Build = "debug";
          break;
        case "--release":
          settings.Build = "release";
          break;
        case "--programmode":
          settings.ProgramMode = ParseProgramMode(Value(ref i, "--ProgramMode"));
          break;
        case "--double-grow-limit":
          settings.DoubleGrowLimit = ParseGrowLimit(Value(ref i, option), option);
          break;
        case "--further-grow-factor":
          settings.GrowExtra = ParseGrowFactor(Value(ref i, option), option);
          break;
        case "--fixed-grow-step":
          settings.GrowStep = ParseGrowStep(Value(ref i, option), option);
          break;
        default:
          if (LimitKey(option) is string limit) {
            settings.Limits[limit] = ParseLimit(Value(ref i, option), option);
            break;
          }
          if (args[i].StartsWith('-')) {
            throw new UsageException($"unknown option {args[i]}");
          }
          input = args[i];
          break;
      }
    }
    return input;
  }

  // --max-<kind>-chain-depth, --max-<kind>-copies, --max-chain-depth, --max-copies: the key of CodeGen.Compile (bmap and bset are map and set)
  static string? LimitKey(string option) {
    if (!option.StartsWith("--max-")) {
      return null;
    }
    string rest = option[6..];
    foreach (string limit in new[] { "chain-depth", "copies" }) {
      if (rest == limit) {
        return limit;
      }
      if (rest.EndsWith("-" + limit)) {
        string kind = rest[..^(limit.Length + 1)] switch { "bmap" => "map", "bset" => "set", var other => other };
        if (kind is "vec" or "list" or "map" or "hmap" or "set" or "hset" or "customcollection") {
          return kind + "-" + limit;
        }
      }
    }
    return null;
  }

  // a size in bytes, or with kb, mb, gb (1024 based): 4mb, 512kb, 1048576; from 1kb to 1gb
  static long ParseGrowLimit(string text, string option) {
    string lower = text.Trim().ToLowerInvariant();
    long unit = lower.EndsWith("gb") ? 1L << 30 : lower.EndsWith("mb") ? 1L << 20 : lower.EndsWith("kb") ? 1L << 10 : 1;
    string digits = unit == 1 ? lower : lower[..^2];
    if (!long.TryParse(digits, out long amount) || amount <= 0 || amount * unit < 1024 || amount * unit > (1L << 30)) {
      throw new UsageException($"{option} takes a size from 1kb to 1gb (bytes, or with kb, mb, gb), not '{text}'");
    }
    return amount * unit;
  }

  // a factor above 1 and at most 2 (1.5 is the default): the capacity adds (factor - 1) of itself, kept in thousandths
  static int ParseGrowFactor(string text, string option) {
    if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double factor) || factor <= 1.0 || factor > 2.0) {
      throw new UsageException($"{option} takes a factor above 1 and at most 2 (as 1.5), not '{text}'");
    }
    return Math.Max(1, (int)Math.Round((factor - 1.0) * 1000));
  }

  // a number of items from 1 to 65536: a vec grows by it each time instead of doubling (small targets, spec 6.8.2)
  static long ParseGrowStep(string text, string option) {
    if (!long.TryParse(text.Trim(), out long step) || step < 1 || step > 65536) {
      throw new UsageException($"{option} takes a number of items from 1 to 65536, not '{text}'");
    }
    return step;
  }

  static int ParseLimit(string text, string option) {
    if (!int.TryParse(text, out int limit) || limit < 1 || limit > 256) {
      throw new UsageException($"{option} takes a number from 1 to 256, not '{text}'");
    }
    return limit;
  }

  static int ParseOptLevel(string text) {
    if (!int.TryParse(text, out int level) || level < 0 || level > 3) {
      throw new UsageException($"--COptLev takes a number from 0 to 3, not '{text}'");
    }
    return level;
  }

  // the native size of real (spec 2.1, 19.1): 32 (r32) or 64 (r64); r16 and r128 are not built
  static int ParseNativeReal(string text, string option) {
    if (!int.TryParse(text, out int bits) || bits is not (32 or 64)) {
      throw new UsageException($"{option} takes 32 or 64 bits, not '{text}' (r16 and r128 are not built yet)");
    }
    return bits;
  }

  static int ParseNativeSize(string text, string option) {
    if (!int.TryParse(text, out int bits) || !NativeSizes.Contains(bits)) {
      throw new UsageException($"{option} takes {string.Join(", ", NativeSizes)} bits, not '{text}'");
    }
    return bits;
  }

  // the Info.plist of a macOS .app bundle (ProgramMode=Window, spec 19.2)
  static void WriteInfoPlist(string bundle, string executable) {
    string id = new string(executable.Select(c => char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' ? c : '-').ToArray());
    string plist = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
      + "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n"
      + "<plist version=\"1.0\">\n<dict>\n"
      + $"  <key>CFBundleExecutable</key>\n  <string>{System.Security.SecurityElement.Escape(executable)}</string>\n"
      + $"  <key>CFBundleIdentifier</key>\n  <string>dflat.{id}</string>\n"
      + $"  <key>CFBundleName</key>\n  <string>{System.Security.SecurityElement.Escape(executable)}</string>\n"
      + "  <key>CFBundlePackageType</key>\n  <string>APPL</string>\n"
      + "  <key>NSHighResolutionCapable</key>\n  <true/>\n"
      + "</dict>\n</plist>\n";
    File.WriteAllText(Path.Combine(bundle, "Contents", "Info.plist"), plist);
  }

  // ProgramMode (spec 19.2): console, window or service, not case sensitive
  static string ParseProgramMode(string text) {
    string mode = text.ToLowerInvariant();
    if (mode is not ("console" or "window" or "service")) {
      throw new UsageException($"ProgramMode takes Console, Window or Service, not '{text}'");
    }
    return mode;
  }

  static string ParseOptMode(string text) {
    string mode = text.ToLowerInvariant();
    if (mode is not ("size" or "speed")) {
      throw new UsageException($"--COptMode takes size or speed, not '{text}'");
    }
    return mode;
  }

  // The project file (.dsprj): one `key = value` per line, the key is the option name without the dashes, `;` starts a comment, paths are
  // relative to the folder of the file. CompilerVar=<name>=<value> defines a variable of the preprocessor. The options that are not built
  // yet are an error.
  // the binary of a library (spec 15.8): the generated C compiled to an object, then archived as a static library in
  // <libpath>/<target>/ (the folder of the library when there is no libpath=): <name>.lib on Windows, lib<name>.a elsewhere
  static int BuildLibraryBinary(string clang, List<string> ccArgs, string output, string cPath, string libRoot, string target, string name, bool forWindows,
      bool announce, out string binary) {
    string folder = Path.Combine(libRoot, target);
    binary = Path.Combine(folder, forWindows ? name + ".lib" : "lib" + name + ".a");
    Directory.CreateDirectory(folder);
    string obj = Path.Combine(Path.GetDirectoryName(cPath)!, name + (forWindows ? ".obj" : ".o"));
    var args = new List<string>(ccArgs);
    int outIndex = args.IndexOf("-o");
    args[outIndex + 1] = obj;
    args.Insert(0, "-c");
    int code = RunProcess(clang, args);
    if (code != 0) {
      return code;
    }
    // next to the real clang: on Linux /usr/bin/clang is a link to /usr/lib/llvm-<n>/bin/clang, where llvm-ar is (/usr/bin has llvm-ar-<n>)
    string realClang = File.Exists(clang) && new FileInfo(clang).ResolveLinkTarget(true) is FileSystemInfo linked ? linked.FullName : clang;
    string exe = OperatingSystem.IsWindows() ? ".exe" : "";
    string tool = Path.Combine(Path.GetDirectoryName(realClang)!, (forWindows ? "llvm-lib" : "llvm-ar") + exe);
    if (!File.Exists(tool)) {
      Console.Error.WriteLine($"error: {Path.GetFileName(tool)} not found next to {clang}: it makes the static library");
      return 1;
    }
    if (File.Exists(binary)) {
      File.Delete(binary);
    }
    // run in the folder of the object, named without its folder: the archive keeps the name it is given, and a library must not carry the
    // folders of the machine that built it
    string objName = Path.GetFileName(obj);
    code = RunProcess(tool, forWindows ? new List<string> { "/out:" + binary, objName } : new List<string> { "rcs", binary, objName }, Path.GetDirectoryName(obj));
    if (code == 0 && announce) {
      Console.WriteLine($"Library: {binary}");
    }
    return code;
  }

  // the interface of a library build (spec 15.8): <name>.dfi, or <name>.dfc with the binary inside (embedded: the path of the binary).
  // What the file already holds for the other targets is kept when the same compiler built it and the interface did not change
  static void WriteLibraryInterface(string folder, string name, string target, string built, string? embedded) {
    string dfi = Path.Combine(folder, name + ".dflib");
    string dfc = Path.Combine(folder, name + ".dfpack");
    string path = embedded != null ? dfc : dfi;
    string other = embedded != null ? dfi : dfc;
    if (File.Exists(other)) {
      Console.Error.WriteLine($"{other}: warning L2: the folder of the library also holds {Path.GetFileName(other)}: a program accepts one interface in a library folder, remove one (spec 15.8)");
    }
    string text = built;
    var binaries = new List<LibraryFiles.Binary>();
    if (File.Exists(path)) {
      string? oldText = null;
      var oldBinaries = new List<LibraryFiles.Binary>();
      try {
        if (embedded != null) {
          (oldText, oldBinaries) = LibraryFiles.ReadDfc(path);
        } else {
          oldText = File.ReadAllText(path);
        }
      } catch (InvalidDataException ex) {
        Console.Error.WriteLine($"{path}: warning L2: {ex.Message}: it is replaced");
      }
      if (oldText != null) {
        string? merged = LibraryFiles.MergeInterface(built, oldText, target, out var others);
        others.UnionWith(oldBinaries.Select(binary => binary.Target).Where(other => other != target));
        if (merged != null) {
          text = merged;
          binaries.AddRange(oldBinaries.Where(binary => binary.Target != target));
        } else if (others.Count > 0) {
          Console.Error.WriteLine($"{path}: warning L2: the interface changed, or another compiler built it: what it held for {string.Join(", ", others.OrderBy(t => t))} is dropped (spec 15.8)");
        }
      }
    }
    if (embedded != null) {
      binaries.Add(new LibraryFiles.Binary(target, Path.GetFileName(embedded), File.ReadAllBytes(embedded)));
      LibraryFiles.WriteDfc(dfc, text, binaries);
    } else {
      File.WriteAllText(dfi, text);
    }
    Console.WriteLine($"Interface: {path}");
  }

  static void ReadProject(string file, Settings settings, Dictionary<string, PpValue> variables) {
    string folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
    string[] lines = File.ReadAllLines(file);
    for (int index = 0; index < lines.Length; index++) {
      string line = lines[index].Trim();
      if (line.Length == 0 || line.StartsWith(';')) {
        continue;
      }
      string where = $"{file}({index + 1})";
      int equal = line.IndexOf('=');
      if (equal <= 0) {
        throw new UsageException($"{where}: error: write option = value");
      }
      string key = line[..equal].Trim().ToLowerInvariant();
      string value = line[(equal + 1)..].Trim();
      try {
        switch (key) {
          case "name":
            settings.Name = value;
            break;
          case "source":
          case "root":
            settings.Source = Path.Combine(folder, value);
            break;
          case "output":
            settings.Output = Path.Combine(folder, value);   // a trailing separator keeps it a folder (the executable goes inside it)
            break;
          case "target":
            settings.Target = value;
            break;
          case "os":
            settings.Os = value.ToLowerInvariant();
            break;
          case "cpu":
            settings.Cpu = value.ToLowerInvariant();
            break;
          case "native-int":
            settings.NativeInt = ParseNativeSize(value, key);
            break;
          case "native-real":
            settings.NativeReal = ParseNativeReal(value, key);
            break;
          case "cc":
            settings.Cc = value;
            break;
          case "emit-c":
            settings.EmitC = ParseBool(value, key);
            break;
          case "embed-binaries":
            settings.EmbedBinaries = ParseBool(value, key);
            break;
          case "nolostprecisionwarning":
            settings.NoLostPrecisionWarning = ParseBool(value, key);
            break;
          case "coptlev":
            settings.OptLevel = ParseOptLevel(value);
            break;
          case "coptmode":
            settings.OptMode = ParseOptMode(value);
            break;
          case "build":
            settings.Build = value is "debug" or "release" ? value : throw new UsageException("build is debug or release");
            break;
          case "programmode":
            settings.ProgramMode = ParseProgramMode(value);
            break;
          case "compilervar":
            DefineVariable(value, variables);
            break;
          case "libdirs":
            settings.LibDirs.Add(Path.Combine(folder, value));
            break;
          case "include":
            throw new UsageException("include= is now libdirs=: the libraries are found by their name in the project folder and in the libdirs folders (spec 22)");
          case "csource":
            settings.CSources.Add(Path.GetFullPath(Path.Combine(folder, value)));
            break;
          case "libpath":
            throw new UsageException("libpath= is now binpath, a key of the .dfbind header (spec 22)");
          case "run":
          case "version":
            throw new UsageException($"{key} cannot be used in a project file");
          case "double-grow-limit":
            settings.DoubleGrowLimit = ParseGrowLimit(value, key);
            break;
          case "further-grow-factor":
            settings.GrowExtra = ParseGrowFactor(value, key);
            break;
          case "fixed-grow-step":
            settings.GrowStep = ParseGrowStep(value, key);
            break;
          default:
            if (LimitKey("--" + key) is string limit) {
              settings.Limits[limit] = ParseLimit(value, key);
              break;
            }
            throw new UsageException($"the option '{key}' is not built yet");
        }
      } catch (UsageException ex) {
        throw new UsageException($"{where}: error: {ex.Message}");
      }
    }
  }

  static bool ParseBool(string value, string key) {
    return value.ToLowerInvariant() switch {
      "true" => true,
      "false" => false,
      _ => throw new UsageException($"{key} is true or false")
    };
  }

  // CompilerVar=<variable name>=<value>: true, false, a number, or a text without spaces
  static void DefineVariable(string text, Dictionary<string, PpValue> variables) {
    int equal = text.IndexOf('=');
    if (equal <= 0) {
      throw new UsageException("CompilerVar is CompilerVar=<name>=<value>");
    }
    string name = text[..equal].Trim();
    string value = text[(equal + 1)..].Trim();
    if (value.Length == 0 || value.Any(char.IsWhiteSpace)) {
      throw new UsageException($"the value of {name} is true, false, a number, or a text without spaces");
    }
    if (variables.ContainsKey(name)) {
      throw new UsageException($"the variable {name} cannot be redefined");
    }
    variables[name] = value switch {
      "true" => PpValue.OfBool(true),
      "false" => PpValue.OfBool(false),
      _ when long.TryParse(value, out long number) => PpValue.OfNumber(number),
      _ => PpValue.OfWord(value)
    };
  }

  // the os and the cpu of this machine, with the names of spec 19.1
  static (string Os, string Cpu) HostOsCpu() {
    string os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
    string cpu = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture switch {
      System.Runtime.InteropServices.Architecture.X64 => "x64",
      System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
      System.Runtime.InteropServices.Architecture.X86 => "x86",
      System.Runtime.InteropServices.Architecture.Arm => "arm32",
      System.Runtime.InteropServices.Architecture.Ppc64le => "ppc64le",
      var other => other.ToString().ToLowerInvariant()
    };
    return (os, cpu);
  }

  // a target <os>-<cpu> (win-x64, linux-arm64, ...) split into the os and the cpu of spec 19.1; x32 is the x86 cpu; null and CL:<text> give nothing
  static (string? Os, string? Cpu) SplitTarget(string? target) {
    if (target == null || target.StartsWith("CL:")) {
      return (null, null);
    }
    int dash = target.IndexOf('-');
    string os = dash < 0 ? "" : target[..dash].ToLowerInvariant() switch { "win" => "windows", "linux" => "linux", "osx" => "osx", _ => "" };
    string cpu = dash < 0 ? "" : target[(dash + 1)..].ToLowerInvariant();
    cpu = cpu == "x32" ? "x86" : cpu;
    if (os == "" || PpVariables.FindCpu(cpu) == null) {
      throw new UsageException($"unknown target '{target}': use <win|linux|osx>-<cpu> (win-x64, win-x32, linux-x64, linux-arm64, osx-x64, osx-arm64), or CL:<options for clang>");
    }
    return (os, cpu);
  }

  // the name of a target, as in the folder build.<target>: win-x64, win-x32, linux-arm64, ...
  // the binaries of the imported C libraries for the target (spec 22): the LibName lines that match it (the most specific pattern, then the
  // first written), the kind (written in the import, or the only one there is, or static with a warning), the files in libpath/<target>/.
  // A file in square brackets is part of the system: given to the linker by its name, never looked for and never copied
  static void LibraryBinaries(List<CLibrary> libraries, string target, string projectFolder, string os, List<string> args, List<string> runFiles,
      List<string> warnings, Func<string, string, string?> findBinary) {
    static int Wildcards(string pattern) => pattern.Count(c => c == '*');
    static bool Matches(string pattern, string target) =>
      System.Text.RegularExpressions.Regex.IsMatch(target, "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", ".*") + "$");
    foreach (var library in libraries) {
      var matching = library.Binaries.Where(binary => Matches(binary.Target, target)).ToList();
      if (matching.Count == 0) {
        throw new CompileException($"the library {library.Name} has no binary for {target}: its .dfbind has no LibName line for it (spec 22)", library.Line);
      }
      var kinds = matching.Select(binary => binary.Kind).Distinct().ToList();
      string kind;
      if (library.Kind != null) {
        kind = kinds.Contains(library.Kind) ? library.Kind
          : throw new CompileException($"the library {library.Name} has no {library.Kind} binary for {target} (spec 22)", library.Line);
      } else if (kinds.Count == 1) {
        kind = kinds[0];
      } else {
        kind = "static";
        warnings.Add(SourceMap.Fix($"({library.Line}): warning L1: the library {library.Name} is static and dynamic for {target}: static is used; "
          + $"write import lib static {library.Name} or import lib dynamic {library.Name} (spec 22)"));
      }
      var chosen = matching.Where(binary => binary.Kind == kind).OrderBy(binary => Wildcards(binary.Target)).First();
      string Found(string file) {
        // in its binpath, else by its file name in the folders of the scan (spec 22)
        string full = Path.Combine(library.BinFolder ?? projectFolder, target, file);
        return File.Exists(full) ? full : findBinary(file, target)
          ?? throw new CompileException($"the library {library.Name} needs {file} for {target}: it is not in "
            + $"{Path.GetRelativePath(projectFolder, Path.Combine(library.BinFolder ?? projectFolder, target)).Replace(Path.DirectorySeparatorChar, '/')} nor in the folders of the scan (spec 22)", library.Line);
      }
      static bool IsSystem(string file) => file.StartsWith('[') && file.EndsWith(']');
      string LinkName(string file) {
        string bare = file.Trim('[', ']');
        if (os == "windows") {
          return bare;   // the linker looks for it in its own folders
        }
        string stem = Path.GetFileNameWithoutExtension(bare);
        return "-l" + (stem.StartsWith("lib") ? stem[3..] : stem);
      }
      if (chosen.Kind == "static" || chosen.Files.Count == 1) {
        if (chosen.Files.Count != 1) {
          throw new CompileException($"LibName, {chosen.Target}, static: takes one file (spec 22)", chosen.Line);
        }
        string file = chosen.Files[0];
        if (IsSystem(file)) {
          args.Add(LinkName(file));
        } else {
          args.Add(Found(file));
          if (chosen.Kind == "dynamic") {
            runFiles.Add(Found(file));   // .so, .dylib: linked and loaded at run time
          }
        }
      } else {
        if (chosen.Files.Count != 2) {
          throw new CompileException($"LibName, {chosen.Target}, dynamic: takes one file, or the file to link and the file to run (spec 22)", chosen.Line);
        }
        args.Add(IsSystem(chosen.Files[0]) ? LinkName(chosen.Files[0]) : Found(chosen.Files[0]));
        if (!IsSystem(chosen.Files[1])) {
          runFiles.Add(Found(chosen.Files[1]));
        }
      }
    }
    if (runFiles.Count > 0 && os != "windows") {
      args.Add("-Wl,-rpath,$ORIGIN");   // the program finds its libraries in its own folder
    }
  }

  static string TargetName(string os, string cpu) {
    string system = os == "windows" ? "win" : os;
    return $"{system}-{(cpu == "x86" ? "x32" : cpu)}";
  }

  // the system headers of the runtime (the same #include lines as the generated C, which then skips them through their guards)
  const string SystemHeaders = """
#ifndef _WIN32
#define _POSIX_C_SOURCE 200809L
#endif
#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include <time.h>
#include <errno.h>
#ifdef _WIN32
#include <windows.h>
#include <conio.h>
#include <io.h>
#include <shellapi.h>
#else
#include <termios.h>
#include <unistd.h>
#include <signal.h>
#endif

""";

  // the precompiled system headers for this clang and these compile flags: made once in the temporary folder (dfcompiler-pch) and
  // reused; null when it cannot be made. Two compilers making it at the same time each write their own file and keep the first
  static string? SystemHeaderPch(string clang, List<string> ccArgs, string cPath, string output) {
    try {
      var flags = new List<string>();
      for (int i = 0; i < ccArgs.Count; i++) {
        if (ccArgs[i] == "-o") {
          i++;   // the executable
          continue;
        }
        if (ccArgs[i] == cPath || ccArgs[i].StartsWith("-l") || ccArgs[i].StartsWith("-Wl,")) {
          continue;
        }
        flags.Add(ccArgs[i]);
      }
      string identity = string.Join("\n", new[] { clang, File.GetLastWriteTimeUtc(clang).Ticks.ToString(), SystemHeaders }.Concat(flags));
      string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)))[..20];
      string folder = Path.Combine(Path.GetTempPath(), "dfcompiler-pch");
      string pch = Path.Combine(folder, key + ".pch");
      if (File.Exists(pch)) {
        return pch;
      }
      Directory.CreateDirectory(folder);
      // the header stays next to its precompiled form: clang checks that it has not changed
      string header = Path.Combine(folder, key + ".h");
      if (!File.Exists(header)) {
        string headerTemp = header + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(headerTemp, SystemHeaders);
        try {
          File.Move(headerTemp, header);
        } catch (IOException) {
          File.Delete(headerTemp);   // another compiler wrote it first
        }
      }
      string temp = pch + "." + Environment.ProcessId + ".tmp";
      var args = new List<string>(flags) { "-x", "c-header", header, "-o", temp };
      var psi = new ProcessStartInfo(clang) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
      foreach (var a in args) {
        psi.ArgumentList.Add(a);
      }
      using (var p = Process.Start(psi)!) {
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) {
          File.Delete(temp);
          return null;
        }
      }
      try {
        File.Move(temp, pch);
      } catch (IOException) {
        File.Delete(temp);   // another compiler made it first
      }
      return File.Exists(pch) ? pch : null;
    } catch (Exception) {
      return null;   // no precompiled header: the plain build
    }
  }

  static int RunProcess(string file, List<string> args, string? workingFolder = null) {
    var psi = new ProcessStartInfo(file) {
      UseShellExecute = false
    };
    if (workingFolder != null) {
      psi.WorkingDirectory = workingFolder;
    }
    foreach (var a in args) {
      psi.ArgumentList.Add(a);
    }
    using var p = Process.Start(psi)!;
    p.WaitForExit();
    return p.ExitCode;
  }

  static string? FindClang(string? explicitPath) {
    if (!string.IsNullOrEmpty(explicitPath)) {
      return File.Exists(explicitPath) ? explicitPath : null;
    }
    string exe = OperatingSystem.IsWindows() ? "clang.exe" : "clang";
    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) {
      try {
        string candidate = Path.Combine(dir.Trim(), exe);
        if (File.Exists(candidate)) {
          return candidate;
        }
      } catch (ArgumentException) {
        // malformed PATH entry
      }
    }
    if (!OperatingSystem.IsWindows()) {
      return null;
    }

    // the clang found by an earlier search (the search of the Visual Studio folder takes about 0.7 s)
    string cacheFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dflat", "clang-path.txt");
    try {
      string cached = File.ReadAllText(cacheFile).Trim();
      if (cached.Length > 0 && File.Exists(cached)) {
        return cached;
      }
    } catch (Exception) {
      // no cache yet, or it cannot be read: search again
    }
    string? searched = SearchClang();
    if (searched != null) {
      try {
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        File.WriteAllText(cacheFile, searched);
      } catch (Exception) {
        // the cache is only a shortcut
      }
    }
    return searched;
  }

  // Visual Studio's bundled clang, then the standalone LLVM installer
  static string? SearchClang() {
    var roots = new[] {
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
      Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
    };
    foreach (var root in roots) {
      string vs = Path.Combine(root, "Microsoft Visual Studio");
      if (Directory.Exists(vs)) {
        var options = new EnumerationOptions {
          RecurseSubdirectories = true,
          IgnoreInaccessible = true
        };
        var found = Directory.EnumerateFiles(vs, "clang.exe", options)
          .Where(f => f.Contains(Path.Combine("Llvm", "x64", "bin"), StringComparison.OrdinalIgnoreCase))
          .OrderByDescending(f => f)
          .FirstOrDefault();
        if (found != null) {
          return found;
        }
      }
      string llvm = Path.Combine(root, "LLVM", "bin", "clang.exe");
      if (File.Exists(llvm)) {
        return llvm;
      }
    }
    return null;
  }
}
