using dfparser;

namespace dfcompiler;

// Markers only where something is declared (spec 12, 13.1): a call writes its arguments bare and they take the mode of the parameter.
// f(x) to a &T parameter is f(&x), to an @T parameter f(@x), to a &@T parameter f(&@x), to a %T parameter f(%x). ->x is still written,
// and a marker written at the call must match (it changes nothing).
//
// The markers are added to the tree here, once the functions are registered and before the passes that read the statements look for
// writes (borrows, string changes, the locks of globals): those passes see f(x) as the f(&x) it is. The callee is found by the name of the
// call, as CalleesOf does: the marker is added only when every function of that name and number of arguments agrees on the mode of that
// position. The other calls get their marker when they are compiled (ArgCode, CallMarker).
public sealed partial class CodeGen {
  Dictionary<string, List<FunSig>>? calleesByName;

  void ImplyCallMarkers(Node node) {
    if (node.Kind == "Call" && node.Children.Count > 1 && node.Children[1].Kind == "Args") {
      ImplyArgMarkers(node, node.Children[1]);
    }
    foreach (var child in node.Children) {
      ImplyCallMarkers(child);
    }
  }

  // a variable, a field or an item: a place that a marker can apply to
  static bool IsBarePlace(Node arg) => arg.Kind is "Name" or "Member" or "Index" && arg is not { Kind: "Name", Text: "this" or "null" };

  void ImplyArgMarkers(Node call, Node args) {
    var callee = call.Children[0];
    if (callee.Kind is not ("Name" or "Member") || callee.Text == null) {
      return;
    }
    for (int index = 0; index < args.Children.Count; index++) {
      var arg = args.Children[index];
      var value = arg.Kind == "Named" && arg.Children.Count == 1 ? arg.Children[0] : arg;
      if (!IsBarePlace(value)) {
        continue;
      }
      string? marker = BuiltinArgMarker(callee, args.Children.Count, index, arg) ?? AgreedArgMarker(callee.Text, args.Children, index, arg);
      if (marker == null) {
        continue;
      }
      var marked = WithMarker(value, marker);
      if (arg.Kind == "Named") {
        arg.Children[0] = marked;
      } else {
        args.Children[index] = marked;
      }
    }
  }

  // f(x) → f(&x), f(@x), f(&@x), f(%x), f(&%x)
  static Node WithMarker(Node value, string marker) => marker switch {
    "&" => Synthetic("WritableAddressOf", value).Add(value),
    "@" => Synthetic("CountedOf", value).Add(value),
    "%" => Synthetic("WeakOf", value).Add(value),
    "&@" => Synthetic("WritableAddressOf", value).Add(Synthetic("CountedOf", value).Add(value)),
    "&%" => Synthetic("WritableAddressOf", value).Add(Synthetic("WeakOf", value).Add(value)),
    _ => value
  };

  // the members of the compiler that write their argument: v.pop(&x) (spec 6.6), T.tryParse(text, &result) (spec 8)
  string? BuiltinArgMarker(Node callee, int count, int index, Node arg) {
    if (callee.Kind != "Member" || FunsNamed(callee.Text!).Count > 0) {
      return null;
    }
    return callee.Text switch {
      "pop" when count == 1 => "&",
      "tryParse" when (arg.Kind == "Named" ? arg.Text == "result" : index == 1) => "&",
      _ => null
    };
  }

  List<FunSig> FunsNamed(string name) {
    if (calleesByName == null) {
      calleesByName = new Dictionary<string, List<FunSig>>();
      foreach (var f in funs.Values.SelectMany(list => list)) {
        int dot = f.Name.LastIndexOf('.');
        string bare = dot >= 0 ? f.Name[(dot + 1)..] : f.Name;
        foreach (string key in dot >= 0 ? new[] { bare, f.Name } : new[] { bare }) {
          if (!calleesByName.TryGetValue(key, out var list)) {
            calleesByName[key] = list = new List<FunSig>();
          }
          list.Add(f);
        }
      }
    }
    return calleesByName.TryGetValue(name, out var found) ? found : new List<FunSig>();
  }

  // the marker that every function of that name and number of arguments gives to this position, or null when they differ or none is known
  string? AgreedArgMarker(string name, List<Node> args, int index, Node arg) {
    string? agreed = null;
    bool any = false;
    foreach (var marker in CandidateMarkers(name, args, index, arg)) {
      if (any && marker != agreed) {
        return null;
      }
      agreed = marker;
      any = true;
    }
    return agreed == "" ? null : agreed;
  }

  // the bare arguments of a call that some function of that name takes with & while the others do not (no marker was added for them): the
  // passes that only need to know what may be written count them (the locks of statics)
  IEnumerable<Node> MaybeWrittenArgs(Node call) {
    if (call.Kind != "Call" || call.Children.Count < 2 || call.Children[1].Kind != "Args" || call.Children[0] is not { Kind: "Name" or "Member", Text: string name }) {
      yield break;
    }
    var args = call.Children[1].Children;
    for (int index = 0; index < args.Count; index++) {
      var arg = args[index];
      var value = arg.Kind == "Named" && arg.Children.Count == 1 ? arg.Children[0] : arg;
      if (IsBarePlace(value) && CandidateMarkers(name, args, index, arg).Any(marker => marker.StartsWith('&'))) {
        yield return value;
      }
    }
  }

  // the marker each function of that name and number of arguments gives to this position
  IEnumerable<string> CandidateMarkers(string name, List<Node> args, int index, Node arg) {
    foreach (var f in FunsNamed(name)) {
      if (f.IsInit || f.IsDtor || f.IsStaticInit) {
        continue;
      }
      bool variadic = f.Params.Count > 0 && f.Params[^1].IsVariadic;
      if (args.Count > f.Params.Count && !variadic) {
        continue;
      }
      int position = arg.Kind == "Named" ? f.Params.FindIndex(p => p.Name == arg.Text) : index;
      if (position >= 0 && position < f.Params.Count) {
        yield return ParamMarker(f.Params[position]);
      }
    }
  }

  // the marker a parameter asks of its argument ("" when the argument is written as it is)
  string ParamMarker(ParamSig param) {
    if (param.IsVariadic || param.Pointer != 0 || param.IsGift || param.IsHandleGift) {
      return "";
    }
    if (IsCountedType(param.Type)) {
      return param.IsWritable ? "&@" : "@";
    }
    if (IsWeakType(param.Type)) {
      return param.IsWritable ? "&%" : "%";
    }
    return param.Ref == 2 ? "&" : "";
  }

  // f(x) to a &T parameter, when the call was not marked before it is compiled: the & of the writable lend (spec 13.1)
  Node ImpliedWritable(ParamSig param, Node arg) =>
    param.Ref == 2 && param.Pointer == 0 && !IsCountedType(param.Type) && !IsWeakType(param.Type) && IsBarePlace(arg)
      ? Synthetic("WritableAddressOf", arg).Add(arg)
      : arg;
}
