# Regex Library

v 0.0.2 2026/11/28 by CPU

## 1. General
Import the library with: `import lib regex`

The library provides the namespace: `text.regex`

This namespace is imported automatically into the file that imports the library. Other files can import it explicitly.

- The main class is `Regex`.
- The library is written in Dflat itself, with no external regex libraries (the compiler needs regex itself). Basic regex is simple enough to develop in Dflat, and it is a good test of the language.
- The pattern is a string; write it as a raw string (see 2. Pattern literal).

## 2. Pattern literal
A pattern is a `string`. It can be written as an ordinary string or as a raw string (spec 1.4, built 0.0.233alpha):

```
Regex("[abc]+\\s(\\d*)$")     // ordinary string: every \ of the pattern is doubled
Regex(`[abc]+\s(\d*)$`)       // raw string: the pattern as it is
```

- Nothing inside a raw string is an escape, so there is no double escaping like `"\\d+"`: the ordinary string form is exactly what was wished to avoid.
- A backtick in a raw string is written doubled: `` `a``b` `` is the pattern ``a`b``.
- An ordinary `"..."` string works too (it is the same string type), with its own escapes read by Dflat first.

### 2.1 Escaping characters in the pattern
These characters need escaping to be literal: `\ . ^ - [ ] ( ) { } ? $ + *`

- This is true in all cases, also inside `[]` and `{}`. `\\` is a literal backslash.
- Inside `{}` also `|` and `,` need to be escaped: `\|`, `\,`. Outside `{}`, `|` is a plain literal, with no escape.
- `(?` is reserved (non-capturing group): a literal `?` at the start of a group is escaped, `(\?`.
- `<` and `>` need escaping when they are the first char in a group (they start a lookaround): `(\<`, `(\>`.
- `$` is a position, not a character: `abc$def` never matches abc + newline + def. A literal dollar is `\$`.
- An unescaped `-` is always special, `\-` is always a literal:
  - inside `[]`, a range: `[a-z]`
  - inside `{}`, a range in counts: `{0-6}`, `{12-}`
  - after an item, lazy one or more: `.-`; after a quantifier, it makes the quantifier lazy: `.*-` (see 6. Quantifiers and counts)

## 3. Anchors and dot

| Syntax | Meaning |
|---|---|
| `^` | without the flag `N`: the start of the text; with `N` (multiline): the start of each line |
| `$` | without the flag `N`: the end of the text; with `N` (multiline): the end of each line |
| `.` | any char; a newline only with the flag `S` |

This is the behaviour of the other regex languages: `^abc$` matches the whole text `abc`, and with `{?N}` it matches a line `abc` anywhere in the text.

- Without `N`, `$` is only the end of the text: not before a newline at the end (`abc$` does not match `"abc\n"`), as in JavaScript.
- A newline is `\n`: `\r` is a plain char for `^`, `$` and `.`.

## 4. Character escapes

| Escape | Matches |
|---|---|
| `\t` `\n` `\r` | tab, newline, carriage return |
| `\f` | form feed |
| `\e` | escape |
| `\0` | the null char (byte 0) |
| `\u` | a code point written with 4 hex digits |
| `\U` | a code point written with 6 hex digits |
| `\b` | a word boundary (a position) |
| `\B` | not a word boundary (a position) |
| `\N` | any char that is not a newline |
| `\\` | a backslash |

## 5. Classes
Defined: letters, digits, spaces (all whitespace), hex digits. Dropped: alphanumeric, 7-bit ascii. No Unicode classes.

| Class | Matches | Negated |
|---|---|---|
| `\d` | a digit | `\D` |
| `\w` | a word char | `\W` |
| `\s` | a whitespace | `\S` |
| `\a` | a letter | `\A` |
| `\x` | a hex digit | `\X` |

- `\d` is `0` to `9` (ASCII only). `\s` is a space, a tab, `\n`, `\r`, a vertical tab or a form feed. `\w` is a letter, a digit or `_`.
- `\x{...}` gives how many: `0x\x{1-}` matches `0x0`, `0xabcd31`, `0xdaff`, `0x12345`. `\h` is a fallback name if `\x` finds a better use.
- Hex digits match both cases always (`a-f` and `A-F`), whatever the case flag: `0xFF` and `0xff` are the same number.
- Letters (`\a`, `\w` and the case flag): ASCII letters by default; with the flag `U` (see 8. Flags) also the letters of the Western languages, `À` to `ÿ` (0xC0 to 0xFF) except `×` and `÷`. No full Unicode.
- Case-insensitive with `U`: `é` matches `É`, `ñ` matches `Ñ`; `ß`, `ÿ` and `µ` match only themselves (their other case is not a single letter in that range).
- The text is matched by code points, not bytes: a Dflat string is UTF-8, so `é` is one char of the pattern and of the text.

### 5.1 Sets

| Syntax | Matches |
|---|---|
| `[abc]` | one of the chars |
| `[a-z]` | one char of the range |
| `[^abc]` | one char that is not in the set (`^` at the start negates) |

- A literal `-` inside a set is escaped: `[a\-z]` is `a`, `-` or `z`. A `-` that is not between two chars of a range is an error (`[-a]`, `[a-]`).
- The other special chars (spec 2.1) are escaped inside a set too: an unescaped one is a `RegexSyntaxException` (`[a.]`).
- A range goes from the smaller to the bigger: `[z-a]` is a `RegexSyntaxException`. A class cannot end a range (`[a-\d]`).
- Classes can be used inside a set: `[\d_]`.
- A set takes counts like any item: `[a-f0-9]{0-6}` is 0 to 6 hex digits.

## 6. Quantifiers and counts

| Syntax | Meaning |
|---|---|
| `x*` | zero or more |
| `x+` | one or more |
| `x?` | optional (zero or one) |
| `x{0-6}` | a range of counts |
| `x{2,4,6,8}` | a list of counts |
| `x{1, 4-6, 9, 12-}` | a mix; `12-` is 12 or more |
| `x{0}` | the empty string |

- `(.{0-})` and `(.*)` are strings that can be empty.
- Counts always go from the smaller to the bigger: a reversed range (`{5-2}`) is a `RegexSyntaxException`.
- A number in a count is at most 1000.
- Spaces are allowed between the parts of a count: `{1, 4-6}`.
- With several ranges, the bigger counts are tried first (greedy) or the smaller first (lazy).
- The quantifiers are greedy: they take as much as they can.
- A quantifier needs an item before it: after a lookaround, an anchor (`^`, `$`, `\b`, `\B`), flags or another quantifier (`a**`, `a--`, `a*?`) it is "Nothing to repeat".

Lazy (they take as little as they can):

| Syntax | Meaning |
|---|---|
| `x-` | lazy one or more (the lazy form of `x+`) |
| `x*-` | lazy zero or more |
| `x?-` | lazy optional |
| `x{2, 4, 6-10, 12-}-` | lazy counts |

- A `-` right after an item is lazy one or more; a `-` right after a quantifier makes that quantifier lazy.
- `?` is not used for lazy.

## 7. Groups, alternation, lookaround, backreferences

| Syntax | Meaning |
|---|---|
| `(x)` | capturing group |
| `(x)?` | optional group (null if absent) |
| `(?x)` | non-capturing group |
| `{and\|or}` | alternation |

- A `|` inside `{}` makes it an alternation. `()` is only for groups, never for alternation.
- Only a `|` at the top of the braces separates the branches: inside a group of a branch it is a plain literal (`{(a|b)|c}` is the branch `(a|b)`, then `c`).
- The branches are tried in order: the first that leads to a match wins.
- `{}` with a single branch is not an alternation: it has to be explicit with `|`. `[abc]{0|1}` is a char, then `0` or `1`.

What a `{}` is, from its content:
- only digits, `,` and `-`: a count (`{0-6}`, `{2,4,6,8}`, `{12-}`)
- a `|` inside: an alternation (`{and|or}`)
- `?` as first character: flags (`{?iGNs}`, see 8. Flags)
- anything else (letters with no `|`, an empty `{}`) is a `RegexSyntaxException`

### 7.1 Lookaround

| Syntax | Meaning | Common name |
|---|---|---|
| `foo(>bar)` | `foo` followed by `bar` | positive lookahead |
| `foo(>^bar)` | `foo` not followed by `bar` | negative lookahead |
| `(<\$)\d` | a digit after a `$` | positive lookbehind |
| `(<^\$)\d` | a digit not after a `$` | negative lookbehind |

- A lookaround checks the text without taking it, and it is not a group: it does not count in the numbering of `\1`, `\2`, ... (as in the other regex languages).
- The groups written inside a positive lookaround keep what they matched when it succeeds; inside a negative one they stay as they were.
- A lookbehind can hold a pattern of any length: the starts before the position are tried, the nearest first, and the match must end exactly at the position.

### 7.2 Backreferences
- `\1`, `\2`, ... match again the text of that group, as in the other regex languages. All the digits after the `\` are the number: `\12` is the group 12.
- With the case flag off, the text matches in either case (`{?i}(\a)\1` matches `aA`).
- A backreference to a null group fails the match.
- No named groups.

## 8. Flags
- Flags are written inside `{?...}`: the `?` marks them (it cannot start anything else, a literal `?` is escaped).
- Uppercase enables, lowercase disables.

| Flag | Meaning | Default |
|---|---|---|
| `I` | case sensitive | on |
| `N` | multiline: `^` and `$` are the start and the end of each line (see 3. Anchors and dot) | off |
| `S` | the dot matches a newline too | off |
| `G` | global: all the matches, not only the first | off |
| `U` | the letters of the Western languages (`À` to `ÿ`) count as letters (`\a`, `\w`, the case flag); `u` is ASCII letters only | off |

- Flags can appear anywhere in the pattern, can change several times, and apply from that point to the right: to everything written after them, also outside the group or the branch where they are written.
- The global flag cannot change inside the pattern: doing so is a `RegexSyntaxException`.
- Example `{?iGNs}`: case insensitive, global on, multiline on, the dot does not match a newline.

## 9. Matching
- A match is searched anywhere in the text; `^` and `$` limit it.
- With the global flag, empty matches are allowed: `a*` on `baac` gives empty, `aa`, empty, empty.

## 10. Usage

| Definition | Description |
|---|---|
| `bool doesMatch(string text)` | true when the pattern matches somewhere in the text |
| `RegexResult match(string text)` | the matches, with their groups |
| `fun ->string, uns replace(string text, string replacement)` | the new text and the number of replacements (see 12. Replace) |

```
var rx = Regex(`abc(.-)fg`)
var res = rx.match("abcfg")        // res.success == false
var res = rx.match("abcdfg")       // res.success == true, res.matches[0].groups[1] == "d"
var res = rx.match("abcddddfg")    // res.success == true, res.matches[0].groups[1] == "dddd", groups[0] == "abcddddfg"
```

No split, no named groups.

## 11. Result types
```
class RegexResult {
  bool success
  arr<RegexMatch> matches
}
class RegexMatch {
  uns index
  arr<string?> groups
}
```
- Both are classes: a struct cannot hold an `arr` of runtime size (spec 11.1.5.1).
- `matches` has one `RegexMatch` for each place the pattern matched: only the first one, or all of them with the global flag.
- `index` is the position of the match in the text; it is `uns`, as every position in a Dflat string.
- `groups[0]` is the whole match (never null), `groups[n]` is the group `n` of the pattern, the same as `\n` in a replacement.
- Optional groups that did not match are null.

## 12. Replace
```
fun ->string, uns replace(string text, string replacement)
```
- The text is not changed in place: `replace` gives back the new string (`->string`: the caller owns it, spec 13.1.1) and the number of replacements done.
- The global flag decides: off, only the first match is replaced; on, all of them.

```
string s = "fucenufhenicnhfuweiocew"
s, uns num = rex.replace(s, "z")             // s gets the new text (its old text ends), num the replacements
s, _ = rex.replace(s, "z")                   // the count is not wanted
string t, uns n = rex.replace(s, "z")        // the original stays in s
```

In the replacement string:

| Write | Gives |
|---|---|
| `\0` | the whole match |
| `\1`, `\2`, ... | the text of that group (a null group gives an empty string) |
| `\\` | one `\` |

- All the digits after the `\` are the number of the group: `\12` is the group 12.
- A group that does not exist gives an empty string, as a null group.
- A `\` followed by anything else is kept as it is (`\n` stays the two chars `\` and `n`).

The replacement is read by `replace`, but an ordinary `"..."` string is read by Dflat first, with its own escapes (spec 1.4): `"\1"` is a compile error (unknown escape) and `"\0"` becomes the null character before `replace` sees it. Write the replacement as a raw string, or double the backslashes:

```
string repl = `abc \1, was: \0 and more`        // raw string: replace sees \1 and \0
string repl = "abc \\1, was: \\0 and more"      // the same, as an ordinary string
string repl = "abc \1, was: \0 and more"        // compile error: unknown escape '\1'
res, count = rex.replace(orig, repl)
```

## 13. Regex object
Properties: original pattern, options as a bitfield (case, newline, multiline, global), group count, compiled form (parsed once, when the `Regex` is made).
```
class Regex(string pattern) {
  string pattern
  RegexOptions options
  uns groupCount
  arr<RegexNode> program
}
```
- `Regex` is a class: a struct cannot hold an `arr` of runtime size (spec 11.1.5.1).
- `pattern`, `options` and `groupCount` are read-only.
- `options` is the bitfield `public bitfield32 RegexOptions { CaseSensitive, Multiline, DotMatchesNewline, Global, WesternLetters }`: the flags in effect at the first item of the pattern (the flags written before it), and `Global` when the pattern sets `G` anywhere.
- `groupCount` is the number of groups `(x)`, without the whole match.
- The constructor compiles the pattern: ``var rx = Regex(`abc`)`` is ready to use. There is no separate compile step and no uncompiled `Regex`.
- The pattern cannot change after construction: a different pattern is a new `Regex`. A `Regex` never changes, so several threads can use the same one.

## 14. Errors
Every error of the pattern is found by the constructor, which throws a `RegexSyntaxException`, in the style of `JsonParsingException`:
- the public member `position` tells where the error is in the pattern;
- the message is `Regex Error: <error> at position <position>: <pattern>`. Patterns are short, so the whole pattern is shown (not cut to 32 characters as the JSON text).

The errors found by the constructor:
- Unterminated group: a `(` has no `)`.
- Unterminated set: a `[` has no `]`.
- Unterminated braces: a `{` has no `}`.
- Unexpected `)`, `]` or `}`: a closing character with no opening one.
- Invalid braces: a `{}` that is not a count, an alternation or flags (see 7. Groups).
- Reversed range: a count from the bigger to the smaller (`{5-2}`).
- Nothing to repeat: a quantifier with no item before it (`*abc`, `{2}` at the start).
- Invalid escape `\<char>`: the escaped character is not defined.
- Invalid hex digit: a `\u` or `\U` escape with a character that is not a hexadecimal digit, or too few digits.
- Unknown flag `<char>`: a letter in `{?...}` that is not a flag.
- The global flag cannot change: a `G` or `g` that changes the global flag set before it in the pattern.
- Backreference to a missing group: `\3` in a pattern with fewer than 3 groups.
- Unterminated escape: the pattern ends with a `\`.
- Invalid code point: a `\u` or `\U` escape above `0x10FFFF` or a surrogate (`0xD800` to `0xDFFF`).
- Empty set: `[]` or `[^]`.
- Unescaped `<char>` in a set: a special char inside `[]` that is not escaped (spec 2.1), also a `-` that is not a range (`[-a]`, `[a-]`).
- Invalid range: a class as the end of a set range (`[a-\d]`).
- Unescaped `,` in an alternation: a `,` inside `{a|b}` (spec 2.1).
- Invalid count: a count that is not a number, `n-m`, `n-`, or a list of them (`{2,}`, `{-3}`).
- Count too big: a number above 1000 in a count.
