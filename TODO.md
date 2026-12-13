Things we should do

### Priorities (user, 2026-12-08)
1. Solve all points in the TODO that require some decisions
2. gfx.ui: the spec is in progress, building started
3. Self compilation: start the CodeGen passes of nativeCompiler, but not before we are still changing the language.

- [in progress] have debug mode for compiled files and an ability to attch a real debugger
- [in progress] network library: first version built (0.0.349): TCP, UDP, TCPListener with backlog, connections from a host name try each address, the WebSocket client over ws://, NetworkExample. Parked for a future release: TLS (TLSStream, wss://), WebSocket server mode, the DNS forms that name a DNS server (on hold, user 2026-12-08: they need DNS queries of our own over UDP; `resolveIPAddresses(address, dns)`, `resolveAddress(address, dnsIp)`, `EndPoint.fromAddress(address, port, dnsIp)`, the TCPStream constructors with `IPAddress dns`, `DNS.defineDNSAddress`, `getDNSAddressFromOS`, `primary` / `secondary`), pools of listeners and connections
- [in progress] self compilation: Compiler/nativeCompiler, the preprocessor, the lexer (2026-12-05) and the parser (2026-12-06, nodes are counted @Node) are ported: same tokens and same trees (or the same error) as dfcompiler --tokens / --ast on all 1521 test files (compare.ps1 [-Ast]); nativecompiler --time n file times the three stages, --version gives its own version. CodeGen, restructured as passes (user 2026-12-08, option b: registration is its own pass, the rest ported straight): next sub-steps of step 1 (the registration, symbols.df; compare.ps1 -Symbols counts the files it does not handle yet, with the reason; today 379 same, 2 different: duplicate_variable.df and redeclared_later_type.df, a top-level name declared twice, which dfcompiler refuses and symbols.df does not check yet): (1c) classes and traits (652 files); (1d) generics, sets, struct methods, layouts and buffers, the types of the standard library; (1e) globals, top-level variables and consts, handles, extern and natives, pointers, counted and weak; Root.Tasks; the loader for projects (222 files); the namespace pass (today a stdlib name without its import only marks the file not ported)
- [in progress] gfx.ui
- [in progress] gfx.2d
- [pre-spec] gfx.3d
- [in progress] c-interop
- [not started] SIMD
- [not started] embedding ASM and C
- [pre-spec] Entity Framework
- [in progress] Global input system as gfx.input
- [not started] `--wide-ints` (spec 2): i128, u128, i256, u256 with a runtime library of their own (clang __int128 on 64-bit targets, linked with clang_rt.builtins on Windows for division; software otherwise); without the option they are not types

### Problems
- Memory leaks (found 2026-12-13 with the Windows debug C runtime: the generated C of each test built with -D_DEBUG -fms-runtime-lib=static_dbg and a constructor that sets _CRTDBG_LEAK_CHECK_DF, so the blocks still allocated at exit are listed; every program leaves 6 runtime blocks: the temporaries stack, the program path and arguments). Closed: static strings with Root.Tasks, toStr(format) of numbers, files and process, toStr(format) of dates, times and strings, vec growth and vec literals, an array local copied into a field (the process test keeps 21 blocks: what its globals hold when it calls exit). Left:
  - parse with a format (`"0x{bh}"`, `"{D,02} USD"`), test numformat: the prefix and the suffix of the format ("0x", "$", " USD") are not freed, one block each per call (5 left at exit)
  - a local that takes the result of map (`var t = nums.map<i32?>(...)`, also map to tuples, arrays and objects; test functionalmore 24): the new vec is never ended, 2 blocks per call (the vec and its block), more with items that own parts; the local is not taken as its owner
  - not looked at yet, blocks left above the 6 at exit (some can be what a static or a global still holds at the end, not a leak): waitmulti 44, signals 43, custommap 21, process 21 (globals at exit), waitregs 19, mapstrings 16, stringblocks 16, strings 15, tokens 15, waitvar 14, digests 12, arrays 11, waitdefaultowner 11, and 155 more tests with 1 to 10; the projects and the libraries were not checked

### Next build
- TextInput for the UI, where the user can type its own text
- Compiler: a trait with primary constructor parameters (`trait NodeUI(string id) { }`) is refused ("expected '{'"), while spec 11 (11.1.1, the redeclaration rule) speaks of the primary parameters of a class or trait; a constructor in the body works
- Enums: a value type that is not an integer is a normal compile error, "enums need integer values" (CodeGen.Switch.cs RegisterEnum; today "not supported yet (struct values need classes)"; spec 3.1 changed 2026-12-11)
- Network library (Libraries/Network, spec-network-lib.md; layout like Json and Regex: Code/ with lib.df and build.ps1, Native/ with netcore.c and sockets.dfbind, NetworkExample/). Next step:
  - A Linux check of the library and of NetworkExample (UDPSocket, WebSocket and NetworkExample are built, 0.0.349)
- IDE support and debugging with vs code, probably vs code plugin to also provide intellisense
  - Publish the DFlat extension: packages are made by IDEs/VS Code/package.ps1 (Linux server built in WSL first: dfcompiler from bin/linux, built with dotnet build --artifacts-path bin/linux). ID DFlat-CPU.dflat-language-support. Left: publish both .vsix with vsce publish --azure-credential --packagePath <both files> (az login --tenant 54a5207b-45d4-4836-bebd-0eae758cf55f --allow-no-subscriptions first); push IDEs/VS Code/images so the README screenshots show. vsce warns that the extension is not bundled (414 files): optional
  - intellisense: the language server written in Dflat (user 2026-12-06, option B: it pushes nativeCompiler toward the full compiler), over ConsoleStream and nativeCompiler; its errors grow as nativeCompiler grows (today: syntax only). The DFlat extension is the folder IDEs/VS Code (one set of files, ready to package; native_documentation.df is in it). Doc comment (user, 2026-12-06): `///` on the line above a declaration or at the end of its line; several `///` lines above form one block (spec 1.1). Built-ins documented in IDEs/VS Code/native_documentation.df (made 2026-12-06 from the compiler tables, the Dflat preludes and the spec; descriptions by the user); keep it in step with the compiler ([decision] a check or a generator)
  - library documentation (user 2026-12-09, spec 15.8): a library exports the `///` of its public declarations with them. To build: the compiler writes them into the .dflib / .dfpack (Dflat libraries and .dfbind); the language server reads the libraries of the project's libdirs (and what it imports with `import lib`) and shows them on hover and completion. The plumbing of sockets.dfbind and the raw Gfx C bindings have no `///` yet
- Cross build for Linux from Windows (2026-12-05): `--target linux-x64` fails at `#include <stdio.h>` (glfw.c of the gfx bindings, any program): the compiler gives clang only `--target=x86_64-unknown-linux-gnu`, no Linux headers and libraries. Checked by hand: the Visual Studio clang + its ld.lld cross builds a C program with `--sysroot=<folder> -fuse-ld=lld` and it runs in WSL. Needed:
  - compiler: option `--sysroot <folder>` (project `sysroot=`), passed with `-fuse-ld=lld` when building for Linux on another OS, also for the libraries and bindings built for the target (Program.cs, where `--target=` + Triples is added); write it in Compiler_Options.md
  - a sysroot folder kept outside the repo ([decision] the user chooses where): from WSL Ubuntu 24.04, usr/include, usr/lib/gcc/x86_64-linux-gnu/13, lib64/ld-linux-x86-64.so.2, and from usr/lib/x86_64-linux-gnu crt1.o crti.o crtn.o Scrt1.o libc.so libc.so.6 libc_nonshared.a libm.so libm.so.6 libmvec.so* libm.a libmvec.a libpthread* libdl* (symlinks resolved, ~160 MB); the same files also in lib/x86_64-linux-gnu, because libm.so names /lib/x86_64-linux-gnu/libm.so.6. A first copy is in the scratchpad (sysroot-linux-x64), not kept
  - gfx: Libs/linux-x64 has only libstbtruetype.a; it needs libglfw.so.3 and libvulkan.so.1 (from WSL), see the Linux item in Later (gfx)

### Parked
- [parked 2026-12-06] [decision] `text[i]` hint and its shared change counter. State (0.0.324): each thread remembers its last `text[i]` (df_bs_hint for block strings, df_sv_hint for non-ASCII texts of 256 bytes or more; below 256 bytes the text is scanned from its start). A hint is valid while the global counter df_str_gen (Runtime.cs, atomic with tasks) has not moved; it moves on every change of a block string, on df_str_set_lens / a char written in place when the text was or becomes non-ASCII of 256+ bytes, and on the free of such a text, of a block string or of a moved first allocation (class 13).
  - Problem: the counter is shared by all strings and all threads. Any thread changing any long non-ASCII or block string makes every other remembered read invalid, so a `text[i]` loop is linear or quadratic depending on what else runs (results stay correct, only the time changes). Same in one thread: a loop that reads `text[i]` and appends to another long non-ASCII string (`out += ...`) loses its hint at every step.
  - Discussed fixes: (a) a counter per string from a pool (user's idea): the first `text[i]` on a string gives it a counter; reuse of the oldest counter bumps it. Block strings can keep the counter number in the unused 16-bit `iters` field of the root (spec 4.4.4 text to change), no extra cost on writes; short strings, literals and C strings have no free header field, so they need a side table address -> counter, a lookup on each change/free of a long non-ASCII text. (b) a table of hint slots, one per thread; a change or free of a string clears the slots that remember it.
  - Open question (user, 2026-12-06): is the hint worth it for short strings at all? It costs a check on every df_str_set_lens and free; it pays only in loops by index over a 256-4091 byte non-ASCII text (3.6 KB read 200 times: 490 ms without, 4 ms with). Without it a read scans at most 4 KB; walking a text is the StringIterator's job. My recommendation was: per-string counter only for block strings (no cost), short strings either keep the shared counter or lose the hint. Before deciding: time appends and frees (ASCII / non-ASCII, short / block) with and without the checks, from the same generated C (A/B, back to back)

### Later (gfx)
- [later] a logging system, where Console output and panics of Window/Service programs would go
- [later, not now] Service as a registered service (Windows service manager, systemd/launchd files) and how a service learns it must stop (spec)
- gfx on linux (2026-12-05, WSL Ubuntu 24.04, llvmpipe): gfx, Sprite2D, Labels and MazeCrawler build and run (0.0.315alpha). Left: [decision] the compiler finds libglfw.so.3 and libvulkan.so.1 only in the library folders (spec 22), not in the system ones (/usr/lib/x86_64-linux-gnu): for the test they were linked into Libs/linux-x64 of the WSL copy; the Labels example defaults to a Windows font (on Linux give one as the argument); the Vulkan validation layer is not installed in WSL (sudo apt install vulkan-validationlayers); clang warns "-lm: linker input unused" on every library object built on Linux
- Test suite on Linux (2026-12-05): 1407/1428, the 21 failures are Windows expectations ([decision] per-OS expected files or masking in run-tests.ps1): exit code -1000 is 24 on Linux (9 tests), args3 (.exe), files (InvalidPathException), process (working-directory message), dflibout ("windows"), layout-win-x64 in libraries/counters, forms, packed, the win-x32 cross build (no stdio.h), target names in lib_dfc_no_target, lib_missing_binary, lib_no_binary, lib_old_version (the missing binary is reported first)
- Canvas: not a priority now
- Check performance of dfcompiler (low priority): building nativeCompiler (5,800 lines) takes ~37 s to C plus ~13 s of clang, ~50 times slower per line than dotnet build of dfcompiler; sample with dotnet-stack (installed) to find the slow spots; dfcompiler runs as a Debug build

### Gfx open points (X items, collected 2026-12-12 from the gfx specs in Libraries/Gfx)
gfx.core (specs-gfx-core.md)
- X2 Transform cache (3.5): one pass per frame for now, to revisit (performance)
- X3 Threading: which tasks may call gfx and where the OS messages are pumped; what happens when two runnables use objects of the same window
- X4 Lifetime: shutdown; what a closed object gives on read (1.5)
- X7 Init parameters of the context (probably none)
- X9 Nodes: reading the children of a node (the program owns the node objects)
- X10 [later, spec 2.9] texture array (descriptor indexing) for one draw; retained vertex buffers with X2
- X12 Shaders (5.10 open items): clashing built-in names (`vertex`, `texture`); where parameter values live (holder vs shader object); common base for `Material<S>` / `ShaderHolder<S>`; exception names for a shader that does not match; GPU buffers (storage vs textures as data); std140 vs std430 for `<fixed>`; alignment and padding on CPU and GPU; synchronization of computes with draws; exact shader subset; integer interface field without `<flat>`
- X13 The WebGPU backend: how it is selected and packaged inside the single library
- X14 Text console (7): an idea, not sure it is needed
- X15 Linux: the compiler finds libglfw.so.3 and libvulkan.so.1 only in the library folders, not in the system ones (see "gfx on linux" in Later (gfx))

gfx.input (specs-gfx-input.md; built: keyboard, mouse buttons, mouse position and movement)
- X16 Not built: the joypads (wait X22); the action events (8.7, wait X26, X27; only in the multitasking version of gfx, X40)
- X40 [decided 2026-12-12, Specs15.8, 19.1] libraries in two versions in one .dfpack: `multitasking=both` in the .dsprj, the preprocessor variable `multitasking`, the program links the version that matches it; gfx built that way, `addActionEvent` only in the multitasking version
- X47 UI layout timing: built 2026-12-13 for the changes of styles (addStyle, removeStyle, a property of a linked style): the viewport is marked dirty and laid out again whole at ctx.update() (GfxNative.beforeDraw, set by gfx.ui); setDOM still lays out at once. Left: lay out only the dirty subtree, repaint without layout for visual-only changes, a window resize, av sharing the unused space between the children (today it is taken as %, specs-gfx-ui 6.7), os resolved in the pass up
- X50 gfx.ui: a node class of the program draws nothing (UINodes.place knows only Div and Label): give NodeUI a public way to draw (spec 6.9) when the layout comes (X47)
- X59 gfx.ui box painting on the GPU (2026-12-13, idea, not decided): today background, borders, rounded corners and backgroundImage are drawn on the CPU into a texture of the borderbox (UINodes.finishPaint, boxPixels). A UI box shader would draw them from a few numbers per node (size, radii, border sizes and colors, the image rect): the rounded box by signed distance, the background image sampled from its UIImages texture (mode and alignment as a UV scale and offset, Tiled with a repeat sampler), clipped by discarding outside the shape. It would solve the soft boxes when scaled up, the full-size textures and the CPU redraw at each layout (X58). Needs a per-node material/shader for gfx.2d nodes (.dfsh, Material<S>) and a second texture with a repeat sampler
- X58 gfx.ui (2026-12-13): the computed style of each node is kept (UINodes.computedStyles) but nothing reads it yet: use it for partial layouts (X47). Borders and backgrounds: borderStyle Dashed/Dotted not built (all solid); the texture of a box is drawn in virtual pixels, so it is soft when the window is scaled up; a large box with a border or corners is a texture of its full size (a 9-slice would be smaller). Styles from code: open points in specs-gfx-ui 6.4 (clear one property, read the styles of a node, the parent of a style from code); the properties set from code are not checked (a fontSize of 0 or below, a negative length)
- X57 UIBasic main.df: catch UIWarningException around setDOM and print it (now a mistake in page.ui, as `padding: 1 O` with a space, goes unreported)
- X54 later (2026-12-12: not now, the UI syntax still changes fast): highlighting for .ui files in the VS Code extension (a dflat-ui language: tags, attributes, the style properties, lengths with their units, the <styles> block)
- X17 Analog input (axis, trigger): strength 0..1 with a dead zone, axes and vectors from pairs of actions (`getAxis`, `getVector`)
- X18 What an `Immediate` action answers to the three queries (probably only "just pressed", for one frame)
- X19 `Analog` and `Vector2`: a position or a movement since the previous frame; whether a stick is a `Vector2` and a trigger an `Analog`
- X20 An `InputAction` still held after `removeAction`: always inactive, or an exception
- X21 The values of the enums `Key`, `MouseButton`, `JoypadButton`, `JoypadAxis`
- X22 Several joypads and several fingers: how the event says which one (an index in the code, or a field)
- X23 Changing the actions while the program runs: counts from the next frame, or at once
- X24 Who owns an `InputAction` (the `Input` class or the program); with static methods, which window the events come from when there are several
- X25 A second `defineAction` with the same name: an error, or the existing action
- X26 `addActionEvent`: the trigger of an `Immediate` action (proposal `JustPressed`); triggers that do not fit the action type (`Change` on `Press`); when it fires (at `ctx.update()`); how an event is removed
- X27 `source` in `InputActionData`: the device only, or the whole `InputEvent`

gfx.ui (specs-gfx-ui.md, draft; too early to build, priority 2 of 2026-12-08)
- X28 Naming (`label` and `d` decided 2026-12-12): shorthands like `Grid`; `NodeUI` vs `UINode`
- X29 Markup: final syntax (`* ... []`, braces, XAML), lexer compatibility, inline style overrides, event binding in markup or only in code, escaping rules
- X30 Styles: `vector` vs `list` for several styles on a node; which properties accept `None`; units of Min/Max
- X31 Layout: in `ContentMode.None` with several children, center each child or the group
- X32 Text rendering: inside the node's canvas or as a `gfx.2d` label; font atlas strategy (per size, scaled, SDF in `gfx.2d`)
- X33 Widgets and DOM: how a property change marks the node dirty (UIWidget trait method); `createDOM` / `replaceDOM` replace or append; whether `getDOM` outputs styles
- X34 Events (callbacks decided 2026-12-12, Event<T> in the multitasking version, 6.8): the return path from tasks / async handlers; hit-testing and interaction detection
- X35 Scrolling and overflow: not designed (`Overflow: WhenNeeded`, `Placement: AbsolutePage / Sticky`, offsets, scrollbars, `gfx.2d` clipping)
- X36 Placement values `AbsolutePage` and `Sticky` still open in the property table
- X37 6.10 assumptions: 1 (rounding down) and 3 (italic as skew) are marked False but still listed to confirm; 2 (`Bold` keeps advances) and 4 (`OwnSizePercent` on an auto-sized dimension) to confirm
- X38 `ViewportUI`: how a .ui file is attached to a viewport and names its class (6.9); `uicall` open points (Specs11.1.2: modifier order, signatures, static, how gfx reaches the table)


## Details

The open items of the compiler, moved from Compiler/CompilerStatus.txt (2026-11-29). CompilerStatus keeps only what is done.

### Later (moved from Next build, 2026-11-30)

- Dha Flatty Bird (Code examples): to redo on the new gfx library once it is finished (still old gfx: include=, import gfx)

Found while building gfx (2026-11-29):

### Open items

```
[ ] = to do; [n] = the build order set by the user, the lowest open number first; ! = needs a decision; !! = needs a specification. Built items leave this list and go to Compiler/CompilerStatus.txt (Changes)

Multitasking (details in Specs/specs-progress.md, Multitasking)
   [ ]!! M2 Parent, children of a Runnable: design open (user 2026-11-28: Runnable = trait of Process, Task, Thread; the main program is a Process; a thread lives in its task, hard parenting; a linked task only dies with its parent, soft parenting)
   [ ]!! M5 (parked 2026-11-26, the user designs it later) The lends that outlive the lender: the latent ownership transfer of 20.12 (tested: a thread that has a plain vec of a function that ended stops at the first use, with no message), in place of the temporary rule of the lends of a waited call (a wait past the timeout, it can make deadlocks); & parameters of the constructor of a task, Task(Filler, &buff), the example of 20.12
   [ ] M6 hardKill() and the release of the locks of a hard-killed runnable (20.10): it needs the per-task heaps (20.12)
   [ ] M7 asparent for tasks (20.11), per-task heaps (20.12)
   [ ]!! M8 Not designed or parked: farm (20.5), pipe (20.6), chapter 21 (Process, PostOffice, MailBox), thread pool and priority

What the compiler refuses ("feature not supported", "not built yet"), sorted by need; the user moves items

Nice to have (when there is time)
 Counted and weak
   [ ]!! N4 @x as a bare expression ((@a).n, @a == a: the spec gives it no meaning)
   [ ] N8 an array given to a writable pointer parameter of a native: spec 22.3.3 passes it as it is (`uncompress(dest, len, src, src.len)` to `&*u8 dest`), the compiler refuses it ("cannot convert arr<u8> to pointer<&u8> (spec 12.1)"); the mappings write `pointer.to(&buffer)` (found 2026-12-08)
 Generics
   [ ] H8 Value parameters of r16, r128 and dec (the types do not exist yet)
   [ ]!! H8 where on "another type expression" (spec 11.3.1 names it, with no example)
 Globals and compiled libraries
   [ ]! H15 global@ (18.9): the lock of a part ranks after the lock of its global (calling the global while holding the lock of one of its parts: raise at once, a compile error when visible); not written in the spec yet
 Pointers and handles
   [ ]!! H11 Pointers to collections, strings, string variables, fields of objects, list items, structs that hold strings or objects; pointers inside collections and tuples; a pointer stored outside a variable; pointer fields; a pointer to a const that is not a literal; bounds in parameter and result types
   [ ]! H12 Handles with a destructor inside tuples or collections; the other handle parameter forms

Not now
   [ ] i128, i256, u128, u256, r16, r128; literals wider than 64 bits
   [ ] dec
   [ ] The transmutes between the type pairs not built
	 [ ] BigInt library to allow indefinitely big integers, similar to C# equivalent
```

### Left of features that are built

- Root.IO: Exclusive / Shared are accepted but not enforced, u64 stands for uns
- Compiler options: the rest of the options and of the .dsprj project file keys, defined in Compiler_Options.md (today they give "not built yet")
- Root.ExecProcess: the Process object, ProcessEndBehavior
- .hash: namespaces in the class names (always Root.), multi-type values, wide natives, Exception values, the Keyable check, the hash of a type (i32.hash)
- Arrays (checked 2026-12-10): a range as a value (`var r = 1..3`: "'Range' expressions are not supported yet"); no warning for an item read before it is written (`arr<i32>[3] b` then `b[1]`)
- Strings (checked 2026-12-10, 300000 passes of a loop): one declaration in a loop body does not leak (`arr<string>`, `(string, i32)`, `var s = ...`), two do: `var s` + `var u` (72 MB), `arr<string>` + `(string, i32)` or + `var s` (48 MB), `(string, i32)` + `var s` (83 MB); two `string` declarations do not. Not checked again: a for-in over a new string left with return
- Silent exceptions: catches in callers do not see them yet
- Parsing: no dec
- Traits: static / specific dispatch is not chosen (always dynamic)
- Equality: with only an equals in the class they compare by identity
- Collections: the compile-time proof of a change in a loop
- Generic set keys: a new object key of a set type (`km[Animal("k")] = 1` with `map<Keys, i32>`) is cloned into the map and the new object ends at once; it could move in
- Counted and weak: counted fields in a field group
- Handles whose null is not 0 (`invalid -1`): a new arr<Fd>[n] still starts at 0, not null (struct fields are done, 0.0.311)
- Pointers to addr (`&*addr`, an `&addr` native parameter) and the transmute from u64 to addr are not supported: vkMapMemory gives its address as a u64 (vulkan.dfbind)
- Handles: `== null` works only on a variable or a field; on an item or a cast (`fds[0] == null`, `(Surface)x == null`) it gives "values are never null"

### From old memory notes (checked 2026-12-10, 0.0.349)

- string?: `set<string?>` and `map<string?, T>` keys compile and run, but spec 7.1 ("Built: ...") does not list them
- Root.ExecProcess: env parameter for the child, tryGetVar (stdlib spec 7.1 Later, not built)
- Panic exit codes: deferred to 0.1.0

### Exceptions

- static records for silent exceptions without fields, (char) with an invalid code point, (done: an unhandled non-silent exception inside atEnd is a panic), constructors that return (null, error). Library exception lists: not needed (spec 15.8)

### Other items (checked against CompilerStatus 2026-12-05)

- Generics: definition-time checking of bodies
- dfoot (spec 5): not built yet (refused as a feature)
- Move parameters on non-objects, volatile references, reference parameters on constructors, (&) borrows that replace an object
- Lambdas: function types as map keys and set items ([decision]); the rest of spec 13.3.6 was built in 0.0.95alpha
- Pointers (all five steps built, 0.0.137-0.0.141alpha; callbacks 0.0.159alpha): Root.Alignment values are not compile-time constants yet (array sizes, value parameters), cache is always 64 (no compiler option); *T to &*T in unsafe code ([decision] its form); a pointer to a local const that is not an integer literal; calls to unsafe functions are not restricted (only unsafe classes are); *arr<T> parameters; pointers to pointers given to C. Not built: pointers in fields, collections and tuples, pointers to objects, strings and fields of objects, a pointer to the item of a list node, the lock of an arr given to a pointer by assignment (only declarations lock it)
- Alignment, volatile (volatile *T is parsed and refused); addr is built only as the opaque handle of spec 15.9 (no arithmetic, no printing)
- 128/256-bit ints, r16/r128 (i128 exists only inside the compiler, for i64 with u64 calculations)
- dec, and its parse
- real (native size), --native-real, --native-addr; --native-int with 8, 16, 128, 256; the cpus of spec 19.1 other than x86, x64, arm64 (int and uns are done: native size, main may return int and gives an i32 exit code)
- Streams: TextStream, MemoryStream, async write, array views as buffers (Stream, FileStream, ConsoleStream and readAsync are built)
- DateTime library (CalendarDate, ZonedDateTime); date, time, clock and lapse are built
- Runtime without C library
