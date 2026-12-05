using dfparser;

namespace dfcompiler;

// StringIterator (spec 4.6): text.getIterator(). A class written in Dflat (StringIteratorPrelude, added with the collection prelude) over a
// cursor of the runtime (RuntimeText, df_sit): the handle holds the string (df_str_hold), so a change in place raises
// ModifyingIteratedCollectionException, and a string that ends meanwhile is freed by the end of the iterator.
public sealed partial class CodeGen {
  const string StringIteratorPrelude = """

// the iterator of a string (spec 4.6)
public class StringIterator internal(u64 handle) : IndexIterator<char> {
  replace fun (char value, bool isValid) next() {
    if Root.Text.Native.SitEnded(handle) {
      return ('\0', false)
    }
    return (Root.Text.Native.SitNext(handle), true)
  }
  unrestricted fun uns get_pos() {
    return Root.Text.Native.SitPos(handle)
  }
  unrestricted fun bool get_ended() {
    return Root.Text.Native.SitEnded(handle)
  }
  unrestricted fun char peek(uns n = 0) {
    return Root.Text.Native.SitPeek(handle, n)
  }
  unrestricted fun char peekBack(uns n = 1) {
    return Root.Text.Native.SitPeekBack(handle, n)
  }
  public fun skip(uns n = 1) {
    Root.Text.Native.SitSkip(handle, n)
  }
  public fun back(uns n = 1) {
    Root.Text.Native.SitBack(handle, n)
  }
  public fun uns skipWhile(bool(char) test) {
    uns n = 0
    while !Root.Text.Native.SitEnded(handle) && test(Root.Text.Native.SitPeek(handle, 0)) {
      Root.Text.Native.SitSkip(handle, 1)
      n += 1
    }
    return n
  }
  unrestricted fun bool match(string s) {
    return Root.Text.Native.SitMatch(handle, s)
  }
  public fun bool take(string s) {
    return Root.Text.Native.SitTake(handle, s)
  }
  unrestricted fun ->string textFrom(uns start) {
    return Root.Text.Native.SitTextFrom(handle, start)
  }
  public fun moveTo(uns index) {
    Root.Text.Native.SitMoveTo(handle, index)
  }
} atEnd {
  Root.Text.Native.SitFree(handle)
}
""";

  // Root.Text.Native: the C side of StringIterator (RuntimeText)
  static void AddStringIteratorStdlib(Action<string, StdFun> add) {
    var text = new[] { "text" };
    void Native(string name, string ret, string cname, params string[] ps) {
      add("Root.Text.Native." + name, new StdFun(ps, ret, cname, false, 0, "", null, text));
    }
    Native("SitEnded", "bool", "df_sit_ended", "u64");
    Native("SitNext", "char", "df_sit_next", "u64");
    Native("SitPos", "u64", "df_sit_pos", "u64");
    Native("SitPeek", "char", "df_sit_peek", "u64", "u64");
    Native("SitPeekBack", "char", "df_sit_peek_back", "u64", "u64");
    Native("SitSkip", "void", "df_sit_skip", "u64", "u64");
    Native("SitBack", "void", "df_sit_back", "u64", "u64");
    Native("SitMatch", "bool", "df_sit_match", "u64", "string");
    Native("SitTake", "bool", "df_sit_take", "u64", "string");
    add("Root.Text.Native.SitTextFrom", new StdFun(new[] { "u64", "u64" }, "string", "df_sit_text_from", false, 0, "", null, text, Fresh: true));
    Native("SitMoveTo", "void", "df_sit_move_to", "u64", "u64");
    Native("SitFree", "void", "df_sit_free", "u64");
  }

  // text.getIterator(): a StringIterator over a new cursor that holds the string (spec 4.6)
  Expr StringIteratorOf(Expr text, List<Node> args, Node at) {
    if (args.Count != 0) {
      throw Error("getIterator() takes no arguments", at);
    }
    if (!funs.TryGetValue("StringIterator", out var ctors) || ctors.Count == 0) {
      throw Error("the iterator of a string is not available here", at);
    }
    var ctor = ctors[0];
    string code = Need("text", $"{ctor.CName}(df_sit_new({StrReadOf(text, at)}))");
    return new Expr(UserCallCode(ctor, code), "StringIterator", true);
  }
}
