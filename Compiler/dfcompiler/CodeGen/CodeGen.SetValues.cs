using System.Text;
using dfparser;

namespace dfcompiler;

// Set values (spec 11.3.6.1): a set used as the type of a variable, a field, a result or an item is a closed union. The value is the pair
// (tag, value). In C it is df_setv { bits, tag }: the value of the member is copied into bits, tag is 1 + the position of the member in
// the set (the hash of the type name of 6.2.1 is what the hash and the order will use). Tag 0 is the generic null of a value never
// assigned, so a zeroed df_setv (a new field, item or variable) is that null: it prints null, is is false on it, a type switch goes to
// default or raises UnassignedTypeException. Built so far: native members that fit in 64 bits (numbers up to 64 bits, bool, char, enums,
// bitfields); a value is written from a member (a literal follows the rule of 11.3.6.1) and read through is and is ? { }, or as a type
// (i32 v = k, (i32)k: SetValueRead).
public sealed partial class CodeGen {
  static readonly HashSet<string> SetValueNatives = new() {
    "i8", "i16", "i32", "i64", "u8", "u16", "u32", "u64", "r32", "r64", "bool", "char"
  };

  // the natives that are nullable by default (spec 7.1): their own null, in 64 bits
  static readonly HashSet<string> SetValueNullableNatives = new() { "date", "time", "clock", "lapse", "addr" };

  // a member that can hold null: T? of a native, or a native nullable by default
  static bool IsNullableMember(string type) => type.EndsWith('?') || SetValueNullableNatives.Contains(type);

  // a set used as the type of a value (a set name is never the type of a value otherwise)
  bool IsSetValue(string type) => IsSetName(type);

  // the members of the set, in the order of the set: the position is the tag
  List<string> SetValueMembers(string set, Node at) {
    var members = SetMembers(set);
    foreach (string member in members.Where(member => !IsStage1Member(member))) {
      throw NotSupported($"Set values with a {DisplayName(member)} member (built: numbers up to 64 bits, bool, char, enums, bitfields, their nullable forms, date, time, clock, lapse, addr, string, objects, tuples)", at);
    }
    return members;
  }

  bool IsEnumType(string type) => enums.ContainsKey(type);

  // numbers up to 64 bits, bool, char, enums, bitfields, their nullable forms, date, time, clock, lapse, addr
  bool IsStage1Member(string type) {
    string plain = type.EndsWith('?') ? type[..^1] : type;
    return SetValueNatives.Contains(plain) || IsEnumType(plain) || SetValueNullableNatives.Contains(type) || IsOwnedSetMember(type);
  }

  string SetValueCType() {
    if (definedTypes.Add("df_setv")) {
      typeDefs.Append("typedef struct {\n  uint64_t bits[2];\n  uint32_t tag;\n} df_setv;\n\n");   // spec 11.3.6.1: up to 16 bytes inline (an i64? is 16)
    }
    return "df_setv";
  }

  static bool IsRealMember(string type) => type is "r32" or "r64";

  // a member value into a set value: its bits and its tag
  Expr WrapSetValue(Expr value, string set, Node at) {
    var members = SetValueMembers(set, at);
    int tag = members.IndexOf(value.Type) + 1;
    if (tag == 0 && IsClass(value.Type)) {
      tag = members.FindIndex(member => IsClass(member) && IsSubtype(value.Type, member)) + 1;   // a Puppy in Pets has the tag of Dog (spec 11.3.6.1)
    }
    if (tag == 0 && IsTuple(value.Type)) {
      // a tuple takes the tuple member whose items it fits, the names aside: (1, "a") into (i32 id, string name)
      var fitting = members.Select((member, index) => (member, index)).Where(pair => IsTuple(pair.member) && Assignable(pair.member, value.Type)).ToList();
      if (fitting.Count > 1) {
        throw Error($"the tuple fits more than one member of the set {DisplayName(set)} ({string.Join(", ", fitting.Select(pair => DisplayName(pair.member)))}): cast it (spec 11.3.6.1)", at);
      }
      tag = fitting.Count == 1 ? fitting[0].index + 1 : 0;
    }
    if (tag == 0) {
      throw Error($"{DisplayName(value.Type)} is not a member of the set {DisplayName(set)} (spec 11.3.6.1)", at);
    }
    string held = NewTemp();
    string result = NewTemp();
    string member = members[tag - 1];
    if (IsTuple(member)) {
      // a tuple member: a box of its own on the heap, with its own strings, objects and arrays (spec 11.3.6.1)
      string box = NewTemp();
      string boxed = $"({{ {CType(member)}* {box} = ({CType(member)}*)malloc(sizeof({CType(member)})); if (!{box}) {{ df_out_of_memory(); }} *{box} = {Convert(value, member, at)}; "
        + $"{TupleDeepClone(member, $"(*{box})", value.Fresh, at)}{box}; }})";
      return new Expr($"({{ {CType(member)}* {held} = {boxed}; {SetValueCType()} {result} = {{ {{ 0, 0 }}, {tag}u }}; memcpy({result}.bits, &{held}, sizeof {held}); {result}; }})", set, true);
    }
    string code = IsOwnedSetMember(member) && !value.Fresh ? OwnedMemberClone(member, $"(({CType(member)})({value.Code}))", at)   // the value owns its copy (spec 11.3.6.1)
      : $"(({CType(member)})({value.Code}))";
    return new Expr($"({{ {CType(member)} {held} = {code}; {SetValueCType()} {result} = {{ {{ 0, 0 }}, {tag}u }}; memcpy({result}.bits, &{held}, sizeof {held}); {result}; }})", set, SetOwns(set));
  }

  // the value of a member read from a set value whose tag is that member
  string UnwrapSetValue(string code, string member) {
    string held = NewTemp();
    string result = NewTemp();
    if (IsTuple(member)) {
      // a tuple is boxed on the heap: the value read is the tuple itself, lent (spec 11.3.6.1)
      return $"({{ {SetValueCType()} {held} = {code}; {CType(member)}* {result}; memcpy(&{result}, {held}.bits, sizeof {result}); *{result}; }})";
    }
    return $"({{ {SetValueCType()} {held} = {code}; {CType(member)} {result}; memcpy(&{result}, {held}.bits, sizeof {result}); {result}; }})";
  }

  // Nums k = 5: a literal takes its default type when the set lists it, otherwise the only member of the same kind (spec 11.3.6.1)
  Expr? SetValueLiteral(Node n, Scope scope, string set) {
    var literal = n;
    bool negative = false;
    if (literal.Kind == "Neg" && literal.Children.Count == 1) {
      literal = literal.Children[0];
      negative = true;
    }
    if (literal.Kind is not ("Int" or "Real")) {
      return null;
    }
    var members = SetValueMembers(set, n);
    var natural = ExprOf(n, scope);
    if (members.Contains(natural.Type)) {
      return WrapSetValue(natural, set, n);
    }
    if (members.Contains(natural.Type + "?") && !members.Any(member => member == natural.Type)) {
      return WrapSetValue(new Expr(Convert(natural, natural.Type + "?", n), natural.Type + "?"), set, n);   // i64 5 into an i64? member
    }
    bool suffixed = literal.Kind == "Int" && !literal.Text!.StartsWith("0x") && !literal.Text.StartsWith("0b") && char.IsLetter(literal.Text[^1])
      || literal.Kind == "Real" && char.IsLetter(literal.Text![^1]);
    if (suffixed) {
      throw Error($"{DisplayName(natural.Type)} is not a member of the set {DisplayName(set)} (spec 11.3.6.1)", n);
    }
    var sameKind = members.Where(member => {
      string plain = member.EndsWith('?') ? member[..^1] : member;
      return literal.Kind == "Real" ? IsRealMember(plain) : SetValueNatives.Contains(plain) && plain is not ("bool" or "char") && !IsRealMember(plain);
    }).ToList();
    if (sameKind.Count != 1) {
      throw Error(sameKind.Count == 0
        ? $"no member of the set {DisplayName(set)} takes this literal (spec 11.3.6.1)"
        : $"more than one member of the set {DisplayName(set)} fits this literal ({string.Join(", ", sameKind.Select(DisplayName))}): write it with its suffix or a cast (spec 11.3.6.1)", n);
    }
    _ = negative;
    return WrapSetValue(ExprOf(n, scope, sameKind[0]), set, n);
  }

  // the member a literal written for a set takes (11.3.6.1), as a text for the duplicate keys of a map literal
  string? SetLiteralMember(Node n, Scope scope, string set) {
    var literal = n.Kind == "Neg" && n.Children.Count == 1 ? n.Children[0] : n;
    if (literal.Kind is not ("Int" or "Real")) {
      return null;
    }
    var natural = ExprOf(n, scope);
    var members = SetValueMembers(set, n);
    return members.Contains(natural.Type) ? natural.Type : "default";
  }

  // k1 == k2: the same tag and the same value (a real compares as a real: 0.0 and -0.0 are equal)
  string SetValueEquals(Expr l, Expr r, Node at) {
    l = SetTemp(l, at);
    r = SetTemp(r, at);
    if (l.Type == "null" || r.Type == "null") {
      // k == null: the null of the member it holds; the generic null of a value never assigned is not one (spec 11.3.6.1)
      var value = l.Type == "null" ? r : l;
      var nullable = SetValueMembers(value.Type, at).Select((member, index) => (member, index)).Where(pair => IsNullableMember(pair.member)).ToList();
      if (nullable.Count == 0) {
        return $"({{ (void)({value.Code}); false; }})";
      }
      string subject = NewTemp();
      var test = new StringBuilder($"({{ {SetValueCType()} {subject} = {value.Code}; bool isnull_{subject} = false; switch ({subject}.tag) {{ ");
      foreach (var (member, index) in nullable) {
        test.Append($"case {index + 1}u: isnull_{subject} = {EqualsCode(new Expr(UnwrapSetValue(subject, member), member), new Expr("0", "null"), at)}; break; ");
      }
      test.Append($"default: break; }} isnull_{subject}; }})");
      return test.ToString();
    }
    if (l.Type != r.Type) {
      throw Error($"a value of the set {DisplayName(l.Type)} is compared only with another one of the same set (spec 11.3.6.1)", at);
    }
    var members = SetValueMembers(l.Type, at);
    string a = NewTemp();
    string b = NewTemp();
    var sb = new StringBuilder($"({{ {SetValueCType()} {a} = {l.Code}; {SetValueCType()} {b} = {r.Code}; bool eq_{a} = {a}.tag == {b}.tag; if (eq_{a}) {{ switch ({a}.tag) {{ ");
    for (int index = 0; index < members.Count; index++) {
      string member = members[index];
      sb.Append($"case {index + 1}u: eq_{a} = {EqualsCode(new Expr(UnwrapSetValue(a, member), member), new Expr(UnwrapSetValue(b, member), member), at)}; break; ");
    }
    sb.Append($"default: break; }} }} eq_{a}; }})");   // two values never assigned (tag 0) are equal
    return sb.ToString();
  }

  // $"{k}": the text of the value of its member
  string SetValueStr(Expr e, Node at) {
    e = SetTemp(e, at);
    var members = SetValueMembers(e.Type, at);
    string held = NewTemp();
    string text = NewTemp();
    var sb = new StringBuilder($"({{ {SetValueCType()} {held} = {e.Code}; df_string {text} = NULL; switch ({held}.tag) {{ case 0u: {text} = df_str_lit(\"null\", 4); break; ");
    for (int index = 0; index < members.Count; index++) {
      string member = members[index] == "string" ? $"df_str_dup({UnwrapSetValue(held, "string")})" : StrOf(new Expr(UnwrapSetValue(held, members[index]), members[index]), at);   // the text is a new string: the value keeps its own
      sb.Append($"case {index + 1}u: {text} = {member}; break; ");
    }
    sb.Append($"}} {text}; }})");
    return sb.ToString();
  }

  // the type named after is: a member of the set
  int SetMemberTag(string set, Node typeNode, Node at) {
    string type = ResolveType(typeNode);
    int tag = SetValueMembers(set, at).IndexOf(type) + 1;
    if (tag == 0) {
      throw Error($"{DisplayName(type)} is not a member of the set {DisplayName(set)}: it can never match (spec 11.3.6.1)", typeNode);
    }
    return tag;
  }

  // if k is i32 i { }: the tag of k is the one of i32; i is a copy of the value, only in the block
  (string Condition, Scope BlockScope) SetIsBinding(Node n, Expr subject, Scope scope) {
    subject = SetTemp(subject, n);
    string member = ResolveType(n.Children[1]);
    int tag = SetMemberTag(subject.Type, n.Children[1], n);
    CheckNotShadowing(n.Text!, scope, n);
    tempCounter++;
    string cname = $"v_{n.Text}_{tempCounter}";
    fn!.Decls.Append($"  {CType(member)} {cname} = {ZeroValue(member)};\n");
    string held = NewTemp();
    string condition = $"({{ {SetValueCType()} {held} = {subject.Code}; bool ok_{held} = {held}.tag == {tag}u; if (ok_{held}) {{ {cname} = {UnwrapSetValue(held, member)}; }} ok_{held}; }})";
    var inner = new Scope(scope);
    inner.Vars[n.Text!] = new VarInfo(member, cname, false);
    return (condition, inner);
  }

  // if k is i32 x && x > 3 { }: x exists in the rest of the condition after && and in the block, never in else (spec 11.3.6.1)
  (string Condition, Scope BlockScope)? SetIsAndBinding(Node condition, Scope scope) {
    var rest = new List<Node>();
    var left = condition;
    while (left is { Kind: "Binary", Text: "&&" }) {
      rest.Insert(0, left.Children[1]);
      left = left.Children[0];
    }
    if (rest.Count == 0 || left is not { Kind: "Is", Text: not null } || TryExprType(left.Children[0], scope) is not string type || !IsSetValue(type)) {
      return null;
    }
    var (test, inner) = SetIsBinding(left, ExprOf(left.Children[0], scope), scope);
    var code = new StringBuilder($"({test}");
    foreach (var part in rest) {
      code.Append($" && {BoolOf(ExprOf(part, inner), part)}");
    }
    return (code.Append(')').ToString(), inner);
  }

  // the types a set value can be read as (i32 v = k, (i32)k): the natives, their nullable forms, enums, string, classes (the object is
  // lent) and tuples (a copy) (spec 11.3.6.1)
  bool SetReadable(string to) {
    string plain = to.EndsWith('?') ? to[..^1] : to;
    return to == "string" || SetValueNatives.Contains(plain) || IsEnumType(plain) || SetValueNullableNatives.Contains(to)
      || IsClass(plain) && !IsTraitType(plain) || IsTuple(to);
  }

  // a tuple member read as a tuple type: the same item types in the same order, whatever the names
  static bool SameTupleItems(string a, string b) =>
    IsTuple(a) && IsTuple(b) && TupleElems(a).Select(elem => elem.Type).SequenceEqual(TupleElems(b).Select(elem => elem.Type));

  static bool NumberOrChar(string type) => IsNumeric(type) || type == "char";

  // i32 v = k, (i32)k: the value of the member k holds, converted to the type. With =, the automatic conversions of 3.5.1 (a level 3
  // warning when a member can saturate); with a cast, the cast between numbers and char. Any other member gives the default of the type
  // and the silent IncompatibleTypeInGenericException (72); a value never assigned raises UnassignedTypeException (spec 11.3.6.1)
  Expr SetValueRead(Expr e, string to, Node at, bool cast) {
    string toBase = to.EndsWith('?') ? to[..^1] : to;
    // Dog d = p!: a new set value read as a class gives its object away (the caller owns it); any other member it holds ends here
    bool takesObject = e.Fresh && IsClass(toBase) && SetOwns(e.Type);
    if (!takesObject) {
      e = SetTemp(e, at);
    }
    var members = SetValueMembers(e.Type, at);
    string held = NewTemp();
    string result = NewTemp();
    string incompatible = SilentCaught(StandardExceptions["IncompatibleTypeInGenericException"])
      ? $"df_raise(&df_desc_IncompatibleTypeInGenericException, {fn!.NameConst}); {RaiseJump}" : "";
    var saturating = new List<string>();
    var cases = new StringBuilder();
    int warningsBefore = warnings.Count;
    for (int index = 0; index < members.Count; index++) {
      string member = members[index];
      var value = new Expr(UnwrapSetValue(held, member), member);
      string? code = null;
      if (member == to || IsTuple(to) && SameTupleItems(member, to)) {
        // a string or a tuple is a copy of its own: the set value keeps what it holds; an object is lent (spec 11.3.6.1)
        code = to == "string" ? $"df_str_dup({value.Code})" : IsTuple(to) ? CloneValue(value.Code, to, at) : value.Code;
      } else if (IsClass(toBase) && IsClass(member) && !IsTraitType(member) && Assignable(toBase, member)) {
        code = $"(({CType(toBase)}){value.Code})";   // a member that derives from the class: the same object, lent
      } else if (cast && NumberOrChar(member) && NumberOrChar(toBase) && !(RealTypes.Contains(member) && toBase == "char")) {
        code = CastExpr(value, to, at).Code;
      } else if (!cast && NumberOrChar(member) && AutoAssignable(to, member)) {
        code = Convert(value, to, at);
        bool keeps = member == "char" ? !IsInt(toBase) || Bits(toBase) >= 32 : Assignable(to, member) || IsInt(member) && RealTypes.Contains(toBase);
        if (!keeps) {
          saturating.Add(member);
        }
      }
      string ends = takesObject && code == null && IsOwnedSetMember(member) ? SetDropCode(e.Type, held, at) + " " : "";
      cases.Append(code != null ? $"case {index + 1}u: {result} = {code}; break; " : $"case {index + 1}u: {{ {ends}{incompatible} break; }} ");
    }
    warnings.RemoveRange(warningsBefore, warnings.Count - warningsBefore);   // one warning for the line, below
    if (NoLostPrecisionWarning) {
      // --nolostprecisionwarning: a member read as a smaller number does not warn; a change of sign and a char still do (spec 3.5.1)
      saturating.RemoveAll(member => member != "char" && Bits(toBase) < Bits(member));
    }
    if (saturating.Count > 0) {
      Warn($"a value of the set {DisplayName(e.Type)} read as {DisplayName(to)}: {string.Join(", ", saturating.Select(DisplayName))} can saturate (spec 11.3.6.1)", at, 3);
    }
    cases.Append($"default: {{ df_raise(&df_desc_UnassignedTypeException, {fn!.NameConst}); {RaiseJump} }} ");
    return new Expr($"({{ {SetValueCType()} {held} = {e.Code}; {CType(to)} {result} = {ZeroValue(to)}; switch ({held}.tag) {{ {cases}}} {result}; }})", to, to == "string" || IsTuple(to) || takesObject);
  }

  // k is ? { i32 x: ..., u64 x: ..., default: ... } on a set value: chosen at run time by the tag; every member needs a case or default
  Expr SetTypeSwitch(Node n, Expr subject, Scope scope, string? expected) {
    subject = SetTemp(subject, n);
    var members = SetValueMembers(subject.Type, n);
    var covered = new HashSet<int>();
    var arms = new List<(List<int> Tags, Node Arm, bool IsDefault)>();
    foreach (var arm in n.Children.Skip(1)) {
      var tags = new List<int>();
      bool isDefault = false;
      foreach (var label in arm.Children[0].Children) {
        if (label.Kind == "Default") {
          isDefault = true;
          continue;
        }
        var labelTags = label is { Kind: "Type", Children.Count: 0 } && IsSetName(label.Text!)
          ? SetMembers(label.Text!).Select(member => members.IndexOf(member) + 1).Where(tag => tag > 0).ToList()
          : new List<int> { SetMemberTag(subject.Type, label, label) };
        if (labelTags.Count == 0 || labelTags.All(tag => covered.Contains(tag))) {
          Warn("a case of the type switch can never match: an earlier case already takes its types", label, 2);
        }
        tags.AddRange(labelTags.Where(tag => covered.Add(tag)));
      }
      if (arm.Text != null && (isDefault || arm.Children[0].Children.Count != 1 || tags.Count != 1)) {
        throw Error($"'{arm.Text}' binds the value of one member: write one type before it", arm);
      }
      arms.Add((tags, arm, isDefault));
    }
    if (!arms.Any(arm => arm.IsDefault) && covered.Count < members.Count) {
      var missing = members.Where((_, index) => !covered.Contains(index + 1)).Select(DisplayName);
      throw Error($"the type switch does not cover {string.Join(", ", missing)} of the set {DisplayName(subject.Type)}: add a case or a 'default'", n);
    }
    string held = NewTemp();
    string result = NewTemp();
    var cases = new StringBuilder();
    string? type = expected;
    bool fresh = true;
    foreach (var (tags, arm, isDefault) in arms) {
      var armScope = scope;
      string bind = "";
      if (arm.Text != null) {
        string member = members[tags[0] - 1];
        CheckNotShadowing(arm.Text, scope, arm);
        armScope = new Scope(scope);
        string cname = $"v_{arm.Text}_{++tempCounter}";
        armScope.Vars[arm.Text] = new VarInfo(member, cname, false);
        bind = $"{CType(member)} {cname} = {UnwrapSetValue(held, member)}; ";
      }
      var value = ExprOf(arm.Children[1], armScope, type);
      if (n.Text == "dispatch" && type != null && value.Type != type) {
        throw Error($"a value of the set {DisplayName(subject.Type)} chooses the copy of {arm.Children[1].Children[0].Text} when the program runs: all the copies return the same type, not {DisplayName(type)} and {DisplayName(value.Type)} (spec 11.3.6)", n);
      }
      type ??= value.Type;
      fresh &= value.Fresh;
      if (type == "void") {
        cases.Append($"{(isDefault ? "default:" : string.Join(" ", tags.Select(tag => $"case {tag}u:")))} {{ {bind}{value.Code}; break; }} ");
        continue;
      }
      string labels = isDefault ? "default:" : string.Join(" ", tags.Select(tag => $"case {tag}u:"));
      string armCode = Convert(value, type, arm);
      if (type == "string" && !value.Fresh) {
        armCode = $"df_str_dup({armCode})";   // the result is always a string of its own: an arm that borrows is copied (a literal costs nothing)
      }
      cases.Append($"{labels} {{ {bind}{result} = {armCode}; break; }} ");
    }
    if (!arms.Any(arm => arm.IsDefault)) {
      // a value never assigned and no default: UnassignedTypeException (spec 11.3.6.1, 15.3)
      cases.Append($"case 0u: {{ df_raise(&df_desc_UnassignedTypeException, {fn!.NameConst}); {RaiseJump} }} ");
    }
    if (type == "void") {
      return new Expr($"({{ {SetValueCType()} {held} = {subject.Code}; switch ({held}.tag) {{ {cases}}} }})", "void");
    }
    return new Expr($"({{ {SetValueCType()} {held} = {subject.Code}; {CType(type!)} {result} = {ZeroValue(type!)}; switch ({held}.tag) {{ {cases}}} {result}; }})", type!, type == "string" || fresh && n.Text == "dispatch");
  }
}
