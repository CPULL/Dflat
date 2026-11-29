using System.Text;
using dfparser;

namespace dfcompiler;

// A trait as the type of the parent (spec 12.5, F8): class Mark(Shape s as parent). The parent keeps the list of its adopted children; with a
// trait the list is a hidden field of the trait, so every class of the trait has it, at its own place in each class. df_kids_<Trait>(o) gives
// the place of the list from the class of the object.
public sealed partial class CodeGen {
  readonly HashSet<string> kidsTraits = new();

  // the place of the list of the adopted children (df_kids**) of the parent 'code' of type 'type'
  string KidsRef(string type, string code) {
    if (classes.ContainsKey(type)) {
      return $"&({code})->m_df_children";
    }
    kidsTraits.Add(type);
    return $"df_kids_{SanitizeName(type)}((void*)({code}))";
  }

  void EmitKidsHelpers(StringBuilder protos, StringBuilder bodies) {
    foreach (string type in kidsTraits) {
      var trait = traits[type];
      string field = trait.Fields.First(f => f.Hidden && f.Name == "df_children").CName;
      string name = $"df_kids_{SanitizeName(type)}";
      protos.Append($"static df_kids** {name}(void* o);\n");
      var sb = new StringBuilder($"static df_kids** {name}(void* o) {{\n  const df_class* k = *(const df_class**)o;\n");
      foreach (var cls in classOrder.Where(cls => !cls.IsTrait && IsSubtype(cls.Name, type))) {
        sb.Append($"  if (k == &{cls.Descriptor}) {{\n    return &(({cls.StructName}*)o)->{field};\n  }}\n");
      }
      sb.Append("  return NULL;\n}\n\n");
      bodies.Append(sb);
    }
  }
}
