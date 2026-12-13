using System.Text;
using System.Text.RegularExpressions;
using dfparser;

namespace dfcompiler;

// Arrays arr<T> (spec 6.1, 6.7): a pointer and a length. A first subset: literals, arr<T>[size], index read and
// write with a bounds check, .len, for-in, has / indexOf / fill / clear / reverse, text conversion.
// A null array has no pointer; arrays never grow, and are never freed yet.
public sealed partial class CodeGen {
  readonly StringBuilder arrayCode = new();
  readonly HashSet<string> arrayHelpers = new();

  static bool IsArr(string type) => type.StartsWith("arr<") && type.EndsWith('>');

  static string ArrElem(string type) => type[4..^1];

  // arr<string> and arr<u8> are defined by the runtime (program arguments, Split, ToCStr)
  string ArrCType(string elem) {
    string name = "df_arr_" + Regex.Replace(Mangle(elem), @"[^A-Za-z0-9_]", "_");
    string elemC = CType(elem);
    debugArrays[name] = elem;   // the debugger shows its items (CodeGen.DebugMap.cs)
    if (definedTypes.Add(name)) {
      typeDefs.Append($"typedef struct {{\n  {elemC}* p;\n  df_uns len;\n}} {name};\n\n");
    }
    return name;
  }

  // C function that prints an array as [a, b, c], or [a, b, c, ...] (37 items) (spec 6.1)
  string ArrStrFunction(string elem, Node at) {
    string name = "df_arr_str_" + Regex.Replace(Mangle(elem), @"[^A-Za-z0-9_]", "_");
    if (arrayHelpers.Add(name)) {
      string item = StrOf(new Expr("a.p[i]", elem), at);
      arrayCode.Append($"static df_string {name}({ArrCType(elem)} a) {{\n");
      arrayCode.Append("  df_string r = df_str_lit(\"[\", 1);\n");
      arrayCode.Append("  for (df_uns i = 0; i < a.len && i < DF_PRINT_ITEMS; i++) {\n");
      arrayCode.Append("    if (i > 0) {\n      r = df_str_catx(r, df_str_lit(\", \", 2));\n    }\n");
      arrayCode.Append($"    r = {(elem == "string" ? "df_str_cat" : "df_str_catx")}(r, {item});\n  }}\n");
      arrayCode.Append("  return df_str_coll_end(r, a.len);\n}\n\n");
    }
    return name;
  }

  // a C expression (df_uns) for an index of any integer type; a negative value, or one past the range of uns, becomes huge and fails the bounds check
  string IndexValue(Expr index, Node at) {
    if (index.Type == WideInt) {
      return $"df_idx_i128((df_i128)({index.Code}))";   // a calculation between i64 and u64: only the result converts (spec 3.5.1)
    }
    if (!IsInt(index.Type)) {
      throw Error($"an index must be an integer, not {index.Type}", at);
    }
    bool wide = Bits(index.Type) > Bits(NativeUns);
    if (SignedTypes.Contains(index.Type)) {
      return wide ? $"df_idx_arg((int64_t)({index.Code}))" : $"((df_uns)(int64_t)({index.Code}))";
    }
    return wide ? $"df_idx_wide((uint64_t)({index.Code}))" : $"((df_uns)({index.Code}))";
  }

  string RaiseJump => $"{{ df_err = df_pending; df_pending = NULL; df_err_thrown = false; goto {Handler}; }}";

  // arr<T>[size]: elements start as zero
  Expr ArrayNew(Node generic, Node sizeNode, Scope scope) {
    string target = generic.Children[0].Text!;
    if (target == "vec" && vecPrelude) {
      return VecNewWithCapacity(generic, sizeNode, scope);
    }
    if (target is "hmap" or "hset" && vecPrelude) {
      return HmapNewWithCapacity(generic, sizeNode, scope);
    }
    if (target == "list" && vecPrelude) {
      throw Error("a list has no capacity: the form list<T>[n] does not apply (spec 6.3)", generic);
    }
    if (target is "set" or "bset" && vecPrelude) {
      throw Error("a set has no capacity: the form set<T>[n] does not apply (spec 6.3); hset<T>[n] has one", generic);
    }
    if (target != "arr") {
      throw NotSupported("Collections", generic);
    }
    if (generic.Children.Count != 2) {
      throw Error("arr needs one element type: arr<T>[size]", generic);
    }
    string type = ResolveType(Synthetic("Type", generic, "arr").Add(generic.Children[1]));
    string elem = ArrElem(type);
    var size = ExprOf(sizeNode, scope, "u64");
    string count = NewTemp();
    string code = $"({{ df_uns {count} = {IndexValue(size, sizeNode)}; ({CType(type)}){{ ({CType(elem)}*)df_calloc({count}, sizeof({CType(elem)})), {count} }}; }})";
    if (IsStruct(elem) && StructHasStartValues(elem)) {
      code = StructArrayFill(code, type, elem);   // the items of an array of structs take the start values (spec 11.1.5.1)
    }
    return new Expr(code, type);
  }

  // [a, b, c] with a known array type
  Expr ArrayLiteral(Node list, Scope scope, string type) {
    string elem = ArrElem(type);
    string array = NewTemp();
    var sb = new StringBuilder();
    sb.Append($"({{ {CType(type)} {array} = {{ ({CType(elem)}*)df_calloc({list.Children.Count}, sizeof({CType(elem)})), {list.Children.Count} }}; ");
    for (int index = 0; index < list.Children.Count; index++) {
      var item = list.Children[index];
      if (BoxInner(elem) != null) {
        item = BoxCall(item, elem);   // [first, Dog("x")] of an arr<@Dog>: a new box takes a usage (spec 12.7)
      }
      var itemValue = ArrItemValue(item, Adopted(ExprOf(item, scope, elem), item), elem, item);
      CheckNotBorrowingFunction(elem, item, scope, "an array");
      if (IsClass(elem) && !itemValue.Fresh && itemValue.Type != "null") {
        throw Error("a collection owns its items: put a new object in the literal, or move one in with ->x", item);
      }
      sb.Append($"{array}.p[{index}] = {StrItemAs(itemValue, elem, Convert(itemValue, elem, item), item)}; ");
    }
    sb.Append($"{array}; }})");
    return new Expr(sb.ToString(), type);
  }

  // element type of a literal assigned to a bare 'arr'
  string InferArrayType(Node list, Scope scope) {
    if (list.Children.Count == 0) {
      throw Error("an empty literal needs a declared type: arr<T>", list);
    }
    var values = list.Children.Select(item => ExprOf(item, scope)).ToList();
    return "arr<" + CommonType(values, list) + ">";
  }

  // the declared type of a variable; a bare 'arr' takes its element type from the literal
  string ResolveDeclType(Node decl, Scope? scope) {
    var typeNode = decl.Children.First(child => TypeNodeKinds.Contains(child.Kind));
    var init = decl.Children.FirstOrDefault(child => child.Kind is "Init" or "WeakInit");
    if (typeNode.Kind == "Type" && typeNode.Text == "arr" && typeNode.Children.Count == 0
        && init?.Children[0].Kind == "List" && scope != null) {
      return InferArrayType(init.Children[0], scope);
    }
    if (typeNode.Kind == "Type" && typeNode.Text == "vec" && typeNode.Children.Count == 0 && vecPrelude
        && init?.Children[0].Kind == "List" && scope != null) {
      return InferVecType(init.Children[0], scope, decl);
    }
    if (typeNode.Kind == "Type" && typeNode.Text == "list" && typeNode.Children.Count == 0 && vecPrelude
        && init?.Children[0].Kind == "List" && scope != null) {
      return InferListType(init.Children[0], scope, decl);
    }
    if (typeNode is { Kind: "Type", Text: "map" or "bmap" or "hmap", Children.Count: 0 } && vecPrelude && init?.Children[0].Kind == "MapLit" && scope != null) {
      // map ages = ["one": 1], hmap ages = ["one": 1]: the types come from the literal (spec 6.3)
      return InferMapType(init.Children[0], scope, decl, typeNode.Text == "hmap");
    }
    if (typeNode is { Kind: "Type", Text: "set" or "bset" or "hset", Children.Count: 0 } && vecPrelude && init?.Children[0].Kind == "List" && scope != null) {
      // set tags = ["red", "blue"], hset tags = [...]: the item type comes from the literal (spec 6.3)
      return InferSetType(init.Children[0], scope, decl, typeNode.Text == "hset");
    }
    if (typeNode is { Kind: "Type", Text: "pointer", Children.Count: 0 } && !typeAliases.ContainsKey("pointer", typeNode) && !IsKnownType("pointer")) {
      return InferPointerDecl(decl, init, scope);   // pointer p = pointer.to(x) (spec 12.1)
    }
    // var x = value: the type of the value
    if (typeNode.Kind == "Type" && typeNode.Text == "var" && typeNode.Children.Count == 0 && !typeAliases.ContainsKey("var", typeNode)) {
      if (init == null || scope == null) {
        throw Error("'var' needs a value to take its type from", decl);
      }
      // var x = [1, 2] is an arr of the type of the items (spec 6.8.1)
      Expr? inferred = init.Children[0].Kind == "List" && init.Children[0].Children.Count > 0 ? null : ExprOf(init.Children[0], scope);
      string type = inferred is Expr value ? value.Type : InferArrayType(init.Children[0], scope);
      if (type is "null" or "void" || IsMulti(type)) {
        throw Error($"cannot infer a variable type from {(type == "null" ? "null" : "this expression")}", decl);
      }
      if (type == WideInt) {
        WarnWideToI64(decl, inferred!.Value);   // it becomes an i64 (spec 3.5.1)
        return "i64";
      }
      return type;
    }
    return ResolveType(typeNode);
  }

  // a[i] and text[i]
  Expr IndexExpr(Node n, Scope scope) {
    if (n.Children[0].Kind == "GenericRef") {
      return ArrayNew(n.Children[0], n.Children[1], scope);
    }
    if (n.Children[1].Kind == "Range") {
      var viewed = ExprOf(n.Children[0], scope);
      return ViewExpr(n, scope);
    }
    var obj = ExprOf(n.Children[0], scope);
    if (IsTuple(obj.Type)) {
      int position = TupleIndex(n.Children[1], obj.Type, scope, n);   // t[1]: the second item (spec 3.2)
      return new Expr($"({obj.Code}).e{position}", TupleElems(obj.Type)[position].Type);
    }
    if (IsView(obj.Type)) {
      return ObjectCall(obj, "read_pos", new List<Node> { n.Children[1] }, scope, n) ?? throw Error("no read_pos", n);
    }
    if (IsMap(obj.Type)) {
      return MapIndex(obj, n.Children[1], scope);
    }
    if (CustomMapTypes(obj.Type) != null) {
      return CustomMapCall(obj, "read_key", new List<Node> { n.Children[1] }, scope, n);   // spec 6.7
    }
    var index = ExprOf(n.Children[1], scope, "u64");
    if (obj.Type == "string") {
      string call = $"df_str_char_at({StrRead(obj)}, {IndexValue(index, n)}, {fn!.NameConst})";
      return new Expr(CheckRaise(Need("text", call), "char"), "char");
    }
    if (IsVec(obj.Type)) {
      return VecIndex(obj, index, n);
    }
    if (IsList(obj.Type)) {
      return ListIndex(obj, index, n);
    }
    if (IsSet(obj.Type)) {
      throw Error("a set has no s[k]: has(item) tells whether an item is there, ->s[item] takes it out (spec 6.6)", n);
    }
    if (CustomIndexElem(obj.Type) != null) {
      return CustomIndexCall(obj, "read_pos", new List<Node> { n.Children[1] }, scope, n, "read_pos(uns k)");   // spec 6.7
    }
    if (!IsArr(obj.Type)) {
      throw NotSupported("Collections", n);
    }
    string elem = ArrElem(obj.Type);
    string code = WithTemp(obj, array => WithTemp(new Expr(IndexValue(index, n), NativeUns), position =>
      CheckRaise($"(df_idx_ok({array}.len, {position}, {fn!.NameConst}) ? {array}.p[{position}] : {ZeroValue(elem)})", elem)));
    return new Expr(code, elem);
  }

  // a[i] = v, a[i] += v ...
  string IndexAssign(Node s, Scope scope) {
    var target = s.Children[0];
    CheckBufferWrite(target.Children[0], scope, s);   // s.m[i] = v: an item of a buffer (spec 11.1.5.4)
    if (ReadOnlyVariable(target.Children[0], scope) is not null) {
      throw Error($"'{target.Children[0].Text}' is a read-only reference: its items cannot be assigned", s);
    }
    var obj = ExprOf(target.Children[0], scope);
    if (obj.Type == "string") {
      return StrSetChar(target, s.Children[1], s.Text!, scope, s);
    }
    if ((IsVec(obj.Type) || IsList(obj.Type) || IsArr(obj.Type)) && (IsVec(obj.Type) ? VecElem(obj.Type) : IsList(obj.Type) ? ListElem(obj.Type) : ArrElem(obj.Type)) is string boxed && BoxInner(boxed) != null) {
      if (s.Text != "=") {
        throw Error("an item of a collection of counted objects takes only = (spec 12.7)", s);
      }
      s = Synthetic("Assign", s, "=").Add(target).Add(BoxCall(s.Children[1], boxed));   // pack[i] = first: a new box takes a usage
    }
    if (IsView(obj.Type)) {
      throw Error("a view is read-only: its items cannot be assigned (spec 6.5)", s);
    }
    if (IsList(obj.Type) && target.Children[0].Kind != "GenericRef") {
      return ListIndexAssign(s, scope, obj, target);
    }
    if (IsMap(obj.Type)) {
      return MapIndexAssign(s, scope, obj, target);
    }
    if (CustomIndexElem(obj.Type) != null) {
      // c[k] = v calls set_pos; c[k] += v reads with read_pos first (spec 6.7)
      var item = s.Text == "=" ? s.Children[1] : Synthetic("Binary", s, s.Text![..^1]).Add(target).Add(s.Children[1]);
      return CustomIndexCall(obj, "set_pos", new List<Node> { target.Children[1], item }, scope, s, "set_pos(uns k, Item value)").Code;
    }
    if (CustomMapTypes(obj.Type) != null) {
      // c[k] = v calls set_key; c[k] += v reads with read_key first (spec 6.7)
      var assigned = s.Text == "=" ? s.Children[1] : Synthetic("Binary", s, s.Text![..^1]).Add(target).Add(s.Children[1]);
      return CustomMapCall(obj, "set_key", new List<Node> { target.Children[1], assigned }, scope, s).Code;
    }
    if (IsSet(obj.Type)) {
      throw Error("a set has no s[k] = v: add(item) adds an item (spec 6.6)", s);
    }
    bool isVec = IsVec(obj.Type);
    if (!(IsArr(obj.Type) || isVec) || target.Children[0].Kind == "GenericRef") {
      throw NotSupported("Collections", s);
    }
    string elem = isVec ? VecElem(obj.Type) : ArrElem(obj.Type);
    var index = ExprOf(target.Children[1], scope, "u64");
    string array = NewTemp();
    string position = NewTemp();
    string slot = isVec ? $"{array}->{VecField(obj.Type, "items")}.p[{position}]" : $"{array}.p[{position}]";
    string length = isVec ? $"{array}->{VecField(obj.Type, "count")}" : $"{array}.len";
    string holder = isVec ? NullChecked(obj.Code, obj.Type) : obj.Code;
    string locked = isVec ? "" : BufferLockCheck(array);   // an async read writes into the array (stdlib 6.8.5)
    string op = s.Text!;
    if (op == "_=") {
      throw NotSupported("Ownership", s);
    }
    if (op == "??=") {
      throw Error("'??=' on an array element is not supported yet", s);
    }
    string value;
    if (op == "=") {
      var assigned = ArrItemValue(s.Children[1], Adopted(ExprOf(s.Children[1], scope, elem), s), elem, s);
      CheckNotBorrowingFunction(elem, s.Children[1], scope, "a collection");
      if (IsClass(elem) && !assigned.Fresh && assigned.Type != "null" && s.Line < LibraryLine) {
        throw Error("a collection owns its items: move an existing object in with ->x, or put a new one", s);
      }
      value = StrItemAs(assigned, elem, Convert(assigned, elem, s), s.Children[1]);
    } else {
      value = Convert(BinaryOp(op[..^1], new Expr(slot, elem), s.Children[1], scope, s), elem, s);
    }
    if (op == "=" && IsClass(elem)) {
      // the collection owns its items: the one that is replaced ends (unless it is the same object)
      string replaced = NewTemp();
      string incoming = NewTemp();
      return $"({{ {CType(obj.Type)} {array} = {holder}; df_uns {position} = {IndexValue(index, target)}; {CType(elem)} {incoming} = {value}; "
        + $"if (!df_idx_ok({length}, {position}, {fn!.NameConst})) {RaiseJump} {locked}{CType(elem)} {replaced} = {slot}; {slot} = {incoming}; "
        + $"if ({replaced} != {incoming}) {{ df_drop((void*){replaced}); }} }})";
    }
    if (op == "=" && IsArr(elem)) {
      // an array item that is replaced ends (spec 6.8.1)
      string incoming = NewTemp();
      return $"({{ {CType(obj.Type)} {array} = {holder}; df_uns {position} = {IndexValue(index, target)}; {CType(elem)} {incoming} = {value}; "
        + $"if (!df_idx_ok({length}, {position}, {fn!.NameConst})) {RaiseJump} {locked}{ReplaceArrItem(elem, slot, incoming)}}})";
    }
    // a string item that is replaced ends
    string store = StrItemPut(elem, slot, value);
    return $"({{ {CType(obj.Type)} {array} = {holder}; df_uns {position} = {IndexValue(index, target)}; "
      + $"if (!df_idx_ok({length}, {position}, {fn!.NameConst})) {RaiseJump} {locked}{store} }})";
  }

  // the members that change the order of an array: not while it has open iterators or views (spec 6.4); swap, replace, fill(value),
  // clear() and a[i] = v are allowed
  static readonly HashSet<string> ArrChangingMembers = new() { "reverse", "sort", "sortUnstable", "copyFrom" };

  readonly Dictionary<string, string> heldArrays = new();   // the temporary of a changing member -> the C of the array it holds

  string OriginalArrayCode(Expr array) => heldArrays.TryGetValue(array.Code, out var original) ? original : array.Code;

  // an async read writes into the array: WritingOnALockedBufferException (stdlib 6.8.5, spec 20.18); df_buf_locked is false without readAsync
  string BufferLockCheck(string array) =>
    $"if (df_buf_locked({array}.p)) {{ df_raise(&df_desc_WritingOnALockedBufferException, {fn!.NameConst}); {RaiseJump} }} ";

  // the array has open iterators or views: ModifyingIteratedCollectionException (spec 6.4)
  string ArrOpenCheck(string array) {
    NeedChunk("arriter");
    return $"if (df_ait_count({array}.p) > 0) {{ df_raise(&df_desc_ModifyingIteratedCollectionException, {fn!.NameConst}); {RaiseJump} }} ";
  }

  // members of an array
  Expr? ArrayMethod(Expr array, string name, List<Node> args, Scope scope, Node at) {
    if (!LibraryCode && name is "swap" or "fill" or "clear" or "replace") {
      // members that write items: not while an async read writes into the array (stdlib 6.8.5, spec 20.18)
      string locked = NewTemp();
      if (ArrayMember(new Expr(locked, array.Type), name, args, scope, at) is not Expr written) {
        return null;
      }
      return written with { Code = $"({{ {CType(array.Type)} {locked} = {array.Code}; {BufferLockCheck(locked)}{written.Code}; }})" };
    }
    if (LibraryCode || !ArrChangingMembers.Contains(name)) {
      return ArrayMember(array, name, args, scope, at);
    }
    string held = NewTemp();
    heldArrays[held] = array.Code;   // copyFrom compares the destination with the source as written
    if (ArrayMember(new Expr(held, array.Type), name, args, scope, at) is not Expr changed) {
      return null;
    }
    return changed with { Code = $"({{ {CType(array.Type)} {held} = {array.Code}; {ArrOpenCheck(held)}{changed.Code}; }})" };
  }

  Expr? ArrayMember(Expr array, string name, List<Node> args, Scope scope, Node at) {
    string elem = ArrElem(array.Type);
    string Elem(string a, string i) => $"{a}.p[{i}]";

    Expr Value(Node arg) {
      if (BoxInner(elem) != null) {
        return new Expr(LookupBox(arg, elem, scope), elem);   // has / indexOf of a vec<@T> (spec 12.7)
      }
      var value = ExprOf(arg, scope, elem);
      return new Expr(Convert(value, elem, arg), elem);
    }

    void Arity(int count) {
      if (args.Count != count) {
        throw Error($"{name} takes {count} argument(s), not {args.Count}", at);
      }
    }

    switch (name) {
      case "has":
      case "indexOf": {
        Arity(1);
        var value = Value(args[0]);
        string found = NewTemp();
        string i = NewTemp();
        string code = WithTemp(array, a => WithTemp(value, v => {
          string same = EqualsCode(new Expr(Elem(a, i), elem), new Expr(v, elem), at);
          return name == "has"
            ? $"({{ bool {found} = false; for (df_uns {i} = 0; {i} < {a}.len; {i}++) {{ if ({same}) {{ {found} = true; break; }} }} {found}; }})"
            : $"({{ df_uns {found} = DF_UNS_MAX; for (df_uns {i} = 0; {i} < {a}.len; {i}++) {{ if ({same}) {{ {found} = {i}; break; }} }} {found}; }})";
        }));
        return new Expr(code, name == "has" ? "bool" : NativeUns);
      }
      case "fill": {
        Arity(1);
        if (CountedArrFill(array, args, scope, at) is Expr countedFill) {
          return countedFill;   // arr<@T>: a box of its own for every slot (spec 12.7)
        }
        if (IsClass(elem) && args[0].Kind != "Null") {
          throw Error("fill would put one object in every item: a class instance is not allowed, fill(null) is", at);
        }
        if (ItemOwnsParts(elem) && at.Line < LibraryLine) {
          throw Error("fill would put the parts of one tuple or struct in every item: set the items one by one (spec 3.2, 11.1.5.3)", at);
        }
        if (IsArr(elem) && at.Line < LibraryLine) {
          throw Error("fill would put one array in every item: set the items one by one (spec 6.8.1)", at);
        }
        if (elem == "string?") {
          // every item gets its own copy; the strings the items held end (spec 7.1)
          var given = ExprOf(args[0], scope, elem);
          string at3 = NewTemp();
          string source = given.Type == "string?" ? OptStrRead(given).Code : OptStrBorrowed(given, args[0]);
          return new Expr(WithTemp(array, a => $"({{ df_opt_string {at3} = {source}; for (df_uns k_{at3} = 0; k_{at3} < {a}.len; k_{at3}++) {{ df_opt_str_set(&{Elem(a, $"k_{at3}")}, df_opt_str_dup({at3})); }} }})"), "void");
        }
        if (elem == "string") {
          // every item gets its own copy; the strings the items held end
          var text = ExprOf(args[0], scope, elem);
          string read = StrRead(new Expr(Convert(text, elem, args[0]), "string", text.Fresh));
          string at2 = NewTemp();
          return new Expr(WithTemp(array, a => $"({{ df_string {at2} = {read}; for (df_uns k_{at2} = 0; k_{at2} < {a}.len; k_{at2}++) {{ df_str_put(&{Elem(a, $"k_{at2}")}, df_str_dup({at2}), true); }} }})"), "void");
        }
        var value = Value(args[0]);
        string i = NewTemp();
        string replacedItem = NewTemp();
        string code = WithTemp(array, a => WithTemp(value, v => IsClass(elem)
          // the objects the items held end (fill(null))
          ? $"({{ for (df_uns {i} = 0; {i} < {a}.len; {i}++) {{ {CType(elem)} {replacedItem} = {Elem(a, i)}; {Elem(a, i)} = {v}; if ({replacedItem} != {v}) {{ df_drop((void*){replacedItem}); }} }} }})"
          : $"({{ for (df_uns {i} = 0; {i} < {a}.len; {i}++) {{ {Elem(a, i)} = {v}; }} }})"));
        return new Expr(code, "void");
      }
      case "clear": {
        Arity(0);
        string i = NewTemp();
        string gone = NewTemp();
        // every item gets its default value; the objects the items held end (spec 6.1)
        string reset = IsClass(elem)
          ? $"if ({{0}} != NULL) {{{{ void* {gone} = (void*){{0}}; {{0}} = NULL; df_drop({gone}); }}}}"
          : elem == "string" ? "df_str_free({0}); {0} = NULL;"
          : elem == "string?" ? "df_opt_str_drop(&{0});"
          : IsFunType(elem) ? "df_fn_drop(&{0});"
          : IsArr(elem) ? $"{ArrDropHelper(elem)}({{0}}); {{0}} = {ZeroValue(elem)};"
          : IsTupleItem(elem) ? $"{TupleItemDropHelper(elem)}({{0}}); {{0}} = {ZeroValue(elem)};" : $"{{0}} = {ZeroValue(elem)};";
        string code = WithTemp(array, a =>
          $"({{ for (df_uns {i} = 0; {i} < {a}.len; {i}++) {{ {string.Format(reset, Elem(a, i))} }} }})");
        return new Expr(code, "void");
      }
      case "reverse": {
        Arity(0);
        string i = NewTemp();
        string swap = NewTemp();
        string code = WithTemp(array, a =>
          $"({{ for (df_uns {i} = 0; {i} < {a}.len / 2; {i}++) {{ {CType(elem)} {swap} = {Elem(a, i)}; {Elem(a, i)} = {a}.p[{a}.len - 1 - {i}]; {a}.p[{a}.len - 1 - {i}] = {swap}; }} }})");
        return new Expr(code, "void");
      }
      case "sort":
      case "sortUnstable": {
        if (args.Count > 1) {
          throw Error($"{name} takes no argument or a SortDirection", at);
        }
        if (SortByFunction(elem, args, scope) is var (byFunction, before, after)) {
          NeedChunk("sort");   // sort(lambda) (spec 6.6)
          string sorted = WithTemp(array, a =>
            $"({{ {before}df_sort({a}.p, {a}.len, sizeof(*{a}.p), {byFunction}, {(name == "sort" ? "true" : "false")}, false); {after}}})");
          return new Expr(sorted, "void");
        }
        string? compare = CompareFunction(elem);
        if (compare == null) {
          throw Error($"{name} cannot order {DisplayName(elem)} yet: give a lambda (spec 6.6)", at);
        }
        string descending = SortDescending(name, args, scope, at);
        NeedChunk("sort");
        string raise = OrderUsesObjects(elem) ? CompareRaise() : "";   // a compareTo that raised (spec 11.2.1)
        string code = WithTemp(array, a =>
          $"({{ df_sort({a}.p, {a}.len, sizeof(*{a}.p), {compare}, {(name == "sort" ? "true" : "false")}, {descending}); {raise}}})");
        return new Expr(code, "void");
      }
      case "copyFrom":
        return CopyFrom(array, args, scope, at);
      case "getIterator":
        Arity(0);
        return ArrayIterator(array, at);
      case "trackedMoveTo" when LibraryCode: {
        // the block of a vec that grows: the tracked pointers into it follow it (spec 12.1), then the old block ends (its items were
        // moved to the bigger one; the library assigns the field without the ownership rules)
        Arity(1);
        var bigger = ExprOf(args[0], scope);
        NeedChunk("arriter");
        return new Expr(WithTemp(array, a => WithTemp(bigger, b =>
          $"({{ {TrackedBlockMove($"{a}.p", $"{a}.len * sizeof(*{a}.p)", $"{b}.p")}df_ait_free({a}.p); }})")), "void");
      }
      case "isGone" when LibraryCode:
        // the views and the iterators of the library: the array ended while they held it (spec 12.5)
        Arity(0);
        NeedChunk("arriter");
        return new Expr(WithTemp(array, a => $"df_ait_dead({a}.p)"), "bool");
      case "swap":
        return ArraySwap(array, args, scope, at);
      case "replace":
        return ArrayReplace(array, args, scope, at);
      default:
        return null;
    }
  }

  // the C of the direction of sort(SortDirection.DESC): true when descending; sort() is ascending
  string SortDescending(string name, List<Node> args, Scope scope, Node at) {
    if (args.Count > 1) {
      throw Error($"{name} takes no argument or a SortDirection", at);
    }
    if (args.Count == 0) {
      return "false";
    }
    if (args[0].Kind is "Lambda" or "Fun" or "Closure") {
      throw NotSupported("Lambdas", args[0]);
    }
    var direction = ExprOf(args[0], scope);
    if (direction.Type != "SortDirection") {
      throw Error($"{name} takes SortDirection.ASC or SortDirection.DESC, not {direction.Type}", args[0]);
    }
    return $"(({direction.Code}) == {enums["SortDirection"].Find("DESC")})";
  }

  // sequence.swap(i, j) exchanges two items, with no change of ownership (spec 6.6); a new item goes in with replace(position, value)
  Expr ArraySwap(Expr array, List<Node> args, Scope scope, Node at) {
    CheckSwapArguments(args, scope, at);
    string elem = ArrElem(array.Type);
    var first = ExprOf(args[0], scope, "u64");
    var other = ExprOf(args[1], scope, "u64");
    string a = NewTemp();
    string i = NewTemp();
    string j = NewTemp();
    string swapped = NewTemp();
    string code = $"({{ {CType(array.Type)} {a} = {array.Code}; df_uns {i} = {IndexValue(first, args[0])}; df_uns {j} = {IndexValue(other, args[1])}; "
      + $"if (!df_idx_ok({a}.len, {i}, {fn!.NameConst})) {RaiseJump} if (!df_idx_ok({a}.len, {j}, {fn!.NameConst})) {RaiseJump} "
      + $"{CType(elem)} {swapped} = {a}.p[{i}]; {a}.p[{i}] = {a}.p[{j}]; {a}.p[{j}] = {swapped}; }})";
    return new Expr(code, "void");
  }

  // swap takes two positions: there is no swap(position, new) (spec 6.6)
  void CheckSwapArguments(List<Node> args, Scope scope, Node at) {
    if (args.Count != 2 || args.Any(arg => arg.Kind == "Named")) {
      throw Error("swap takes two positions: swap(i, j)", at);
    }
    if (args[1].Kind == "Gift" || !IsInt(ExprOf(args[1], scope).Type)) {
      throw Error("swap exchanges two items: swap(i, j); to put a new item at a position use replace(position, value)", args[1]);
    }
  }

  // Item old = sequence.replace(position, value): the new item goes in, the old one is given back and its ownership moves to the caller (spec 6.6)
  Expr ArrayReplace(Expr array, List<Node> args, Scope scope, Node at) {
    if (args.Count != 2 || args.Any(arg => arg.Kind == "Named")) {
      throw Error("replace takes a position and the new item: replace(position, value)", at);
    }
    string elem = ArrElem(array.Type);
    var first = ExprOf(args[0], scope, "u64");
    bool boxed = BoxInner(elem) != null;
    var replacement = ArrItemValue(args[1], Adopted(ExprOf(boxed ? BoxCall(CallMarker(args[1], "@", writableBoxes.Contains(elem), "the item", scope), elem) : args[1], scope, elem), args[1]), elem, args[1]);   // vec<@T>: a new box takes a usage
    if (IsClass(elem) && !replacement.Fresh && replacement.Type != "null") {
      throw Error("a collection owns its items: move an existing object in with ->x, or put a new one", args[1]);
    }
    string a = NewTemp();
    string i = NewTemp();
    string incoming = NewTemp();
    string old = NewTemp();
    string code = $"({{ {CType(array.Type)} {a} = {array.Code}; df_uns {i} = {IndexValue(first, args[0])}; {CType(elem)} {incoming} = {StrItemAs(replacement, elem, Convert(replacement, elem, args[1]), args[1])}; "
      + $"if (!df_idx_ok({a}.len, {i}, {fn!.NameConst})) {RaiseJump} {CType(elem)} {old} = {a}.p[{i}]; {a}.p[{i}] = {incoming}; {old}; }})";
    var result = new Expr(code, elem, IsClass(elem) || IsStrItem(elem));
    return boxed ? UnboxTaken(result) : result;
  }

  // arr<T>[n] name = [] / = [items] / = arr<T>[n]: the size on the declaration (spec 6.8.1); vec<T>[n] name (= []): the capacity on the declaration,
  // an empty vec (spec 6.3). The declaration is rewritten before the compilation
  void RewriteSizedArrays(Node node) {
    foreach (var child in node.Children) {
      RewriteSizedArrays(child);
    }
    if (node.Kind != "Decl") {
      return;
    }
    var size = node.Children.FirstOrDefault(child => child.Kind == "Size");
    var typeNode = node.Children.FirstOrDefault(child => child.Kind == "Type");
    if (size != null && typeNode is { Text: "set" or "bset" } && vecPrelude) {
      throw Error("a set has no capacity: the form set<T>[n] name does not apply (spec 6.3); hset<T>[n] has one", node);
    }
    if (size != null && typeNode is { Text: "list" }) {
      throw Error("a list has no capacity: the form list<T>[n] name does not apply (spec 6.3); vec<T>[n] has one", node);
    }
    if (size != null && typeNode is { Text: "map" }) {
      throw Error("a map has no capacity: the form map<K, V>[n] name does not apply (spec 6.3); hmap<K, V>[n] has one", node);
    }
    if (size == null || typeNode is not ({ Text: "arr" or "vec" or "hset", Children.Count: 1 } or { Text: "hmap", Children.Count: 2 })) {
      return;   // the others (hset, list, ...) are not built (EmitDecl says so)
    }
    var init = node.Children.FirstOrDefault(child => child.Kind == "Init");
    var sizeExpr = size.Children[0];
    long? declared = IntLiteralValue(sizeExpr) is System.Numerics.BigInteger value ? (long)value : null;
    Node NewArray() {
      var generic = Synthetic("GenericRef", size).Add(Synthetic("Name", size, typeNode.Text!));
      foreach (var argument in typeNode.Children) {
        generic.Add(argument);
      }
      return Synthetic("Index", size).Add(generic).Add(sizeExpr);
    }
    node.Children.Remove(size);
    if (typeNode.Text is "vec" or "hmap" or "hset") {
      // hmap<K, V>[n] name, hset<T>[n] name (spec 6.3): an empty hmap or hset with room for n entries
      if (init != null && !(init.Children[0].Kind == "List" && init.Children[0].Children.Count == 0)) {
        throw Error($"{typeNode.Text}<{(typeNode.Text == "hmap" ? "K, V" : "T")}>[n] name is an empty {typeNode.Text} with capacity n: it takes nothing or []", node);
      }
      if (init != null) {
        node.Children.Remove(init);
      }
      node.Add(Synthetic("Init", size).Add(NewArray()));
      return;
    }
    if (init == null || (init.Children[0].Kind == "List" && init.Children[0].Children.Count == 0)) {
      node.Children.Remove(init!);
      node.Add(Synthetic("Init", size).Add(NewArray()));
      return;
    }
    var written = init.Children[0];
    if (written.Kind == "List") {
      if (declared != null && declared != written.Children.Count) {
        throw Error($"arr<T>[{declared}] {node.Text} has a literal of {written.Children.Count} items: the sizes must be the same", node);
      }
      return;
    }
    if (written.Kind == "Index" && written.Children[0].Kind == "GenericRef" && written.Children.Count == 2) {
      long? other = IntLiteralValue(written.Children[1]) is System.Numerics.BigInteger otherValue ? (long)otherValue : null;
      if (declared != null && other != null && declared != other) {
        throw Error($"the size on the declaration ({declared}) and the size of arr<T>[{other}] are different", node);
      }
      return;
    }
    throw Error("arr<T>[n] name takes nothing, [], a literal of n items or arr<T>[n]", node);
  }

  // the comparer of the runtime for an item type (RuntimeSort), or null when there is none
  // the length of an array made from a literal list or arr<T>[constant]; null when it is not known
  static long? ConstantArrayLength(Node init) {
    if (init.Kind == "List") {
      return init.Children.Count;
    }
    if (init.Kind == "Index" && init.Children.Count == 2 && init.Children[0].Kind == "GenericRef" && IntLiteralValue(init.Children[1]) is System.Numerics.BigInteger size
        && size >= 0 && size < int.MaxValue) {
      return (long)size;
    }
    return null;
  }

  // is the variable assigned again, or handed out as &name, anywhere in the function (or the program) that declares it?
  bool AssignedAgain(string name) {
    bool Walk(Node node) {
      if (node.Kind == "Assign" && node.Children.Count > 0 && node.Children[0] is { Kind: "Name" } target && target.Text == name) {
        return true;
      }
      if (node.Kind == "WritableAddressOf" && node.Children.Count > 0 && node.Children[0] is { Kind: "Name" } address && address.Text == name) {
        return true;
      }
      if (node.Kind == "Call" && node.Children[0] is { Kind: "Member", Text: "add" or "addRaw" } moved && moved.Children[0] is { Kind: "Name" } movedName && movedName.Text == name) {
        return true;   // p.add(1) moves the cursor of a pointer (spec 12.1)
      }
      if (node.Kind == "MultiAssign" && node.Children.Count > 0 && node.Children[0].Children.Any(target => target.Kind == "Name" && target.Text == name)) {
        return true;
      }
      return node.Children.Any(Walk);
    }
    var root = currentFun?.Node ?? ProgramNode;
    return root == null || Walk(root);
  }

  long? KnownLengthOf(Node? node, Scope scope) {
    return node is { Kind: "Name" } && scope.Find(node.Text!) is { KnownLength: long length } ? length : null;
  }

  // the index of a tuple item (spec 3.2): a literal, a const or an enum value, known when compiling; out of range is a compile error
  int TupleIndex(Node index, string tupleType, Scope scope, Node at) {
    System.Numerics.BigInteger? value = IntLiteralValue(index);
    if (value == null && index.Kind == "Name") {
      value = scope.Find(index.Text!) is VarInfo variable
        ? (variable.IsConst ? variable.ConstValue : null)
        : globalConstValues.TryGetValue(index.Text!, out var global) ? global : null;
    }
    if (value == null && index is { Kind: "Member", Children: [{ Kind: "Name" } enumName] } && enums.TryGetValue(enumName.Text!, out var e)) {
      value = e.Find(index.Text!);
    }
    if (value == null) {
      throw Error("the index of a tuple is a literal, a const or an enum value (spec 3.2)", at);
    }
    int count = TupleElems(tupleType).Count;
    if (value < 0 || value >= count) {
      throw Error($"the tuple {tupleType} has {count} items: the index {value} is out of range", at);
    }
    return (int)value.Value;
  }

  // t[1] = v on a tuple: the same as an assignment of the item by its position
  bool TupleIndexTarget(Node target, Scope scope) {
    var obj = ExprOf(target.Children[0], scope);
    if (!IsTuple(obj.Type) || target.Children[1].Kind is "Range" or "Empty") {
      return false;
    }
    int position = TupleIndex(target.Children[1], obj.Type, scope, target);
    target.Kind = "Member";
    target.Text = position.ToString();
    target.Children.RemoveAt(1);
    return true;
  }

  static long? ConstantIndex(Node node) {
    return IntLiteralValue(node) is System.Numerics.BigInteger value && value >= long.MinValue && value <= long.MaxValue ? (long)value : null;
  }

  // copyFrom with constant indexes on arrays of known length: a copy that cannot fit is a compile error (spec 6.6)
  void CheckCopyFromRanges(List<Node> args, Scope scope, Node at) {
    Node? receiver = at.Kind == "Call" && at.Children[0].Kind == "Member" ? at.Children[0].Children[0] : null;
    long? destinationLength = KnownLengthOf(receiver, scope);
    long? sourceLength = KnownLengthOf(args[1], scope);
    long? dstIndex = ConstantIndex(args[0]);
    long? srcIndex;
    long? count;
    if (args.Count == 4) {
      srcIndex = ConstantIndex(args[2]);
      count = ConstantIndex(args[3]);
    } else if (args[2].Kind == "Range") {
      var range = args[2];
      srcIndex = range.Children[0].Kind == "Open" ? 0 : ConstantIndex(range.Children[0]);
      long? end = range.Children[1].Kind == "Open" ? sourceLength : ConstantIndex(range.Children[1]);
      count = srcIndex != null && end != null ? end - srcIndex + (range.Text == "..=" ? 1 : 0) : null;
    } else {
      return;
    }
    if ((dstIndex ?? 0) < 0 || (srcIndex ?? 0) < 0 || (count ?? 0) < 0) {
      throw Error("copyFrom: the indexes and the count cannot be negative", at);
    }
    if (dstIndex != null && count != null && destinationLength != null && dstIndex + count > destinationLength) {
      throw Error($"copyFrom: {count} items do not fit from index {dstIndex} of {destinationLength} items", at);
    }
    if (srcIndex != null && count != null && sourceLength != null && srcIndex + count > sourceLength) {
      throw Error($"copyFrom: {count} items from index {srcIndex} do not fit in the source of {sourceLength} items", at);
    }
  }

  // destination.copyFrom(dstIndex, source, srcIndex, count) and destination.copyFrom(dstIndex, source, range) (spec 6.6)
  Expr CopyFrom(Expr destination, List<Node> args, Scope scope, Node at) {
    if (args.Any(arg => arg.Kind == "Named") || args.Count is not (3 or 4)) {
      throw Error("copyFrom takes (dstIndex, source, srcIndex, count) or (dstIndex, source, range)", at);
    }
    string elem = ArrElem(destination.Type);
    var source = ExprOf(args[1], scope);
    if ((IsVec(source.Type) || IsList(source.Type)) && IndexCollectionElem(source.Type) == elem) {
      return CollectionCopyFrom(destination, args, scope, at);   // from a vec or a list (spec 6.6)
    }
    if (IsClass(elem) && IsArr(source.Type) && ArrElem(source.Type) == elem) {
      if (OriginalArrayCode(destination) == source.Code && SimpleCode.IsMatch(source.Code)) {
        throw Error("copyFrom cannot use the same array as source and destination", at);
      }
      CheckCopyFromRanges(args, scope, at);
      return CollectionCopyFrom(destination, args, scope, at);   // the object items are cloned (spec 6.6, 12.6)
    }
    if (!IsArr(source.Type) || ArrElem(source.Type) != elem) {
      throw Error($"copyFrom needs an {destination.Type} as the source, not {source.Type}", args[1]);
    }
    if (OriginalArrayCode(destination) == source.Code && SimpleCode.IsMatch(source.Code)) {
      throw Error("copyFrom cannot use the same array as source and destination", at);
    }
    string Index(Node node) {
      var value = ExprOf(node, scope, "u64");
      if (!IntLike(value.Type)) {
        throw Error($"an index must be an integer, not {value.Type}", node);
      }
      return SignedTypes.Contains(value.Type) ? $"df_idx_arg((int64_t)({value.Code}))" : IndexValue(value, node);
    }
    CheckCopyFromRanges(args, scope, at);
    NeedChunk("sort");
    string dstIndex = Index(args[0]);
    string source0 = NewTemp();
    string srcIndex;
    string count;
    if (args.Count == 4) {
      srcIndex = Index(args[2]);
      count = Index(args[3]);
    } else {
      var range = args[2];
      if (range.Kind != "Range") {
        throw Error("copyFrom takes a count or a range after the source", range);
      }
      srcIndex = range.Children[0].Kind == "Open" ? "0" : Index(range.Children[0]);
      if (range.Children[1].Kind == "Open") {
        count = $"({source0}.len < ({srcIndex}) ? DF_UNS_MAX : {source0}.len - ({srcIndex}))";
      } else {
        string end = Index(range.Children[1]);
        string last = range.Text == "..=" ? $"({end}) + 1" : $"({end})";
        count = $"(({last}) < ({srcIndex}) ? DF_UNS_MAX : ({last}) - ({srcIndex}))";
      }
    }
    string d = NewTemp();
    string di = NewTemp();
    string si = NewTemp();
    string n = NewTemp();
    string code = $"({{ {CType(destination.Type)} {d} = {destination.Code}; {CType(source.Type)} {source0} = {source.Code}; "
      + $"df_uns {di} = {dstIndex}; df_uns {si} = {srcIndex}; df_uns {n} = {count}; "
      + $"if ({d}.p != NULL && {d}.p == {source0}.p) {{ df_raise(&df_desc_ModifyingProtectedSourceException, {fn!.NameConst}); {RaiseJump} }} "
      + $"if ({di} > {d}.len || {n} > {d}.len - {di} || {si} > {source0}.len || {n} > {source0}.len - {si}) {{ df_raise(&df_desc_IndexOutOfRangeException, {fn!.NameConst}); {RaiseJump} }} "
      + (IsStrItem(elem)
        ? $"for (df_uns k_{n} = 0; k_{n} < {n}; k_{n}++) {{ {StrItemPut(elem, $"{d}.p[{di} + k_{n}]", StrItemDup(elem, $"{source0}.p[{si} + k_{n}]"))} }} }})"
        : $"if ({n} > 0) {{ memcpy({d}.p + {di}, {source0}.p + {si}, {n} * sizeof(*{d}.p)); }} }})");
    return new Expr(code, "void");
  }

  // Root.Random.shuffle(array or string variable)
  Expr ShuffleCall(List<Node> args, Scope scope, Node at) {
    if (args.Count != 1 || args[0].Kind == "Named") {
      throw Error("shuffle takes one collection", at);
    }
    var arg = args[0];
    var value = ExprOf(arg, scope);
    if (IsArr(value.Type)) {
      string code = WithTemp(value, a => $"df_shuffle({a}.p, {a}.len, sizeof(*{a}.p))");
      return new Expr(Need("text", code), "void");
    }
    if (value.Type == "string") {
      if (arg.Kind != "Name" && arg.Kind != "Member") {
        throw Error("shuffle of a string needs a variable to hold the result", at);
      }
      // in place (spec 4.1)
      var target = LValue(arg, scope);
      var (slot, flag) = StrPlace(arg, scope, at)!.Value;
      return new Expr(CheckRaise(Need("text", $"df_str_take({slot}, {flag}, df_str_shuffle({target.Code}))"), "void"), "void");
    }
    throw Error($"shuffle works on arrays and strings, not {value.Type}", at);
  }

  // for (i32 a, string b) in c, for i32 a, string b in c (spec 6.4): over a collection of tuples or structs, the same loop with one item
  // variable, whose parts are declared at the start of the body (a tuple by position, a struct by field order); no tuple is made
  Node DestructuredLoop(Node s, Node varNode, string collectionType) {
    if (varNode.Children.Any(name => name.Children.Any(child => child.Kind == "Counted"))) {
      throw Error("@T x in a for header takes the counted objects of a collection (list<@T>, vec<@T>) or the counted values of a map (map<K, @T>) (spec 12.7)", s);
    }
    string elem = IsArr(collectionType) ? ArrElem(collectionType)
      : IsList(collectionType) ? ListElem(collectionType)
      : IsVec(collectionType) ? VecElem(collectionType)
      : IsView(collectionType) ? ViewElem(collectionType)
      : CustomCollectionElem(collectionType) ?? throw Error($"for a, b in ...: cannot loop over {DisplayName(collectionType)}", s);
    List<string> parts;
    if (IsTuple(elem)) {
      parts = Enumerable.Range(0, TupleElems(elem).Count).Select(index => index.ToString()).ToList();
    } else if (IsStruct(elem)) {
      parts = structs[elem].Fields.Select(field => field.Name).ToList();
    } else {
      throw Error($"for a, b in ...: the items of this collection are {DisplayName(elem)}, which has no parts; a tuple, a struct or the (key, value) entries of a map give several (spec 6.4)", s);
    }
    var names = varNode.Children;
    if (names.Count != parts.Count) {
      string shown = IsTuple(elem) ? "(" + string.Join(", ", TupleElems(elem).Select(e => DisplayName(e.Type))) + ")" : DisplayName(elem);
      throw Error($"the items of this collection have {parts.Count} parts ({shown}): write {parts.Count} names, not {names.Count}", s);
    }
    // &T a on a part (spec 6.4): the item is walked as a read/write borrow (for &var __item) and the part is a &T local on its place
    bool anyWritable = names.Any(name => name.Kind == "WritableVar");
    var partTypes = IsTuple(elem) ? TupleElems(elem).Select(e => e.Type).ToList() : structs[elem].Fields.Select(field => field.Type).ToList();
    string item = "__item" + ++tempCounter;
    var body = Synthetic("Block", s);
    for (int index = 0; index < parts.Count; index++) {
      Node read = Synthetic("Name", s, item);
      foreach (string part in parts[index].Split('.')) {
        read = Synthetic("Member", s, part).Add(read);
      }
      var type = names[index].Children.FirstOrDefault() ?? Synthetic("Type", s, "var");
      var decl = Synthetic("Decl", names[index], names[index].Text);
      if (names[index].Kind == "WritableVar") {
        CheckWritableLoopItem(partTypes[index], names[index], s, "these parts");
        if (CustomMapTypes(collectionType) != null) {
          // the loop reads each entry with next(): a write would change a copy (MapIterator has no writableNext() yet, spec 6.7)
          throw NotSupported("for (k, &v) over a custom map (writableNext() of MapIterator, spec 6.7)", names[index]);
        }
        if (type is { Kind: "Type", Text: "var" }) {
          throw Error($"&{names[index].Text}: a read/write part needs its type, &{DisplayName(partTypes[index])} {names[index].Text} (spec 6.4)", names[index]);
        }
        if (ResolveType(type) != partTypes[index]) {
          throw Error($"&{ResolveType(type)} {names[index].Text}: this part is {DisplayName(partTypes[index])}; a read/write borrow has its exact type (spec 6.4)", names[index]);
        }
        if (!LendsAsAddress(partTypes[index]) || IsFunType(partTypes[index]) || IsTuple(elem) && StructHoldsObjects(partTypes[index])) {
          // an object or an array part: a pointer to its place, so that d = Dog("x") replaces it in the item
          body.Add(Synthetic("PartRef", names[index], names[index].Text).Add(Synthetic("Type", s, partTypes[index])).Add(read));
          continue;
        }
        decl.Add(type).Add(Synthetic("ReadWrite", names[index]));
      } else {
        decl.Add(type);
      }
      body.Add(decl.Add(Synthetic("Init", s).Add(read)));
    }
    foreach (var statement in s.Children.Last().Children) {
      body.Add(statement);
    }
    var loop = Synthetic("For", s).Add(Synthetic(anyWritable ? "WritableVar" : "Var", s, item));
    foreach (var child in s.Children.Skip(1).Take(s.Children.Count - 2)) {
      loop.Add(child);
    }
    return Synthetic("Block", s).Add(loop.Add(body));
  }

  // & on a loop variable (spec 6.4): the item is written where it is; items whose place is not a plain C value are not built yet
  void CheckWritableLoopItem(string itemType, Node name, Node s, string what) {
    if (IsCountedType(itemType) || BoxInner(itemType) != null) {
      throw Error($"for &{name.Text}: {what} are counted (@T); a read/write usage is declared on the collection, list<&@T> (spec 12.7)", name);
    }
    // a string part is replaced in its place (the item keeps the new text, F12); counted and weak parts cannot be in a tuple type yet
    if (IsTuple(itemType) && TupleElems(itemType).Any(elem => IsCountedType(elem.Type) || IsWeakType(elem.Type))) {
      throw NotSupported($"for &{name.Text} on {DisplayName(itemType)} items (tuples of numbers, objects, arrays and plain structs have it; write & on a part)", name);
    }
  }

  // &string v over the string values of a map (spec 6.4): the value lives inside the entry (64 bytes, df_bt_sval), so each pass lends it in a
  // cell of the loop body, put back in the slot when the pass ends (the cleanup also runs on break, continue, return and a raise)
  string StringValueLoopLend(string name, string slot, string pad) {
    NeedChunk("map");
    string cell = "df_svl_" + name + "_" + ++tempCounter;
    return $"{pad}  df_sval_lend {cell} __attribute__((cleanup(df_sval_loop_back))) = {{ {slot}, df_str_dup(df_bt_sval({slot})) }};\n"
      + $"{pad}  df_string* l_{name} = &{cell}.s;\n";
  }

  // the for loops over a vec or a list being compiled: the C variable that points to the counter of open iterators, and the collection
  readonly Dictionary<Node, (string? Counter, Expr Collection)> countedLoops = new();
  readonly Dictionary<Node, string> mapLoopParts = new();   // a loop over m.keys or m.values: which part (CodeGen.Map.cs)

  // for T item in collection { }: arrays by position, strings by character
  void EmitForEach(Node s, StringBuilder sb, Scope scope, int indent) {
    string pad = Pad(indent);
    var varNode = s.Children[0];
    var source = s.Children[1].Children[0];
    var block = s.Children.Last();
    Expr collection;
    // for k in m.keys, for v in m.values, and a view of a map held in a variable: the loop walks the map (CodeGen.Map.cs)
    string? mapPart = null;
    if (countedLoops.TryGetValue(s, out var counted)) {
      collection = counted.Collection;
      mapLoopParts.TryGetValue(s, out mapPart);
    } else if (MapViewOf(source, scope) is (Expr viewMap, bool viewKeys)) {
      collection = viewMap;
      mapPart = viewKeys ? "keys" : "values";
    } else if (source.Kind == "List" && source.Children.Count > 0 && varNode.Kind == "Var") {
      // for i32 k in [0, -1, 1]: an array of the type of the variable; for var k in [...]: the type of the items
      var itemType = varNode.Children.FirstOrDefault();
      collection = ExprOf(source, scope, itemType == null || itemType is { Kind: "Type", Text: "var", Children.Count: 0 }
        ? InferArrayType(source, scope) : $"arr<{ResolveType(itemType)}>");
    } else {
      collection = ExprOf(source, scope);
      if (MapViewKind(collection.Type) is string viewKind) {
        collection = MapOfView(collection);
        mapPart = viewKind == "mapKeys" ? "keys" : "values";
      }
    }
    bool destructure = varNode.Kind == "Destructure";
    if (IsSet(collection.Type)) {
      // a set is walked like the keys of its table (CodeGen.Hset.cs); its items are read-only (spec 6.4)
      if (destructure) {
        throw Error("a set gives one item at a time: for x in s", s);
      }
      if (varNode.Kind == "WritableVar") {
        throw Error("the items of a set are read-only: & is not allowed (spec 6.4); to change an item, remove it and add the new one", s);
      }
      mapPart = "keys";
    }
    if (mapPart != null) {
      mapLoopParts[s] = mapPart;
    }
    string elem;
    bool overMap = IsMap(collection.Type) || IsSet(collection.Type);
    if (mapPart != null && destructure) {
      throw Error($"m.{mapPart} gives one value at a time: for x in m.{mapPart}; for (k, v) in m gives both", s);
    }
    // for (k, &v) in c over a custom map: the value is a borrow that writableNext() gives (spec 6.7), as for the maps of the library
    bool customMapPair = destructure && !overMap && CustomMapTypes(collection.Type) != null && varNode.Children.Count == 2
      && varNode.Children[1].Kind == "WritableVar";
    if (destructure && !overMap && !customMapPair) {
      EmitBlock(DestructuredLoop(s, varNode, collection.Type), sb, scope, indent);   // for (i32 a, string b) in pairs (spec 6.4)
      return;
    }
    if ((overMap || (CustomMapTypes(collection.Type) != null && varNode.Text?.StartsWith("__item") != true)) && !destructure && mapPart == null) {
      throw Error("a map gives (key, value) entries: for (k, v) in m, for (K k, V v) in m or for var (k, v) in m (spec 6.4)", s);
    }
    bool overList = IsList(collection.Type);
    bool overView = IsView(collection.Type);
    bool overVec = IsVec(collection.Type) || overList;   // the list is walked through its nodes: its own loop below
    if ((overVec || overMap) && counted.Counter == null) {
      // the loop holds the counter of open iterators of the collection (spec 6.4): it is wrapped in a block whose atEnd gives it back on every
      // way out (the end, break, return, an exception)
      tempCounter++;
      string counter = $"df_open{tempCounter}";
      countedLoops[s] = (counter, collection);
      var release = Synthetic("RawC", s, $"if ({counter}) {{ *{counter} -= 1; }}");
      var wrapper = Synthetic("Block", s).Add(s).Add(Synthetic("AtEnd", s, "drop").Add(Synthetic("Block", s).Add(release)));
      sb.Append($"{pad}{{\n{pad}  df_uns* {counter} = NULL;\n");
      EmitBlock(wrapper, sb, scope, indent + 1);
      sb.Append($"{pad}}}\n");
      countedLoops.Remove(s);
      return;
    }
    bool overArr = IsArr(collection.Type) && !LibraryCode;
    if (overArr && counted.Counter == null) {
      // the loop opens its array in the side table of open iterators (spec 6.4): the atEnd of a block around it closes it on every way out
      NeedChunk("arriter");
      tempCounter++;
      string opened = $"df_open{tempCounter}";
      countedLoops[s] = (opened, collection);
      var release = Synthetic("RawC", s, $"df_ait_close({opened});");
      var wrapper = Synthetic("Block", s).Add(s).Add(Synthetic("AtEnd", s, "drop").Add(Synthetic("Block", s).Add(release)));
      sb.Append($"{pad}{{\n{pad}  const void* {opened} = NULL;\n");
      EmitBlock(wrapper, sb, scope, indent + 1);
      sb.Append($"{pad}}}\n");
      countedLoops.Remove(s);
      return;
    }
    string? customElem = overVec || overView || overMap ? null : CustomCollectionElem(collection.Type);
    if (customElem != null && counted.Counter == null) {
      // a custom collection: the iterator is an owned variable of a block around the loop, so it ends (and gives back the counter of open
      // iterators, spec 6.4) on every way out
      tempCounter++;
      string iteratorName = $"__iter{tempCounter}";
      countedLoops[s] = (iteratorName, collection);
      var getIterator = Synthetic("Call", s).Add(Synthetic("Member", s, "getIterator").Add(source)).Add(Synthetic("Args", s));
      var declaration = Synthetic("Decl", s, iteratorName).Add(Synthetic("Type", s, "var")).Add(Synthetic("Init", s).Add(getIterator));
      EmitBlock(Synthetic("Block", s).Add(declaration).Add(s), sb, scope, indent);
      countedLoops.Remove(s);
      return;
    }
    if (overMap) {
      elem = mapPart == "values" ? MapValue(collection.Type) : MapKey(collection.Type);
    } else if (overView) {
      elem = ViewElem(collection.Type);
    } else if (overList) {
      elem = ListElem(collection.Type);
    } else if (overVec) {
      elem = VecElem(collection.Type);
    } else if (customElem != null) {
      elem = customElem;
    } else if (IsArr(collection.Type)) {
      elem = ArrElem(collection.Type);
    } else if (collection.Type == "string") {
      elem = "char";
    } else {
      throw Error($"cannot loop over {collection.Type} yet", s);
    }
    // a collection of counted objects: the loop variable is the object of each box; the collection keeps its usage and cannot change while
    // the loop runs (spec 6.4), so the variable needs no usage of its own (spec 12.7)
    string? boxedElem = BoxInner(elem) != null ? elem : null;
    if (boxedElem != null) {
      elem = BoxInner(boxedElem)!;
    } else if (varNode.Children.Any(child => child.Kind == "Counted")) {
      throw Error("for @T x in c is a loop over a collection of counted objects (list<@T>, vec<@T>, spec 12.7)", s);
    }
    // the loop variables: (the name, its type, the type of what it gets)
    var loopVars = new List<(Node Node, string Type, string Elem)>();
    var countedVars = new HashSet<Node>();   // the variables that get counted objects: @T x or var x, never a plain T x (spec 12.7)
    if (customMapPair) {
      var (customKey, customValue) = CustomMapTypes(collection.Type)!.Value;
      var pairNames = varNode.Children;
      if (pairNames.Any(name => name.Children.Any(child => child.Kind == "Counted"))) {
        throw Error("@T x in a for header takes the counted objects of a collection (list<@T>, vec<@T>) or the counted values of a map (map<K, @T>) (spec 12.7)", s);
      }
      if (pairNames[0].Kind == "WritableVar") {
        throw Error("the keys of a map are read-only: & on the key is not allowed (spec 6.4); to change a key, remove the entry and add it again", s);
      }
      CheckWritableLoopItem(customValue, pairNames[1], s, "the values of this map");
      loopVars.Add((pairNames[0], "", customKey));
      loopVars.Add((pairNames[1], "", customValue));
    } else if (overMap && mapPart == null) {
      var names = varNode.Children;
      if (names.Count != 2) {
        throw Error("a map gives two values per entry: for (k, v) in m", s);
      }
      if (names[0].Kind == "WritableVar") {
        throw Error("the keys of a map are read-only: & on the key is not allowed (spec 6.4); to change a key, remove the entry and add it again", s);
      }
      if (names[1].Kind == "WritableVar") {
        CheckWritableLoopItem(MapValue(collection.Type), names[1], s, "the values of this map");
      }
      if (names[0].Children.Any(child => child.Kind == "Counted")) {
        throw Error("the keys of a map are not counted: @ goes on the value, for (k, @T v) in m (spec 12.7)", s);
      }
      if (names[1].Children.Any(child => child.Kind == "Counted") && BoxInner(MapValue(collection.Type)) == null) {
        throw Error("for (k, @T v) in m is a loop over a map of counted values (map<K, @T>, spec 12.7)", s);
      }
      loopVars.Add((names[0], "", MapKey(collection.Type)));
      loopVars.Add((names[1], "", BoxInner(MapValue(collection.Type)) ?? MapValue(collection.Type)));   // map<K, @T>: the object or the value of each box
      if (BoxInner(MapValue(collection.Type)) != null) {
        countedVars.Add(names[1]);
      }
    } else {
      if (varNode.Kind == "WritableVar") {
        if (collection.Type == "string" || mapPart == "keys") {
          throw Error(collection.Type == "string" ? "the characters of a string are copies: & is not allowed in for c in text (spec 6.4)"
            : "the keys of a map are read-only: & on the key is not allowed (spec 6.4)", s);
        }
        if (overView) {
          throw Error("a view is always read-only: for &x over a view is not allowed (spec 6.5); loop over the collection, or copy the view with !", s);
        }
        if (customElem != null && CustomMapTypes(collection.Type) != null) {
          throw NotSupported("for &v over the values of a custom map (writableNext() of MapIterator, spec 6.7)", s);
        }
        if (!varNode.Text!.StartsWith("__item")) {   // the hidden item of for (&T a, b) in c: each part is checked on its own
          CheckWritableLoopItem(boxedElem ?? elem, varNode, s, mapPart == "values" ? "the values of this map" : "the items of this collection");
        }
      }
      loopVars.Add((varNode, "", elem));
      if (boxedElem != null) {
        countedVars.Add(varNode);
      }
    }
    var innerScope = new Scope(scope);
    for (int index = 0; index < loopVars.Count; index++) {
      var (node, _, itemType) = loopVars[index];
      string declared = itemType;
      if (node.Children.Count > 0 && !(node.Children[0] is { Kind: "Type", Text: "var" })) {
        declared = ResolveType(node.Children[0]);
        if (countedVars.Contains(node) && IsClass(declared) && !node.Children.Any(child => child.Kind is "Counted" or "Weak")) {
          throw Error(overMap ? $"the values of this map are counted and cannot be borrowed: the loop variable is @{DisplayName(declared)} {node.Text} or var {node.Text} (spec 12.7)"
            : $"the items of this collection are counted and cannot be borrowed: the loop variable is @{DisplayName(declared)} {node.Text} or var {node.Text} (spec 12.7)", s);
        }
        if (declared != itemType && !ForAssignable(declared, itemType)) {   // the items convert to the type of the variable (spec 10)
          throw Error(overMap
            ? $"the 'for' variable '{node.Text}' is {declared}, but the {(index == 0 ? "keys" : "values")} are {itemType}"
            : $"the 'for' variable is {declared}, but the items are {itemType}", s);
        }
      }
      CheckNotShadowing(node.Text!, scope, s);
      if (overMap && index == 1 && node.Text == loopVars[0].Node.Text) {
        throw Error($"the key and the value cannot both be called '{node.Text}'", s);
      }
      if (node.Kind == "WritableVar") {
        if (declared != itemType) {
          throw Error($"for &{DisplayName(declared)} {node.Text}: the items are {DisplayName(itemType)}; a read/write borrow has their exact type (spec 6.4)", s);
        }
        // &T x: x is the place of the item, written in place (spec 6.4); what it owns ends when x is assigned, as with a & parameter (13.1)
        innerScope.Vars[node.Text!] = new VarInfo(declared, $"(*l_{node.Text})", false) {
          RefSlot = IsClass(declared) || IsArr(declared) || declared == "string", OwnsTuple = TupleHoldsArrays(declared),
          // a tuple item with a struct of objects as a part: x.0 = Pet(...) replaces that part, the old one ends (F12)
          OwnsStruct = StructHoldsObjects(declared) || IsTuple(declared) && TupleElems(declared).Any(part => StructHoldsObjects(part.Type)), IsWritable = true
        };
      } else {
        // for x in c: a read-only lend of the item, as a plain parameter (spec 6.4, 13.1): no field writes, only unrestricted methods; &x writes
        innerScope.Vars[node.Text!] = new VarInfo(declared, "v_" + node.Text, false) {
          ReadOnlyString = IsStrItem(declared), ReadOnlyRef = !LibraryCode && (IsClass(declared) || IsArr(declared)), ReadOnlyStruct = !LibraryCode && IsStruct(declared),
          LoopVar = true
        };
      }
      loopVars[index] = (node, declared, itemType);
    }
    string type = loopVars[0].Type;
    string cname = "v_" + loopVars[0].Node.Text;
    bool writableItem = boxedElem != null && writableBoxes.Contains(boxedElem);
    // list<@T>, vec<@T>, m.values of a map<K, @T>: the loop variable is a read-only usage of each object, so it can be given to a counted
    // receiver (keep(dog), @Dog d = dog, d.usersCount, spec 12.7); the collection keeps the usage of the item. Counted values (list<@i32>)
    // stay a copy of the value
    bool countedItem = !writableItem && boxedElem != null && !IsCountedValueType(elem) && varNode.Kind == "Var" && loopVars.Count == 1
      && (!overMap || mapPart == "values") && !overView && customElem == null;
    if (writableItem || countedItem) {
      // list<&@T>: the loop variable is read/write and can be enforced (its lock, spec 12.7); the collection keeps the usage of the item
      innerScope.Vars[loopVars[0].Node.Text!] = new VarInfo(type, cname, false) { IsCounted = true, IsWritable = writableItem, BorrowsUsage = true };
    }
    // for (k, @T v) in m, for (k, var v) in m over a map<K, @T>: the value is a usage of each object, as above (spec 12.7)
    string? pairBox = overMap && mapPart == null && BoxInner(MapValue(collection.Type)) is string pairInner && !IsCountedValueType(pairInner)
      && loopVars[1].Node.Kind == "Var" ? MapValue(collection.Type) : null;
    if (pairBox != null) {
      innerScope.Vars[loopVars[1].Node.Text!] = new VarInfo(loopVars[1].Type, "v_" + loopVars[1].Node.Text, false) {
        IsCounted = true, IsWritable = writableBoxes.Contains(pairBox), BorrowsUsage = true
      };
    }
    var body = PrepareFrame(LoopStatements(block.Children), innerScope, FrameKind.LoopBody);
    bool cleanup = body.AtEnds.Count > 0;

    tempCounter++;
    string whole = $"df_coll{tempCounter}";
    string position = $"df_pos{tempCounter}";
    string byteOffset = $"df_off{tempCounter}";
    string wholeType = CType(collection.Type);

    sb.Append($"{pad}{{\n");
    int inner = indent + 1;
    string innerPad = Pad(inner);
    if (cleanup) {
      EmitHoists(body, sb, innerPad);
    }
    if (customElem == null) {
      sb.Append($"{innerPad}{wholeType} {whole} = {(overVec || overView || overMap ? NullChecked(collection.Code, collection.Type) : collection.Code)};\n");
    }
    if (overVec || overMap) {
      sb.Append($"{innerPad}{counted.Counter} = &{whole}->{VecField(collection.Type, "iteratorCounter")};\n{innerPad}*{counted.Counter} += 1;\n");
    }
    if (overArr) {
      sb.Append($"{innerPad}{counted.Counter} = {whole}.p;\n{innerPad}df_ait_open({counted.Counter});\n");   // closed by the block around (above)
    }
    string iteration = "";
    if (customElem != null) {
      // the iterator was asked for once, in the block around the loop; each pass calls next() and stops when isValid is false
      var iterator = ExprOf(Synthetic("Name", s, counted.Counter!), scope);
      // for &x: writableNext() gives the address of each item (spec 6.7); its default raises at the first call, at the start of the loop
      bool writableStep = varNode.Kind == "WritableVar" && CustomMapTypes(collection.Type) == null || customMapPair;
      var step = ObjectCall(iterator, writableStep ? "writableNext" : "next", new List<Node>(), scope, s) ?? throw Error("no next()", s);
      string tuple = $"df_step{tempCounter}";
      iteration = customMapPair
        ? $"({{ {CType(step.Type)} {tuple} = {step.Code}; if (!{tuple}.e2) {{ break; }} {tuple}; }})"   // (key, &value, isValid)
        : CustomMapTypes(collection.Type) != null
        ? $"({{ {CType(step.Type)} {tuple} = {step.Code}; if (!{tuple}.e2) {{ break; }} ({CType(customElem)}){{ {tuple}.e0, {tuple}.e1 }}; }})"   // (key, value)
        : $"({{ {CType(step.Type)} {tuple} = {step.Code}; if (!{tuple}.e1) {{ break; }} {tuple}.e0; }})";
    }
    // the body can change the collection: the loop variable keeps a copy of its text (spec 4, CodeGen.StringArgs.cs)
    void KeepText(Node variable, string variableType, string itemType) {
      if (variableType is "string" or "string?" && itemType == variableType && LoopTextChanged(source, collection, block.Children, variable.Text!, scope, customElem != null)) {
        string slot = variableType == "string" ? $"v_{variable.Text}" : $"v_{variable.Text}.val";
        sb.Append($"{innerPad}  df_string df_keep_{variable.Text} __attribute__((cleanup(df_str_keep_end))) = df_str_dup({slot});\n");
        sb.Append($"{innerPad}  {slot} = df_keep_{variable.Text};\n");
      }
    }
    string itemCode;
    string loop;
    string? keptText = null;
    if (collection.Type == "string") {
      Need("text", "");
      if (LoopTextChanged(source, collection, block.Children, null, scope, false)) {
        sb.Append($"{innerPad}df_string df_keep{tempCounter} __attribute__((cleanup(df_str_keep_end))) = df_str_dup({whole});\n{innerPad}{whole} = df_keep{tempCounter};\n");
      }
      // a block string is read from a copy of its text, freed after the loop
      string text = NewTemp();
      keptText = NewTemp();
      sb.Append($"{innerPad}char* {keptText} = NULL;\n{innerPad}df_sv {text} = df_view_keep({whole}, &{keptText});\n");
      sb.Append($"{innerPad}uint64_t {byteOffset} = 0;\n");
      loop = $"for (uint64_t {position} = 0; {byteOffset} < {text}.len; {position}++)";
      itemCode = $"df_utf8_next({text}.p, {text}.len, &{byteOffset})";
    } else if (customElem != null) {
      loop = "for (;;)";
      itemCode = iteration;
    } else if (overMap) {
      // the entries in key order: the null key first, then the leaves (spec 6.8.4.1)
      NeedMapChunk(collection.Type);
      loop = EntryLoop(whole, collection.Type, position);
      itemCode = mapPart == "values" ? ReadSlot(collection.Type, CursorValue(whole, collection.Type, position)) : CursorKey(collection.Type, position);
    } else if (overView) {
      (loop, itemCode) = ViewLoop(collection.Type, whole, position, sb, innerPad);
    } else if (overList) {
      loop = $"for ({ListNode(collection.Type)}* {position} = {whole}->{VecField(collection.Type, "first")}; {position} != NULL; {position} = {position}->next)";
      itemCode = $"{position}->value";
    } else if (overVec) {
      loop = $"for (df_uns {position} = 0; {position} < {whole}->{VecField(collection.Type, "count")}; {position}++)";
      itemCode = $"{whole}->{VecField(collection.Type, "items")}.p[{position}]";
    } else {
      loop = $"for (df_uns {position} = 0; {position} < {whole}.len; {position}++)";
      itemCode = $"{whole}.p[{position}]";
    }
    sb.Append($"{innerPad}{loop} {{\n");
    if (cleanup) {
      sb.Append($"{innerPad}  {body.RanFlag} = true;\n");
    }
    if (writableItem || countedItem) {
      sb.Append($"{innerPad}  df_rc* {cname} = ({itemCode})->{BoxField(boxedElem!)};\n");
    } else {
      if (boxedElem != null) {
        itemCode = IsCountedValueType(elem)
          ? CellRead($"(({itemCode}) != NULL ? ({itemCode})->{BoxField(boxedElem)} : NULL)", elem)   // a counted value item; an empty slot reads as zero (spec 12.7)
          : $"DF_RC_OBJ({CType(elem)}, ({itemCode})->{BoxField(boxedElem)})";
      }
      if (customMapPair) {
        // the key is a copy, the value the place writableNext() gives (spec 6.7)
        string pair = $"df_pair{tempCounter}";
        var (keyNode, keyType, keyElem) = loopVars[0];
        sb.Append($"{innerPad}  __auto_type {pair} = {itemCode};\n");
        sb.Append($"{innerPad}  {CType(keyType)} v_{keyNode.Text} = {ForConvert(new Expr($"{pair}.e0", keyElem), keyType, s)};\n");
        sb.Append($"{innerPad}  {CType(loopVars[1].Type)}* l_{loopVars[1].Node.Text} = {pair}.e1;\n");
      } else if (loopVars[0].Node.Kind == "WritableVar" && mapPart == "values" && MapValue(collection.Type) == "string") {
        sb.Append(StringValueLoopLend(loopVars[0].Node.Text!, CursorValue(whole, collection.Type, position), innerPad));   // for &string v in m.values (spec 6.4)
      } else if (loopVars[0].Node.Kind == "WritableVar" && customElem != null) {
        sb.Append($"{innerPad}  {CType(type)}* l_{loopVars[0].Node.Text} = {itemCode};\n");   // writableNext() gives the place of the item (spec 6.7)
      } else if (loopVars[0].Node.Kind == "WritableVar") {
        sb.Append($"{innerPad}  {CType(type)}* l_{loopVars[0].Node.Text} = &({itemCode});\n");   // for &T x in c: the place of the item (spec 6.4)
      } else {
        sb.Append($"{innerPad}  {CType(type)} {cname} = {ForConvert(new Expr(itemCode, elem), type, s)};\n");
        KeepText(loopVars[0].Node, type, elem);
      }
    }
    if (overMap && mapPart == null) {
      var (valueNode, valueType, valueElem) = loopVars[1];
      var slotValue = UnboxRead(new Expr(ReadSlot(collection.Type, CursorValue(whole, collection.Type, position)), MapValue(collection.Type)));   // spec 12.7
      if (valueNode.Kind == "WritableVar" && MapValue(collection.Type) == "string") {
        sb.Append(StringValueLoopLend(valueNode.Text!, CursorValue(whole, collection.Type, position), innerPad));   // spec 6.4
      } else if (valueNode.Kind == "WritableVar") {
        sb.Append($"{innerPad}  {CType(valueType)}* l_{valueNode.Text} = &({ReadSlot(collection.Type, CursorValue(whole, collection.Type, position))});\n");   // spec 6.4
      } else if (pairBox != null) {
        sb.Append($"{innerPad}  df_rc* v_{valueNode.Text} = ({ReadSlot(collection.Type, CursorValue(whole, collection.Type, position))})->{BoxField(pairBox)};\n");
      } else {
        sb.Append($"{innerPad}  {CType(valueType)} v_{valueNode.Text} = {ForConvert(new Expr(slotValue.Code, valueElem), valueType, s)};\n");
        KeepText(valueNode, valueType, valueElem);
      }
    }
    var before = assign.Clone();
    loopDepth++;
    EmitFrameBody(body, sb, inner + 1);
    loopDepth--;
    assign = before;
    sb.Append($"{innerPad}}}\n");
    if (cleanup) {
      EmitLoopTail(body, sb, inner);
    }
    if (keptText != null) {
      sb.Append($"{innerPad}free({keptText});\n");
    }
    if (collection.Type == "string" && collection.Fresh) {
      sb.Append($"{innerPad}df_str_free({whole});\n");   // the new string the loop went through (a return out of the loop leaves it)
    }
    sb.Append($"{pad}}}\n");
  }
}
