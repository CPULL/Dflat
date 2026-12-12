using System.Text;
using dfparser;

namespace dfcompiler;

// Tuples, multiple return values, multiple assignment and swap.
// A tuple is a C struct { e0, e1, ... }; a function with several return values returns the same kind of struct.
public sealed partial class CodeGen {
  // (a, b, ...): elements are evaluated left to right
  Expr TupleLiteral(Node n, Scope scope, string? expected) {
    List<(string Type, string? Name)>? expectedElems = null;
    if (expected != null && IsTuple(BaseOf(expected))) {
      var candidate = TupleElems(BaseOf(expected));
      if (candidate.Count == n.Children.Count) {
        expectedElems = candidate;
      }
    }
    var values = n.Children.Select((child, index) => LendTupleItem(child, expectedElems?[index].Type, scope) ?? CountedTupleItem(child, expectedElems?[index].Type, scope)
      ?? ExprOf(child, scope, expectedElems?[index].Type)).ToList();
    for (int index = 0; index < values.Count; index++) {
      CheckNotBorrowingFunction(values[index].Type, n.Children[index], scope, "a tuple");
    }
    List<(string Type, string? Name)> elems;
    if (expectedElems != null && values.Zip(expectedElems).All(pair => Assignable(pair.Second.Type, pair.First.Type))) {
      elems = expectedElems;
    } else {
      elems = new List<(string Type, string? Name)>();
      foreach (var (value, index) in values.Select((value, index) => (value, index))) {
        if (value.Type == "null") {
          throw Error("cannot infer the type of null in a tuple; declare the tuple type", n.Children[index]);
        }
        if (value.Type == "void" || IsMulti(value.Type)) {
          throw Error("a tuple element needs a single value", n.Children[index]);
        }
        elems.Add((value.Type, null));
      }
      if (n.Text?.StartsWith("group:") == true && n.Text[6..].Split(',') is var names && names.Length == elems.Count) {
        // a field group read as a value: the tuple has the names of its fields (spec 11.1.4.1)
        elems = elems.Select((elem, index) => (elem.Type, (string?)names[index])).ToList();
      }
    }
    string tupleType = MakeTuple(elems);
    var declarations = new StringBuilder();
    var temps = new List<string>();
    for (int index = 0; index < values.Count; index++) {
      string temp = NewTemp();
      temps.Add(temp);
      string code = StrOwnedAs(values[index], elems[index].Type, Convert(values[index], elems[index].Type, n.Children[index]));
      declarations.Append($"{CType(elems[index].Type)} {temp} = {code}; ");
    }
    return new Expr($"({{ {declarations}({CType(tupleType)}){{ {string.Join(", ", temps)} }}; }})", tupleType);
  }

  // (&items[i], true) for a (&T value, bool isValid) tuple: the address of the place, written through the tuple (spec 3.2, 6.7); the borrow
  // lives as long as the tuple, which follows the rule of the iterators
  Expr? LendTupleItem(Node item, string? expected, Scope scope) {
    if (expected == null || !IsValueLend(expected)) {
      return null;
    }
    var value = TupleItemNode(item);
    if (IsBarePlace(value)) {
      value = Synthetic("WritableAddressOf", value).Add(value);   // (items[i], true): the part says & (spec 3.2, 13.1)
    }
    if (value is not { Kind: "WritableAddressOf", Children.Count: 1 }) {
      throw Error($"this part is a writable borrow, &{DisplayName(expected[1..])}: give it a variable, a field or an item (spec 3.2)", item);
    }
    string lentType = expected[1..];
    CheckWritableLend(value.Children[0], lentType, scope);
    return new Expr(PlaceAddress(value.Children[0], lentType, scope), expected);
  }

  // an item of a tuple literal that is a counted or weak part (spec 3.2, 12.7): its own usage (a new object starts counting, @x adds a user,
  // ->x moves the usage of x, @plain gives plain to the counting system) or its own weak reference (%x); null when the item is a plain one.
  // The part is @T or %T when the tuple type says so, or when the item is written @x or %x
  Expr? CountedTupleItem(Node item, string? expected, Scope scope) {
    var value = TupleItemNode(item);
    // (&@max, 2), (&%max, 2): the writable form of a call argument (f(&@x), spec 12.7); without a tuple type the part is &@T or &%T
    bool rwMarked = value is { Kind: "WritableAddressOf", Children: [{ Kind: "CountedOf" or "WeakOf" }] };
    if (rwMarked) {
      value = value.Children[0];
    }
    bool movedUsage = expected == null && value is { Kind: "Gift", Children.Count: 1 } && CountedRef(value.Children[0], scope) != null;   // ->rc
    if (expected != null && IsCountedType(expected) || expected == null && value.Kind == "CountedOf" || movedUsage) {
      string type;
      if (expected != null) {
        type = CountedBase(expected);
      } else if (CountedRef(value.Children[0], scope) is CountedRefInfo source) {
        type = source.Type;
      } else {
        type = ExprOf(value.Children[0], scope).Type;   // @plain, @Dog(): the type of the object
      }
      if (!IsClass(type) && !IsCountedValueType(type)) {
        throw Error($"@ applies to objects, numbers and strings, not to a {DisplayName(type)} (spec 12.7)", value);
      }
      bool writable = expected != null ? IsWritablePart(expected) : rwMarked;   // a &@T part takes a read/write usage or a new value (spec 12.7)
      string code = IsCountedValueType(type) ? CountedCellValue(value, scope, type, writable, value) : CountedValue(value, scope, type, false, value, writable);
      return new Expr(code, (writable ? "^" : "@") + type, true);
    }
    if (expected != null && IsWeakType(expected) || expected == null && value.Kind == "WeakOf") {
      string type = expected != null ? expected[1..] : (CountedRef(value.Children[0], scope) ?? WeakRef(value.Children[0], scope))?.Type
        ?? throw Error("weak references exist only on counted objects (spec 12.7)", value);
      bool writableWeak = expected != null ? IsWritablePart(expected) : rwMarked;   // a &%T part: made only from a &@T or a &%T (spec 12.7)
      return new Expr(WeakValue(value, scope, type, value, writableWeak), (writableWeak ? "~" : "_") + type, true);
    }
    return null;
  }

  // return a, b: the values are computed left to right into temporaries
  string MultiReturnCode(Node s, Scope scope, StringBuilder sb, string pad) {
    var elems = TupleElems(currentRet!);
    if (s.Children.Count == 1) {
      // forwarding another call with the same return values
      var single = ExprOf(s.Children[0], scope);
      if (IsStruct(single.Type) && Assignable(currentRet!, single.Type)) {
        return Convert(single, currentRet!, s);   // return s: the fields of the struct are the values (spec 11.1.5.8)
      }
      if (single.Type != currentRet) {
        throw Error($"this function returns {elems.Count} values", s);
      }
      return TupleOwnedCode(s.Children[0], single, currentRet!, s);   // the arrays of a call of the library are copied (spec 6.8.1)
    }
    if (s.Children.Count != elems.Count) {
      throw Error($"this function returns {elems.Count} values, not {s.Children.Count}", s);
    }
    var temps = new List<string>();
    var emptied = new List<VarInfo>();   // owned arrays that move out: emptied after every value is computed (return a, a.len)
    var givenObjects = new List<VarInfo>();   // owned objects given as ->T results: emptied the same way
    for (int index = 0; index < elems.Count; index++) {
      string temp = NewTemp();
      temps.Add(temp);
      if (IsCountedType(elems[index].Type)) {
        bool writablePart = currentFun?.WritableCounted.Contains(index) == true;
        sb.Append($"{pad}df_rc* {temp} = {CountedPartReturn(s.Children[index], scope, CountedBase(elems[index].Type), s.Children[index], writablePart)};\n");   // spec 12.7
        continue;
      }
      if (IsWeakType(elems[index].Type)) {
        // return k.lastSeen, n with fun %Dog, i32 f(): one more weak reference for the caller, read/write for &%T (spec 13.1, 12.7)
        sb.Append($"{pad}df_rc* {temp} = {WeakValue(s.Children[index], scope, elems[index].Type[1..], s.Children[index], IsWritablePart(elems[index].Type))};\n");
        continue;
      }
      if (IsValueLend(elems[index].Type)) {
        // a &T result of a value among several: the address of the place (spec 13.1.1)
        string lentType = elems[index].Type[1..];
        var place = s.Children[index];
        CheckWritableLend(place, lentType, scope);
        string address;
        if (place.Kind == "Call") {
          var lentCall = ExprOf(place, scope);
          if (lentCall.Type != lentType) {
            throw Error($"this result lends a {DisplayName(lentType)}, not a {DisplayName(lentCall.Type)}", place);
          }
          address = $"(&{lentCall.Code})";
        } else {
          address = PlaceAddress(place, lentType, scope);
        }
        sb.Append($"{pad}{CType(elems[index].Type)} {temp} = {address};\n");
        continue;
      }
      var value = ExprOf(s.Children[index], scope, elems[index].Type);
      if (elems[index].Type == "string") {
        value = StrReturned(value, s.Children[index], scope);
      }
      if (IsArr(elems[index].Type) && !LibraryCode) {
        if (s.Children[index].Kind == "Name" && scope.Find(s.Children[index].Text!) is { OwnsArray: true, ArrFlag: string flag } mixed) {
          // a local that may borrow (a = b): its own array moves, a borrowed one is copied (spec 6.8.1)
          value = new Expr($"({flag} ? {mixed.CName} : {ArrCloneHelper(elems[index].Type, s)}({mixed.CName}))", elems[index].Type, true);
          emptied.Add(mixed);
        } else if (s.Children[index].Kind == "Name" && scope.Find(s.Children[index].Text!) is { OwnsArray: true } owned) {
          emptied.Add(owned);   // the array moves to the caller (spec 6.8.1)
        } else if (!GivesOwnArray(s.Children[index])) {
          value = new Expr($"{ArrCloneHelper(elems[index].Type, s)}({Convert(value, elems[index].Type, s)})", elems[index].Type, true);   // a copy
        }
      }
      sb.Append($"{pad}{CType(elems[index].Type)} {temp} = {Convert(value, elems[index].Type, s.Children[index])};\n");
      if (IsClass(elems[index].Type) && currentFun?.Gives.Contains(index) == true && s.Children[index].Kind == "Name"
          && scope.Find(s.Children[index].Text!) is { Own: true, IsWeak: false } ownedObject && IsClass(ownedObject.Type)) {
        givenObjects.Add(ownedObject);   // return a, b with ->T results: the objects move to the caller (spec 13.1.1)
      }
    }
    foreach (var given in givenObjects.Distinct()) {
      sb.Append($"{pad}{given.CName} = NULL;\n");   // emptied after every value is computed: its end frees nothing
    }
    foreach (var owned in emptied.Distinct()) {
      string empty = $"{owned.CName}.p = NULL; {owned.CName}.len = 0;";
      sb.Append(owned.ArrFlag != null ? $"{pad}if ({owned.ArrFlag}) {{ {empty} }}\n" : $"{pad}{empty}\n");
    }
    return $"(({CType(currentRet!)}){{ {string.Join(", ", temps)} }})";
  }

  // i32 id, string name = getUser()   |   x, y = y, x   |   existing, _, i32 fresh = f()
  // Every value is evaluated before any target is written.
  void EmitMultiAssign(Node s, StringBuilder sb, Scope scope, string pad) {
    if (s.Children.Count == 3 && s.Children[2] is { Kind: "GroupReceiver" } groupReceiver) {
      EmitHeldGroupAssign(s, groupReceiver, sb, scope, pad);
      return;
    }
    var targets = s.Children[0].Children;
    var values = s.Children[1].Children;
    var resolved = new List<Expr?>();

    if (values.Count == 1 && values[0].Kind == "GroupValue") {
      var source = values[0].Children[0];
      var sourceValue = ExprOf(source, scope);
      if (IsClass(sourceValue.Type) || IsCountedType(sourceValue.Type)) {
        // an object is not a group of values: its fields are written one by one (spec 11.1.4.1)
        var names = values[0].Text!.Split(',');
        bool hasFields = classes.TryGetValue(sourceValue.Type, out var sourceClass) && names.All(field => FindField(sourceClass, field) != null);
        throw Error($"a field group takes a tuple, a struct or another field group, not the object {DisplayName(sourceValue.Type)}"
          + (hasFields ? $": write ({string.Join(", ", names.Select(field => SourceText(source) + "." + field))})" : "") + " (spec 11.1.4.1)", s);
      }
      if (!IsStruct(sourceValue.Type)) {
        // a tuple variable: by the names of the fields of the group
        if (!IsSimpleReceiver(source)) {
          throw NotSupported("Assigning to a field group the result of an expression (use a tuple literal or a variable)", s);
        }
        values = values[0].Text!.Split(',').Select(field => Synthetic("Member", source, field).Add(CopyTree(source))).ToList();
      } else {
        values = new List<Node> { source };   // a struct: its fields in order (spec 11.1.5.8)
      }
    }
    if (values.Count == 1 && targets.Count > 1 && TupleParts(values[0], targets.Count, scope) is List<Node> parts) {
      values = parts;   // i32 total, string name = record: each target takes what T x = record.i would give it (spec 1.5, 3.2)
    }
    if (values.Count == 1 && ExprOf(values[0], scope) is { } single && IsStruct(single.Type)) {
      // a, b = s: the fields of the struct in order (spec 11.1.5.8)
      var fields = StructTupleFields(single.Type, s);
      if (fields.Count != targets.Count) {
        throw Error($"the struct '{single.Type}' has {fields.Count} fields, not {targets.Count}", s);
      }
      string held = NewTemp();
      sb.Append($"{pad}{CType(single.Type)} {held} = {single.Code};\n");
      foreach (var field in fields) {
        resolved.Add(new Expr(StructFieldRead(held, field), field.Type, single.Fresh || field.Type != "string"));
      }
    } else if (values.Count == 1) {
      var value = ExprOf(values[0], scope);
      if (!IsMulti(value.Type)) {
        if (IsTuple(value.Type)) {
          throw Error("tuple destructuring on the left is not supported yet (open item in the spec)", s);
        }
        throw Error($"{targets.Count} targets but only one value", s);
      }
      var elems = TupleElems(value.Type);
      if (elems.Count != targets.Count) {
        throw Error($"the call returns {elems.Count} values, not {targets.Count}", s);
      }
      string temp = NewTemp();
      sb.Append($"{pad}{CType(value.Type)} {temp} = {value.Code};\n");
      for (int index = 0; index < elems.Count; index++) {
        if (IsCountedType(elems[index].Type)) {
          // @Dog a, i32 n = pick(): the target takes the usage the function gave (spec 12.7)
          if (targets[index].Kind == "Discard") {
            sb.Append($"{pad}df_rc_release({temp}.e{index});\n");
            resolved.Add(null);
            continue;
          }
          if (CountedTarget(targets[index], scope) is not (string partType, bool partWritable)) {
            throw Error($"this value is a counted {CountedBase(elems[index].Type)}: its target is a counted variable (@{CountedBase(elems[index].Type)} x) (spec 12.7)", targets[index]);
          }
          if (BaseOf(partType) != BaseOf(CountedBase(elems[index].Type)) && !IsSubtype(CountedBase(elems[index].Type), partType)) {
            throw Error($"this value is a counted {CountedBase(elems[index].Type)}, not a {partType}", targets[index]);
          }
          bool writableResult = values[0] is { Kind: "Call" } rwCall && CalleesOf(rwCall, true) is { Count: > 0 } rwCallees && rwCallees.All(f => f.WritableCounted.Contains(index));
          if (partWritable && !writableResult) {
            throw Error($"this value is a read-only @{CountedBase(elems[index].Type)}: a read/write &@{partType} needs a &@T result (spec 12.7)", targets[index]);
          }
          if (!partWritable && writableResult && BaseOf(partType) == "string") {
            // a @string target of a &@string result: a compact copy, the usage the function gave is released (spec 12.7)
            string copyTemp = NewTemp();
            var source = new CountedRefInfo($"{temp}.e{index}", CountedBase(elems[index].Type), "the result", null, null, true);
            sb.Append($"{pad}df_rc* {copyTemp} = {CopyCell(source, partType)};\n{pad}df_rc_release({temp}.e{index});\n");
            resolved.Add(new Expr(copyTemp, CountedUsageType));
            continue;
          }
          resolved.Add(new Expr($"{temp}.e{index}", CountedUsageType));
          continue;
        }
        if (IsWeakType(elems[index].Type)) {
          // %Dog w, i32 n = recent(): the target takes the weak reference the function gave (spec 13.1, 12.7)
          string weakType = elems[index].Type[1..];
          if (targets[index].Kind == "Discard") {
            sb.Append($"{pad}df_rc_unweak({temp}.e{index});\n");
            resolved.Add(null);
            continue;
          }
          if (WeakTarget(targets[index], scope) is not (string partType, bool partWritable)) {
            throw Error($"this value is a weak reference to a {DisplayName(weakType)}: its target is a weak variable (%{DisplayName(weakType)} x) (spec 12.7)", targets[index]);
          }
          if (!IsSubtype(weakType, partType)) {
            throw Error($"this value is a weak reference to a {DisplayName(weakType)}, not to a {DisplayName(partType)}", targets[index]);
          }
          if (partWritable && !IsWritablePart(elems[index].Type)) {
            throw Error($"this value is a read-only weak reference (%{DisplayName(weakType)}): a &%{DisplayName(partType)} takes one from a &%T result (spec 12.7)", targets[index]);
          }
          resolved.Add(new Expr($"{temp}.e{index}", WeakUsageType));
          continue;
        }
        if (CountedTarget(targets[index], scope) is (string newType, bool newWritable)) {
          // @Dog a, i32 n = make() with fun ->Dog, i32 make(): the given object starts counting, as for @Dog x = make() (spec 12.7)
          bool given = values[0] is { Kind: "Call" } call && CalleesOf(call) is { Count: > 0 } callees && callees.All(f => f.Gives.Contains(index));
          string elem = elems[index].Type;
          if (IsCountedValueType(newType)) {
            resolved.Add(new Expr(NewCell(new Expr($"{temp}.e{index}", elem, true), newType, targets[index]), CountedUsageType));
            continue;
          }
          if (!given || !IsClass(elem) || !IsSubtype(elem, newType)) {
            throw Error($"a counted variable takes a counted value or an object the function gives (->{DisplayName(newType)}) (spec 12.7)", targets[index]);
          }
          resolved.Add(new Expr($"df_rc_new((void*)({temp}.e{index}))", CountedUsageType));
          continue;
        }
        if (IsValueLend(elems[index].Type)) {
          string lentType = elems[index].Type[1..];
          var target = targets[index];
          if (target.Kind == "Decl" && target.Children.Any(child => child.Kind == "ReadWrite")) {
            // &i32 a, string b = k.pick(): a keeps the address of the place, read/write; the lender stays locked until its last use (spec 13.1.1)
            if (TargetType(target, scope) != lentType) {
              throw Error($"this result lends a {DisplayName(lentType)}, not a {DisplayName(TargetType(target, scope)!)}", target);
            }
            CheckNotShadowing(target.Text!, scope, target);
            frames.Peek().Hoisted.TryGetValue(target.Text!, out var hoistedLend);
            VarInfo lendVar;
            if (hoistedLend is { LendPointer: string hoistedPointer }) {
              lendVar = hoistedLend;
              sb.Append($"{pad}{hoistedPointer} = {temp}.e{index};\n");
            } else {
              string pointer = $"l_{target.Text}_{++tempCounter}";
              lendVar = new VarInfo(lentType, $"(*{pointer})", false) { LendPointer = pointer, RefSlot = lentType == "string" };
              sb.Append($"{pad}{CType(lentType)}* {pointer} = {temp}.e{index};\n");
            }
            lendVar.IsLocal = currentFun != null && !fn!.IsMain;
            scope.Vars[target.Text!] = lendVar;
            assign.Unassigned.Remove(lendVar);
            if (!LibraryCode && followingStatements.TryGetValue(target, out var after) && LenderPaths(values[0], scope) is { Count: > 0 } lenders) {
              LockLenders(target, after, lenders, true, true, scope);   // the following statements are recorded for each new variable
            }
            resolved.Add(null);
            continue;
          }
          resolved.Add(new Expr($"(*{temp}.e{index})", lentType, false));   // i32 a, ... = k.pick(): a copy of the value
          continue;
        }
        resolved.Add(new Expr($"{temp}.e{index}", elems[index].Type, true));
      }
    } else {
      if (values.Count != targets.Count) {
        throw Error($"{targets.Count} targets but {values.Count} values", s);
      }
      for (int index = 0; index < values.Count; index++) {
        if (CountedTarget(targets[index], scope) is (string countedType, bool countedWritable)) {
          // @Dog a, @Dog b = x, y and a, b = b, a on counted variables: every usage is taken first (spec 12.7)
          string usage = NewTemp();
          string usageCode = IsCountedValueType(countedType)
            ? CountedCellValue(values[index], scope, countedType, countedWritable, values[index])   // @i32 c, @string t = 5, "five"
            : CountedValue(values[index], scope, countedType, false, values[index], countedWritable);
          sb.Append($"{pad}df_rc* {usage} = {usageCode};\n");
          resolved.Add(new Expr(usage, CountedUsageType));
          continue;
        }
        string? targetType = TargetType(targets[index], scope);
        var value = ExprOf(values[index], scope, targetType);
        if (IsMulti(value.Type)) {
          throw Error("a call with several return values must be the only value", values[index]);
        }
        if (targets[index].Kind == "Discard") {
          if (value.Type != "null") {
            sb.Append($"{pad}(void)({value.Code});\n");
          }
          resolved.Add(null);
          continue;
        }
        string tempType = targetType ?? value.Type;
        string temp = NewTemp();
        string converted = Convert(value, tempType, values[index]);
        if (StructHoldsObjects(tempType) && !LibraryCode && (targets[index].Kind == "Decl" || IsStructOwner(LValue(targets[index], scope)))) {
          // p, n = q, 3: the owner takes a struct of its own, a new one as it is and any other one cloned (spec 11.1.5.3)
          converted = StructOwnedCode(value, tempType, values[index]);
          ownStructTemps.Add(temp);
        }
        bool copied = false;
        if (tempType == "string" && targets[index].Kind is "Name" or "Decl") {
          // q, seen = 1, s.label with s of an inner scope: a copy
          var kept = StrKept(targets[index].Kind == "Name" ? targets[index].Text : null, values[index], converted, FreshCode(value, converted), scope);
          copied = kept.Code != converted;
          converted = kept.Code;
        }
        if (tempType == "string" && !copied && FreshCode(value, converted) == "false" && !LibraryCode && IsTextRead(values[index])
            && StrChangedBy(values[index], values.Skip(index + 1).Select(LaterPart).Concat(ReplacedTargets(targets, index, scope)), scope, false)) {
          converted = $"df_str_dup({converted})";   // a, b = k.label, k.change() (CodeGen.StringArgs.cs)
          copied = true;
        }
        sb.Append($"{pad}{CType(tempType)} {temp} = {converted};\n");
        if (tempType == "string") {
          string fresh = copied ? "true" : FreshCode(value, converted);
          if (!copied && values[index].Kind == "Name" && scope.Find(values[index].Text!) is VarInfo { OwnFlag: string sourceFlag }) {
            fresh = NewTemp();
            sb.Append($"{pad}bool {fresh} = {sourceFlag};\n{pad}{sourceFlag} = false;\n");
          }
          stringFresh[temp] = fresh;
        }
        resolved.Add(new Expr(temp, tempType));
      }
    }

    bool ownValues = GivesOwnMultiValues(s);   // the arrays are new: an owner that receives one ends its old array (spec 6.8.1)
    for (int index = 0; index < targets.Count; index++) {
      CheckLentPartTarget(s, targets[index], index, resolved[index], scope);
      AssignTarget(targets[index], resolved[index], sb, scope, pad, ownValues);
      if (targets[index].Kind == "Decl" && values.Count == 1 && values[0] is { Kind: "Call" } lendingCall && scope.Find(targets[index].Text!) is VarInfo lent
          && IsClass(lent.Type) && !lent.Own && !lent.IsWeak && !lent.IsCounted && !LentPartGiven(lendingCall, index)) {
        // the new variable borrows the object: read-only unless written &T, and what it comes from stays as it is until its last use (spec 12)
        lent.ReadOnlyRef = !targets[index].Children.Any(child => child.Kind == "ReadWrite");
        CheckLentTarget(targets[index], lendingCall, lent, scope);
      }
    }
    stringFresh.Clear();
    ownStructTemps.Clear();
  }

  // tuple destructuring on the left (spec 1.5): the parts of one tuple value as the values of a multiple assignment, or null when the value
  // is not a tuple. A tuple literal gives its items (a, b = (1, 2) is a, b = 1, 2); a variable, a field or an item gives its parts t.0, t.1 ...
  // Moving the parts out (->t) and any other expression (a call that gives a tuple) are not built yet
  List<Node>? TupleParts(Node value, int count, Scope scope) {
    if (value is { Kind: "Tuple" }) {
      if (value.Children.Count != count) {
        throw Error($"the tuple has {value.Children.Count} items, not {count}", value);
      }
      return value.Children.ToList();
    }
    bool gift = value.Kind == "Gift" && value.Children.Count == 1;
    var source = gift ? value.Children[0] : value;
    Expr typed;
    bool wasTyping = typingOnly;
    typingOnly = true;
    try {
      typed = ExprOf(source, scope);
    } catch (CompileException) {
      return null;   // the usual code reports it
    } finally {
      typingOnly = wasTyping;
    }
    if (!IsTuple(typed.Type) || IsMulti(typed.Type)) {
      return null;
    }
    var elems = TupleElems(typed.Type);
    if (elems.Count != count) {
      throw Error($"the tuple has {elems.Count} items, not {count}", value);
    }
    if (gift) {
      // a, b = ->t (F19): each part that has an owner (an object, a string, an array, a function value) moves with ->t.i and leaves its
      // zero value; the plain values are copied
      if (!RereadableSource(source)) {
        throw Error("-> moves the parts out of a variable or a field: a, b = ->t", value);
      }
      return elems.Select((elem, index) => {
        var part = Synthetic("Member", source, index.ToString()).Add(CopyTree(source));
        return MovablePart(elem.Type) ? Synthetic("Gift", value).Add(part) : part;
      }).ToList();
    }
    if (!RereadableSource(source)) {
      throw NotSupported("Tuple destructuring of the result of an expression (keep the tuple in a variable first)", value);
    }
    return Enumerable.Range(0, count).Select(index => Synthetic("Member", source, index.ToString()).Add(CopyTree(source))).ToList();
  }

  int destructuredResults;

  // i32 n, string s = make() with make giving a tuple (F19): the result is kept in a hidden local of the scope and its parts are moved out
  // of it, as from ->t (TupleParts). Done before the owners of the frame are found (PrepareFrame), so the hidden local owns the tuple
  List<Node> LowerDestructuredResults(List<Node> statements) {
    var lowered = new List<Node>();
    foreach (var statement in statements) {
      if (statement.Kind == "MultiAssign" && statement.Children.Count == 2 && statement.Children[0].Children.Count > 1
          && statement.Children[1].Children is [{ Kind: "Call" } call] && !LibraryCode
          && CalleesOf(call) is { Count: > 0 } callees && callees.All(f => IsTuple(f.Ret) && !IsMulti(f.Ret))) {
        string hidden = "__dt" + ++destructuredResults;
        lowered.Add(Synthetic("Decl", statement, hidden).Add(Synthetic("Type", statement, "var")).Add(Synthetic("Init", statement).Add(call)));
        statement.Children[1].Children[0] = Synthetic("Gift", call).Add(Synthetic("Name", call, hidden));
      }
      lowered.Add(statement);
    }
    return lowered;
  }

  bool MovablePart(string type) => IsClass(type) || type is "string" or "string?" || IsArr(type) || IsFunType(type);

  // a source read once for each part with no effect: a name, a field of one (k.info), an item at a literal or a variable (pairs[i])
  static bool RereadableSource(Node node) => node.Kind switch {
    "Name" => true,
    "Paren" => node.Children.Count == 1 && RereadableSource(node.Children[0]),
    "Member" => node.Children.Count == 1 && RereadableSource(node.Children[0]),
    "Index" => node.Children.Count == 2 && RereadableSource(node.Children[0]) && node.Children[1].Kind is "Int" or "Name",
    _ => false
  };

  // the temporaries of a multiple assignment that hold a struct of their own (a new one or a clone) for an owner
  readonly HashSet<string> ownStructTemps = new();

  // the temporaries of a multiple assignment that hold a string: C for "the string is new"
  readonly Dictionary<string, string> stringFresh = new();

  string TargetFresh(Expr value) =>
    stringFresh.TryGetValue(value.Code, out var fresh) ? fresh : value.Fresh || value.Type != "string" ? "true" : "false";

  string? TargetType(Node target, Scope scope) {
    if (target.Kind == "Discard") {
      return null;
    }
    if (target.Kind == "Decl") {
      return ResolveType(target.Children.First(child => TypeNodeKinds.Contains(child.Kind)));
    }
    if (PropertyTarget(target, scope) is var (_, property)) {
      return property.Type;   // set through its W: (AssignTarget)
    }
    return LValue(target, scope).Type;
  }

  void AssignTarget(Node target, Expr? value, StringBuilder sb, Scope scope, string pad, bool ownValues = false) {
    if (target.Kind == "Discard" || value == null) {
      return;
    }
    if (target.Kind != "Decl") {
      CheckUnrestrictedWrite(target, scope);   // a, field = f() (spec 1.6.2)
    }
    if (value.Value.Type == CountedUsageType) {
      AssignCountedTarget(target, value.Value.Code, sb, scope, pad);
      return;
    }
    if (value.Value.Type == WeakUsageType) {
      AssignWeakTarget(target, value.Value.Code, sb, scope, pad);
      return;
    }
    if (PropertyTarget(target, scope) is var (propertyObj, property)) {
      sb.Append(pad).Append(PropertySet(propertyObj, property, CValue(value.Value, target), scope, target).Code).Append(";\n");   // the setter
      return;
    }
    if (target.Kind == "Decl") {
      string type = ResolveType(target.Children.First(child => TypeNodeKinds.Contains(child.Kind)));
      if (scope.Vars.ContainsKey(target.Text!)) {
        throw Redeclared(target.Text!, target);
      }
      CheckNotShadowing(target.Text!, scope, target);
      if (frames.Peek().Hoisted.TryGetValue(target.Text!, out var hoisted)) {
        scope.Vars[target.Text!] = hoisted;
        hoisted.OwnsArray = ownedArrayDecls.Contains(target);
        hoisted.OwnsStruct |= structObjDecls.Contains(target);   // spec 11.1.5.3
        MarkAssigned(hoisted);
        sb.Append($"{pad}{hoisted.CName} = {Convert(value.Value, type, target)};\n");
        if (hoisted.OwnFlag != null) {
          sb.Append($"{pad}{hoisted.OwnFlag} = {TargetFresh(value.Value)};\n");
        }
        return;
      }
      string cname = "v_" + target.Text;
      sb.Append($"{pad}{CType(type)} {cname} = {Convert(value.Value, type, target)};\n");
      var declared = StringVar(new VarInfo(type, cname, false) { OwnsArray = ownedArrayDecls.Contains(target), OwnsStruct = structObjDecls.Contains(target) });
      if (declared.OwnFlag != null) {
        sb.Append($"{pad}bool {declared.OwnFlag} = {TargetFresh(value.Value)};\n{pad}(void){declared.OwnFlag};\n");
      }
      scope.Vars[target.Text!] = declared;
      return;
    }
    var lvalue = LValue(target, scope);
    if (lvalue.IsConst) {
      throw Error($"'{target.Text}' is const", target);
    }
    MarkAssigned(lvalue.Variable);
    if (lvalue.Type == "string") {
      sb.Append($"{pad}{StrAssign(lvalue, TargetFresh(value.Value), Convert(value.Value, lvalue.Type, target))};\n");
      return;
    }
    if (ownValues && IsArr(lvalue.Type) && !LibraryCode && (lvalue.Variable is { OwnsArray: true } || lvalue.IsField || lvalue.IsStatic)) {
      // x, n = f() where x owns its array: the old one ends, the new one is its own
      string old = NewTemp();
      string flag = lvalue.Variable?.ArrFlag is string arrFlag ? arrFlag : "true";
      sb.Append($"{pad}{{ {CType(lvalue.Type)} {old} = {lvalue.Code}; {lvalue.Code} = {Convert(value.Value, lvalue.Type, target)}; "
        + $"if ({flag} && {old}.p != {lvalue.Code}.p) {{ {ArrDropHelper(lvalue.Type)}({old}); }} }}\n");
      if (lvalue.Variable?.ArrFlag != null) {
        sb.Append($"{pad}{lvalue.Variable.ArrFlag} = true;\n");
      }
      return;
    }
    if ((ownValues || ownStructTemps.Contains(value.Value.Code)) && IsStructOwner(lvalue)) {
      // p, n = f() where p owns its struct: what the old one held ends, the new one is its own (spec 11.1.5.3)
      string old = NewTemp();
      sb.Append($"{pad}{{ {CType(lvalue.Type)} {old} = {lvalue.Code}; {lvalue.Code} = {Convert(value.Value, lvalue.Type, target)}; {StructDropCode(lvalue.Type, old)} }}\n");
      return;
    }
    sb.Append($"{pad}{lvalue.Code} = {Convert(value.Value, lvalue.Type, target)};\n");
  }

  // the type of a usage taken for a counted target of a multiple assignment
  const string CountedUsageType = "@usage";
  // ... and of a weak reference given to a weak target
  const string WeakUsageType = "%usage";

  // a weak target of a multiple assignment: a %T declaration, a weak variable or a weak field; null for the others
  (string Type, bool Writable)? WeakTarget(Node target, Scope scope) {
    if (target.Kind == "Decl") {
      if (!target.Children.Any(child => child.Kind == "Weak")) {
        return null;
      }
      return (ResolveType(target.Children.First(child => TypeNodeKinds.Contains(child.Kind))), target.Children.Any(child => child.Kind == "ReadWrite"));
    }
    if (target.Kind is "Name" or "Member" && WeakRef(target, scope) is CountedRefInfo weak) {
      return (weak.Type, IsWritableRef(weak));
    }
    return null;
  }

  // the weak reference goes to the target; the one the target held before is let go
  void AssignWeakTarget(Node target, string reference, StringBuilder sb, Scope scope, string pad) {
    if (target.Kind == "Decl") {
      if (!frames.Peek().Hoisted.TryGetValue(target.Text!, out var hoisted) || !hoisted.IsWeak) {
        throw NotSupported("A weak variable in this place (only in blocks and function bodies for now)", target);
      }
      if (scope.Vars.ContainsKey(target.Text!)) {
        throw Redeclared(target.Text!, target);
      }
      sb.Append($"{pad}{hoisted.CName} = {reference};\n");
      scope.Vars[target.Text!] = hoisted;
      assign.Unassigned.Remove(hoisted);
      return;
    }
    var place = CountedFieldTarget(target, scope);   // as w = value (WeakAssign)
    if (place.IsConst) {
      throw Error($"'{target.Text}' is const", target);
    }
    MarkAssigned(place.Variable);
    string old = NewTemp();
    sb.Append($"{pad}{{ df_rc* {old} = {place.Code}; {place.Code} = {reference}; df_rc_unweak({old}); }}\n");
  }

  // the part index of a call gives the object (->T): the target owns it
  bool LentPartGiven(Node call, int index) => CalleesOf(call) is { Count: > 0 } callees && callees.All(f => f.Gives.Contains(index));

  // &Dog dog as a target of several results: only for an object the function lends read/write (a &T result, or tryGet of a map, spec 6.6)
  void CheckLentPartTarget(Node s, Node target, int index, Expr? value, Scope scope) {
    if (target.Kind != "Decl" || !target.Children.Any(child => child.Kind == "ReadWrite") || IsCountedDecl(target)
        || target.Children.Any(child => child.Kind == "Weak")) {
      return;
    }
    if (value == null && scope.Find(target.Text!) is { LendPointer: not null }) {
      return;   // &i32 a, ... = k.pick(): declared already, as the lend of a &T result of a value (spec 13.1.1)
    }
    string type = ResolveType(target.Children.First(child => TypeNodeKinds.Contains(child.Kind)));
    if (!IsClass(type)) {
      throw Error($"&{DisplayName(type)} {target.Text}: a read/write lend is for objects; a {DisplayName(type)} is a copy (spec 13.1.1)", target);
    }
    var values = s.Children[1].Children;
    bool writableLend = values.Count == 1 && values[0] is { Kind: "Call" } call && CalleesOf(call, true) is { Count: > 0 } callees
      && callees.All(f => f.Writes.Contains(index) || f.Name.EndsWith(".tryGet") && f.Class != null && (IsMap(f.Class.Name) || IsHmap(f.Class.Name)));
    if (!writableLend) {
      throw Error($"&{DisplayName(type)} {target.Text}: this value is lent read-only; write {DisplayName(type)} {target.Text} (spec 13.1.1)", target);
    }
  }

  // one counted value of return a, b in a function with several results: as for the result of fun @T (a variable gives its usage, a field
  // adds a user, any other value is counted as for a new counted variable)
  string CountedPartReturn(Node value, Scope scope, string type, Node at, bool writable = false) {
    if (IsCountedValueType(type)) {
      return CountedValueReturn(value, scope, type, writable, at);
    }
    if (CountedRef(value.Kind == "CountedOf" && value.Children.Count == 1 && CountedRef(value.Children[0], scope) != null ? value.Children[0] : value, scope) is CountedRefInfo counted) {
      if (!IsSubtype(counted.Type, type)) {
        throw Error($"'{counted.Name}' is a {counted.Type}, not a {type}", at);
      }
      CheckWritableSource(counted, writable, at);   // a &@T result gives only read/write usages
      return counted.Variable != null ? TakeUsage(counted.Variable) : $"df_rc_use({counted.Code})";
    }
    return CountedValue(value, scope, type, false, at, writable);
  }

  // a counted target of a multiple assignment: a @T declaration, a counted variable or a counted field; null for the others
  (string Type, bool Writable)? CountedTarget(Node target, Scope scope) {
    if (target.Kind == "Decl") {
      if (!IsCountedDecl(target)) {
        return null;
      }
      return (ResolveType(target.Children.First(child => TypeNodeKinds.Contains(child.Kind))), target.Children.Any(child => child.Kind == "ReadWrite"));
    }
    if (target.Kind is "Name" or "Member" && CountedRef(target, scope) is CountedRefInfo counted) {
      return (counted.Type, IsWritableRef(counted));
    }
    return null;
  }

  // the target takes the usage; a counted variable or field releases the one it had
  void AssignCountedTarget(Node target, string usage, StringBuilder sb, Scope scope, string pad) {
    if (target.Kind == "Decl") {
      if (!frames.Peek().Hoisted.TryGetValue(target.Text!, out var hoisted) || !hoisted.IsCounted) {
        throw NotSupported("A counted variable in this place (only in blocks and function bodies for now)", target);
      }
      if (scope.Vars.ContainsKey(target.Text!)) {
        throw Redeclared(target.Text!, target);
      }
      sb.Append($"{pad}{hoisted.CName} = {usage};\n");
      scope.Vars[target.Text!] = hoisted;
      assign.Unassigned.Remove(hoisted);
      return;
    }
    var counted = CountedRef(target, scope)!.Value;
    string place = counted.Variable != null ? counted.Variable.CName : CountedFieldTarget(target, scope).Code;
    string old = NewTemp();
    sb.Append(pad).Append(CheckRaise($"({{ df_rc* {old} = {place}; {place} = {usage}; df_rc_release({old}); }})", "void")).Append(";\n");
  }
  // f().pos = (a, b), boxes[i].pos = p (H4, spec 11.1.4.1): the receiver is evaluated once into a holder that lends the object for the
  // statement; a new object is a temporary of the statement and ends after it (as make().size++, spec 11.1.4)
  void EmitHeldGroupAssign(Node s, Node held, StringBuilder sb, Scope scope, string pad) {
    var obj = ExprOf(held.Children[0], scope);
    if (!IsClass(obj.Type)) {
      throw Error($"a field group is assigned on an object, not on {DisplayName(obj.Type)}", s);
    }
    if (obj.Fresh) {
      obj = TempObject(obj);
    }
    string cname = NewTemp();
    var inner = new Scope(scope);
    inner.Vars[held.Text!] = new VarInfo(obj.Type, cname, false);
    sb.Append(pad).Append("{ ").Append(CType(obj.Type)).Append(' ').Append(cname).Append(" = ").Append(obj.Code).Append(";\n");
    var assign = Synthetic("MultiAssign", s).Add(s.Children[0]).Add(s.Children[1]);
    EmitMultiAssign(assign, sb, inner, pad + "  ");
    sb.Append(pad).Append("}\n");
  }
}
