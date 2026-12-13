using System.Text;
using dfparser;

namespace dfcompiler;

// Exception classes (spec 15.1, 15.2, 15.4): class MyException(i32 code) : Exception { }
// The object starts with the same fields as the runtime exception record (after the class header), so the
// error register can hold it and a catch gets it back as the class. The constructor takes the message first,
// optional, then the fields of the class (also optional: they start as zero values).
public sealed partial class CodeGen {
  readonly Dictionary<string, int> customExceptionIds = new();

  // the fields every exception object has after the class header (the record of the runtime)
  const string ExceptionFields =
    "  uint64_t id;\n  const df_descriptor* descriptor;\n  char* message;\n  char* function;\n  uint64_t line;\n  df_trace_item* trace;\n  uint64_t traceLen;\n";

  // exceptions that do nothing when no catch can handle them (spec 15.3)
  static readonly HashSet<int> SilentStandard = new() { 12, 17, 18, 24, 27, 28, 29, 32, 56, 58, 59, 60, 72 };

  bool IsExceptionClass(string type) => classes.TryGetValue(type, out var cls) && cls.IsException;

  bool IsSilentClass(ClassInfo cls) => AllTraits(cls).Any(trait => trait.Name == "SilentException");

  static int ExceptionHash(string name) {
    uint hash = 2166136261;
    foreach (char ch in name) {
      hash ^= ch;
      hash *= 16777619;
    }
    return 256 + (int)(hash % 1_000_000);
  }

  // after the parents are known: which classes are exceptions, and their ids
  void RegisterExceptionClasses() {
    foreach (var cls in classOrder) {
      if (cls.Parent?.IsException == true) {
        cls.IsException = true;
      }
    }
    foreach (var cls in classOrder.Where(cls => cls.IsException)) {
      int id = ExceptionHash(cls.Name);
      while (customExceptionIds.ContainsValue(id)) {
        id++;
      }
      customExceptionIds[cls.Name] = id;
      foreach (string reserved in ExceptionMembers) {
        if (cls.Fields.Any(field => field.Name == reserved)) {
          throw Error($"'{reserved}' is a member of every exception: it cannot be a field of {cls.Name}", cls.Node);
        }
      }
      if (cls.PrimaryParams.Any(param => param.Name == "message")) {
        throw Error("the first parameter of an exception is its message: 'message' is reserved", cls.Node);
      }
    }
  }

  // the default value written in a call, for a parameter that has none
  static Node? DefaultNodeFor(string type, Node at) {
    return type switch {
      "string" or "string1k" => Synthetic("String", at, "\"\""),   // a string1k field: the text of an exception (spec 15.2)
      _ when type.EndsWith('?') => Synthetic("Null", at, "null"),
      "bool" => Synthetic("Bool", at, "false"),
      "r32" or "r64" => Synthetic("Real", at, "0.0"),
      "char" => Synthetic("Char", at, "'\\0'"),
      _ when IsInt(type) => Synthetic("Int", at, "0"),
      _ when type.StartsWith("arr<") || IsTimeType(type) => Synthetic("Null", at, "null"),
      _ => null
    };
  }

  // message first, then the fields: all optional
  List<ParamSig> ExceptionConstructorParams(ClassInfo cls) {
    var at = cls.Node;
    var result = new List<ParamSig> { new("message", "string", Synthetic("String", at, "\"\"")) };
    foreach (var param in cls.PrimaryParams) {
      // the passing mode of the header parameter stays (->Dog pet: the exception owns the object, spec 15.2)
      result.Add(new ParamSig(param.Name, param.Type, param.Default ?? DefaultNodeFor(param.Type, at)) {
        IsGift = param.IsGift, IsWeak = param.IsWeak, IsWritable = param.IsWritable, IsImplicitGift = param.IsImplicitGift, GivenTo = param.GivenTo
      });
    }
    return result;
  }

  // a library build writes its records and descriptors at program start (their ids are given by the program, spec 15.8): not const there
  string RecordConst => LibraryBuild != null ? "" : "const ";

  // the id of an exception in the generated code: a standard one is its number (15.3); one of a class is read from its descriptor, where
  // the program may have put another number (a library, spec 15.8)
  string ExceptionIdCode(int id) =>
    customExceptionIds.FirstOrDefault(pair => pair.Value == id).Key is string name && classes.TryGetValue(name, out var cls) ? $"{cls.ExcDescriptor}.id" : id.ToString();

  // descriptors with the chain of parents, for catch and for the silent flag
  void EmitExceptionDescriptors() {
    foreach (var cls in classOrder.Where(cls => cls.IsException && !cls.IsImported)) {   // the descriptor of a library class is the library's
      string parent = cls.Parent != null ? $"&{cls.Parent.ExcDescriptor}" : "&df_desc_Exception";
      classCode.Append($"static {RecordConst}df_descriptor {cls.ExcDescriptor} = {{ {customExceptionIds[cls.Name]}, \"{cls.Name}\", {parent}, {(IsSilentClass(cls) ? "true" : "false")} }};\n");
    }
    classCode.Append('\n');
  }

  // exception members of an object of an exception class
  Expr? ExceptionObjectMember(Expr obj, string name, Node at) {
    if (!ExceptionMembers.Any(known => known.Equals(name, StringComparison.OrdinalIgnoreCase))) {
      return null;
    }
    return ExceptionMember(new Expr($"((df_exception*)({NullChecked(obj.Code, obj.Type)}))", "Exception"), name, at);
  }

  // throw MyException("message", 3): the object goes into the error register
  bool ThrowObject(Node s, Node call, string name, StringBuilder sb, Scope scope, string pad) {
    var cls = classes[name];
    if (!cls.IsException) {
      throw Error($"{name} is not an exception class: derive it from Exception", s);
    }
    int id = customExceptionIds[name];
    string? condition = IsSilentClass(cls) ? SilentThrowCondition(id) : "";
    if (condition == null) {
      return false;      // a silent exception nobody observes: execution goes on
    }
    var created = ExprOf(call, scope);
    string temp = NewTemp();
    // a silent exception in a release build keeps only its id and its type (spec 15.2): the name as message, no function, the extra values
    // zeroed (their arguments were still evaluated); the object fields are already null in a release build
    string silentRelease = "";
    if (ReleaseBuild && IsSilentClass(cls)) {
      silentRelease = "df_exc_silent_strip((df_exception*)" + temp + "); ";
      for (var c = cls; c != null; c = c.Parent) {
        foreach (var field in c.Fields.Where(field => !field.IsStatic && !IsClass(field.Type) && !IsArr(field.Type) && !IsCountedType(field.Type) && !IsFunType(field.Type))) {
          silentRelease += $"{temp}->{field.CName} = {ZeroValue(field.Type)}; ";
        }
      }
    }
    // the temporaries of the statement (the message "x " + i) end once the object holds its copy: the jump skips the statement's own drop
    string dropTemps = fn!.UsesTmp ? "df_tmp_drop(df_tm); " : "";
    string raise = $"{{ {CType(name)} {temp} = {created.Code}; {dropTemps}"
      + $"free({temp}->function); {temp}->function = df_cstr_truncated({fn!.NameConst}, strlen({fn.NameConst}), 1024); df_exc_trace((df_exception*){temp}); {silentRelease}"
      + $"df_err = (df_exception*){temp}; df_err_thrown = true; goto {Handler}; }}";
    sb.Append(condition == "" ? $"{pad}{raise}\n" : $"{pad}if ({condition}) {raise}\n");
    return condition == "";
  }
}
