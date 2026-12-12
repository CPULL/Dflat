using dfparser;

namespace dfcompiler;

// Methods as values (spec 13.3.2.1): *Class.method, or *method inside the class, written without a call, is the method as a function whose
// first parameter is the object (with & when the method changes it, without for an unrestricted one), then the parameters of the method.
// It is compiled as the lambda (&Class df_o, P1 a, ...) { return df_o.method(a, ...) }, a lambda without captures (a plain function).
// In a class of a registered trait (11.2.1), where the function expected takes the trait first, the lambda takes the trait and reaches the
// class with a type check: (&Trait df_o, ...) { if df_o is Class df_c { return df_c.method(...) } throw InvalidCastException() }; the
// registry calls it only with objects of that class.
public sealed partial class CodeGen {
  readonly HashSet<Node> methodValues = new();   // the *Class.method nodes: plain functions, they borrow nothing

  // the methods of the class with that name (its own, those of its parents, the default bodies of its traits); null when it is not a method
  List<FunSig>? MethodsNamed(ClassInfo cls, string name) {
    var found = new List<FunSig>();
    for (var c = cls; c != null; c = c.Parent) {
      if (funs.TryGetValue(c.Name + "." + name, out var own)) {
        found.AddRange(own.Where(f => !f.IsStatic && !f.IsCtor && !f.IsDtor && !found.Any(g => ParamTypes(g).SequenceEqual(ParamTypes(f)))));
      }
    }
    if (!cls.IsTrait) {
      foreach (var trait in AllTraits(cls)) {
        if (funs.TryGetValue(trait.Name + "." + name, out var fromTrait)) {
          found.AddRange(fromTrait.Where(f => !f.IsStatic && !found.Any(g => ParamTypes(g).SequenceEqual(ParamTypes(f)))));
        }
      }
    }
    return found.Count > 0 ? found : null;
  }

  // *Gauge.setLevel, *setLevel: null when the operand is not a method (a pointer to a value, spec 12.1)
  Expr? MethodValueExpr(Node target, Scope scope, string? expected, Node at) {
    ClassInfo? cls = null;
    string? method = null;
    if (target is { Kind: "Member" } member && member.Children[0] is { Kind: "Name" } owner && scope.Find(owner.Text!) == null
        && classes.TryGetValue(owner.Text!, out var named)) {
      (cls, method) = (named, member.Text);
    } else if (target is { Kind: "Name" } bare && scope.Find(bare.Text!) == null && currentClass != null && !currentClass.IsTrait
        && FindField(currentClass, bare.Text!) == null) {
      (cls, method) = (currentClass, bare.Text);
    }
    if (cls == null || method == null || MethodsNamed(cls, method) is not List<FunSig> candidates) {
      return null;
    }
    List<string>? wanted = expected != null && IsFunType(expected) ? FunParts(expected).Params : null;
    FunSig chosen;
    if (wanted != null) {
      var fitting = candidates.Where(f => f.Params.Count == wanted.Count - 1
        && f.Params.Select(ParamTypeText).SequenceEqual(wanted.Skip(1))).ToList();
      if (fitting.Count == 0) {
        fitting = candidates.Where(f => f.Params.Count == wanted.Count - 1).ToList();
      }
      chosen = fitting.Count == 1 ? fitting[0]
        : throw Error($"*{DisplayName(cls.Name)}.{method}: {(fitting.Count == 0 ? "no method" : "more than one method")} fits {DisplayName(expected!)} (spec 13.3.2.1)", at);
    } else {
      chosen = candidates.Count == 1 ? candidates[0]
        : throw Error($"*{DisplayName(cls.Name)}.{method} has overloads: the function type expected where it goes chooses one (spec 13.3.2.1)", at);
    }
    if (IsMulti(chosen.Ret)) {
      throw NotSupported("A method with several results as a value", at);
    }
    // the object as the trait: a class of a registered trait, where the function expected takes the trait first (spec 11.2.1)
    string objectType = cls.Name;
    if (wanted != null && wanted.Count > 0) {
      string first = wanted[0].TrimStart('&');
      if (first != cls.Name && traits.ContainsKey(first) && IsSubtype(cls.Name, first) && traits.ContainsKey("Registrable") && IsSubtype(first, "Registrable")) {
        objectType = first;
      }
    }
    var paramNodes = chosen.Node.Children.FirstOrDefault(child => child.Kind == "Params")?.Children ?? new List<Node>();
    string args = string.Join(", ", paramNodes.Select(p => p.Text));
    string marker = chosen.IsUnrestricted ? "" : "&";
    bool returns = chosen.Ret != "void";
    string text = objectType == cls.Name
      ? $"var df_mv = ({marker}DfMvObject df_o) {{\n  {(returns ? "return " : "")}df_o.{method}({args})\n}}\n"
      : $"var df_mv = ({marker}DfMvObject df_o) {{\n  if df_o is DfMvClass df_c {{\n    {(returns ? "return " : "")}df_c.{method}({args})\n    {(returns ? "" : "return")}\n  }}\n  throw Root.InvalidCastException()\n}}\n";
    var lambda = new Parser(new Lexer(text, at.Line).Tokenize()).ParseProgram().Children[0]
      .Children.First(child => child.Kind == "Init").Children[0];
    void Rename(Node node) {
      if (node.Kind == "Type" && node.Text is "DfMvObject" or "DfMvClass") {
        node.Text = node.Text == "DfMvObject" ? objectType : cls.Name;
      }
      foreach (var child in node.Children) {
        Rename(child);
      }
    }
    Rename(lambda);
    var ps = lambda.Children.First(child => child.Kind == "Params");
    foreach (var p in paramNodes) {
      ps.Add(CloneNode(p));
    }
    methodValues.Add(at);
    return LambdaExpr(lambda, scope, expected);
  }
}
