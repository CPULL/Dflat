# Compiler options
Option names are not case sensitive. The arguments after `CL:`, file names and paths follow the rules of the operating system.

- `--output <file>` path of the executable. The default is: `build.<target>/<name>[.exe]` next to the source. It can be an actual file and it will become the executable, all folders that are missing will be created. Or a folder (it needs a trailing directory separator) then the folder will be used to output the executable (the name defined in the project, or the name of the project file, or the name of the source file)
- `--target <target>` win-x64, win-x32, linux-x64, linux-arm64, osx-x64, osx-arm64, or `CL:<clang arguments>`: the arguments are passed, AS-IS, to CLang. The default is: use the architecture of the machine running the compiler. A target is `<os>-<cpu>` (`win`, `linux`, `osx`; `x32` is the `x86` cpu): it is a shortcut for `--os` and `--cpu`.
- `--os <os>` the operating system: `windows`, `linux`, `osx`. It overrides the os of the target.
- `--cpu <cpu>` the processor, with the names of spec 19.1: `x86`, `x64`, `arm32`, `armeb`, `arm64`, `arm64be`, `arm64_32`, `riscv32`, `riscv64`, `ppc32`, `ppc64`, `ppc64le`, `mips`, `mipsel`, `mips64`, `mips64el`, `sparc`, `sparcel`, `sparcv9`, `avr`, `m68k`. It overrides the cpu of the target. Only `x86`, `x64` and `arm64` are built today; the others give the error `<sparc> is not yet a supported cpu`. The cpu gives the preprocessor variables `bits` and `endian` and the default native size of `int` and `uns`.
- Which value wins: an option of the command line always beats the same option in the project file; `--os` / `--cpu` beat the target written in the same place. So the os and the cpu come from `--os` / `--cpu`, then `--target`, then `os=` / `cpu=` of the project, then `target=` of the project, then the machine running the compiler.
- `--emit-c` generate only the C file (`.compilation/<name>.c`), no compilation of this file will occur.
- `--tokens <file.df>` prints the tokens of the file (after the preprocessor, spec 19.1), one per line with its line and column; nothing is compiled.
- `--ast <file.df>` prints the syntax tree of the file (after the preprocessor), with the warnings of the parser; nothing is compiled.
- `--symbols <file.df>` prints the declarations of the program once they are registered, before any body is compiled: enums and bitfields with their entries, aliases, structs with their fields, functions with their signatures; one per line, `@n` is its line. The errors and warnings of the registration are printed as in a compilation; no C is made. nativeCompiler prints the same (its `compare.ps1 -Symbols`).
- `--check-each <file|folder> ...` (for the tests) runs `--emit-c` on each file or project folder, one after the other, in the same process; what each one prints is written between `==== <file>` and `==== exit <code>`. It must be the first option.
- `--embed-binaries` when building a compiled Dflat library (spec 15.8): one `.dfpack` file with the interface and the binaries of each target inside; without it the interface is a `.dflib` and the binaries go in `<target>/` next to it. A build for another target adds it to the file (spec 15.8). In the project file: `embed-binaries=true`.
- `--run` run the program after the build. It must be the very last option; everything written after `--` is given to the program as its arguments: `dfcompiler source.df --target linux-x64 --run -- first second`. It can be used only in a direct compilation, not in a `.dsprj` file.
- `--cc <path>` and environment variable `DFLAT_CC` the clang to use, by default is used the one specified on `PATH`
- `--version` print the compiler version and exits
- `--c-std <name>` the C language standard given to the C compiler: `c99`, `c11`, `c17` or `gnu11`. The default is `c11`. The generated C uses the statement-expression extension of clang and gcc, so the C compiler must be one of them.
- `--libc <name>` the C library to link: by default the library of the target; `none` for no C library (needs the runtime without the C library, not built yet); any other value is the name or the path of a specific library to link.
- `--COptLev <number>` optimization level to be used by the C compiler. The default is 2.
- `--COptMode <mode>` what the C compiler optimizes for: `size` (`-Os`) or `speed` (`-O<COptLev>`, the default).
- `--debug` and `--release` the value of the preprocessor variable `build`. The default is `--debug`. A debug build keeps the line and the stack trace of the exceptions (`Line`, `StackTrace`), a release build gives line 0 and a null stack trace (spec 15.2).
  - `--debug` written on the command line (or `build=debug` in the project file) also builds for a native debugger (Visual Studio, VS Code, lldb, gdb): each statement of the generated C carries a `#line` to its line in the .df file, the C compiler gets `-g` (on Windows also `-gcodeview`: a `.pdb` next to the executable) and no optimization (`-O0`) unless `--COptLev` or `--COptMode` is given. Breakpoints are set and steps are made on the .df lines; the variables show their C names and layout (`v_name`, the fields of strings and objects). It also writes `<name>.dfdebug.json` next to the executable: for each .df file, each variable with its Dflat name, its C name (`v_x_12`), its C function (`main`, `f_twice`) and the first and last line where it is seen, the Dflat name of each C function (`f_Box_grow` is `Box.grow(i32)`) and how to read the items of each collection type; for a `list`, `map`, `set`, `hmap` or `hset` the build adds a C function `df_dbg_<type>` that the debugger calls to list its items, for the debugger of the editor, which shows the Dflat names. An object that ends keeps its memory, marked dead: a later use raises `NullPointerException` and a second end is a panic ("Double free"), where a build without the option frees the memory at once (spec 12) and such a use reads freed memory. The default build, without the option, has none of this.
- `--ProgramMode <mode>` (spec 19.2) `Console` (the default), `Window` or `Service`, not case sensitive; ignored by a library build. `Console` is the program as always (it can open gfx windows too). `Window` has no console: on Windows it is linked with `/subsystem:windows` (and `/entry:mainCRTStartup`, so `main` stays the entry point); on macOS the executable goes into an `.app` bundle (`<name>.app/Contents/MacOS/<name>`, with an `Info.plist`); on Linux the build also writes `<name>.desktop` next to it (`Terminal=false`, `Exec=` the path of the executable at build time). `Service` runs in the background without window and console (linked as `Window` on Windows; no bundle and no `.desktop`). In `Window` and `Service` the runtime sends the standard input, output and error to the null device at the start: `Console` and the panics print nothing, `readLine` gives `""`, `read` and `readKey` give `null`. In the project file: `ProgramMode=Window`.
- `--suppresswarning <level>` suppress the warnings of the specified level and of the less important levels (1 is the most important, 3 the least): `--suppresswarning 2` suppresses the warnings of levels 2 and 3. In the future we will see how to suppress specific warnings.
- `--nolostprecisionwarning` no level 3 warning for an automatic conversion to a smaller integer or a smaller real, also a member of a set value read as a smaller number (spec 3.5.1, 11.3.6.1); a change of sign still warns. In the project file: `nolostprecisionwarning=true`.
- Limits of the generated copies (spec 11.3.12), each from 1 to 256, per kind of collection:
  - `--max-<kind>-chain-depth <n>` (default 16) and `--max-<kind>-copies <n>` (default 64), where `<kind>` is `vec`, `list`, `map`, `hmap`, `set` or `hset` (`bmap` and `bset` are aliases of `map` and `set`).
  - `--max-customcollection-chain-depth <n>` and `--max-customcollection-copies <n>`: one pair shared by all the custom collections (the classes that implement a collection trait: `MyAwesomeList`, `MyFastMap` ...), applied to each custom collection type.
  - `--max-chain-depth <n>` (default 16) and `--max-copies <n>` (default 16): the other generics of the program.
  - `arr` has no limit. In the project file the keys are the same names without `--`.
- Live silent exception classes: at most 64, because the observed mask is 64 bits (to be discussed, see the proposal below)
- `--double-grow-limit <size>` and `--further-grow-factor <factor>` (spec 6.8.2): a `vec` doubles its capacity until its block reaches the size (default `4mb`; bytes, or with `kb`, `mb`, `gb`; from 1kb to 1gb), then grows by the factor (default `1.5`; above 1, at most 2). In the project file: `double-grow-limit=` and `further-grow-factor=`.
- `--fixed-grow-step <items>` (spec 6.8.2): for small targets, a `vec` grows by this many items each time (from 1 to 65536) instead of doubling; `--double-grow-limit` and `--further-grow-factor` are then not used. `reserve(n)` still makes room for at least `n`. In the project file: `fixed-grow-step=`.
- `--native-int <bits>`, `--native-real <bits>`, `--native-addr <bits>` force the native size of the integers, of the reals and of the addresses to the specified number of bits. There is no option for `uns`: it always has the same size as `int`. For example `--native-int 32` forces the native size of the integers to be 32 bits. Sizes supported are 8, 16, 32, 64, 128, 256 (some may not be possible on specific target architectures, and a type may accept only some of them, for example a real has no 8 bits).
  - The native size of `int` and `uns` (and of the unsuffixed integer literals) comes from `--native-int`, then `native-int=` of the project, then the size of the cpu (`--cpu`, the target, or the machine running the compiler: 64 on `x64` and `arm64`, 32 on `x86`; `arm64_32` is a 64-bit cpu with 32-bit addresses, so `int` is 64 and `addr` is 32). `addr` has its own size (`--native-addr`) so that 8-bit cpus can be supported.
  - The native size of `real` (and of the unsuffixed real literals) comes from `--native-real`, then `native-real=` of the project, then the size of the cpu (64 on `x64` and `arm64`, 32 on `x86`).
  - Built today: `--native-int` with 32 and 64, `--native-real` with 32 and 64 (the other sizes give an error); `--native-addr` is not built yet.
- `--cachealign <number>` the alignment for cache lines, in bytes. The default is 64 bytes.

## Other options to be checked
- `--lazy-statics` initialize the static properties of a class when they are first used. By default all of them are initialized at program start, in declaration order (spec 11.1.2).
- `--no-exceptions` build for a target without exceptions, for example a C64: the `catch` blocks are ignored, a silent exception falls back to its silent behavior and a non-silent exception ends the program (spec 15.6). It could be a property of the target instead of an option.
- Split of `int` and `uns` by use (calculation, memory offsets, file offsets), before 0.1.0 (stdlib 6.9): this may mean several size options.

## Implied, not discussed as options yet
- Warnings (spec 19.3): showing only up to a level and making warnings errors. Suppressing is covered by `--suppresswarning`.
- Conditional compilation: the preprocessor of spec 19.1 (`##define`, `##if`, ...). The symbols are defined in the source with `##define`; the variables set by the compiler come from the options listed in "Preprocessor variables".
- Locale: an open item. The number formats have an `l` for locale, and the default is culture-invariant.
- Root file and root namespace: which file starts the program, and the name of the root namespace (`namespace local` is built from the folder path).

## Preprocessor variables
The variables of the preprocessor (spec 19.1) that are set by the compiler take their values from these options. `endian` and `bits` come from the cpu, `arch` is `<os>_<cpu>`, and `ram` is 4gb until a custom architecture defines it (planned). The native sizes `int` and `uns` are the size of the cpu (64 bits on x64, 32 bits on x86; `uns` has the size of `int`) unless `--native-int` forces another size; `real` follows `--native-real`, else the size of the cpu. `version` is the language version (the version of the specification the compiler was built for).

| Variable | Option |
|---|---|
| `os`, `cpu`, `arch` | `--os`, `--cpu`, `--target` (the default is the machine running the compiler) |
| `bits`, `endian` | the cpu |
| `int`, `uns`, `real` | `--native-int` (or the cpu), `--native-real` (`uns` has the size of `int`) |
| `build` | `--debug` or `--release` |
| `exceptions` | `--no-exceptions` (or the target) |
| `coptlev` | `--COptLev` |
| `coptmode` | `--COptMode` |
| `version` | the language version: `version.major`, `version.minor`, `version.build` (not an option; `--version` prints it next to the compiler version) |

## Compilation projects
A file with the extension `.dsprj` can have all the options listed, except `--run` and `--version`, and the key `CompilerVar` (below). The compiler will try to read it first in case we compile a folder or we pass explicitly the `.dsprj` file to compile.
The file is a normal text file with the options specified as: `option name = parameter`, the option name without the `--` and the values after an `=` (similar to old INI files)
```
output=../../FinalBuildFolder/
coptlev=2
name=MyAwesomeExecutable
target=linux-arm64
native-int=16
libdirs=..\..\includes\libraries I need\
```

### Program
- `name=<name>` the name of the executable (`<name>.exe` on Windows), in the default output folder or in the folder given by `output`. Without it the executable takes the name of the project file, then the name of the source file. A library build (lib.df) uses it as the name of the library (spec 15.8).
- `ProgramMode=<Console|Window|Service>` how the program runs: in a console (the default), in a window without console, or in the background (see `--ProgramMode`).

### Libraries
- Libraries (`.dflib`, `.dfpack`, `.dfbind`) are found by their name in the project folder and its subfolders (not `.compilation` and `build.*`), with `import lib <name>` (spec 15.8, 22).
- `libdirs=<folder>` (`--libdirs <folder>`) adds a folder to that scan, with its subfolders. One line per folder: `libdirs=a` and then `libdirs=b`.
- `binpath=<folder>` in a `.dfbind` names the folder of its C binaries, one subfolder per target (spec 22).
- `import` looks for a namespace in the stdlib, in the folders of the program and in the imported libraries. Two roots with the same namespace, or one inside the namespace of another, are a compile error.
- `source=` names the root file. When it is `main.df`, `program.df` or `lib.df` the compilation is multi-file; any other name makes a single-file compilation (spec 16): it can import only its own subfolders and the stdlib, and the `libdirs=` lines are ignored with a warning.

### C files (temporary)
- `csource=<file.c>` adds a C file to the build, compiled and linked with the program: it gives the functions declared with `extern fun` (spec 15.9). One line per file. It is temporary, until the libraries bring their own C files and link libraries.

### Claude proposals
**Live silent exception classes.** Keep it as an internal limit, not an option. Today the mask has 64 bits, so at most 64 silent exception classes can be handled by catches at the same time (a compile error says so). On a small target it could follow the native size of `int` (16 bits would allow 16 classes).

**Always passed to the C compiler, not options.** `-fwrapv` makes signed overflow wrap around, as Dflat defines it; without it C treats the overflow as undefined behavior and may optimize wrongly. The target flags (`--target=...`, `-lm`, `-D_CRT_SECURE_NO_WARNINGS`) come from `--target`. If a way to add arguments for the C compiler is needed, one passthrough option is enough: `--cflags "<arguments>"`.

**Preprocessor variables in the project file.** The key `CompilerVar` defines a variable for the preprocessor (spec 19.1): `CompilerVar=<name>=<value>`, one line per variable. The value is `true`, `false`, a number, or a text without spaces (`CompilerVar=myvar=bleach`). A variable defined this way cannot be redefined, neither by a later line nor by `##define` in the source, and the name cannot be a predefined variable or one of their values. There is no command line option for it.

**Project file (`.dsprj`) rules.**
1. Paths are relative to the folder of the `.dsprj` file.
2. Precedence, from the weakest to the strongest: default, `DFLAT_CC`, the `.dsprj`, the command line.
3. An option with several values (for example `libdirs`) is written on repeated lines: `libdirs=a` and then `libdirs=b`.
4. A line that starts with `;` is a comment.
5. `name` is defined in "Program", `libdirs` in "Libraries" and `source` (or `root`), the file to compile, in "Libraries" too.
6. A folder with several `.dsprj` files is an error, unless the compiler is given the file to use.
7. Keys are not case sensitive. Values and paths follow the rules of the operating system, and the arguments after `CL:` are passed as they are.
8. `--emit-c` can be used in a `.dsprj`; `--run`, `--version`, `--tokens`, `--ast` and `--symbols` cannot.
