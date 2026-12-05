Things we should do

- [not started] have debug mode for compiled files and an ability to attch a real debugger
- [pre-spec] network library
- [in progress] self compilation: Compiler/nativeCompiler, the preprocessor and the lexer are ported (2026-12-05, same tokens and errors as dfcompiler --tokens on all 1515 test files, compare-lexer.ps1; nativecompiler --time n file times them); the parser is next
- [minimal specs] gfx.ui
- [in progress] gfx.2d
- [pre-spec] gfx.3d
- [in progress] c-interop
- [not started] SIMD
- [not started] embedding ASM and C
- [pre-spec] Entity Framework
- [not started] Global input system

### Problems
- An index with mixed integer arithmetic is refused: `src[pos + n]` (uns + i32) gives "an index must be an integer, not i128"; spec 3.5.1 says a mixed result that no typed place receives becomes an i64 (found porting the lexer, nativeCompiler/lexer.df works around it with a local)
- `text[pos]` on a string decodes from the start of the text (or of its block, for a block string; reads never move the cursor of 4.4.4): a loop over the characters by index is quadratic (lexing a 1.6 MB file took 82 s). StringIterator (4.6, 0.0.317) is the way to walk a text (the lexer uses it: 1.7 s); the ASCII shortcut is built (0.0.318: an ASCII short string or block is indexed directly); still open: a block string walks its blocks to reach the index (one step per 4 KB block), and a non-ASCII text still decodes
- A lapse cannot be read as a number: `(i64)(b - a)` gives "cannot cast lapse to i64" and spec 3.4 names no member for it (nativeCompiler/main.df parses its printed text to time the lexer)
- `Root.IO.File("x")`, a constructor written with its full namespace, gives "unknown function" (the type `Root.IO.File` and the bare `File("x")` work)

### Next build


### Later (gfx)
- gfx on linux (2026-12-05, WSL Ubuntu 24.04, llvmpipe): gfx, Sprite2D, Labels and MazeCrawler build and run (0.0.315alpha). Left: (!) the compiler finds libglfw.so.3 and libvulkan.so.1 only in the library folders (spec 22), not in the system ones (/usr/lib/x86_64-linux-gnu): for the test they were linked into Libs/linux-x64 of the WSL copy; the Labels example defaults to a Windows font (on Linux give one as the argument); the Vulkan validation layer is not installed in WSL (sudo apt install vulkan-validationlayers); clang warns "-lm: linker input unused" on every library object built on Linux
- Test suite on Linux (2026-12-05): 1407/1428, the 21 failures are Windows expectations (!: per-OS expected files or masking in run-tests.ps1): exit code -1000 is 24 on Linux (9 tests), args3 (.exe), files (InvalidPathException), process (working-directory message), dflibout ("windows"), layout-win-x64 in libraries/counters, forms, packed, the win-x32 cross build (no stdio.h), target names in lib_dfc_no_target, lib_missing_binary, lib_no_binary, lib_old_version (the missing binary is reported first)
- Left from step 4 (done 2026-12-05): Label.size is a tuple, not a field group, because a group named size clashes with Font.size (compiler: "a group name cannot be the name of another member yet" for a member of a class; a struct field with a group name works since 0.0.314alpha, CodeGen.FieldGroups.cs); labels: no vertical alignment, no height limit, no kerning; sheets: no pivot per frame, no frame names; the Labels example does not show align/width yet
- Canvas: not a priority now


## Details

The open items of the compiler, moved from Compiler/CompilerStatus.txt (2026-11-29). CompilerStatus keeps only what is done.

### Later (moved from Next build, 2026-11-30)

- Dha Flatty Bird (Code examples): to redo on the new gfx library once it is finished (still old gfx: include=, import gfx)

Found while building gfx (2026-11-29):

### Open items

```
[ ] = to do; [n] = the build order set by the user, the lowest open number first; ! = needs a decision; !! = needs a specification. Built items leave this list and go to Compiler/CompilerStatus.txt (Changes)

Multitasking (details in Specs/specs-progress.md, Multitasking)
   [ ]!! M1 Properties through the handle of a task (design open)
   [ ]!! M2 Parent, children of a Runnable: design open (user 2026-11-28: Runnable = trait of Process, Task, Thread; the main program is a Process; a thread lives in its task, hard parenting; a linked task only dies with its parent, soft parenting)
   [ ]!! M3 A mutex as a class field (not in spec 20.13; refused with "feature not supported")
   [ ]! M4 Static objects written by threads: a borrow kept by a declaration at the top level of the program (locked for its statement only); a lent result of a static object returned by a function (copy it, or refuse it?)
   [ ]!! M5 (parked 2026-11-26, the user designs it later) The lends that outlive the lender: the latent ownership transfer of 20.12 (tested: a thread that has a plain vec of a function that ended stops at the first use, with no message), in place of the temporary rule of the lends of a waited call (a wait past the timeout, it can make deadlocks); & parameters of the constructor of a task, Task(Filler, &buff), the example of 20.12
   [ ] M6 hardKill() and the release of the locks of a hard-killed runnable (20.10): it needs the per-task heaps (20.12)
   [ ] M7 asparent for tasks (20.11), per-task heaps (20.12)
   [ ]!! M8 Not designed or parked: farm (20.5), pipe (20.6), chapter 21 (Process, PostOffice, MailBox), thread pool and priority

What the compiler refuses ("feature not supported", "not built yet"), sorted by need; the user moves items

Nice to have (when there is time)
 Classes and traits
   [ ]! H2 A trait whose constructors do not all chain (spec 11.2 gives no rule)
 Counted and weak
   [ ]! N3 = null on a shared &@T? (null is "no cell" today); the parameter type of the lambda of filter / map / reduce / sort on a collection of counted objects (@Dog as the loop variable, or Dog as sort takes today); & of a counted value to a &T parameter
   [ ]!! N4 @x as a bare expression ((@a).n, @a == a: the spec gives it no meaning)
 Values
   [ ]! F17 Set values: a string or object member inside a tuple or a collection; read as an object or a tuple type; keys of sets whose members are not exact natives
   [ ]!! H14 Enums with struct values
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
- Arrays (old note, check): sort with a lambda (no lambdas yet), sort and copyFrom of objects (a comparer, cloning), views and ranges as values, sized declarations (arr<T>[n] x), warning for elements read before fill
- Strings (old note, check): still leaking (never a double free): the items of arrays (arrays are never freed), strings in tuples, var declarations of strings, a for-in over a new string left with return. An owner that ends or is assigned again while a borrow is alive: see PRIORITY 1, A
- Silent exceptions: catches in callers do not see them yet
- Parsing: no dec
- Traits: static / specific dispatch is not chosen (always dynamic)
- Equality: with only an equals in the class they compare by identity
- Collections: the compile-time proof of a change in a loop
- Counted and weak: counted fields in a field group
- Handles whose null is not 0 (`invalid -1`): a new arr<Fd>[n] still starts at 0, not null (struct fields are done, 0.0.311)
- Pointers to addr (`&*addr`, an `&addr` native parameter) and the transmute from u64 to addr are not supported: vkMapMemory gives its address as a u64 (vulkan.dfbind)
- Handles: `== null` works only on a variable or a field; on an item or a cast (`fds[0] == null`, `(Surface)x == null`) it gives "values are never null"

### Exceptions

- static records for silent exceptions without fields, (char) with an invalid code point, (done: an unhandled non-silent exception inside atEnd is a panic), constructors that return (null, error). Library exception lists: not needed (spec 15.8)

### Other items (checked against CompilerStatus 2026-12-05)

- Generics: definition-time checking of bodies
- dfoot (spec 5): not built yet (refused as a feature)
- Move parameters on non-objects, volatile references, reference parameters on constructors, (&) borrows that replace an object
- Lambdas: function types as map keys and set items (undecided); the rest of spec 13.3.6 was built in 0.0.95alpha
- Pointers (all five steps built, 0.0.137-0.0.141alpha; callbacks 0.0.159alpha): Root.Alignment values are not compile-time constants yet (array sizes, value parameters), cache is always 64 (no compiler option); *T to &*T in unsafe code (its form is open); a pointer to a local const that is not an integer literal; calls to unsafe functions are not restricted (only unsafe classes are); *arr<T> parameters; pointers to pointers given to C. Not built: pointers in fields, collections and tuples, pointers to objects, strings and fields of objects, a pointer to the item of a list node, the lock of an arr given to a pointer by assignment (only declarations lock it)
- Alignment, volatile (volatile *T is parsed and refused); addr is built only as the opaque handle of spec 15.9 (no arithmetic, no printing)
- 128/256-bit ints, r16/r128 (i128 exists only inside the compiler, for i64 with u64 calculations)
- dec, and its parse
- real (native size), --native-real, --native-addr; --native-int with 8, 16, 128, 256; the cpus of spec 19.1 other than x86, x64, arm64 (int and uns are done: native size, main may return int and gives an i32 exit code)
- Streams: TextStream, MemoryStream, ConsoleStream, async write, array views as buffers (Stream, FileStream and readAsync are built)
- DateTime library (CalendarDate, ZonedDateTime); date, time, clock and lapse are built
- Runtime without C library
