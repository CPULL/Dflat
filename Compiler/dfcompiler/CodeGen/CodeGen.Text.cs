using dfparser;

namespace dfcompiler;

// String, char, date and time functions (spec 3.3, 4.1, 4.2): calls on a value, "text".Trim(), c.IsDigit(), d.addDays(3).
public sealed partial class CodeGen {
  readonly HashSet<string> needs = new();          // runtime parts used: "text", "date"
  readonly HashSet<string> unicodeNeeds = new();   // Unicode tables used (UnicodeTables)

  void NeedChunk(string key) {
    if (key.StartsWith("u:")) {
      unicodeNeeds.Add(key[2..]);
      return;
    }
    needs.Add(key);
    if (key is "date" or "numfmt" or "strfmt") {
      needs.Add("text");
    }
    if (key == "strfmt") {
      unicodeNeeds.Add("space");
    }
    if (key == "cpromise") {
      needs.UnionWith(new[] { "tasks", "arriter" });   // the async operations of a C library (spec 22.9): the promises, the lock of the arrays
    }
    if (key == "ioasync") {
      needs.UnionWith(new[] { "io", "tasks", "arriter" });   // readAsync: the streams, the promises, the lock of the buffer
    }
    if (key == "hmap") {
      needs.Add("hash");   // the hash functions of the keys (RuntimeHash.cs)
    }
  }

  // marks a runtime part as used and returns the code
  string Need(string key, string code) {
    NeedChunk(key);
    return code;
  }

  // the C source of the optional runtime parts, after the base runtime
  string OptionalRuntime() {
    var tables = new HashSet<string>(unicodeNeeds);
    if (needs.Contains("text")) {
      tables.UnionWith(new[] { "trim", "toupper", "tolower" });
    }
    var sb = new System.Text.StringBuilder();
    if (tables.Count > 0) {
      sb.Append(UnicodeTables.Generate(tables));
    }
    if (needs.Contains("text")) {
      sb.Append(RuntimeText.Source);
    }
    if (needs.Contains("sort")) {
      sb.Append(RuntimeSort.Source);
    }
    if (needs.Contains("ptrack")) {
      sb.Append(RuntimePtrTrack.Source);   // spec 12.1: the pointer fields of tracked structs
    }
    if (needs.Contains("arriter")) {
      sb.Append(RuntimeArrIter.Source);   // spec 6.4: the open iterators and views of arr
    } else {
      sb.Append("#define df_ait_free(p) free(p)\n");   // no array is ever open: an array that ends frees its block at once
      sb.Append("#define df_buf_locked(p) false\n");   // ... and no async read holds one (stdlib 6.8.5)
    }
    if (needs.Contains("ptrarr")) {
      sb.Append(RuntimePtrArr.Source);   // spec 12.1: the owned items of arrays of pointers, the persistent arrays
    }
    if (needs.Contains("map")) {
      sb.Append(RuntimeMap.Source);
    }
    if (needs.Contains("hash")) {
      sb.Append(RuntimeHash.Source);
    }
    if (needs.Contains("hmap")) {
      sb.Append(RuntimeHmap.Source);
    }
    if (needs.Contains("strfmt")) {
      sb.Append(RuntimeStringFormat.Source);
    }
    if (needs.Contains("date")) {
      sb.Append(RuntimeDate.Source);
    }
    if (needs.Contains("numfmt")) {
      sb.Append(RuntimeNumber.Source);
    }
    if (needs.Contains("io")) {
      sb.Append(RuntimeIO.Source);
    }
    if (needs.Contains("exec")) {
      sb.Append(RuntimeExec.Source);
    }
    if (needs.Contains("tasks")) {
      sb.Append(RuntimeTasks.Source);   // spec 20.1: the tasks (with DF_TASKS)
    }
    if (needs.Contains("ioasync")) {
      sb.Append(RuntimeIoAsync.Source);   // stdlib 6.8.5, spec 20.18: readAsync (after io, tasks and arriter)
    }
    if (needs.Contains("cpromise")) {
      sb.Append(RuntimeCPromise.Source);   // spec 22.9: the async operations of a C library (after tasks and arriter)
    }
    return sb.ToString();
  }

  // ---------------------------------------------------------------- function tables

  // properties, not fields: the library tables are built in static initializers of several files
  static string[] TextNeed => new[] { "text" };
  static string[] DateNeed => new[] { "date" };
  static string[] NoParams => Array.Empty<string>();

  // type → function name → overloads (the receiver is not in Params)
  static readonly Dictionary<string, Dictionary<string, List<StdFun>>> Methods = BuildMethods();

  static StdFun Fun(string ret, string cname, string[] ps, string tail = "", string[]? needs = null, string? silent = null) {
    return new StdFun(ps, ret, cname, false, 0, tail, silent, needs);
  }

  static Dictionary<string, Dictionary<string, List<StdFun>>> BuildMethods() {
    var table = new Dictionary<string, Dictionary<string, List<StdFun>>>();
    void Add(string type, string name, StdFun fun) {
      if (!table.TryGetValue(type, out var byName)) {
        byName = new Dictionary<string, List<StdFun>>();
        table[type] = byName;
      }
      if (!byName.TryGetValue(name, out var overloads)) {
        overloads = new List<StdFun>();
        byName[name] = overloads;
      }
      overloads.Add(fun);
    }

    // strings (spec 4.2)
    Add("string", "trim", Fun("string", "df_str_trim", NoParams, needs: TextNeed));
    Add("string", "trim", Fun("string", "df_str_trim_set", new[] { "string" }, needs: TextNeed));
    Add("string", "trimLeft", Fun("string", "df_str_trim_left", NoParams, needs: TextNeed));
    Add("string", "trimLeft", Fun("string", "df_str_trim_left_set", new[] { "string" }, needs: TextNeed));
    Add("string", "trimRight", Fun("string", "df_str_trim_right", NoParams, needs: TextNeed));
    Add("string", "trimRight", Fun("string", "df_str_trim_right_set", new[] { "string" }, needs: TextNeed));
    Add("string", "substr", Fun("string", "df_str_substr", new[] { "uns", "uns" }, needs: TextNeed));
    Add("string", "replace", Fun("string", "df_str_replace", new[] { "string", "string" }, "true", TextNeed));
    Add("string", "replace", Fun("string", "df_str_replace", new[] { "string", "string", "bool" }, needs: TextNeed));
    foreach (var (name, cname) in new[] {
      ("indexOf", "df_str_indexof"), ("lastIndexOf", "df_str_lastindexof")
    }) {
      foreach (var (val, suffix) in new[] { ("string", ""), ("char", "_c") }) {
        Add("string", name, Fun("int", cname + suffix, new[] { val }, "true", TextNeed));
        Add("string", name, Fun("int", cname + suffix + "_from", new[] { val, "uns" }, "true", TextNeed));
        Add("string", name, Fun("int", cname + suffix + "_from", new[] { val, "uns", "bool" }, needs: TextNeed));
        Add("string", name, Fun("int", cname + suffix, new[] { val, "bool" }, needs: TextNeed) with { Names = new[] { "val", "caseSensitive" }, NamedOnly = true });
      }
    }
    foreach (var (name, cname) in new[] {
      ("contains", "df_str_contains"), ("startsWith", "df_str_startswith"), ("endsWith", "df_str_endswith")
    }) {
      Add("string", name, Fun("bool", cname, new[] { "string" }, "true", TextNeed));
      Add("string", name, Fun("bool", cname, new[] { "string", "bool" }, needs: TextNeed));
    }
    Add("string", "split", Fun("arr<string>", "df_str_split", new[] { "string" }, needs: TextNeed));
    Add("string", "toLower", Fun("string", "df_str_tolower", NoParams, needs: TextNeed));
    Add("string", "toUpper", Fun("string", "df_str_toupper", NoParams, needs: TextNeed));
    Add("string", "padLeft", Fun("string", "df_str_pad_left", new[] { "uns" }, "32u", TextNeed));
    Add("string", "padLeft", Fun("string", "df_str_pad_left", new[] { "uns", "char" }, needs: TextNeed));
    Add("string", "padRight", Fun("string", "df_str_pad_right", new[] { "uns" }, "32u", TextNeed));
    Add("string", "padRight", Fun("string", "df_str_pad_right", new[] { "uns", "char" }, needs: TextNeed));
    Add("string", "insert", Fun("string", "df_str_insert", new[] { "uns", "string" }, needs: TextNeed));
    Add("string", "remove", Fun("string", "df_str_remove", new[] { "uns", "uns" }, needs: TextNeed));
    Add("string", "replaceAt", Fun("string", "df_str_replace_at", new[] { "uns", "uns", "string" }, needs: TextNeed));
    Add("string", "append", Fun("string", "df_str_append_new", new[] { "string" }, needs: TextNeed));
    Add("string", "prepend", Fun("string", "df_str_prepend", new[] { "string" }, needs: TextNeed));
    Add("string", "toCStr", Fun("arr<u8>", "df_str_tocstr", NoParams, "0", TextNeed));
    Add("string", "toCStr", Fun("arr<u8>", "df_str_tocstr", new[] { "StringEncoding" }, needs: TextNeed));

    // chars (spec 4.1)
    foreach (var (name, cname, table2) in new[] {
      ("isLetter", "df_cp_is_letter", "letter"), ("isDigit", "df_cp_is_digit", "digit"),
      ("isLetterOrDigit", "df_cp_is_letterordigit", "letterordigit"), ("isWhiteSpace", "df_cp_is_space", "space"),
      ("isUpper", "df_cp_is_upper", "upper"), ("isLower", "df_cp_is_lower", "lower"),
      ("isHexDigit", "df_cp_is_hexdigit", "hexdigit"), ("isPunctuation", "df_cp_is_punct", "punct"),
      ("isSymbol", "df_cp_is_symbol", "symbol"), ("isControl", "df_cp_is_control", "control"),
      ("isAscii", "df_cp_is_ascii", "ascii")
    }) {
      Add("char", name, Fun("bool", cname, NoParams, needs: new[] { "u:" + table2 }));
    }
    Add("char", "toUpper", Fun("char", "df_cp_toupper", NoParams, needs: new[] { "u:toupper" }));
    Add("char", "toLower", Fun("char", "df_cp_tolower", NoParams, needs: new[] { "u:tolower" }));

    // dates and times (spec 3.3.1, 3.3.2)
    Add("date", "addYears", Fun("date", "df_date_add_years", new[] { "i64" }, needs: DateNeed));
    Add("date", "addMonths", Fun("date", "df_date_add_months", new[] { "i64" }, needs: DateNeed));
    foreach (var (name, unit) in new[] {
      ("Days", "86400000LL"), ("Hours", "3600000LL"), ("Minutes", "60000LL"), ("Seconds", "1000LL"), ("Milliseconds", "1LL")
    }) {
      Add("date", "add" + name, Fun("date", "df_date_add", new[] { "i64" }, unit, DateNeed));
      if (name != "Days") {
        Add("time", "add" + name, Fun("time", "df_time_add", new[] { "i64" }, unit, DateNeed));
      }
    }
    Add("date", "startOfDay", Fun("date", "df_date_startofday", NoParams, needs: DateNeed));

    // parameter names of the spec (4.2), for named arguments
    var names = new Dictionary<string, string[]> {
      ["trim"] = new[] { "c" }, ["trimLeft"] = new[] { "c" }, ["trimRight"] = new[] { "c" },
      ["substr"] = new[] { "start", "len" }, ["replace"] = new[] { "toFind", "replacement", "caseSensitive" },
      ["indexOf"] = new[] { "val", "startPoint", "caseSensitive" }, ["lastIndexOf"] = new[] { "val", "startPoint", "caseSensitive" },
      ["contains"] = new[] { "val", "caseSensitive" }, ["startsWith"] = new[] { "val", "caseSensitive" },
      ["endsWith"] = new[] { "val", "caseSensitive" }, ["split"] = new[] { "separator" },
      ["padLeft"] = new[] { "totalWidth", "paddingChar" }, ["padRight"] = new[] { "totalWidth", "paddingChar" },
      ["toCStr"] = new[] { "encoding" }, ["insert"] = new[] { "pos", "text" }, ["remove"] = new[] { "pos", "len" },
      ["replaceAt"] = new[] { "pos", "len", "text" }, ["append"] = new[] { "text" }, ["prepend"] = new[] { "text" }
    };
    foreach (var entry in table["string"].Where(entry => names.ContainsKey(entry.Key))) {
      for (int index = 0; index < entry.Value.Count; index++) {
        var fun = entry.Value[index];
        if (fun.NamedOnly) {
          continue;   // it says its names
        }
        entry.Value[index] = fun with { Names = names[entry.Key].Take(fun.Params.Length).ToArray() };
      }
    }
    return table;
  }

  // constructors and static functions of date and time (spec 3.3.1, 3.3.2), added to the library table
  static void AddDateStdlib(Action<string, StdFun> add) {
    add("date", Fun("date", "df_date_from_str", new[] { "string" }, needs: DateNeed, silent: "InvalidDateTimeFormatException"));
    add("date", Fun("date", "df_date_from_i64", new[] { "i64" }, needs: DateNeed));
    add("date.fromUnixTime", Fun("date", "df_date_from_i64", new[] { "i64" }, needs: DateNeed));
    add("date.parse", Fun("date", "df_date_parse", new[] { "string" }, "INT64_MIN", DateNeed) with { Names = new[] { "text" } });
    add("date.parse", Fun("date", "df_date_parse_fmt", new[] { "string", "string" }, needs: DateNeed) with { Names = new[] { "text", "format" } });
    add("date.parse", Fun("date", "df_date_parse", new[] { "string", "date" }, needs: DateNeed) with { Names = new[] { "text", "default" } });
    add("date.parse", Fun("date", "df_date_parse_f", new[] { "string", "date", "string" }, needs: DateNeed) with { Names = new[] { "text", "default", "format" } });
    add("time", Fun("time", "df_time_from_str", new[] { "string" }, needs: DateNeed, silent: "InvalidDateTimeFormatException"));
    add("time", Fun("time", "df_time_from_i32", new[] { "i32" }, needs: DateNeed, silent: "OutOfRangeCastException"));
    add("time.parse", Fun("time", "df_time_parse", new[] { "string" }, "-1", DateNeed) with { Names = new[] { "text" } });
    add("time.parse", Fun("time", "df_time_parse_fmt", new[] { "string", "string" }, needs: DateNeed) with { Names = new[] { "text", "format" } });
    add("time.parse", Fun("time", "df_time_parse", new[] { "string", "time" }, needs: DateNeed) with { Names = new[] { "text", "default" } });
    add("time.parse", Fun("time", "df_time_parse_f", new[] { "string", "time", "string" }, needs: DateNeed) with { Names = new[] { "text", "default", "format" } });
  }

  // ---------------------------------------------------------------- calls on values

  // false for paths like Root.Console, date or Status: a type or a namespace, not a value
  bool IsValueReceiver(Node receiver, Scope scope) {
    string? path = Path(receiver);
    if (path == null) {
      return true;
    }
    string[] parts = path.Split('.');
    string first = parts[0];
    // Flags.None.set(Flags.CanRead): an entry of a bitfield is a value
    if (parts.Length == 2 && enums.TryGetValue(first, out var bitfield) && bitfield.Bitfield && scope.Find(first) == null) {
      return true;
    }
    // Store.items.add(x), Store.tally.bump(): a static field reached through its class (spec 11.1)
    if (parts.Length >= 2 && scope.Find(first) == null && classes.TryGetValue(first, out var owner) && FindField(owner, parts[1]) is { IsStatic: true }) {
      return true;
    }
    // a local variable, a field of the class being compiled, or a top-level const
    return scope.Find(first) != null || (currentClass != null && FindField(currentClass, first) != null) || globalConsts.ContainsKey(first) || globals.ContainsKey(first) || importedGlobals.ContainsKey(first)
      || (traits.ContainsKey(first) && scope.Find("this") != null);
  }

  // m.add(->other) and s.add(->other) (spec 6.6): the entries of other move into the collection and other ends (its variable becomes null).
  // Nothing is copied: a string or object key and a string or object value go as they are; when the key is already there the new value
  // wins and the key that came with it ends. A set also takes the items of a vec or a list moved into it
  Expr MovingAdd(Expr receiver, Node gift, Scope scope, Node at) {
    var moved = ExprOf(gift, scope);
    string type = receiver.Type;
    string sourceType = moved.Type;
    bool fromEntries = IsMap(type) ? sourceType == type : IsSet(sourceType) && MapKey(sourceType) == MapKey(type);
    bool fromItems = IsSet(type) && (IsVec(sourceType) && VecElem(sourceType) == MapKey(type) || IsList(sourceType) && ListElem(sourceType) == MapKey(type));
    if (!fromEntries && !fromItems) {
      throw Error(IsMap(type)
        ? $"{DisplayName(type)} takes the entries of another {DisplayName(type)} with ->, not of a {DisplayName(sourceType)} (spec 6.6)"
        : $"{DisplayName(type)} takes with -> a set, an hset, a vec or a list of {DisplayName(MapKey(type))}, not a {DisplayName(sourceType)} (spec 6.6)", gift);
    }
    NeedMapChunk(type);
    string held = NewTemp();
    string source = NewTemp();
    string keyType = MapKey(type);
    var sb = new System.Text.StringBuilder($"({{ {CType(type)} {held} = {NullChecked(receiver.Code, type)}; {CType(sourceType)} {source} = {NullChecked(moved.Code, sourceType)}; ");
    sb.Append($"if ((void*){source} == (void*){held}) {{ df_raise(&df_desc_ModifyingProtectedSourceException, {fn!.NameConst}); {RaiseJump} }} ");
    sb.Append(LockCheck(held, type));
    string key = NewTemp();
    string slot = NewTemp();
    if (fromEntries) {
      string cursor = NewTemp();
      string sourceSlot = NewTemp();
      sb.Append($"{EntryLoop(source, sourceType, cursor)} {{ {CType(keyType)} {key} = {CursorKey(sourceType, cursor)}; ");
      string store = "";
      if (IsMap(type)) {
        string valueType = MapValue(type);
        string value = NewTemp();
        sb.Append($"{SlotC(sourceType)}* {sourceSlot} = {CursorValue(source, sourceType, cursor)}; ");
        if (valueType == "string") {
          sb.Append($"df_string {value} = df_bt_sval_take({sourceSlot}); ");
        } else if (IsClass(valueType)) {
          sb.Append($"{CType(valueType)} {value} = *{sourceSlot}; *{sourceSlot} = NULL; ");
        } else {
          sb.Append($"{CType(valueType)} {value} = *{sourceSlot}; ");
        }
        store = StoreValue(valueType, slot, value);
      }
      sb.Append(GivenKeySlot(held, type, key, slot, at)).Append(store).Append(IsMap(type) ? "" : $"(void){slot}; ").Append("} ");
      // the source keeps nothing: only its nodes go
      sb.Append(IsHmap(sourceType) ? $"df_ht_clear({MapTree(source, sourceType)}); " : $"df_bt_clear({MapTree(source, sourceType)}, {(KeyHasPointer(sourceType) ? "true" : "false")}); ");
    } else {
      string elem = MapKey(type);
      string zero = IsClass(elem) || elem == "string" ? "NULL" : ZeroValue(elem);
      sb.Append(ForEachSourceItem(sourceType, source, "0", SourceLength(sourceType, source), item =>
        $"{{ {CType(elem)} {key} = {item}; {item} = {zero}; {GivenKeySlot(held, type, key, slot, at)}(void){slot}; }} "));
    }
    sb.Append($"df_drop((void*){source}); }})");
    return new Expr(sb.ToString(), "void");
  }

  // the value slot of a key the collection takes as it is (MovingAdd): a string or an object becomes the collection's own, and when the key
  // is already there the one given ends; the other keys are values and are copied
  string GivenKeySlot(string held, string type, string key, string slot, Node at) {
    string keyType = MapKey(type);
    if (IsObjectKey(keyType)) {
      lastKeyGiven = true;
      lastKeyNode = at;
      return ObjectKeySlot(held, type, key, slot, false);
    }
    if (keyType != "string") {
      return MapSlot(held, type, key, slot, false);
    }
    string valueC = SlotC(type);
    string tree = MapTree(held, type);
    string added = NewTemp();
    if (IsHmap(type)) {
      string words = NewTemp();
      return $"{HmapKeySlot(type, key, words)}{valueC}* {slot} = ({valueC}*)df_ht_find({tree}, {words}, {HmapShape(type)}); "
        + $"if ({slot} == NULL) {{ bool {added}; {slot} = ({valueC}*)df_ht_put({tree}, {words}, {HmapShape(type)}, &{added}); }} else {{ df_str_free({key}); }} ";
    }
    return $"{valueC}* {slot} = ({valueC}*){MapFindRaw(held, type, key)}; if ({slot} == NULL) {{ bool {added}; "
      + $"{slot} = ({valueC}*)df_bt_put({tree}, {SortKey(keyType, key)}, {KeyPointer(type, key)}, {MapShape(type)}, &{added}); }} else {{ df_str_free({key}); }} ";
  }

  Expr? TryReceiverCall(Expr receiver, string name, List<Node> args, Scope scope, Node at) {
    if (receiver.Type == "string" && name == "getIterator") {
      return StringIteratorOf(receiver, args, at);   // spec 4.6
    }
    if (FunctionalMembers.Contains(name) && IndexCollectionElem(receiver.Type) != null && at.Line < LibraryLine) {
      return FunctionalCall(receiver, name, args, null, scope, at);   // filter, map, reduce (spec 6.6)
    }
    if (IsBitfield(receiver.Type)) {
      return BitfieldMethod(receiver, name, args, scope, at);
    }
    if ((IsMap(receiver.Type) || IsSet(receiver.Type)) && name == "add" && args.Count == 1 && args[0].Kind == "Gift" && at.Line < LibraryLine) {
      return MovingAdd(receiver, args[0], scope, at);   // m.add(->other), s.add(->other) (spec 6.6)
    }
    if (IsArr(receiver.Type)) {
      return ArrayMethod(receiver, name, args, scope, at);
    }
    if (IsVec(receiver.Type) || IsList(receiver.Type)) {
      CheckCountedItemsMember(ObjInfo(receiver.Type), name, at);   // spec 12.7
      if (name == "fill" && CountedFill(receiver, args, scope, at) is Expr filled) {
        return filled;
      }
    }
    if (IsVec(receiver.Type) && name is "fillAtCapacity" or "resize" && CountedResize(receiver, name, args, scope, at) is Expr resized) {
      return resized;   // spec 12.7
    }
    if (IsVec(receiver.Type) && ItemOwnsParts(VecElem(receiver.Type)) && name is "fillAtCapacity" or "resize" && args.Count > 0 && at.Line < LibraryLine) {
      throw Error($"{name} would put the parts of one tuple or struct in many items: set the items one by one (spec 3.2, 11.1.5.3)", at);
    }
    if (IsVec(receiver.Type) && IsClass(VecElem(receiver.Type)) && name is "fillAtCapacity" or "resize" && args.Count > 0 && args[^1].Kind != "Null") {
      throw Error($"{name} puts the same object in many items: a class instance is not allowed, null is", at);
    }
    if (IsListIterator(receiver.Type) && name.StartsWith("node_") && at.Line >= LibraryLine) {
      return ListIteratorMember(receiver, name, at);
    }
    if (IsList(receiver.Type) && ListMember(receiver, name, args, scope, at) is Expr listCall) {
      return listCall;
    }
    if (IsMap(receiver.Type) && MapMember(receiver, name, args, scope, at) is Expr mapCall) {
      return mapCall;
    }
    if (IsSetIterator(receiver.Type) && name.StartsWith("cur_") && at.Line >= LibraryLine) {
      return SetIteratorMember(receiver, name, at);   // the cursor of setIterator and hsetIterator: only their own code calls them
    }
    if (IsSet(receiver.Type) && name.StartsWith("tree_") && at.Line >= LibraryLine) {
      return SetTreeMember(receiver, name, args, scope, at);   // the C of the methods of the classes set and hset: only their own code calls them
    }
    if (IsVec(receiver.Type) && VecMember(receiver, name, args, scope, at) is Expr vecCall) {
      return vecCall;
    }
    if (IsVec(receiver.Type) && name == "pop") {
      return VecPop(receiver, args, scope, at);
    }
    if (IsVec(receiver.Type) && VecArrayMembers.Contains(name)) {
      return VecArrayMember(receiver, name, args, scope, at);   // on the live items
    }
    if (IsClass(receiver.Type)) {
      return ObjectCall(receiver, name, args, scope, at);
    }
    if (receiver.Type == "string1k?" && name == "toCStr") {
      receiver = new Expr(Convert(receiver, "string1k", at), "string1k");   // a null string1k? is "": its C string holds only the closing 0 (spec 4.5)
    }
    if (receiver.Type == "string1k" && Methods["string"].TryGetValue(name, out var stringOverloads)) {
      // every other string function works on the string it converts to (spec 4.5)
      return StdCall($"string.{name}", stringOverloads, args, scope, at, StrRead(new Expr($"df_s1k_to_str({receiver.Code})", "string", true)));
    }
    if (Methods.TryGetValue(receiver.Type, out var byName) && byName.TryGetValue(name, out var overloads)) {
      return StdCall($"{receiver.Type}.{name}", overloads, args, scope, at, StrRead(receiver));
    }
    return null;
  }

  static readonly (string Name, string Declaration)[] IoEnums = {
    ("DeleteOptions", "bitfield8 DeleteOptions { Recursive: 0, ForceDelete: 1 }"),
    ("OverwriteOptions", "enum OverwriteOptions { None, Overwrite }"),
    ("FileSystemObjectsType", "enum FileSystemObjectsType { Files, Dirs, Both }"),
    ("FileWriteMode", "enum FileWriteMode { CreateOnly, ReplaceOnly, CreateReplace, AppendOnly, CreateAppend }"),
    ("StreamReadWriteAccessMode", "enum StreamReadWriteAccessMode { None, Exclusive, Shared }"),
    ("StreamOpenMode", "enum StreamOpenMode { OpenExisting, CreateOrOpen, CreateIfMissing, CreateOrTruncate, TruncateExisting, CreateOrAppend, AppendExisting }"),
    ("StreamSeekOrigin", "enum StreamSeekOrigin { Begin, CurrentPosition, End }")
  };

  // f.set(Flags.Two) written alone: f = f.set(Flags.Two), so a read-only place is the error of an assignment (spec 3.1.1). A chain written
  // alone (f.set(A).clear(B)) changes nothing: its receiver is a call, not a place
  Node? BitfieldInPlace(Node call, Scope scope) {
    if (call is not { Kind: "Call" } || call.Children[0] is not { Kind: "Member", Text: "set" or "clear" or "toggle" or "setAs" } member
        || member.Children[0].Kind is not ("Name" or "Member" or "Index") || !IsValueReceiver(member.Children[0], scope)
        || !IsBitfield(ExprOf(member.Children[0], scope).Type)) {
      return null;
    }
    var place = member.Children[0];
    if (place.Kind == "Name" && scope.Find(place.Text!) is { IsParam: true, RefSlot: false } param && !param.Own && !param.CName.StartsWith("(*")) {
      throw Error($"'{place.Text}' is a plain parameter: it is read-only, so {member.Text}() alone cannot change it; use the result, or take &{DisplayName(param.Type)} {place.Text} (spec 3.1.1)", call);
    }
    return Synthetic("Assign", call, "=").Add(place).Add(call);
  }

  // set, clear, setAs, toggle, isSet, isAnySet (spec 3.1.1). The ones that change a value return the new value.
  Expr? BitfieldMethod(Expr receiver, string name, List<Node> args, Scope scope, Node at) {
    int expectedArgs = name switch {
      "set" or "clear" or "toggle" or "isSet" or "isAnySet" => 1,
      "setAs" => 2,
      _ => -1
    };
    if (expectedArgs < 0) {
      return null;
    }
    if (args.Count != expectedArgs) {
      throw Error($"{name} takes {(expectedArgs == 1 ? "the flags" : "the flags and a bool")}", at);
    }
    var flags = ExprOf(args[0], scope, receiver.Type);
    if (flags.Type != receiver.Type) {
      throw Error($"{name} needs flags of {receiver.Type}, not {flags.Type}", at);
    }
    string cType = CType(receiver.Type);
    string on = args.Count == 2 ? BoolOf(ExprOf(args[1], scope), at) : "";
    return new Expr(WithTemp(receiver, value => WithTemp(flags, flagsCode => name switch {
      "set" => $"(({cType})({value} | {flagsCode}))",
      "clear" => $"(({cType})({value} & ~{flagsCode}))",
      "toggle" => $"(({cType})({value} ^ {flagsCode}))",
      "setAs" => $"(({on}) ? ({cType})({value} | {flagsCode}) : ({cType})({value} & ~{flagsCode}))",
      "isSet" => $"(({value} & {flagsCode}) == {flagsCode})",
      _ => $"(({value} & {flagsCode}) != 0)"
    })), name.StartsWith("is") ? "bool" : receiver.Type);
  }

  // enums that belong to the library are declared when the program mentions them
  void AddPrelude(Node program) {
    bool Mentions(Node node, Func<Node, bool> test) {
      return test(node) || node.Children.Any(child => Mentions(child, test));
    }
    var declared = program.Children.Where(child => child.Kind == "Enum").Select(child => child.Text).ToHashSet();
    var source = new System.Text.StringBuilder();
    if (!declared.Contains("DayOfWeek")
        && Mentions(program, node => node.Text == "DayOfWeek" || (node.Kind == "Member" && node.Text == "dayOfWeek"))) {
      source.Append("enum DayOfWeek { Monday, Tuesday, Wednesday, Thursday, Friday, Saturday, Sunday }\n");
    }
    // lapse.type (spec 3.4): the values are the codes of the lapse
    if (!declared.Contains("LapseType") && Mentions(program, node => node.Text == "LapseType" || (node.Kind == "Member" && node.Text == "type"))) {
      source.Append("enum LapseType { NullLapse: 0, DateLapse: 2, ClockLapse: 3, YearLapse: 4, ClockOverflow: 7 }\n");
    }
    // Console.Color (stdlib 2): the 16 colours of Console.setColors, in the order of the ANSI colours
    if (!declared.Contains("ConsoleColor") && Mentions(program, node => node.Text == "setColors" || node.Kind is "Member" or "Type" && node.Text is "Color" or "Console.Color" or "Root.Console.Color")) {
      source.Append("enum ConsoleColor { Black, Red, Green, Yellow, Blue, Magenta, Cyan, White, Gray, BrightRed, BrightGreen, BrightYellow, BrightBlue, BrightMagenta, BrightCyan, BrightWhite }\n");
    }
    // the stack trace of an exception (spec 15.2)
    if (!program.Children.Any(child => child.Kind == "Struct" && child.Text == "DebugLine")
        && Mentions(program, node => node.Text == "DebugLine" || node.Kind == "Member" && node.Text == "stackTrace")) {
      source.Append("struct DebugLine { string1k file, uns lineNum, uns column, string1k function }\n");
    }
    if (!declared.Contains("SortDirection") && Mentions(program, node => node.Text == "SortDirection")) {
      source.Append("enum SortDirection { ASC, DESC }" + Environment.NewLine);
    }
    if (!declared.Contains("Keyable") && Mentions(program, node => node.Text == "Keyable")) {
      source.Append("trait Keyable {\n  uns keyUses\n  uns keyHash\n}\n");   // spec 11.2.1: the entries that hold the object as a key, the stored hash
    }
    if (!declared.Contains("Comparable") && Mentions(program, node => node.Text == "Comparable")) {
      source.Append("trait Comparable<T> {\n  public fun int compareTo(T value)\n}\n");   // spec 11.2.1: Comparable alone is Comparable<the class>
    }
    if (!declared.Contains("Registrable") && Mentions(program, node => node.Text == "Registrable")) {
      source.Append("trait Registrable { }\n");   // spec 11.2.1: a trait that extends it has a registry (Registries.cs)
    }
    if (!declared.Contains("SilentException") && Mentions(program, node => node.Text == "SilentException")) {
      source.Append("trait SilentException { }\n");
    }
    // Root.IO.File (spec 17.6.3) is a class written in Dflat (IoPrelude); it needs the string encodings and some Root.IO enums
    var userTypes = program.Children.Where(child => child.Kind is "Class" or "Trait" or "Enum").Select(child => child.Text).ToHashSet();
    // Stream and FileStream (spec 6.8) use File for its exception check and add File.open
    bool usesStreams = !userTypes.Contains("FileStream") && !userTypes.Contains("ConsoleStream")
      && Mentions(program, node => node.Text is "FileStream" or "ConsoleStream" or "Stream" or "open");
    bool usesFile = !userTypes.Contains("File")
      && (usesStreams || Mentions(program, node => node.Text == "File" || (node.Kind == "Member" && node.Text is string member && (member == "File" || IoPathFunctions.Contains(member)))));
    var fileEnums = new HashSet<string> { "DeleteOptions", "OverwriteOptions", "FileSystemObjectsType", "FileWriteMode" };
    if (usesStreams) {
      fileEnums.UnionWith(new[] { "StreamReadWriteAccessMode", "StreamOpenMode", "StreamSeekOrigin" });
    }
    if (!declared.Contains("StringEncoding")
        && (usesFile || Mentions(program, node => node.Text == "StringEncoding" || node.Text == "String.StringEncoding" || (node.Kind == "Member" && node.Text == "toCStr")))) {
      source.Append("enum StringEncoding { UTF8, UTF16, UTF32, UTF16BE, UTF32BE, ASCII, ISO88591 }" + Environment.NewLine);
    }
    // Root.IO enums (spec 17.6.4): the program writes fs.StreamOpenMode.OpenExisting, Root.IO.StreamOpenMode or the bare name
    foreach (var (name, declaration) in IoEnums) {
      if (!declared.Contains(name)
          && ((usesFile && fileEnums.Contains(name)) || Mentions(program, node => node.Text == name || node.Text?.EndsWith("." + name) == true))) {
        source.AppendLine(declaration);
      }
    }
    if (usesFile) {
      source.AppendLine(IoPrelude
        .Replace("//OPEN-STATIC", usesStreams ? IoOpenStatic : "")
        .Replace("//OPEN-OBJECT", usesStreams ? IoOpenObject : ""));
    }
    // promise<T> (spec 20.18): with import Root.Tasks only, since only a wait takes a promise; readAsync and the async methods of a task
    bool sources = TasksMode && !userTypes.Contains("PromiseSource") && Mentions(program, node => node.Text == "PromiseSource");   // spec 20.18.1
    bool promises = TasksMode && !userTypes.Contains("promise") && (usesStreams || sources || Mentions(program, node => node.Text == "promise"));
    if (promises) {
      source.AppendLine(PromisePrelude);
    }
    if (sources) {
      source.AppendLine(PromiseSourcePrelude);
    }
    if (usesStreams) {
      bool readAsync = promises;
      source.AppendLine(IoStreamPrelude
        .Replace("//READ-ASYNC-BASE", readAsync ? IoReadAsyncBase : "")
        .Replace("//READ-ASYNC", readAsync ? IoReadAsync : "")
        .Replace("//ASYNC-CONSOLE", readAsync ? IoConsoleReadAsync : ""));
    }
    // Root.ExecProcess (stdlib 7): RunResult and the run and exec functions are a class written in Dflat (ExecPrelude)
    if (!userTypes.Contains("ExecProcess") && !userTypes.Contains("RunResult")
        && Mentions(program, node => node.Text is "ExecProcess" or "RunResult" || node.Text?.Contains("ExecProcess.") == true || node.Text?.EndsWith(".RunResult") == true)) {
      source.AppendLine(ExecPrelude);
    }
    // Root.Hash (stdlib 8) and Root.Conversion.Base64 (stdlib 9.1): classes written in Dflat (CodeGen.Digests.cs)
    if (!userTypes.Contains("Hash") && Mentions(program, node => node.Text is "Hash" || node.Text?.Contains("Hash.") == true)) {
      source.AppendLine(HashPrelude);
    }
    if (!userTypes.Contains("Base64") && Mentions(program, node => node.Text is "Base64" || node.Text?.Contains("Base64.") == true)) {
      source.AppendLine(Base64Prelude);
    }
    // Root.Tasks (spec 20): the class Task and its enums, written in Dflat (TasksPrelude); only with import Root.Tasks
    if (TasksMode && !userTypes.Contains("Task") && !userTypes.Contains("Thread") && Mentions(program, node => node.Text is "Task" or "Thread" or "RunStatus" or "RunKind"
        or "Signal" or "SignalMode" or "KnownSignals" or "Token" or "Event" or "EventMode" or "EventQueueFullMode")) {
      source.AppendLine(TasksPrelude);
      source.AppendLine(ThreadPrelude);   // spec 20.1 (CodeGen.Threads.cs)
      if (!userTypes.Contains("Signal")) {
        source.AppendLine(SignalsPrelude);   // spec 20.3 (CodeGen.Signals.cs)
      }
      if (!userTypes.Contains("Event")) {
        source.AppendLine(EventsPrelude);   // spec 20.4 (CodeGen.Events.cs)
      }
    }
    // vec<T> (spec 6.8) is a generic class written in Dflat, with the collection traits (CodeGen.Vec.cs)
    if (!userTypes.Contains("vec") && !userTypes.Contains("list") && !userTypes.Contains("map") && Mentions(program, node => node.Text is "vec" or "list" or "map" or "bmap" or "hmap" or "hset" or "View" or "getIterator" or "StringIterator" or "IndexIterator" or "SetIterator" or "IndexCollection" or "MapCollection" or "SetCollection" or "Iterator"
          || (node.Kind == "Type" && node.Text is "set" or "bset")
          || (node.Kind == "Index" && node.Children.Count > 1 && node.Children[1].Kind == "Range"))) {
      // its lines are numbered from LibraryLine so that no warning of this code is shown (Warn) and the errors can be told apart
      // UNS_NONE is the largest uns of the target ("not found"); VEC_DOUBLE_LIMIT is the block size up to which a vec doubles (spec 6.8.2)
      string prelude = (VecPrelude + HmapPrelude + StringIteratorPrelude).Replace("UNS_NONE", NativeUns == "u32" ? "4294967295" : "18446744073709551615")
        .Replace("VEC_DOUBLE_LIMIT", VecDoubleGrowLimit.ToString())
        .Replace("VEC_GROW_EXTRA", VecGrowExtra.ToString())
        .Replace("VEC_GROW_STEP", VecGrowStep.ToString());
      var vecLibrary = new Parser(new Lexer(prelude, LibraryLine).Tokenize()).ParseProgram();
      program.Children.InsertRange(0, vecLibrary.Children);
      vecPrelude = true;
      AddMapDefaults(program);   // the default members of the custom maps (spec 6.7.2, CodeGen.CustomMaps.cs)
    }
    if (source.Length == 0) {
      return;
    }
    var library = new Parser(new Lexer(source.ToString()).Tokenize()).ParseProgram();
    foreach (var child in library.Children.Where(child => child.Kind is "Class" or "Trait" or "Fun" && child.Text != null)) {
      stdlibNames.Add(child.Text!);   // File, FileStream, ExecProcess ...: stdlib, shared with the compiled libraries (spec 15.8)
    }
    foreach (var child in library.Children.Where(child => child.Kind == "Enum" && child.Text != null)) {
      stdlibEnums.Add(child.Text!);   // StringEncoding, FileWriteMode ...: listed in the interface of a library (spec 15.8)
    }
    stdlibNodes.UnionWith(library.Children);   // not the program's: --symbols leaves them out (CodeGen.Symbols.cs)
    program.Children.InsertRange(0, library.Children);
  }
}
