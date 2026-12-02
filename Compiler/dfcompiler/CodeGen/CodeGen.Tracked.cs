using System.Text;
using dfparser;

namespace dfcompiler;

// Tracked structs (spec 12.1, 11.1.5.6): struct<fixed, tracked>. Their pointer fields keep only the C address; the runtime side table
// (RuntimePtrTrack) links each field to the memory it points into, so the field becomes null when that memory ends and follows it when
// it moves (a vec that grows). The hooks, written only when the program declares a tracked struct:
//  - a pointer written into a field is pending (CPtrWrite); the field adopts it once the value is in place: s.f = p, a declaration or an
//    assignment of the whole struct (a construction adopts its fields, a copy registers them again for the copy);
//  - the memory that ends: a local that holds a tracked struct or whose address a pointer takes, the block of an arr, the items of a vec,
//    an object; the block of a vec that grows moves.
// A tracked struct (or a struct that holds one) cannot move: returning it, -> and the collections whose items move are compile errors.
public sealed partial class CodeGen {
  bool usesTracked;
  readonly HashSet<string> trackedAdoptHelpers = new();

  // the hooks of the memory that ends or moves: in a program with tracked structs, and always in a compiled library, whose arrays, vecs
  // and objects can be pointed to by the tracked structs of the program that links it (spec 12.1)
  bool TrackHooks => usesTracked || LibraryBuild != null;

  void PrepareTracked() {
    usesTracked = structs.Values.Any(info => info.Tracked);
    if (TrackHooks) {
      NeedChunk("ptrack");
    }
  }

  // a tracked struct, or a struct with one inside (a field or an inline buffer of them)
  bool IsTrackedHolder(string type) =>
    structs.TryGetValue(type, out var info) && (info.Tracked || info.Fields.Any(field => IsTrackedHolder(field.Buffer != null ? ArrElem(field.Type) : field.Type)));

  // a type that holds a tracked struct where it could move: the item of a collection other than arr and list, a part of a tuple
  bool MovesTracked(string type, out string held) {
    held = "";
    if (!usesTracked) {
      return false;
    }
    foreach (var part in TypeParts(type)) {
      if (IsTrackedHolder(part)) {
        held = part;
        return true;
      }
    }
    return false;
  }

  // the struct types written inside a type (the items of collections, the parts of tuples), at any depth
  IEnumerable<string> TypeParts(string type) {
    if (classInstanceArgs.TryGetValue(type, out var instance)) {
      // vec__Info, map__string__Info: the type arguments of a collection
      foreach (var argument in instance.Args) {
        yield return argument;
        foreach (var deeper in TypeParts(argument)) {
          yield return deeper;
        }
      }
      yield break;
    }
    int open = type.IndexOf('<');
    string inner = open >= 0 && type.EndsWith('>') ? type[(open + 1)..^1] : type.StartsWith("*(") || type.StartsWith('(') ? type.TrimStart('*').Trim('(', ')') : "";
    if (inner == "") {
      yield break;
    }
    int depth = 0;
    int start = 0;
    for (int index = 0; index <= inner.Length; index++) {
      if (index == inner.Length || inner[index] == ',' && depth == 0) {
        string part = inner[start..index].Trim();
        int space = part.IndexOf(' ');
        if (space > 0 && !part.Contains('<')) {
          part = part[..space];   // a named part of a tuple
        }
        yield return part;
        foreach (var deeper in TypeParts(part)) {
          yield return deeper;
        }
        start = index + 1;
      } else if (inner[index] is '<' or '(') {
        depth++;
      } else if (inner[index] is '>' or ')') {
        depth--;
      }
    }
  }

  // the collections whose items move cannot hold a tracked struct (spec 12.1): vec, map, hmap, set, hset and the others; arr and list can
  void CheckTrackedCollection(string type, Node at) {
    if (!usesTracked || at.Line >= LibraryLine || IsArr(type) || IsList(type) || !(IsVec(type) || IsMap(type) || IsSet(type))) {
      return;   // the types written by the program (the collections of the library are checked where the program writes them)
    }
    if (MovesTracked(type, out string held)) {
      throw Error($"{DisplayName(type)} moves its items, and {held} is or holds a tracked struct, which cannot move: it goes in an arr, a list or a field of an object (spec 12.1)", at);
    }
  }

  void CheckTrackedResult(string ret, Node at) {
    if (!usesTracked || at.Line >= LibraryLine) {
      return;
    }
    string held = ret;
    if (IsTrackedHolder(ret) || (IsMulti(ret) || IsTuple(ret)) && MovesTracked(ret, out held)) {
      throw Error($"a function cannot return the struct {held}: it is or holds a tracked struct, which cannot move (spec 12.1)", at);
    }
  }

  void CheckTrackedGift(string type, Node at) {
    if (usesTracked && at.Line < LibraryLine && IsTrackedHolder(type)) {
      throw Error($"->: the struct {type} is or holds a tracked struct, which cannot move (spec 12.1); copy it with =", at);
    }
  }

  // the C value written into a pointer field: pending until the field adopts it
  string TrackedPointerValue(Expr pointer, string cptr) {
    string elemC = CType(PointedType(PointerOfCPtr(cptr)));
    return WithTemp(pointer, p => $"(({CPtrCType(cptr)})df_pt_pend((void*)({p}).cur, (void*)({p}).base, ({p}).count, sizeof({elemC})))");
  }

  // the C function that adopts the pending targets of the pointer fields of a struct just put in place (a construction)
  string TrackedAdoptHelper(string type) {
    var info = structs[type];
    string name = "df_ptadopt_" + info.CName;
    if (trackedAdoptHelpers.Add(type)) {
      var body = new StringBuilder();
      foreach (var field in info.Fields) {
        if (field.Buffer != null) {
          if (IsTrackedHolder(ArrElem(field.Type))) {
            body.Append($"  for (size_t i = 0; i < sizeof(v->f_{field.Name}) / sizeof(v->f_{field.Name}[0]); i++) {{ {TrackedAdoptHelper(ArrElem(field.Type))}(&v->f_{field.Name}[i]); }}\n");
          }
        } else if (info.Tracked && IsCPtr(field.Type) && !IsCallbackPointer(PointerOfCPtr(field.Type))) {
          body.Append($"  df_pt_adopt((void**)&v->f_{field.Name});\n");
        } else if (IsTrackedHolder(field.Type)) {
          body.Append($"  {TrackedAdoptHelper(field.Type)}(&v->f_{field.Name});\n");
        }
      }
      structProtos.Append($"static void {name}({info.CName}* v);\n");
      structCode.Append($"static void {name}({info.CName}* v) {{\n{body}}}\n\n");
    }
    return name;
  }

  static bool IsPlaceNode(Node n) => n.Kind is "Name" or "Member" or "Index" || n.Kind == "Paren" && IsPlaceNode(n.Children[0]);

  // after a tracked struct is put at place: a copy of another place registers its fields again, anything else (a construction) adopts them
  string TrackedPlaced(string type, string place, Node value, Scope scope) {
    var source = value.Kind == "Copy" && value.Children.Count == 1 ? value.Children[0] : value;
    if (IsPlaceNode(source)) {
      try {
        var from = LValue(source, scope);
        if (from.Type == type) {
          return $"df_pt_copy((void*)&({place}), (const void*)&({from.Code}), sizeof({place}));";
        }
      } catch (CompileException) {
      }
    }
    return $"{TrackedAdoptHelper(type)}(&({place}));";
  }

  // s.f = p on a tracked struct, and s = value on a variable, a field or an item that holds tracked structs (spec 12.1)
  bool EmitTrackedAssign(Node s, StringBuilder sb, Scope scope, string pad) {
    if (!usesTracked || s.Text != "=" || s.Children.Count != 2 || s.Children[0].Kind is not ("Name" or "Member" or "Index")) {
      return false;
    }
    LValueInfo target;
    try {
      target = LValue(s.Children[0], scope);
    } catch (CompileException) {
      return false;
    }
    if (IsCPtr(target.Type) && IsCallbackPointer(PointerOfCPtr(target.Type))) {
      return false;   // a function pointer field: not tracked
    }
    if (IsCPtr(target.Type) && s.Children[0] is { Kind: "Member" } member) {
      string? owner;
      try {
        owner = ExprOf(member.Children[0], scope).Type;
      } catch (CompileException) {
        owner = null;
      }
      if (owner == null || !structs.TryGetValue(owner, out var info) || !info.Tracked) {
        return false;
      }
      string slot = NewTemp();
      sb.Append($"{pad}{{ void** {slot} = (void**)&({target.Code}); df_pt_unreg({slot});\n");
      sb.Append($"{pad}  {AssignCode(s, scope)};\n");
      sb.Append($"{pad}  df_pt_adopt({slot}); }}\n");
      return true;
    }
    if (!IsTrackedHolder(target.Type)) {
      return false;
    }
    string at = NewTemp();
    sb.Append($"{pad}{{ void* {at} = (void*)&({target.Code}); df_pt_unreg_range({at}, sizeof({target.Code}));\n");
    sb.Append($"{pad}  {AssignCode(s, scope)};\n");
    sb.Append($"{pad}  {TrackedPlaced(target.Type, target.Code, s.Children[1], scope)} }}\n");
    return true;
  }

  // T s = value of a type that holds tracked structs: its fields registered once it is in place
  void EmitTrackedDecl(Node decl, StringBuilder sb, Scope scope, string pad) {
    if (!usesTracked || scope.Find(decl.Text!) is not VarInfo variable || !IsTrackedHolder(variable.Type)) {
      return;
    }
    if (decl.Children.FirstOrDefault(child => child.Kind == "Init") is { Children.Count: > 0 } init) {
      sb.Append($"{pad}{TrackedPlaced(variable.Type, variable.CName, init.Children[0], scope)}\n");
    }
  }

  // the locals whose memory must leave the table when they end: they hold tracked structs, or a pointer takes their address
  bool EndsTrackedMemory(Node decl, List<Node> statements) {
    if (!TrackHooks || decl.Text == null) {
      return false;
    }
    var typeNode = decl.Children.FirstOrDefault(child => TypeNodeKinds.Contains(child.Kind));
    string? type = typeNode == null ? null : TryResolveType(typeNode);
    if (type != null && IsClass(type)) {
      return false;   // an object leaves the table when it is dropped
    }
    if (type != null && IsTrackedHolder(type)) {
      return true;
    }
    return statements.Any(statement => TakesAddressOf(statement, decl.Text));
  }

  static bool TakesAddressOf(Node node, string name) {
    if (node.Kind is "AddressOf" or "WritablePointerOf" && node.Children.Count > 0 && PlaceRootName(node.Children[0]) == name) {
      return true;
    }
    if (node is { Kind: "Call" } call && call.Children[0] is { Kind: "Member", Text: "to" } to && to.Children[0] is { Kind: "Name", Text: "pointer" }
        && call.Children.Count > 1 && call.Children[1].Children.Any(arg => PlaceRootName(arg.Kind == "WritableAddressOf" ? arg.Children[0] : arg) == name)) {
      return true;
    }
    return node.Children.Any(child => TakesAddressOf(child, name));
  }

  static string? PlaceRootName(Node n) => n.Kind switch {
    "Name" => n.Text,
    "Member" or "Index" or "Paren" when n.Children.Count > 0 => PlaceRootName(n.Children[0]),
    _ => null
  };

  static Node TrackedEndDropNode(string name, Node at) =>
    Synthetic("AtEnd", at, "drop").Add(Synthetic("Block", at).Add(Synthetic("ExprStmt", at).Add(Synthetic("TrackedEnd", at).Add(Synthetic("Name", at, name)))));

  void EmitTrackedEnd(Node end, StringBuilder sb, Scope scope, string pad) {
    if (scope.Find(end.Children[0].Text!) is VarInfo variable) {
      // an arr: its block of items (empty when it was moved away); any other local: its own memory
      sb.Append(IsArr(variable.Type) ? $"{pad}df_pt_end((void*)({variable.CName}).p, ({variable.CName}).len * sizeof(*({variable.CName}).p));\n"
        : $"{pad}df_pt_end((void*)&({variable.CName}), sizeof({variable.CName}));\n");
    }
  }

  // the hooks of the memory that ends or moves (empty without tracked structs)
  string TrackedBlockEnd(string block, string bytes) => TrackHooks ? $"df_pt_end((void*)({block}), {bytes}); " : "";
  string TrackedBlockMove(string from, string bytes, string to) => TrackHooks ? $"df_pt_move((void*)({from}), {bytes}, (void*)({to})); " : "";
}
