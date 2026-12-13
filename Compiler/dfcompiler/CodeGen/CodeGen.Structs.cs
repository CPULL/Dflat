using System.Text;
using dfparser;

namespace dfcompiler;

// A struct of the program (spec 11.1.5): its fields in the order they are written
sealed class StructInfo {
  public StructInfo(string name, Node node) {
    Name = name;
    Node = node;
  }

  public string Name { get; }
  public Node Node { get; }
  public string CName => "s_" + Name;
  public List<StructField> Fields { get; } = new();
  public string? Layout { get; set; }   // fixed or compact (spec 11.1.5.6); null: the compiler's layout
  public bool Tracked { get; set; }     // struct<fixed, tracked>: its pointer fields are tracked, it cannot move (spec 12.1)
  public bool Emitted { get; set; }    // its C typedef is written
  public bool Emitting { get; set; }   // its C typedef is being written (a struct that holds itself)
}

// Buffer: the N of an arr<T>[N] field, whose items are stored inline (spec 11.1.5.4); null for the other fields
sealed record StructField(string Name, string Type, Node? Init, Node At, long? Buffer = null);

// Structs (spec 11.1.5), step 1: declaration, creation by name or by position, zero and start values, fields read and written,
// locals, parameters and results. A struct is a C struct (typedef struct s_Name { ... } s_Name) passed and returned by value;
// its fields are f_<name>. Methods, objects inside, buffers, layout tags, transmute, ==, hash and printing come in later steps.
public sealed partial class CodeGen {
  readonly Dictionary<string, StructInfo> structs = new();

  bool IsStruct(string type) => structs.ContainsKey(type);

  void DeclareStructs(Node program) {
    // a generic struct (struct Pair<T>) is a template: RegisterGenerics keeps it and declares its copies (spec 11.1.5)
    foreach (var node in program.Children.Where(child => child.Kind == "Struct" && !child.Children.Any(c => c.Kind == "GenericParams"))) {
      string name = node.Text!;
      if (structs.ContainsKey(name) || IsKnownType(name) || name == "Exception" || IsSetName(name) || genericClasses.ContainsKey(name)) {
        throw Error($"the name '{name}' is already used by a type", node);
      }
      structs[name] = new StructInfo(name, node);
    }
    CheckNestedStructs(program, true);
  }

  // a struct is declared at the top level of a file
  void CheckNestedStructs(Node node, bool topLevel) {
    foreach (var child in node.Children) {
      if (child.Kind == "Struct") {
        if (!topLevel) {
          throw Error("a struct is declared at namespace level, not inside a class, a function or a block: types are never nested (spec 11.1)", child);
        }
        continue;
      }
      CheckNestedStructs(child, false);
    }
  }

  void RegisterStructs() {
    foreach (var info in structs.Values) {
      var node = info.Node;
      info.Layout = node.Children.FirstOrDefault(child => child.Kind == "Layout")?.Text;   // spec 11.1.5.6
      info.Tracked = node.Children.FirstOrDefault(child => child.Kind == "Layout")?.Children.Any(child => child.Kind == "Tracked") == true;
      foreach (var member in node.Children) {
        if (member.Kind != "Field") {
          continue;
        }
        if (info.Fields.Any(field => field.Name == member.Text)) {
          throw Error($"the struct '{info.Name}' already has a field '{member.Text}'", member);
        }
        string type = StructFieldPointer(ResolveType(member.Children[0]), info.Layout, member);   // a C pointer in a struct<fixed> (spec 12.1)
        var init = member.Children.FirstOrDefault(child => child.Kind == "Init")?.Children[0];
        if (member.Children.FirstOrDefault(child => child.Kind == "Size") is Node size) {
          // arr<T>[N]: N items stored inline (spec 11.1.5.4)
          long length = BufferLength(size.Children[0]);
          info.Fields.Add(new StructField(member.Text!, type, init, member, length));
          continue;
        }
        CheckStructFieldType(type, member);
        info.Fields.Add(new StructField(member.Text!, type, init, member));
      }
      if (info.Fields.Count == 0) {
        throw Error($"the struct '{info.Name}' has no fields", node);
      }
    }
    // the items of a buffer are plain values: checked once every struct knows its fields
    foreach (var field in structs.Values.SelectMany(info => info.Fields).Where(field => field.Buffer != null)) {
      string elem = ArrElem(field.Type);
      bool plain = IsNumeric(elem) || IsEnum(elem) || elem is "bool" or "char" or "addr" || IsTimeType(elem) && elem != "lapse"
        || IsStruct(elem) && !StructHoldsObjects(elem);
      if (!plain) {
        throw Error($"the items of a buffer are plain values (numbers, bool, char, enums, bitfields, date, time, clock, structs of plain values), not {elem} (spec 11.1.5.4)", field.At);
      }
      if (field.Init != null && !(field.Init.Kind == "List" && field.Init.Children.Count == field.Buffer)) {
        throw Error($"the start value of the buffer '{field.Name}' is an array literal of {field.Buffer} items", field.Init);
      }
    }
    foreach (var info in structs.Values.Where(info => info.Layout != null)) {
      CheckLayoutFields(info);
    }
    foreach (var info in structs.Values) {
      EmitStructType(info, info.Node);
    }
  }

  // the N of arr<T>[N]: an integer literal, or a top-level const with an integer literal (spec 11.1.5.4)
  long BufferLength(Node size) {
    var value = IntLiteralValue(size);
    if (value == null && size.Kind == "Name") {
      var constDecl = ProgramNode!.Children.FirstOrDefault(statement => statement.Kind == "Decl" && statement.Text == size.Text
        && statement.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ').Contains("const") == true);
      if (constDecl?.Children.FirstOrDefault(child => child.Kind == "Init")?.Children[0] is Node constValue) {
        value = IntLiteralValue(constValue);
      }
    }
    if (value == null) {
      throw Error("the size of a buffer is known at compile time: an integer literal or a const (spec 11.1.5.4)", size);
    }
    if (value <= 0 || value > int.MaxValue) {
      throw Error($"the size of a buffer goes from 1 to {int.MaxValue}", size);
    }
    return (long)value;
  }

  bool PlainTupleField(string type) =>
    TupleElems(type).All(part => IsPlainValueType(part.Type) || IsNullable(part.Type) && IsPlainValueType(BaseOf(part.Type)) || IsTuple(part.Type) && PlainTupleField(part.Type));

  // a tuple field that owns strings, objects, arrays or function values (F18): cloned and ended with the struct (spec 11.1.5.3)
  bool OwningTupleField(string type) =>
    IsTuple(type) && !PlainTupleField(type) && TupleElems(type).All(part => IsPlainValueType(part.Type) || IsNullable(part.Type) && IsPlainValueType(BaseOf(part.Type))
      || part.Type is "string" or "string?" || IsClass(part.Type) || IsFunType(part.Type) || IsArr(part.Type) || IsTuple(part.Type) && (PlainTupleField(part.Type) || OwningTupleField(part.Type)));

  IEnumerable<string> TupleClassParts(string type) =>
    TupleElems(type).SelectMany(part => IsClass(part.Type) ? new[] { part.Type } : IsTuple(part.Type) ? TupleClassParts(part.Type) : Array.Empty<string>());

  void CheckStructFieldType(string type, Node at) {
    if (IsArr(type)) {
      throw Error("a struct cannot have an array of undefined size: an arr field needs a size known at compile time, arr<T>[N] (spec 11.1.5.4)", at);
    }
    if (IsStruct(type) || IsEnum(type) || IsNumeric(type) || type is "bool" or "char" or "addr" or "string1k" || IsTimeType(type) || IsCPtr(type)) {
      return;
    }
    if (IsNullable(type) && !IsStruct(BaseOf(type)) && BaseOf(type) != "string" && !IsTuple(BaseOf(type))) {
      return;   // i32?, date?: a value with its null flag
    }
    if (type is "string" or "string?") {
      return;
    }
    if (IsFunType(type)) {
      return;   // a usage of a function value that does not borrow; a copy of the struct copies it with ! (spec 13.3.3)
    }
    if (IsClass(type)) {
      // an object the struct owns: copying the struct clones it (spec 11.1.5.3)
      if (NotClonableReason(ObjInfo(type)) is string reason) {
        throw Error($"a struct holds only objects that can be cloned: {DisplayName(type)} cannot be cloned, {reason} (spec 11.1.5.3)", at);
      }
      cloneUsed = true;
      return;
    }
    if (IsSetName(type)) {
      return;   // a set value: what it owns is cloned and ended with the struct (spec 11.3.6.1)
    }
    if (IsHandle(type) && !IsOwnedHandle(type)) {
      // a handle without a destructor is kept in fields like a number (spec 22): a Vulkan VkSurfaceKHR in a create-info struct. It starts
      // as null, its invalid value (StructFieldDefault, StructHasStartValues)
      return;
    }
    if (IsTuple(type)) {
      // a tuple field of values (numbers, bool, char, dates, enums, nullable ones, tuples of them): stored in the struct, copied with it
      if (!PlainTupleField(type) && !OwningTupleField(type)) {
        throw NotSupported($"a tuple field that holds {DisplayName(type)}: values, strings, objects, arrays, function values and tuples of them are built", at);
      }
      foreach (var part in TupleClassParts(type)) {
        if (NotClonableReason(ObjInfo(part)) is string reason) {
          throw Error($"a struct holds only objects that can be cloned: {DisplayName(part)} cannot be cloned, {reason} (spec 11.1.5.3)", at);
        }
        cloneUsed = true;
      }
      return;
    }
    throw NotSupported($"{type} inside a struct", at);
  }

  // the C typedef, after the structs it holds
  void EmitStructType(StructInfo info, Node at) {
    if (info.Emitted) {
      return;
    }
    if (info.Emitting) {
      throw Error($"the struct '{info.Name}' holds itself: a struct is stored inline and cannot contain itself", at);
    }
    info.Emitting = true;
    foreach (var field in info.Fields) {
      string inner = field.Buffer != null ? ArrElem(field.Type) : field.Type;
      if (IsStruct(inner)) {
        EmitStructType(structs[inner], field.At);
      }
    }
    var fields = new StringBuilder();
    foreach (var field in info.Fields) {
      // CType first: it may write the typedef of a nullable; a buffer is a C array (spec 11.1.5.4); a bool of a <fixed> struct is 4 bytes
      string cType = info.Layout == "fixed" && field.Type == "bool" ? "int32_t" : CType(field.Buffer != null ? ArrElem(field.Type) : field.Type);
      fields.Append(field.Buffer is long length
        ? $"  {cType} f_{field.Name}[{length}];\n"
        : $"  {cType} f_{field.Name};\n");
    }
    // <simd>: aligned to its size, the next power of two (spec 11.1.5.6): a Vec3 of r32 takes 16 bytes
    string aligned = info.Layout == "simd" ? $"__attribute__((aligned({SimdBytes(info)}))) " : "";
    string typedef = $"typedef struct {aligned}{info.CName} {{\n{fields}}} {info.CName};\n";
    // <compact>: no alignment, every field at its own size (spec 11.1.5.6)
    typeDefs.Append(info.Layout == "compact" ? $"#pragma pack(push, 1)\n{typedef}#pragma pack(pop)\n\n" : typedef + "\n");
    info.Emitting = false;
    info.Emitted = true;
  }

  // the value of a field nobody gave: its start value, or zero (spec 11.1.5.1)
  string StructFieldDefault(StructField field) {
    if (field.Buffer != null) {
      return field.Init == null ? "{0}" : BufferInitializer(field, field.Init, new Scope(null));
    }
    if (field.Init == null) {
      return ZeroValue(field.Type);
    }
    var value = ExprOf(field.Init, new Scope(null), field.Type);
    return StructFieldValue(field, value, field.Init);
  }

  // the value a field keeps: a string or an object of its own (spec 11.1.5.3)
  string StructFieldValue(StructField field, Expr value, Node at, Scope? scope = null) {
    string converted = Convert(value, field.Type, at);
    if (IsFunType(field.Type)) {
      if (scope != null) {
        CheckNotBorrowingFunction(field.Type, at, scope, $"the field '{field.Name}'");   // the struct keeps a usage (spec 13.3.4)
      }
      return FnOwned(value with { Code = converted });
    }
    if (field.Type == "string") {
      return StrOwned(value, converted);
    }
    if (field.Type == "string?") {
      return OptStrItem(value, converted);
    }
    if (IsClass(field.Type)) {
      if (!value.Fresh && value.Type != "null") {
        throw Error($"the field '{field.Name}' owns its object: give it a new object or move one in with ->x", at);
      }
      return converted;
    }
    if (StructHoldsObjects(field.Type)) {
      return StructOwnedCode(value, field.Type, at);
    }
    return converted;
  }

  // a struct nobody gave a value: every field at its start value or zero
  string StructZero(StructInfo info) {
    var parts = info.Fields.Select(field => $".f_{field.Name} = {StructFieldDefault(field)}");
    return $"(({info.CName}){{ {string.Join(", ", parts)} }})";
  }

  // Vec3(x: 2.0): the fields given by name, the others at their start value or zero; Vec3(1.0, 2.0, 3.0): all the fields in order
  // (spec 11.1.5.1). The values are computed in the order they are written.
  Expr StructCreate(StructInfo info, List<Node> args, Scope scope, Node at) {
    var given = StructGiven(info, args, at);
    if (given.Count == 0) {
      return new Expr(StructZero(info), info.Name, true);
    }
    return StructCreateCode(info, given, scope);
  }

  // the fields a creation gives, in the order of the definition of the struct (spec 2.5)
  List<(StructField Field, Node Value)> StructGiven(StructInfo info, List<Node> args, Node at) {
    var named = args.Where(arg => arg.Kind == "Named").ToList();
    var positional = args.Where(arg => arg.Kind != "Named").ToList();
    if (named.Count > 0 && positional.Count > 0) {
      throw Error($"a struct is created by name or by position, not both: {info.Name}({info.Fields[0].Name}: value, ...) or all its fields in order", at);
    }
    if (positional.Count > 0 && positional.Count != info.Fields.Count) {
      throw Error($"a struct created by position needs all its {info.Fields.Count} fields, in order ({string.Join(", ", info.Fields.Select(field => field.Name))}); "
        + $"give only some of them by name: {info.Name}({info.Fields[0].Name}: value) (spec 11.1.5.1)", at);
    }
    var given = new List<(StructField Field, Node Value)>();
    for (int index = 0; index < positional.Count; index++) {
      given.Add((info.Fields[index], positional[index]));
    }
    foreach (var arg in named) {
      var field = info.Fields.FirstOrDefault(candidate => candidate.Name == arg.Text)
        ?? throw Error($"the struct '{info.Name}' has no field '{arg.Text}'", arg);
      if (given.Any(pair => pair.Field == field)) {
        throw Error($"the field '{arg.Text}' is given twice", arg);
      }
      given.Add((field, arg.Children[0]));
    }
    return given.OrderBy(pair => info.Fields.IndexOf(pair.Field)).ToList();
  }

  Expr StructCreateCode(StructInfo info, List<(StructField Field, Node Value)> given, Scope scope) {
    // the given values first, in order; then the struct, with the start values of the others
    var code = new StringBuilder("({ ");
    var made = new Dictionary<StructField, string>();
    var copies = new StringBuilder();
    string result = NewTemp();
    foreach (var (field, value) in given) {
      if (field.Buffer != null) {
        if (value.Kind == "List") {
          string items = BufferInitializer(field, value, scope);
          if (HasEffects(value)) {
            string held = NewTemp();
            code.Append($"{CType(ArrElem(field.Type))} {held}[{field.Buffer}] = {items}; ");
            copies.Append($"memcpy({result}.f_{field.Name}, {held}, sizeof({held})); ");
            items = "{0}";
          }
          made[field] = items;
        } else {
          copies.Append($"memmove({result}.f_{field.Name}, {BufferSource(field, value, scope)}, sizeof({result}.f_{field.Name})); ");
          made[field] = "{0}";
        }
        continue;
      }
      string temp = NewTemp();
      if (senderFields.TryGetValue((info.Name, field.Name), out var senderClass)) {
        code.Append($"uint64_t {temp} = {SenderIdCode(value, senderClass, scope)}; ");   // Sender<T>: myid or an object of T (spec 20.4.6)
        made[field] = temp;
        continue;
      }
      var expr = ExprOf(value, scope, field.Type);
      code.Append($"{CType(field.Type)} {temp} = {StructFieldValue(field, expr, value, scope)}; ");
      made[field] = temp;
    }
    var parts = info.Fields.Select(field => $".f_{field.Name} = {(made.TryGetValue(field, out var temp) ? temp : StructFieldDefault(field))}");
    code.Append($"{info.CName} {result} = {{ {string.Join(", ", parts)} }}; {copies}{result}; }})");
    return new Expr(code.ToString(), info.Name, true);
  }

  StructField StructFieldOf(string type, string name, Node at) {
    var info = structs[type];
    return info.Fields.FirstOrDefault(field => field.Name == name)
      ?? throw Error($"the struct '{info.Name}' has no field '{name}'", at);
  }

  // s.x
  Expr StructMember(Expr obj, Node n) {
    if (n.Text == "sizeof" && !structs[obj.Type].Fields.Any(field => field.Name == "sizeof")) {
      return StructSizeof(obj.Type);   // spec 11.1.5.6
    }
    if (n.Text == "hash" && !structs[obj.Type].Fields.Any(field => field.Name == "hash")) {
      return HashOf(TempStruct(obj), n);   // spec 11.1.5.9
    }
    if (n.Text == "offset") {
      throw Error("offset takes the name of a field: s.offset(x) (spec 11.1.5.6)", n);
    }
    var field = StructFieldOf(obj.Type, n.Text!, n);
    if (IsCPtr(field.Type)) {
      return CPtrRead(StructFieldRead($"({obj.Code})", field), field.Type, n);   // an unbounded pointer (spec 12.1)
    }
    return new Expr(StructFieldRead($"({obj.Code})", field), field.Type);
  }

  // the value of a field; a buffer is read as an arr on the items inside the struct (spec 11.1.5.4)
  string StructFieldRead(string structCode, StructField field) {
    if (field.Type == "bool" && field.Buffer == null && structs.Values.Any(info => info.Layout == "fixed" && info.Fields.Contains(field))) {
      return $"({structCode}.f_{field.Name} != 0)";   // a 4-byte bool of a <fixed> struct (spec 11.1.5.6)
    }
    if (field.Buffer is long length) {
      string elem = ArrElem(field.Type);
      return $"(({ArrCType(elem)}){{ ({CType(elem)}*){structCode}.f_{field.Name}, {length} }})";
    }
    return $"{structCode}.f_{field.Name}";
  }

  // s.x = v: a plain parameter is a read-only lend, its fields are not written (spec 13.1, 11.1.5.2); an unrestricted method only reads this
  LValueInfo StructLValue(LValueInfo owner, Node target, Scope scope) {
    CheckStructWritable(target.Children[0], target.Text!, scope, target);
    var field = StructFieldOf(owner.Type, target.Text!, target);
    if (field.Buffer != null) {
      throw Error($"the buffer '{field.Name}' is changed item by item ({target.Text}[i] = v) or assigned as a whole from an array literal of {field.Buffer} items (spec 11.1.5.4)", target);
    }
    // a field that owns a string, an object or a struct that holds them: its old value ends when it is replaced (spec 11.1.5.3)
    bool owning = IsOwningFieldType(field.Type) || StructHoldsObjects(field.Type);
    return new LValueInfo($"{owner.Code}.f_{field.Name}", field.Type, owner.IsConst, null, owning);
  }
}

public sealed partial class CodeGen {
  // a field (or a field of a struct it holds) has a start value: zero is not enough for a new item
  bool StructHasStartValues(string type) =>
    structs[type].Fields.Any(field => field.Init != null || IsStruct(field.Type) && StructHasStartValues(field.Type)
      || field.Buffer == null && handles.TryGetValue(field.Type, out var handle) && !ZeroInvalid(handle));   // a handle field starts as null, -1 for invalid -1 (spec 22)

  static bool ZeroInvalid(HandleInfo handle) => handle.Invalid == "NULL" || handle.Invalid.EndsWith(")0)");

  // a new array of structs: every item at its start values
  string StructArrayFill(string arrayCode, string arrayType, string elem) {
    string array = NewTemp();
    string index = NewTemp();
    return $"({{ {CType(arrayType)} {array} = {arrayCode}; for (df_uns {index} = 0; {index} < {array}.len; {index}++) {{ {array}.p[{index}] = {StructZero(structs[elem])}; }} {array}; }})";
  }

  // ps[2] of an array or a vec of structs, as a place: its fields can be written (ps[2].b = 4)
  // parts: also the tuple items, and the items of a list (v[0].1 = 5, l[2].name = "x": a part of an item is written in place)
  LValueInfo? StructItemLValue(Node index, Scope scope, bool parts = false) {
    if (index.Children[0].Kind == "GenericRef" || index.Children[1].Kind == "Range") {
      return null;
    }
    var obj = ExprOf(index.Children[0], scope);
    if (parts && IsMap(obj.Type) && MapValue(obj.Type) is string mapValue && (IsStruct(mapValue) || IsTuple(mapValue))) {
      // m[k].1 = 5: the value of the key is written in place; a missing key is added with the zero value first, as m[k] += v does (spec 6.6)
      if (ReadOnlyVariable(index.Children[0], scope) is not null) {
        throw Error($"'{index.Children[0].Text}' is a read-only reference: its items cannot be changed", index);
      }
      NeedMapChunk(obj.Type);
      string held = NewTemp();
      string key = NewTemp();
      string mapSlot = NewTemp();
      string mapCode = $"(*({{ {CType(obj.Type)} {held} = {NullChecked(obj.Code, obj.Type)}; {MapKeyArg(index.Children[1], scope, MapKey(obj.Type), key, taking: true)}"
        + MapSlot(held, obj.Type, key, mapSlot, true) + $"{mapSlot}; }}))";
      return new LValueInfo(mapCode, mapValue, false);
    }
    bool isVec = IsVec(obj.Type);
    bool isList = parts && IsList(obj.Type);
    string? elem = IsArr(obj.Type) ? ArrElem(obj.Type) : isVec ? VecElem(obj.Type) : isList ? ListElem(obj.Type) : null;
    if (elem == null || !(IsStruct(elem) || parts && IsTuple(elem))) {
      return null;
    }
    if (ReadOnlyVariable(index.Children[0], scope) is not null) {
      throw Error($"'{index.Children[0].Text}' is a read-only reference: its items cannot be changed", index);
    }
    CheckBufferWrite(index.Children[0], scope, index);   // an item of a buffer (spec 11.1.5.4)
    var position = ExprOf(index.Children[1], scope, "u64");
    string array = NewTemp();
    string at = NewTemp();
    string slot = isVec ? $"{array}->{VecField(obj.Type, "items")}.p[{at}]" : $"{array}.p[{at}]";
    string length = isVec ? $"{array}->{VecField(obj.Type, "count")}" : $"{array}.len";
    string holder = isVec || isList ? NullChecked(obj.Code, obj.Type) : obj.Code;
    if (isList) {
      // the node of the item is found by walking the list (spec 6.6)
      string node = NewTemp();
      string listCode = $"(*({{ {CType(obj.Type)} {array} = {holder}; df_uns {at} = {IndexValue(position, index)}; "
        + $"if (!df_idx_ok({array}->{VecField(obj.Type, "count")}, {at}, {fn!.NameConst})) {RaiseJump} {WalkToNode(array, obj.Type, node, at)}&{node}->value; }}))";
      return new LValueInfo(listCode, elem, false);
    }
    string code = $"(*({{ {CType(obj.Type)} {array} = {holder}; df_uns {at} = {IndexValue(position, index)}; "
      + $"if (!df_idx_ok({length}, {at}, {fn!.NameConst})) {RaiseJump} &{slot}; }}))";
    return new LValueInfo(code, elem, false);
  }
}

public sealed partial class CodeGen {
  // a == b on structs: field by field, each field with its own == (spec 11.1.5.9)
  string StructEquals(Expr l, Expr r, Node at) {
    if (l.Type != r.Type) {
      throw Error($"cannot compare {l.Type} and {r.Type}", at);
    }
    string left = NewTemp();
    string right = NewTemp();
    var info = structs[l.Type];
    var parts = info.Fields.Select(field => field.Buffer is long length
      ? BufferEquals(field, left, right, length, at)
      : EqualsCode(new Expr(StructFieldRead(left, field), field.Type), new Expr(StructFieldRead(right, field), field.Type), at));
    return $"({{ {info.CName} {left} = {TempStruct(l).Code}; {info.CName} {right} = {TempStruct(r).Code}; ({string.Join(" && ", parts)}); }})";
  }
}

public sealed partial class CodeGen {
  readonly HashSet<string> structPrinters = new();
  readonly StringBuilder structCode = new();
  readonly StringBuilder structProtos = new();

  // the C function that prints a struct: its name and its first 3 fields, then ", ..." (spec 11.1.5.9, as for classes)
  string StructPrinter(StructInfo info) {
    string name = "df_str_" + info.CName;
    if (!structPrinters.Add(info.Name)) {
      return name;
    }
    var sb = new StringBuilder();
    sb.Append($"static df_string {name}({info.CName} o) {{\n");
    sb.Append($"  df_string r = {CString(CodePoints(SourceMap.PrintName(DisplayName(info.Name)) + " { "))};\n");
    for (int index = 0; index < info.Fields.Count && index < 3; index++) {
      var field = info.Fields[index];
      string label = (index > 0 ? ", " : "") + field.Name + ": ";
      string value = IsClass(field.Type)
        ? $"(o.f_{field.Name} == NULL ? df_str_lit(\"null\", 4) : {CString(CodePoints(DisplayName(field.Type) + "{}"))})"   // as in classes
        : ItemStrOf(new Expr(StructFieldRead("o", field), field.Type), info.Node);   // a struct field writes its own printer first
      sb.Append($"  r = df_str_cat(r, {CString(CodePoints(label))});\n");
      sb.Append($"  r = {(field.Type == "string" ? "df_str_cat" : "df_str_catx")}(r, {value});\n");
    }
    if (info.Fields.Count > 3) {
      sb.Append($"  r = df_str_cat(r, {CString(CodePoints(", ..."))});\n");
    }
    sb.Append($"  r = df_str_cat(r, {CString(CodePoints(" }"))});\n");
    sb.Append("  return r;\n}\n\n");
    structProtos.Append($"static df_string {name}({info.CName} o);\n");
    structCode.Append(sb);
    return name;
  }
}

enum ReadOnlyKind { None, This, Param, Reference, Constant }

// Methods of structs (spec 11.1.5.2), step 2: a method is a C function whose first parameter is the address of the struct (self);
// this is (*self), the fields are read and written by their bare names. Through a read-only place (a plain parameter, a read-only
// reference, a constant, this in an unrestricted method) only unrestricted methods are called, and an unrestricted method writes no
// field of this.
public sealed partial class CodeGen {
  StructInfo? currentStruct;   // the struct whose method is being compiled

  void RegisterStructMethods() {
    foreach (var info in structs.Values) {
      ExpandStructGenericMethods(info);   // its generic methods become their copies (spec 11.3.1.1)
      foreach (var member in info.Node.Children.Where(child => child.Kind == "Fun")) {
        var (visibility, _, isStatic, _, isOverride) = ReadMods(member);
        var mods = member.Children.FirstOrDefault(child => child.Kind == "Mods")?.Text?.Split(' ') ?? Array.Empty<string>();
        if (isOverride) {
          throw Error("a struct has no inheritance: 'replace' does not apply (spec 11.1.5)", member);
        }
        if (mods.Contains("asparent") || mods.Contains("extern")) {
          throw Error($"'{(mods.Contains("asparent") ? "asparent" : "extern")}' does not apply to the method of a struct (spec 11.1.5.2)", member);
        }
        if (info.Fields.Any(field => field.Name == member.Text)) {
          throw Error($"the struct '{info.Name}' has a field '{member.Text}': a method cannot have the same name", member);
        }
        var fun = RegisterFun(member, null, null, info)!;
        fun.Struct = info;
        fun.IsStatic = isStatic;   // called with the name of the struct, Vec2.dot(a, b)
        fun.Visibility = visibility;
        fun.IsUnrestricted = mods.Contains("unrestricted");
      }
    }
  }

  // x inside a method of a struct, when no variable has that name: this.x
  Node? StructBareField(Node name, Scope scope) {
    if (currentStruct == null || scope.Find(name.Text!) != null || scope.Find("this") == null
        || !currentStruct.Fields.Any(field => field.Name == name.Text)) {
      return null;
    }
    return Synthetic("Member", name, name.Text).Add(Synthetic("Name", name, "this"));
  }

  // whether a place (s, s.inner, ps[2], this, a bare field) can only be read, and why
  (string Name, ReadOnlyKind Kind) ReadOnlyPlace(Node place, Scope scope) {
    var root = place;
    while (root.Kind is "Member" or "Index" or "Paren" or "Transmute") {
      root = root.Kind == "Transmute" ? root.Children[1] : root.Children[0];
    }
    if (root.Kind != "Name") {
      return ("", ReadOnlyKind.None);
    }
    if (StructBareField(root, scope) != null) {
      root = Synthetic("Name", root, "this");
    }
    var variable = scope.Find(root.Text!);
    if (variable == null) {
      return ("", ReadOnlyKind.None);
    }
    if (variable.ReadOnlyStruct) {
      return (root.Text!, root.Text == "this" ? ReadOnlyKind.This : ReadOnlyKind.Param);
    }
    if (variable.ReadOnlyRef || variable.CapturedReadOnly) {
      return (root.Text!, ReadOnlyKind.Reference);
    }
    if (variable.IsConst && IsStruct(variable.Type)) {
      return (root.Text!, ReadOnlyKind.Constant);
    }
    return ("", ReadOnlyKind.None);
  }

  // the receiver could be a struct: a variable, a field, an item, a new struct or the result of a function that gives one
  bool MayBeStructReceiver(Node receiver, Scope scope) {
    if (Path(receiver) is string path) {
      var first = Synthetic("Name", receiver, path.Split('.')[0]);
      return scope.Find(first.Text!) != null || StructBareField(first, scope) != null || globalConsts.ContainsKey(first.Text!)
        || currentClass != null && FindField(currentClass, first.Text!) != null;
    }
    if (receiver.Kind is "Index" or "Paren" or "Transmute") {
      return true;
    }
    if (receiver.Kind == "Call" && receiver.Children[0] is { Kind: "Name" } called && scope.Find(called.Text!) == null) {
      return structs.ContainsKey(called.Text!)
        || funs.TryGetValue(called.Text!, out var overloads) && overloads.All(fun => IsStruct(fun.Ret));
    }
    // Vec.make().sum(), Vec.make<i32>(5).sum(): the result of a static function of a struct (the type decides after)
    var staticCallee = receiver.Kind == "Call" ? receiver.Children[0] : null;
    if (staticCallee is { Kind: "GenericRef" }) {
      staticCallee = staticCallee.Children[0];
    }
    if (staticCallee is { Kind: "Member" } && staticCallee.Children[0] is { Kind: "Name" } owner && scope.Find(owner.Text!) == null
        && structs.ContainsKey(owner.Text!)) {
      return true;
    }
    return false;
  }

  // s.len(), this.len(), ps[1].grow(), Vec3(1.0, 2.0, 3.0).len(): null when the receiver is not a struct
  // known: the receiver already compiled (f.twice().get(), Colors.Red.toHtml(): a struct found from the type of a value)
  Expr? StructMethodCall(Node callee, List<Node> args, Scope scope, Node at, List<Node>? typeArgs = null, Expr? known = null) {
    var receiverNode = callee.Children[0];
    if (known == null && !MayBeStructReceiver(receiverNode, scope)) {
      return null;
    }
    var receiver = known ?? ExprOf(receiverNode, scope);
    if (!IsStruct(receiver.Type)) {
      return null;
    }
    var info = structs[receiver.Type];
    if (StructGenericMethodName(info, callee.Text!, typeArgs ?? new List<Node>(), args, scope, at) is string copyName) {
      callee = Synthetic("Member", callee, copyName).Add(receiverNode);   // s.scaled(3): the copy of the generic method (spec 11.3.1.1)
    }
    if (callee.Text == "offset" && !funs.ContainsKey(info.Name + ".offset")) {
      return StructOffset(info, args, at);   // s.offset(x) (spec 11.1.5.6)
    }
    if (callee.Text == "sum" && info.Layout == "simd" && !funs.ContainsKey(info.Name + ".sum")) {
      return SimdSum(info, receiver, args, at);   // v.sum(): the fields added together (spec 11.1.5.6)
    }
    if (!funs.TryGetValue(info.Name + "." + callee.Text, out var all)) {
      if (info.Fields.FirstOrDefault(field => field.Name == callee.Text && IsFunType(field.Type)) is StructField held) {
        return FnValueCall(new Expr($"{receiver.Code}.f_{held.Name}", held.Type), args, scope, at);   // b.onClick(3): a field of a function type (spec 13.3.2)
      }
      if (info.Fields.FirstOrDefault(field => field.Name == callee.Text && IsCPtr(field.Type) && IsCallbackPointer(PointerOfCPtr(field.Type))) is StructField cb) {
        // s.onMessage(3): a C function pointer field, read as any pointer field (spec 12.1, 22)
        return CallbackPointerCall(CPtrRead(StructFieldRead($"({receiver.Code})", cb), cb.Type, callee), args, scope, at);
      }
      throw Error($"the struct '{info.Name}' has no method '{callee.Text}'", at);
    }
    var overloads = all.Where(fun => !fun.IsStatic).ToList();
    if (overloads.Count == 0) {
      throw Error($"'{callee.Text}' is a static function of {info.Name}: call it with the name of the struct, {info.Name}.{callee.Text}(...) (spec 11.1.5.2)", at);
    }
    var f = ResolveOverload(overloads, args, scope, at);
    if (f.Visibility == Vis.Private && currentStruct != info) {
      throw Error($"'{MethodCopyName(callee.Text!)}' is a private method of {info.Name}: only the methods of {info.Name} call it", at);
    }
    if (receiverNode.Kind is "Name" or "Member" or "Index" or "Paren" or "Transmute") {
      var (name, kind) = ReadOnlyPlace(receiverNode, scope);
      if (kind != ReadOnlyKind.None && !f.IsUnrestricted) {
        string what = kind switch {
          ReadOnlyKind.This => "an unrestricted method only reads its struct",
          ReadOnlyKind.Param => $"'{name}' is a read-only parameter",
          ReadOnlyKind.Constant => $"'{name}' is a constant",
          _ => $"'{name}' is a read-only reference"
        };
        throw Error($"{what}: only the unrestricted methods of {info.Name} can be called, not '{MethodCopyName(callee.Text!)}'{DefinedAt(new[] { f }, MethodCopyName(callee.Text!))} (spec 1.6.2, 11.1.5.2)", at);
      }
      LValueInfo? place = null;
      try {
        place = receiverNode.Kind == "Index" ? StructItemLValue(receiverNode, scope) : LValue(receiverNode, scope);
      } catch (CompileException) when (f.IsUnrestricted || kind != ReadOnlyKind.None) {
        place = null;   // not a place it can change (a property, a read-only field): an unrestricted method reads a copy
      }
      if (place is LValueInfo found) {
        return UserCall(f, args, scope, at, $"&({found.Code})");
      }
    }
    // a value (a new struct, a result): the method works on a copy
    string temp = NewTemp();
    var call = UserCall(f, args, scope, at, "&" + temp);
    if (receiver.Fresh && StructHoldsObjects(info.Name)) {
      // a new struct that nothing keeps: its strings and objects end after the call (spec 11.1.5.3)
      if (call.Type == "void") {
        return new Expr($"({{ {info.CName} {temp} = {receiver.Code}; {call.Code}; {StructDropCode(info.Name, temp)} }})", "void");
      }
      string result = NewTemp();
      return new Expr($"({{ {info.CName} {temp} = {receiver.Code}; {CType(call.Type)} {result} = {call.Code}; {StructDropCode(info.Name, temp)} {result}; }})", call.Type, call.Fresh);
    }
    return new Expr($"({{ {info.CName} {temp} = {receiver.Code}; {call.Code}; }})", call.Type, call.Fresh);
  }
}
