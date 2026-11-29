using dfparser;

namespace dfcompiler;

// Helpers for the trait constructors (spec 11.2): which constructor of a trait runs for a call, and its arguments compared as trees (the
// diamond check of TraitInitStatements, CodeGen.Traits.cs)
public sealed partial class CodeGen {
  // an argument as text, to compare two calls (the same tree is the same argument)
  static string ArgShape(Node n) => n.Children.Count == 0 ? (n.Text ?? n.Kind) : $"{n.Text ?? n.Kind}({string.Join(", ", n.Children.Select(ArgShape))})";

  static int ArgCount(Node call) => call.Children.Count > 0 ? call.Children[0].Children.Count : 0;

  // the constructors that can take 'args' arguments: between the parameters without a default and all the parameters
  static IEnumerable<Node> CtorsByArity(List<Node> ctors, int args) {
    foreach (var member in ctors) {
      var ps = member.Children.FirstOrDefault(child => child.Kind == "Params")?.Children ?? new List<Node>();
      int required = ps.Count(p => !p.Children.Any(child => child.Kind == "Default"));
      bool variadic = ps.Any(p => p.Kind == "VariadicParam" || p.Text?.EndsWith("...") == true);
      if (args >= required && (args <= ps.Count || variadic)) {
        yield return member;
      }
    }
  }
}
