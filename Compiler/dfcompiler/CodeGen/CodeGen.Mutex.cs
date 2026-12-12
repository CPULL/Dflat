using System.Text;
using dfparser;

namespace dfcompiler;

// Mutex (spec 20.13): mutex <type> <name> = <value> timeout <milliseconds>. The variable is a plain variable of its type, with a lock of its
// own (df_mtx in the runtime, recursive: the thread that holds it takes it again at once). It is read and written only inside enforce name
// { }, which takes the lock: the timeout of the enforce, else the one of the mutex; lockfail, default and the skip of the block are the ones
// of every lock of enforce (7.2.2). An enforce m written inside enforce m is a compile error.
public sealed partial class CodeGen {
  readonly Dictionary<Node, Node> mutexDecls = new(ReferenceEqualityComparer.Instance);   // a mutex declaration -> its timeout
  readonly Dictionary<string, string> mutexLocks = new();   // the C name of a mutex variable -> its lock
  readonly HashSet<string> activeMutexes = new();           // the locks of the enforce blocks around the code being compiled
  readonly Dictionary<Node, string> mutexDeclLocks = new(ReferenceEqualityComparer.Instance);   // a mutex declaration -> its lock
  readonly HashSet<Node> mutexStaticTimeouts = new(ReferenceEqualityComparer.Instance);   // a mutex whose timeout is a number: in the C of its lock
  readonly Dictionary<string, string> topMutexes = new();   // a mutex written at the top level of the program (functions see it) -> its lock

  // before the code: a mutex declaration keeps its timeout aside; the declaration itself is a plain one
  void LowerMutexDecls(Node node, bool top = true) {
    if (node.Kind is "Class" or "Trait" or "Struct" && node.Children.FirstOrDefault(child => child.Kind == "Block") is Node body
        && body.Children.FirstOrDefault(member => member.Kind == "Decl"
          && member.Children.FirstOrDefault(c => c.Kind == "Mods")?.Text?.Split(' ').Contains("mutex") == true) is Node field) {
      // a mutex is declared at the top level or in a function; an object used by several threads is shared as &@T, which has its own lock
      throw Error("a mutex is declared at the top level or in a function, never as a field: an object used by several threads is shared as &@T, which has its own lock (spec 20.13, 12.7)", field);
    }
    foreach (var child in node.Children) {
      LowerMutexDecls(child, false);
      if (top && mutexDeclLocks.TryGetValue(child, out var topLock)) {
        if (!mutexStaticTimeouts.Contains(child)) {
          throw Error("the timeout of a mutex at the top level of the program is a number of milliseconds: timeout 1000 (spec 20.13)", mutexDecls[child]);
        }
        topMutexes[child.Text!] = topLock;   // the functions are compiled before the top-level code: they know it by its name
      }
    }
    if (node.Kind != "Decl") {
      return;
    }
    var mods = node.Children.FirstOrDefault(c => c.Kind == "Mods");
    var timeout = node.Children.FirstOrDefault(c => c.Kind == "Timeout");
    bool mutex = mods?.Text?.Split(' ').Contains("mutex") == true;
    if (!mutex) {
      if (timeout != null) {
        throw Error("a timeout in a declaration is for a mutex: mutex i32 counter = 0 timeout 1000 (spec 20.13)", timeout);
      }
      return;
    }
    if (!TasksMode) {
      throw Error("a mutex is part of Root.Tasks: it needs import Root.Tasks (spec 20.0, 20.13)", node);
    }
    if (timeout == null) {
      throw Error("a mutex needs its timeout, in milliseconds above 0: mutex i32 counter = 0 timeout 1000 (spec 20.13)", node);
    }
    if (!node.Children.Any(c => c.Kind == "Init")) {
      throw Error("a mutex needs its value: mutex i32 counter = 0 timeout 1000 (spec 20.13)", node);
    }
    if (timeout.Children[0] is { Kind: "Int" } literal && long.TryParse(literal.Text, out long ms) && ms <= 0) {
      throw Error("the timeout of a mutex is above 0; enforce m timeout 0 { } tries once (spec 20.13)", timeout);
    }
    var others = mods!.Text!.Split(' ').Where(mod => mod != "mutex").ToList();
    if (others.Contains("const")) {
      throw Error("a mutex is changed under its lock: it cannot be const (spec 20.13)", node);
    }
    if (others.Count == 0) {
      node.Children.Remove(mods);
    } else {
      mods.Text = string.Join(" ", others);
    }
    node.Children.Remove(timeout);
    mutexDecls[node] = timeout;
    string lockName = "df_mtx" + mutexDeclLocks.Count;
    mutexDeclLocks[node] = lockName;
    long staticMs = 0;
    if (timeout.Children[0] is { Kind: "Int" } number && long.TryParse(number.Text, out staticMs)) {
      mutexStaticTimeouts.Add(node);
    }
    typeDefs.Append($"static df_mtx {lockName} = {{ {staticMs}, 0, 0 }};   /* the lock of the mutex {node.Text} (spec 20.13) */\n");
  }

  // mutex T name = v timeout ms: the variable, then its lock with the timeout
  void EmitMutexDecl(Node s, Node timeout, StringBuilder sb, Scope scope, string pad) {
    var ms = ExprOf(timeout.Children[0], scope, "i64");
    if (!IsInt(ms.Type)) {
      throw Error($"the timeout of a mutex is a whole number of milliseconds, not {DisplayName(ms.Type)} (spec 20.13)", timeout);
    }
    EmitDecl(s, sb, scope, pad);
    string cname = scope.Vars.TryGetValue(s.Text!, out var variable) ? variable.CName
      : globalConsts.TryGetValue(s.Text!, out var global) ? global.CName
      : throw Error($"'{s.Text}' cannot be a mutex here", s);
    string lockName = mutexDeclLocks[s];
    mutexLocks[cname] = lockName;
    if (!mutexStaticTimeouts.Contains(s)) {
      sb.Append($"{pad}{lockName}.timeout = (int64_t)({ms.Code});\n");   // a timeout computed when the declaration runs
    }
  }

  // the lock of a mutex variable named in an enforce; null when the name is not a mutex
  string? MutexLockOf(Node name, Scope scope) {
    if (scope.Find(name.Text!) is VarInfo variable) {
      return mutexLocks.TryGetValue(variable.CName, out var localLock) ? localLock : null;
    }
    return globalConsts.ContainsKey(name.Text!) && topMutexes.TryGetValue(name.Text!, out var topLock) ? topLock : null;
  }

  // a mutex is read and written only inside its enforce (spec 20.13)
  void CheckMutexUse(string cname, string name, Node at, bool top = false) {
    if (mutexDeclLocks.Keys.Any(decl => decl.Line == at.Line && decl.Text == name)) {
      return;   // the declaration gives the mutex its first value (a top-level one is set by the start of the program)
    }
    if ((mutexLocks.TryGetValue(cname, out var lockName) || top && topMutexes.TryGetValue(name, out lockName)) && !activeMutexes.Contains(lockName)) {
      throw Error($"'{name}' is a mutex: it is used only inside enforce {name} {{ }} (spec 20.13)", at);
    }
  }
  // the order the program takes the mutexes in (spec 20.13): every pair (first, then second) seen in an enforce a, b or in an enforce b inside
  // enforce a; the same pair in the other order anywhere is a compile error (two threads would each hold one and wait for the other)
  readonly Dictionary<(string First, string Second), (Node At, string FirstName, string SecondName)> lockPairs = new();
  readonly Dictionary<string, string> mutexNamesByLock = new();   // the lock of a mutex -> its name, for the messages

  void CheckLockOrder(List<string> locks, List<string> names, Node at) {
    for (int index = 0; index < locks.Count; index++) {
      mutexNamesByLock[locks[index]] = names[index];
    }
    var pairs = new List<(string, string)>();
    foreach (string outer in activeMutexes) {
      foreach (string inner in locks) {
        pairs.Add((outer, inner));   // enforce b inside enforce a
      }
    }
    for (int i = 0; i < locks.Count; i++) {
      for (int j = i + 1; j < locks.Count; j++) {
        pairs.Add((locks[i], locks[j]));   // enforce a, b
      }
    }
    foreach (var (first, second) in pairs) {
      if (lockPairs.TryGetValue((second, first), out var other)) {
        throw Error($"the mutexes {mutexNamesByLock[second]} and {mutexNamesByLock[first]} are taken in the other order at {System.IO.Path.GetFileName(SourceMap.Where(other.At.Line))}: "
          + "locks are always taken in the same order, or two threads can each hold one and wait for the other (spec 20.13)", at);
      }
      lockPairs.TryAdd((first, second), (at, mutexNamesByLock[first], mutexNamesByLock[second]));
    }
  }

  // what waits: wait (all its forms), Time.wait / Time.sleep, Console.readKey / Console.readLine; seen by its shape
  static bool IsBlockingNode(Node node) =>
    node.Kind is "Wait" or "WaitOn" or "WaitMulti"
    || node.Kind == "Call" && node.Children.Count > 0 && node.Children[0] is { Kind: "Member" } member && member.Children.Count > 0
      && (member.Text is "wait" or "sleep" && member.Children[0] is { Kind: "Name", Text: "Time" } or { Kind: "Member", Text: "Time" }
        || member.Text is "readKey" or "readLine" && member.Children[0] is { Kind: "Name", Text: "Console" } or { Kind: "Member", Text: "Console" });

  // a reference to mutex data that escapes the enforce block is a compile error (spec 20.13): inside enforce m { }, a reference value (an
  // object, an array) reached from m (m, m.field, m[i], m.method(), or a local of the block made from one) cannot be assigned to a variable
  // declared outside the block nor returned as a borrow. A copy (m!) is not a reference to m; fields and collections take ownership and
  // refuse a borrow on their own; a lambda cannot use a mutex
  void CheckMutexEscapes(Node block, List<string> mutexNames, Scope outer) {   // and the warning for a blocking call
    if (mutexNames.Count == 0) {
      return;
    }
    var from = mutexNames.ToDictionary(name => name, name => name);   // a name that reaches mutex data -> the mutex
    var declaredInside = new HashSet<string>();
    string? MutexOf(Node e) => e.Kind switch {
      "Name" => e.Text != null && from.TryGetValue(e.Text, out var m) ? m : null,
      "Member" or "Index" or "Paren" or "SafeMember" when e.Children.Count > 0 => MutexOf(e.Children[0]),
      "Call" when e.Children.Count > 0 && e.Children[0] is { Kind: "Member" } callee && callee.Children.Count > 0 => MutexOf(callee.Children[0]),
      _ => null
    };
    bool IsReference(string? type) => type != null && (IsClass(type) || IsArr(type));
    void Walk(Node node) {
      foreach (var child in node.Children) {
        if (child.Kind is "Lambda" or "Fun") {
          continue;
        }
        if (IsBlockingNode(child)) {
          // a blocking call inside enforce is a level 1 warning (spec 20.13): the mutex stays locked while it waits
          Warn($"a blocking call inside enforce {string.Join(", ", mutexNames)}: the mutex stays locked while it waits, and the other users of it wait too (spec 20.13)", child, 1);
        }
        if (child.Kind == "Decl" && child.Text != null) {
          declaredInside.Add(child.Text);
          if (child.Children.FirstOrDefault(c => c.Kind == "Init")?.Children[0] is Node init && MutexOf(init) is string held) {
            from[child.Text] = held;   // Dog view = shared: view reaches the data of shared
          }
        }
        if (child.Kind == "Assign" && child.Text == "=" && child.Children.Count == 2 && child.Children[0] is { Kind: "Name" } target
            && !declaredInside.Contains(target.Text!) && MutexOf(child.Children[1]) is string mutex
            && outer.Find(target.Text!) is VarInfo variable && IsReference(variable.Type)) {
          throw Error($"a reference to the data of the mutex '{mutex}' escapes the enforce: '{target.Text}' is declared outside it; copy it ({mutex}!) or use it inside (spec 20.13)", child);
        }
        if (child.Kind == "Return" && child.Children.Count == 1 && MutexOf(child.Children[0]) is string returned
            && currentFun is FunSig f && IsReference(f.Ret) && !f.Gives.Contains(0)) {
          throw Error($"a reference to the data of the mutex '{returned}' escapes the enforce: the function lends it as its result; return a copy ({returned}!) (spec 20.13)", child);
        }
        Walk(child);
      }
    }
    Walk(block);
  }
}
