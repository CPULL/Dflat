using System.Text;

namespace dfcompiler;

// The line mapping of a debug build (--debug, Compiler_Options.md): CodeGen writes #line <n> "<file.df>" before each statement of the
// program, so a native debugger (Visual Studio, lldb, gdb) puts breakpoints and steps on the .df lines. Finish completes it on the whole C:
// - the start of a function (its locals, its frame) is line 0, "no line": a step into a function lands on its first Dflat statement;
// - after the closing } of a function the mapping goes back to the C file itself, so the runtime and the helpers that follow are not
//   shown as lines of the last .df statement.
static class DebugLines {
  // a path inside a #line: forward slashes, quotes escaped
  public static string CPath(string path) => path.Replace('\\', '/').Replace("\"", "\\\"");

  public static string Finish(string c, string cPath) {
    string self = CPath(Path.GetFullPath(cPath));
    var lines = c.Split('\n');
    var output = new StringBuilder(c.Length + c.Length / 8);
    int written = 0;   // the lines already in output
    bool mapped = false;
    string? number = null;   // "#line <n>" of the statement being mapped: repeated before each of its C lines, which would count on otherwise
    void Add(string line) {
      output.Append(line).Append('\n');
      written++;
    }
    for (int i = 0; i < lines.Length; i++) {
      string line = lines[i];
      if (i == lines.Length - 1 && line.Length == 0) {
        break;   // the text ended with a newline
      }
      if (line.StartsWith("#line ")) {
        Add(line);
        number = line[..line.IndexOf(' ', "#line ".Length)];
        mapped = true;
        continue;
      }
      if (!mapped && line.EndsWith(") {") && !char.IsWhiteSpace(line[0])) {
        // the start of a function with Dflat statements: its header and its prologue (locals, frame) are line 0 of its .df file, the
        // "no line" of the debuggers. A debugger skips them when it steps in, and a breakpoint on the first statement stays on its line
        // (a prologue on that line would move the breakpoint past the prologue, to the next line)
        for (int j = i + 1; j < lines.Length && lines[j] != "}"; j++) {
          if (lines[j].StartsWith("#line ")) {
            int file = lines[j].IndexOf(' ', "#line ".Length);
            Add("#line 0" + lines[j][file..]);
            number = "#line 0";
            mapped = true;
            break;
          }
        }
        Add(line);
        continue;
      }
      if (mapped) {
        Add(number!);
      }
      Add(line);
      if (mapped && line == "}") {
        Add($"#line {written + 2} \"{self}\"");   // the line after this one is line written + 2 of the C file
        mapped = false;
      }
    }
    return output.ToString();
  }
}
