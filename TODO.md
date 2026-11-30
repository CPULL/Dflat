Things we should do

- [not started] have debug mode for compiled files and an ability to attch a real debugger
- [pre-spec] network library
- [in progress] self compilation
- [minimal specs] gfx.ui
- [in progress] gfx.2d
- [pre-spec] gfx.3d
- [in progress] c-interop
- [not started] SIMD
- [not started] embedding ASM and C
- [not started] Entity Framework
- [not started] Global input system

### Problems
Using visible Ref Counts for Sprites is a bit too heavy.
Because we are using handles we can try to be more silent about them and hide the ref count in the handle

### Next build

- Imports (spec 16.1, changed 2026-11-29): only the namespace part of an import is case-insensitive; the imported name is written as declared (`import root.console` becomes a compile error; 0.0.274 accepts it). Tests to change with the build: importcase.df (`import root.console`, `import ROOT.MATH`) and projects/importcase/main.df (`import App.Shapes.circle, APP.shapes.TWICE`, `import root.console`): write the names as declared, and add error tests for the wrong case.

- All required for the gfx library, in particular the special pointers required by Vulkan. Today we use a temp C lib but we should connect directly to Vulkan lib as soon as possible.

Found while building gfx (2026-11-29), in the order they block it:
- A qualified call inside a class that has a method of the same name finds the method: `gfx.glfw.createWindow(...)` in `GfxCtx` (which has its own `createWindow`) calls `GfxCtx.createWindow`. gfx works around it with a function outside the class
- `internal` (16.1) reaches a namespace and its sub-namespaces, not its siblings: gfx.core cannot call the internal members of gfx.input, so the frame hooks of `Input` are public for now. A decision: a library-wide visibility, or gfx.input under gfx.core
- `clock.seconds` (spec 3) is not built ("member 'seconds' of clock is not supported yet"); the gfx examples count the frames instead
- Some ownership checks skip the functions of a compiled library (they look only at functions with a body): fixed for `&@T`, `&%T` and `&T` results; `->T` results and the other declaration checks of a library function still to go through
- A variable named `pointer` (`&InputAction pointer = ...`) gives "'pointer' owns its object: give it a new object": `pointer` is the pointer type (12.1); the message should say so
- Open (spec 22): whether a `.dfpack` also carries the libraries it requires (gfx.dfpack with glfw and gfxcore inside); today they are found by the scan (Sprite2D: libdirs=../../Source and ../../Libs)
- An error in the C variadic part of a binding (its source block) points to the line of the built `.dflib`, not to the line of the `.dfbind`
- A library build (`lib.df`) is not built by itself when a program imports it and its `.dflib` is missing or stale: only a `.dfbind` is (spec 22 says so; the tests build them first)
- Libraries/Gfx/Old/Demo/demo.dsprj still writes include= (the old gfx, ignored)

## Details

The open items of the compiler, moved from Compiler/CompilerStatus.txt (2026-11-29). CompilerStatus keeps only what is done.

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
   [ ]! N1 A trait whose constructors do not all chain (spec 11.2 gives no rule)
   [ ] N2 A weak result among several results (fun %T, i32 f())
 Counted and weak
   [ ]! N3 = null on a shared &@T? (null is "no cell" today); the parameter type of the lambda of filter / map / reduce / sort on a collection of counted objects (@Dog as the loop variable, or Dog as sort takes today); & of a counted value to a &T parameter
   [ ]!! N4 @x as a bare expression ((@a).n, @a == a: the spec gives it no meaning)
 Values
   [ ]! N5 Set values: a string or object member inside a tuple or a collection; read as an object or a tuple type; keys of sets whose members are not exact natives
   [ ]!! N6 Enums with struct values

Generics
   [ ] G1 Value parameters of r16, r128 and dec (the types do not exist yet)
   [ ]!! G2 where on "another type expression" (spec 11.3.1 names it, with no example)

Globals and compiled libraries
   [ ] L1 Several targets on fields of two globals in one statement
   [ ] L2 Compiled libraries: the traits of a library class, the fields of a library global, non-constant defaults in the interface
   [ ]! L3 global@ (18.9): the lock of a part ranks after the lock of its global (calling the global while holding the lock of one of its parts: raise at once, a compile error when visible); not written in the spec yet

Pointers and handles
   [ ]!! P1 Pointers to collections, strings, string variables, fields of objects, list items, structs that hold strings or objects; pointers inside collections and tuples; a pointer stored outside a variable; pointer fields; a pointer to a const that is not a literal; bounds in parameter and result types
   [ ]! P2 Handles inside tuples or collections; the other handle parameter forms
 Statements
   [ ] P3 atEnd after a statement: var among several targets (var a, var b = two()), var of a counted or weak value
   [ ] P4 C interop corners: callbacks in struct fields or returned by C; pointers to pointers or to strings given to or returned by C; volatile parameters; a bool buffer in a struct<fixed>

Not now
   [ ] i128, i256, u128, u256, r16, r128; literals wider than 64 bits
   [ ] dec
   [ ] The transmutes between the type pairs not built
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

### Exceptions

- static records for silent exceptions without fields, (char) with an invalid code point, (done: an unhandled non-silent exception inside atEnd is a panic), constructors that return (null, error). Library exception lists: not needed (spec 15.8)

### Older notes (from the old "not built" list: some may be built already, check before building)

- Generics: definition-time checking of bodies
- dfoot (7c); vec, list, map, hmap, set and hset are built in part (see below)
- Ownership, move, copy, refcount
- Move parameters on non-objects, volatile references, reference parameters on constructors, (&) borrows that replace an object
- Lambdas and captures: the rest of spec 13.3.6 (counted and weak captures, &a of strings and arrays, modes in function types, function types in fields and collections, f1!, the &a lock)
- Pointers: steps 1 to 3 built (0.0.137-0.0.139alpha). Root.Alignment values are not compile-time constants yet (array sizes, value parameters), cache is always 64 (no compiler option). Step 4 built (0.0.140alpha); not in it: *T to &*T in unsafe code (its form is open), a pointer to a local const that is not an integer literal, calls to unsafe functions are not restricted (only unsafe classes are). Step 5 built (0.0.141alpha): all five pointer steps are done. Left: callbacks (pointer.to(f(...))), *arr<T> parameters, pointers to pointers given to C. Not built: pointers in fields, collections and tuples, pointers to objects, strings and fields of objects, a pointer to the item of a list node, the lock of an arr given to a pointer by assignment (only declarations lock it)
- Alignment, volatile; addr is built only as the opaque handle of spec 15.9 (no arithmetic, no printing)
- 128/256-bit ints, r16/r128
- dec
- real (native size), --native-real, --native-addr; --native-int with 8, 16, 128, 256; the cpus of spec 19.1 other than x86, x64, arm64 (int and uns are done: native size, main may return int and gives an i32 exit code)
- parse of dec
- Compiled libraries (spec 15.8)
- TextStream, MemoryStream, ConsoleStream, async read / write, array views as buffers
- DateTime library (CalendarDate, ZonedDateTime)
- Runtime without C library
