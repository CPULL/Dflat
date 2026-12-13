using System.Diagnostics;
using dfparser;

namespace dfcompiler;

// Where the libraries are (spec 22, 15.8): the compiler scans the project folder and its subfolders, and the folders of libdirs, for .dflib,
// .dfpack and .dfbind files, and knows each one by its name; where it is does not matter. import lib <name> takes the one with that name: a
// .dflib or a .dfpack is linked as it is; a .dfbind is first built into its .dflib (next to it) when that is missing, built by another
// compiler or older than the .dfbind. A Dflat library is found by its .dsprj (name=, or the last part of its root namespace) and is built
// the same way when its .dflib or .dfpack is missing or older than its sources (spec 15.8). The libraries a library requires (requires:
// lines of its .dflib) are linked too, at any depth.
sealed partial class SourceLoader {
  sealed class LibraryCandidate {
    public required string Name { get; init; }
    public required string Path { get; init; }        // the .dflib, .dfpack or .dfbind
    public string? Version { get; init; }
    public string? Namespace { get; init; }   // its root namespace: a namespace named without import lib is reported as such
    public bool IsBinding => Path.EndsWith(".dfbind", StringComparison.OrdinalIgnoreCase);
    public bool IsProject => Path.EndsWith(".dsprj", StringComparison.OrdinalIgnoreCase);
    public string? LibFolder { get; init; }   // a project: the folder of its lib.df, where its interface and binaries are written
    public bool Embed { get; init; }          // a project with embed-binaries: its interface is a .dfpack
  }

  // the natives of the built bindings that only their mappings call (hidden-native: lines)
  public HashSet<string> HiddenNatives { get; } = new();

  bool SingleFileScan { get; set; }

  // the folders of the scan: the project folder, then the libdirs ones
  public List<string> LibraryFolders { get; } = new();
  Dictionary<string, List<LibraryCandidate>>? libraryIndex;
  readonly Dictionary<string, CompiledLibrary> librariesByName = new(StringComparer.OrdinalIgnoreCase);

  // the output folders are not scanned: .compilation and build.<target> (and the other folders that start with a dot)
  static bool SkippedFolder(string name) => name.StartsWith('.') || name.StartsWith("build.", StringComparison.OrdinalIgnoreCase);

  static IEnumerable<string> ScanFiles(string folder) {
    if (!Directory.Exists(folder)) {
      yield break;
    }
    var pending = new Stack<string>();
    pending.Push(folder);
    while (pending.Count > 0) {
      string current = pending.Pop();
      string[] files;
      string[] dirs;
      try {
        files = Directory.GetFiles(current);
        dirs = Directory.GetDirectories(current);
      } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) {
        continue;
      }
      foreach (string file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) {
        yield return file;
      }
      foreach (string dir in dirs.OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)) {
        if (!SkippedFolder(System.IO.Path.GetFileName(dir))) {
          pending.Push(dir);
        }
      }
    }
  }

  Dictionary<string, List<LibraryCandidate>> LibraryIndex() {
    if (libraryIndex != null) {
      return libraryIndex;
    }
    libraryIndex = new(StringComparer.OrdinalIgnoreCase);
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var found = new List<LibraryCandidate>();
    foreach (string folder in LibraryFolders) {
      // a single-file compilation looks only in its own folder (spec 16: it imports its own subfolders and the stdlib)
      var inFolder = SingleFileScan && folder == LibraryFolders[0] ? Directory.GetFiles(folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase) : ScanFiles(folder);
      foreach (string file in inFolder) {
        string ext = System.IO.Path.GetExtension(file).ToLowerInvariant();
        if (ext is not (".dflib" or ".dfpack" or ".dfbind" or ".dsprj") || !seen.Add(System.IO.Path.GetFullPath(file))) {
          continue;
        }
        var candidate = ext == ".dsprj" ? ReadProjectCandidate(file) : ReadCandidate(file);
        if (candidate != null) {
          found.Add(candidate);
        }
      }
    }
    // the .dflib built from a .dfbind (next to it, with its name) is that binding, not a second library
    var bindings = found.Where(candidate => candidate.IsBinding).ToList();
    var projects = found.Where(candidate => candidate.IsProject).ToList();
    foreach (var candidate in found) {
      bool builtBinding = !candidate.IsBinding && !candidate.IsProject && bindings.Any(binding => string.Equals(binding.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(System.IO.Path.GetDirectoryName(binding.Path), System.IO.Path.GetDirectoryName(candidate.Path), StringComparison.OrdinalIgnoreCase));
      // the .dflib or .dfpack a library project built (next to its lib.df, with its name) is that project, not a second library
      bool builtProject = !candidate.IsBinding && !candidate.IsProject && projects.Any(project => string.Equals(project.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(project.LibFolder, System.IO.Path.GetDirectoryName(candidate.Path), StringComparison.OrdinalIgnoreCase));
      if (builtBinding || builtProject) {
        continue;
      }
      if (!libraryIndex.TryGetValue(candidate.Name, out var list)) {
        libraryIndex[candidate.Name] = list = new List<LibraryCandidate>();
      }
      list.Add(candidate);
    }
    return libraryIndex;
  }

  // the name and the version of a library file; null for a file that is not one (an old binding still named .dflib gives an error when it
  // is imported: it is not in the index)
  LibraryCandidate? ReadCandidate(string file) {
    try {
      if (file.EndsWith(".dfbind", StringComparison.OrdinalIgnoreCase)) {
        var header = ReadHeader(File.ReadLines(file).Take(200));
        return header.TryGetValue("Name", out var bindName) && bindName != ""
          ? new LibraryCandidate { Name = bindName, Path = System.IO.Path.GetFullPath(file), Version = header.GetValueOrDefault("Version"), Namespace = header.GetValueOrDefault("Namespace")?.ToLowerInvariant() } : null;
      }
      IEnumerable<string> lines = file.EndsWith(".dfpack", StringComparison.OrdinalIgnoreCase)
        ? LibraryFiles.ReadDfc(file, false).Interface.Replace("\r\n", "\n").Split('\n')
        : File.ReadLines(file).Take(200);
      string? name = null;
      string? version = null;
      string? ns = null;
      bool first = true;
      foreach (string line in lines) {
        string text = line.Trim();
        if (first) {
          if (text != "DFLIB {") {
            return null;
          }
          first = false;
          continue;
        }
        if (text == "}") {
          break;
        }
        if (text.StartsWith("library:")) {
          name = text["library:".Length..].Trim();
        } else if (text.StartsWith("version:")) {
          version = text["version:".Length..].Trim();
        } else if (text.StartsWith("namespace:")) {
          ns = text["namespace:".Length..].Trim().ToLowerInvariant();
        }
      }
      return name == null ? null : new LibraryCandidate { Name = name, Path = System.IO.Path.GetFullPath(file), Version = version, Namespace = ns };
    } catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) {
      return null;
    }
  }

  // a .dsprj whose root file is lib.df: a Dflat library, known by its name= or by the last part of the root namespace of its lib.df (spec 16,
  // 15.8); null for the project of a program
  static LibraryCandidate? ReadProjectCandidate(string file) {
    try {
      string folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file))!;
      string? name = null;
      string? source = null;
      bool embed = false;
      foreach (string raw in File.ReadLines(file)) {
        string line = raw.Trim();
        int equal = line.IndexOf('=');
        if (line.StartsWith(';') || equal <= 0) {
          continue;
        }
        string key = line[..equal].Trim().ToLowerInvariant();
        string value = line[(equal + 1)..].Trim();
        if (key == "name") {
          name = value;
        } else if (key is "source" or "root") {
          source = System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, value));
        } else if (key == "embed-binaries") {
          embed = value.ToLowerInvariant() is "true" or "yes" or "1";
        }
      }
      // no source=: the first of program.df, main.df, lib.df next to it (spec 19)
      source ??= new[] { "program.df", "main.df", "lib.df" }.Select(root => System.IO.Path.Combine(folder, root)).FirstOrDefault(File.Exists);
      if (source == null || !string.Equals(System.IO.Path.GetFileName(source), "lib.df", StringComparison.OrdinalIgnoreCase) || !File.Exists(source)) {
        return null;
      }
      string? ns = File.ReadLines(source).Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("namespace "))?["namespace ".Length..].Trim();
      if (string.IsNullOrEmpty(name)) {
        name = ns?[(ns.LastIndexOf('.') + 1)..];   // the fallback of spec 16
      }
      return string.IsNullOrEmpty(name) ? null : new LibraryCandidate {
        Name = name, Path = System.IO.Path.GetFullPath(file), Namespace = ns?.ToLowerInvariant(), LibFolder = System.IO.Path.GetDirectoryName(source), Embed = embed
      };
    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
      return null;
    }
  }

  // import lib <name> [<version>], or a requires: line of a library: the library, found, built when it is a binding, and linked with the
  // libraries it requires
  CompiledLibrary ResolveLibrary(string name, string? version, string? kind, int line, string? requiredBy) {
    if (librariesByName.TryGetValue(name, out var known)) {
      known.Kind ??= kind;
      return known;
    }
    string by = requiredBy == null ? "" : $", required by the library {requiredBy}";
    if (string.Equals(name, LibraryBuildName, StringComparison.OrdinalIgnoreCase)) {
      throw new CompileException($"the library {name} cannot import itself{by} (spec 22)", line);
    }
    var all = LibraryIndex().GetValueOrDefault(name) ?? new List<LibraryCandidate>();
    var candidates = all.Where(candidate => version == null || candidate.Version == version).ToList();
    if (candidates.Count == 0) {
      string what = version == null ? name : $"{name} {version}";
      string old = LibraryFolders.SelectMany(ScanFiles).Any(file => file.EndsWith(".dflib", StringComparison.OrdinalIgnoreCase)
        && string.Equals(System.IO.Path.GetFileNameWithoutExtension(file), name, StringComparison.OrdinalIgnoreCase) && ReadCandidate(file) == null)
        ? $" ({name}.dflib is not an interface: the binding of a C library is now a .dfbind)" : "";
      throw new CompileException($"no library {what} (.dflib, .dfpack or .dfbind) in the project folder or in the libdirs folders{by}{old} (spec 22)", line);
    }
    if (candidates.Count > 1) {
      var versions = candidates.Select(candidate => candidate.Version).Distinct().ToList();
      if (version == null && versions.Count > 1) {
        throw new CompileException($"the library {name} has several versions ({string.Join(", ", versions.Select(v => v ?? "no version"))}){by}: "
          + $"write the one to use, import lib {name} <version> (spec 22)", line);
      }
      throw new CompileException($"two libraries {name}{(version == null ? "" : " " + version)}{by}: {string.Join(" and ", candidates.Select(candidate => candidate.Path))} (spec 22)", line);
    }
    var chosen = candidates[0];
    string interfacePath = chosen.IsBinding ? EnsureBindingBuilt(chosen.Path, line) : chosen.IsProject ? EnsureProjectBuilt(chosen) : chosen.Path;
    AddCompiledLibrary(System.IO.Path.GetDirectoryName(interfacePath)!, interfacePath, chosen.Path);
    var library = CompiledLibraries[^1];
    library.Kind = kind;
    library.Line = line;
    librariesByName[name] = library;
    foreach (var (required, requiredKind, requiredVersion) in library.Requires) {
      ResolveLibrary(required, requiredVersion, requiredKind, line, library.Name);   // the libraries it uses, at any depth (spec 22)
    }
    return library;
  }

  // a Dflat library is used through the .dflib or .dfpack its project builds (spec 15.8): built here when it is missing, built by another
  // compiler, older than a .df file of the library folder or than its .dsprj, or without the binary of the target
  string EnsureProjectBuilt(LibraryCandidate project) {
    string folder = project.LibFolder!;
    string interfacePath = System.IO.Path.Combine(folder, project.Name + (project.Embed ? ".dfpack" : ".dflib"));
    BuildOnce(interfacePath, () => ProjectCurrent(project, interfacePath), () => {
      BuildWithCompiler(project.Path, $"the library {project.Name}", "15.8", interfacePath);
      if (!File.Exists(interfacePath)) {
        throw new SourceException($"{project.Path}: error: the library {project.Name} was built but {System.IO.Path.GetFileName(interfacePath)} is not in {folder} (spec 15.8)");
      }
    });
    return interfacePath;
  }

  // a stale library is built by one compiler at a time: two compilers that need it at once (two builds that share a library, after the
  // compiler was built again) would write the same files together, and one would read them half written. The first takes the lock file
  // <interface>.lock and builds; the others wait for it, then find the library current and use it
  static void BuildOnce(string interfacePath, Func<bool> current, Action build) {
    if (current()) {
      return;
    }
    using (TakeBuildLock(LockPathOf(interfacePath))) {
      if (!current()) {
        build();
      }
    }
  }

  // the compiler started by BuildOnce builds under the lock its caller holds: this variable names that lock, so it does not wait for it
  const string HeldLockVariable = "DFLAT_LIBRARY_LOCK";
  static FileStream? directBuildLock;
  static string? directBuildLockPath;

  static string LockPathOf(string interfacePath) => System.IO.Path.GetFullPath(interfacePath + ".lock");

  // a library built directly (dfcompiler <library>) takes the same lock as BuildOnce: another compiler that builds it at the same time for a
  // project that includes it waits, and this build waits for that one. Held until the compiler ends (--check-each: until the next library)
  public static void LockDirectBuild(string interfacePath) {
    string lockPath = LockPathOf(interfacePath);
    if (string.Equals(Environment.GetEnvironmentVariable(HeldLockVariable), lockPath, StringComparison.OrdinalIgnoreCase)
      || string.Equals(directBuildLockPath, lockPath, StringComparison.OrdinalIgnoreCase)) {
      return;
    }
    directBuildLock?.Dispose();
    directBuildLock = TakeBuildLock(lockPath);
    directBuildLockPath = lockPath;
  }

  static FileStream TakeBuildLock(string lockPath) {
    var waited = Stopwatch.StartNew();
    while (true) {
      try {
        return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
      } catch (IOException) when (waited.Elapsed < TimeSpan.FromMinutes(10)) {
        Thread.Sleep(50);   // another compiler is building the library
      } catch (UnauthorizedAccessException) when (waited.Elapsed < TimeSpan.FromMinutes(10)) {
        Thread.Sleep(50);   // Windows: the lock file is being deleted by the compiler that held it
      }
    }
  }

  bool ProjectCurrent(LibraryCandidate project, string interfacePath) {
    if (!File.Exists(interfacePath)) {
      return false;
    }
    DateTime built = File.GetLastWriteTimeUtc(interfacePath);
    if (built < File.GetLastWriteTimeUtc(project.Path) || built < File.GetLastWriteTimeUtc(typeof(Program).Assembly.Location)) {
      return false;   // the project changed, or the compiler was built again
    }
    if (ScanFiles(project.LibFolder!).Any(file => file.EndsWith(".df", StringComparison.OrdinalIgnoreCase) && File.GetLastWriteTimeUtc(file) > built)) {
      return false;
    }
    try {
      if (project.Embed) {
        var (text, binaries) = LibraryFiles.ReadDfc(interfacePath, false);
        return text.Split('\n').Take(3).Any(line => line.Trim() == "compiler: " + Program.Version) && binaries.Any(binary => binary.Target == Target);
      }
    } catch (InvalidDataException) {
      return false;
    }
    string binaryPath = System.IO.Path.Combine(project.LibFolder!, Target, Target.StartsWith("win-") ? project.Name + ".lib" : "lib" + project.Name + ".a");
    return File.Exists(binaryPath) && File.ReadLines(interfacePath).Take(3).Any(line => line.Trim() == "compiler: " + Program.Version);
  }

  // another run of the compiler builds a library: a build has its own state (the source map, the code generator)
  void BuildWithCompiler(string input, string what, string spec, string interfacePath) {
    string compiler = Environment.ProcessPath ?? throw new SourceException($"error: {what} cannot be built here: build it with dfcompiler {System.IO.Path.GetFileName(input)}");
    var start = new ProcessStartInfo(compiler) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.Environment[HeldLockVariable] = LockPathOf(interfacePath);
    start.ArgumentList.Add(input);
    start.ArgumentList.Add("--target");
    start.ArgumentList.Add(Target);
    using var process = Process.Start(start) ?? throw new SourceException($"error: the compiler could not be started to build {input}");
    var errors = process.StandardError.ReadToEndAsync();
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    foreach (string text in errors.Result.Split('\n').Select(text => text.TrimEnd('\r')).Where(text => text != "")) {
      if (text.Contains(": error: ")) {
        Console.Error.WriteLine(text);   // the errors of the library, with its file and line
      } else {
        Warnings.Add(text);
      }
    }
    if (process.ExitCode != 0) {
      throw new SourceException($"{input}: error: {what} does not build (spec {spec}){(output.Contains("error") ? "\n" + output.Trim() : "")}");
    }
  }

  // a .dfbind is used through the .dflib built from it (spec 22): built here when it is missing, built by another compiler, older than the
  // .dfbind, or without the binary of the target
  string EnsureBindingBuilt(string bindPath, int line) {
    string folder = System.IO.Path.GetDirectoryName(bindPath)!;
    var header = ReadHeader(File.ReadLines(bindPath).Take(200));
    string name = header["Name"];
    string interfacePath = System.IO.Path.Combine(folder, name + ".dflib");
    string binary = System.IO.Path.Combine(folder, Target, Target.StartsWith("win-") ? name + ".dfbind.lib" : "lib" + name + ".dfbind.a");
    bool Current() => File.Exists(interfacePath) && File.Exists(binary)
      && File.GetLastWriteTimeUtc(interfacePath) >= File.GetLastWriteTimeUtc(bindPath)
      && File.GetLastWriteTimeUtc(interfacePath) >= File.GetLastWriteTimeUtc(typeof(Program).Assembly.Location)   // not a compiler built again
      && File.ReadLines(interfacePath).Take(3).Any(text => text.Trim() == "compiler: " + Program.Version);
    BuildOnce(interfacePath, Current, () => BuildBinding(bindPath, name, interfacePath));
    return interfacePath;
  }

  // another run of the compiler builds the binding
  void BuildBinding(string bindPath, string name, string interfacePath) {
    // another run of the compiler builds it: a build has its own state (the source map, the code generator)
    string compiler = Environment.ProcessPath ?? throw new SourceException($"error: the binding {bindPath} cannot be built here: build it with dfcompiler {System.IO.Path.GetFileName(bindPath)}");
    var start = new ProcessStartInfo(compiler) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    start.Environment[HeldLockVariable] = LockPathOf(interfacePath);
    start.ArgumentList.Add(bindPath);
    start.ArgumentList.Add("--target");
    start.ArgumentList.Add(Target);
    using var process = Process.Start(start) ?? throw new SourceException($"error: the compiler could not be started to build {bindPath}");
    var errors = process.StandardError.ReadToEndAsync();
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    string messages = errors.Result;
    foreach (string text in messages.Split('\n').Select(text => text.TrimEnd('\r')).Where(text => text != "")) {
      if (text.Contains(": error: ")) {
        Console.Error.WriteLine(text);   // the errors of the binding, with its file and line
      } else {
        Warnings.Add(text);
      }
    }
    if (process.ExitCode != 0 || !File.Exists(interfacePath)) {
      throw new SourceException($"{bindPath}: error: the binding {name} does not build (spec 22){(output.Contains("error") ? "\n" + output.Trim() : "")}");
    }
  }

  // the namespaces of the libraries found that no import lib brought in: a name written with one is told to import the library (spec 16)
  public HashSet<string> UnimportedLibraryNamespaces => LibraryIndex().Values.SelectMany(list => list)
    .Where(candidate => candidate.Namespace != null && !librariesByName.ContainsKey(candidate.Name)).Select(candidate => candidate.Namespace!).ToHashSet();

  // a namespace of a library that no import lib brought in (spec 16)
  bool IsUnimportedLibraryNamespace(string name) {
    string lower = name.ToLowerInvariant();
    return LibraryIndex().Values.SelectMany(list => list).Any(candidate => candidate.Namespace is string ns && (lower == ns || lower.StartsWith(ns + "."))
      && !librariesByName.ContainsKey(candidate.Name));
  }

  // a binary of a C library that is not in its binpath: looked for by its file name in the folders of the scan, the folder of the target first
  public string? FindBinary(string file, string target) {
    var matches = LibraryFolders.SelectMany(ScanFiles).Where(path => string.Equals(System.IO.Path.GetFileName(path), file, StringComparison.OrdinalIgnoreCase)).ToList();
    return matches.FirstOrDefault(path => string.Equals(System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(path)), target, StringComparison.OrdinalIgnoreCase))
      ?? matches.FirstOrDefault();
  }
}
