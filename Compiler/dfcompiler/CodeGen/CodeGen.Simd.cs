using dfparser;

namespace dfcompiler;

// struct<simd> (spec 11.1.5.6): the vectors of graphics (gfx Vec2, Vec3, Vec4). 2 to 4 fields, all r32 or all r64; the C struct is
// aligned to its size, the next power of two (a Vec3 of r32 takes 16 bytes). The operators + - * / (vector with vector of the same
// struct, vector with one value of the field type), unary - and sum() load the struct into a clang vector (ext_vector_type), which
// clang turns into SSE / AVX on x64 and NEON on arm64, or scalar code elsewhere. == and != are those of every struct (11.1.5.9).
// The hidden lane of a 3-field vector is never read: sum() adds only the visible lanes.
public sealed partial class CodeGen {
  bool IsSimd(string? type) => type != null && IsStruct(type) && structs[type].Layout == "simd";

  // the type an untyped literal takes next to a value of this type: the field type of a struct<simd>
  string? OperandContext(string? type) => IsSimd(type) ? structs[type!].Fields[0].Type : NumericContext(type);

  static int SimdLanes(StructInfo info) => info.Fields.Count == 3 ? 4 : info.Fields.Count;

  static long SimdBytes(StructInfo info) => SimdLanes(info) * (info.Fields[0].Type == "r64" ? 8L : 4L);

  void CheckSimdFields(StructInfo info) {
    if (info.Fields.Count is < 2 or > 4) {
      throw Error($"a struct<simd> has 2, 3 or 4 fields, not {info.Fields.Count} (spec 11.1.5.6)", info.Node);
    }
    string first = info.Fields[0].Type;
    foreach (var field in info.Fields) {
      if (field.Buffer != null || field.Type is not ("r32" or "r64")) {
        throw Error($"a struct<simd> holds only r32 or only r64 fields, not {(field.Buffer != null ? "a buffer" : field.Type)} (spec 11.1.5.6)", field.At);
      }
      if (field.Type != first) {
        throw Error($"the fields of a struct<simd> all have the same type: {info.Fields[0].Name} is {first}, {field.Name} is {field.Type} (spec 11.1.5.6)", field.At);
      }
    }
  }

  readonly HashSet<string> simdHelpers = new();

  // the vector type of the struct and its two helpers: load (the struct as a vector) and store (a vector as the struct)
  void NeedSimdHelpers(StructInfo info) {
    CType(info.Name);   // its typedef first
    if (!simdHelpers.Add(info.Name)) {
      return;
    }
    string elem = info.Fields[0].Type == "r64" ? "double" : "float";
    string vector = $"df_simd_{info.Name}_v";
    structProtos.Append($"typedef {elem} {vector} __attribute__((ext_vector_type({SimdLanes(info)})));\n");
    structProtos.Append($"static inline {vector} df_simd_ld_{info.Name}({info.CName} a) {{ {vector} v; memcpy(&v, &a, sizeof v); return v; }}\n");
    structProtos.Append($"static inline {info.CName} df_simd_st_{info.Name}({vector} v) {{ {info.CName} r; memcpy(&r, &v, sizeof r); return r; }}\n");
  }

  Expr? SimdCombine(string op, Expr l, Expr r, Node at) {
    bool leftVector = IsSimd(l.Type);
    bool rightVector = IsSimd(r.Type);
    if (!leftVector && !rightVector || op is "==" or "!=") {
      return null;
    }
    string type = leftVector ? l.Type : r.Type;
    if (op is not ("+" or "-" or "*" or "/")) {
      throw Error($"a struct<simd> has the operators + - * /, unary -, == and !=, not {op} (spec 11.1.5.6)", at);
    }
    if (leftVector && rightVector && l.Type != r.Type) {
      throw Error($"{op} takes two vectors of the same struct, not {l.Type} and {r.Type} (spec 11.1.5.6)", at);
    }
    var info = structs[type];
    string elem = info.Fields[0].Type;
    string Operand(Expr e) {
      if (IsSimd(e.Type)) {
        return $"df_simd_ld_{info.Name}({e.Code})";
      }
      if (!IsNumeric(e.Type)) {
        throw Error($"a {type} is combined with a {type} or with one {elem}, not {Article(e.Type)} {e.Type} (spec 11.1.5.6)", at);
      }
      return $"(({CType(elem)}){Convert(e, elem, at)})";   // the value goes to every lane
    }
    NeedSimdHelpers(info);
    return new Expr($"df_simd_st_{info.Name}({Operand(l)} {op} {Operand(r)})", type);
  }

  Expr SimdNegate(Expr e) {
    var info = structs[e.Type];
    NeedSimdHelpers(info);
    return new Expr($"df_simd_st_{info.Name}(-df_simd_ld_{info.Name}({e.Code}))", e.Type);
  }

  // v.sum(): the visible lanes added together; 4 lanes as two halves (one vector add, then one scalar add)
  Expr SimdSum(StructInfo info, Expr receiver, List<Node> args, Node at) {
    if (args.Count != 0) {
      throw Error("sum() takes no arguments (spec 11.1.5.6)", at);
    }
    NeedSimdHelpers(info);
    string v = NewTemp();
    string load = $"df_simd_{info.Name}_v {v} = df_simd_ld_{info.Name}({receiver.Code});";
    string add = info.Fields.Count switch {
      2 => $"{v}.x + {v}.y",
      3 => $"{v}.x + {v}.y + {v}.z",
      _ => $"({v}.xy + {v}.zw).x + ({v}.xy + {v}.zw).y"
    };
    return new Expr($"({{ {load} ({CType(info.Fields[0].Type)})({add}); }})", info.Fields[0].Type);
  }
}
