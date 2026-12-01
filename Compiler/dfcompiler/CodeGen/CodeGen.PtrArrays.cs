using System.Text;
using dfparser;

namespace dfcompiler;

// Arrays of pointers and persistent arrays (spec 12.1). An arr<*T> holds C pointers (arr<cptr<T>> inside the compiler), so its block is
// the C array of pointers and pointer.to(names) is the T** that C receives. pointer.to(->a) as an item gives the block of a to the array
// (RuntimePtrArr: df_own_*). arr<T> name as persistent id = value registers the block under the group id of the predefined global
// persistents: the end of name does not free it, name is atEnd. frees it, persistents.release(id) frees the group.
public sealed partial class CodeGen {
  readonly Dictionary<string, int> persistentGroups = new();
  readonly Dictionary<string, string> persistentDropThunks = new();

  // the ids of the program, from every declaration that writes as persistent (spec 12.1)
  void CollectPersistentGroups(Node node) {
    if (node.Kind == "Decl" && node.Children.FirstOrDefault(child => child.Kind == "Persistent") is Node persistent && !persistentGroups.ContainsKey(persistent.Text!)) {
      persistentGroups[persistent.Text!] = persistentGroups.Count;
      NeedChunk("ptrarr");
    }
    foreach (var child in node.Children) {
      CollectPersistentGroups(child);
    }
  }

  // names[i] = pointer.to(->c) on an arr<*T>: the block the item owned ends, the array owns the new one
  bool EmitPointerItemAssign(Node s, StringBuilder sb, Scope scope, string pad) {
    if (s.Text != "=" || s.Children[0] is not { Kind: "Index", Children.Count: 2 } target || target.Children[1].Kind is "Range" or "Empty") {
      return false;
    }
    Expr array;
    try {
      array = TypingExpr(target.Children[0], scope);
    } catch (CompileException) {
      return false;
    }
    if (!IsArr(array.Type) || !IsCPtr(ArrElem(array.Type))) {
      return false;
    }
    CheckUnrestrictedWrite(target.Children[0], scope);
    var held = ExprOf(target.Children[0], scope);
    string index = IndexValue(ExprOf(target.Children[1], scope, "u64"), target.Children[1]);
    string value = Convert(ExprOf(s.Children[1], scope, ArrElem(array.Type)), ArrElem(array.Type), s.Children[1]);
    string h = NewTemp();
    string i = NewTemp();
    string old = NewTemp();
    sb.Append($"{pad}{{ {CType(held.Type)} {h} = {held.Code}; df_uns {i} = {index}; if (!df_idx_ok({h}.len, {i}, {fn!.NameConst})) {RaiseJump}\n");
    sb.Append($"{pad}  void* {old} = (void*){h}.p[{i}]; {h}.p[{i}] = {value};\n");
    sb.Append($"{pad}  df_own_adopt((void*){h}.p, (void*){h}.p[{i}]); if ({old} != (void*){h}.p[{i}]) {{ df_own_free_item((void*){h}.p, {old}); }} }}\n");
    return true;
  }

  // the C function persistents.release calls to end a block of an arr type
  string PersistentDropThunk(string type) {
    if (!persistentDropThunks.TryGetValue(type, out var name)) {
      name = $"df_persist_drop_{persistentDropThunks.Count}";
      persistentDropThunks[type] = name;
      string helper = ArrDropHelper(type);
      classCode.Append($"static void {name}(void* p, df_uns len) {{\n  {helper}(({ArrCType(ArrElem(type))}){{ ({CType(ArrElem(type))}*)p, len }});\n}}\n\n");
    }
    return name;
  }

  // arr<T> name as persistent id = value: the block joins the group, and the end of name leaves it alone
  void EmitPersistentDecl(Node decl, StringBuilder sb, Scope scope, string pad) {
    if (decl.Children.FirstOrDefault(child => child.Kind == "Persistent") is not Node persistent || scope.Find(decl.Text!) is not VarInfo variable) {
      return;
    }
    if (!IsArr(variable.Type)) {
      throw Error($"as persistent is only for an arr, not for {DisplayName(variable.Type)} (spec 12.1)", decl);
    }
    if (decl.Children.FirstOrDefault(child => child.Kind == "Init")?.Children[0] is not Node value || !GivesOwnArray(value)) {
      throw Error($"'{decl.Text}' as persistent takes a new array or one moved in with ->: the block must be its own (spec 12.1)", decl);
    }
    variable.PersistentGroup = persistent.Text;
    sb.Append($"{pad}df_persist_add({persistentGroups[persistent.Text!]}, (void*)({variable.CName}).p, ({variable.CName}).len, {PersistentDropThunk(variable.Type)});\n");
  }

  // name is atEnd. on a persistent array: its block leaves the group and ends now
  bool EmitPersistentFinalize(LValueInfo target, StringBuilder sb, string pad) {
    if (target.Variable is not { PersistentGroup: not null } variable || !IsArr(target.Type)) {
      return false;
    }
    sb.Append($"{pad}df_persist_forget((void*)({variable.CName}).p); {ArrDropHelper(variable.Type)}({variable.CName}); ({variable.CName}).p = NULL; ({variable.CName}).len = 0;\n");
    return true;
  }

  // persistents.release(id): every block of the group ends (spec 12.1); null when the call is not one
  Expr? PersistentsCall(Node n, Scope scope) {
    if (n.Children[0] is not { Kind: "Member" } member || member.Children[0] is not { Kind: "Name", Text: "persistents" } || scope.Find("persistents") != null
        || globals.ContainsKey("persistents")) {
      return null;
    }
    if (member.Text != "release") {
      throw Error($"persistents has release(id) only, not {member.Text} (spec 12.1)", n);
    }
    var args = n.Children.Count > 1 ? n.Children[1].Children : new List<Node>();
    if (args.Count != 1 || args[0] is not { Kind: "Name" } id) {
      throw Error("persistents.release takes the id of a group: persistents.release(vulkanNames) (spec 12.1)", n);
    }
    if (!persistentGroups.TryGetValue(id.Text!, out int group)) {
      throw Error($"no declaration writes as persistent {id.Text} (spec 12.1)", n);
    }
    return new Expr($"df_persist_release({group})", "void");
  }
}
