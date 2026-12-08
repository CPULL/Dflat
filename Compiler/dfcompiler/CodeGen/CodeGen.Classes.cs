using System.Text;
using dfparser;

namespace dfcompiler;

enum Vis {
  Private,
  Internal,
  Atrium,     // the whole library, or the whole program (spec 1.6.1)
  Public
}

sealed class FieldInfo {
  public FieldInfo(string name, string type, ClassInfo owner, Node at) {
    Name = name;
    Type = type;
    Owner = owner;
    At = at;
  }

  public string Name { get; }
  public string Type { get; }
  public ClassInfo Owner { get; }
  public Node At { get; }
  public Vis Visibility { get; set; } = Vis.Private;
  public bool IsStatic { get; set; }
  public bool IsConst { get; set; }
  public bool FromParam { get; set; }
  public bool IsParentRef { get; set; }      // &Parent name as parent (spec 12.5): a reference, not owned
  public bool ReadOnlyRef { get; set; }      // a plain (read-only) parent: only unrestricted and asparent functions are called through it
  public bool Hidden { get; set; }           // a field of the compiler (the children of a parent, the slot of a child)
  public bool IsReadOnly { get; set; }       // readonly (spec 11.1.4): read with its visibility, written only by the class
  public bool IsWeak { get; set; }           // _T name (spec 12.7): does not own its object, read through enforce, set with = _x
  public bool IsCounted { get; set; }        // @T name (spec 12.7): a user of a counted object, the C field holds the counting block (df_rc*)
  public bool IsWritable { get; set; }       // &@T name, &%T name (spec 12.7): read/write, its object has a lock
  public bool HasAccessors { get; set; }     // a property with R: / W: blocks (spec 11.1.4): read and written through get_ and set_
  public bool CanRead { get; set; } = true;
  public bool CanWrite { get; set; } = true;
  public Node? Init { get; set; }
  public FunSig? StaticInit { get; set; }
  // a field of a group is named "group.field" (spec 11.1.4.1): "__" in C
  string CBase => Name.Replace(".", "__");
  public string? ImportedSymbol { get; set; }   // a static field of a class of a compiled library: the C variable of the library (spec 15.8)
  public string? Library { get; set; }          // a static field of a class of the library being built: its symbol carries the library name (spec 15.8)
  public string CName => ImportedSymbol ?? (IsStatic ? (Library != null ? $"s_{Library}_{Owner.Name}_{CBase}" : $"s_{Owner.Name}_{CBase}") : Owner.IsTrait ? $"t_{Owner.Name}_{CBase}" : $"m_{CBase}");
}

sealed class ClassInfo {
  public ClassInfo(string name, Node node, int index) {
    Name = name;
    Node = node;
    Index = index;
  }

  public string Name { get; }
  public Node Node { get; }
  public int Index { get; }
  public ClassInfo? Parent { get; set; }
  public List<FieldInfo> Fields { get; } = new();            // own fields, instance and static, in declaration order
  public List<ParamSig> PrimaryParams { get; } = new();
  public List<FunSig> Vtable { get; } = new();                // virtual slots, the parent's first
  public FunSig? Ctor { get; set; }
  public FunSig? Init { get; set; }
  public List<Node> CtorNodes { get; } = new();              // the constructors written in the body (spec 11.1.1)
  public List<Node> Fragments { get; } = new();              // the atEnd blocks after its constructors: destructor fragments (spec 11.4)

  // traits: a trait is a ClassInfo that is never instantiated
  public bool IsException { get; set; }                       // derives (directly or not) from Exception
  public FunSig? Dtor { get; set; }                           // the atEnd after the class
  public Node? EqualsNode { get; set; }                       // equals(T other), compiled once for each T
  public bool IsTrait { get; init; }
  public ClassInfo? Super { get; set; }                       // the parent trait
  public bool ChainsToSuper { get; set; }                     // the constructors of this trait chain to the parent trait: : Base(...) (spec 11.2)
  public List<ClassInfo> Traits { get; } = new();             // the traits a class lists in its header
  public HashSet<string> AliasedTraits { get; } = new();       // copies of a generic trait written through an alias in the header (spec 11.3.2)
  public List<ImplInfo> Impls { get; } = new();
  public List<FunSig> TraitMethods { get; } = new();          // the methods of a trait, in slot order
  public FunSig? InitFun { get; set; }                        // a trait: its property initializers and constructor body (__tinit)
  public HashSet<string> Hooked { get; } = new();             // a trait: the methods with executeBefore / executeAfter (the class implements __impl_<name>)
  public FieldInfo? ParentField { get; set; }                 // a child class: its reference to the parent (spec 12.5)
  public bool HasChildren { get; set; }                       // a parent class: it keeps the list of its adopted children
  // the class record: named by the full namespace and the name of the class, the same in every unit that uses it; its id number is
  // given when the program is built (spec 15.8)
  public string Descriptor => ImportedRecord ?? (!StdlibRecord && SourceMap.NamespaceOf(Node.Line) is string ns && ns != ""
    ? $"df_cls_{ns.Replace(".", "__")}__{Name}" : $"df_cls_{Name}");
  // a class of a compiled library (spec 15.8): its record and its C fields come from the .dfi, its methods and constructors are its symbols
  // the descriptor of an exception class: named like the record, so a program can name the one of a library (spec 15.8)
  public string ExcDescriptor => "df_desc_" + Descriptor["df_cls_".Length..];
  public string? ImportedRecord { get; set; }
  public bool StdlibRecord { get; init; }   // a class of the standard library written in Dflat (Stream, File): its record has no namespace, one name in every unit
  public string? ImportedLayout { get; set; }
  public bool IsImported => ImportedRecord != null;
  // the descriptor of a trait (df_impl_of compares its address): a trait of a compiled library is the library's (spec 15.8)
  public string TraitSymbol => ImportedRecord ?? $"df_trait_{Name}";
  public string StructName => $"c_{Name}";
}

// Classes (spec 11.1, 11.1.1, 11.1.2): objects, fields, primary constructors, methods, statics, single inheritance.
// An object is a pointer to a struct that starts with its class descriptor; fields follow, the parent's first.
// Methods are C functions taking the object first; overridable methods are called through the class vtable.
public sealed partial class CodeGen {
  readonly Dictionary<string, ClassInfo> classes = new();
  readonly List<ClassInfo> classOrder = new();               // parents before children
  readonly StringBuilder classGlobals = new();
  readonly StringBuilder classCode = new();
  readonly List<FieldInfo> staticOrder = new();              // statics in the order their initializers must run
  readonly Dictionary<string, (string CName, string Type)> globalConsts = new();   // top-level const: seen by every function
  readonly Dictionary<string, System.Numerics.BigInteger> globalConstValues = new();   // the top-level consts with an integer literal value
  readonly List<string> globalConstOrder = new();
  FunSig? globalConstsInit;
  ClassInfo? currentClass;
  bool initializing;                                         // compiling a constructor or a static initializer: const fields can be set
  FunSig? currentFun;

  // an object type: a class or a trait
  bool IsClass(string type) => classes.ContainsKey(type) || traits.ContainsKey(type);

  bool IsSubclass(string type, string ancestor) {
    if (!classes.TryGetValue(type, out var cls)) {
      return false;
    }
    for (var c = cls; c != null; c = c.Parent) {
      if (c.Name == ancestor) {
        return true;
      }
    }
    return false;
  }

  // steps from a class up to an ancestor (0 for the same class)
  int ClassDistance(string type, string ancestor) {
    int steps = 0;
    if (!classes.TryGetValue(type, out var start)) {
      return 20;                                // a trait: farther than any parent class
    }
    for (var c = start; c != null; c = c.Parent, steps++) {
      if (c.Name == ancestor) {
        return steps;
      }
    }
    return 15;                                  // a trait the class implements
  }

  bool NullByDefault(string type) => type == "string" || IsTimeType(type) || IsArr(type) || IsClass(type);

  // ---------------------------------------------------------------- declaring and registering

  void DeclareClasses(Node program) {
    DeclareTraits(program);
    foreach (var node in program.Children.Where(child => child.Kind == "Class")) {
      string name = node.Text!;
      if (classes.ContainsKey(name) || traits.ContainsKey(name) || enums.ContainsKey(name) || IsKnownType(name) || name == "Exception"
          || IsSetName(name) || genericClasses.ContainsKey(name)) {
        throw Error($"the name '{name}' is already used by a type", node);
      }
      var info = new ClassInfo(name, node, classes.Count) {
        ImportedRecord = node.Children.FirstOrDefault(child => child.Kind == "ImportedRecord")?.Text,
        ImportedLayout = node.Children.FirstOrDefault(child => child.Kind == "ImportedLayout")?.Text,
        StdlibRecord = stdlibNodes.Contains(node)
      };
      classes[name] = info;
      typeDefs.Append($"typedef struct c_{name} c_{name};\n");
    }
    typeDefs.Append('\n');
  }

  static (Vis Visibility, bool Explicit, bool IsStatic, bool IsConst, bool IsOverride) ReadMods(Node member) {
    var mods = member.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ') ?? Array.Empty<string>();
    Vis visibility = mods.Contains("public") || mods.Contains("unrestricted") ? Vis.Public : mods.Contains("atrium") ? Vis.Atrium
      : mods.Contains("internal") ? Vis.Internal : Vis.Private;
    bool explicitVisibility = mods.Contains("public") || mods.Contains("internal") || mods.Contains("atrium") || mods.Contains("private") || mods.Contains("unrestricted") || mods.Contains("asparent");
    return (visibility, explicitVisibility, mods.Contains("static"), mods.Contains("const"), mods.Contains("replace"));
  }

  void RegisterClasses() {
    // parents
    foreach (var cls in classes.Values) {
      var bases = cls.Node.Children.FirstOrDefault(child => child.Kind == "Bases");
      if (bases == null) {
        continue;
      }
      bool sawTrait = false;
      foreach (var baseType in bases.Children) {
        string baseName = baseType.Text ?? "";
        bool viaAlias = false;
        if (baseType.Children.Count == 0 && !classes.ContainsKey(baseName) && !traits.ContainsKey(baseName) && !genericClasses.ContainsKey(baseName)
            && typeAliases.TryGetValue(baseName, baseType, out var aliasedBase) && traits.ContainsKey(aliasedBase)) {
          baseName = aliasedBase;   // class Both : Source<i32>, SourceString with alias Source<string> as SourceString (spec 11.3.2, 16)
          viaAlias = true;
        }
        if (baseName is "Root.Class" or "Class") {
          Warn("Root.Class is the implicit base of every class and is never written", baseType, 1);
          continue;
        }
        if (genericClasses.TryGetValue(baseName, out var genericBase)) {
          // Container<string> or Sequence with (Item is u32): the copy of the generic trait; Stack<i32>: the copy of a generic parent class
          var withNode = baseType.Children.FirstOrDefault(child => child.Kind == "With");
          var typeArgNodes = baseType.Children.Where(child => child.Kind != "With").ToList();
          List<string> traitArgs;
          if (genericBase.HasPlaceholders) {
            var typeParams = genericBase.TypeParams;
            if (typeArgNodes.Count > 0 && typeParams.Count == 0) {
              throw Error($"'{baseName}' has placeholders, not type parameters: write {baseName} with (...)", baseType);
            }
            if (typeArgNodes.Count == 0 && typeParams.Count > 0) {
              throw Error($"'{baseName}' is generic: write its type arguments, {baseName}<...> with (...)", baseType);
            }
            if (withNode == null) {
              throw Error($"'{baseName}' has placeholders: fix them, as in {baseName}{(typeParams.Count > 0 ? "<...>" : "")} with ({genericBase.Placeholders[0].Name} is type)", baseType);
            }
            foreach (var bind in withNode.Children.Where(bind => !genericBase.Placeholders.Any(p => p.Name == bind.Text))) {
              throw Error($"'{bind.Text}' is not a placeholder of {baseName}", bind);
            }
            traitArgs = typeParams.Count > 0 ? TypeArgsOf(typeArgNodes, typeParams) : new List<string>();
            if (traitArgs.Count != typeParams.Count) {
              throw Error($"{baseName} takes {typeParams.Count} type argument(s), not {traitArgs.Count}", baseType);
            }
            foreach (var placeholder in genericBase.Placeholders) {
              var bind = withNode.Children.FirstOrDefault(b => b.Text == placeholder.Name)
                ?? throw Error($"the placeholder '{placeholder.Name}' of {baseName} is not fixed: add ({placeholder.Name} is type) to 'with'", baseType);
              traitArgs.Add(ResolveType(bind.Children[0]));
            }
          } else {
            if (withNode != null) {
              throw Error($"'{baseName}' has no placeholders: 'with' does not apply", withNode);
            }
            if (typeArgNodes.Count == 0 && baseName == "Comparable" && genericBase.Params.Count == 1) {
              traitArgs = new List<string> { cls.Name };   // Comparable alone: compared with its own class (spec 11.2.1)
            } else if (typeArgNodes.Count == 0) {
              throw Error($"'{baseName}' is generic: write its type arguments, {baseName}<...>", baseType);
            } else {
              traitArgs = TypeArgsOf(typeArgNodes, genericBase.Params);
            }
          }
          baseName = ClassInstanceName(genericBase, traitArgs, baseType);
        } else if (baseType.Children.Count > 0) {
          throw baseType.Children.Any(child => child.Kind == "With")
            ? Error($"'{baseName}' has no placeholders: 'with' does not apply", baseType)
            : NotSupported("Generic parent types", baseType);
        }
        if (baseName is "Exception" or "Root.Exception") {
          if (cls.Parent != null || sawTrait || cls.IsException) {
            throw Error("Exception is the parent class: it goes first and alone", baseType);
          }
          cls.IsException = true;
          continue;
        }
        if (classes.TryGetValue(baseName, out var parent)) {
          if (sawTrait) {
            throw Error($"the parent class '{baseName}' goes before all the traits", baseType);
          }
          if (cls.Parent != null) {
            throw Error("a class has one parent class", baseType);
          }
          cls.Parent = parent;
        } else if (traits.TryGetValue(baseName, out var trait)) {
          sawTrait = true;
          if (cls.Traits.Contains(trait)) {
            throw Error($"the trait '{DisplayName(baseName)}' is listed twice", baseType);
          }
          cls.Traits.Add(trait);
          if (viaAlias) {
            cls.AliasedTraits.Add(trait.Name);
          }
        } else {
          throw Error($"unknown parent class or trait '{baseName}'", baseType);
        }
      }
    }
    RegisterTraits();
    foreach (var cls in classes.Values.Where(cls => !cls.IsImported)) {
      if (cls.Parent?.IsImported == true) {
        throw NotSupported($"a class of the program that inherits {DisplayName(cls.Parent.Name)}, a class of a compiled library", cls.Node);
      }
    }
    foreach (var cls in classes.Values) {
      for (var c = cls.Parent; c != null; c = c.Parent) {
        if (c == cls) {
          throw Error($"class '{cls.Name}' inherits from itself", cls.Node);
        }
      }
    }
    CheckComparableTargets();
    var visited = new HashSet<ClassInfo>();
    void Order(ClassInfo cls) {
      if (visited.Add(cls)) {
        if (cls.Parent != null) {
          Order(cls.Parent);
        }
        classOrder.Add(cls);
      }
    }
    foreach (var cls in classes.Values) {
      Order(cls);
    }
    RegisterExceptionClasses();

    foreach (var cls in classOrder) {
      RegisterFields(cls);
    }
    foreach (var cls in classOrder) {
      RegisterMethods(cls);
    }
    foreach (var cls in classOrder) {
      WarnEqualityTwice(cls);
      BuildImpls(cls);
      BuildConstructor(cls);
      AddParentChecks(cls);
    }
    foreach (var cls in classOrder) {
      EmitStruct(cls);
    }
    PlanStatics();
  }

  // a plain primary parameter is a field when something uses it after the construction: a method, an accessor, a secondary
  // constructor, the atEnd of the class, a lambda (also one in a field initializer), or a redeclaration in the body. Field initializers
  // only read it while the object is built (spec 11.1.1)
  static bool PrimaryParamUsedAsField(ClassInfo cls, string name) {
    static bool Uses(Node node, string name) {
      if (node.Kind == "Name" && node.Text == name || node is { Kind: "Member", Children: [{ Kind: "Name", Text: "this" }] } && node.Text == name) {
        return true;
      }
      return node.Children.Any(child => Uses(child, name));
    }
    static bool LambdaUses(Node node, string name) =>
      node.Kind == "Lambda" ? Uses(node, name) : node.Children.Any(child => LambdaUses(child, name));
    var body = cls.Node.Children.First(child => child.Kind == "Block");
    foreach (var child in cls.Node.Children) {
      if (child != body && child.Kind != "PrimaryCtor" && Uses(child, name)) {
        return true;   // atEnd of the class
      }
    }
    foreach (var member in body.Children) {
      if (member.Kind != "Decl") {
        if (Uses(member, name)) {
          return true;
        }
        continue;
      }
      if (member.Text == name) {
        return true;
      }
      foreach (var part in member.Children) {
        if (part.Kind == "Init" ? LambdaUses(part, name) : Uses(part, name)) {
          return true;
        }
      }
    }
    return false;
  }

  void RegisterFields(ClassInfo cls) {
    var node = cls.Node;
    var primary = node.Children.FirstOrDefault(child => child.Kind == "PrimaryCtor");
    if (primary != null) {
      foreach (var p in primary.Children) {
        if (ParamFeatures.TryGetValue(p.Kind, out var feature)) {
          throw NotSupported(feature, p);
        }
        var def = p.Children.FirstOrDefault(child => child.Kind == "Default");
        string type = ResolveType(p.Children[0]);
        if (p.Kind == "VariadicParam") {
          // class Bag(i32 items...): a read-only arr<T> for the construction (spec 13.4); kept as a field, the field gets a copy of its own, as
          // a plain array parameter does (spec 11.1.1)
          if (p != primary.Children[^1]) {
            throw Error("a variadic parameter (T name...) must be the last one", p);
          }
          CheckVariadicParam(p, type);
          string items = "arr<" + type + ">";
          if (cls.PrimaryParams.Any(existing => existing.Name == p.Text)) {
            throw Error($"duplicate parameter '{p.Text}'", p);
          }
          cls.PrimaryParams.Add(new ParamSig(p.Text!, items, null) { IsVariadic = true });
          if (PrimaryParamUsedAsField(cls, p.Text!)) {
            CheckFieldName(cls, p.Text!, p);
            cls.Fields.Add(new FieldInfo(p.Text!, items, cls, p) { FromParam = true });
          }
          continue;
        }
        if (cls.PrimaryParams.Any(existing => existing.Name == p.Text)) {
          throw Error($"duplicate parameter '{p.Text}'", p);
        }
        if (p.Children.Any(child => child.Kind == "AsParent")) {
          RegisterParentParam(cls, p, type, def);
          continue;
        }
        if (p.Kind == "WritableRefParam") {
          // class Counter(&i32 total): written during the construction (field initializers and constructor bodies); the lend lasts only
          // for the call, so it cannot be kept as a field (spec 11.1.1, 13.1)
          if (PrimaryParamUsedAsField(cls, p.Text!)) {
            throw Error($"'{p.Text}' is lent with & only for the construction: it cannot be kept as a field (a method, an accessor or a lambda uses it); copy what you need into a field (spec 11.1.1)", p);
          }
          if (def != null) {
            throw Error($"the writable reference '{p.Text}' cannot have a default value: it needs a variable", p);
          }
          cls.PrimaryParams.Add(new ParamSig(p.Text!, type, null) { Ref = 2 });
          continue;
        }
        bool weakParam = p.Children.Any(child => child.Kind == "Weak");
        if (weakParam && !IsClass(type)) {
          throw Error("only objects have weak references", p);
        }
        if (p.Children.Any(child => child.Kind == "Counted")) {
          // class Kennel(@Dog dog): the constructor takes a usage and the field becomes a user (spec 12.7)
          string counted = CountedTypeOf(type, p, true);   // class Hits(&@i32 count): a counted value too
          cls.PrimaryParams.Add(new ParamSig(p.Text!, counted, def?.Children[0]));
          CheckFieldName(cls, p.Text!, p);
          bool writableParam = p.Children.Any(child => child.Kind == "ReadWrite");
          cls.PrimaryParams[^1] = new ParamSig(p.Text!, counted, def?.Children[0]) { IsWritable = writableParam };
          cls.Fields.Add(new FieldInfo(p.Text!, type, cls, p) { FromParam = true, IsCounted = true, IsWritable = writableParam });
          continue;
        }
        if (IsFunType(type) && p.Kind != "GiftParam" && PrimaryParamUsedAsField(cls, p.Text!)) {
          // class Button(fun() handler) kept as a field: written ->fun() handler (decided by the user 2026-11-28, spec 11.1.1, 13.3)
          throw Error($"'{p.Text}' is kept as a field: write ->{DisplayName(type)} {p.Text} (the field takes a usage of its own; spec 11.1.1)", p);
        }
        if (IsFunType(type) && p.Kind != "GiftParam" && !weakParam) {
          // class Counter(fun i32() start) { i32 n = start() }: used only during the construction, a lend as for any function, and no field (spec 11.1.1)
          cls.PrimaryParams.Add(new ParamSig(p.Text!, type, def?.Children[0]));
          continue;
        }
        bool implicitGift = false;
        if (IsClass(type) && p.Kind != "GiftParam" && !weakParam) {
          if (!PrimaryParamUsedAsField(cls, p.Text!)) {
            // read only during the construction: a read-only lend, as for any function, and no field (spec 11.1.1)
            cls.PrimaryParams.Add(new ParamSig(p.Text!, type, def?.Children[0]));
            continue;
          }
          // used as a field: the object is given, as with ->T (level 1 warning, spec 11.1.1)
          Warn($"the {DisplayName(type)} {p.Text} is given implicitly to the constructor of {DisplayName(cls.Name)}: write ->{DisplayName(type)} {p.Text} to give it explicitly (spec 11.1.1)", p, 1);
          implicitGift = true;
        }
        bool writableWeak = weakParam && p.Children.Any(child => child.Kind == "ReadWrite");
        cls.PrimaryParams.Add(new ParamSig(p.Text!, weakParam ? "_" + type : type, def?.Children[0]) {
          IsGift = (p.Kind == "GiftParam" || implicitGift) && (IsClass(type) || type == "string" || IsArr(type)) || p.Kind == "GiftParam" && IsFunType(type), IsWeak = weakParam, IsWritable = writableWeak,
          IsImplicitGift = implicitGift, GivenTo = implicitGift ? $"the constructor of {DisplayName(cls.Name)}" : null,
          IsHandleGift = p.Kind == "GiftParam" && IsHandle(type)   // class Holder(->Db db): the field takes the handle (spec 22)
        });
        if (cls.IsException && cls.Parent != null && cls.Parent.PrimaryParams.Any(parentParam => parentParam.Name == p.Text)) {
          continue;   // an exception child repeats a header parameter of its parent: the parent's field takes it (spec 15.2)
        }
        CheckFieldName(cls, p.Text!, p);
        cls.Fields.Add(new FieldInfo(p.Text!, type, cls, p) { FromParam = true, IsWeak = weakParam, IsWritable = writableWeak });
      }
    }

    var body = node.Children.First(child => child.Kind == "Block");
    foreach (var member in body.Children) {
      switch (member.Kind) {
        case "Decl": {
          var (visibility, _, isStatic, isConst, isOverride) = ReadMods(member);
          if (isOverride) {
            if (!member.Children.Any(child => child.Kind == "Property")) {
              throw Error("'replace' applies to functions and to properties with accessor blocks", member);
            }
            break;   // override i32 level { R: ... }: its accessors override the parent's; the storage stays the parent's (spec 11.1.4)
          }
          if (ModsOf(member).Any(mod => mod is "asparent" or "unrestricted")) {
            throw Error("'asparent' and 'unrestricted' apply to functions", member);
          }
          if (member.Children.Any(child => child.Kind == "Size")) {
            throw NotSupported("Sized declarations (arr<T>[n] name)", member);
          }
          bool countedField = IsCountedDecl(member);   // @Dog friend (spec 12.7); with accessor blocks, a counted property (spec 11.1.4)
          var init = member.Children.FirstOrDefault(child => child.Kind is "Init" or "WeakInit");
          bool weakField = member.Children.Any(child => child.Kind == "Weak");
          if (init?.Kind == "WeakInit" && !weakField) {
            throw Error($"a weak field is declared with % before its type: %Type {member.Text}", init);
          }
          var typeNode = member.Children.First(child => TypeNodeKinds.Contains(child.Kind));
          if (typeNode is { Kind: "Type", Text: "var" }) {
            throw Error("'var' cannot be used for a field: write its type", member);
          }
          string type = ResolveType(typeNode);
          var existing = cls.Fields.FirstOrDefault(field => field.Name == member.Text && field.FromParam);
          if (existing != null && !isStatic) {
            // redeclaring a primary parameter sets its visibility (spec 11.1.1)
            if (existing.Type != type || existing.IsCounted != countedField) {
              throw Error($"'{member.Text}' is declared with the type {(existing.IsCounted ? "@" : "")}{existing.Type} in the header", member);
            }
            existing.Visibility = visibility;
            existing.IsReadOnly = ModsOf(member).Contains("readonly");
            if (init != null && !(init.Kind == "WeakInit" && init.Text == "default")) {   // the null start of _T name is not written
              Warn($"the header parameter '{member.Text}' has an initializer in the body; the body value wins", member, 3);
              existing.Init = init.Children[0];
            }
            break;
          }
          CheckFieldName(cls, member.Text!, member);
          CheckNoPointerField(type, member);   // spec 12.1
          CheckTrackedCollection(type, member);   // vec<T> of a tracked struct (spec 12.1)
          var field = new FieldInfo(member.Text!, type, cls, member) {
            Visibility = visibility,
            IsStatic = isStatic,
            IsConst = isConst,
            IsReadOnly = ModsOf(member).Contains("readonly"),
            IsWeak = weakField,
            IsCounted = countedField,
            IsWritable = member.Children.Any(child => child.Kind == "ReadWrite"),
            ImportedSymbol = isStatic ? member.Children.FirstOrDefault(child => child.Kind == "Imported")?.Text : null,   // from a .dfi (spec 15.8)
            Library = isStatic && LibraryBuild != null && SourceMap.LibraryOf(member.Line) == LibraryBuild ? LibraryBuild : null,
            // the null start of a weak property is not written: it is no start value for W: (spec 11.1.4)
            Init = init is { Kind: "WeakInit", Text: "default" } && member.Children.Any(child => child.Kind == "Property") ? null : init?.Children[0]
          };
          if (countedField && !IsClass(type) && !IsCountedValueType(type)) {
            throw NotSupported(IsCountedValueType(type) ? $"Counted values (@{type}) as fields, results and items (only variables and parameters for now, spec 12.7)" : $"Counted values of type {type} (spec 12.7)", member);
          }
          if (member.Children.FirstOrDefault(child => child.Kind == "Property") is Node property) {
            field.HasAccessors = true;
            field.CanRead = property.Text!.Contains('r');
            field.CanWrite = property.Text!.Contains('w');
          }
          if (weakField && !IsClass(type)) {
            throw Error("only objects have weak references", member);
          }
          if (isConst && !isStatic) {
            throw Error("'const' on a field needs 'static'", member);
          }
          cls.Fields.Add(field);
          break;
        }
        case "Fun":
        case "FunVar":
          break;                                // registered after all fields
        case "Constructor":
          cls.CtorNodes.Add(member);            // built with the constructor (BuildConstructor)
          break;
        case "Class":
        case "Trait":
        case "Enum":
          // types are declared only at namespace level (user 2026-11-28 and 2026-11-29, spec 11.1)
          throw Error($"{(member.Kind == "Enum" ? "an" : "a")} {member.Kind.ToLowerInvariant()} is declared at namespace level, not inside a class: types are never nested (spec 11.1)", member);
        case "AtEnd":
          throw Error("an atEnd in a class body: the destructor of a class is the atEnd written after its closing brace, } atEnd { } (spec 11.4)", member);
        default:
          throw Error($"'{member.Kind}' is not allowed in a class body", member);
      }
    }
  }

  void CheckFieldName(ClassInfo cls, string name, Node at) {
    if (name == "this" || name == "parent") {
      throw Error($"'{name}' cannot be a field name", at);
    }
    if (cls.IsException && ExceptionMembers.Contains(name)) {
      throw Error($"'{name}' is reserved in an exception class", at);
    }
    for (var c = cls; c != null; c = c.Parent) {
      if (c.Fields.Any(field => field.Name == name)) {
        throw Error($"the field '{name}' is already declared{(c == cls ? "" : " in " + c.Name)}", at);
      }
    }
    if (FieldCandidates(cls, name).Any()) {
      throw Error($"'{name}' is already a property of a trait of {cls.Name}", at);
    }
  }

  static List<string> ParamTypes(FunSig f) => f.Params.Select(param => param.Type).ToList();

  // an override keeps the read/write markers of the function it answers: a caller that gives a read-only usage (@T, %T) must not reach a
  // function that writes through it (&@T, &%T), and the reverse; the same for a counted result (spec 12.7)
  void CheckOverrideMarkers(FunSig original, FunSig f, Node at) {
    for (int index = 0; index < original.Params.Count && index < f.Params.Count; index++) {
      var (was, now) = (original.Params[index], f.Params[index]);
      if (was.IsWritable != now.IsWritable) {
        string marker = IsWeakType(was.Type) ? "%" : "@";
        string wanted = (was.IsWritable ? "&" : "") + marker;
        throw Error($"a replacement keeps the markers of the function it answers: '{now.Name}' is {wanted}{was.Type.TrimStart('@', '_')} there (spec 12.7)", at);
      }
    }
    if (original.RetWritable != f.RetWritable) {
      throw Error($"a replacement keeps the markers of the function it answers: it returns {(original.RetWritable ? "&" : "")}{original.Ret} (spec 12.7)", at);
    }
  }

  // a new or moved object that changes owner (->, a return, a field, a collection): when it is a child it becomes an adopted child (spec 12.5), its parent
  // keeps it in its list and every call of its class checks the parent
  Expr Adopted(Expr value, Node at) {
    if (!value.Fresh || !classes.TryGetValue(value.Type, out var child) || child.ParentField is not FieldInfo parentField) {
      return value;
    }
    adoptedClasses.Add(child.Name);
    Warn($"a {DisplayName(child.Name)} that changes owner is an adopted child of its {DisplayName(parentField.Type)}: every call of a {DisplayName(child.Name)} checks that the parent still exists", at, 2);
    string taken = NewTemp();
    string parent = $"{taken}->{parentField.CName}";
    return new Expr($"({{ {CType(value.Type)} {taken} = {value.Code}; if ({taken} != NULL && {parent} != NULL && {taken}->m_df_slot == 0) {{ "
      + $"df_kids_add({KidsRef(parentField.Type, parent)}, (void**)&{parent}, &{taken}->m_df_slot); }} {taken}; }})", value.Type, true);
  }

  // the child classes that change owner somewhere (adopted children): only their functions check the parent (DF_ADOPTED_<class>, Assemble)
  readonly HashSet<string> adoptedClasses = new();

  // every function of a child class starts with the check of an adopted child (spec 12.5): when the parent is gone the child runs its own atEnd
  // (once) and raises UsageOfDestroyedObjectException. The check is compiled only for the classes that are adopted somewhere
  void AddParentChecks(ClassInfo cls) {
    if (cls.ParentField is not FieldInfo parent) {
      return;
    }
    var body = cls.Node.Children.First(child => child.Kind == "Block");
    foreach (var member in body.Children.Where(member => member.Kind == "Fun" && member.Text != "==" && !IsGenericEquals(member))) {
      if (ReadMods(member).IsStatic || member.Children.FirstOrDefault(child => child.Kind == "Block") is not Node block) {
        continue;
      }
      // a body of one expression returns its value: with the check in front it needs the return written
      var sig = funs.TryGetValue(cls.Name + "." + member.Text, out var overloads) ? overloads.FirstOrDefault(f => f.Node == member) : null;
      if (sig != null && sig.Ret != "void" && !IsMulti(sig.Ret) && block.Children.Count == 1 && block.Children[0].Kind == "ExprStmt") {
        block.Children[0] = Synthetic("Return", block.Children[0]).Add(block.Children[0].Children[0]);
      }
      string atEnd = cls.Dtor != null ? $"{cls.Dtor.CName}(self); " : "";
      string snippet = $"if this.{parent.Name} == null {{\n  throw UsageOfDestroyedObjectException(\"Usage Of Destroyed Object Exception\")\n}}\n";
      var check = new Parser(new Lexer(snippet, member.Line).Tokenize()).ParseProgram().Children[0];
      block.Children.InsertRange(0, new[] {
        Synthetic("RawC", member, $"if (DF_ADOPTED_{cls.Name}) {{"),
        Synthetic("RawC", member, $"if (self->{parent.CName} == NULL && self->m_df_slot != DF_UNS_MAX) {{ self->m_df_slot = DF_UNS_MAX; {atEnd}}}"),
        check,
        Synthetic("RawC", member, "}")
      });
    }
  }

  // Parent name as parent (read-only) or &Parent name as parent (writable): the object that guarantees the existence of this one (spec 12.5). The field is a reference: the child does not own its
  // parent. The parent class gets the list of its adopted children (a hidden field) and the child its slot in that list
  void RegisterParentParam(ClassInfo cls, Node p, string type, Node? def) {
    if (cls.ParentField != null) {
      throw Error($"a class has one parent: '{cls.ParentField.Name}' is already 'as parent'", p);
    }
    if (p.Kind is not ("Param" or "WritableRefParam") || p.Children.Any(child => child.Kind is "Counted" or "Weak")) {
      throw Error($"'as parent' goes on a borrowed parameter: {p.Children[0].Text} {p.Text} as parent, or &{p.Children[0].Text} {p.Text} as parent", p);
    }
    if (def != null) {
      throw Error("the parent cannot have a default value", p);
    }
    // the parent is a class, or a trait (F8): then every class of the trait keeps the list of its adopted children (a field of the trait)
    if (!classes.TryGetValue(type, out var parentClass) && !traits.TryGetValue(type, out parentClass)) {
      throw Error($"the parent must be an object, not {type}", p);
    }
    CheckFieldName(cls, p.Text!, p);
    cls.PrimaryParams.Add(new ParamSig(p.Text!, type, null) { Ref = p.Kind == "Param" ? 1 : 2, IsParent = true });
    var field = new FieldInfo(p.Text!, type, cls, p) { FromParam = true, IsParentRef = true, ReadOnlyRef = p.Kind == "Param" };
    cls.Fields.Add(field);
    cls.ParentField = field;
    cls.Fields.Add(new FieldInfo("df_slot", NativeUns, cls, p) { Hidden = true });
    if (!parentClass.HasChildren) {
      parentClass.HasChildren = true;
      parentClass.Fields.Add(new FieldInfo("df_children", "u64", parentClass, p) { Hidden = true });
    }
  }

  void RegisterMethods(ClassInfo cls) {
    if (cls.Parent != null) {
      cls.Vtable.AddRange(cls.Parent.Vtable);
    }
    var body = cls.Node.Children.First(child => child.Kind == "Block");
    ExpandGenericMethods(cls, body);   // generic methods: their copies are registered as methods (CodeGen.GenericMethods.cs)
    foreach (var member in body.Children) {
      if (member.Kind == "FunVar") {
        throw NotSupported("Lambdas", member);
      }
      if (member.Kind != "Fun") {
        continue;
      }
      var (visibility, explicitVisibility, isStatic, isConst, isOverride) = ReadMods(member);
      if (isConst) {
        throw Error("'const' applies to static fields", member);
      }
      if (ModsOf(member).Contains("readonly")) {
        throw Error("'readonly' applies to fields", member);
      }
      if (ModsOf(member).Contains("extern")) {
        throw Error("an extern function is declared at the top level, not in a class or an enum", member);
      }
      if (IsGenericEquals(member)) {
        RegisterEquals(cls, member);
        continue;
      }
      if (member.Children.Any(child => child.Kind == "ImportedCtor")) {
        continue;   // a constructor of a class of a compiled library (BuildConstructor)
      }
      if (member.Children.Any(child => child.Kind == "NoBody") && !cls.IsImported) {
        throw Error("a function without a body is virtual and can be used only in traits", member);
      }
      if (member.Children.FirstOrDefault(child => child.Kind is "ExecuteBefore" or "ExecuteAfter") is Node hook) {
        throw Error($"'{(hook.Kind == "ExecuteBefore" ? "executeBefore" : "executeAfter")}' goes on a function of a trait", hook);
      }
      // replace fun m() answering a trait method with executeBefore / executeAfter: the class implements __impl_m, the trait keeps m (spec 11.2)
      // (a chain of blocks over several traits: the deepest link, __impl___impl_m ...)
      while (isOverride && AllTraits(cls).Any(trait => trait.Hooked.Contains(member.Text!))) {
        member.Text = ImplPrefix + member.Text;
      }
      if (cls.Fields.Any(field => field.Name == member.Text)) {
        throw Error($"'{member.Text}' is already a field of {cls.Name}", member);
      }
      if (isOverride && explicitVisibility) {
        throw Error("a replacing function takes the visibility of the original: write none on it", member);
      }
      if (member.Children.FirstOrDefault(child => child.Kind == "ImplOf") is Node implOf) {
        QualifiedImplementation(cls, member, implOf, isOverride, isStatic);
        continue;
      }
      var f = RegisterFun(member, null, cls)!;
      f.Class = cls;
      // the get_ / set_ of a property of a compiled library: an accessor as in the library, so it returns no exception there either (spec 15.8)
      f.IsAccessor = member.Children.Any(child => child.Kind == "AccessorFun")
        || IsImportedAccessor(cls, member);
      f.IsStatic = isStatic;
      f.IsOverride = isOverride;
      f.Visibility = visibility;
      var mods = ModsOf(member);
      f.IsAsParent = mods.Contains("asparent");
      f.IsUnrestricted = mods.Contains("unrestricted");
      if (mods.Count(mod => mod is "public" or "internal" or "atrium" or "private" or "asparent" or "unrestricted") > 1) {
        throw Error("a function has one visibility: public, internal, private, asparent or unrestricted", member);
      }
      if (f.IsAsParent && isStatic) {
        throw Error("an asparent function is called through the parent reference: it cannot be static", member);
      }
      if (member.Text == "==") {
        CheckOperatorEquals(f, member);
      }
      if (cls.IsImported) {
        continue;   // called by its symbol: the library calls the replacement of a subclass (spec 15.8)
      }

      // the same signature higher up: an override of an instance function, an error for a static one
      FunSig? above = null;
      for (var c = cls.Parent; c != null && above == null; c = c.Parent) {
        if (funs.TryGetValue(c.Name + "." + member.Text, out var candidates)) {
          above = candidates.FirstOrDefault(g => ParamTypes(g).SequenceEqual(ParamTypes(f)));
        }
      }
      if (isStatic) {
        if (isOverride) {
          throw Error("a static function cannot be overridden", member);
        }
        if (above != null) {
          throw Error($"the static function '{member.Text}' is already declared in {above.Class!.Name}", member);
        }
        continue;
      }
      if (above == null) {
        // a function that answers a method of one of the traits (it is written with override too)
        FunSig? ofTrait = null;
        foreach (var trait in AllTraits(cls)) {
          if (funs.TryGetValue(trait.Name + "." + member.Text, out var methods)) {
            ofTrait ??= methods.FirstOrDefault(g => ParamTypes(g).SequenceEqual(ParamTypes(f)));
          }
        }
        if (ofTrait != null) {
          if (!isOverride) {
            throw Error($"'{member.Text}' already exists in the trait {ofTrait.Class!.Name}: write 'replace'", member);
          }
          if (ofTrait.Ret != f.Ret) {
            throw Error($"it returns {ofTrait.Ret}, like the trait function it answers", member);
          }
          CheckOverrideMarkers(ofTrait, f, member);
          f.Visibility = ofTrait.Visibility;   // the visibility of the trait function (private: the trait and the class itself)
          f.IsAsParent = ofTrait.IsAsParent;
          f.IsUnrestricted = ofTrait.IsUnrestricted;
        } else if (member.Text == "get_hash" && f.Params.Count == 0) {
          // get_hash() is offered by Root.Class (spec 6.2.1, 11.1.3): the first override in a class chain
          if (!isOverride) {
            throw Error("get_hash is defined by Root.Class: write 'replace'", member);
          }
          if (f.Ret != NativeUns) {
            throw Error("get_hash returns uns", member);
          }
        } else if (member.Text == "toStr" && f.Params.Count == 0) {
          // toStr() is offered by Root.Class (spec 2, 11.1.3): the first replacement in a class chain prints the object everywhere
          if (!isOverride) {
            throw Error("toStr is defined by Root.Class: write 'replace'", member);
          }
          if (f.Ret != "string") {
            throw Error("toStr returns string", member);
          }
          f.Visibility = Vis.Public;
        } else if (isOverride) {
          throw Error($"'{member.Text}' replaces nothing: no function with this signature in a parent class or trait", member);
        }
        f.Slot = cls.Vtable.Count;
        cls.Vtable.Add(f);
        continue;
      }
      if (above.IsStatic) {
        throw Error($"'{member.Text}' hides the static function of {above.Class!.Name}", member);
      }
      if (!isOverride) {
        throw Error($"'{member.Text}' already exists in {above.Class!.Name}: write 'replace'", member);
      }
      if (above.Ret != f.Ret) {
        throw Error($"a replacement returns {above.Ret}, like the function it replaces", member);
      }
      CheckOverrideMarkers(above, f, member);
      f.Slot = above.Slot;
      f.Root = above.Root;
      f.Root.GroupSize++;
      f.Visibility = above.Visibility;
      cls.Vtable[f.Slot] = f;
    }
  }

  // replace fun string SourceString.take(): the implementation of the method of one trait of the class, when two traits (two copies of
  // a generic trait) have it with the same parameters (spec 11.2, 11.3.2). Its name is Class.Trait.name: a call without the trait does
  // not see it; the trait's table of the class takes it (BuildImpls)
  void QualifiedImplementation(ClassInfo cls, Node member, Node implOf, bool isOverride, bool isStatic) {
    string bare = member.Text!;
    var trait = QualifiedTrait(cls, implOf.Text!, implOf);
    if (trait == null || !AllTraits(cls).Contains(trait)) {
      throw Error($"'{implOf.Text}' is not a trait of {DisplayName(cls.Name)}: replace fun ... {implOf.Text}.{bare}(...) names one of its traits", implOf);
    }
    if (!isOverride || isStatic) {
      throw Error($"{implOf.Text}.{bare} answers a function of a trait: write it as replace fun ... {implOf.Text}.{bare}(...)", member);
    }
    member.Text = trait.Name + "." + bare;
    var f = RegisterFun(member, null, cls)!;
    f.Class = cls;
    f.IsOverride = true;
    FunSig? ofTrait = null;
    for (var t = trait; t != null && ofTrait == null; t = t.Super) {
      if (funs.TryGetValue(t.Name + "." + bare, out var methods)) {
        ofTrait = methods.FirstOrDefault(g => !g.IsStatic && ParamTypes(g).SequenceEqual(ParamTypes(f)));
      }
    }
    if (ofTrait == null) {
      throw Error($"'{bare}' replaces nothing: {DisplayName(trait.Name)} has no function with this signature", member);
    }
    if (ofTrait.Ret != f.Ret) {
      throw Error($"it returns {DisplayName(ofTrait.Ret)}, like the function of {DisplayName(trait.Name)} it answers", member);
    }
    CheckOverrideMarkers(ofTrait, f, member);
    f.Visibility = ofTrait.Visibility;
    f.IsAsParent = ofTrait.IsAsParent;
    f.IsUnrestricted = ofTrait.IsUnrestricted;
    f.Slot = cls.Vtable.Count;
    cls.Vtable.Add(f);
  }

  // The primary constructor: an init function (fills the fields of one class on an existing object) and the
  // constructor that allocates the object and calls it. Construction order: parent, then the class body.
  void BuildConstructor(ClassInfo cls) {
    if (cls.IsImported) {
      BuildImportedConstructors(cls);
      return;
    }
    var at = cls.Node;
    var block = Synthetic("Block", at);
    var ctorFields = cls.Fields.Where(field => !field.IsStatic).ToList();
    if (cls.IsException && cls.Node.Line < LibraryLine) {
      // the extra values of an exception have a fixed size (spec 15.2): a text is a string1k, never a string
      foreach (var field in ctorFields.Where(field => field.Type is "string" or "string?")) {
        throw Error($"the field '{field.Name}' of the exception {DisplayName(cls.Name)} is {field.Type}: the fields of an exception have a fixed size, write {(field.Type == "string" ? "string1k" : "string1k?")} (spec 15.2)", field.At);
      }
    }
    if (ReleaseBuild && cls.IsException) {
      // Release: the object fields of an exception stay null (spec 15.2); an object given to the constructor ends with it, a start value
      // is not made
      ctorFields = ctorFields.Where(field => !IsClass(field.Type) || IsArr(field.Type)).ToList();
    }
    foreach (var field in ctorFields.Where(field => field.FromParam)) {
      Node source = Synthetic("Name", at, field.Name);
      var header = cls.PrimaryParams.First(param => param.Name == field.Name);
      if (header.IsGift || header.IsHandleGift) {
        source = Synthetic("Gift", at).Add(source);   // the object (or the handle, spec 22) moves from the parameter into the field
      }
      block.Add(Assignment(field.Name, source, at, false, field.IsWeak));
    }
    foreach (var field in ctorFields.Where(field => field.IsCounted && field.Init == null && !field.FromParam && !field.Hidden
        && IsCountedValueType(field.Type) && !IsNullable(field.Type))) {
      // &@i32 hits: a counted value field starts with a cell of its own holding the zero value (spec 12.7)
      string plain = BaseOf(field.Type);
      block.Add(Assignment(field.Name, Synthetic("CValue", at, ZeroValue(plain)).Add(Synthetic("Type", at, plain)), at, false, false));
    }
    foreach (var field in ctorFields.Where(field => field.Init != null)) {
      if (field.HasAccessors && !field.CanWrite) {
        // a start value goes through W: (spec 11.1.4); without one, straight into the storage
        block.Add(Synthetic("Assign", field.Init!, "=").Add(Synthetic("RawField", field.Init!, field.Name)).Add(field.Init!));
        continue;
      }
      block.Add(Assignment(field.Name, field.Init!, field.Init!, false, field.IsWeak));   // the line of the initializer (errors, stack trace)
    }
    // the init functions of the class (Foo.__ctor, what a chain : Foo(...) calls) and its constructors (Foo)
    var inits = new List<FunSig>();
    var ctors = new List<FunSig>();
    funs[cls.Name + InitsSuffix] = inits;
    funs[cls.Name] = ctors;
    if (cls.Parent != null && !cls.Parent.IsException && funs[cls.Parent.Name].All(ctor => ctor.Visibility == Vis.Private)) {
      throw Error($"{DisplayName(cls.Parent.Name)} has only private constructors: it cannot be inherited", cls.Node);
    }
    var implicitParent = ImplicitParentInit(cls);
    // an exception class always has its primary constructor (message first, spec 15.2): the ones of its body reach it
    bool hasPrimary = cls.Node.Children.Any(child => child.Kind == "PrimaryCtor") || cls.IsException;
    var headerArgs = HeaderParentArgs(cls, hasPrimary);   // class Dog(string called) : Animal(called, 4) (spec 11.1.1)
    if (hasPrimary || cls.CtorNodes.Count == 0) {
      if (headerArgs == null && implicitParent == null) {
        headerArgs = DefaultedParentChain(cls, at);   // : Parent() through the one whose parameters all have defaults (spec 11.1)
      }
      if (headerArgs != null) {
        implicitParent = null;   // the header names the constructor of the parent
      } else if (cls.Parent != null && implicitParent == null && PrivateParentInit(cls)) {
        throw Error($"the constructor of {DisplayName(cls.Parent.Name)} without parameters is private: a subclass cannot call it", cls.Node);
      }
      if (headerArgs == null && cls.Parent != null && implicitParent == null && cls.IsException) {
        ExceptionParentArgs(cls, true);   // names the parameter of the parent the class does not repeat (spec 15.2)
      }
      if (headerArgs == null && cls.Parent != null && implicitParent == null) {
        throw Error($"{DisplayName(cls.Parent.Name)} has no constructor without parameters: pass its arguments in the header, "
          + $"class {DisplayName(cls.Name)}(...) : {DisplayName(cls.Parent.Name)}(...), or name it in a constructor of the body (spec 11.1.1)", cls.Node);
      }
      // the parent first (with the arguments of the header), then the traits (their constructors without parameters), then the fields
      var primaryBlock = Synthetic("Block", at);
      if (headerArgs != null) {
        primaryBlock.Add(Synthetic("ExprStmt", headerArgs).Add(Synthetic("CtorChain", headerArgs, headerArgs.Text).Add(headerArgs.Children[0])));
      }
      foreach (var statement in TraitInitStatements(cls, at, null).Concat(block.Children)) {
        primaryBlock.Add(statement);
      }
      var initNode = Synthetic("Fun", at, "__init").Add(Synthetic("Params", at)).Add(primaryBlock);

      var ctorParams = cls.IsException ? ExceptionConstructorParams(cls) : cls.PrimaryParams.ToList();
      var initSig = new FunSig(cls.Name + ".__init", "void", ctorParams, initNode, null) {
        Class = cls,
        IsInit = true,
        Visibility = Vis.Public,
        ParentInit = implicitParent
      };
      inits.Add(initSig);
      var ctorSig = new FunSig(cls.Name, cls.Name, ctorParams.ToList(), initNode, null) {
        Class = cls,
        IsCtor = true,
        // class JsonNode internal(...): an internal primary constructor (spec 11.1); public when no keyword is written
        Visibility = cls.Node.Children.FirstOrDefault(child => child.Kind == "PrimaryVisibility")?.Text switch {
          "internal" => Vis.Internal, "atrium" => Vis.Atrium, _ => Vis.Public
        },
        CtorInit = initSig
      };
      ctors.Add(ctorSig);
    }
    if (cls.CtorNodes.Count > 0) {
      BuildBodyConstructors(cls, block, hasPrimary, implicitParent, inits, ctors);
    }
    // what a child runs when its constructor names no constructor of this class: the one without parameters
    cls.Init = inits.FirstOrDefault(init => init.Params.Count == 0) ?? (cls.IsException ? inits[0] : null);
    cls.Ctor = ctors[0];

    // the atEnd after the class is its destructor: a function of the object, run when it ends
    // the destructor fragments run first, the last registered first, then the atEnd of the class (spec 11.4)
    var trailing = cls.Node.Children.FirstOrDefault(child => child.Kind == "AtEnd" && child.Text == "trailing");
    // the view and the iterator of an arr close their array in the side table of open iterators when they end (spec 6.4)
    bool closesArr = classInstanceArgs.TryGetValue(cls.Name, out var instanceOf) && instanceOf.Template.Name is "arrView" or "arrIterator";
    if (trailing != null || cls.Fragments.Count > 0 || closesArr) {
      var dtorBlock = Synthetic("Block", at);
      if (closesArr) {
        NeedChunk("arriter");
        dtorBlock.Add(Synthetic("RawC", at, $"df_ait_close(self->{FindField(cls, "items")!.CName}.p);"));
      }
      if (cls.Fragments.Count > 0) {
        dtorBlock.Add(FragmentRunner(cls, at));
      }
      foreach (var statement in trailing?.Children[0].Children ?? new List<Node>()) {
        dtorBlock.Add(statement);
      }
      var dtorNode = Synthetic("Fun", at, "__dtor").Add(Synthetic("Params", at)).Add(dtorBlock);
      var dtor = new FunSig(cls.Name + ".__dtor", "void", new List<ParamSig>(), dtorNode, null) {
        Class = cls,
        IsDtor = true,
        Visibility = Vis.Private
      };
      funs[dtor.Name] = new List<FunSig> { dtor };
      cls.Dtor = dtor;
    }

    // statics: one initializer function per static with a value
    foreach (var field in cls.Fields.Where(field => field.IsStatic && field.Init != null)) {
      var staticBlock = Synthetic("Block", at).Add(Assignment(field.Name, field.Init!, at, true));
      var staticNode = Synthetic("Fun", at, "__static").Add(Synthetic("Params", at)).Add(staticBlock);
      var staticSig = new FunSig($"{cls.Name}.__static_{field.Name}", "void", new List<ParamSig>(), staticNode, null) {
        Class = cls,
        IsStatic = true,
        IsStaticInit = true,
        Visibility = Vis.Public
      };
      funs[staticSig.Name] = new List<FunSig> { staticSig };
      field.StaticInit = staticSig;
    }
  }

  // The constructors written in the class body (spec 11.1.1): overloads of the class name (13.2). Each one has its own init
  // function. Without a chain: the parent's constructor without parameters, the fields as in the primary constructor (traits,
  // initializers), then its body. With : Foo(...): that constructor of the class does all of it, then the body. With : Parent(...):
  // that constructor of the parent, the fields, then the body. There is no default constructor.
  void BuildBodyConstructors(ClassInfo cls, Node fieldBlock, bool hasPrimary, FunSig? implicitParent, List<FunSig> inits, List<FunSig> ctors) {
    int index = 0;
    foreach (var member in cls.CtorNodes) {
      Node? selfCall = null;
      Node? parentCall = null;
      var traitCalls = new Dictionary<string, Node>();
      var chain = member.Children.FirstOrDefault(child => child.Kind == "Chain");
      foreach (var call in chain?.Children ?? new List<Node>()) {
        string target = call.Text!;
        // a generic parent or trait is named without its arguments, which the header gives: : Box(7, 9) for Box<i32>
        if (cls.Parent != null && target != cls.Parent.Name && target == TemplateName(cls.Parent)) {
          target = call.Text = cls.Parent.Name;
        } else if (IntroducedTraits(cls).Where(trait => trait.Name != target && TemplateName(trait) == target).ToList() is { Count: 1 } generic) {
          target = call.Text = generic[0].Name;
        }
        if (target == cls.Name) {
          selfCall = selfCall == null ? call : throw Error($"a constructor calls one other constructor of {cls.Name}", call);
        } else if (cls.Parent != null && target == cls.Parent.Name) {
          parentCall = parentCall == null ? call : throw Error($"a constructor calls one constructor of {cls.Parent.Name}", call);
        } else if (IntroducedTraits(cls).Any(trait => trait.Name == target)) {
          if (!traitCalls.TryAdd(target, call)) {
            throw Error($"a constructor calls one constructor of the trait {target}", call);
          }
        } else if (AllTraits(cls).Any(trait => trait.Name == target)) {
          throw Error($"the trait {target} comes from {cls.Parent!.Name}: its constructor runs in the constructor of {cls.Parent.Name}", call);
        } else {
          throw Error($"'{target}' is not {cls.Name}, its parent or one of its traits: a constructor chain calls only their constructors", call);
        }
      }
      if (selfCall != null && (parentCall ?? traitCalls.Values.FirstOrDefault()) is Node extra) {
        throw Error($"a constructor that calls another constructor of {cls.Name} cannot also call {extra.Text}: the other constructor does it", extra);
      }
      if (hasPrimary && selfCall == null && cls.IsException) {
        throw Error($"a constructor of the exception {cls.Name} must reach its primary constructor, which takes the message first: write : {cls.Name}(...) after its parameters (spec 15.2)", member);
      }
      if (hasPrimary && selfCall == null) {
        // no field may be left in an unpredictable state: every constructor reaches the primary one
        throw Error($"a constructor of {cls.Name} must reach the primary constructor: write : {cls.Name}(...) after its parameters", member);
      }
      if (selfCall == null && parentCall == null && implicitParent == null) {
        parentCall = DefaultedParentChain(cls, member);   // : Parent() through the one whose parameters all have defaults (spec 11.1)
      }
      if (cls.Parent != null && selfCall == null && parentCall == null && implicitParent == null && PrivateParentInit(cls)) {
        throw Error($"the constructor of {DisplayName(cls.Parent.Name)} without parameters is private: a constructor of {cls.Name} must call another one, with : {cls.Parent.Name}(...)", member);
      }
      if (cls.Parent != null && selfCall == null && parentCall == null && implicitParent == null) {
        throw Error($"a constructor of {cls.Name} must call a constructor of {cls.Parent.Name} (it has none without parameters): write : {cls.Parent.Name}(...) after its parameters", member);
      }
      var (visibility, _, isStatic, isConst, isOverride) = ReadMods(member);
      if (isStatic || isConst || isOverride || ModsOf(member).Any(mod => mod is "readonly" or "asparent" or "unrestricted" or "extern")) {
        throw Error("a constructor takes only a visibility (public, internal or private)", member);
      }
      var paramsNode = member.Children.First(child => child.Kind == "Params");
      var block = Synthetic("Block", member);
      if ((selfCall ?? parentCall) is Node called) {
        block.Add(Synthetic("ExprStmt", called).Add(Synthetic("CtorChain", called, called.Text).Add(called.Children[0])));
      }
      if (selfCall == null) {
        foreach (var statement in TraitInitStatements(cls, member, traitCalls)) {
          block.Add(statement);
        }
        foreach (var statement in fieldBlock.Children) {
          block.Add(CloneNode(statement));
        }
      }
      // } atEnd { }: registered here, after the chain, the traits and the fields, before the body (spec 11.4)
      foreach (var statement in DestructorFragment(cls, member, paramsNode)) {
        block.Add(statement);
      }
      if (member.Children.FirstOrDefault(child => child.Kind == "Block") is Node body) {
        CheckParentFieldWrites(cls, body, paramsNode);   // replace is required on a field of a parent (spec 11.1.1)
        foreach (var statement in body.Children) {
          block.Add(statement);
        }
      }
      var initNode = Synthetic("Fun", member, "__init" + index++).Add(paramsNode).Add(block);
      var init = RegisterFun(initNode, null, cls)!;
      funs.Remove(init.Name);           // listed with the other init functions of the class
      init.Class = cls;
      init.IsInit = true;
      init.Visibility = visibility;   // private: only the code of the class calls it; internal: only its namespace (spec 11.1.1, 1.6.1)
      init.ChainsToSelf = selfCall != null;
      init.ParentInit = selfCall == null && parentCall == null ? implicitParent : null;
      if (ctors.Any(existing => existing.Params.Select(param => param.Type).SequenceEqual(init.Params.Select(param => param.Type)))) {
        throw Error($"a constructor of {cls.Name} with these parameter types is already defined", member);
      }
      inits.Add(init);
      ctors.Add(new FunSig(cls.Name, cls.Name, init.Params.ToList(), initNode, null) {
        Class = cls,
        IsCtor = true,
        Visibility = init.Visibility,
        CtorInit = init,
        OverloadIndex = ctors.Count
      });
    }
  }

  const string InitsSuffix = ".__ctor";

  // the arguments the header passes to the constructor of the parent (spec 11.1.1): only to the parent class, not to a trait nor from an
  // exception class; they use the header parameters, constants and statics, never an instance member (the object is not built yet)
  Node? HeaderParentArgs(ClassInfo cls, bool hasPrimary) {
    var parentArgs = cls.Node.Children.FirstOrDefault(child => child.Kind == "ParentArgs");
    if (parentArgs == null) {
      return null;
    }
    string named = cls.Parent != null && parentArgs.Text == TemplateName(cls.Parent)
      ? cls.Parent.Name   // class Crate : Box<string>(...): the copy of the generic parent
      : ResolveType(Synthetic("Type", parentArgs, parentArgs.Text));
    if (cls.Parent == null || named != cls.Parent.Name) {
      throw Error(traits.ContainsKey(named)
        ? $"a trait takes no arguments in the header: its constructor without parameters runs, or a constructor of the body names it (spec 11.1.1)"
        : $"only the parent class takes arguments in the header (spec 11.1.1)", parentArgs);
    }
    parentArgs.Text = named;   // the chain calls the copy of a generic parent (Box__string)
    if (cls.IsException) {
      throw Error($"an exception class repeats the header parameters of its parent instead: class {DisplayName(cls.Name)}(...) : {DisplayName(cls.Parent.Name)} (spec 15.2)", parentArgs);
    }
    if (!hasPrimary && cls.CtorNodes.Count > 0) {
      throw Error($"the arguments of the header go with the primary constructor: {DisplayName(cls.Name)} has only constructors in its body, which name the parent themselves (spec 11.1.1)", parentArgs);
    }
    var headerNames = cls.PrimaryParams.Select(param => param.Name).ToHashSet();
    void Walk(Node node, HashSet<string> local) {
      if (node.Kind is "This" or "Super") {
        throw Error("the arguments of the parent in the header cannot use this: the object is not built yet (spec 11.1.1)", node);
      }
      if (node.Kind is "Lambda" or "Closure") {
        return;
      }
      if (node.Kind == "Name" && node.Text != null && !headerNames.Contains(node.Text) && !local.Contains(node.Text)
          && FindField(cls, node.Text) is FieldInfo { IsStatic: false } field) {
        throw Error($"'{node.Text}' is a field of {DisplayName(field.Owner.Name)}: the arguments of the parent in the header use the header parameters, constants and statics (spec 11.1.1)", node);
      }
      if (node.Kind == "Call" && node.Children[0] is { Kind: "Name" } callee && !headerNames.Contains(callee.Text!)
          && LookupMethods(cls, callee.Text!).Any() && LookupMethods(cls, callee.Text!).All(method => !method.IsStatic)) {
        throw Error($"'{callee.Text}' is a method of the object: the arguments of the parent in the header can call static functions only (spec 11.1.1)", callee);
      }
      foreach (var child in node.Children) {
        Walk(child, local);
      }
    }
    Walk(parentArgs.Children[0], new HashSet<string>());
    return parentArgs;
  }

  // A destructor fragment (spec 11.4): the atEnd after a constructor. It runs when the object dies and sees the class members and the
  // parameters and locals of its constructor: the ones it uses become hidden fields of the object (__f<n>_<name>), so they live until it
  // runs; the constructor uses those fields in their place. Registering it stamps the order (__fseq): at death the last one runs first.
  // Gives the statements that register it and keep its parameters; the fragment itself goes to cls.Fragments.
  List<Node> DestructorFragment(ClassInfo cls, Node member, Node paramsNode) {
    var statements = new List<Node>();
    if (member.Children.FirstOrDefault(child => child.Kind == "AtEnd") is not Node trailing) {
      return statements;
    }
    var fragment = trailing.Children[0];
    var body = member.Children.FirstOrDefault(child => child.Kind == "Block");
    int number = cls.Fragments.Count;
    string Hidden(string name) => FragmentField(cls, number, name);
    var used = new HashSet<string>();
    CollectNames(fragment, used);
    var renames = new Dictionary<string, string>();
    var weakKept = new List<(string Name, string Type, bool Writable, Node At)>();

    foreach (var p in paramsNode.Children.Where(p => used.Contains(p.Text!))) {
      if (p.Kind == "WritableRefParam") {
        throw Error($"the destructor fragment keeps '{p.Text}' until the object dies: a & parameter is lent only for the call, so it cannot be kept; copy it into a local of the constructor and use that", p);
      }
      if (p.Kind is not ("Param" or "GiftParam")) {
        throw NotSupported("A destructor fragment that uses a variadic parameter", p);
      }
      string type = ResolveType(p.Children[0]);
      if (p.Children.Any(child => child.Kind is "Weak")) {
        // %Dog w: the fragment keeps a weak reference of its own in a hidden weak field, read through enforce (spec 12.7)
        // and a weak local of the same name, since enforce reads a weak variable, not a field; the constructor keeps its parameter
        bool writableWeak = p.Children.Any(child => child.Kind == "ReadWrite");
        cls.Fields.Add(new FieldInfo(Hidden(p.Text!), type, cls, p) { Hidden = true, IsWeak = true, IsWritable = writableWeak });
        statements.Add(Assignment(Hidden(p.Text!), Synthetic("Name", p, p.Text), p, false));
        weakKept.Add((p.Text!, type, writableWeak, p));
        continue;
      }
      if (p.Children.Any(child => child.Kind == "Counted")) {
        // @Dog d: the fragment keeps a usage of its own in a hidden counted field, released with the object (spec 12.7)
        cls.Fields.Add(new FieldInfo(Hidden(p.Text!), type, cls, p) { Hidden = true, IsCounted = true });
        statements.Add(Assignment(Hidden(p.Text!), Synthetic("Name", p, p.Text), p, false));
        renames[p.Text!] = Hidden(p.Text!);
        continue;
      }
      if (IsArr(type) && p.Kind != "GiftParam") {
        throw Error($"the destructor fragment keeps '{p.Text}' until the object dies: a borrowed array cannot be kept, take it with ->{DisplayName(type)} {p.Text}", p);
      }
      if (IsClass(type) && p.Kind != "GiftParam") {
        throw Error($"the destructor fragment keeps '{p.Text}' until the object dies: a borrowed object cannot be kept, take it with ->{type} {p.Text}", p);
      }
      AddHiddenField(cls, Hidden(p.Text!), type, p);
      Node source = Synthetic("Name", p, p.Text);
      if (p.Kind == "GiftParam" && (IsClass(type) || type == "string" || IsArr(type))) {
        source = Synthetic("Gift", p).Add(source);   // the object moves into the object, for the fragment
      }
      statements.Add(Assignment(Hidden(p.Text!), source, p, false));
      renames[p.Text!] = Hidden(p.Text!);
    }

    if (body != null) {
      var decls = new List<(Node Parent, Node Decl)>();
      CollectDecls(body, decls);
      foreach (var group in decls.Where(d => used.Contains(d.Decl.Text!) && !renames.ContainsKey(d.Decl.Text!)).GroupBy(d => d.Decl.Text!)) {
        // a name declared in several scopes of the constructor (if / else, loops): one hidden field, the last value written wins; with
        // different types it is a compile error (spec 14.2)
        string? groupType = null;
        bool groupCounted = false, groupWeak = false;
        foreach (var (outer, first) in group) {
          // the same name again while the first one is still in scope: the error of any block, which the hidden field would hide
          int from = outer.Children.IndexOf(first);
          if (group.FirstOrDefault(other => other.Decl != first && outer.Children.Skip(from + 1).Any(child => child == other.Decl || Contains(child, other.Decl))) is { Decl: Node again }) {
            throw Error($"'{again.Text}' is already declared in this block or an enclosing one", again);
          }
        }
        foreach (var (parent, decl) in group) {
          var typeNode = decl.Children[0];
          if (typeNode is { Kind: "Type", Text: "var" }) {
            throw Error($"the destructor fragment keeps '{decl.Text}': write its type instead of var", decl);
          }
          if (decl.Children.Any(child => child.Kind == "Size")) {
            throw NotSupported("A destructor fragment that uses a sized local of this collection type", decl);
          }
          string type = ResolveType(typeNode);
          bool countedLocal = decl.Children.Any(child => child.Kind == "Counted");
          bool weakLocal = decl.Children.Any(child => child.Kind is "Weak" or "WeakInit");
          if (groupType == null) {
            groupType = type;
            groupCounted = countedLocal;
            groupWeak = weakLocal;
            if (weakLocal) {
              // a weak local: a hidden weak field, read through enforce in the fragment (spec 12.7)
              cls.Fields.Add(new FieldInfo(Hidden(decl.Text!), type, cls, decl) { Hidden = true, IsWeak = true, IsWritable = decl.Children.Any(child => child.Kind == "ReadWrite") });
            } else if (countedLocal) {
              cls.Fields.Add(new FieldInfo(Hidden(decl.Text!), type, cls, decl) { Hidden = true, IsCounted = true });   // a counted local: a hidden counted field
            } else {
              AddHiddenField(cls, Hidden(decl.Text!), type, decl);   // an array local (arr<T>[n] too): the object owns the array until it dies
            }
          } else if (type != groupType || countedLocal != groupCounted || weakLocal != groupWeak) {
            throw Error($"'{decl.Text}' is declared with two types in the constructor and its destructor fragment uses it: give the two variables different names (spec 14.2)", decl);
          }
          if (weakLocal) {
            // the constructor keeps its weak local (enforce reads a weak variable, not a field): the hidden field takes a copy after the
            // declaration and after every assignment of the local
            parent.Children.Insert(parent.Children.IndexOf(decl) + 1, Assignment(Hidden(decl.Text!), Synthetic("Name", decl, decl.Text), decl, false));
            continue;
          }
          // the declaration becomes the assignment of the hidden field (nothing when it has no value: the field starts as zero, or keeps
          // the value of an earlier declaration of the same name)
          int at = parent.Children.IndexOf(decl);
          parent.Children.RemoveAt(at);
          if (decl.Children.FirstOrDefault(child => child.Kind is "Init" or "WeakInit") is Node init && !(init.Kind == "WeakInit" && init.Text == "default")) {
            parent.Children.Insert(at, Assignment(Hidden(decl.Text!), init.Children[0], decl, false));
          }
        }
        if (groupWeak) {
          CopyAfterAssignments(body, group.Key, Hidden(group.Key));
          weakKept.Add((group.Key, groupType!, cls.Fields.First(field => field.Name == Hidden(group.Key)).IsWritable, group.First().Decl));
        } else {
          renames[group.Key] = Hidden(group.Key);
        }
      }
      RenameToFields(body, renames);
    }
    RenameToFields(fragment, renames);
    // the fragment reads each kept weak reference through a weak local of its own name: %Dog w = this.__f<n>_w
    foreach (var (name, type, writable, at) in weakKept.AsEnumerable().Reverse()) {
      var decl = Synthetic("Decl", at, name).Add(Synthetic("Type", at, type)).Add(Synthetic("Weak", at))
        .Add(Synthetic("WeakInit", at).Add(Synthetic("Member", at, Hidden(name)).Add(Synthetic("Name", at, "this"))));
      if (writable) {
        decl.Add(Synthetic("ReadWrite", at));
      }
      fragment.Children.Insert(0, decl);
    }

    string seq = FragmentSeq(cls);
    if (FindField(cls, seq) == null) {
      AddHiddenField(cls, seq, "i32", member);
    }
    AddHiddenField(cls, Hidden("at"), "i32", member);
    Node Field(string name) => Synthetic("Member", member, name).Add(Synthetic("Name", member, "this"));
    statements.Insert(0, Assignment(seq, Synthetic("Binary", member, "+").Add(Field(seq)).Add(Synthetic("Int", member, "1")), member, false));
    statements.Insert(1, Assignment(Hidden("at"), Field(seq), member, false));
    cls.Fragments.Add(fragment);
    return statements;
  }

  // the hidden fields of the fragments carry the name of their class or trait, so a class, its parents and its traits do not mix them up
  static string FragmentTag(ClassInfo owner) => new string(owner.Name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
  static string FragmentField(ClassInfo owner, int number, string name) => $"__f_{FragmentTag(owner)}_{number}_{name}";
  static string FragmentSeq(ClassInfo owner) => $"__fseq_{FragmentTag(owner)}";

  // while seq > 0 { if f0_at == seq { fragment 0 } ... seq = seq - 1 }: the fragments in reverse order of registration. Each fragment is a
  // function of its own (__frag<n>), so one that throws does not stop the others (spec 11.4)
  Node FragmentRunner(ClassInfo cls, Node at) {
    Node Field(string name) => Synthetic("Member", at, name).Add(Synthetic("Name", at, "this"));
    string seq = FragmentSeq(cls);
    var loop = Synthetic("Block", at);
    for (int number = 0; number < cls.Fragments.Count; number++) {
      var test = Synthetic("Binary", at, "==").Add(Field(FragmentField(cls, number, "at"))).Add(Field(seq));
      var run = FragmentFun(cls, number, cls.Fragments[number], at);
      loop.Add(Synthetic("If", at).Add(test).Add(Synthetic("Block", at).Add(Synthetic("RawC", at, $"{run.CName}(self);"))));
    }
    loop.Add(Assignment(seq, Synthetic("Binary", at, "-").Add(Field(seq)).Add(Synthetic("Int", at, "1")), at, false));
    return Synthetic("While", at).Add(Synthetic("Binary", at, ">").Add(Field(seq)).Add(Synthetic("Int", at, "0"))).Add(loop);
  }

  // a destructor fragment as a function of the object: a destructor, so what it lets out waits for the end of the cleanup (spec 11.4)
  FunSig FragmentFun(ClassInfo owner, int number, Node fragment, Node at) {
    var node = Synthetic("Fun", at, $"__frag{number}").Add(Synthetic("Params", at)).Add(fragment);
    if (owner.IsTrait) {
      var traitFun = RegisterFun(node, null, owner)!;
      traitFun.Class = owner;
      traitFun.IsDtor = true;
      traitFun.Visibility = Vis.Private;
      return traitFun;
    }
    var f = new FunSig($"{owner.Name}.__frag{number}", "void", new List<ParamSig>(), node, null) {
      Class = owner,
      IsDtor = true,
      Visibility = Vis.Private
    };
    funs[f.Name] = new List<FunSig> { f };
    return f;
  }

  // the name of the generic a copy was made from (Box for Box__i32); the name itself for any other class or trait
  string TemplateName(ClassInfo cls) => classInstanceArgs.TryGetValue(cls.Name, out var instance) ? instance.Template.Name : cls.Name;

  static void AddHiddenField(ClassInfo cls, string name, string type, Node at) {
    cls.Fields.Add(new FieldInfo(name, type, cls, at) { Hidden = true });
  }

  static void CollectNames(Node node, HashSet<string> names) {
    if (node.Kind == "Name") {
      names.Add(node.Text!);
    }
    foreach (var child in node.Children) {
      CollectNames(child, names);
    }
  }

  static bool Contains(Node node, Node target) => node.Children.Any(child => child == target || Contains(child, target));

  // name = ... as a statement: the hidden field of a destructor fragment takes the new value right after it
  static void CopyAfterAssignments(Node node, string name, string field) {
    for (int i = 0; i < node.Children.Count; i++) {
      var child = node.Children[i];
      if (child.Kind == "Assign" && child.Children[0] is { Kind: "Name" } target && target.Text == name) {
        node.Children.Insert(i + 1, Assignment(field, Synthetic("Name", child, name), child, false));
        i++;
        continue;
      }
      CopyAfterAssignments(child, name, field);
    }
  }

  static void CollectDecls(Node node, List<(Node Parent, Node Decl)> decls) {
    foreach (var child in node.Children) {
      if (child.Kind == "Decl") {
        decls.Add((node, child));
      }
      CollectDecls(child, decls);
    }
  }

  // name -> this.__f<n>_name, wherever the variable is read, written, moved or ended
  static void RenameToFields(Node node, Dictionary<string, string> renames) {
    if (node.Kind == "Name" && renames.TryGetValue(node.Text!, out var field)) {
      node.Kind = "Member";
      node.Text = field;
      node.Children.Add(Synthetic("Name", node, "this"));
      return;
    }
    foreach (var child in node.Children) {
      RenameToFields(child, renames);
    }
  }


  // the init function a constructor of the child runs when it names no constructor of the parent: the one without parameters
  // (an exception class: its own, which receives the message)
  FunSig? ImplicitParentInit(ClassInfo cls) {
    if (cls.Parent == null) {
      return null;
    }
    // an exception class: the parent's init, which receives the message and the parent's header parameters (spec 15.2, ExceptionParentArgs)
    return cls.Parent.IsException ? (cls.Parent.PrimaryParams.Count == 0 || ExceptionParentArgs(cls) != null ? cls.Parent.Init : null)
      : funs[cls.Parent.Name + InitsSuffix].FirstOrDefault(init => init.Params.Count == 0 && init.Visibility != Vis.Private);
  }

  // the parent has no constructor without parameters: the only one whose parameters all have default values runs, as : Parent() (spec 11.1);
  // two or more of them are a compile error (the chain must name one)
  Node? DefaultedParentChain(ClassInfo cls, Node at) {
    if (cls.Parent == null || cls.Parent.IsException) {
      return null;
    }
    var defaulted = funs[cls.Parent.Name + InitsSuffix].Where(init => init.Visibility != Vis.Private && AllDefaulted(init)).ToList();
    if (defaulted.Count > 1) {
      throw AmbiguousDefaultCtor(cls.Parent.Name, at);
    }
    return defaulted.Count == 1 ? Synthetic("Call", at, cls.Parent.Name).Add(Synthetic("Args", at)) : null;
  }

  static bool AllDefaulted(FunSig init) => init.Params.Count > 0 && init.Params.All(p => p.Default != null);

  CompileException AmbiguousDefaultCtor(string owner, Node at) =>
    Error($"{DisplayName(owner)} has no constructor without parameters and several whose parameters all have default values: name one with : {DisplayName(owner)}(...) (spec 11.1)", at);

  // an exception class whose parent has header parameters (spec 15.2): the child repeats them first, with the same names and types (a default
  // of its own is allowed), then adds its own; a parameter of the parent with a default can be left out. For each parameter of the parent:
  // the name of the child's parameter that gives it, or null when the parent's default is used. Null when the rule is not kept (report: the error)
  List<string?>? ExceptionParentArgs(ClassInfo cls, bool report = false) {
    var parentParams = cls.Parent!.PrimaryParams;
    var own = cls.PrimaryParams;
    var result = new List<string?>();
    for (int index = 0; index < parentParams.Count; index++) {
      var expected = parentParams[index];
      if (index < own.Count && own[index].Name == expected.Name) {
        if (own[index].Type != expected.Type) {
          return report ? throw Error($"'{own[index].Name}' of {DisplayName(cls.Name)} is {DisplayName(own[index].Type)}: the parameter of {DisplayName(cls.Parent.Name)} it repeats is {DisplayName(expected.Type)} (spec 15.2)", cls.Node) : null;
        }
        result.Add(own[index].Name);
        continue;
      }
      if (expected.Default != null && !own.Any(p => p.Name == expected.Name)) {
        result.Add(null);   // the parent's default
        continue;
      }
      return report ? throw Error($"{DisplayName(cls.Name)} must repeat the parameter '{DisplayName(expected.Type)} {expected.Name}' of {DisplayName(cls.Parent.Name)} first in its header, or {DisplayName(cls.Parent.Name)} must give it a default (spec 15.2)", cls.Node) : null;
    }
    return result;
  }

  // the parent has a constructor without parameters, but it is private (a subclass cannot call it)
  bool PrivateParentInit(ClassInfo cls) =>
    !cls.Parent!.IsException && funs[cls.Parent.Name + InitsSuffix].Any(init => init.Params.Count == 0 && init.Visibility == Vis.Private);

  // : Foo(args) or : Parent(args) at the start of a constructor: the init function of that constructor, on the same object
  readonly Dictionary<FunSig, FunSig> ctorChains = new();
  Expr CtorChainCall(Node n, Scope scope) {
    var args = n.Children[0].Children;
    if (traits.TryGetValue(n.Text!, out var trait)) {
      // : Trait(args): the init function of that constructor of the trait (its property initializers, then its body)
      FunSig tinit;
      List<string> traitCodes;
      string traitPrefix;
      try {
        tinit = ResolveOverload(funs[trait.Name + TraitInitSuffix], args, scope, n);
        traitCodes = ArgCodes(tinit, args, scope, n, out traitPrefix);
      } catch (CompileException e) {
        throw new CompileException(e.Message.Replace($"'{trait.Name}{TraitInitSuffix}'", $"'{trait.Name}'"), e.Line);
      }
      traitCodes.Insert(0, "(void*)self");
      return ArgsFirst(new Expr(UserCallCode(tinit, $"{tinit.CName}({string.Join(", ", traitCodes)})"), "void"), traitPrefix);
    }
    var target = classes[n.Text!];
    var chosenCtor = ResolveOverload(funs[target.Name], args, scope, n);
    if (target != currentClass && chosenCtor.Visibility == Vis.Private) {
      throw Error($"this constructor of {DisplayName(target.Name)} is private: a subclass cannot call it", n);
    }
    if (chosenCtor.Visibility is Vis.Internal or Vis.Atrium) {
      CheckAccess(chosenCtor.Visibility, target, $"{DisplayName(target.Name)}({string.Join(", ", chosenCtor.Params.Select(p => DisplayName(p.Type)))})", n);   // a subclass in another namespace (spec 1.6.1)
    }
    var chosen = chosenCtor.CtorInit!;
    if (target == currentClass && currentFun != null) {
      // a cycle of chains would never end: a compile error (spec 11.1.1)
      ctorChains[currentFun] = chosen;
      for (var next = chosen; ; ) {
        if (next == currentFun) {
          throw Error($"the constructors of {DisplayName(target.Name)} call each other in a cycle", n);
        }
        if (!ctorChains.TryGetValue(next, out var after)) {
          break;
        }
        next = after;
      }
    }
    var codes = ArgCodes(chosen, args, scope, n, out string prefix);
    codes.Insert(0, $"(({CType(target.Name)})self)");
    return ArgsFirst(new Expr(UserCallCode(chosen, $"{chosen.CName}({string.Join(", ", codes)})"), "void"), prefix);
  }

  // this.name = value for an instance field, name = value for a static one; _= for a weak field
  static Node Assignment(string field, Node value, Node at, bool isStatic, bool weak = false) {
    Node target = isStatic
      ? Synthetic("Name", at, field)
      : Synthetic("Member", at, field).Add(Synthetic("Name", at, "this"));
    return Synthetic("Assign", at, weak ? "_=" : "=").Add(target).Add(value);
  }

  // struct, descriptor and storage of statics
  void EmitStruct(ClassInfo cls) {
    if (cls.IsImported) {
      EmitImportedStruct(cls);
      return;
    }
    var fields = new StringBuilder();
    foreach (var field in AllInstanceFields(cls)) {
      // the first and the last node of a list are node pointers in C (CodeGen.List.cs)
      string fieldType = IsList(cls.Name) && field.Name is "first" or "last" ? ListNode(cls.Name) + "*"
        : IsListIterator(cls.Name) && field.Name == "node" ? ListNode(cls.ParentField!.Type) + "*"
        : (IsMap(cls.Name) || IsSet(cls.Name)) && field.Name == "tree" ? (IsHmap(cls.Name) ? "df_ht" : "df_bt")
        : field.Hidden && field.Name == "df_children" ? "df_kids*" : field.IsCounted || field.IsWeak ? "df_rc*" : CType(field.Type);
      fields.Append($"  {fieldType} {field.CName};\n");
    }
    typeDefs.Append($"struct {cls.StructName} {{\n  const df_class* cls;\n{(cls.IsException ? ExceptionFields : "")}{fields}}};\n\n");
    foreach (var field in cls.Fields.Where(field => field.IsStatic)) {
      classGlobals.Append($"static {(field.IsCounted || field.IsWeak ? "df_rc*" : CType(field.Type))} {field.CName};\n");   // a counted static holds its counting block
    }
  }

  List<FieldInfo> AllInstanceFields(ClassInfo cls) {
    var all = cls.Parent != null ? AllInstanceFields(cls.Parent) : new List<FieldInfo>();
    foreach (var trait in IntroducedTraits(cls)) {
      all.AddRange(trait.Fields.Where(field => !field.IsStatic));
    }
    all.AddRange(cls.Fields.Where(field => !field.IsStatic));
    return all;
  }

  // at: report a name found in two traits (write TraitName.name)
  FieldInfo? FindField(ClassInfo cls, string name, Node? at = null) {
    var found = FieldCandidates(cls, name).Distinct().ToList();
    if (found.Count > 1 && at != null) {
      throw Error($"'{name}' is in {string.Join(" and ", found.Select(f => f.Owner.Name))}: write TraitName.{name}", at);
    }
    if (found.Count == 0 && at != null && !cls.IsTrait && FieldCandidates(cls, name, true).FirstOrDefault() is FieldInfo hidden) {
      throw Error($"'{name}' is private in the trait {DisplayName(hidden.Owner.Name)}: only the code of the trait sees it", at);
    }
    return found.FirstOrDefault();
  }

  // ---------------------------------------------------------------- statics

  // the order the static initializers run: a static that reads another one runs after it; a cycle is an error
  void PlanStatics() {
    var state = new Dictionary<FieldInfo, int>();   // 1 = running, 2 = done
    void Visit(FieldInfo field, ClassInfo context) {
      if (state.TryGetValue(field, out int s)) {
        if (s == 1) {
          throw Error($"the static initializers of '{field.Owner.Name}.{field.Name}' depend on each other in a cycle", field.At);
        }
        return;
      }
      state[field] = 1;
      if (field.Init != null) {
        foreach (var dependency in StaticDependencies(field.Init, field.Owner)) {
          Visit(dependency, dependency.Owner);
        }
      }
      state[field] = 2;
      staticOrder.Add(field);
    }
    foreach (var cls in classOrder) {
      foreach (var field in cls.Fields.Where(field => field.IsStatic)) {
        Visit(field, cls);
      }
    }
  }

  IEnumerable<FieldInfo> StaticDependencies(Node node, ClassInfo context) {
    if (node.Kind == "Member" && node.Children.Count == 1 && node.Children[0].Kind == "Name"
        && classes.TryGetValue(node.Children[0].Text!, out var named)
        && FindField(named, node.Text!) is { IsStatic: true } other) {
      yield return other;
    } else if (node.Kind == "Name" && FindField(context, node.Text!) is { IsStatic: true } own) {
      yield return own;
    }
    foreach (var child in node.Children) {
      foreach (var dependency in StaticDependencies(child, context)) {
        yield return dependency;
      }
    }
  }

  readonly HashSet<string> libraryVars = new();   // the variables of a library: written by its code (spec 16)

  // the top-level variables of the root file that its functions use (spec 14.1): C variables of the file, zero or null at program start,
  // given their value when their line runs; seen only by the code of that file; they end after the top-level code, in reverse order
  readonly Dictionary<string, int> fileVars = new();   // name -> line of its declaration
  readonly List<(string Name, string Type)> fileVarOrder = new();
  readonly List<(string Name, bool Weak)> sharedFileVarOrder = new();   // the @T and %T ones: counting blocks
  readonly Scope fileScope = new(null);   // the @T and %T top-level variables, seen by the functions of the root file as an outer scope

  // the @T and %T top-level variables a function sees: only the code of the root file; a field of its class with the same name wins
  Scope? FileScopeFor(FunSig f) {
    if (fileScope.Vars.Count == 0 || f.IsStaticInit || f.Node.Line >= LibraryLine) {
      return null;
    }
    var names = fileScope.Vars.Keys.Where(name => IsFileVarHere(name, f.Node)
      && ((f.Class ?? f.LambdaClass) is not ClassInfo cls || FindField(cls, name) == null)).ToList();
    if (names.Count == fileScope.Vars.Count) {
      return fileScope;
    }
    var some = new Scope(null);
    foreach (var name in names) {
      some.Vars[name] = fileScope.Vars[name];
    }
    return some;
  }

  bool IsFileVarHere(string name, Node at) =>
    !fileVars.TryGetValue(name, out int line) || line / SourceMap.Stride == at.Line / SourceMap.Stride
    || topMutexes.ContainsKey(name) && (SourceMap.NamespaceOf(line) ?? "") == (SourceMap.NamespaceOf(at.Line) ?? "");   // a top-level mutex: a global of its namespace (spec 20.13)

  void DeclareFileVars(Node program) {
    var decls = program.Children.Where(statement => statement.Kind == "Decl" && statement.Text != null && statement.Line < LibraryLine
      && !IsGlobalDecl(statement) && !ModsOf(statement).Contains("const")).ToList();
    if (decls.Count == 0) {
      return;
    }
    var names = decls.Select(decl => decl.Text!).ToHashSet();
    var used = new HashSet<string>();
    // the names a function, a class or a method declares itself (parameters, locals, loop and catch variables, fields): its own,
    // not the top-level variables
    void Bound(Node node, HashSet<string> own) {
      if (node.Kind is "Decl" or "Param" or "GiftParam" or "Var" or "WritableVar" or "Catch" or "Is" or "Arm" or "Bind" or "Target" or "Field" or "FieldGroup"
          && node.Text != null) {
        own.Add(node.Text);
      }
      foreach (var child in node.Children) {
        Bound(child, own);
      }
    }
    void Scan(Node node, HashSet<string> own) {
      if (node.Kind == "Name" && names.Contains(node.Text!) && !own.Contains(node.Text!)) {
        used.Add(node.Text!);
      }
      foreach (var child in node.Children) {
        Scan(child, own);
      }
    }
    foreach (var code in program.Children.Where(statement => statement.Kind is "Fun" or "Class" or "Trait" or "Struct" && statement.Line < LibraryLine)) {
      var own = new HashSet<string>();
      Bound(code, own);
      Scan(code, own);
    }
    foreach (var decl in decls.Where(decl => used.Contains(decl.Text!))) {
      string name = decl.Text!;
      if (fileVars.ContainsKey(name) || globalConsts.ContainsKey(name) || globals.ContainsKey(name) || importedGlobals.ContainsKey(name)) {
        throw Error($"'{name}' is already declared in this scope", decl);
      }
      string type;
      try {
        type = ResolveDeclType(decl, new Scope(null));
      } catch (CompileException) {
        deferredFileVars.Add(decl);   // var total = make(): its type is known once the functions are registered (FinishFileVars)
        continue;
      }
      DeclareFileVar(program, decl, type);
    }
  }

  // the top-level variables declared with var from a value whose type needs the functions and methods (var total = make()): their type,
  // once those are registered (spec 14.1); one that is still unknown (a value read from another var declared this way) is refused
  readonly List<Node> deferredFileVars = new();

  void FinishFileVars(Node program) {
    foreach (var decl in deferredFileVars) {
      string type;
      try {
        type = ResolveDeclType(decl, new Scope(null));
      } catch (CompileException) {
        throw NotSupported($"a top-level variable used by a function, declared with var from a value known only when the program runs: write the type of '{decl.Text}'", decl);
      }
      DeclareFileVar(program, decl, type);
    }
    deferredFileVars.Clear();
  }

  // one top-level variable used by the functions: a C global, its declaration becomes the assignment of its line (spec 14.1)
  void DeclareFileVar(Node program, Node decl, string type) {
    string name = decl.Text!;
    fileVars[name] = decl.Line;
    bool counted = IsCountedDecl(decl);
    bool weak = decl.Children.Any(child => child.Kind is "Weak" or "WeakInit");
    if (counted || weak) {
      // @T and %T: the C variable holds the counting block, as for a local (spec 12.7); the functions of the file see it as a variable of
      // an outer scope (fileScope), so reads, enforce, assignments and is done. are the ones of the locals; a task sees it (spec 20.12)
      sharedFileVars.Add(name);
      string baseType = IsCountedType(type) ? CountedBase(type) : IsWeakType(type) ? type[1..] : type;
      fileScope.Vars[name] = new VarInfo(baseType, $"g_{name}", false) {
        IsCounted = counted, IsWeak = weak, IsWritable = decl.Children.Any(child => child.Kind == "ReadWrite")
      };
      sharedFileVarOrder.Add((name, weak));
      classGlobals.Append($"static df_rc* g_{name};\n");
      var sharedInit = decl.Children.FirstOrDefault(child => child.Kind is "Init" or "WeakInit");
      int at = program.Children.IndexOf(decl);
      if (counted && IsCountedValueType(baseType)) {
        // @i32 n = 5, &@i32 rw = 1, @i32 ro = rw: the line makes the cell as a local declaration does (a new cell, or a usage of the source's
        // cell); = would write the cell of a &@T, which does not exist yet, and copy where a new variable shares (spec 12.7, 14.1)
        var cell = Synthetic("FileVarCell", decl, name);
        if (sharedInit != null) {
          cell.Add(sharedInit);
        }
        program.Children[at] = cell;
        return;
      }
      if (sharedInit == null || sharedInit.Text == "default") {
        program.Children.RemoveAt(at);
      } else {
        program.Children[at] = Synthetic("Assign", decl, "=").Add(Synthetic("Name", decl, name)).Add(sharedInit.Children[0]);
      }
      return;
    }
    fileVarOrder.Add((name, type));
    if (type is "Task" or "Thread" && decl.Children.FirstOrDefault(child => child.Kind == "Type") is Node taskType) {
      fileTaskTypeNodes[name] = taskType;   // what it holds is planned before the code (PlanFileTaskHandles, spec 20.9)
    }
    globalConsts[name] = ($"g_{name}", type);
    globalConstOrder.Add(name);   // zero or null at program start
    classGlobals.Append($"static {CType(type)} g_{name};\n");
    // the declaration gives the value when its line runs (spec 14.1)
    var init = decl.Children.FirstOrDefault(child => child.Kind == "Init");
    int index = program.Children.IndexOf(decl);
    if (init == null) {
      program.Children.RemoveAt(index);
    } else {
      program.Children[index] = Synthetic("Assign", decl, "=").Add(Synthetic("Name", decl, name)).Add(init.Children[0]);
    }
  }

  // the end of the top-level variables of the root file, after the top-level code (reverse order)
  string FileVarsEndCode() {
    var sb = new StringBuilder();
    foreach (var (name, weak) in Enumerable.Reverse(sharedFileVarOrder)) {
      sb.Append(weak ? $"  {{ df_rc* r = g_{name}; g_{name} = NULL; df_rc_unweak(r); }}\n" : $"  {{ df_rc* r = g_{name}; g_{name} = NULL; df_rc_release(r); }}\n");
    }
    foreach (var (name, type) in Enumerable.Reverse(fileVarOrder)) {
      sb.Append(OwnedGlobalEnd(type, globalConsts[name].CName));
    }
    return sb.ToString();
  }
  readonly List<(string Name, string Type, string Library)> libraryVarOrder = new();
  readonly Dictionary<string, Node> libraryVarDecls = new();   // in declaration order, with their library

  // top-level const: C globals set at program start, in source order, before the statics (which may read them);
  // they leave the top-level code, so their values can use literals, other consts, functions and statics only
  readonly Dictionary<string, Node> constDecls = new();

  void DeclareGlobalConsts(Node program) {
    var decls = program.Children.Where(statement => statement.Kind == "Decl" && !IsGlobalDecl(statement)   // global const: an error of DeclareGlobals
      && (statement.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("const") == true
        || SourceMap.IsLibraryRoot(statement.Line))).ToList();   // the variables of a library: its state, written by its code (spec 16)
    if (decls.Count == 0) {
      return;
    }
    var at = decls[0];
    var block = Synthetic("Block", at);
    foreach (var decl in decls) {
      string name = decl.Text!;
      if (globalConsts.ContainsKey(name)) {
        throw Error($"'{name}' is already declared in this scope", decl);
      }
      bool libraryVar = ModsOf(decl).Contains("const") == false;
      if (libraryVar && (IsCountedDecl(decl) || decl.Children.Any(child => child.Kind is "Weak" or "WeakInit"))) {
        throw Error("Reference Counted variables and Weak Reference variables in libraries cannot be declared in the main file outside classes (spec 16)", decl);
      }
      var init = decl.Children.FirstOrDefault(child => child.Kind == "Init") ?? (libraryVar ? null : throw Error("a const needs a value", decl));
      string type = ResolveDeclType(decl, null);
      if (libraryVar) {
        libraryVars.Add(name);
        libraryVarOrder.Add((name, type, SourceMap.LibraryOf(decl.Line) ?? ""));
        libraryVarDecls[name] = decl;   // they end with their library, in reverse order (spec 15.8)
      }
      string cname = LibraryPrefixed("g_", name, decl.Line);   // g_counters_label: a variable of a library (spec 15.8)
      globalConsts[name] = (cname, type);
      if (!libraryVar) {
        constDecls[name] = decl;   // a public one goes in the interface of a library (spec 15.8)
      }
      if (init != null && IntLiteralValue(init.Children[0]) is System.Numerics.BigInteger constValue) {
        globalConstValues[name] = constValue;   // a tuple index can use it (spec 3.2)
      }
      globalConstOrder.Add(name);
      classGlobals.Append($"static {CType(type)} {cname};\n");
      if (init != null) {
        block.Add(Synthetic("Assign", decl, "=").Add(Synthetic("Name", decl, name)).Add(init.Children[0]));
      }
      program.Children.Remove(decl);
    }
    var node = Synthetic("Fun", at, "__consts").Add(Synthetic("Params", at)).Add(block);
    globalConstsInit = new FunSig("__consts", "void", new List<ParamSig>(), node, null) { IsStaticInit = true };
    funs[globalConstsInit.Name] = new List<FunSig> { globalConstsInit };
  }

  // C statements run at program start: zero values, then the initializers in dependency order
  string StaticInitCode() {
    var sb = new StringBuilder();
    foreach (var name in globalConstOrder) {
      sb.Append($"  {globalConsts[name].CName} = {ZeroValue(globalConsts[name].Type)};\n");
    }
    foreach (var field in OwnStatics) {
      if (field.IsCounted && IsCountedValueType(field.Type) && field.Init == null && !IsNullable(field.Type)) {
        // static &@i32 total: a cell of its own holding the zero value (spec 12.7)
        string plain = BaseOf(field.Type);
        sb.Append($"  {field.CName} = {NewCell(new Expr(ZeroValue(plain), plain), field.Type, field.At)};\n");
        continue;
      }
      sb.Append($"  {field.CName} = {(field.IsCounted || field.IsWeak ? "NULL" : ZeroValue(field.Type))};\n");   // a counted static holds a block
    }
    if (globalConstsInit != null) {
      sb.Append(PairReturn(globalConstsInit)
        ? $"  {{\n    df_exception* error = {globalConstsInit.CName}();\n    if (error) {{\n      df_panic_unhandled(error);\n    }}\n  }}\n"
        : $"  {globalConstsInit.CName}();\n");
    }
    foreach (var field in OwnStatics.Where(field => field.StaticInit != null)) {
      if (PairReturn(field.StaticInit!)) {
        sb.Append($"  {{\n    df_exception* error = {field.StaticInit!.CName}();\n    if (error) {{\n      df_panic_unhandled(error);\n    }}\n  }}\n");
      } else {
        sb.Append($"  {field.StaticInit!.CName}();\n");
      }
    }
    sb.Append(GlobalsInitCode());   // the globals, in declaration order (spec 18.2)
    return sb.ToString();
  }

  // ---------------------------------------------------------------- access rules

  static string[] ModsOf(Node member) =>
    member.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ') ?? Array.Empty<string>();

  // the C of the parent reference of the class being compiled, written as the bare name or as this.name, or null
  FieldInfo? ParentReceiver(string code) {
    if (currentClass?.ParentField is not FieldInfo parent) {
      return null;
    }
    return code == $"self->{parent.CName}" || code == $"(self)->{parent.CName}" ? parent : null;
  }

  // the parent reference when it is read-only &, or null
  FieldInfo? ReadOnlyParent(string code) => ParentReceiver(code) is { ReadOnlyRef: true } parent ? parent : null;

  // the message for a plain loop variable written through (spec 6.4): it names the & form of the loop; null for any other variable
  string? LoopVarMessage(string? name, Scope scope, string what) =>
    name != null && scope.Find(name) is { LoopVar: true } loopVar
      ? $"'{name}' is a read-only loop variable: {what}; write for &{DisplayName(loopVar.Type)} {name} in ... to change the item (spec 6.4)"
      : null;

  // the variable a receiver names when it is a read-only reference (&Item o, &arr<T> a), or null
  VarInfo? ReadOnlyVariable(Node receiverNode, Scope scope) =>
    receiverNode.Kind == "Name" && scope.Find(receiverNode.Text!) is { ReadOnlyRef: true } variable ? variable : null;

  // the members of the collections of the compiler that do not change them: the only ones a read-only reference can call (spec 1.6.2)
  static readonly HashSet<string> ReadOnlyCollectionMembers = new() {
    "has", "indexOf", "indexOfFrom", "getIterator", "hasKey", "tryGet", "keyOf", "clone", "read_pos", "viewHasKey", "viewHasValue", "viewLen",
    "union", "intersection", "difference", "symmetricDifference", "isSubsetOf", "isSupersetOf", "isDisjointFrom", "filter", "map", "reduce"
  };

  // the members of File that do not change the File object (it only holds a path): they can be called through a read-only reference
  static readonly HashSet<string> ReadOnlyFileMembers = new() {
    "exists", "copyTo", "getAllFiles", "readAll", "readAllText", "writeAll", "writeAllText", "delete", "open", "createDirectory"
  };

  // spec 1.6.2: through a read-only reference & only the unrestricted functions (and static ones) can be called; for the collections of the compiler
  // the members that do not change them
  void CheckReadOnlyCall(Node receiverNode, Expr receiver, string name, Scope scope, Node at) {
    if (ReadOnlyCounted(receiverNode, scope) is CountedRefInfo counted) {
      // through a read-only @T only the unrestricted and static methods (spec 12.7)
      var counts = IsClass(receiver.Type) ? LookupMethods(ObjInfo(receiver.Type), name) : new List<FunSig>();
      if (counts.Count > 0 && !counts.All(f => f.IsUnrestricted || f.IsStatic) && name != "getIterator") {
        throw Error($"'{counted.Name}' is a read-only counted object (@{counted.Type}): '{name}' needs a read/write one (mark it unrestricted, "
          + $"or use a &@{counted.Type}){DefinedAt(counts, name)} (spec 12.7)", at);
      }
      return;
    }
    if (ReadOnlyVariable(receiverNode, scope) is null) {
      if (IsArr(receiver.Type) && !ReadOnlyCollectionMembers.Contains(name) && structs.Count > 0) {
        CheckBufferWrite(receiverNode, scope, at);   // s.m.fill(0) through a read-only struct (spec 11.1.5.4)
      }
      return;
    }
    string what = receiverNode.Text!;
    bool library = IsArr(receiver.Type) || IsVec(receiver.Type) || IsList(receiver.Type)
      || (classes.TryGetValue(receiver.Type, out var libraryClass) && libraryClass.Node.Line >= LibraryLine)
      || (traits.TryGetValue(receiver.Type, out var libraryTrait) && libraryTrait.Node.Line >= LibraryLine);
    bool allowed;
    if (receiver.Type == "File" && ReadOnlyFileMembers.Contains(name)) {
      allowed = true;
    } else if (library) {
      allowed = ReadOnlyCollectionMembers.Contains(name);
    } else {
      var methods = IsClass(receiver.Type) ? LookupMethods(ObjInfo(receiver.Type), name) : new List<FunSig>();
      allowed = methods.Count == 0 || methods.All(f => f.IsUnrestricted || f.IsStatic) || name == "getIterator";   // iterating reads (6.7)
    }
    if (!allowed) {
      throw Error(LoopVarMessage(what, scope, $"'{name}' can change it (mark it unrestricted)") ?? (library
        ? $"'{what}' is a read-only reference: '{name}' can change it, so it needs an owned or writable reference (take &{what})"
        : scope.Find(what) is { IsLocal: true, IsParam: false }
        ? $"'{what}' is a read-only borrow: '{name}' needs a read/write one (mark it unrestricted, or declare &{DisplayName(receiver.Type)} {what})"
        : $"'{what}' is a read-only reference: '{name}' needs an owned or writable reference (mark it unrestricted, or take &{what})"
          + DefinedAt(LookupMethods(ObjInfo(receiver.Type), name), name)), at);
    }
  }

  // a read-only counted object a receiver names (@T variable, field, parameter or item, spec 12.7), or null; &@T is read/write
  CountedRefInfo? ReadOnlyCounted(Node receiverNode, Scope scope) =>
    !LibraryCode && receiverNode.Kind is "Name" or "Member" or "Index" or "Paren" && !(receiverNode is { Kind: "Name", Text: "this" })
      && CountedRef(receiverNode, scope) is CountedRefInfo counted && !IsWritableRef(counted) ? counted : null;

  // where the function that is not unrestricted is written, for the errors of the read-only places: ", 'bark' is defined at dog.df(4)"
  string DefinedAt(IEnumerable<FunSig> candidates, string name) =>
    candidates.FirstOrDefault(f => !f.IsUnrestricted && !f.IsStatic && f.Node.Line > 0 && f.Node.Line < LibraryLine) is FunSig found
      ? $"; '{name}' is defined at {SourceMap.Short(found.Node.Line)}" : "";

  // spec 12.5: an asparent function is called only by a child, through its parent reference; through a read-only reference & only the
  // unrestricted and asparent functions can be called
  void CheckParentAccess(FunSig chosen, string? receiver, string name, Node at) {
    var parent = receiver == null ? null : ParentReceiver(receiver);
    if (chosen.IsAsParent) {
      // the object itself: code of its class, of a subclass, or of a trait (asparent in a trait: the class that implements it)
      bool itself = receiver == "self" && currentClass != null && (currentClass == chosen.Class || IsSubtype(currentClass.Name, chosen.Class!.Name));
      if (parent == null && !itself) {
        throw Error($"'{name}' is asparent: only a {DisplayName(chosen.Class!.Name)} itself and its children (through their parent reference) call it", at);
      }
      return;
    }
    if (parent is { ReadOnlyRef: true } && !chosen.IsUnrestricted && !chosen.IsStatic && !name.StartsWith("get_")) {   // properties can be read
      throw Error($"'{parent.Name}' is a read-only reference: '{name}' needs an owned or writable reference (mark it unrestricted, or declare &{parent.Name})"
        + DefinedAt(new[] { chosen }, name), at);
    }
    CheckAccess(chosen.Visibility, chosen.Class!, name, at);
  }

  void CheckAccess(Vis visibility, ClassInfo owner, string what, Node at) {
    if (visibility == Vis.Atrium) {
      // atrium (spec 1.6.1): the whole library of the class, or the whole program
      if (LibraryCode || at.Line >= LibraryLine || owner.Node.Line >= LibraryLine || SourceMap.LibraryOf(at.Line) == SourceMap.LibraryOf(owner.Node.Line)) {
        return;
      }
      throw Error($"'{what}' is atrium in {DisplayName(owner.Name)}: only the code of its library sees it", at);
    }
    if (visibility == Vis.Internal) {
      // internal (spec 1.6.1): the namespace of the class and its sub-namespaces
      string? here = SourceMap.NamespaceOf(at.Line), home = SourceMap.NamespaceOf(owner.Node.Line);
      if (LibraryCode || at.Line >= LibraryLine || owner.Node.Line >= LibraryLine || here == null || home == null
          || here == home || home == "" || here.StartsWith(home + ".")) {
        return;
      }
      throw Error($"'{what}' is internal in {DisplayName(owner.Name)}: only the namespace '{home}' and its sub-namespaces see it", at);
    }
    if (visibility != Vis.Private) {
      return;
    }
    if (owner.IsTrait) {
      // private in a trait (spec 11.2): the code of the trait and of its sub-traits, not the class that implements it
      if (currentClass != null && (currentClass == owner || currentClass.IsTrait && IsSubtype(currentClass.Name, owner.Name)) || LibraryCode) {
        return;
      }
      throw Error($"'{what}' is private in the trait {DisplayName(owner.Name)}: only the code of the trait sees it", at);
    }
    // a subclass sees everything of its parents (their source is available)
    if (currentClass != null && (currentClass == owner || IsSubclass(currentClass.Name, owner.Name))) {
      return;
    }
    throw Error($"'{what}' is private in {owner.Name}", at);
  }

  // readonly (spec 11.1.4): the class (and its subclasses, as for private) writes the field, everyone else only reads it
  void CheckReadOnlyWrite(FieldInfo field, Node at) {
    if (field.IsReadOnly && !(currentClass != null && (currentClass == field.Owner || IsSubtype(currentClass.Name, field.Owner.Name)))) {
      throw Error($"'{field.Name}' is readonly: only {field.Owner.Name} can change it", at);
    }
  }

  // the code of the collections of the compiler (VecPrelude) uses the private members of the collection traits
  bool LibraryCode => currentFun != null && currentFun.Node.Line >= LibraryLine;

  // a sub-trait reads the private properties of its parent traits but does not change them (spec 11.2)
  void CheckTraitFieldWrite(FieldInfo field, Node at) {
    if (currentClass is { IsTrait: true } && field.Owner.IsTrait && field.Owner != currentClass && field.Visibility == Vis.Private && !LibraryCode) {
      throw Error($"'{field.Name}' belongs to the parent trait {DisplayName(field.Owner.Name)}: a sub-trait reads it and changes it through a function of {DisplayName(field.Owner.Name)}", at);
    }
  }

  // ---------------------------------------------------------------- names, fields, members

  // a field of the current class used by its bare name
  Expr? BareField(string name, Scope scope, Node at, bool raw = false) {
    if (currentClass == null || FindField(currentClass, name, at) is not FieldInfo field) {
      return null;
    }
    if (field.IsStatic) {
      NoteStaticUse(field, at);   // spec 20.12
    }
    if (field.IsCounted && !raw) {
      return CountedFieldRead(BareField(name, scope, at, true)!.Value, field, at);   // the object of the counting block (spec 12.7)
    }
    if (field.IsStatic && field.HasAccessors && !raw) {
      return PropertyGet(new Expr("", field.Owner.Name), field, scope, at);   // a static property by its bare name (spec 11.1.4, 11.1.2)
    }
    if (field.IsStatic) {
      return !raw && IsLockedStatic(field) ? LockedStaticRead(field) : new Expr(field.CName, field.Type);   // written by threads: under its lock (G7)
    }
    if (scope.Find("this") == null) {
      throw Error($"'{name}' is an instance field; a static function has no object", at);
    }
    if (currentClass.IsTrait) {
      return new Expr(TraitFieldCode("self", field), field.Type);
    }
    return new Expr($"self->{field.CName}", field.Type);
  }

  // the object, or a null check (NullPointerException) when it comes from anywhere but this
  string NullChecked(string code, string type) {
    if (code == "self") {
      return code;
    }
    string temp = NewTemp();
    return $"({{ {CType(type)} {temp} = {code}; if ({temp} == NULL || DF_IS_DEAD({temp})) {{ df_raise(&df_desc_NullPointerException, {fn!.NameConst}); {RaiseJump} }} {temp}; }})";
  }

  Expr ObjectField(Expr obj, string name, Node at, bool raw = false) {
    var cls = ObjInfo(obj.Type);
    if (cls.IsException && ExceptionObjectMember(obj, name, at) is Expr exceptionMember) {
      return exceptionMember;
    }
    var field = FindField(cls, name, at) ?? throw Error($"{cls.Name} has no field '{name}'", at);
    if (field.IsStatic) {
      throw Error($"'{name}' is static: write {field.Owner.Name}.{name}", at);
    }
    CheckAccess(field.Visibility, field.Owner, name, at);
    if (cls.IsTrait) {
      var place = new Expr(TraitFieldCode(NullChecked(obj.Code, obj.Type), field), field.Type);
      return field.IsCounted && !raw ? CountedFieldRead(place, field, at) : place;   // a counted property of a trait (spec 12.7)
    }
    var stored = new Expr($"({NullChecked(obj.Code, obj.Type)})->{field.CName}", field.Type);
    return field.IsCounted && !raw ? CountedFieldRead(stored, field, at) : stored;
  }

  Expr StaticField(ClassInfo cls, string name, Node at, Scope? scope = null) {
    var field = FindField(cls, name) ?? throw Error($"{cls.Name} has no member '{name}'", at);
    if (!field.IsStatic) {
      throw Error($"'{name}' is an instance field: it needs an object", at);
    }
    NoteStaticUse(field, at);   // spec 20.12
    if (field.HasAccessors) {
      return PropertyGet(new Expr("", cls.Name), field, scope ?? new Scope(null), at);   // C.count through its R: (spec 11.1.4)
    }
    CheckAccess(field.Visibility, field.Owner, name, at);
    if (field.IsCounted) {
      return CountedFieldRead(new Expr(field.CName, field.Type), field, at);   // its object (spec 12.7)
    }
    return IsLockedStatic(field) ? LockedStaticRead(field) : new Expr(field.CName, field.Type);   // written by threads: under its lock (G7)
  }

  // Conf.pos.x: the owner and the member, which keeps the dot of a field of a group ("pos.x", spec 11.1.4.1)
  static string[] SplitMemberPath(string path, string? member) =>
    member != null && member.Contains('.') && path.EndsWith("." + member) ? new[] { path[..^(member.Length + 1)], member } : path.Split('.');

  // writable fields
  LValueInfo? ClassLValue(Node target, Scope scope) {
    string? path = Path(target);
    string[]? parts = path == null ? null : SplitMemberPath(path, target.Text);
    if (parts is { Length: 2 } && scope.Find(parts[0]) == null && classes.TryGetValue(parts[0], out var named)) {
      var field = FindField(named, parts[1]) ?? throw Error($"{named.Name} has no member '{parts[1]}'", target);
      if (!field.IsStatic) {
        throw Error($"'{parts[1]}' is an instance field: it needs an object", target);
      }
      CheckAccess(field.Visibility, field.Owner, parts[1], target);
      CheckReadOnlyWrite(field, target);
      NoteStaticUse(field, target);   // spec 20.12
      return new LValueInfo(field.CName, field.Type, field.IsConst && !initializing, null, true, field.IsWeak, true);   // a static: written as a field, its old value ends
    }
    var owner = ExprOf(target.Children[0], scope);
    if (!IsClass(owner.Type)) {
      return null;
    }
    if (ReadOnlyParent(owner.Code) is FieldInfo readOnly) {
      throw Error($"'{readOnly.Name}' is a read-only reference: its fields cannot be assigned", target);
    }
    if (ReadOnlyVariable(target.Children[0], scope) is not null) {
      throw Error(LoopVarMessage(target.Children[0].Text, scope, "its fields cannot be assigned")
        ?? $"'{target.Children[0].Text}' is a read-only reference: its fields cannot be assigned", target);
    }
    if (ReadOnlyCounted(target.Children[0], scope) is CountedRefInfo readOnlyCounted) {
      throw Error($"'{readOnlyCounted.Name}' is a read-only counted object (@{readOnlyCounted.Type}): its fields are written through a &@{readOnlyCounted.Type} (spec 12.7)", target);
    }
    var instance = ObjectField(owner, target.Text!, target, true);
    var info = FindField(ObjInfo(owner.Type), target.Text!)!;
    if (info.IsCounted && !countedFieldWrite && IsCountedValueType(info.Type)) {
      return CountedValueFieldPlace(instance.Code, info, target);   // k.hits += 1 on a &@i32 field: its cell (spec 12.7)
    }
    if (info.IsCounted && !countedFieldWrite) {
      throw NotSupported($"This use of the counted field '{info.Name}' (->, &, swap, out arguments)", target);
    }
    if (info.IsWeak && !countedFieldWrite) {
      throw Error($"'{info.Name}' is a weak reference: copy it into a weak variable and use that through enforce (spec 12.7)", target);
    }
    CheckTraitFieldWrite(info, target);
    CheckReadOnlyWrite(info, target);
    if (info.HasAccessors) {
      throw NotSupported($"this kind of write to the property '{info.Name}' (it would skip its W:)", target);
    }
    if (info.IsParentRef) {
      // the reference to the parent: set once, by the constructor
      return initializing ? new LValueInfo(instance.Code, instance.Type, false) : throw Error($"'{target.Text}' is the reference to the parent: only the constructor sets it", target);
    }
    return new LValueInfo(instance.Code, instance.Type, info.IsConst && !initializing, null, true, info.IsWeak);
  }

  // ---------------------------------------------------------------- calls

  // the functions named 'name' visible from a class: its own, then those of its parents that it does not replace
  List<FunSig> LookupMethods(ClassInfo cls, string name) {
    var result = new List<FunSig>();
    void AddFrom(ClassInfo owner) {
      if (!funs.TryGetValue(owner.Name + "." + name, out var list)) {
        return;
      }
      foreach (var f in list) {
        // the same function in two traits stays twice: it is ambiguous unless a class function replaces both
        if (!result.Any(existing => ParamTypes(existing).SequenceEqual(ParamTypes(f))
            && !(existing.Class!.IsTrait && f.Class!.IsTrait && existing.Class != f.Class && !cls.IsTrait))) {
          result.Add(f);
        }
      }
    }
    if (cls.IsTrait) {
      for (var t = cls; t != null; t = t.Super) {
        AddFrom(t);
      }
      return result;
    }
    for (var c = cls; c != null; c = c.Parent) {
      AddFrom(c);
    }
    // the functions of the traits it implements: a class function with the same signature replaces them
    foreach (var trait in AllTraits(cls)) {
      AddFrom(trait);
    }
    return result;
  }

  List<string> ArgCodes(FunSig f, List<Node> args, Scope scope, Node at, out string prefix) {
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
    return ArgsInOrder(given, codes, out prefix);
  }

  // &T x gets the address of a variable, or of a temporary holding the value; &T x gets the address of a variable, a field or an
  // array item, written &x in the call
  string ReferenceArg(ParamSig param, Node arg, Scope scope) {
    if (param.Ref == 2) {
      if (arg.Kind is "CountedOf" or "WeakOf") {
        throw Error($"'{param.Name}' is a & parameter: remove the {(arg.Kind == "CountedOf" ? "@" : "%")} (spec 13.1)", arg);
      }
      if (arg.Kind != "WritableAddressOf") {
        throw Error($"'{param.Name}' is written by the function: give it a variable, a field or an item (spec 13.1)", arg);
      }
      return WritableAddress(arg.Children[0], scope, param.Type, arg);
    }
    if (arg.Kind == "WritableAddressOf") {
      throw Error($"'{param.Name}' is a read-only reference: remove the &", arg);
    }
    var value = ExprOf(arg, scope, param.Type);
    string code = Convert(value, param.Type, arg);
    if (param.Type == "string") {
      code = StrRead(new Expr(code, "string", FreshCode(value, code) == "true" && !IsStaticStr(code)));
    }
    if (arg.Kind == "Name" && value.Type == param.Type && scope.Find(arg.Text!) is VarInfo variable) {
      ReadCheck(variable, arg.Text!, arg);
      return "&" + variable.CName;
    }
    return $"((const {CType(param.Type)}[1]){{ {code} }})";
  }

  // the C address of what &x names; the type must be the one of the parameter
  string WritableAddress(Node target, Scope scope, string type, Node at) {
    if (target.Kind is not ("Name" or "Member" or "Index")) {
      throw Error("& needs a variable, a field or an item of an arr, a vec, a list or a map", at);
    }
    if (target.Kind == "Index") {
      var obj = ExprOf(target.Children[0], scope);
      if (target.Children[0].Kind != "GenericRef" && LentItemAddress(obj, target, scope, type, at) is string lentItem) {
        return lentItem;   // f(&l[0]), f(&m["a"]): the collection is frozen for the call (spec 6.4, 13.1)
      }
      if (!IsArr(obj.Type) || target.Children[0].Kind == "GenericRef") {
        throw Error("& needs a variable, a field or an item of an arr, a vec, a list or a map", at);
      }
      if (ArrElem(obj.Type) != type) {
        throw Error($"the parameter is a {type}, not a {ArrElem(obj.Type)}", at);
      }
      var index = ExprOf(target.Children[1], scope, "u64");
      string array = NewTemp();
      string position = NewTemp();
      return $"({{ {CType(obj.Type)} {array} = {obj.Code}; df_uns {position} = {IndexValue(index, target)}; "
        + $"if (!df_idx_ok({array}.len, {position}, {fn!.NameConst})) {RaiseJump} {BufferLockCheck(array)}&{array}.p[{position}]; }})";
    }
    if (target is { Kind: "Name", Text: "this" }) {
      throw Error("&this is not allowed: the function could replace the object while its method runs; pass the fields that change", at);
    }
    if (target.Kind == "Name" && scope.Find(target.Text!) is VarInfo cellVar && IsCountedValueVar(cellVar) && cellVar.IsWritable) {
      // &rw of a &@T value: only inside enforce rw, which holds the lock for the whole call (spec 12.7)
      if (!heldLocks.Contains(cellVar.CName)) {
        throw Error($"'{target.Text}' is a counted value: it can be passed with & only inside an enforce statement, enforce {target.Text} {{ ... }}, which holds its lock for the call (spec 12.7)", at);
      }
      if (IsNullable(cellVar.Type)) {
        throw NotSupported("& of a read/write counted nullable value (&@T?)", at);
      }
      if (cellVar.Type != type) {
        throw Error($"the parameter is a {DisplayName(type)}, not a {DisplayName(cellVar.Type)}", at);
      }
      return $"&{CountedValuePlace(cellVar, target).Code}";
    }
    CheckNotWritableBorrowOfCounted(target, scope, at);
    var lvalue = LValue(target, scope);
    if (lvalue.IsConst) {
      throw Error($"'{target.Text}' is const and cannot be passed as &", at);
    }
    if (IsClass(type)) {
      // the function can replace the object (spec 13.1): what it names must own its object, or be a & parameter that does it for its caller
      if (ReadOnlyVariable(target, scope) is not null) {
        throw Error($"'{target.Text}' is a read-only reference: it cannot be passed as &", at);
      }
      if (lvalue.Variable is VarInfo holder && !holder.Own && !holder.RefSlot) {
        throw Error($"'{target.Text}' only borrows its object: & needs the variable that owns it, a field, or a & parameter (spec 13.1)", at);
      }
    }
    if (lvalue.Type != type) {
      throw Error($"the parameter is a {type}, but '{target.Text}' is a {lvalue.Type}", at);
    }
    if (IsArr(type) && !LibraryCode && lvalue.Variable is VarInfo arrHolder && !arrHolder.OwnsArray && !arrHolder.RefSlot) {
      // the function can replace the array and end the old one (spec 13.1, 6.8.1): only its owner hands it out
      throw Error($"'{target.Text}' only borrows its array: & needs the variable that owns it, a field, or a & parameter (spec 13.1)", at);
    }
    MarkAssigned(lvalue.Variable);
    if (type == "string" && lvalue.Variable?.OwnFlag is string flag) {
      // the function can replace the string and end the old one (spec 13.1): a variable that borrows its string takes a copy of its own first
      return $"({{ if (!{flag}) {{ {lvalue.Code} = df_str_own({lvalue.Code}, false); {flag} = true; }} &{lvalue.Code}; }})";
    }
    return "&" + lvalue.Code;
  }

  // a counted or weak argument takes the marker of its parameter (spec 13.1): x is @x, &@x, %x or &%x; a marker written at the call must
  // match. ->x gives the caller's usage; a new object, a result and null need no marker. Returns the argument without the &
  Node CallMarker(Node arg, string marker, bool writable, string what, Scope scope) {
    string kind = marker == "@" ? "CountedOf" : "WeakOf";
    string wanted = (writable ? "&" : "") + marker;
    if (arg.Kind == "WritableAddressOf" && arg.Children[0].Kind is "CountedOf" or "WeakOf") {
      var inner = arg.Children[0];
      if (inner.Kind != kind) {
        throw Error($"{what} takes {wanted}: write {Shown(inner.Children[0])} without a marker, or {wanted}{Shown(inner.Children[0])} (spec 13.1)", arg);
      }
      if (!writable) {
        throw Error($"{what} is read-only: write {Shown(inner.Children[0])} without a marker, or {marker}{Shown(inner.Children[0])} (spec 13.1)", arg);
      }
      return inner;
    }
    if (arg.Kind is "CountedOf" or "WeakOf") {
      if (arg.Kind != kind || writable) {
        throw Error($"{what} takes {wanted}: write {Shown(arg.Children[0])} without a marker, or {wanted}{Shown(arg.Children[0])} (spec 13.1)", arg);
      }
      return arg;
    }
    if (IsBarePlace(arg)) {
      return Synthetic(kind, arg).Add(arg);   // f(x): the marker of the parameter (spec 13.1)
    }
    return arg;   // null, ->x, a new object, a result
  }

  static string Shown(Node node) => node.Kind switch {
    "Name" => node.Text ?? "x",
    "Member" when node.Children.Count > 0 => Shown(node.Children[0]) + "." + node.Text,
    "Index" when node.Children.Count > 0 => Shown(node.Children[0]) + "[...]",
    _ => "x"
  };

  // one argument: an object given to a parameter written ->T moves (the call writes ->x); the others only borrow
  string ArgCode(ParamSig param, Node arg, Scope scope, FunSig? callee = null, int position = -1) {
    if (callee != null && arg != param.Default) {
      CheckTaskArgument(callee, param, arg, scope);   // a Task<...> parameter (spec 20.9, CodeGen.Tasks.cs)
    }
    if (callee != null && arg != param.Default && BuiltinIndexArg(callee, param, arg, scope) is string indexCode) {
      return indexCode;   // v.removeAt(-1): outside, as v[-1] (spec 6.6)
    }
    if (arg.Kind == "OutArg") {
      MarkAssigned(scope.Find(arg.Text!));   // the native fills it
      arg = OutArgument(param, arg);   // =res: the native writes the named result (spec 22)
    }
    var implied = ImpliedWritable(param, arg);   // f(x) to a &T parameter is f(&x) (spec 13.1)
    if (!ReferenceEquals(implied, arg) && !LibraryCode) {
      CheckLateWrite(implied, arg);   // the lends of the statements before did not see this & (CodeGen.Lends.cs)
    }
    arg = implied;
    if (arg.Kind == "WritableAddressOf" && arg.Children.Count > 0 && arg.Children[0].Kind is not ("CountedOf" or "WeakOf")) {
      CheckUnrestrictedWrite(arg.Children[0], scope);   // f(&field) can change the object (spec 1.6.2)
    }
    if (param.Pointer != 0) {
      return StructPointerArg(param, arg, scope);   // f(*v), f(&*v) (spec 11.1.5.6)
    }
    if (IsHandle(param.Type)) {
      return HandleArgCode(param, arg, scope);   // lent, taken with ->, or freed with [~T name] (spec 22)
    }
    if (setOwnedTypes > 0 && callee?.Node.Line >= LibraryLine && LibrarySetArg(param, arg, scope, callee) is string librarySetArg) {
      return librarySetArg;   // s.add((1, "a")): a new value for the call; the collection keeps its own copy (spec 11.3.6.1)
    }
    if (setOwnedTypes > 0 && callee?.Node.Line < LibraryLine && SetOwnedArgCode(param, arg, scope) is string setArg) {
      return setArg;   // lent, or taken with -> (spec 11.3.6.1)
    }
    if (callee?.IsExtern == true && IsPointer(param.Type) && !IsWritablePointer(param.Type) && PointedType(param.Type) is "char" or "u8" or "i8"
        && TryExprType(arg, scope) is "string") {
      // a string given to *char of a native: its C text (UTF-8 ended by a 0), alive until the end of the statement (spec 22)
      var text = ExprOf(arg, scope, "string");
      string keep = NewTemp();
      string view = NewTemp();
      string elem = CType(PointedType(param.Type));
      return $"({{ char* {keep} = NULL; df_sv {view} = df_view_keep({StrRead(text)}, &{keep}); if ({keep}) {{ df_tmpf({keep}, free); }} "
        + $"({CType(param.Type)}){{ ({elem}*){view}.p, ({elem}*){view}.p, -1, NULL }}; }})";
    }
    if (BoxInner(param.Type) != null) {
      if (!param.IsGift) {
        return LookupBox(arg, param.Type, scope);   // pack.has(first): compared, not kept
      }
      arg = CallMarker(arg, "@", writableBoxes.Contains(param.Type), "the item", scope);   // pack.add(@first), team.add(&@p)
      arg = BoxCall(arg, param.Type);   // a new box takes a usage (spec 12.7)
    }
    bool boxed = arg.Kind == "Boxed";
    if (boxed) {
      arg = arg.Children[0];
    }
    if (IsCountedType(param.Type)) {
      if (!boxed) {
        arg = CallMarker(arg, "@", param.IsWritable, $"'{param.Name}'", scope);
      }
      return CountedArg(arg, CountedBase(param.Type), scope, param.IsWritable);   // @T name, &@T name (spec 12.7)
    }
    if (IsWeakType(param.Type)) {
      arg = CallMarker(arg, "%", param.IsWritable, $"'{param.Name}'", scope);
      return WeakValue(arg, scope, param.Type[1..], arg, param.IsWritable);   // %T name: one more weak reference for the call (spec 12.7)
    }
    if (IsClass(param.Type) && CountedRef(arg.Kind == "WritableAddressOf" ? arg.Children[0] : arg, scope) is CountedRefInfo counted) {
      throw arg.Kind == "WritableAddressOf"
        ? Error($"'{counted.Name}' is counted and cannot be lent to the writable '{param.Name}': a counted object is written through a &@{counted.Type} parameter (spec 12.7)", arg)
        : Error($"'{counted.Name}' is counted and cannot be borrowed: the parameter '{param.Name}' takes a counted object only if declared @{counted.Type} {param.Name} (spec 12.7)", arg);
    }
    if (param.IsGift && arg.Kind == "Gift" && CountedRef(arg.Children[0], scope) is CountedRefInfo given) {
      throw PlainGiftOfCounted(given, arg.Children[0], arg);   // a ->T parameter receives a plain owned object (spec 12.7)
    }
    if (IsFunType(param.Type)) {
      return FnArg(param, arg, scope);   // spec 13.3
    }
    if (param.Type == "string?") {
      if (IsByPointer(param) && param.Ref == 2) {
        // &string? s: the callee can give the caller's variable another text, or null (spec 7.1, 13.1)
        if (arg.Kind != "WritableAddressOf") {
          throw Error($"'{param.Name}' can change the string?: give it a variable, a field or an item (spec 13.1)", arg);
        }
        return ReferenceArg(param, arg, scope);
      }
      if (param.IsGift) {
        // ->string? s: the callee owns the text; ->x moves it out of x (left null), a new text is given as it is (spec 7.1, 13.1)
        if (arg.Kind == "Gift" && arg.Children[0] is { Kind: "Name" } givenName && scope.Find(givenName.Text!) is VarInfo { Type: "string?" } givenVar) {
          if (givenVar.IsParam && !givenVar.Own) {
            throw Error($"'{givenName.Text}' is a parameter: it only borrows its string?, ->{givenName.Text} cannot take it", arg);
          }
          pendingMoves.Add((givenVar, $"moved away with ->{givenName.Text}"));
          string moved = NewTemp();
          return $"({{ df_opt_string {moved} = {givenVar.CName}; {givenVar.CName} = (df_opt_string){{0}}; {moved}; }})";
        }
        var givenText = ExprOf(arg, scope, param.Type);
        if (!givenText.Fresh && givenText.Type != "null" && arg.Kind is not ("Literal" or "String" or "Interp")) {
          throw Error($"'{param.Name}' takes the string?: write ->{(arg.Kind == "Name" ? arg.Text : "x")}, or give a new text (spec 7.1)", arg);
        }
        return OptStrOwned(givenText, arg);
      }
      if (arg.Kind is "Gift" or "WritableAddressOf") {
        throw Error($"'{param.Name}' borrows the string?: remove the {(arg.Kind == "Gift" ? "->" : "&")}", arg);
      }
      return OptStrBorrowed(ExprOf(arg, scope, param.Type), arg);
    }
    if (IsByPointer(param)) {
      return ReferenceArg(param, arg, scope);
    }
    if (param.Ref == 2 && IsClass(param.Type)) {
      // &Parent name as parent: the object pointer; the call still writes &o
      if (arg.Kind != "WritableAddressOf") {
        throw Error($"'{param.Name}' is a writable borrow: give it a variable, a field or an item that holds the object (spec 13.1)", arg);
      }
      arg = arg.Children[0];
      CheckNotWritableBorrowOfCounted(arg, scope, arg);
      if (ReadOnlyVariable(arg, scope) is not null) {
        throw Error($"'{arg.Text}' is a read-only reference: it cannot be passed as &", arg);
      }
    } else if (arg.Kind == "WritableAddressOf") {
      throw Error($"'{param.Name}' is not a & parameter: remove the &", arg);
    }
    if (IsArr(param.Type) && !LibraryCode) {
      // spec 6.8.1: ->arr<T> p takes the array (->a, a new array, a!, or a silent copy of plain items), arr<T> p borrows it
      if (param.IsGift && !GivesOwnArray(arg)) {
        if (!HasPlainItems(param.Type)) {
          throw Error($"'{param.Name}' takes ownership of the array: write ->{arg.Text ?? "a"} to move it, or {arg.Text ?? "a"}! to give a copy", arg);
        }
        var copied = ExprOf(arg, scope, param.Type);
        return $"{ArrCloneHelper(param.Type, arg)}({Convert(copied, param.Type, arg)})";
      }
      if (!param.IsGift && arg.Kind == "Gift") {
        throw Error($"'{param.Name}' only borrows the array: remove the ->", arg);
      }
    }
    if (StructHoldsObjects(param.Type) && !LibraryCode) {
      return StructArg(param, arg, scope);   // spec 11.1.5.3
    }
    if (param.IsTupleGift && !LibraryCode && callee != null && callee.Node.Line >= LibraryLine) {
      // a collection takes the tuple (v.add(t), m.add(k, t)): a new tuple as it is, any other one copied with its objects and arrays (spec 3.2)
      var givenTuple = ExprOf(arg, scope, param.Type);
      return TupleItemAs(givenTuple, arg, param.Type, Convert(givenTuple, param.Type, arg));
    }
    if (param.IsImplicitGift && arg.Kind is "Name" or "Member" or "Index" && arg is not { Kind: "Name", Text: "this" }) {
      // Ken(rex) for a plain primary parameter used as a field: rex is given as with ->rex, and cannot be used afterwards (spec 11.1.1)
      if (arg.Kind == "Name" && scope.Find(arg.Text!) is VarInfo givenVar) {
        pendingMoves.Add((givenVar, param.GivenTo!));
      }
      arg = Synthetic("Gift", arg).Add(arg);
    }
    // a weak parameter takes any existing object, also another weak reference (spec 12)
    var value = ExprOf(arg, scope, param.Type);
    if (param.Type == "string") {
      string converted = Convert(value, param.Type, arg);
      return param.IsGift ? StrOwnedAs(value, "string", converted) : StrRead(new Expr(converted, "string", FreshCode(value, converted) == "true" && !IsStaticStr(converted)));
    }
    if (IsClass(param.Type)) {
      if (param.IsGift && !value.Fresh && value.Type != "null" && LibraryCode) {
        cloneUsed = true;
        return CloneValue(Convert(value, param.Type, arg), param.Type, arg);   // the copying paths of the library (s.add(other)): a clone goes in
      }
      if (param.IsGift && !value.Fresh && value.Type != "null") {
        throw Error($"'{param.Name}' takes ownership of the object: write ->x", arg);
      }
      if (!param.IsGift && arg.Kind == "Gift") {
        throw Error($"'{param.Name}' only borrows the object: remove the ->", arg);
      }
      if (!param.IsGift) {
        value = TempObject(value);   // f(Dog("a")): the new object is borrowed by the call and ends with the statement
      }
    }
    if (!param.IsGift) {
      value = TempTuple(value, arg);   // g(f()): a borrowed tuple copies what it keeps, so its arrays end with the statement (spec 6.8.1)
    }
    if (TempArrayArg(param, arg, callee, position)) {
      // f([Dog("a")]): a new array lent to the call ends with the statement, as a new object does (spec 6.8.1, 12)
      return TempBoxCode(param.Type, Convert(value, param.Type, arg), $"{ArrDropHelper(param.Type)}(*t);");
    }
    if (!param.IsGift && !LibraryCode && arg.Kind == "Tuple" && TupleHoldsArrays(param.Type)) {
      // g((Dog("a"), 1)): the new parts of a tuple lent to the call end with the statement (spec 3.2)
      // (also inside a tuple literal nested in it: ((Dog("a"), 1), 2))
      var drops = new List<(string Path, string Drop)>();
      NewKeyParts(arg, param.Type, "(*t)", "", drops, scope, false);
      string converted = Convert(value, param.Type, arg);
      return drops.Count == 0 ? converted : TempBoxCode(param.Type, converted, string.Concat(drops.Select(d => d.Drop)),
        "_a" + System.Text.RegularExpressions.Regex.Replace(string.Join("_", drops.Select(d => d.Path)), @"[^A-Za-z0-9_]", "_"));
    }
    return Convert(value, param.Type, arg);
  }

  // cls.name(args): a static function (receiver null) or a function of an object
  // direct: no virtual dispatch (parent.name())
  Expr MethodCall(ClassInfo cls, string name, string? receiver, bool direct, List<Node> args, Scope scope, Node at, List<Node>? typeArgs = null) {
    if ((typeArgs is { Count: > 0 } || LookupMethods(cls, name).Count == 0) && GenericMethodCallName(cls, name, typeArgs ?? new List<Node>(), args, scope, at) is string copyName) {
      name = copyName;   // a generic method: its copy for these types (spec 11.3.1)
    }
    CheckCountedItemsMember(cls, name, at);
    var all = LookupMethods(cls, name);
    if (all.Count == 0) {
      if (name == "readAsync" && !TasksMode && cls.Name is "FileStream" or "ConsoleStream" or "Stream") {
        throw Error("readAsync gives a promise, which only a wait takes: it needs import Root.Tasks (stdlib 6.8.5, spec 20.18)", at);
      }
      throw Error($"{DisplayName(cls.Name)} has no function '{name}'", at);
    }
    var candidates = all.Where(f => f.IsStatic == (receiver == null)).ToList();
    if (candidates.Count == 0) {
      throw Error(receiver == null
        ? $"'{name}' is an instance function: it needs an object"
        : $"'{name}' is static: write {cls.Name}.{name}(...)", at);
    }
    var chosen = ResolveOverload(candidates, args, scope, at);
    if (receiver != null) {
      CheckUnrestrictedCall(chosen, name, receiver, at);   // inside an unrestricted method (spec 1.6.2)
    }
    CheckParentAccess(chosen, receiver, name, at);
    var codes = ArgCodes(chosen, args, scope, at, out string prefix);
    string call;
    if (receiver != null && !LibraryCode && ReceiverOf(at) is Node receiverNode && HasEffects(receiverNode) && args.Any(arg => !IsLiteralNode(arg))) {
      // make(1).f(g()): the object first (spec 2.5)
      string heldReceiver = NewTemp();
      prefix = $"__auto_type {heldReceiver} = {receiver}; {prefix}";
      receiver = heldReceiver;
    }
    if (receiver == null) {
      call = $"{chosen.CName}({string.Join(", ", codes)})";
    } else {
      string self = NullChecked(receiver, cls.Name);
      string declarer = CType(chosen.Class!.Name);
      bool virtualCall = !direct && chosen.Root.GroupSize > 0;
      if (chosen.Class!.IsTrait) {
        // a function of a trait: the class of the object says which function answers
        string temp = NewTemp();
        var paramTypes = new List<string> { "void*" };
        paramTypes.AddRange(chosen.Params.Select(param => ParamCType(param)));
        codes.Insert(0, temp);
        call = $"({{ void* {temp} = (void*)({self}); (({RetCType(chosen)}(*)({string.Join(", ", paramTypes)}))"
          + $"(df_impl_of({temp}, &{chosen.Class.TraitSymbol})->methods[{chosen.TSlot}]))({string.Join(", ", codes)}); }})";
        // the trait function and its implementations are one group (same name and parameters): they fail together
        return ArgsFirst(new Expr(UserCallCode(chosen, call), chosen.Ret, IsClass(chosen.Ret) && chosen.ReturnsOwned), prefix);
      }
      if (!virtualCall) {
        codes.Insert(0, $"(({declarer}){self})");
        call = $"{chosen.CName}({string.Join(", ", codes)})";
      } else {
        string temp = NewTemp();
        var paramTypes = new List<string> { CType(chosen.Class!.Name) };
        paramTypes.AddRange(chosen.Params.Select(param => ParamCType(param)));
        codes.Insert(0, $"(({declarer}){temp})");
        call = $"({{ {CType(cls.Name)} {temp} = {self}; (({RetCType(chosen)}(*)({string.Join(", ", paramTypes)}))({temp}->cls->vtable[{chosen.Slot}]))({string.Join(", ", codes)}); }})";
      }
    }
    var result = ArgsFirst(new Expr(UserCallCode(chosen, call), chosen.Ret, IsClass(chosen.Ret) && chosen.ReturnsOwned), prefix);
    return BoxInner(chosen.Ret) != null && result.Fresh ? UnboxTaken(result) : UnboxTupleResult(result);   // pack.replace(i, x) gives the usage of the old item
  }

  // x.name(args) on an object, or name(args) inside a method
  Expr? ObjectCall(Expr receiver, string name, List<Node> args, Scope scope, Node at) {
    if (!IsClass(receiver.Type)) {
      return null;
    }
    if (!LibraryCode && IsMap(receiver.Type) && IsFunType(MapValue(receiver.Type)) && name is "has" or "remove" or "removeAll" or "keyOf") {
      throw Error($"function values are not compared: {name} needs values that have == (spec 13.3.2)", at);
    }
    return MethodCall(ObjInfo(receiver.Type), name, TempObject(receiver).Code, false, args, scope, at);   // make().bark()
  }

  // name(args) written inside a class: a function of this class (or a parent), before free functions
  Expr? BareMethodCall(string name, List<Node> args, Scope scope, Node at) {
    if (currentStruct != null && genericMethods.TryGetValue((currentStruct.Name, name), out var genericTemplate)) {
      // tagged(x) inside a method of the struct: a generic method of the struct (spec 11.3.1.1), static or not as the template is
      bool isStaticTemplate = ModsOf(genericTemplate.Node).Contains("static");
      if (isStaticTemplate) {
        return StructStaticCall(currentStruct, name, args, scope, at);
      }
      if (scope.Find("this") == null) {
        throw Error($"'{name}' is a method: a static function has no struct to call it on", at);
      }
      return StructMethodCall(Synthetic("Member", at, name).Add(Synthetic("Name", at, "this")), args, scope, at);
    }
    if (currentStruct != null && funs.TryGetValue(currentStruct.Name + "." + name, out var structFuns)) {
      // len() inside a method of a struct: this.len(), or a static function of the struct (spec 11.1.5.2)
      var chosen = ResolveOverload(structFuns, args, scope, at);
      if (chosen.IsStatic) {
        return StructStaticCall(currentStruct, name, args, scope, at);
      }
      if (scope.Find("this") == null) {
        throw Error($"'{name}' is a method: a static function has no struct to call it on", at);
      }
      return StructMethodCall(Synthetic("Member", at, name).Add(Synthetic("Name", at, "this")), args, scope, at);
    }
    if (currentClass == null) {
      return null;
    }
    var found = LookupMethods(currentClass, name);
    if (found.Count == 0 && GenericMethodOf(currentClass, name) != null && scope.Find("this") != null) {
      // addSize(1) inside the class: this.addSize(1), a generic method (spec 11.3.1)
      return ObjectCall(ExprOf(Synthetic("Name", at, "this"), scope), name, args, scope, at);
    }
    if (found.Count == 0) {
      return null;
    }
    bool hasThis = scope.Find("this") != null;
    bool staticOnly = !hasThis || found.All(f => f.IsStatic);
    if (!staticOnly && found.Any(f => f.IsStatic)) {
      // mixed: pick among all, then use the right form
      var chosen = ResolveOverload(found, args, scope, at);
      return chosen.IsStatic
        ? MethodCall(currentClass, name, null, false, args, scope, at)
        : MethodCall(currentClass, name, "self", false, args, scope, at);
    }
    return staticOnly
      ? MethodCall(currentClass, name, null, false, args, scope, at)
      : MethodCall(currentClass, name, "self", false, args, scope, at);
  }

  // Foo.create(args)
  Expr? StaticCall(string path, List<Node> args, Scope scope, Node at) {
    string[] parts = path.Split('.');
    if (parts.Length != 2 || !classes.TryGetValue(parts[0], out var cls)) {
      return null;
    }
    return MethodCall(cls, parts[1], null, false, args, scope, at);
  }

  // parent.name(args): the parent's version, not the override
  Expr ParentCall(string name, List<Node> args, Scope scope, Node at) {
    if (currentClass?.Parent == null || scope.Find("this") == null) {
      throw Error("'parent' needs an object of a class with a parent class", at);
    }
    // a trait method with executeBefore / executeAfter: the parent's implementation, without running the blocks again (spec 11.2)
    if (AllTraits(currentClass.Parent).FirstOrDefault(trait => trait.Hooked.Contains(name)) is ClassInfo hooked) {
      name = ImplPrefix + name;
      if (LookupMethods(currentClass.Parent, name).All(f => f.Class!.IsTrait)) {
        return TraitDirectCall(hooked, name, args, scope, at);   // the parent uses the default body of the trait
      }
    }
    return MethodCall(currentClass.Parent, name, "self", true, args, scope, at);
  }

  // ---------------------------------------------------------------- type checks: x is Circle c

  Expr IsExpr(Node n, Scope scope) {
    if (n.Text != null) {
      throw Error("'is Type name' can only be used as the condition of an 'if'", n);
    }
    // a value that is not an object (the other of equals when T is a number): the answer is known now
    var peek = ExprOf(n.Children[0], scope);
    if (IsSetValue(peek.Type)) {
      return new Expr($"(({peek.Code}).tag == {SetMemberTag(peek.Type, n.Children[1], n)}u)", "bool");   // k is i32 (spec 11.3.6.1)
    }
    if (!IsClass(peek.Type) && peek.Type != "Exception") {
      return new Expr(peek.Type == ResolveType(n.Children[1]) ? "true" : "false", "bool");
    }
    var (subject, target) = IsParts(n, scope);
    return new Expr(IsTest(subject.Code, target, subject.Type, n), "bool");
  }

  string IsTest(string subject, ClassInfo target, string subjectType, Node at) {
    if (subjectType == "Exception") {
      // the exception held by a catch: its descriptor chain, or the silent flag
      if (target.IsTrait) {
        // SilentException: the flag of the record; a trait of the program: the class of an exception object (spec 15.1)
        return target.Name == "SilentException" ? $"(({subject})->descriptor->silent)" : $"(({subject})->cls != NULL && df_has_trait({subject}, &{target.TraitSymbol}))";
      }
      return target.IsException ? $"df_exc_is({subject}, {ExceptionIdCode(customExceptionIds[target.Name])})" : throw Error($"{target.Name} is not an exception class", at);
    }
    return target.IsTrait
      ? $"df_has_trait({subject}, &{target.TraitSymbol})"
      : $"df_is({subject}, &{target.Descriptor})";
  }

  (Expr Subject, ClassInfo Target) IsParts(Node n, Scope scope) {
    var subject = ExprOf(n.Children[0], scope);
    return (subject, IsTarget(n, subject.Type));
  }

  // the class or trait named after 'is', for a subject of this type
  ClassInfo IsTarget(Node n, string subjectType) {
    var subject = new Expr("", subjectType);
    if (!IsClass(subject.Type) && subject.Type != "Exception") {
      throw Error($"'is' needs an object, not {subject.Type}", n);
    }
    string targetName = n.Children[1].Kind is "Type" or "ResolvedType" ? n.Children[1].Text! : "";
    if (n.Children[1] is { Kind: "Type", Children.Count: > 0 } generic && genericClasses.ContainsKey(targetName)) {
      targetName = ResolveType(generic);   // x is Stack<i32> s: the copy of the generic class or trait for those arguments (F6, spec 11.3)
    }
    if (!classes.TryGetValue(targetName, out var target) && !traits.TryGetValue(targetName, out target)) {
      throw Error($"'is' needs a class or trait name, not '{targetName}'", n);
    }
    if (!quietIs && currentGenericT == null && subject.Type != "Exception" && IsSubtype(subject.Type, target.Name)) {
      Warn($"{subject.Type} is always a {target.Name}: the check is upward", n, 2);
    }
    return target;
  }

  // if x is Circle c { }: c is the object as a Circle inside the block. When x is counted (@T, &@T, or a weak reference inside its
  // enforce) c keeps its marker: Usage is the declaration of c as a counted variable with a usage of its own, put first in the block, so
  // it is released on every way out of it (spec 12.7)
  (string Condition, Scope BlockScope, Node? Usage) IsBinding(Node n, Scope scope) {
    if (TaskIsBinding(n, scope) is { } taskBinding) {
      return (taskBinding.Condition, taskBinding.BlockScope, null);   // if t is Task<MyTask> mt { } (spec 20.9)
    }
    if (!LibraryCode && CountedRef(n.Children[0], scope) is CountedRefInfo counted) {
      return CountedIsBinding(n, counted, scope);
    }
    if (!LibraryCode && WeakRef(n.Children[0], scope) is CountedRefInfo weak) {
      return WeakIsBinding(n, weak, scope);
    }
    if (ExprOf(n.Children[0], scope) is { } setSubject && IsSetValue(setSubject.Type)) {
      var (setCondition, setScope) = SetIsBinding(n, setSubject, scope);   // if k is i32 i { } (spec 11.3.6.1)
      return (setCondition, setScope, null);
    }
    var (condition, inner) = PlainIsBinding(n, scope);
    return (condition, inner, null);
  }

  (string Condition, Scope BlockScope, Node? Usage) CountedIsBinding(Node n, CountedRefInfo counted, Scope scope) {
    var (subject, target) = IsParts(n, scope);
    CheckNotShadowing(n.Text!, scope, n);
    string block = NewTemp();
    fn!.Decls.Append($"  df_rc* {block} = NULL;\n");
    string held = NewTemp();
    string obj = NewTemp();
    string condition = $"({{ df_rc* {held} = {counted.Code}; {CType(subject.Type)} {obj} = DF_RC_OBJ({CType(subject.Type)}, {held}); "
      + $"bool ok_{obj} = {IsTest(obj, target, subject.Type, n)}; {block} = ok_{obj} ? {held} : NULL; ok_{obj}; }})";
    var use = Synthetic("Decl", n, n.Text).Add(Synthetic("Type", n, target.Name)).Add(Synthetic("Counted", n))
      .Add(Synthetic("Init", n).Add(Synthetic("CValue", n, $"df_rc_use({block})").Add(Synthetic("Type", n, "@" + target.Name))));
    if (IsWritableRef(counted)) {
      use.Add(Synthetic("ReadWrite", n));   // from a &@T: a read/write usage (spec 12.7)
    }
    return (condition, scope, use);
  }

  // if w is Dog d { } with a weak w: d is a new weak reference, %Dog (or &%Dog from a &%T); the check needs the object alive (spec 12.7)
  (string Condition, Scope BlockScope, Node? Usage) WeakIsBinding(Node n, CountedRefInfo weak, Scope scope) {
    var target = IsTarget(n, weak.Type);
    CheckNotShadowing(n.Text!, scope, n);
    string block = NewTemp();
    fn!.Decls.Append($"  df_rc* {block} = NULL;\n");
    string held = NewTemp();
    string obj = NewTemp();
    // the object is read under a usage of its own (df_rc_upgrade), so a last user that lets go meanwhile cannot end it during the test
    string condition = $"({{ df_rc* {held} = {weak.Code}; bool up_{obj} = df_rc_upgrade({held}); {CType(weak.Type)} {obj} = up_{obj} ? DF_RC_OBJ({CType(weak.Type)}, {held}) : NULL; "
      + $"bool ok_{obj} = up_{obj} && {IsTest(obj, target, weak.Type, n)}; if (up_{obj}) {{ df_rc_release({held}); }} {block} = ok_{obj} ? {held} : NULL; ok_{obj}; }})";
    var use = Synthetic("Decl", n, n.Text).Add(Synthetic("Type", n, target.Name)).Add(Synthetic("Weak", n))
      .Add(Synthetic("WeakInit", n).Add(Synthetic("CValue", n, $"df_rc_weak({block})").Add(Synthetic("Type", n, target.Name))));
    if (IsWritableRef(weak)) {
      use.Add(Synthetic("ReadWrite", n));   // from a &%T: &%T (spec 12.7)
    }
    return (condition, scope, use);
  }

  // the block of an if with a counted binding: the declaration of the binding first, then the statements
  Node WithUsage(Node body, Node? usage) {
    if (usage == null) {
      return body;
    }
    var wrapped = Synthetic("Block", body).Add(usage);
    if (body.Kind == "Block") {
      wrapped.Children.AddRange(body.Children);
    } else {
      wrapped.Add(body);
    }
    return wrapped;
  }

  (string Condition, Scope BlockScope) PlainIsBinding(Node n, Scope scope) {
    var (subject, target) = IsParts(n, scope);
    CheckNotShadowing(n.Text!, scope, n);
    tempCounter++;
    string cname = $"v_{n.Text}_{tempCounter}";
    fn!.Decls.Append($"  {CType(target.Name)} {cname} = NULL;\n");
    string temp = NewTemp();
    string condition = $"({{ {CType(subject.Type)} {temp} = {subject.Code}; bool ok_{temp} = {IsTest(temp, target, subject.Type, n)}; "
      + $"if (ok_{temp}) {{ {cname} = ({CType(target.Name)}){temp}; }} ok_{temp}; }})";
    var inner = new Scope(scope);
    inner.Vars[n.Text!] = new VarInfo(target.Name, cname, false);
    return (condition, inner);
  }

  // ---------------------------------------------------------------- tables, printing

  // descriptors, virtual tables and the printing function of every class (after the prototypes)
  void EmitClassTables() {
    EmitTraitTables();
    EmitExceptionDescriptors();
    EmitEqualsTables();
    foreach (var cls in classOrder.Where(cls => !cls.IsImported)) {   // a class of a compiled library: its record is in the library
      // the tree of a map is a C struct: a map prints through MapStrFunction
      var all = AllInstanceFields(cls).Where(field => !field.Hidden && !((IsMap(cls.Name) || IsSet(cls.Name)) && field.Name == "tree")).ToList();
      var sb = classCode;
      sb.Append($"static df_string df_str_{cls.Name}(const {cls.StructName}* o) {{\n");
      sb.Append("  if (o == NULL) {\n    return df_str_lit(\"null\", 4);\n  }\n");
      if (!boxInner.ContainsKey(cls.Name) && ToStrOverride(cls) is FunSig printer) {
        // replace fun string toStr(): the object prints through it everywhere (toStr(), Console.log, interpolation, collections)
        string call = $"{printer.CName}(({CType(printer.Class!.Name)})o)";
        sb.Append(PairReturn(printer)
          ? $"  {ResultPair("df_string")} r = {call};\n  if (r.err) {{\n    df_panic_unhandled(r.err);\n  }}\n  return r.value;\n"
          : $"  return {call};\n");
        all.Clear();
        sb.Append("}\n");
      } else {
        EmitDefaultStr(cls, all, sb);
      }
      sb.Append($"static df_string df_strp_{cls.Name}(const void* o) {{\n  return df_str_{cls.Name}((const {cls.StructName}*)o);\n}}\n\n");

      string slots = cls.Vtable.Count == 0 ? "NULL" : $"df_vt_{cls.Name}";
      if (cls.Vtable.Count > 0) {
        sb.Append($"static const void* const df_vt_{cls.Name}[] = {{ {string.Join(", ", cls.Vtable.Select(f => $"(const void*){f.CName}"))} }};\n");
      }
      string parent = cls.Parent == null ? "NULL" : "&" + cls.Parent.Descriptor;
      string impls = EmitImpls(cls);
      EmitDropGlue(cls);
      if (hashUsed) {
        EmitHashFunction(cls, sb);
      }
      string hash = hashUsed ? $"df_hash_{cls.Name}" : "NULL";
      string clone = EmitCloneFunction(cls, sb);
      string cmp = EmitCompareFunction(cls, sb);
      sb.Append($"static {RecordConst}df_class {cls.Descriptor} = {{ {256 + cls.Index}, \"{DisplayName(cls.Name)}\", {parent}, {slots}, df_strp_{cls.Name}, {impls}, df_dropall_{cls.Name}, {hash}, {clone}, "
        + $"\"{BareClassName(cls)}\", {cmp} }};\n\n");
    }
  }

  // the replacement of toStr() that a class uses: its own or the nearest one of its parents (spec 2, 11.1.3)
  FunSig? ToStrOverride(ClassInfo cls) {
    for (var c = cls; c != null; c = c.Parent) {
      if (funs.TryGetValue(c.Name + ".toStr", out var list) && list.FirstOrDefault(f => f.Params.Count == 0 && !f.IsStatic && f.Ret == "string") is FunSig found) {
        return found;
      }
    }
    return null;
  }

  // the body of df_str_<class> without a replacement: the class name and the first 3 fields (spec 2)
  void EmitDefaultStr(ClassInfo cls, List<FieldInfo> all, StringBuilder sb) {
    {
      if (boxInner.ContainsKey(cls.Name)) {
        // the box of an item of list<@T> prints as its object (spec 12.7)
        all.Clear();
        string boxed = boxInner[cls.Name];
        sb.Append(IsCountedValueType(boxed)
          ? $"  return {StrOf(new Expr(CellRead($"o->{FindField(cls, "value")!.CName}", boxed), boxed), cls.Node)};\n"   // a counted value prints its value
          : $"  return df_str_obj(DF_RC_OBJ(const void*, o->{FindField(cls, "value")!.CName}));\n");
      }
      sb.Append($"  df_string r ={CString(CodePoints(SourceMap.PrintName(DisplayName(cls.Name)) + (all.Count == 0 ? " {}" : " { ")))};\n");
      for (int index = 0; index < all.Count && index < 3; index++) {
        var field = all[index];
        string label = (index > 0 ? ", " : "") + field.Name + ": ";
        string value;
        if (IsClass(field.Type)) {
          string isNull = field.IsWeak || field.IsCounted ? $"!DF_RC_ALIVE(o->{field.CName})" : $"o->{field.CName} == NULL";   // a weak reference to a gone object prints null
          value = $"({isNull} ? df_str_lit(\"null\", 4) : {CString(CodePoints(DisplayName(field.Type) + "{}"))})";
        } else if (field.IsCounted && IsCountedValueType(field.Type)) {
          value = StrOf(new Expr(CellRead($"o->{field.CName}", field.Type), field.Type), cls.Node);   // a counted value prints its value (spec 12.7)
        } else if (IsFunType(field.Type)) {
          // a function value has no text: null, or its type (spec 13.3.2)
          value = $"(o->{field.CName}.code == NULL ? df_str_lit(\"null\", 4) : {CString(CodePoints(FunDisplay(field.Type)))})";
        } else {
          value = StrOf(new Expr($"o->{field.CName}", field.Type), cls.Node);
        }
        sb.Append($"  r = df_str_cat(r, {CString(CodePoints(label))});\n");
        sb.Append($"  r = {(field.Type == "string" ? "df_str_cat" : "df_str_catx")}(r, {value});\n");
      }
      if (all.Count > 3) {
        sb.Append($"  r = df_str_cat(r, {CString(CodePoints(", ..."))});\n");
      }
      if (all.Count > 0) {
        sb.Append($"  r = df_str_cat(r, {CString(CodePoints(" }"))});\n");
      }
      sb.Append("  return r;\n}\n");
    }
  }

  // the C function that allocates an object and runs the init functions (parents first)
  string EmitConstructor(FunSig ctor) {
    var cls = ctor.Class!;
    var init = ctor.CtorInit ?? cls.Init!;
    var args = ctor.Params.Select(ParamName);
    var callArgs = string.Join(", ", new[] { "self" }.Concat(args));
    var sb = new StringBuilder();
    sb.Append(Signature(ctor)).Append(" {\n");
    sb.Append($"  {CType(cls.Name)} self = ({CType(cls.Name)})df_calloc(1, sizeof(struct {cls.StructName}));\n");
    sb.Append($"  self->cls = &{cls.Descriptor};\n");
    if (cls.IsException) {
      sb.Append($"  self->descriptor = &{cls.ExcDescriptor};\n  self->id = {cls.ExcDescriptor}.id;\n");
    }
    // a constructor returns the object with its exception when the init functions can let one out
    string initCall = $"{init.CName}({callArgs})";
    if (PairReturn(init)) {
      sb.Append($"  df_exception* error = {initCall};\n");
      sb.Append(PairReturn(ctor)
        ? $"  if (error) {{\n    df_drop((void*)self);   /* the half-built object ends: the objects its fields already hold are dropped */\n    return ({ResultPair(CType(cls.Name))}){{ NULL, error }};\n  }}\n"
        : "  if (error) {\n    df_panic_unhandled(error);\n  }\n");
    } else {
      sb.Append($"  {initCall};\n");
    }
    sb.Append(PairReturn(ctor) ? $"  return ({ResultPair(CType(cls.Name))}){{ self, NULL }};\n}}\n" : "  return self;\n}\n");
    return sb.ToString();
  }

  // at the start of an init function: the parent's init, then the zero values that are not all-zero bits
  string InitPrologue(FunSig f) {
    var cls = f.Class!;
    var sb = new StringBuilder();
    if (f.ChainsToSelf) {
      return "";   // the other constructor of the class did all of it
    }
    if (cls.IsException && cls.Parent == null) {
      sb.Append("  df_exc_live++;\n");
      sb.Append("  self->message = df_cstr_truncated(df_view(v_message).p, df_str_len(v_message), 2048);\n");
      sb.Append("  self->function = df_cstr_truncated(\"\", 0, 1024);\n");
      sb.Append("  self->trace = NULL;\n  self->traceLen = 0;\n");
    }
    if (f.ParentInit != null) {
      string forwarded = cls.Parent!.IsException ? ", v_message" : "";
      if (cls.Parent.IsException && ExceptionParentArgs(cls) is List<string?> parentArgs) {
        // the parent's header parameters: the ones the class repeats (in the same place, after the message), or the parent's defaults
        var parentParams = cls.Parent.PrimaryParams;
        for (int index = 0; index < parentParams.Count; index++) {
          forwarded += ", " + (parentArgs[index] is string repeated ? ParamName(f.Params.First(p => p.Name == repeated))
            : Convert(ExprOf(parentParams[index].Default!, new Scope(null), parentParams[index].Type), parentParams[index].Type, parentParams[index].Default!));
        }
      }
      string parentInit = $"{f.ParentInit.CName}(({CType(cls.Parent.Name)})self{forwarded})";
      if (PairReturn(f.ParentInit)) {
        sb.Append($"  df_err = {parentInit};\n");
        sb.Append($"  if (df_err) {{ df_err_thrown = false; goto {fn!.FailLabel}; }}\n");
      } else {
        sb.Append($"  {parentInit};\n");
      }
    }
    var ownFields = IntroducedTraits(cls).SelectMany(trait => trait.Fields).Concat(cls.Fields).Where(field => !field.IsStatic);
    foreach (var field in ownFields) {
      if (!field.IsCounted && !field.IsWeak && !IsAllZeroBits(field.Type)) {   // a counted or weak field holds a block: NULL is all zero bits
        sb.Append($"  self->{field.CName} = {ZeroValue(field.Type)};\n");
      }
    }
    return sb.ToString();
  }

  bool IsAllZeroBits(string type) {
    return IsInt(type) || IsNumeric(type) || type is "bool" or "char" or "string" or "clock" or "lapse"
      || IsClass(type) || IsArr(type);
  }
}
