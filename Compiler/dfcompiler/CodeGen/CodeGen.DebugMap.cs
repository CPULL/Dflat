using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace dfcompiler;

// The map of the names of a --debug build (Compiler_Options.md): for each .df file, which C variable each Dflat variable is on which lines,
// in which C function, for the debugger of the editor (VS Code), which shows and evaluates the Dflat names. Each statement notes the
// variables it sees; a variable's lines are the first and the last statement that sees it, its declaration included. The same name in two
// blocks of a function (string x in the if and in the else) is two C variables (v_x_12, v_x_15), each with its own lines.
public sealed partial class CodeGen {
  public static string? DebugMap { get; private set; }   // the JSON of the last Compile, null without DebugInfo

  readonly Dictionary<(string File, string Function, string Name, string C), (int From, int To)> debugVars = new();
  static readonly Regex DebugName = new(@"^[A-Za-z_][A-Za-z0-9_]*$");

  void NoteDebugVars(Scope scope, int line) {
    var (file, real) = SourceMap.Place(line);
    string function = currentFun?.CName ?? "main";   // the C function, as the debugger names the frame
    var seen = new HashSet<string>();
    for (var s = scope; s != null; s = s.Parent) {
      foreach (var (name, variable) in s.Vars) {
        if (!seen.Add(name) || variable.CName.Length == 0 || !DebugName.IsMatch(name)) {
          continue;
        }
        var key = (file, function, name, variable.CName);
        debugVars[key] = debugVars.TryGetValue(key, out var lines) ? (Math.Min(lines.From, real), Math.Max(lines.To, real)) : (real, real);
      }
    }
  }

  string BuildDebugMap() {
    var files = debugVars.GroupBy(entry => entry.Key.File).OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(
      group => group.Key.Replace('\\', '/'),
      group => group.OrderBy(entry => entry.Value.From).ThenBy(entry => entry.Key.Name, StringComparer.Ordinal)
        .Select(entry => new DebugVar(entry.Key.Name, entry.Key.C, entry.Key.Function, entry.Value.From, entry.Value.To)).ToList());
    return JsonSerializer.Serialize(new DebugMapFile(1, files), new JsonSerializerOptions { WriteIndented = true });
  }

  sealed record DebugVar(string df, string c, string function, int from, int to);
  sealed record DebugMapFile(int version, Dictionary<string, List<DebugVar>> files);
}
