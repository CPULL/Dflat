namespace dfparser;

public sealed class Node {
  public Node(string kind, Token at, string? text = null) {
    Kind = kind;
    Text = text;
    Line = at.Line;
  }

  public string Kind { get; set; }
  public string? Text { get; set; }
  // a name written qualified (gfx.glfw.createWindow), made bare by the namespace pass: a call of it never finds a method of the class it
  // is written in (spec 16.1). The copies of a tree keep it
  public bool Qualified { get; set; }
  public int Line { get; }
  public List<Node> Children { get; } = new();

  public Node Add(Node child) {
    Children.Add(child);
    return this;
  }

  public void Dump(TextWriter w, int indent) {
    w.Write(new string(' ', indent * 2));
    w.Write(Kind);
    if (Text != null) {
      w.Write(' ');
      w.Write(Text);
    }
    w.WriteLine();
    foreach (var c in Children) {
      c.Dump(w, indent + 1);
    }
  }
}
